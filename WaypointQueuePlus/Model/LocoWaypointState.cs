using KeyValue.Runtime;
using Model;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using WaypointQueue.Model;

namespace WaypointQueue
{
    public enum LocoPriority
    {
        Local = 0,
        Manifest = 1,
        Express = 2
    }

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
        public bool RepeatQueue { get; set; }
        public int RepeatMaxLaps { get; set; }
        public int RepeatLapsCompleted { get; set; }
        public string RepeatUntilTimeString { get; set; } = string.Empty;
        public string RepeatLapAnchorWaypointId { get; set; } = string.Empty;
        public string ChainRouteId { get; set; } = string.Empty;
        public bool? SmartSignals { get; set; }
        public string LastLeftCarId { get; set; } = string.Empty;
        public Car.End? LastLeftCarEnd { get; set; }
        public Dictionary<string, string> CutCarIdByWaypointId { get; set; } = [];
        public Dictionary<string, Car.End> CutCarEndByWaypointId { get; set; } = [];
        public LocoPriority Priority { get; set; } = LocoPriority.Manifest;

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
                RepeatQueue == other.RepeatQueue &&
                RepeatMaxLaps == other.RepeatMaxLaps &&
                RepeatLapsCompleted == other.RepeatLapsCompleted &&
                (RepeatUntilTimeString ?? "") == (other.RepeatUntilTimeString ?? "") &&
                (RepeatLapAnchorWaypointId ?? "") == (other.RepeatLapAnchorWaypointId ?? "") &&
                (ChainRouteId ?? "") == (other.ChainRouteId ?? "") &&
                SmartSignals == other.SmartSignals &&
                (LastLeftCarId ?? "") == (other.LastLeftCarId ?? "") &&
                LastLeftCarEnd == other.LastLeftCarEnd &&
                CutCarIdByWaypointId.Count == other.CutCarIdByWaypointId.Count &&
                CutCarIdByWaypointId.All(kv => other.CutCarIdByWaypointId.TryGetValue(kv.Key, out string v) && v == kv.Value) &&
                CutCarEndByWaypointId.Count == other.CutCarEndByWaypointId.Count &&
                CutCarEndByWaypointId.All(kv => other.CutCarEndByWaypointId.TryGetValue(kv.Key, out Car.End v) && v == kv.Value) &&
                Priority == other.Priority &&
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

            if (RepeatQueue)
            {
                dictionary[ValueKeys.RepeatQueue] = Value.Bool(true);
            }
            if (RepeatMaxLaps > 0)
            {
                dictionary[ValueKeys.RepeatMaxLaps] = Value.Int(RepeatMaxLaps);
            }
            if (RepeatLapsCompleted > 0)
            {
                dictionary[ValueKeys.RepeatLapsCompleted] = Value.Int(RepeatLapsCompleted);
            }
            if (!string.IsNullOrEmpty(RepeatUntilTimeString))
            {
                dictionary[ValueKeys.RepeatUntilTimeString] = Value.String(RepeatUntilTimeString);
            }
            if (!string.IsNullOrEmpty(RepeatLapAnchorWaypointId))
            {
                dictionary[ValueKeys.RepeatLapAnchorWaypointId] = Value.String(RepeatLapAnchorWaypointId);
            }
            if (!string.IsNullOrEmpty(ChainRouteId))
            {
                dictionary[ValueKeys.ChainRouteId] = Value.String(ChainRouteId);
            }
            if (SmartSignals.HasValue)
            {
                dictionary[ValueKeys.SmartSignals] = Value.Bool(SmartSignals.Value);
            }
            if (!string.IsNullOrEmpty(LastLeftCarId))
            {
                dictionary[ValueKeys.LastLeftCarId] = Value.String(LastLeftCarId);
            }
            if (LastLeftCarEnd.HasValue)
            {
                dictionary[ValueKeys.LastLeftCarEnd] = Value.Int((int)LastLeftCarEnd.Value);
            }
            if (CutCarIdByWaypointId != null && CutCarIdByWaypointId.Count > 0)
            {
                dictionary[ValueKeys.CutCarIdByWaypointId] = Value.Dictionary(
                    CutCarIdByWaypointId.ToDictionary(kv => kv.Key, kv => Value.String(kv.Value ?? "")));
            }
            if (CutCarEndByWaypointId != null && CutCarEndByWaypointId.Count > 0)
            {
                dictionary[ValueKeys.CutCarEndByWaypointId] = Value.Dictionary(
                    CutCarEndByWaypointId.ToDictionary(kv => kv.Key, kv => Value.Int((int)kv.Value)));
            }
            if (Priority != LocoPriority.Manifest)
            {
                dictionary[ValueKeys.Priority] = Value.Int((int)Priority);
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
            if (dict.TryGetValue(ValueKeys.RepeatQueue, out Value repeatVal) && !repeatVal.IsNull)
                state.RepeatQueue = repeatVal.BoolValue;
            if (dict.TryGetValue(ValueKeys.RepeatMaxLaps, out Value maxLapsVal) && !maxLapsVal.IsNull)
                state.RepeatMaxLaps = maxLapsVal.IntValue;
            if (dict.TryGetValue(ValueKeys.RepeatLapsCompleted, out Value lapsDoneVal) && !lapsDoneVal.IsNull)
                state.RepeatLapsCompleted = lapsDoneVal.IntValue;
            if (dict.TryGetValue(ValueKeys.RepeatUntilTimeString, out Value untilStrVal) && !untilStrVal.IsNull)
                state.RepeatUntilTimeString = untilStrVal.StringValue ?? "";
            if (dict.TryGetValue(ValueKeys.RepeatLapAnchorWaypointId, out Value anchorVal) && !anchorVal.IsNull)
                state.RepeatLapAnchorWaypointId = anchorVal.StringValue ?? "";
            if (dict.TryGetValue(ValueKeys.ChainRouteId, out Value chainVal) && !chainVal.IsNull)
                state.ChainRouteId = chainVal.StringValue ?? "";
            if (dict.TryGetValue(ValueKeys.SmartSignals, out Value smartSigVal) && !smartSigVal.IsNull)
                state.SmartSignals = smartSigVal.BoolValue;
            if (dict.TryGetValue(ValueKeys.LastLeftCarId, out Value lastLeftVal) && !lastLeftVal.IsNull)
                state.LastLeftCarId = lastLeftVal.StringValue ?? "";
            if (dict.TryGetValue(ValueKeys.LastLeftCarEnd, out Value lastLeftEndVal) && !lastLeftEndVal.IsNull)
                state.LastLeftCarEnd = (Car.End)lastLeftEndVal.IntValue;
            if (dict.TryGetValue(ValueKeys.CutCarIdByWaypointId, out Value cutMapVal) && !cutMapVal.IsNull && cutMapVal.Type == KeyValue.Runtime.ValueType.Dictionary)
            {
                foreach (var kv in cutMapVal.DictionaryValue)
                {
                    string carId = kv.Value.StringValueOrDefault(null);
                    if (!string.IsNullOrEmpty(carId))
                        state.CutCarIdByWaypointId[kv.Key] = carId;
                }
            }
            if (dict.TryGetValue(ValueKeys.CutCarEndByWaypointId, out Value cutEndMapVal) && !cutEndMapVal.IsNull && cutEndMapVal.Type == KeyValue.Runtime.ValueType.Dictionary)
            {
                foreach (var kv in cutEndMapVal.DictionaryValue)
                {
                    if (!kv.Value.IsNull)
                        state.CutCarEndByWaypointId[kv.Key] = (Car.End)kv.Value.IntValue;
                }
            }

            if (dict.TryGetValue(ValueKeys.Priority, out Value prioVal) && !prioVal.IsNull)
                state.Priority = (LocoPriority)Math.Max(0, Math.Min(2, prioVal.IntValue));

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
            internal static readonly string RepeatQueue = "wqp_repeat_queue";
            internal static readonly string RepeatMaxLaps = "wqp_repeat_max_laps";
            internal static readonly string RepeatLapsCompleted = "wqp_repeat_laps_completed";
            internal static readonly string RepeatUntilTimeString = "wqp_repeat_until_time";
            internal static readonly string RepeatLapAnchorWaypointId = "wqp_repeat_lap_anchor";
            internal static readonly string ChainRouteId = "wqp_chain_route_id";
            internal static readonly string SmartSignals = "wqp_smart_signals";
            internal static readonly string LastLeftCarId = "wqp_last_left_car_id";
            internal static readonly string LastLeftCarEnd = "wqp_last_left_car_end";
            internal static readonly string CutCarIdByWaypointId = "wqp_cut_car_id_by_wp_id";
            internal static readonly string CutCarEndByWaypointId = "wqp_cut_car_end_by_wp_id";
            internal static readonly string Priority = "wqp_priority";
        }
    }
}
