using Model;
using Model.AI.Waypoints;
using Model.Ops;
using System;
using System.Collections.Generic;
using System.Linq;
using Track;
using UnityEngine;

namespace WaypointQueue.Services
{
    internal enum PickupFilterMode
    {
        AllReady = 0,
        CompletedWaybillsOnly = 1,
        OutboundFromTrackOnly = 2
    }

    internal sealed class WaybillPickupOption
    {
        public IndustryComponent Component { get; set; }
        public string TrackName { get; set; }
        public string AreaName { get; set; }
        public Car TargetCar { get; set; }
        public Car.End TargetCarEnd { get; set; }
        public Location TargetLocation { get; set; }
        public float DistanceMeters { get; set; }
        public int ReadyCarCount { get; set; }
        public int TotalCutCount { get; set; }
        public bool IsDeadEnd { get; set; }
        public string DestinationSummary { get; set; }
        public string DisplayLabel { get; set; }
    }

    /// <summary>
    /// Scans industry and interchange tracks for standing cars ready to pull (completed waybills
    /// or outbound waybills destined elsewhere) and builds one-click pickup waypoints.
    /// </summary>
    internal static class WaybillPickupService
    {
        internal static List<WaybillPickupOption> GetPickupOptions(BaseLocomotive locomotive, PickupFilterMode mode, string targetAreaId = "")
        {
            List<WaybillPickupOption> results = [];
            if (locomotive == null || OpsController.Shared == null || TrainController.Shared == null || Graph.Shared == null)
                return results;

            HashSet<Car> ownConsist = [.. locomotive.EnumerateCoupled()];
            Vector3 locoPos = locomotive.LocationF.GetPosition();
            List<Car> carsOnSpan = [];

            foreach (IndustryComponent comp in OpsController.Shared.AllIndustryComponents)
            {
                if (comp == null || comp.Identifier.EndsWith(".formula", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (comp.TrackSpans == null || !comp.TrackSpans.Any())
                    continue;

                HashSet<Car> trackCars = [];
                foreach (TrackSpan span in comp.TrackSpans)
                {
                    if (span == null || !span.IsValid) continue;
                    carsOnSpan.Clear();
                    TrainController.Shared.GetCarsOnSpan(span, carsOnSpan);
                    foreach (Car c in carsOnSpan)
                    {
                        if (c != null && !c.IsInBardo && !ownConsist.Contains(c) && SmartSwitchingService.IsFreightOrPassengerCar(c))
                            trackCars.Add(c);
                    }
                }

                if (trackCars.Count == 0) continue;

                List<Car> readyCars = [];
                HashSet<string> destAreas = [];
                foreach (Car c in trackCars)
                {
                    if (!c.Waybill.HasValue) continue;
                    Waybill wb = c.Waybill.Value;
                    bool isCompleted = wb.Completed;
                    bool isOutbound = !wb.Completed && !string.IsNullOrEmpty(wb.Destination.Identifier) && wb.Destination.Identifier != comp.Identifier;

                    bool matches = mode switch
                    {
                        PickupFilterMode.CompletedWaybillsOnly => isCompleted,
                        PickupFilterMode.OutboundFromTrackOnly => isOutbound,
                        _ => isCompleted || isOutbound
                    };

                    if (!matches) continue;

                    if (!string.IsNullOrEmpty(targetAreaId))
                    {
                        if (isCompleted) continue;
                        Area destArea = OpsController.Shared.AreaForCarPosition(wb.Destination);
                        if (destArea == null || destArea.identifier != targetAreaId) continue;
                    }

                    readyCars.Add(c);
                    if (isCompleted)
                    {
                        destAreas.Add("Empty/Done");
                    }
                    else
                    {
                        Area a = OpsController.Shared.AreaForCarPosition(wb.Destination);
                        if (a != null && !string.IsNullOrEmpty(a.name)) destAreas.Add(a.name);
                    }
                }

                if (readyCars.Count == 0) continue;

                // Pick the nearest outer end car of the coupled cut containing the first ready car
                Car seed = readyCars[0];
                List<Car> cut = [.. seed.EnumerateCoupled(Car.LogicalEnd.A)];
                if (cut.Any(c => c is BaseLocomotive)) continue; // Don't steal cars coupled to another engine

                Car endA = cut[0];
                Car endB = cut[cut.Count - 1];
                Car.End openEndA = endA.LogicalToEnd(Car.LogicalEnd.A);
                Car.End openEndB = endB.LogicalToEnd(Car.LogicalEnd.B);

                var view = Graph.Shared.Current;
                Location markA = PosedWaypoint.CouplerMark(view, endA, openEndA).Clamped();
                Location markB = PosedWaypoint.CouplerMark(view, endB, openEndB).Clamped();

                bool pickA = Vector3.Distance(locoPos, Graph.Shared.GetPosition(markA))
                    <= Vector3.Distance(locoPos, Graph.Shared.GetPosition(markB));
                Car targetCar = pickA ? endA : endB;
                Car.End targetCarEnd = pickA ? openEndA : openEndB;
                Location targetLoc = pickA ? markA : markB;

                float dist = Vector3.Distance(locoPos, Graph.Shared.GetPosition(targetLoc));
                string area = OpsController.Shared.ClosestAreaForGamePosition(targetLoc.GetPosition())?.name ?? "";
                string trackName = !string.IsNullOrEmpty(comp.DisplayName) ? comp.DisplayName : comp.Identifier;
                string baseName = string.IsNullOrEmpty(area) || trackName.IndexOf(area, StringComparison.OrdinalIgnoreCase) >= 0
                    ? trackName
                    : $"{area} — {trackName}";
                string destSummary = destAreas.Count > 0 ? $" → {string.Join(", ", destAreas.Take(2))}" : "";
                bool isDeadEnd = SmartSwitchingService.IsDeadEndTrack(targetLoc.segment);
                string partialTag = cut.Count > readyCars.Count ? $" ({readyCars.Count}/{cut.Count} ready)" : "";
                string display = $"{baseName}: {readyCars.Count} car{(readyCars.Count == 1 ? "" : "s")}{partialTag}{destSummary} ({RouteAdvisorService.FormatDistance(dist)})";

                results.Add(new WaybillPickupOption
                {
                    Component = comp,
                    TrackName = trackName,
                    AreaName = area,
                    TargetCar = targetCar,
                    TargetCarEnd = targetCarEnd,
                    TargetLocation = targetLoc,
                    DistanceMeters = dist,
                    ReadyCarCount = readyCars.Count,
                    TotalCutCount = cut.Count,
                    IsDeadEnd = isDeadEnd,
                    DestinationSummary = destSummary,
                    DisplayLabel = display
                });
            }

            return results.OrderBy(r => r.DistanceMeters).ToList();
        }
    }
}
