using KeyValue.Runtime;
using Model;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using WaypointQueue.Model;

namespace WaypointQueue
{
    public class LocoWaypointState : IStorableProperty
    {
        [JsonProperty]
        public string LocomotiveId { get; private set; }
        public List<ManagedWaypoint> Waypoints { get; set; } = [];
        public ManagedWaypoint UnresolvedWaypoint { get; set; }

        // Waypoint Queue Plus state fields (all optional in save data for backwards compatibility)
        public bool IsPaused { get; set; }
        public bool PauseAfterCurrent { get; set; }
        public bool ResumeConductorWhenDone { get; set; }
        public bool? YieldToConductor { get; set; }

        [JsonIgnore]
        public BaseLocomotive Locomotive
        {
            get
            {
                TrainController.Shared.TryGetCarForId(LocomotiveId, out Car carLoco);
                if (carLoco is BaseLocomotive loco)
                {
                    return loco;
                }
                ModLocator.Loader.LogError($"Failed to resolve locomotive {LocomotiveId} for waypoint state entry");
                return null;
            }
        }

        public LocoWaypointState(string locoId)
        {
            LocomotiveId = locoId;
            Waypoints = [];
        }

        [JsonConstructor]
        public LocoWaypointState(string locomotiveId, List<ManagedWaypoint> waypoints, ManagedWaypoint unresolvedWaypoint)
        {
            LocomotiveId = locomotiveId;
            Waypoints = waypoints ?? [];
            UnresolvedWaypoint = unresolvedWaypoint;
        }

        public override bool Equals(object obj)
        {
            if (obj == null || GetType() != obj.GetType())
            {
                return false;
            }

            var other = (LocoWaypointState)obj;

            return LocomotiveId == other.LocomotiveId &&
                Equals(UnresolvedWaypoint, other.UnresolvedWaypoint) &&
                IsPaused == other.IsPaused &&
                PauseAfterCurrent == other.PauseAfterCurrent &&
                ResumeConductorWhenDone == other.ResumeConductorWhenDone &&
                YieldToConductor == other.YieldToConductor &&
                Waypoints.SequenceEqual(other.Waypoints);
        }

        public override int GetHashCode()
        {
            return LocomotiveId.GetHashCode();
        }

        public Value ToPropertyValue()
        {
            Value waypointsValue = Value.Array([.. Waypoints.Select(w => w.ToPropertyValue())]);

            Value unresolvedWaypointValue = UnresolvedWaypoint == null ? Value.Null() : UnresolvedWaypoint.ToPropertyValue();

            var dictionary = new Dictionary<string, Value>
            {
                [ValueKeys.LocomotiveId] = Value.String(LocomotiveId),
                [ValueKeys.Waypoints] = waypointsValue,
                [ValueKeys.UnresolvedWaypoint] = unresolvedWaypointValue,
                [ValueKeys.IsPaused] = Value.Bool(IsPaused),
                [ValueKeys.PauseAfterCurrent] = Value.Bool(PauseAfterCurrent),
                [ValueKeys.ResumeConductorWhenDone] = Value.Bool(ResumeConductorWhenDone),
            };

            if (YieldToConductor.HasValue)
            {
                dictionary[ValueKeys.YieldToConductor] = Value.Bool(YieldToConductor.Value);
            }

            return Value.Dictionary(dictionary.ToDictionary(k => k.Key, v => v.Value));
        }

        public static LocoWaypointState FromPropertyValue(Value value)
        {
            if (value.IsNull || value.Type != KeyValue.Runtime.ValueType.Dictionary) { return null; }

            var dict = value.DictionaryValue;

            string locoId = dict[ValueKeys.LocomotiveId].StringValue;
            List<ManagedWaypoint> waypoints = dict[ValueKeys.Waypoints].ArrayValue.ToList().Select(v => ManagedWaypoint.FromPropertyValue(v)).ToList();
            ManagedWaypoint unresolved = ManagedWaypoint.FromPropertyValue(dict[ValueKeys.UnresolvedWaypoint]);

            var state = new LocoWaypointState(locoId, waypoints, unresolved);
            if (dict.TryGetValue(ValueKeys.IsPaused, out Value pausedVal) && !pausedVal.IsNull)
                state.IsPaused = pausedVal.BoolValue;
            if (dict.TryGetValue(ValueKeys.PauseAfterCurrent, out Value holdVal) && !holdVal.IsNull)
                state.PauseAfterCurrent = holdVal.BoolValue;
            if (dict.TryGetValue(ValueKeys.ResumeConductorWhenDone, out Value resumeVal) && !resumeVal.IsNull)
                state.ResumeConductorWhenDone = resumeVal.BoolValue;
            if (dict.TryGetValue(ValueKeys.YieldToConductor, out Value yieldVal) && !yieldVal.IsNull)
                state.YieldToConductor = yieldVal.BoolValue;

            return state;
        }

        private static class ValueKeys
        {
            internal static readonly string LocomotiveId = "locomotive_id";
            internal static readonly string Waypoints = "waypoints";
            internal static readonly string UnresolvedWaypoint = "unresolved_waypoint";
            internal static readonly string IsPaused = "wqp_is_paused";
            internal static readonly string PauseAfterCurrent = "wqp_pause_after_current";
            internal static readonly string ResumeConductorWhenDone = "wqp_resume_conductor_when_done";
            internal static readonly string YieldToConductor = "wqp_yield_to_conductor";
        }
    }
}
