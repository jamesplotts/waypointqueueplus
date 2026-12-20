using Model;
using System;
using System.Collections.Generic;
using System.Linq;
using WaypointQueue.Model;
using WaypointQueue.Services;
using WaypointQueue.State;

namespace WaypointQueue
{
    /// <summary>
    /// Stable public cooperation API exposed by Waypoint Queue Plus so other mods (especially Conductor)
    /// can query queues, coordinate meets, list saved routes, and hand off layup/startup routes cleanly.
    /// </summary>
    public static class WaypointQueuePlusApi
    {
        public static bool IsAvailable => ModStateManager.Shared != null && WaypointQueueController.Shared != null;

        /// <summary>
        /// Returns up to <paramref name="maxCount"/> upcoming queued waypoint location strings for a locomotive
        /// (starting after the currently active waypoint, or from index 0 if none is active).
        /// </summary>
        public static string[] GetQueuedLocationStrings(BaseLocomotive loco, int maxCount = 3)
        {
            if (loco == null || ModStateManager.Shared == null || maxCount <= 0)
                return Array.Empty<string>();
            if (!ModStateManager.Shared.LocoWaypointStates.TryGetValue(loco.id, out LocoWaypointState state))
                return Array.Empty<string>();
            if (state.Waypoints == null || state.Waypoints.Count == 0)
                return Array.Empty<string>();

            int startIndex = state.UnresolvedWaypoint != null
                && state.Waypoints[0].Id == state.UnresolvedWaypoint.Id
                ? 1
                : 0;
            var result = new List<string>(Math.Min(maxCount, state.Waypoints.Count));
            for (int i = startIndex; i < state.Waypoints.Count; i++)
            {
                var wp = state.Waypoints[i];
                if (!string.IsNullOrEmpty(wp.LocationString))
                {
                    result.Add(wp.LocationString);
                    if (result.Count >= maxCount)
                        break;
                }
            }
            return result.ToArray();
        }

        /// <summary>
        /// True if this locomotive is currently taking a siding or holding for an oncoming Conductor train.
        /// </summary>
        public static bool IsYieldingToConductor(BaseLocomotive loco)
        {
            if (loco == null || ModLocator.ServiceProvider == null)
                return false;
            var meet = ModLocator.ServiceProvider.GetService<ConductorMeetService>();
            return meet != null && meet.IsYielding(loco.id);
        }

        /// <summary>
        /// Returns the Conductor locomotive ID that <paramref name="loco"/> is yielding for, or empty string.
        /// </summary>
        public static string GetYieldingForLocoId(BaseLocomotive loco)
        {
            if (loco == null || ModLocator.ServiceProvider == null)
                return string.Empty;
            var meet = ModLocator.ServiceProvider.GetService<ConductorMeetService>();
            return meet?.GetActiveYield(loco.id)?.ConductorLocoId ?? string.Empty;
        }

        /// <summary>
        /// True if this locomotive currently has any queued waypoints in Waypoint Queue Plus.
        /// </summary>
        public static bool HasActiveQueue(BaseLocomotive loco)
        {
            if (loco == null || ModStateManager.Shared == null)
                return false;
            return ModStateManager.Shared.LocoWaypointStates.TryGetValue(loco.id, out var s)
                && s.Waypoints != null && s.Waypoints.Count > 0;
        }

        /// <summary>
        /// Returns all saved WQP routes as (RouteId, DisplayLabel) pairs, sorted by section then name.
        /// </summary>
        public static List<KeyValuePair<string, string>> GetSavedRoutes()
        {
            var list = new List<KeyValuePair<string, string>>();
            if (ModStateManager.Shared == null)
                return list;

            foreach (var r in ModStateManager.Shared.Routes.Values
                .OrderBy(r => r.Section ?? "", StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Name ?? "", StringComparer.OrdinalIgnoreCase))
            {
                string label = string.IsNullOrEmpty(r.Section) ? r.Name : $"[{r.Section}] {r.Name}";
                list.Add(new KeyValuePair<string, string>(r.Id, label));
            }
            return list;
        }

        /// <summary>
        /// Starts a saved WQP route for a Conductor locomotive (pausing Conductor while the route runs).
        /// When <paramref name="resumeConductorWhenDone"/> is true, WQP automatically re-enables Conductor
        /// once the route completes.
        /// </summary>
        public static bool StartRouteForConductor(BaseLocomotive loco, string routeId, bool resumeConductorWhenDone)
        {
            if (loco == null || string.IsNullOrEmpty(routeId) || !IsAvailable)
                return false;

            RouteDefinition route = RouteRegistry.GetById(routeId);
            if (route == null || route.Waypoints == null || route.Waypoints.Count == 0)
                return false;

            // Ensure Conductor is paused so its guard does not reject the handoff.
            ConductorBridge.PauseConductor(loco);

            // Clear any leftover Conductor AE waypoint and ensure Waypoint mode so the route starts cleanly.
            var aeService = ModLocator.ServiceProvider?.GetService<AutoEngineerService>();
            if (aeService != null)
            {
                aeService.CancelActiveOrders(loco);
                var ordersHelper = aeService.GetOrdersHelper(loco);
                if (!aeService.IsInWaypointMode(ordersHelper))
                {
                    int mph = ordersHelper.Orders.MaxSpeedMph > 0 ? ordersHelper.Orders.MaxSpeedMph : 35;
                    ordersHelper.SetOrdersValue(Game.Messages.AutoEngineerMode.Waypoint, null, maxSpeedMph: mph, null, null);
                }
            }

            ModStateManager.Shared.RemoveLocoWaypointState(loco.id);
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            state.ResumeConductorWhenDone = resumeConductorWhenDone;
            state.IsPaused = false;
            state.PauseAfterCurrent = false;

            int added = 0;
            foreach (var rw in route.Waypoints)
            {
                if (rw.TryCopyForRoute(out ManagedWaypoint copy, loco: loco))
                {
                    state.Waypoints.Add(copy);
                    added++;
                }
            }

            if (added == 0)
                return false;

            ModStateManager.Shared.SaveLocoWaypointState(loco.id, state);
            WaypointQueueController.Shared.RestartCoroutine();
            ModLocator.Loader?.Log($"WQP API: started route '{route.Name}' ({added} waypoints) for Conductor loco {loco.Ident} (resume={resumeConductorWhenDone}).");
            return true;
        }
    }
}
