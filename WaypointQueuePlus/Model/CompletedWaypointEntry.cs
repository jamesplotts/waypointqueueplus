using KeyValue.Runtime;

namespace WaypointQueue.Model
{
    public class CompletedWaypointEntry
    {
        public string OriginalWaypointId { get; set; }
        public string Description { get; set; }
        public string GameTime { get; set; }
        public string Outcome { get; set; }
        public Value SerializedWaypoint { get; set; }
        public bool CanRequeue => !SerializedWaypoint.IsNull;
    }
}
