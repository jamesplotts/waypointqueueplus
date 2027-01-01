using Game.Messages;
using HarmonyLib;
using Model;
using Model.AI;
using System.Collections.Generic;
using UI.Common;
using UI.EngineControls;
using WaypointQueue.Services;
using WaypointQueue.State;

namespace WaypointQueue
{
    [HarmonyPatch(typeof(AutoEngineerOrdersHelper))]
    internal class PatchAutoEngineerOrdersHelper
    {
        [HarmonyPrefix]
        [HarmonyPatch(nameof(AutoEngineerOrdersHelper.SetWaypointOrder))]
        static bool SetWaypointOrderPrefix(OrderWaypoint waypoint, int? maxSpeedMph, ref Car ____locomotive, ref AutoEngineerPersistence ____persistence)
        {
            return HandleSetWaypoint(waypoint, enableWaypointMode: true, maxSpeedMph: maxSpeedMph, ref ____locomotive, ref ____persistence);
        }


        [HarmonyPrefix]
        [HarmonyPatch(nameof(AutoEngineerOrdersHelper.SetWaypoint))]
        static bool SetWaypointPrefix(OrderWaypoint waypoint, ref Car ____locomotive, ref AutoEngineerPersistence ____persistence)
        {
            return HandleSetWaypoint(waypoint, enableWaypointMode: false, maxSpeedMph: null, ref ____locomotive, ref ____persistence);
        }

        private static bool HandleSetWaypoint(OrderWaypoint waypoint, bool enableWaypointMode, int? maxSpeedMph, ref Car ____locomotive, ref AutoEngineerPersistence ____persistence)
        {
            if (____locomotive is not BaseLocomotive loco)
            {
                return true;
            }

            OrderWaypoint? existingWaypoint = ____persistence.Orders.Waypoint;
            bool isAppendingWaypoint = ModLocator.Settings.Input.appendWaypointMode.IsPressed();
            bool isReplacingWaypoint = ModLocator.Settings.Input.replaceWaypointMode.IsPressed();
            bool isInsertingNext = ModLocator.Settings.Input.insertNextWaypointMode.IsPressed();

            bool isAnyModifierPressed = isAppendingWaypoint || isReplacingWaypoint || isInsertingNext;

            if (!isAnyModifierPressed && !ModLocator.Settings.UseLegacyHotkeyOptions)
            {
                isAppendingWaypoint = true;
                isAnyModifierPressed = true;
            }

            // Setting a waypoint without one of the modifiers will reset the locomotive's waypoint list
            if (!isAnyModifierPressed)
            {
                LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
                List<ManagedWaypoint> waypoints = state.Waypoints;
                if (waypoints.Count > 1)
                {
                    ModalAlertController.Present($"{loco.Ident} already has {waypoints.Count} waypoints.", "Are you sure you would like to overwrite the queue?\n\nThis cannot be undone.",
                    [
                        (true, "Overwrite"),
                        (false, "Cancel")
                    ], delegate (bool b)
                    {
                        if (b)
                        {
                            ModStateManager.Shared.RemoveLocoWaypointState(loco.id);
                            HandleAddingWaypoint(loco, existingWaypoint, waypoint, isReplacingWaypoint, isInsertingNext, enableWaypointMode, maxSpeedMph);
                        }
                    });
                }
                else
                {
                    ModStateManager.Shared.RemoveLocoWaypointState(loco.id);
                    HandleAddingWaypoint(loco, existingWaypoint, waypoint, isReplacingWaypoint, isInsertingNext, enableWaypointMode, maxSpeedMph);
                }
            }
            else
            {
                HandleAddingWaypoint(loco, existingWaypoint, waypoint, isReplacingWaypoint, isInsertingNext, enableWaypointMode, maxSpeedMph);
            }

            // Skip original since we need to manage waypoints to keep track of any orders that need to be resolved
            return false;
        }

        private static void HandleAddingWaypoint(BaseLocomotive loco, OrderWaypoint? existingWaypoint, OrderWaypoint newWaypoint, bool isReplacingWaypoint, bool isInsertingNext, bool enableWaypointMode, int? maxSpeedMph)
        {
            if (enableWaypointMode && !ConductorBridge.IsActivelyConducted(loco))
            {
                AutoEngineerService autoEngineerService = ModLocator.ServiceProvider.GetService<AutoEngineerService>();
                var ordersHelper = autoEngineerService.GetOrdersHelper(loco);
                if (ordersHelper.Mode != AutoEngineerMode.Waypoint || maxSpeedMph.HasValue || (ordersHelper.Orders.MaxSpeedMph == 0 && loco.HasFuel))
                {
                    // Avoid vanilla BuildCommand rounding a creeping Manual-mode engine (0.1–5 mph)
                    // into a permanent 5 mph waypoint speed limit, and recover if a previous stall left
                    // AE Waypoint max speed stuck at 0 mph.
                    int fallbackMph = WaypointQueueController.Shared != null
                        ? WaypointQueueController.Shared.GetPreferredSpeedMph(loco.id)
                        : 35;
                    int? speedToSet = maxSpeedMph ?? (ordersHelper.Orders.MaxSpeedMph > 0 ? ordersHelper.Orders.MaxSpeedMph : fallbackMph);
                    ordersHelper.SetOrdersValue(AutoEngineerMode.Waypoint, null, maxSpeedMph: speedToSet, null, null);
                }
            }

            // Always add the waypoint to the queue
            if (!string.IsNullOrEmpty(newWaypoint.LocationString))
            {
                WaypointQueueController.Shared.AddWaypoint(loco, newWaypoint, isReplacingWaypoint, isInsertingNext);
            }
        }

        [HarmonyPrefix]
        [HarmonyPatch(nameof(AutoEngineerOrdersHelper.ClearWaypoint))]
        static bool ClearWaypointPrefix(ref Car ____locomotive, ref AutoEngineerPersistence ____persistence)
        {
            WaypointResolver resolver = ModLocator.ServiceProvider.GetService<WaypointResolver>();
            if (WaypointQueueController.Shared.TryGetActiveWaypointFor((BaseLocomotive)____locomotive, out ManagedWaypoint waypoint))
            {
                resolver.CleanupBeforeRemovingWaypoint(waypoint);
            }
            return true;
        }
    }
}
