using HarmonyLib;
using UI.EngineControls;

namespace WaypointQueue
{
    [HarmonyPatch(typeof(AutoEngineerWaypointControls))]
    internal class PatchAutoEngineerWaypointControls
    {
        [HarmonyPostfix]
        [HarmonyPatch(nameof(AutoEngineerWaypointControls.DidClickStop))]
        static void DidClickStopPostfix(AutoEngineerWaypointControls __instance)
        {
            var loco = TrainController.Shared?.SelectedLocomotive;
            if (loco == null)
                return;

            if (ModLocator.Settings.StopButtonPausesQueue)
            {
                WaypointQueueController.Shared.SetPaused(loco.id, true);
            }
            else
            {
                WaypointQueueController.Shared.RemoveCurrentWaypoint(loco.id);
            }
        }
    }
}
