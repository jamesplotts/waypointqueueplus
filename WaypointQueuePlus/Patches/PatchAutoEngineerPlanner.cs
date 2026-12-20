using HarmonyLib;
using Model;
using Model.AI;
using System;
using System.Collections.Generic;
using Track;
using Track.Search;
using UnityEngine;

namespace WaypointQueue
{
    [HarmonyPatch(typeof(AutoEngineerPlanner))]
    internal class PatchAutoEngineerPlanner
    {
        private const float HighSpeedMphThreshold = 35f;
        private const float HighSpeedWaypointRadiusMeters = 25f;

        // Switch-fight protection: hold a train that wants to throw a switch another
        // Auto Engineer train has claimed and not yet cleared. Runs as a Postfix after
        // vanilla's own guards (MaxSpeedMph > 0, not stopped at station, no signal/flare
        // blocker) and only within vanilla's switch-throwing radius (~150 m) so distant
        // or stopped trains never claim switches or stall yards.
        [HarmonyPostfix]
        [HarmonyPatch("CanSetSwitchAtStep")]
        private static void CanSetSwitchAtStepPostfix(
            int stepIndex,
            Location locationF,
            Location locationR,
            ref bool __result,
            BaseLocomotive ____locomotive,
            List<RouteSearch.Step> ____route)
        {
            try
            {
                if (!__result || ____locomotive == null || ____route == null)
                    return;
                if (stepIndex < 0 || stepIndex >= ____route.Count)
                    return;

                RouteSearch.Step step = ____route[stepIndex];
                TrackNode switchNode = step.Node;
                if (switchNode == null || switchNode.IsCTCSwitch)
                    return; // CTC interlockings are handled by the game itself

                if (!Services.SwitchClaimRegistry.IsWithinThrowRange(locationF, locationR, step.Position))
                    return;

                if (!Services.SwitchClaimRegistry.AllowSwitchThrow(switchNode, ____locomotive, step.Position))
                {
                    __result = false;
                }
            }
            catch (Exception ex)
            {
                ModLocator.Loader?.LogError($"Switch-claim check failed: {ex}");
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch("CheckWaypointArrival")]
        private static void CheckWaypointArrivalPostfix(
            AutoEngineerPlanner __instance,
            OrderWaypoint waypoint,
            ref WaypointArrival __result,
            BaseLocomotive ____locomotive,
            Graph ____graph,
            ref Location? ____routeTargetLocation
        )
        {
            try
            {

                if (__result == WaypointArrival.Arrived)
                    return;

                if (____locomotive == null)
                    return;

                if (!WaypointQueueController.Shared.TryGetActiveWaypointFor(____locomotive, out ManagedWaypoint managed))
                    return;

                if (managed.StopAtWaypoint || managed.WaypointTargetSpeed <= 0)
                    return;

                float speedMph = ____locomotive.VelocityMphAbs;
                if (speedMph < HighSpeedMphThreshold)
                    return;

                if (!____routeTargetLocation.HasValue || ____graph == null)
                    return;

                Location targetLoc = ____routeTargetLocation.Value;

                float bestDistance;
                try
                {
                    Location locF = ____locomotive.LocationF;
                    Location locR = ____locomotive.LocationR;

                    float dF = Mathf.Abs(____graph.GetDistanceBetweenClose(targetLoc, locF));
                    float dR = Mathf.Abs(____graph.GetDistanceBetweenClose(targetLoc, locR));
                    bestDistance = Mathf.Min(dF, dR);
                }
                catch (Exception ex)
                {
                    ModLocator.Loader.LogError($"High-speed waypoint distance calc failed: {ex}");
                    return;
                }

                if (bestDistance <= HighSpeedWaypointRadiusMeters)
                {
                    __result = WaypointArrival.Arrived;
                }
            }
            catch (Exception ex)
            {
                ModLocator.Loader.LogError($"IsWaypointSatisfiedPostfix failed: {ex}");
            }
        }
    }
}