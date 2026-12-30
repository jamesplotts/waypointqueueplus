using Model;
using Model.AI;
using Model.AI.Waypoints;
using Model.Ops;
using System;
using System.Collections.Generic;
using System.Linq;
using Track;
using Track.Search;
using UnityEngine;

namespace WaypointQueue.Services
{
    internal sealed class IndustryTrackChoice
    {
        public string DisplayName { get; set; }
        public string AreaName { get; set; }
        public string DisplayLabel { get; set; }
        public string SearchText { get; set; }
        public List<TrackSpan> Spans { get; set; } = [];
        public float DistanceMeters { get; set; }
        public bool IsDeadEnd { get; set; }
    }

    internal sealed class WaybillDeliveryOption
    {
        public OpsCarPosition Position { get; set; }
        public string PositionId { get; set; }
        public string TrackName { get; set; }
        public string AreaName { get; set; }
        public List<TrackSpan> Spans { get; set; } = [];
        public Location TargetLocation { get; set; }
        public float DistanceMeters { get; set; }
        public int CarCount { get; set; }
        public bool ReadyAtEnd { get; set; }
        public bool IsDeadEnd { get; set; }
        public string DisplayLabel { get; set; }
    }

    /// <summary>
    /// Scans industry tracks (deduplicated by physical TrackSpan set) and active car waybills,
    /// and computes far-end track targets and posed delivery orders so trains spot cleanly along
    /// the track instead of stopping in the middle.
    /// Adapted from QbanRambo's Goto / Train Orders (GotoMenu.cs, Delivery.cs — MIT License).
    /// </summary>
    internal static class WaybillDeliveryService
    {
        internal static string SpanKey(TrackSpan span)
        {
            return string.IsNullOrEmpty(span.id) ? span.GetInstanceID().ToString() : span.id;
        }

        private static bool IsTrackDisplayableAvailable(IIndustryTrackDisplayable track)
        {
            try
            {
                return track switch
                {
                    PassengerStop => false, // Passenger stations are listed separately
                    Interchange interchange => interchange.IsVisible && interchange.IsAnySpanReachable && !interchange.Disabled,
                    IndustryComponent component => component.IsVisible && component.IsAnySpanReachable,
                    _ => false
                };
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Enumerates enabled, reachable physical industry/interchange/repair tracks, deduplicated by
        /// TrackSpan set so interchanges appear once instead of repeating every off-map customer contract.
        /// </summary>
        internal static List<IndustryTrackChoice> GetIndustryTrackChoices(BaseLocomotive locomotive)
        {
            List<IndustryTrackChoice> results = [];
            if (locomotive == null || OpsController.Shared == null || Graph.Shared == null)
                return results;

            Vector3 locoPos = locomotive.LocationF.GetPosition();
            HashSet<string> seenSpanKeys = new HashSet<string>(StringComparer.Ordinal);

            foreach (Area area in (OpsController.Shared.Areas ?? Enumerable.Empty<Area>()).Where(a => a != null))
            {
                string areaName = area.name ?? "";
                foreach (Industry industry in (area.Industries ?? Enumerable.Empty<Industry>()).Where(i => i != null && i.IsEnabledReachable))
                {
                    var grouped = (industry.TrackDisplayables ?? Enumerable.Empty<IIndustryTrackDisplayable>())
                        .Where(track => track != null && IsTrackDisplayableAvailable(track))
                        .Select(track => (
                            Track: track,
                            Spans: (track.TrackSpans ?? Enumerable.Empty<TrackSpan>())
                                .Where(s => s != null && s.IsValid && s.lower.HasValue)
                                .ToList()
                        ))
                        .Where(entry => entry.Spans.Count > 0)
                        .GroupBy(entry => string.Join("|", entry.Spans.Select(SpanKey).Distinct().OrderBy(k => k, StringComparer.Ordinal)));

                    foreach (var group in grouped)
                    {
                        if (!seenSpanKeys.Add(group.Key))
                            continue;

                        var entries = group.ToList();
                        var first = entries[0];
                        var spans = first.Spans;

                        // If this span group is an Interchange or shared by multiple contract components,
                        // use the clean Interchange / Industry display name rather than "<Interchange> to <Customer>".
                        string displayName;
                        Interchange interchangeComp = entries.Select(e => e.Track).OfType<Interchange>().FirstOrDefault();
                        if (interchangeComp != null)
                        {
                            displayName = !string.IsNullOrEmpty(industry.DisplayName) ? industry.DisplayName : interchangeComp.DisplayName;
                        }
                        else
                        {
                            var distinctNames = entries
                                .Select(e => e.Track.DisplayName)
                                .Where(n => !string.IsNullOrEmpty(n))
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToList();
                            displayName = distinctNames.Count == 1 ? distinctNames[0] : industry.DisplayName;
                        }

                        if (string.IsNullOrEmpty(displayName))
                            continue;

                        TrackSpan refSpan = spans[0];
                        Location refLoc = refSpan.lower.Value.Clamped();
                        try
                        {
                            refLoc = Graph.Shared.LocationByMoving(refSpan.lower.Value, refSpan.Length * 0.5f, false, true).Clamped();
                        }
                        catch { }

                        float dist = Vector3.Distance(locoPos, refLoc.GetPosition());
                        bool isDeadEnd = spans.Any(s =>
                            (s.lower.HasValue && SmartSwitchingService.IsDeadEndTrack(s.lower.Value.segment))
                            || (s.upper.HasValue && SmartSwitchingService.IsDeadEndTrack(s.upper.Value.segment)));

                        string baseLabel = string.IsNullOrEmpty(areaName) || displayName.IndexOf(areaName, StringComparison.OrdinalIgnoreCase) >= 0
                            ? displayName
                            : $"{areaName} — {displayName}";

                        results.Add(new IndustryTrackChoice
                        {
                            DisplayName = displayName,
                            AreaName = areaName,
                            DisplayLabel = $"{baseLabel} ({RouteAdvisorService.FormatDistance(dist)})",
                            SearchText = $"{areaName} {industry.DisplayName} {displayName}",
                            Spans = spans,
                            DistanceMeters = dist,
                            IsDeadEnd = isDeadEnd
                        });
                    }
                }
            }

            return results.OrderBy(r => r.DistanceMeters).ToList();
        }

        /// <summary>
        /// Picks the far end of the nearest reachable TrackSpan for a locomotive (matching QbanRambo's
        /// GotoMenu.PickTarget) so trains pull or push cleanly onto the track instead of stopping in the middle.
        /// </summary>
        internal static Location PickFarEndTarget(BaseLocomotive locomotive, IEnumerable<TrackSpan> spans, out Location? otherEnd)
        {
            otherEnd = null;
            List<TrackSpan> validSpans = (spans ?? Enumerable.Empty<TrackSpan>())
                .Where(s => s != null && s.IsValid && (s.lower.HasValue || s.upper.HasValue))
                .ToList();

            if (validSpans.Count == 0 || Graph.Shared == null)
                return Location.Invalid;

            if (locomotive != null)
            {
                try
                {
                    List<Car> cars = [.. locomotive.EnumerateCoupled()];
                    float length = AutoEngineerPlanner.CalculateTotalLength(cars);
                    bool forward = new AutoEngineerPersistence(locomotive.KeyValueObject).Orders.Forward;

                    Location? best = null;
                    Location? bestOther = null;
                    float bestNear = float.MaxValue;

                    foreach (TrackSpan span in validSpans)
                    {
                        List<Location> ends = [];
                        if (span.lower.HasValue && span.lower.Value.IsValid) ends.Add(span.lower.Value.Clamped());
                        if (span.upper.HasValue && span.upper.Value.IsValid) ends.Add(span.upper.Value.Clamped());
                        if (ends.Count == 0) continue;

                        List<float?> ahead = RouteDistances(locomotive, cars, length, forward, ends);
                        List<float?> back = ahead.All(d => d.HasValue) ? null : RouteDistances(locomotive, cars, length, !forward, ends);

                        var reachable = ends
                            .Select((end, idx) => (Index: idx, Location: end, Distance: ahead[idx] ?? back?[idx]))
                            .Where(c => c.Distance.HasValue)
                            .ToList();
                        if (reachable.Count == 0) continue;

                        float near = reachable.Min(c => c.Distance.Value);
                        if (near >= bestNear) continue;

                        bestNear = near;
                        List<float?> sameDir = ahead.All(d => d.HasValue)
                            ? ahead
                            : (back != null && back.All(d => d.HasValue) ? back : null);

                        int farIdx = sameDir != null
                            ? sameDir.IndexOf(sameDir.Max())
                            : reachable.OrderByDescending(c => c.Distance.Value).First().Index;

                        best = ends[farIdx];
                        bestOther = ends.Count > 1 ? ends[1 - farIdx] : (Location?)null;
                    }

                    if (best.HasValue && best.Value.IsValid)
                    {
                        otherEnd = bestOther;
                        return best.Value;
                    }
                }
                catch (Exception e)
                {
                    ModLocator.Loader?.LogDebug($"PickFarEndTarget route check fell back to geometry: {e.Message}");
                }
            }

            // Geometry / dead-end fallback when a route cannot currently be planned
            Vector3 locoPos = locomotive != null ? locomotive.LocationF.GetPosition() : Vector3.zero;
            TrackSpan fallbackSpan = validSpans
                .OrderBy(s =>
                {
                    Location refEnd = (s.lower ?? s.upper).Value.Clamped();
                    return Vector3.Distance(locoPos, refEnd.GetPosition());
                })
                .First();

            if (fallbackSpan.lower.HasValue && fallbackSpan.upper.HasValue)
            {
                Location lo = fallbackSpan.lower.Value.Clamped();
                Location hi = fallbackSpan.upper.Value.Clamped();

                // On a dead-end spur, always prefer the end closer to the bumper (opposite the exit side)
                if (lo.segment != null && SmartSwitchingService.TryFindDeadEndExit(lo.segment, out TrackSegment.End exitSide))
                {
                    TrackSegment.End bumperEnd = exitSide == TrackSegment.End.A ? TrackSegment.End.B : TrackSegment.End.A;
                    TrackNode bumperNode = lo.segment.NodeForEnd(bumperEnd);
                    if (bumperNode != null)
                    {
                        bool hiCloserToBumper = Vector3.Distance(hi.GetPosition(), bumperNode.Position)
                            <= Vector3.Distance(lo.GetPosition(), bumperNode.Position);
                        otherEnd = hiCloserToBumper ? lo : hi;
                        return hiCloserToBumper ? hi : lo;
                    }
                }

                bool hiFarther = Vector3.Distance(locoPos, hi.GetPosition()) >= Vector3.Distance(locoPos, lo.GetPosition());
                otherEnd = hiFarther ? lo : hi;
                return hiFarther ? hi : lo;
            }

            return (fallbackSpan.lower ?? fallbackSpan.upper).Value.Clamped();
        }

        private static List<float?> RouteDistances(BaseLocomotive locomotive, List<Car> cars, float length, bool forward, List<Location> locations)
        {
            List<float?> result = new List<float?>(locations.Count);
            foreach (Location loc in locations)
            {
                OrderWaypoint wp = new OrderWaypoint(Graph.LocationToString(loc), null);
                if (AutoEngineerPlanner.TryPlanRoute(locomotive, cars, length, forward, wp, Graph.Shared, out _, out _, out _, out float distance, out _))
                {
                    result.Add(distance);
                }
                else
                {
                    result.Add(null);
                }
            }
            return result;
        }

        internal static TrackSegment.End ComputeBodySide(Location target, Location? other)
        {
            TrackSegment segment = target.segment;
            if (segment == null || !other.HasValue || !other.Value.IsValid)
                return TrackSegment.End.B;

            if (other.Value.segment == segment)
            {
                float length = segment.GetLength();
                float FromA(Location loc) => loc.EndIsA ? loc.distance : length - loc.distance;
                return FromA(other.Value) >= FromA(target) ? TrackSegment.End.B : TrackSegment.End.A;
            }

            Vector3 toward = Graph.Shared.GetPosition(other.Value);
            TrackNode nodeA = segment.NodeForEnd(TrackSegment.End.A);
            TrackNode nodeB = segment.NodeForEnd(TrackSegment.End.B);
            if (nodeA == null || nodeB == null)
                return TrackSegment.End.B;

            return Vector3.Distance(nodeA.Position, toward) <= Vector3.Distance(nodeB.Position, toward)
                ? TrackSegment.End.A
                : TrackSegment.End.B;
        }

        /// <summary>
        /// Plans a far-end posed OrderWaypoint for delivering cars to a destination track so the
        /// delivering cut spots all the way to the far end of the track with the locomotive on the open side.
        /// </summary>
        internal static OrderWaypoint PlanDeliveryOrder(BaseLocomotive locomotive, WaybillDeliveryOption option, out Location resolvedTarget, out bool isPosed)
        {
            isPosed = false;
            resolvedTarget = PickFarEndTarget(locomotive, option.Spans, out Location? otherEnd);
            if (!resolvedTarget.IsValid)
            {
                resolvedTarget = option.TargetLocation.Clamped();
            }

            if (locomotive != null && Graph.Shared != null && resolvedTarget.IsValid)
            {
                try
                {
                    List<Car> consist = [.. locomotive.EnumerateCoupled(Car.LogicalEnd.A)];
                    bool MatchesDest(Car c) => SmartSwitchingService.IsFreightOrPassengerCar(c)
                        && c.Waybill.HasValue
                        && !c.Waybill.Value.Completed
                        && c.Waybill.Value.Destination.Identifier == option.PositionId;

                    int total = consist.Count(MatchesDest);
                    if (total > 0 && total < consist.Count)
                    {
                        bool atA = consist.TakeWhile(MatchesDest).Count() == total;
                        bool atB = !atA && Enumerable.Reverse(consist).TakeWhile(MatchesDest).Count() == total;

                        if (atA || atB)
                        {
                            TrackSegment.End bodySide = ComputeBodySide(resolvedTarget, otherEnd);
                            PlacementPlan plan = PosedWaypoint.Plan(
                                locomotive,
                                Graph.Shared.Current,
                                resolvedTarget,
                                null,
                                atA ? WaypointEnd.A : WaypointEnd.B,
                                WaypointPose.ToBodyToward(bodySide));

                            if (plan.IsPlanned && plan.Waypoint.HasValue)
                            {
                                isPosed = true;
                                return plan.Waypoint.Value;
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    ModLocator.Loader?.LogDebug($"PlanDeliveryOrder posed fallback: {e.Message}");
                }
            }

            return new OrderWaypoint(Graph.LocationToString(resolvedTarget.Clamped()), null);
        }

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
                List<TrackSpan> spans = (pos.Spans ?? Array.Empty<TrackSpan>())
                    .Where(s => s != null && s.IsValid && (s.lower.HasValue || s.upper.HasValue))
                    .ToList();

                if (spans.Count == 0)
                {
                    IndustryComponent comp = OpsController.Shared.AllIndustryComponents
                        .FirstOrDefault(c => c != null && c.Identifier == pos.Identifier);
                    if (comp?.TrackSpans != null)
                    {
                        spans = comp.TrackSpans
                            .Where(s => s != null && s.IsValid && (s.lower.HasValue || s.upper.HasValue))
                            .ToList();
                    }
                }
                if (spans.Count == 0) continue;

                TrackSpan firstSpan = spans[0];
                Location refLoc = (firstSpan.lower ?? firstSpan.upper).Value.Clamped();
                try
                {
                    if (firstSpan.lower.HasValue)
                        refLoc = Graph.Shared.LocationByMoving(firstSpan.lower.Value, firstSpan.Length * 0.5f, false, true).Clamped();
                }
                catch { }

                string area = OpsController.Shared.ClosestAreaForGamePosition(refLoc.GetPosition())?.name ?? "";
                string trackName = !string.IsNullOrEmpty(pos.DisplayName) ? pos.DisplayName : pos.Identifier;
                float dist = Vector3.Distance(locoPos, refLoc.GetPosition());
                int count = group.Count();

                // Check if all cars for this destination sit together at either end of the consist
                bool matchesPos(Car c) => SmartSwitchingService.IsFreightOrPassengerCar(c)
                    && c.Waybill.HasValue
                    && !c.Waybill.Value.Completed
                    && c.Waybill.Value.Destination.Identifier == pos.Identifier;
                bool readyAtEnd = consist.TakeWhile(matchesPos).Count() == count
                    || Enumerable.Reverse(consist).TakeWhile(matchesPos).Count() == count;

                bool isDeadEnd = spans.Any(s =>
                    (s.lower.HasValue && SmartSwitchingService.IsDeadEndTrack(s.lower.Value.segment))
                    || (s.upper.HasValue && SmartSwitchingService.IsDeadEndTrack(s.upper.Value.segment)));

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
                    Spans = spans,
                    TargetLocation = refLoc,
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
