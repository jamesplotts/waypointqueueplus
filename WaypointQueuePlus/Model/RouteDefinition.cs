using KeyValue.Runtime;
using System;
using System.Collections.Generic;
using System.Linq;
using WaypointQueue.Model;

namespace WaypointQueue
{
    public class RouteDefinition : IStorableProperty
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Name { get; set; } = "New Route";
        public List<ManagedWaypoint> Waypoints { get; set; } = [];
        public string Section { get; set; } = "Unsorted section";
        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public DateTime UpdatedAt { get; set; } = DateTime.Now;

        // Optional WQP route-level loop/chain/signal settings
        public bool RepeatQueue { get; set; }
        public int RepeatMaxLaps { get; set; }
        public string RepeatUntilTimeString { get; set; } = string.Empty;
        public string ChainRouteId { get; set; } = string.Empty;
        public bool? SmartSignals { get; set; }
        public LocoPriority? Priority { get; set; }

        public Value ToPropertyValue()
        {
            var dictionary = new Dictionary<string, Value>
            {
                [ValueKeys.Id] = Value.String(Id),
                [ValueKeys.Name] = Value.String(Name),
                [ValueKeys.Waypoints] = Value.Array([.. Waypoints.Select(w => w.ToPropertyValue())]),
                [ValueKeys.Section] = Value.String(Section),
                [ValueKeys.CreatedAt] = Value.String(CreatedAt.ToString("O")),
                [ValueKeys.UpdatedAt] = Value.String(UpdatedAt.ToString("O")),
            };

            if (RepeatQueue)
                dictionary[ValueKeys.RepeatQueue] = Value.Bool(true);
            if (RepeatMaxLaps > 0)
                dictionary[ValueKeys.RepeatMaxLaps] = Value.Int(RepeatMaxLaps);
            if (!string.IsNullOrEmpty(RepeatUntilTimeString))
                dictionary[ValueKeys.RepeatUntilTimeString] = Value.String(RepeatUntilTimeString);
            if (!string.IsNullOrEmpty(ChainRouteId))
                dictionary[ValueKeys.ChainRouteId] = Value.String(ChainRouteId);
            if (SmartSignals.HasValue)
                dictionary[ValueKeys.SmartSignals] = Value.Bool(SmartSignals.Value);
            if (Priority.HasValue)
                dictionary[ValueKeys.Priority] = Value.Int((int)Priority.Value);

            return Value.Dictionary(dictionary.ToDictionary(k => k.Key, v => v.Value));
        }

        public static RouteDefinition FromPropertyValue(Value value)
        {
            if (value.IsNull || value.Type != KeyValue.Runtime.ValueType.Dictionary) { return null; }

            var dict = value.DictionaryValue;

            RouteDefinition route = new RouteDefinition();

            route.Id = dict[ValueKeys.Id].StringValue;
            route.Name = dict[ValueKeys.Name].StringValue;
            route.Waypoints = dict[ValueKeys.Waypoints].ArrayValue.ToList().Select(v => ManagedWaypoint.FromPropertyValue(v)).ToList();
            route.Section = dict[ValueKeys.Section].StringValue;
            route.CreatedAt = DateTime.Parse(dict[ValueKeys.CreatedAt].StringValue, null, System.Globalization.DateTimeStyles.RoundtripKind);
            route.UpdatedAt = DateTime.Parse(dict[ValueKeys.UpdatedAt].StringValue, null, System.Globalization.DateTimeStyles.RoundtripKind);

            if (dict.TryGetValue(ValueKeys.RepeatQueue, out Value repeatVal) && !repeatVal.IsNull)
                route.RepeatQueue = repeatVal.BoolValue;
            if (dict.TryGetValue(ValueKeys.RepeatMaxLaps, out Value maxLapsVal) && !maxLapsVal.IsNull)
                route.RepeatMaxLaps = maxLapsVal.IntValue;
            if (dict.TryGetValue(ValueKeys.RepeatUntilTimeString, out Value untilVal) && !untilVal.IsNull)
                route.RepeatUntilTimeString = untilVal.StringValue ?? "";
            if (dict.TryGetValue(ValueKeys.ChainRouteId, out Value chainVal) && !chainVal.IsNull)
                route.ChainRouteId = chainVal.StringValue ?? "";
            if (dict.TryGetValue(ValueKeys.SmartSignals, out Value smartSigVal) && !smartSigVal.IsNull)
                route.SmartSignals = smartSigVal.BoolValue;
            if (dict.TryGetValue(ValueKeys.Priority, out Value prioVal) && !prioVal.IsNull)
                route.Priority = (LocoPriority)Math.Max(0, Math.Min(2, prioVal.IntValue));

            return route;
        }

        private static class ValueKeys
        {
            internal static readonly string Id = "id";
            internal static readonly string Name = "name";
            internal static readonly string Waypoints = "waypoints";
            internal static readonly string Section = "section";
            internal static readonly string CreatedAt = "created_at";
            internal static readonly string UpdatedAt = "updated_at";
            internal static readonly string RepeatQueue = "wqp_repeat_queue";
            internal static readonly string RepeatMaxLaps = "wqp_repeat_max_laps";
            internal static readonly string RepeatUntilTimeString = "wqp_repeat_until_time";
            internal static readonly string ChainRouteId = "wqp_chain_route_id";
            internal static readonly string SmartSignals = "wqp_smart_signals";
            internal static readonly string Priority = "wqp_priority";
        }
    }
}
