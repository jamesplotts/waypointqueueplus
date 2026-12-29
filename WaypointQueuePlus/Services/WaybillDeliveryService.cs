using Model;
using Model.Ops;
using System;
using System.Collections.Generic;
using System.Linq;
using Track;
using UnityEngine;

namespace WaypointQueue.Services
{
    internal sealed class WaybillDeliveryOption
    {
        public OpsCarPosition Position { get; set; }
        public string PositionId { get; set; }
        public string TrackName { get; set; }
        public string AreaName { get; set; }
        public Location TargetLocation { get; set; }
        public float DistanceMeters { get; set; }
        public int CarCount { get; set; }
        public bool ReadyAtEnd { get; set; }
        public bool IsDeadEnd { get; set; }
        public string DisplayLabel { get; set; }
    }

    /// <summary>
    /// Scans a locomotive's coupled cars for active waybills and builds one-click delivery stops
    /// (with destination-track uncoupling and smart dead-end entrance automatically configured).
    /// Adapted from QbanRambo's Goto/Train Orders delivery workflow (MIT License).
    /// </summary>
    internal static class WaybillDeliveryService
    {
        internal static bool HasActiveWaybills(BaseLocomotive locomotive)
        {
            if (locomotive == null) return false;
            foreach (Car car in locomotive.EnumerateCoupled())
            {
                if (SmartSwitchingService.IsFreightOrPassengerCar(car)
                    && car.Waybill.HasValue
                    && !car.Waybill.Value.Completed
                    && !string.IsNullOrEmpty(car.Waybill.Value.Destination.Identifier))
                {
                    return true;
                }
            }
            return false;
        }

        internal static List<WaybillDeliveryOption> GetDeliveryOptions(BaseLocomotive locomotive)
        {
            List<WaybillDeliveryOption> options = [];
            if (locomotive == null || OpsController.Shared == null || Graph.Shared == null)
                return options;

            List<Car> consist = [.. locomotive.EnumerateCoupled(Car.LogicalEnd.A)];
            Vector3 locoPos = locomotive.LocationF.GetPosition();

            var groups = consist
                .Where(c => SmartSwitchingService.IsFreightOrPassengerCar(c)
                    && c.Waybill.HasValue
                    && !c.Waybill.Value.Completed
                    && !string.IsNullOrEmpty(c.Waybill.Value.Destination.Identifier))
                .GroupBy(c => c.Waybill.Value.Destination.Identifier)
                .ToList();

            foreach (var group in groups)
            {
                OpsCarPosition pos = group.First().Waybill.Value.Destination;
                TrackSpan span = (pos.Spans ?? Array.Empty<TrackSpan>())
                    .FirstOrDefault(s => s != null && s.IsValid && s.lower.HasValue);

                if (span == null)
                {
                    IndustryComponent comp = OpsController.Shared.AllIndustryComponents
                        .FirstOrDefault(c => c != null && c.Identifier == pos.Identifier);
                    span = comp?.TrackSpans?.FirstOrDefault(s => s != null && s.IsValid && s.lower.HasValue);
                }
                if (span == null) continue;

                Location midLoc;
                try
                {
                    midLoc = Graph.Shared.LocationByMoving(span.lower.Value, span.Length * 0.5f, false, true).Clamped();
                }
                catch
                {
                    midLoc = span.lower.Value.Clamped();
                }

                string area = OpsController.Shared.ClosestAreaForGamePosition(midLoc.GetPosition())?.name ?? "";
                string trackName = !string.IsNullOrEmpty(pos.DisplayName) ? pos.DisplayName : pos.Identifier;
                float dist = Vector3.Distance(locoPos, midLoc.GetPosition());
                int count = group.Count();

                // Check if all cars for this destination sit together at either end of the consist
                bool matchesPos(Car c) => SmartSwitchingService.IsFreightOrPassengerCar(c)
                    && c.Waybill.HasValue
                    && !c.Waybill.Value.Completed
                    && c.Waybill.Value.Destination.Identifier == pos.Identifier;
                bool readyAtEnd = consist.TakeWhile(matchesPos).Count() == count
                    || Enumerable.Reverse(consist).TakeWhile(matchesPos).Count() == count;

                bool isDeadEnd = SmartSwitchingService.IsDeadEndTrack(midLoc.segment);
                string baseName = string.IsNullOrEmpty(area) || trackName.IndexOf(area, StringComparison.OrdinalIgnoreCase) >= 0
                    ? trackName
                    : $"{area} — {trackName}";
                string endTag = readyAtEnd ? "" : " [mid-train]";
                string deadTag = isDeadEnd ? " [dead-end]" : "";
                string display = $"{baseName} — {count} car{(count == 1 ? "" : "s")} ({RouteAdvisorService.FormatDistance(dist)}){endTag}{deadTag}";

                options.Add(new WaybillDeliveryOption
                {
                    Position = pos,
                    PositionId = pos.Identifier,
                    TrackName = trackName,
                    AreaName = area,
                    TargetLocation = midLoc,
                    DistanceMeters = dist,
                    CarCount = count,
                    ReadyAtEnd = readyAtEnd,
                    IsDeadEnd = isDeadEnd,
                    DisplayLabel = display
                });
            }

            return options.OrderBy(o => o.DistanceMeters).ToList();
        }
    }
}
