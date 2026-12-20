using System;
using System.Collections.Generic;
using System.Linq;
using Game.Messages;
using HarmonyLib;
using Model;
using Model.AI;
using Track;
using Track.Search;
using UnityEngine;

namespace WaypointQueue.Services
{
    /// <summary>
    /// Switch-fight protection for Auto Engineer trains.
    ///
    /// When two AE trains need opposite positions on the same switch while both are
    /// within throwing range, vanilla Auto Engineer lets them fight: each planner
    /// re-throws the switch every tick, and whichever train is on the points gets
    /// diverted down the other train's branch ("Not on current route, rebuilding").
    ///
    /// This registry gives the first train within throwing range (the claimant)
    /// priority: other trains are held — the AE planner waits exactly as it does for
    /// an occupied switch — until the claimant passes the switch, finishes/cancels
    /// its route, leaves the area, expires, or is gone. Manual switch throws and CTC
    /// interlockings are unaffected.
    /// </summary>
    internal static class SwitchClaimRegistry
    {
        // Vanilla AE throws switches within 150 m (Vector3 distance); only claim/block within that window.
        private const float ThrowRangeMeters = 155f;

        // Release if the claimant moves beyond throwing range.
        private const float ReleaseRadiusMeters = 170f;

        // Backstop for the pathological case: a claimant stopped dead on the approach
        // would otherwise hold the switch forever.
        private static readonly TimeSpan ClaimTtl = TimeSpan.FromSeconds(90);

        // Throttle for "held" / "released" log lines (the AE re-checks about twice a second).
        private static readonly TimeSpan BlockLogInterval = TimeSpan.FromSeconds(10);

        private static readonly AccessTools.FieldRef<AutoEngineerPlanner, Orders> OrdersField =
            AccessTools.FieldRefAccess<AutoEngineerPlanner, Orders>("_orders");

        private static readonly AccessTools.FieldRef<AutoEngineerPlanner, List<RouteSearch.Step>> RouteField =
            AccessTools.FieldRefAccess<AutoEngineerPlanner, List<RouteSearch.Step>>("_route");

        private static readonly AccessTools.FieldRef<AutoEngineerPlanner, int> StartStepField =
            AccessTools.FieldRefAccess<AutoEngineerPlanner, int>("_startStepIndex");

        private static readonly Func<AutoEngineerPlanner, TrackNode, bool> IsInFutureStepDelegate =
            CreateIsInFutureStepDelegate();

        private static Func<AutoEngineerPlanner, TrackNode, bool> CreateIsInFutureStepDelegate()
        {
            try
            {
                var mi = AccessTools.Method(typeof(AutoEngineerPlanner), "IsInFutureStep", new[] { typeof(TrackNode) });
                return mi != null ? AccessTools.MethodDelegate<Func<AutoEngineerPlanner, TrackNode, bool>>(mi) : null;
            }
            catch
            {
                return null;
            }
        }

        private sealed class Claim
        {
            // Direct reference is fine: Car is a MonoBehaviour, so a destroyed
            // locomotive compares == null (Unity overload) and the "gone" path fires.
            public readonly BaseLocomotive Loco;
            public readonly string LocoName;
            public readonly DateTime ClaimedAtUtc;

            public Claim(BaseLocomotive loco, string locoName)
            {
                Loco = loco;
                LocoName = locoName;
                ClaimedAtUtc = DateTime.UtcNow;
            }
        }

        private static readonly Dictionary<string, Claim> Claims = new Dictionary<string, Claim>();
        private static readonly Dictionary<string, DateTime> LastBlockLogUtc = new Dictionary<string, DateTime>();
        private static readonly Dictionary<string, DateTime> LastReleaseLogUtc = new Dictionary<string, DateTime>();

        /// <summary>Drop all claims (new map loaded, mod unloading).</summary>
        public static void Clear()
        {
            Claims.Clear();
            LastBlockLogUtc.Clear();
            LastReleaseLogUtc.Clear();
        }

        /// <summary>
        /// True if either end of the train is within vanilla Auto Engineer's switch-throwing radius.
        /// </summary>
        public static bool IsWithinThrowRange(Location locationF, Location locationR, Vector3 switchPosition)
        {
            try
            {
                Graph graph = Graph.Shared;
                if (graph == null)
                    return false;
                float front = Vector3.Distance(graph.GetPosition(locationF), switchPosition);
                float rear = Vector3.Distance(graph.GetPosition(locationR), switchPosition);
                return Mathf.Min(front, rear) <= ThrowRangeMeters;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// True if <paramref name="loco"/> may throw <paramref name="switchNode"/> now.
        /// False means another AE train claimed the switch and still actively needs it;
        /// the caller's planner then waits for the switch like it does for an occupied one.
        /// </summary>
        public static bool AllowSwitchThrow(TrackNode switchNode, BaseLocomotive loco, Vector3 switchPosition)
        {
            if (loco == null || switchNode == null || string.IsNullOrEmpty(switchNode.id))
            {
                return true;
            }

            string switchId = switchNode.id;
            Claims.TryGetValue(switchId, out Claim claim);

            if (claim == null)
            {
                Claims[switchId] = new Claim(loco, loco.DisplayName);
                return true;
            }

            if (ReferenceEquals(claim.Loco, loco))
            {
                // Keep the original ClaimedAtUtc so the 90 s TTL backstop still expires
                // if this train gets stuck before clearing the switch.
                return true;
            }

            BaseLocomotive holder = claim.Loco;

            if (holder == null || holder.IsInBardo)
            {
                Log($"Switch claim on {switchId} released: '{claim.LocoName}' is gone.");
                Claims[switchId] = new Claim(loco, loco.DisplayName);
                return true;
            }

            if (!IsHolderStillUsingSwitch(holder, switchNode))
            {
                // Claimant already passed the switch, finished/canceled its waypoint, or stopped.
                // (If its trailing consist is still physically on the points, vanilla CanSetSwitch
                // returns Occupied and holds the requester until the tail clears.)
                Claims[switchId] = new Claim(loco, loco.DisplayName);
                LogReleasedThrottled(switchId, claim.LocoName, "no longer on route");
                return true;
            }

            float holderDistance = DistanceToSwitch(holder, switchPosition);
            if (holderDistance > ReleaseRadiusMeters)
            {
                Claims[switchId] = new Claim(loco, loco.DisplayName);
                LogReleasedThrottled(switchId, claim.LocoName, $"{holderDistance:0} m away");
                return true;
            }

            if (DateTime.UtcNow - claim.ClaimedAtUtc > ClaimTtl)
            {
                Log($"Switch claim on {switchId} expired ({ClaimTtl.TotalSeconds:0} s): '{claim.LocoName}' has not cleared it.");
                Claims[switchId] = new Claim(loco, loco.DisplayName);
                return true;
            }

            LogBlockedThrottled(switchId, claim.LocoName, loco.DisplayName, holderDistance);
            return false;
        }

        private static bool IsHolderStillUsingSwitch(BaseLocomotive holder, TrackNode switchNode)
        {
            try
            {
                AutoEngineerPlanner planner = holder.AutoEngineerPlanner;
                if (planner == null)
                    return false;

                Orders orders = OrdersField(planner);
                if (orders.Mode != AutoEngineerMode.Waypoint || !orders.Waypoint.HasValue || orders.MaxSpeedMph <= 0)
                    return false;

                List<RouteSearch.Step> route = RouteField(planner);
                int startIdx = StartStepField(planner);
                if (route == null || route.Count == 0 || startIdx >= route.Count)
                    return false;

                if (IsInFutureStepDelegate != null)
                {
                    return IsInFutureStepDelegate(planner, switchNode);
                }

                for (int i = Math.Max(0, startIdx); i < route.Count; i++)
                {
                    if (route[i].Node == switchNode)
                        return true;
                }
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static float DistanceToSwitch(BaseLocomotive loco, Vector3 switchPosition)
        {
            try
            {
                Graph graph = Graph.Shared;
                if (graph == null)
                {
                    return 0f;
                }
                List<Car> coupled = loco.EnumerateCoupled().ToList();
                if (coupled.Count > 0)
                {
                    Car first = coupled[0];
                    Car last = coupled[coupled.Count - 1];
                    float d1 = Vector3.Distance(graph.GetPosition(first.LocationF), switchPosition);
                    float d2 = Vector3.Distance(graph.GetPosition(first.LocationR), switchPosition);
                    float d3 = Vector3.Distance(graph.GetPosition(last.LocationF), switchPosition);
                    float d4 = Vector3.Distance(graph.GetPosition(last.LocationR), switchPosition);
                    return Mathf.Min(Mathf.Min(d1, d2), Mathf.Min(d3, d4));
                }
                float front = Vector3.Distance(graph.GetPosition(loco.LocationF), switchPosition);
                float rear = Vector3.Distance(graph.GetPosition(loco.LocationR), switchPosition);
                return Mathf.Min(front, rear);
            }
            catch (Exception)
            {
                return 0f;
            }
        }

        private static void LogBlockedThrottled(string switchId, string holderName, string requesterName, float holderDistance)
        {
            DateTime now = DateTime.UtcNow;
            if (LastBlockLogUtc.TryGetValue(switchId, out DateTime last) && now - last < BlockLogInterval)
            {
                return;
            }
            LastBlockLogUtc[switchId] = now;
            Log($"Holding '{requesterName}' at switch {switchId}: '{holderName}' still needs it ({holderDistance:0} m away).");
        }

        private static void LogReleasedThrottled(string switchId, string holderName, string reason)
        {
            DateTime now = DateTime.UtcNow;
            if (LastReleaseLogUtc.TryGetValue(switchId, out DateTime last) && now - last < BlockLogInterval)
            {
                return;
            }
            LastReleaseLogUtc[switchId] = now;
            ModLocator.Loader?.LogDebug($"Switch claim on {switchId} released: '{holderName}' ({reason}).");
        }

        private static void Log(string message)
        {
            try
            {
                ModLocator.Loader?.Log(message);
            }
            catch (Exception)
            {
                // Logging must never break the game.
            }
        }
    }
}