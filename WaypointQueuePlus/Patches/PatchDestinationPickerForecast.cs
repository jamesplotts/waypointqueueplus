using HarmonyLib;
using Model;
using Model.AI;
using System;
using System.Collections.Generic;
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
}
