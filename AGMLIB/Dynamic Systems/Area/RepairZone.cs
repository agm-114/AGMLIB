// RepairZone.cs - AGMLIB copy (namespace AGMLIB.Dynamic_Systems.Area). Self-contained: uses no other AGMLIB types.
// References needed: Nebulous.dll, Mirror.dll, UnityEngine.CoreModule.dll, UnityEngine.PhysicsModule.dll
//
// Put this on a hull component prefab (e.g. a repair module). While that component is
// functional, every friendly ship within Radius gets the same repair boost a campaign
// shipyard berth gives (mirrors Campaign.Stations.StationDockingPoint):
//   - BaseHull.SetDockedStationRepairStat(cap)      -> raises how far DC can repair a part
//   - Ship.AddStatModifier("damagecontrol-repairspeed") -> faster DC
//   - DCDispatcher.ForceUpdate()
// The ship's own DC teams do the repairing, so health changes go through vanilla code.
// Optionally refills DC locker restores, free or for supplies (server only; vanilla syncs the count).
// Like vanilla, this runs on every peer; only the server charges supplies.

#nullable enable

using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Bundles;
using Game;
using Game.Docking;
using Game.Units;
using Mirror;
using Munitions;
using Ships;
using UnityEngine;
using Utility;

namespace AGMLIB.Dynamic_Systems.Area
{
    public class RepairZone : MonoBehaviour, IModifierSource
    {
        [Header("Area")]
        public float Radius = 1000f;

        [Tooltip("Seconds between scans, supply charges and restore checks on the server. Clients check at least every 0.25 s.")]
        public float TickInterval = 1f;

        public bool IncludeSelf = true;

        [Tooltip("Physics layers scanned for ships. Default = layers 0, 9 and 19 (Nebulous's own layers; same value AGMLIB uses).")]
        public LayerMask ShipLayers = 524801;

        [Header("Repair (same meaning as a campaign station berth)")]
        [Range(0f, 1f)]
        [Tooltip("How far above a part's lowest HP damage control may repair it, as a fraction of max HP (vanilla ships ~0.1, campaign stations 0.5). Only applied if higher than the ship's own value. 0 = leave it alone.")]
        public float ComponentMaxRepair = 0.5f;

        [Range(0f, 1f)]
        [Tooltip("Additional damage-control repair speed: 0.75 means +75%.")]
        public float ComponentRepairRateBonus = 0.75f;

        [Header("Restores")]
        [Tooltip("Seconds per restore added to each ship in the zone, into the working DC locker missing the most (never above its original count). If all of a ship's restore lockers are destroyed, one is rebuilt instead. 0 = off.")]
        public float SecondsPerRestore = 30f;

        [Tooltip("Supply units taken per restore added. 0 = restores are free. If the shipyard can't pay, the restore waits until it can.")]
        public int SupplyPerRestore = 0;

        [Tooltip("Ammo that pays for restores. Both restore lists empty = restores pay with the repair supply ammo below.")]
        public List<Object> RestoreSupplyMunitions = new List<Object>();

        [Tooltip("Or type munition names / save keys that pay for restores.")]
        public List<string> RestoreSupplyAmmo = new List<string>();

        [Header("Supply cost (optional). Both lists empty = repair is free.")]
        [Tooltip("Drag munition assets here (e.g. a LightweightKineticShell) to use them as repair supply.")]
        public List<Object> SupplyMunitions = new List<Object>();

        [Tooltip("Or type munition names / save keys usable as repair supply.")]
        public List<string> SupplyAmmo = new List<string>();

        [Tooltip("Supply units withdrawn per HP restored.")]
        public float SupplyPerHP = 1f;

        [Header("Debug")]
        public bool VerboseLog = false;

        public string ZoneName = "Repair zone";

        string IModifierSource.SourceName => ZoneName;

        private const string RateStat = "damagecontrol-repairspeed";
        private const string MaxRepairStatName = "hull-component-max-repair";

        // Clients scan a slightly larger sphere, and more often, so their cap is never missing
        // while the server heals.
        private const float ClientRadiusMargin = 1.1f;
        private const float ClientTickInterval = 0.25f;

        // How the cap works (HullPart.MaxRepairedHP, not docked):
        //   limit = Max(threshold + bound, _repairFloor + bound), bound = MaxHealth * ComponentMaxRepair
        //   _repairFloor = lowest HP since the last undock.
        // Heals are clamped to this limit on the server AND again on every client (CallRpcDoHeal),
        // so clients must have the cap whenever the server does.
        // We deliberately do NOT call HullPart.ResetRepairFloorFromCurrent on release (vanilla does on
        // undock): for a zone that would let ships gain another (zone - own) cap per enter/leave cycle.

        private class Tracked
        {
            // Per-part HP at the last tick (-1 = destroyed), for supply charging.
            public readonly Dictionary<HullPart, float> PartHealth = new Dictionary<HullPart, float>();
            public IReadOnlyStat? CapWeSet; // the exact stat object we put on the hull, if any
            public float RestoreTimer;
            public bool WaitingForRestoreSupply; // for logging only the change, not every tick
        }

        // DC locker restores live in a SingleItemContainer; vanilla changes them with SetCurrent()
        // on the host (DCLockerComponent.ConsumeRestore), which marks it dirty and RPCs the new
        // count to clients. Called via reflection since we haven't confirmed it is public.
        private static MethodInfo? _setCurrentMethod;
        private static bool _warnedMissingSetCurrent;

        private Ship? _ownShip;
        private ShipController? _ownController;
        private HullComponent? _module;

        private LiteralStatValue? _maxRepair;
        private float _maxRepairBuiltFor = -1f;

        private readonly Dictionary<Ship, Tracked> _applied = new Dictionary<Ship, Tracked>();
        private readonly HashSet<Ship> _inRange = new HashSet<Ship>();
        private readonly List<Ship> _scratch = new List<Ship>();
        private readonly Dictionary<string, float> _residuals = new Dictionary<string, float>();

        private float _accum;

        // Names and save keys from the supply lists, built in Start.
        private readonly HashSet<string> _supplyKeys = new HashSet<string>();   // pays for repair
        private readonly HashSet<string> _restoreKeys = new HashSet<string>();  // pays for restores (empty = use _supplyKeys)

        /// <summary>True while the zone is granting repair (module working, supplies available). Read by RepairZoneDisplay.</summary>
        public bool IsActive { get; private set; }

        public ShipController? OwnController => _ownController;

        private void Start()
        {
            _module = GetComponentInParent<HullComponent>();
            Transform root = transform.root;
            _ownShip = root.GetComponent<Ship>();
            _ownController = root.GetComponent<ShipController>();
            BuildSupplyKeys();
            if (VerboseLog && (Object)(object)SkirmishGameManager.Instance != (Object)null)
            {
                Debug.Log($"[RepairZone] {name}: repair supply = [{string.Join(", ", _supplyKeys)}], " +
                          $"restore supply = [{string.Join(", ", RestoreKeys)}], supply per restore = {SupplyPerRestore}, " +
                          $"seconds per restore = {SecondsPerRestore}");
            }
        }

        private void BuildSupplyKeys()
        {
            FillKeys(_supplyKeys, SupplyAmmo, SupplyMunitions);
            FillKeys(_restoreKeys, RestoreSupplyAmmo, RestoreSupplyMunitions);
        }

        private static void FillKeys(HashSet<string> keys, List<string>? names, List<Object>? assets)
        {
            keys.Clear();
            if (names != null)
            {
                foreach (string s in names)
                {
                    if (!string.IsNullOrEmpty(s))
                    {
                        keys.Add(s);
                    }
                }
            }
            if (assets != null)
            {
                foreach (Object asset in assets)
                {
                    if (asset == null)
                    {
                        continue;
                    }
                    IMunition? munition = asset as IMunition;
                    if (munition == null && asset is GameObject go)
                    {
                        munition = go.GetComponent<IMunition>();
                    }
                    if (munition == null)
                    {
                        Debug.LogWarning($"[RepairZone] '{asset.name}' in a supply list is not a munition; ignored.");
                        continue;
                    }
                    if (!string.IsNullOrEmpty(munition.SaveKey))
                    {
                        keys.Add(munition.SaveKey);
                    }
                    if (!string.IsNullOrEmpty(munition.MunitionName))
                    {
                        keys.Add(munition.MunitionName);
                    }
                }
            }
        }

        private void FixedUpdate()
        {
            bool server = NetworkServer.active;
            _accum += Time.fixedDeltaTime;
            if (_accum < (server ? TickInterval : Mathf.Min(TickInterval, ClientTickInterval)))
            {
                return;
            }
            float elapsed = _accum; // real time since the last tick (TickInterval may be 0)
            _accum = 0f;

            // Only in a battle. The fleet editor's preview ship also has a ShipController
            // (seen in Player.log as "ShipRoot(Clone): entered zone"), so also require the
            // skirmish game manager, which only exists in battle scenes.
            if ((Object)(object)_ownController == (Object)null || (Object)(object)_ownShip == (Object)null
                || (Object)(object)SkirmishGameManager.Instance == (Object)null)
            {
                return;
            }

            bool moduleWorking = IsModuleWorking();
            IsActive = moduleWorking && HasSupplies();

            // Server applies the real rules. Clients only mirror the cap so their HP clamp matches;
            // a client cap that is on too long or too wide is harmless, a missing one desyncs HP.
            // So clients ignore supplies and use a slightly larger radius.
            bool zoneOn = server ? IsActive : moduleWorking;
            ScanTargets(zoneOn, server ? Radius : Radius * ClientRadiusMargin);

            // Release ships that left, died, or everything if the zone is off.
            _scratch.Clear();
            foreach (Ship ship in _applied.Keys)
            {
                if (!zoneOn || (Object)(object)ship == (Object)null || !_inRange.Contains(ship))
                {
                    _scratch.Add(ship);
                }
            }
            foreach (Ship ship in _scratch)
            {
                Release(ship);
            }
            if (!zoneOn)
            {
                return;
            }

            foreach (Ship ship in _inRange)
            {
                if (!_applied.TryGetValue(ship, out Tracked tracked))
                {
                    Apply(ship);
                    continue;
                }
                // Vanilla clears the cap on any undock, even inside the zone; put ours back.
                if (EnsureCap(ship, tracked))
                {
                    ship.Controller.DCDispatcher.ForceUpdate();
                }
                if (server)
                {
                    if (IsPayer(ship))
                    {
                        Charge(ship, tracked);
                        RefillRestores(ship, tracked, elapsed);
                    }
                    else
                    {
                        // Another zone covers this ship and does the charging and refilling;
                        // keep our baseline fresh in case we take over.
                        SnapshotHealth(ship, tracked);
                    }
                }
            }
        }

        private void OnDisable()
        {
            IsActive = false;
            foreach (Ship ship in _applied.Keys.ToList())
            {
                Release(ship);
            }
        }

        // ---------- activation ----------

        private bool IsModuleWorking()
        {
            if ((Object)(object)_module == (Object)null)
            {
                return true;
            }
            HullPart part = (HullPart)(object)_module;
            return part.IsFunctional && !part.IsDestroyed;
        }

        // ---------- targeting ----------

        private void ScanTargets(bool zoneOn, float radius)
        {
            _inRange.Clear();
            if (!zoneOn)
            {
                return;
            }
            foreach (Collider col in Physics.OverlapSphere(transform.position, radius, ShipLayers))
            {
                Ship ship = col.transform.root.GetComponent<Ship>();
                if ((Object)(object)ship == (Object)null || _inRange.Contains(ship))
                {
                    continue;
                }
                if (IsValidTarget(ship))
                {
                    _inRange.Add(ship);
                }
            }
        }

        private bool IsValidTarget(Ship ship)
        {
            ShipController other = ship.Controller;
            if ((Object)(object)other == (Object)null || (Object)(object)other.DCDispatcher == (Object)null || (Object)(object)ship.Hull == (Object)null)
            {
                return false;
            }
            if ((Object)(object)ship == (Object)(object)_ownShip)
            {
                return IncludeSelf;
            }
            // 3 = enemy (same check AGMLIB's ResupplyEffect uses)
            return (int)_ownController!.GetIFF((IPlayer)(object)other.OwnedBy) != 3;
        }

        // ---------- repair cap / rate (mirrors StationDockingPoint) ----------

        private IReadOnlyStat? ZoneCap
        {
            get
            {
                float value = Mathf.Clamp01(ComponentMaxRepair);
                if (value <= 0f)
                {
                    return null;
                }
                if (_maxRepair == null || _maxRepairBuiltFor != value)
                {
                    _maxRepair = new LiteralStatValue(StatTable.GetStatInfo(MaxRepairStatName, out string _), value, 0f);
                    _maxRepairBuiltFor = value;
                }
                return (IReadOnlyStat)_maxRepair;
            }
        }

        // Sets our cap on the hull if the ship isn't docked and ours is higher than whatever
        // cap it currently has (its own stat, or another zone's). Returns true if it changed.
        private bool EnsureCap(Ship ship, Tracked tracked)
        {
            IReadOnlyStat? cap = ZoneCap;
            if (cap == null || ship.Controller.DockedWith != null)
            {
                return false;
            }
            IReadOnlyStat current = ship.Hull.ComponentMaxRepair;
            if (ReferenceEquals(current, cap))
            {
                tracked.CapWeSet = cap;
                return false;
            }
            float currentValue = current != null ? current.Value : 0f;
            if (currentValue >= cap.Value)
            {
                return false; // ship already repairs at least this far; never lower it
            }
            ship.Hull.SetDockedStationRepairStat(cap);
            tracked.CapWeSet = cap;
            return true;
        }

        private void Apply(Ship ship)
        {
            Tracked tracked = new Tracked();
            EnsureCap(ship, tracked);
            if (ComponentRepairRateBonus > 0f)
            {
                ship.AddStatModifier((IModifierSource)this, new StatModifier(RateStat, 0f, Mathf.Clamp01(ComponentRepairRateBonus)));
            }
            ship.Controller.DCDispatcher.ForceUpdate();
            SnapshotHealth(ship, tracked);
            _applied[ship] = tracked;
            Log(ship, $"entered zone (cap set: {tracked.CapWeSet != null})");
        }

        // With overlapping zones (e.g. two gantries on one ship), only one zone per target ship
        // charges supplies and refills restores, so the ship isn't billed twice or refilled twice.
        // A zone that costs supplies takes over from a free one, so mixing a free and a paid
        // zone can't make repair free by accident.
        private static readonly Dictionary<Ship, RepairZone> _payer = new Dictionary<Ship, RepairZone>();

        private bool IsPayer(Ship ship)
        {
            if (_payer.TryGetValue(ship, out RepairZone other)
                && (Object)(object)other != (Object)null && other != this
                && other.isActiveAndEnabled && other._applied.ContainsKey(ship)
                && (other.ChargesAnything || !ChargesAnything))
            {
                return false;
            }
            _payer[ship] = this;
            return true;
        }

        private void Release(Ship ship)
        {
            if (_payer.TryGetValue(ship, out RepairZone payer) && payer == this)
            {
                _payer.Remove(ship);
            }
            _applied.TryGetValue(ship, out Tracked tracked);
            _applied.Remove(ship);
            if ((Object)(object)ship == (Object)null)
            {
                return;
            }
            ShipController controller = ship.Controller;
            BaseHull hull = ship.Hull;
            // Only clear the cap if it is still ours (not a shipyard's or another zone's).
            if ((Object)(object)hull != (Object)null && tracked?.CapWeSet != null && ReferenceEquals(hull.ComponentMaxRepair, tracked.CapWeSet))
            {
                hull.SetDockedStationRepairStat((IReadOnlyStat)null);
            }
            ship.RemoveStatModifier((IModifierSource)this, RateStat);
            if ((Object)(object)controller != (Object)null && (Object)(object)controller.DCDispatcher != (Object)null)
            {
                controller.DCDispatcher.ForceUpdate();
            }
            Log(ship, "left zone");
        }

        // ---------- restores (server only; vanilla syncs the count to clients) ----------

        private void RefillRestores(Ship ship, Tracked tracked, float elapsed)
        {
            if (SecondsPerRestore <= 0f)
            {
                return;
            }
            tracked.RestoreTimer = Mathf.Min(tracked.RestoreTimer + elapsed, SecondsPerRestore);
            if (tracked.RestoreTimer < SecondsPerRestore)
            {
                return;
            }

            // Only lockers that can actually hold restores count. Lockers with no restore storage,
            // or with storage built to hold 0, are ignored for refilling and for rebuilding.
            DCLockerComponent? best = null;          // working locker missing the most restores
            DCLockerComponent? toRebuild = null;     // destroyed locker, used only if none work
            bool anyWorking = false;
            int bestMissing = 0;
            foreach (DCLockerComponent locker in ship.Hull.AllParts.Values.OfType<DCLockerComponent>())
            {
                if (locker.RestoreStorage == null || locker.RestoreCapacity <= 0)
                {
                    continue;
                }
                if (locker.IsDestroyed)
                {
                    // Prefer the destroyed locker with the most restores still stored in it.
                    if ((Object)(object)toRebuild == (Object)null || locker.RestoresRemaining > toRebuild!.RestoresRemaining)
                    {
                        toRebuild = locker;
                    }
                    continue;
                }
                anyWorking = true;
                int missing = locker.RestoreCapacity - locker.RestoresRemaining;
                if (missing > bestMissing)
                {
                    best = locker;
                    bestMissing = missing;
                }
            }
            // With at least one working restore locker, damage control can restore the others itself.
            if (anyWorking)
            {
                toRebuild = null;
            }
            if ((Object)(object)best == (Object)null && (Object)(object)toRebuild == (Object)null)
            {
                tracked.RestoreTimer = 0f; // lockers full: don't bank time; after a restore is used, wait a full interval
                return;
            }

            // Pay first if restores cost supplies. Can't pay -> keep the timer full and retry next tick.
            HashSet<string> keys = RestoreKeys;
            int cost = keys.Count > 0 ? Mathf.Max(0, SupplyPerRestore) : 0;
            IMagazine? source = null;
            if (cost > 0)
            {
                source = GetSupplySource(keys, cost); // any supply type that can cover the full cost
                if (source == null)
                {
                    if (!tracked.WaitingForRestoreSupply)
                    {
                        tracked.WaitingForRestoreSupply = true;
                        Log(ship, $"restore waiting: shipyard has less than {cost} of [{string.Join(", ", keys)}] in its magazines");
                    }
                    return;
                }
            }

            string done;
            if ((Object)(object)toRebuild != (Object)null)
            {
                // Every restore locker is destroyed, so damage control can't restore anything.
                // Rebuild one directly with the same call vanilla's restore job uses
                // (HullPart.UnDestroy -> RPC to all clients). It comes back at its repair limit.
                toRebuild!.UnDestroy();
                ship.Controller.DCDispatcher.ForceUpdate(); // let DC see the working locker again
                done = $"rebuilt destroyed {((Object)toRebuild).name}";
            }
            else
            {
                int newCount = best!.RestoresRemaining + 1;
                // No DCDispatcher.ForceUpdate() here: vanilla doesn't force one when restore counts
                // change, and forcing a re-plan could interrupt a restore already in progress.
                if (!SetRestoreCount(best, newCount))
                {
                    return;
                }
                done = $"restore added to {((Object)best).name} ({newCount}/{best.RestoreCapacity})";
            }
            if (source != null)
            {
                source.Withdraw((uint)cost);
            }
            tracked.RestoreTimer = 0f;
            tracked.WaitingForRestoreSupply = false;
            Log(ship, $"{done}, cost {cost} supply");
        }

        private static bool SetRestoreCount(DCLockerComponent locker, int value)
        {
            object storage = locker.RestoreStorage;
            if (_setCurrentMethod == null || _setCurrentMethod.DeclaringType == null || !_setCurrentMethod.DeclaringType.IsInstanceOfType(storage))
            {
                _setCurrentMethod = null;
                for (System.Type? t = storage.GetType(); t != null && _setCurrentMethod == null; t = t.BaseType)
                {
                    _setCurrentMethod = t.GetMethod("SetCurrent", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, new[] { typeof(int) }, null);
                }
            }
            if (_setCurrentMethod == null)
            {
                if (!_warnedMissingSetCurrent)
                {
                    Debug.LogWarning($"[RepairZone] SetCurrent(int) not found on {storage.GetType().FullName}; restores will not be refilled.");
                    _warnedMissingSetCurrent = true;
                }
                return false;
            }
            _setCurrentMethod.Invoke(storage, new object[] { value });
            return true;
        }

        private static float PartHP(HullPart part) => part.IsDestroyed ? -1f : part.CurrentHealth;

        private static void SnapshotHealth(Ship ship, Tracked tracked)
        {
            tracked.PartHealth.Clear();
            foreach (HullPart part in ship.Hull.AllParts.Values)
            {
                tracked.PartHealth[part] = PartHP(part);
            }
        }

        // ---------- supplies ----------

        private bool UsesSupplies => _supplyKeys.Count > 0;

        // Ammo that pays for restores: its own list if set, otherwise the repair supplies.
        private HashSet<string> RestoreKeys => _restoreKeys.Count > 0 ? _restoreKeys : _supplyKeys;

        // True if this zone charges anything at all (used to pick which overlapping zone pays).
        private bool ChargesAnything => UsesSupplies || (_restoreKeys.Count > 0 && SupplyPerRestore > 0);

        private static bool IsInKeys(HashSet<string> keys, IMunition ammo)
        {
            return ammo != null && (keys.Contains(ammo.MunitionName) || keys.Contains(ammo.SaveKey));
        }

        // First magazine pool of a supply type in the keys that holds at least minAmount.
        private IMagazine? GetSupplySource(HashSet<string> keys, int minAmount = 1)
        {
            AmmoFeeder feed = _ownShip!.AmmoFeed;
            if (feed == null || keys.Count == 0)
            {
                return null;
            }
            foreach (IMunition ammo in feed.AllAmmoTypes)
            {
                if (!IsInKeys(keys, ammo))
                {
                    continue;
                }
                IMagazine source = feed.GetAmmoSource(ammo);
                if (source != null && ((IQuantityHolder)source).QuantityAvailable >= minAmount)
                {
                    return source;
                }
            }
            return null;
        }

        private bool HasSupplies()
        {
            return !UsesSupplies || GetSupplySource(_supplyKeys) != null;
        }

        // Charges for HP gained per part since the last tick. Per part (not a ship total) so damage
        // elsewhere doesn't cancel out repair; parts that were destroyed last tick are skipped, so HP
        // from a restore is free.
        private void Charge(Ship ship, Tracked tracked)
        {
            float gained = 0f;
            foreach (HullPart part in ship.Hull.AllParts.Values)
            {
                float now = PartHP(part);
                if (tracked.PartHealth.TryGetValue(part, out float before) && before >= 0f && now > before)
                {
                    gained += now - before;
                }
                tracked.PartHealth[part] = now;
            }
            if (gained <= 0f || !UsesSupplies || SupplyPerHP <= 0f)
            {
                return;
            }
            IMagazine? source = GetSupplySource(_supplyKeys);
            if (source == null)
            {
                return;
            }
            uint taken = Withdraw(source, gained * SupplyPerHP);
            Log(ship, $"restored {gained:F1} HP, withdrew {taken} supply");
        }

        // Whole units only; the fractional remainder carries over to the next tick.
        private uint Withdraw(IMagazine source, float amount)
        {
            string key = source.AmmoType.SaveKey;
            if (_residuals.TryGetValue(key, out float carried))
            {
                amount += carried;
            }
            uint whole = (uint)amount;
            _residuals[key] = amount - whole;
            // Never ask for more than is there; the shortfall is simply not charged.
            uint available = (uint)Mathf.Max(0, ((IQuantityHolder)source).QuantityAvailable);
            if (whole > available)
            {
                whole = available;
                _residuals[key] = 0f;
            }
            if (whole > 0)
            {
                source.Withdraw(whole);
            }
            return whole;
        }

        // ---------- debug ----------

        private void Log(Ship ship, string message)
        {
            if (VerboseLog)
            {
                Debug.Log($"[RepairZone] {ship.name}: {message} (server={NetworkServer.active})");
            }
        }

        private void OnDrawGizmosSelected()
        {
            Gizmos.color = Color.green;
            Gizmos.DrawWireSphere(transform.position, Radius);
        }
    }
}
