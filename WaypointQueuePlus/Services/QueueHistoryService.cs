using Game;
using System.Collections.Generic;
using WaypointQueue.Model;

namespace WaypointQueue.Services
{
    internal class QueueHistoryService
    {
        private const int MaxEntriesPerLoco = 8;
        private readonly Dictionary<string, List<CompletedWaypointEntry>> _historyByLocoId = [];

        public void Record(string locoId, ManagedWaypoint wp, string outcome)
        {
            if (string.IsNullOrEmpty(locoId) || wp == null)
                return;

            string desc = !string.IsNullOrEmpty(wp.Name) ? wp.Name : WaypointDescriber.Describe(wp);
            if (string.IsNullOrEmpty(desc))
                desc = wp.AreaName ?? wp.LocationString ?? "Waypoint";

            string timeStr = "";
            try
            {
                var now = TimeWeather.Now;
                timeStr = $"{now.Hours:00}:{now.Minutes:00}";
            }
            catch { }

            if (!_historyByLocoId.TryGetValue(locoId, out var list))
            {
                list = [];
                _historyByLocoId[locoId] = list;
            }

            list.Insert(0, new CompletedWaypointEntry
            {
                Description = desc,
                GameTime = timeStr,
                Outcome = outcome ?? "Completed",
            });

            if (list.Count > MaxEntriesPerLoco)
            {
                list.RemoveRange(MaxEntriesPerLoco, list.Count - MaxEntriesPerLoco);
            }
        }

        public IReadOnlyList<CompletedWaypointEntry> GetHistory(string locoId)
        {
            if (!string.IsNullOrEmpty(locoId) && _historyByLocoId.TryGetValue(locoId, out var list))
            {
                return list;
            }
            return [];
        }

        public void Clear(string locoId)
        {
            if (!string.IsNullOrEmpty(locoId))
                _historyByLocoId.Remove(locoId);
        }

        public void ClearAll()
        {
            _historyByLocoId.Clear();
        }
    }
}
