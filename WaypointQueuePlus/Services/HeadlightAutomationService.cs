using Effects;
using Game.Messages;
using Game.State;
using KeyValue.Runtime;
using Model;
using Model.AI;
using System.Collections.Generic;

namespace WaypointQueue.Services
{
    /// <summary>
    /// Optional automatic headlight dimming/extinguishing during extended waits
    /// and restoration when moving toward the next waypoint.
    /// </summary>
    internal static class HeadlightAutomationService
    {
        private const string HeadlightKey = "headlight";
        private static readonly HashSet<string> DimmedLocoIds = [];

        internal static void ClearAll()
        {
            DimmedLocoIds.Clear();
        }

        internal static void OnWaitState(BaseLocomotive loco, ManagedWaypoint wp)
        {
            if (loco == null || wp == null || ModLocator.Settings == null || !ModLocator.Settings.AutoDimHeadlightsWhenWaiting)
                return;

            bool isLongWait = wp.WaitMode == ManagedWaypoint.WaitType.UntilMorning
                || wp.WaitMode == ManagedWaypoint.WaitType.UntilTomorrow
                || (wp.WaitMode == ManagedWaypoint.WaitType.Duration && wp.WaitForDurationMinutes >= 30)
                || wp.WaitMode == ManagedWaypoint.WaitType.SpecificTime;

            if (!isLongWait || DimmedLocoIds.Contains(loco.id))
                return;

            try
            {
                HeadlightController.State target = (wp.WaitMode == ManagedWaypoint.WaitType.UntilMorning || wp.WaitMode == ManagedWaypoint.WaitType.UntilTomorrow)
                    ? HeadlightController.State.Off
                    : HeadlightController.State.Dim;

                int encoded = HeadlightStateLogic.IntFromStates(target, target);
                StateManager.ApplyLocal(new PropertyChange(loco.id, HeadlightKey, new IntPropertyValue(encoded)));
                DimmedLocoIds.Add(loco.id);
            }
            catch { }
        }

        internal static void OnMoving(BaseLocomotive loco)
        {
            if (loco == null || !DimmedLocoIds.Remove(loco.id))
                return;

            if (ModLocator.Settings == null || !ModLocator.Settings.AutoDimHeadlightsWhenWaiting)
                return;

            try
            {
                bool forward = new AutoEngineerPersistence(loco.KeyValueObject).Orders.Forward;
                HeadlightController.State front = forward ? HeadlightController.State.On : HeadlightController.State.Dim;
                HeadlightController.State rear = forward ? HeadlightController.State.Off : HeadlightController.State.On;
                int encoded = HeadlightStateLogic.IntFromStates(front, rear);
                StateManager.ApplyLocal(new PropertyChange(loco.id, HeadlightKey, new IntPropertyValue(encoded)));
            }
            catch { }
        }
    }
}
