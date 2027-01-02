using HarmonyLib;
using Model;
using Model.AI;
using System;
using System.Collections.Generic;
using System.Linq;
using Track;
using Track.Search;
using UI.Waypoints;
using WaypointQueue.Services;
using WaypointQueue.UI;

namespace WaypointQueue.Patches
{
    /// <summary>
    /// Updates the Auto Engineer waypoint placement picker to preview the locomotive's
    /// projected future consist length after earlier queued cuts and couplings.
    /// Adapted from QbanRambo's Train Orders (PickerForecast.cs — MIT License).
    /// </summary>
    [HarmonyPatch(typeof(AutoEngineerDestinationPicker), "RefreshConsist")]
    internal static class PatchDestinationPickerForecast
    {
        private static bool _loggedError;

        private static void Postfix(BaseLocomotive ____locomotive, List<Car> ____consist, ref float ____trainLength)
        {
            try
            {
                if (____locomotive == null || ____consist == null)
                    return;

                if (WaypointWindow.Shared == null || !WaypointWindow.Shared.IsVisible)
                    return;

                if (ModLocator.Settings != null && !ModLocator.Settings.EnablePickerLengthForecast)
                    return;

                List<Car> projected = ConsistForecastService.GetProjectedConsist(____locomotive);
                if (projected == null || projected.Count == 0)
                    return;

                ____consist.Clear();
                ____consist.AddRange(projected);
                ____trainLength = AutoEngineerPlanner.CalculateTotalLength(____consist);
            }
            catch (Exception ex)
            {
                if (_loggedError) return;
                _loggedError = true;
                ModLocator.Loader?.LogError(ex, "PatchDestinationPickerForecast failed");
            }
        }
    }

    /// <summary>
    /// Allows the Auto Engineer waypoint picker to commit a coupling order on a car the locomotive
    /// is already sitting up against (when vanilla's posed route planner refuses with
    /// "Already positioned at waypoint."). Waypoint Queue Plus then automatically backs off a few
    /// meters and couples cleanly instead of refusing the click.
    /// </summary>
    [HarmonyPatch(typeof(AutoEngineerDestinationPicker))]
    internal static class PatchDestinationPickerAdjacentCouple
    {
        private static bool IsAdjacentUncoupledCar(BaseLocomotive loco, (Car car, Car.End end)? carInfo)
        {
            if (loco == null || !carInfo.HasValue || carInfo.Value.car == null)
                return false;
            return !loco.EnumerateCoupled().Contains(carInfo.Value.car);
        }

        private static bool IsAlreadyPositionedMessage(string text)
        {
            return !string.IsNullOrEmpty(text)
                && text.IndexOf("Already positioned at waypoint", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        [HarmonyPostfix]
        [HarmonyPatch("RebuildRoutePreview")]
        private static void RebuildRoutePreviewPostfix(
            AutoEngineerDestinationPicker __instance,
            BaseLocomotive ____locomotive,
            (Car car, Car.End end)? ____currentCarInfo,
            ref bool ____routeRefused,
            ref bool ____poseKnown,
            ref string ____routeSummary)
        {
            try
            {
                if (!____routeRefused || !IsAlreadyPositionedMessage(____routeSummary))
                    return;
                if (!IsAdjacentUncoupledCar(____locomotive, ____currentCarInfo))
                    return;

                ____routeRefused = false;
                ____poseKnown = true;
                ____routeSummary = "Will back off and couple";
                Traverse tr = Traverse.Create(__instance);
                tr.Method("ApplyFootprintColor").GetValue();
                tr.Method("UpdatePrompt").GetValue();
            }
            catch (Exception ex)
            {
                ModLocator.Loader?.LogDebug($"PatchDestinationPickerAdjacentCouple.RebuildRoutePreviewPostfix error: {ex.Message}");
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch("TryDerivePlacementForCommit")]
        private static void TryDerivePlacementForCommitPostfix(
            BaseLocomotive ____locomotive,
            (Car car, Car.End end)? ____currentCarInfo,
            ref PlacementResult placement,
            ref string refusal,
            ref bool __result)
        {
            try
            {
                if (__result || !IsAlreadyPositionedMessage(refusal))
                    return;
                if (!IsAdjacentUncoupledCar(____locomotive, ____currentCarInfo))
                    return;
                if (placement.Outcome != PlacementOutcome.Complete)
                    return;

                refusal = null;
                __result = true;
            }
            catch (Exception ex)
            {
                ModLocator.Loader?.LogDebug($"PatchDestinationPickerAdjacentCouple.TryDerivePlacementForCommitPostfix error: {ex.Message}");
            }
        }
    }
}
