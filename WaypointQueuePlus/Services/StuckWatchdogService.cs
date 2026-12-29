using Game;
using Game.Notices;
using Model;
using Model.AI;
using System.Collections.Generic;
using UI.Common;
using UnityEngine;

namespace WaypointQueue.Services
{
    /// <summary>
    /// Monitors active, unpaused, non-waiting WQP locomotives and flags any train that stays
    /// stopped at 0 mph for longer than Settings.StuckTrainMinutes game minutes.
    /// </summary>
    internal class StuckWatchdogService
    {
        private sealed class TrackedLoco
        {
            public double StoppedSinceGameSeconds;
            public bool Flagged;
            public string Reason;
        }

        private const string StuckNoticeKey = "wpq-stuck";
        private readonly Dictionary<string, TrackedLoco> _tracked = [];

        public bool IsStuck(string locoId) => !string.IsNullOrEmpty(locoId) && _tracked.TryGetValue(locoId, out var t) && t.Flagged;

        public string GetStuckReason(string locoId)
        {
            if (string.IsNullOrEmpty(locoId)) return null;
            return _tracked.TryGetValue(locoId, out var t) && t.Flagged ? t.Reason : null;
        }

        public void ClearLoco(BaseLocomotive loco)
        {
            if (loco == null) return;
            if (_tracked.TryGetValue(loco.id, out var t) && t.Flagged)
            {
                try { loco.PostNotice(StuckNoticeKey, string.Empty); } catch { }
            }
            _tracked.Remove(loco.id);
        }

        public void ClearAll()
        {
            _tracked.Clear();
        }

        public void Tick(LocoWaypointState state, bool isYielding, bool hasActiveAeOrder)
        {
            if (state?.Locomotive == null) return;
            BaseLocomotive loco = state.Locomotive;

            if (!ModLocator.Settings.EnableStuckTrainWatchdog)
            {
                ClearLoco(loco);
                return;
            }

            ManagedWaypoint wp = state.UnresolvedWaypoint;
            bool shouldMonitor = !state.IsPaused
                && wp != null
                && !wp.CurrentlyWaiting
                && !wp.CurrentlyRefueling
                && !wp.IsTurntableOrder
                && !wp.Errors.Exists(_ => true)
                && !isYielding;

            if (!shouldMonitor || Mathf.Abs(loco.velocity) >= 0.35f)
            {
                ClearLoco(loco);
                return;
            }

            double nowGame = TimeWeather.Now.TotalSeconds;
            if (!_tracked.TryGetValue(loco.id, out var entry))
            {
                entry = new TrackedLoco { StoppedSinceGameSeconds = nowGame };
                _tracked[loco.id] = entry;
                return;
            }

            double thresholdSeconds = Mathf.Max(2, ModLocator.Settings.StuckTrainMinutes) * 60.0;
            if (nowGame - entry.StoppedSinceGameSeconds < thresholdSeconds)
                return;

            string reason = ReadPlannerReason(loco, hasActiveAeOrder);
            entry.Reason = reason;

            if (!entry.Flagged)
            {
                entry.Flagged = true;
                string msg = $"{loco.DisplayName} appears stuck ({reason})";
                Toast.Present($"WQP: {msg}", ToastPosition.Bottom);
                ModLocator.Loader?.Log($"WQP Watchdog: {msg}");
                try { loco.PostNotice(StuckNoticeKey, $"Stuck: {reason}"); } catch { }
                UI.WaypointWindow.Shared?.RebuildIfVisible();
            }
        }

        private static string ReadPlannerReason(BaseLocomotive loco, bool hasActiveAeOrder)
        {
            try
            {
                var persistence = new AutoEngineerPersistence(loco.KeyValueObject);
                string status = persistence.PlannerStatus;
                if (!string.IsNullOrEmpty(status))
                    return status;
            }
            catch { }
            return hasActiveAeOrder ? "Stopped with active waypoint" : "No active AE order";
        }
    }
}
