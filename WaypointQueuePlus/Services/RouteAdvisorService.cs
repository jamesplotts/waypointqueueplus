using Game.Messages;
using HarmonyLib;
using Model;
using Model.AI;
using System;
using System.Collections.Generic;
using System.Linq;
using Track;
using Track.Search;
using UI.EngineControls;
using UnityEngine;

namespace WaypointQueue.Services
{
    internal readonly struct RouteSummary
    {
        public readonly bool HasRoute;
        public readonly int Reversals;
        public readonly float DistanceMeters;
        public readonly float DistanceToFirstReversalMeters;
        public readonly float EtaMinutes;

        public RouteSummary(bool hasRoute, int reversals, float distanceMeters, float distanceToFirstReversalMeters, float etaMinutes)
        {
            HasRoute = hasRoute;
            Reversals = reversals;
            DistanceMeters = distanceMeters;
            DistanceToFirstReversalMeters = distanceToFirstReversalMeters;
            EtaMinutes = etaMinutes;
        }
    }

    /// <summary>
    /// Inspects Auto Engineer's active route for reversal/detour detection, distance/ETA display,
    /// and smart auto-rerouting when a temporary blockage (like another moving train) clears.
    /// </summary>
    internal class RouteAdvisorService
    {
        private static readonly AccessTools.FieldRef<AutoEngineerPlanner, List<RouteSearch.Step>> RouteField =
            AccessTools.FieldRefAccess<AutoEngineerPlanner, List<RouteSearch.Step>>("_route");

        private static readonly AccessTools.FieldRef<AutoEngineerPlanner, int> StartStepField =
            AccessTools.FieldRefAccess<AutoEngineerPlanner, int>("_startStepIndex");

        private static readonly AccessTools.FieldRef<AutoEngineerPlanner, Orders> OrdersField =
            AccessTools.FieldRefAccess<AutoEngineerPlanner, Orders>("_orders");

        private const float CheckIntervalSeconds = 5f;
        private const float MinDistanceBeforeReversalToReroute = 60f;
        private const float MinDistanceImprovementMeters = 120f;

        // Reroute storm guards: in busy yards the planner keeps finding marginally
        // "shorter" paths through the work zone on every replan, so reroutes need a
        // relative bar, two agreeing checks, and a per-waypoint cap.
        private const float MinImprovementFraction = 0.10f;
        private const float HysteresisToleranceMeters = 30f;
        private const int MaxReroutesPerWaypoint = 2;
        private const float OccupancyLookaheadMeters = 350f;

        private readonly Dictionary<string, float> _lastCheckTimeByLocoId = [];
        private readonly Dictionary<string, float> _lastRerouteTimeByLocoId = [];
        private readonly Dictionary<string, (int Reversals, float Distance)> _pendingRerouteByLocoId = [];
        private readonly Dictionary<string, int> _rerouteCountByLocoId = [];

        public List<RouteSearch.Step> GetRemainingSteps(BaseLocomotive loco)
        {
            if (loco == null || loco.AutoEngineerPlanner == null)
                return null;
            List<RouteSearch.Step> route = RouteField(loco.AutoEngineerPlanner);
            if (route == null || route.Count == 0)
                return null;
            int start = Mathf.Clamp(StartStepField(loco.AutoEngineerPlanner), 0, route.Count);
            if (start >= route.Count)
                return null;
            return route.GetRange(start, route.Count - start);
        }

        public RouteSummary GetRouteSummary(BaseLocomotive loco)
        {
            var steps = GetRemainingSteps(loco);
            if (steps == null || steps.Count == 0)
                return default;

            CountReversalsAndDistance(steps, out int reversals, out float totalDist, out float distToFirstRev);

            float maxMph = 25f;
            try
            {
                Orders orders = OrdersField(loco.AutoEngineerPlanner);
                if (orders.MaxSpeedMph > 0)
                    maxMph = orders.MaxSpeedMph;
            }
            catch { }

            // Conservative average speed (~75% of max speed, or current speed if faster)
            float avgMph = Mathf.Max(5f, maxMph * 0.75f);
            float avgMps = avgMph * 0.44704f;
            float etaMin = (totalDist / avgMps) / 60f + reversals * 0.5f;

            return new RouteSummary(true, reversals, totalDist, distToFirstRev, etaMin);
        }

        public static void CountReversalsAndDistance(IReadOnlyList<RouteSearch.Step> steps, out int reversals, out float totalDistance, out float distanceToFirstReversal)
        {
            reversals = 0;
            totalDistance = 0f;
            distanceToFirstReversal = float.MaxValue;
            if (steps == null || steps.Count == 0)
                return;

            ConsistEnd prevEnd = steps[0].LeadingEnd;
            StepDirection prevDir = steps[0].Direction;
            for (int i = 0; i < steps.Count; i++)
            {
                var s = steps[i];
                if (i > 0)
                {
                    bool reversed = s.LeadingEnd != prevEnd || s.Direction != prevDir;
                    if (reversed)
                    {
                        if (reversals == 0)
                            distanceToFirstReversal = totalDistance;
                        reversals++;
                    }
                    prevEnd = s.LeadingEnd;
                    prevDir = s.Direction;
                }
                totalDistance += Mathf.Max(0f, s.Distance);
            }
        }

        /// <summary>
        /// Checks whether a cleaner route (fewer reversals, or notably shorter without adding reversals)
        /// has opened up for a locomotive whose current AE route contains reversals.
        /// Prevents stale detours around moving trains (e.g. another train passing through a track at planning time).
        /// </summary>
        public bool ShouldSmartReroute(BaseLocomotive loco, AutoEngineerOrdersHelper ordersHelper, out string reason)
        {
            reason = null;
            if (!ModLocator.Settings.SmartDetourReroute)
                return false;
            if (loco == null || loco.AutoEngineerPlanner == null)
                return false;
            if (!ordersHelper.Orders.Waypoint.HasValue)
                return false;

            float now = Time.realtimeSinceStartup;
            if (_lastCheckTimeByLocoId.TryGetValue(loco.id, out float lastCheck) && now - lastCheck < CheckIntervalSeconds)
                return false;
            if (_lastRerouteTimeByLocoId.TryGetValue(loco.id, out float lastReroute) && now - lastReroute < 10f)
                return false;

            var summary = GetRouteSummary(loco);
            if (!summary.HasRoute || summary.Reversals <= 0)
                return false;

            // Only reroute if we haven't already entered the reversal maneuver.
            if (summary.DistanceToFirstReversalMeters < MinDistanceBeforeReversalToReroute)
                return false;

            // Cap reroutes per waypoint: a route that wants rerouting repeatedly is
            // oscillating, not improving (seen in busy yards: ~130 m "shorter" every
            // replan as the train crept through the work zone).
            _rerouteCountByLocoId.TryGetValue(loco.id, out int reroutesUsed);
            if (reroutesUsed >= MaxReroutesPerWaypoint)
                return false;

            _lastCheckTimeByLocoId[loco.id] = now;

            try
            {
                var coupled = loco.EnumerateCoupled().ToList();
                float trainLen = AutoEngineerPlanner.CalculateTotalLength(coupled);
                OrderWaypoint wpt = ordersHelper.Orders.Waypoint.Value;
                bool forward = ordersHelper.Orders.Forward;

                bool ok = AutoEngineerPlanner.TryPlanRoute(
                    loco,
                    coupled,
                    trainLen,
                    forward,
                    wpt,
                    Graph.Shared.Current,
                    out _,
                    out List<RouteSearch.Step> freshRoute,
                    out _,
                    out _,
                    out _);

                if (!ok || freshRoute == null || freshRoute.Count == 0)
                    return false;

                CountReversalsAndDistance(freshRoute, out int freshReversals, out float freshDist, out _);

                bool fewerReversals = freshReversals < summary.Reversals;
                float minImprovement = Mathf.Max(MinDistanceImprovementMeters, summary.DistanceMeters * MinImprovementFraction);
                bool notablyShorter = freshReversals == summary.Reversals
                    && freshDist + minImprovement < summary.DistanceMeters;

                if (!fewerReversals && !notablyShorter)
                {
                    _pendingRerouteByLocoId.Remove(loco.id);
                    return false;
                }

                // Hysteresis: the same candidate must hold on two consecutive checks
                // so one noisy replan can't trigger a reroute by itself.
                if (_pendingRerouteByLocoId.TryGetValue(loco.id, out var pending)
                    && pending.Reversals == freshReversals
                    && Mathf.Abs(pending.Distance - freshDist) <= HysteresisToleranceMeters)
                {
                    _pendingRerouteByLocoId.Remove(loco.id);
                    _rerouteCountByLocoId.TryGetValue(loco.id, out int used);
                    _rerouteCountByLocoId[loco.id] = used + 1;
                    _lastRerouteTimeByLocoId[loco.id] = now;
                    reason = fewerReversals
                        ? $"direct route opened ({summary.Reversals} → {freshReversals} reversals)"
                        : $"shorter route opened ({summary.DistanceMeters:0} m → {freshDist:0} m)";
                    return true;
                }

                _pendingRerouteByLocoId[loco.id] = (freshReversals, freshDist);
            }
            catch (Exception ex)
            {
                ModLocator.Loader?.LogDebug($"RouteAdvisorService probe failed for {loco.Ident}: {ex.Message}");
            }

            return false;
        }

        public static string FormatDistance(float meters)
        {
            if (meters <= 0f)
                return "";
            float miles = meters / 1609.344f;
            if (miles >= 0.25f)
                return $"{miles:0.0} mi";
            int feet = Mathf.RoundToInt(meters * 3.28084f);
            return $"{feet} ft";
        }

        public static string FormatEta(float etaMinutes)
        {
            if (etaMinutes < 1f)
                return "<1m";
            int total = Mathf.RoundToInt(etaMinutes);
            int hrs = total / 60;
            int mins = total % 60;
            return hrs > 0 ? $"{hrs}h {mins}m" : $"{mins}m";
        }

        /// <summary>
        /// Returns enemy cars sitting on the traversed portion of the first segments of this
        /// locomotive's active route. Cars in our own consist, cars coupled to a coupling target,
        /// and cars parked outside the traversed distance interval on the start/end segments
        /// (e.g. behind our train or past the waypoint) are excluded.
        /// </summary>
        public List<Car> FindEnemyCarsOnRouteHead(BaseLocomotive loco, OrderWaypoint? waypoint, float lookaheadMeters = OccupancyLookaheadMeters)
        {
            var found = new List<Car>();
            if (loco?.AutoEngineerPlanner == null || TrainController.Shared == null || Graph.Shared == null)
                return found;

            List<RouteSearch.Step> steps = GetRemainingSteps(loco);
            if (steps == null || steps.Count < 2)
                return found;

            var mine = new HashSet<Car>(loco.EnumerateCoupled()) { loco };
            var ignored = new HashSet<Car>(mine);

            Location? targetLoc = null;
            if (waypoint.HasValue)
            {
                try
                {
                    targetLoc = Graph.Shared.ResolveLocationString(waypoint.Value.LocationString);
                }
                catch { }

                if (waypoint.Value.WantsCouple
                    && !string.IsNullOrEmpty(waypoint.Value.CoupleToCarId)
                    && TrainController.Shared.TryGetCarForId(waypoint.Value.CoupleToCarId, out Car targetCar)
                    && targetCar != null)
                {
                    foreach (Car c in targetCar.EnumerateCoupled())
                        ignored.Add(c);
                    ignored.Add(targetCar);
                }
            }

            // Build traversed distance intervals [lo, hi] (measured from segment End.A) along each
            // segment in the lookahead window. Using intervals rather than whole TrackSegments avoids
            // falsely flagging cars parked behind our train or past the waypoint on long segments.
            var segIntervals = new Dictionary<TrackSegment, List<(float Lo, float Hi)>>();

            // Find the end of our consist closest to steps[1] so the first traversed interval starts
            // at our leading end instead of behind our train at steps[0].
            Vector3 firstTargetPos = steps[1].Position;
            Location? leadingEndLoc = FindClosestEndLocation(mine, firstTargetPos);

            float dist = 0f;
            for (int i = 1; i < steps.Count && dist < lookaheadMeters; i++)
            {
                RouteSearch.Step prev = steps[i - 1];
                RouteSearch.Step curr = steps[i];
                TrackSegment seg = curr.Location.segment;
                if (seg == null)
                {
                    dist += Mathf.Max(0f, curr.Distance);
                    continue;
                }

                float segLen = seg.GetLength();
                float currD = DistFromA(curr.Location, segLen);
                float startD;

                if (i == 1 && leadingEndLoc.HasValue && leadingEndLoc.Value.segment == seg)
                {
                    startD = DistFromA(leadingEndLoc.Value, segLen);
                }
                else if (prev.Location.segment == seg)
                {
                    startD = DistFromA(prev.Location, segLen);
                }
                else if (prev.Node != null && seg.a == prev.Node)
                {
                    startD = 0f;
                }
                else if (prev.Node != null && seg.b == prev.Node)
                {
                    startD = segLen;
                }
                else
                {
                    startD = currD <= segLen * 0.5f ? segLen : 0f;
                }

                float lo = Mathf.Min(startD, currD);
                float hi = Mathf.Max(startD, currD);
                if (!segIntervals.TryGetValue(seg, out var list))
                {
                    list = [];
                    segIntervals[seg] = list;
                }
                list.Add((lo, hi));

                dist += Mathf.Max(0f, curr.Distance);
            }

            if (segIntervals.Count == 0)
                return found;

            foreach (Car car in TrainController.Shared.Cars)
            {
                if (car == null || car.IsInBardo || ignored.Contains(car))
                    continue;

                if (!CarOverlapsIntervals(car, segIntervals))
                    continue;

                if (targetLoc.HasValue && car.LocationF.segment != null
                    && (Mathf.Abs(Graph.Shared.GetDistanceBetweenClose(car.LocationF, targetLoc.Value)) < 25f
                        || Mathf.Abs(Graph.Shared.GetDistanceBetweenClose(car.LocationR, targetLoc.Value)) < 25f))
                {
                    continue; // at the waypoint target itself
                }

                found.Add(car);
            }
            return found;
        }

        private static float DistFromA(Location loc, float segLen)
        {
            return loc.end == TrackSegment.End.A
                ? Mathf.Clamp(loc.distance, 0f, segLen)
                : Mathf.Clamp(segLen - loc.distance, 0f, segLen);
        }

        private static Location? FindClosestEndLocation(HashSet<Car> consist, Vector3 targetPos)
        {
            Location? best = null;
            float bestDistSq = float.MaxValue;
            foreach (Car c in consist)
            {
                if (c == null) continue;
                if (c.LocationF.IsValid)
                {
                    float d = (Graph.Shared.GetPosition(c.LocationF) - targetPos).sqrMagnitude;
                    if (d < bestDistSq) { bestDistSq = d; best = c.LocationF; }
                }
                if (c.LocationR.IsValid)
                {
                    float d = (Graph.Shared.GetPosition(c.LocationR) - targetPos).sqrMagnitude;
                    if (d < bestDistSq) { bestDistSq = d; best = c.LocationR; }
                }
            }
            return best;
        }

        private static bool CarOverlapsIntervals(Car car, Dictionary<TrackSegment, List<(float Lo, float Hi)>> segIntervals)
        {
            TrackSegment segF = car.LocationF.segment;
            TrackSegment segR = car.LocationR.segment;
            const float margin = 1.0f;

            if (segF != null && segF == segR)
            {
                if (!segIntervals.TryGetValue(segF, out var intervals))
                    return false;
                float segLen = segF.GetLength();
                float a = DistFromA(car.LocationF, segLen);
                float b = DistFromA(car.LocationR, segLen);
                float carLo = Mathf.Min(a, b);
                float carHi = Mathf.Max(a, b);
                foreach (var (lo, hi) in intervals)
                {
                    if (carHi >= lo - margin && carLo <= hi + margin)
                        return true;
                }
                return false;
            }

            if (segF != null && segIntervals.TryGetValue(segF, out var intervalsF))
            {
                float d = DistFromA(car.LocationF, segF.GetLength());
                foreach (var (lo, hi) in intervalsF)
                {
                    if (d >= lo - margin && d <= hi + margin)
                        return true;
                }
            }

            if (segR != null && segIntervals.TryGetValue(segR, out var intervalsR))
            {
                float d = DistFromA(car.LocationR, segR.GetLength());
                foreach (var (lo, hi) in intervalsR)
                {
                    if (d >= lo - margin && d <= hi + margin)
                        return true;
                }
            }

            return false;
        }

        public void Forget(string locoId)
        {
            if (string.IsNullOrEmpty(locoId)) return;
            _lastCheckTimeByLocoId.Remove(locoId);
            _lastRerouteTimeByLocoId.Remove(locoId);
            _pendingRerouteByLocoId.Remove(locoId);
            _rerouteCountByLocoId.Remove(locoId);
        }

        public void ClearAll()
        {
            _lastCheckTimeByLocoId.Clear();
            _lastRerouteTimeByLocoId.Clear();
            _pendingRerouteByLocoId.Clear();
            _rerouteCountByLocoId.Clear();
        }
    }
}
