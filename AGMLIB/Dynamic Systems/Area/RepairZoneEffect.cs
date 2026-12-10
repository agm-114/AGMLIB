// RepairZoneEffect.cs - AGMLIB area effect: shipyard-style repair for ships in an AreaEffect.
//
// Add it to an AreaEffect's Effects list (or PulsedAreaEffect). AGMLIB handles the rest:
// targets (trigger / pulse), the Filter (use a SimpleOwnerFilter: Friendly on, Enemy off),
// activation conditions (e.g. activateHullComponentstate) and the bubble (CustomVFX + Color).
// No display script needed.
//
// For each ship in the area it does what a campaign shipyard berth does
// (Campaign.Stations.StationDockingPoint):
//   - BaseHull.SetDockedStationRepairStat(cap)          -> raises how far DC can repair a part
//   - Ship.AddStatModifier("damagecontrol-repairspeed") -> faster DC
//   - DCDispatcher.ForceUpdate()
// The ship's own DC teams do the repairing, so health changes go through vanilla code.
// Optionally refills DC locker restores. Supplies are paid by the shipyard ship (server only).
//
// Runs on every peer like vanilla: heals are clamped by the cap on the server AND on each
// client (HullPart.CallRpcDoHeal), so clients must have the cap whenever the server does.

#nullable enable

using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Game;
using Game.Units;
using Lib.Dynamic_Systems.Area;
using Mirror;
using Munitions;
using Ships;
using UnityEngine;
using Utility;

namespace AGMLIB.Dynamic_Systems.Area
{
    public class RepairZoneEffect : AmmoConsumingFalloffEffect, IModifierSource
    {
        [Tooltip("Seconds between supply charges and restore checks on the server. Clients check at least every 0.25 s.")]
        public float TickInterval = 1f;

        [Tooltip("Also repair the ship carrying the zone (area triggers never detect their own ship).")]
        public bool IncludeSelf = true;

        [Header("Repair (same meaning as a campaign station berth)")]
        [Range(0f, 1f)]
        [Tooltip("How far above a part's lowest HP damage control may repair it, as a fraction of max HP (vanilla ships ~0.1, campaign stations 0.5). Only applied if higher than the ship's own value. 0 = leave it alone.")]
        public float ComponentMaxRepair = 0.5f;

        [Range(0f, 1f)]
        [Tooltip("Additional damage-control repair speed: 0.75 means +75%.")]
        public float ComponentRepairRateBonus = 0.75f;

        [Tooltip("Ammo that pays for repair (e.g. a SimpleFilter whitelisting \"Repair Supplies\"). Empty = repair is free. Out of it = zone off.")]
        public BaseFilter? RepairAmmoFilter;

        [Tooltip("Supply units withdrawn per HP restored.")]
        public float SupplyPerHP = 1f;

        [Header("Restores")]
        [Tooltip("Seconds per restore added to each ship, into the working DC locker missing the most (never above its original count). If all of a ship's restore lockers are destroyed, one is rebuilt instead. 0 = off.")]
        public float SecondsPerRestore = 30f;

        [Tooltip("Supply units taken per restore added. 0 = restores are free. If the shipyard can't pay, the restore waits until it can.")]
        public int SupplyPerRestore = 0;

        [Tooltip("Ammo that pays for restores. Empty = uses the Repair Ammo Filter.")]
        public BaseFilter? RestoreAmmoFilter;

        [Header("Debug")]
        public bool VerboseLog = false;

        public string ZoneName = "Repair zone";

        string IModifierSource.SourceName => ZoneName;

        private const string RateStat = "damagecontrol-repairspeed";
        private const string MaxRepairStatName = "hull-component-max-repair";
        private const float ClientTickInterval = 0.25f;

        // Clients keep the cap this long after a ship leaves, in case the server still sees
        // it inside. A client cap that lasts too long is harmless; a missing one desyncs HP.
        private const float ClientReleaseDelay = 1.5f;

        // We deliberately do NOT call HullPart.ResetRepairFloorFromCurrent on release (vanilla
        // does on undock): for a zone that would let ships gain more cap per enter/leave cycle.

        private class Tracked
        {
            public readonly Dictionary<HullPart, float> PartHealth = new Dictionary<HullPart, float>(); // -1 = destroyed
            public IReadOnlyStat? CapWeSet;
            public float RestoreTimer;
            public bool WaitingForRestoreSupply;
        }

        // Only one zone per target ship charges and refills, so overlapping zones don't bill twice.
        private static readonly Dictionary<Ship, RepairZoneEffect> _payer = new Dictionary<Ship, RepairZoneEffect>();
        private static MethodInfo? _setCurrentMethod;
        private static bool _warnedMissingSetCurrent;

        private readonly Dictionary<Ship, Tracked> _applied = new Dictionary<Ship, Tracked>();
        private readonly Dictionary<Ship, float> _leaving = new Dictionary<Ship, float>(); // clients only
        private LiteralStatValue? _maxRepair;
        private float _maxRepairBuiltFor = -1f;
        private float _accum;
        private float _elapsed;
        private bool _zoneOn;
        private bool _loggedConfig;

        /// <summary>True while the zone is granting repair (active and supplied).</summary>
        public bool IsActive { get; private set; }

        public float Radius => AreaEffect != null ? AreaEffect.Radius : 0f;
        public ShipController? OwnController => AreaEffect != null ? AreaEffect.ShipController : null;

        // ---------- AGMLIB hooks ----------

        public override void FixedUpdate()
        {
            if ((Object)(object)AreaEffect == (Object)null)
            {
                return; // not in any AreaEffect's Effects list
            }
            bool server = NetworkServer.active;
            _accum += Time.fixedDeltaTime;
            if (_accum < (server ? TickInterval : Mathf.Min(TickInterval, ClientTickInterval)))
            {
                return;
            }
            _elapsed = _accum;
            _accum = 0f;

            IsActive = Active && HasRepairSupplies();
            // Server applies the real rules; clients ignore supplies and only mirror the cap.
            _zoneOn = server ? IsActive : Active;

            Targets.RemoveWhere(t => (Object)(object)t == (Object)null);
            if (IncludeSelf && _zoneOn)
            {
                Ship? own = AreaEffect.Ship;
                if ((Object)(object)own != (Object)null)
                {
                    Targets.Add(own);
                }
            }

            // Release ships that died, finished their client grace time, or everything if off.
            foreach (Ship ship in _applied.Keys.ToList())
            {
                bool gone = (Object)(object)ship == (Object)null || !_zoneOn;
                if (!gone && _leaving.TryGetValue(ship, out float releaseAt))
                {
                    if (Targets.Contains(ship))
                    {
                        _leaving.Remove(ship); // came back in
                    }
                    else
                    {
                        gone = Time.time >= releaseAt;
                    }
                }
                if (gone)
                {
                    Release(ship);
                }
            }
            if (!_zoneOn)
            {
                return;
            }
            if (VerboseLog && !_loggedConfig)
            {
                _loggedConfig = true;
                Debug.Log($"[RepairZone] {name}: radius {Radius}, repair filter {FilterName(RepairAmmoFilter)}, " +
                          $"restore filter {FilterName(RestoreFilter)}, supply per restore {SupplyPerRestore}, seconds per restore {SecondsPerRestore}");
            }
            base.FixedUpdate(); // -> TargetFixedUpdate for each target
        }

        // Called by AreaUpdate right after a ship enters (and when the area turns on).
        public override void ApplyEffect(Ship target)
        {
            if (_zoneOn && !_applied.ContainsKey(target) && IsValidTarget(target))
            {
                Apply(target);
            }
        }

        public override void TargetFixedUpdate(Ship ship)
        {
            if (!IsValidTarget(ship))
            {
                return;
            }
            if (!_applied.TryGetValue(ship, out Tracked tracked))
            {
                Apply(ship);
                return;
            }
            // Vanilla clears the cap on any undock, even inside the zone; put ours back.
            if (EnsureCap(ship, tracked))
            {
                ship.Controller.DCDispatcher.ForceUpdate();
            }
            if (!NetworkServer.active)
            {
                return;
            }
            if (IsPayer(ship))
            {
                Charge(ship, tracked);
                RefillRestores(ship, tracked, _elapsed);
            }
            else
            {
                SnapshotHealth(ship, tracked); // another zone pays; stay ready to take over
            }
        }

        // Called by AreaUpdate when the area turns off.
        public override void ClearEffect(Ship target)
        {
            Release(target);
        }

        // AGMLIB only removes the target on exit; we also have to take our cap and bonus off.
        public override void Exit(MonoBehaviour target)
        {
            base.Exit(target);
            if (target is Ship ship && _applied.ContainsKey(ship))
            {
                if (NetworkServer.active)
                {
                    Release(ship);
                }
                else
                {
                    _leaving[ship] = Time.time + ClientReleaseDelay;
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

        // Safety net in case the area's Filter lets enemies through.
        private bool IsValidTarget(Ship ship)
        {
            ShipController other = ship.Controller;
            ShipController? mine = OwnController;
            if ((Object)(object)other == (Object)null || (Object)(object)other.DCDispatcher == (Object)null
                || (Object)(object)ship.Hull == (Object)null || (Object)(object)mine == (Object)null)
            {
                return false;
            }
            return other == mine || (int)mine.GetIFF((IPlayer)(object)other.OwnedBy) != 3; // 3 = enemy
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

        // Sets our cap if the ship isn't docked and ours is higher than its current one. True if changed.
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
            if ((current != null ? current.Value : 0f) >= cap.Value)
            {
                return false; // never lower it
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

        private void Release(Ship ship)
        {
            _leaving.Remove(ship);
            if (_payer.TryGetValue(ship, out RepairZoneEffect payer) && payer == this)
            {
                _payer.Remove(ship);
            }
            if (!_applied.TryGetValue(ship, out Tracked tracked))
            {
                return;
            }
            _applied.Remove(ship);
            if ((Object)(object)ship == (Object)null)
            {
                return;
            }
            BaseHull hull = ship.Hull;
            if ((Object)(object)hull != (Object)null && tracked.CapWeSet != null && ReferenceEquals(hull.ComponentMaxRepair, tracked.CapWeSet))
            {
                hull.SetDockedStationRepairStat((IReadOnlyStat)null); // only if still ours
            }
            ship.RemoveStatModifier((IModifierSource)this, RateStat);
            ShipController controller = ship.Controller;
            if ((Object)(object)controller != (Object)null && (Object)(object)controller.DCDispatcher != (Object)null)
            {
                controller.DCDispatcher.ForceUpdate();
            }
            Log(ship, "left zone");
        }

        // A zone that costs supplies takes over from a free one, so overlap can't make repair free.
        private bool IsPayer(Ship ship)
        {
            if (_payer.TryGetValue(ship, out RepairZoneEffect other)
                && (Object)(object)other != (Object)null && other != this
                && other.isActiveAndEnabled && other._applied.ContainsKey(ship)
                && (other.ChargesAnything || !ChargesAnything))
            {
                return false;
            }
            _payer[ship] = this;
            return true;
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

            // Lockers with no restore storage, or built to hold 0, are ignored.
            DCLockerComponent? best = null;      // working locker missing the most restores
            DCLockerComponent? toRebuild = null; // destroyed locker, used only if none work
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
            if (anyWorking)
            {
                toRebuild = null; // DC can restore the others itself
            }
            if ((Object)(object)best == (Object)null && (Object)(object)toRebuild == (Object)null)
            {
                tracked.RestoreTimer = 0f; // lockers full: don't bank time
                return;
            }

            BaseFilter? filter = RestoreFilter;
            int cost = filter != null ? Mathf.Max(0, SupplyPerRestore) : 0;
            IMagazine? source = null;
            if (cost > 0)
            {
                source = GetSupplySource(filter, cost);
                if (source == null)
                {
                    if (!tracked.WaitingForRestoreSupply)
                    {
                        tracked.WaitingForRestoreSupply = true;
                        Log(ship, $"restore waiting: shipyard has less than {cost} of {FilterName(filter)} in its magazines");
                    }
                    return; // timer stays full, retry next tick
                }
            }

            string done;
            if ((Object)(object)toRebuild != (Object)null)
            {
                // Same call vanilla's restore job uses (HullPart.UnDestroy -> RPC to all clients).
                toRebuild!.UnDestroy();
                ship.Controller.DCDispatcher.ForceUpdate();
                done = $"rebuilt destroyed {((Object)toRebuild).name}";
            }
            else
            {
                int newCount = best!.RestoresRemaining + 1;
                if (!SetRestoreCount(best, newCount))
                {
                    return;
                }
                done = $"restore added to {((Object)best).name} ({newCount}/{best.RestoreCapacity})";
            }
            source?.Withdraw((uint)cost);
            tracked.RestoreTimer = 0f;
            tracked.WaitingForRestoreSupply = false;
            Log(ship, $"{done}, cost {cost} supply");
        }

        // SingleItemContainer.SetCurrent marks it dirty and vanilla RPCs the new count to clients.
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

        // ---------- supplies ----------

        private BaseFilter? RestoreFilter => RestoreAmmoFilter != null ? RestoreAmmoFilter : RepairAmmoFilter;

        private bool ChargesAnything => RepairAmmoFilter != null || (RestoreAmmoFilter != null && SupplyPerRestore > 0);

        // Like AGMLIB's GetAmmoSource, but the magazine must hold at least minAmount.
        private IMagazine? GetSupplySource(BaseFilter? filter, int minAmount = 1)
        {
            AmmoFeeder? feed = AreaEffect.Ship?.AmmoFeed;
            if (filter == null || feed == null)
            {
                return null;
            }
            foreach (IMunition ammo in feed.AllAmmoTypes)
            {
                if (ammo == null || !filter.IsAmmoCompatible(ammo))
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

        private bool HasRepairSupplies() => RepairAmmoFilter == null || GetSupplySource(RepairAmmoFilter) != null;

        private static float PartHP(HullPart part) => part.IsDestroyed ? -1f : part.CurrentHealth;

        private static void SnapshotHealth(Ship ship, Tracked tracked)
        {
            tracked.PartHealth.Clear();
            foreach (HullPart part in ship.Hull.AllParts.Values)
            {
                tracked.PartHealth[part] = PartHP(part);
            }
        }

        // Charges for HP gained per part since the last tick. Parts destroyed last tick are
        // skipped, so HP from a restore is free.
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
            if (gained <= 0f || RepairAmmoFilter == null || SupplyPerHP <= 0f)
            {
                return;
            }
            IMagazine? source = GetSupplySource(RepairAmmoFilter);
            if (source == null)
            {
                return;
            }
            // AGMLIB's DiscreteReload withdraws whole units and carries the fraction over.
            // Capped at the stock, so it never asks for more than is there.
            float available = Mathf.Max(0, ((IQuantityHolder)source).QuantityAvailable);
            uint taken = DiscreteReload(Mathf.Min(gained * SupplyPerHP, available), source);
            Log(ship, $"restored {gained:F1} HP, withdrew {taken} supply");
        }

        // ---------- debug ----------

        private static string FilterName(BaseFilter? filter) => filter != null ? filter.name : "none (free)";

        private void Log(Ship ship, string message)
        {
            if (VerboseLog)
            {
                Debug.Log($"[RepairZone] {ship.name}: {message} (server={NetworkServer.active})");
            }
        }
    }
}
