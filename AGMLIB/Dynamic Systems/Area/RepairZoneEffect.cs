// The ship's own DC teams repair parts. Mirror the cap on clients because vanilla
// clamps replicated healing there too. Only the server bills supplies and refills lockers.

#nullable enable

using System.Collections.Generic;
using System.Linq;
using Game.InventoryManagement;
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

        // Allow late heal RPCs to use the same cap as the server after a client exits.
        private const float ClientReleaseDelay = 1.5f;

        private sealed class Tracked
        {
            public Dictionary<HullPart, float>? PartHealth;
            public float? ReleaseAt;
            public IReadOnlyStat? CapWeSet;
            public float RestoreTimer;
            public bool WaitingForRestoreSupply;
        }

        private static readonly Dictionary<Ship, RepairZoneEffect> _payer = new();
        private readonly Dictionary<Ship, Tracked> _applied = new();
        private readonly List<Ship> _pendingRelease = new();
        private LiteralStatValue? _maxRepair;
        private float _elapsed;
        private bool _zoneOn;

        public bool IsActive { get; private set; }
        public float Radius => AreaEffect != null ? AreaEffect.Radius : 0f;
        public ShipController? OwnController => AreaEffect != null ? AreaEffect.ShipController : null;

        public override void FixedUpdate()
        {
            if (AreaEffect == null || !Active)
            {
                StopZone();
                return;
            }

            _elapsed += Time.fixedDeltaTime;
            float interval = NetworkServer.active ? TickInterval : Mathf.Min(TickInterval, ClientTickInterval);
            if (_elapsed < interval)
                return;

            IsActive = RepairAmmoFilter == null || GetSupplySource(RepairAmmoFilter) != null;
            // Clients mirror the cap even when their supply count lags behind.
            _zoneOn = IsActive || !NetworkServer.active;
            Targets.RemoveWhere(ship => ship == null);
            ReleaseExpiredShips();
            if (_zoneOn)
                base.FixedUpdate();
            _elapsed = 0f;
        }

        private void OnDisable() => StopZone();

        private void StopZone()
        {
            IsActive = _zoneOn = false;
            _elapsed = 0f;
            if (_applied.Count > 0)
                ReleaseExpiredShips();
        }

        private void ReleaseExpiredShips()
        {
            foreach (var entry in _applied)
            {
                if (!_zoneOn || !entry.Key || entry.Value.ReleaseAt <= Time.time)
                    _pendingRelease.Add(entry.Key);
            }
            foreach (Ship ship in _pendingRelease)
                ClearEffect(ship);
            _pendingRelease.Clear();
        }

        public override void Enter(MonoBehaviour target)
        {
            base.Enter(target);
            if (target is Ship ship && _applied.TryGetValue(ship, out Tracked tracked))
                tracked.ReleaseAt = null;
        }

        public override void Exit(MonoBehaviour target)
        {
            base.Exit(target);
            if (target is not Ship ship || !_applied.TryGetValue(ship, out Tracked tracked))
                return;

            if (NetworkServer.active)
                ClearEffect(ship);
            else
                tracked.ReleaseAt ??= Time.time + ClientReleaseDelay;
        }

        public override void ApplyEffect(Ship ship)
        {
            if (_zoneOn && !_applied.ContainsKey(ship))
                TargetFixedUpdate(ship);
        }

        public override void TargetFixedUpdate(Ship ship)
        {
            if (ship == null)
                return;

            if (ship.Hull == null || ship.Controller == null || ship.Controller.DCDispatcher == null)
            {
                ClearEffect(ship);
                return;
            }

            bool entering = !_applied.TryGetValue(ship, out Tracked tracked);
            if (entering)
            {
                tracked = new Tracked();
                _applied.Add(ship, tracked);
                if (ComponentRepairRateBonus > 0f)
                    ship.AddStatModifier(this, new StatModifier(RateStat, 0f, Mathf.Clamp01(ComponentRepairRateBonus)));
                Log(ship, "entered zone");
            }

            // Undocking clears the cap even if the ship is still inside this zone.
            if (EnsureCap(ship, tracked) || entering)
                ship.Controller.DCDispatcher.ForceUpdate();

            if (!NetworkServer.active)
                return;

            // Keep the baseline current while another overlapping zone pays.
            float gained = TrackRepairs(ship, tracked);
            if (entering || !IsPayer(ship))
                return;

            Charge(ship, gained);
            RefillRestores(ship, tracked);
        }

        private bool EnsureCap(Ship ship, Tracked tracked)
        {
            float value = Mathf.Clamp01(ComponentMaxRepair);
            if (value <= 0f || ship.Controller.DockedWith != null || ship.Hull.ComponentMaxRepair?.Value >= value)
                return false;

            if (_maxRepair == null || _maxRepair.Value != value)
                _maxRepair = new LiteralStatValue(StatTable.GetStatInfo(MaxRepairStatName, out _), value, 0f);

            ship.Hull.SetDockedStationRepairStat(_maxRepair);
            tracked.CapWeSet = _maxRepair;
            return true;
        }

        public override void ClearEffect(Ship ship)
        {
            if (!_applied.TryGetValue(ship, out Tracked tracked))
                return;

            _applied.Remove(ship);
            if (_payer.TryGetValue(ship, out RepairZoneEffect payer) && payer == this)
                _payer.Remove(ship);
            if (ship == null)
                return;

            // Preserve a station's or another zone's cap and the original repair floor.
            BaseHull hull = ship.Hull;
            if (hull != null && tracked.CapWeSet != null && ReferenceEquals(hull.ComponentMaxRepair, tracked.CapWeSet))
                hull.SetDockedStationRepairStat(null);

            ship.RemoveStatModifier(this, RateStat);
            if (ship.Controller != null && ship.Controller.DCDispatcher != null)
                ship.Controller.DCDispatcher.ForceUpdate();
            Log(ship, "left zone");
        }

        // A zone that costs supplies takes over from a free one, so overlap can't make repair free.
        private bool IsPayer(Ship ship)
        {
            if (_payer.TryGetValue(ship, out RepairZoneEffect other)
                && other != null && other != this
                && other.isActiveAndEnabled && other._applied.ContainsKey(ship)
                && (other.ChargesAnything || !ChargesAnything))
            {
                return false;
            }
            _payer[ship] = this;
            return true;
        }

        private static DCLockerComponent? SelectRestoreLocker(Ship ship)
        {
            DCLockerComponent? working = null;
            DCLockerComponent? destroyed = null;
            int mostMissing = 0;
            foreach (DCLockerComponent locker in ship.Hull.AllParts.Values.OfType<DCLockerComponent>())
            {
                if (locker.RestoreStorage == null || locker.RestoreCapacity <= 0)
                    continue;

                if (locker.IsDestroyed)
                {
                    if (destroyed == null || locker.RestoresRemaining > destroyed.RestoresRemaining)
                        destroyed = locker;
                    continue;
                }

                int missing = locker.RestoreCapacity - locker.RestoresRemaining;
                if (working == null || missing > mostMissing)
                {
                    working = locker;
                    mostMissing = missing;
                }
            }

            // Rebuild only when every eligible locker is destroyed.
            if (working == null)
                return destroyed;
            return mostMissing > 0 ? working : null;
        }

        private void RefillRestores(Ship ship, Tracked tracked)
        {
            if (SecondsPerRestore <= 0f)
                return;

            tracked.RestoreTimer = Mathf.Min(tracked.RestoreTimer + _elapsed, SecondsPerRestore);
            if (tracked.RestoreTimer < SecondsPerRestore)
                return;

            DCLockerComponent? locker = SelectRestoreLocker(ship);
            if (locker == null)
            {
                tracked.RestoreTimer = 0f;
                return;
            }

            int cost = RestoreFilter == null ? 0 : Mathf.Max(0, SupplyPerRestore);
            IMagazine? source = cost > 0 ? GetSupplySource(RestoreFilter, cost) : null;
            if (cost > 0 && source == null)
            {
                if (!tracked.WaitingForRestoreSupply)
                    Log(ship, $"waiting for {cost} units of {RestoreFilter?.name}");
                tracked.WaitingForRestoreSupply = true;
                return;
            }

            if (locker.IsDestroyed)
            {
                locker.UnDestroy();
                ship.Controller.DCDispatcher.ForceUpdate();
            }
            else if (locker.RestoreStorage.DepositItems(GeneralItem.Restore, 1) != 1)
                return;

            source?.Withdraw((uint)cost);
            tracked.RestoreTimer = 0f;
            tracked.WaitingForRestoreSupply = false;
            Log(ship, $"serviced {locker.name}, cost {cost} supply");
        }

        private BaseFilter? RestoreFilter => RestoreAmmoFilter != null ? RestoreAmmoFilter : RepairAmmoFilter;

        private bool ChargesAnything => RepairAmmoFilter != null || (RestoreAmmoFilter != null && SupplyPerRestore > 0);

        // Like AGMLIB's GetAmmoSource, but the magazine must hold at least minAmount.
        private IMagazine? GetSupplySource(BaseFilter? filter, int minAmount = 1)
        {
            AmmoFeeder? feed = AreaEffect.Ship?.AmmoFeed;
            if (filter == null || feed == null)
                return null;
            foreach (IMunition ammo in feed.AllAmmoTypes)
            {
                if (ammo == null || !filter.IsAmmoCompatible(ammo))
                    continue;
                IMagazine source = feed.GetAmmoSource(ammo);
                if (source != null && source.QuantityAvailable >= minAmount)
                    return source;
            }
            return null;
        }

        private float TrackRepairs(Ship ship, Tracked tracked)
        {
            if (RepairAmmoFilter == null || SupplyPerHP <= 0f)
            {
                tracked.PartHealth = null;
                return 0f;
            }

            var health = tracked.PartHealth ??= new Dictionary<HullPart, float>();
            float gained = 0f;
            foreach (HullPart part in ship.Hull.AllParts.Values)
            {
                // A rebuilt part starts a new baseline. Restores are billed separately.
                if (part.IsDestroyed)
                {
                    health.Remove(part);
                    continue;
                }
                float now = part.CurrentHealth;
                if (health.TryGetValue(part, out float before) && now > before)
                    gained += now - before;
                health[part] = now;
            }
            return gained;
        }

        private void Charge(Ship ship, float gained)
        {
            if (gained <= 0f)
                return;
            IMagazine? source = GetSupplySource(RepairAmmoFilter);
            if (source == null)
                return;
            // AGMLIB's DiscreteReload withdraws whole units and carries the fraction over.
            // Capped at the stock, so it never asks for more than is there.
            float available = Mathf.Max(0, source.QuantityAvailable);
            uint taken = DiscreteReload(Mathf.Min(gained * SupplyPerHP, available), source);
            Log(ship, $"restored {gained:F1} HP, withdrew {taken} supply");
        }

        private void Log(Ship ship, string message)
        {
            if (VerboseLog)
            {
                Debug.Log($"[RepairZone] {ship.name}: {message} (server={NetworkServer.active})");
            }
        }
    }
}
