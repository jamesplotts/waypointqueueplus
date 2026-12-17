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

        private readonly Dictionary<string, float> _lastCheckTimeByLocoId = [];
        private readonly Dictionary<string, float> _lastRerouteTimeByLocoId = [];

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

                if (freshReversals < summary.Reversals)
                {
                    _lastRerouteTimeByLocoId[loco.id] = now;
                    reason = $"direct route opened ({summary.Reversals} → {freshReversals} reversals)";
                    return true;
                }

                if (freshReversals == summary.Reversals && freshDist + MinDistanceImprovementMeters < summary.DistanceMeters)
                {
                    _lastRerouteTimeByLocoId[loco.id] = now;
                    reason = $"shorter route opened ({summary.DistanceMeters:0} m → {freshDist:0} m)";
                    return true;
                }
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

        public void Forget(string locoId)
        {
            if (string.IsNullOrEmpty(locoId)) return;
            _lastCheckTimeByLocoId.Remove(locoId);
            _lastRerouteTimeByLocoId.Remove(locoId);
        }

        public void ClearAll()
        {
            _lastCheckTimeByLocoId.Clear();
            _lastRerouteTimeByLocoId.Clear();
        }
    }
}
