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
        public int PlannedCarCount { get; set; }
        public int SpottedCarCount { get; set; }
        public bool HasPlannedCars => PlannedCarCount > 0;
        public bool HasSpottedCars => SpottedCarCount > 0;
        public bool ReadyAtEnd { get; set; }
        public bool IsDeadEnd { get; set; }
        public bool IsOccupied { get; set; }
        public string DisplayLabel { get; set; }
    }

    internal sealed class DeliveryPlanResult
    {
        public OrderWaypoint Order { get; set; }
        public Location ResolvedTarget { get; set; }
        public bool IsPosed { get; set; }
        public bool CoupledToStanding { get; set; }
        public Car TargetCar { get; set; }
        public Car.End? TargetCarEnd { get; set; }
        public int DeliverCount { get; set; }
        public bool CarsAtEnd { get; set; }
        public bool CannotFitSpotted { get; set; }
        public string WarningMessage { get; set; }
        public float FreeMeters { get; set; }
        public float NeededMeters { get; set; }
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

                        if (ends.Count == 2 && reachable.Count == 1)
                        {
                            // One end of the span is reachable (the open entry end) and the opposite
                            // end is blocked (e.g. standing cars already occupy the far half of the
                            // interchange/siding). Target the deepest clear spot in front of the
                            // standing cars with bodySide pointing back toward the open entry switch,
                            // never at the entry switch pointing into the standing cars!
                            Location openEnd = reachable[0].Location;
                            Location blockedEnd = ends[1 - reachable[0].Index];
                            Location deepest = FindDeepestOpenSpot(locomotive, span, openEnd, blockedEnd);
                            best = deepest;
                            if (Graph.Shared.GetDistanceBetweenClose(deepest, openEnd) < 1f)
                            {
                                // Track is full right up to openEnd: set bestOther outward past openEnd
                                // (away from blockedEnd) so the locomotive stays on the open switch side.
                                TrackSegment.End inward = ComputeBodySide(openEnd, blockedEnd);
                                TrackSegment.End outward = inward == TrackSegment.End.A ? TrackSegment.End.B : TrackSegment.End.A;
                                bestOther = Graph.Shared.Current.LocationByMoving(WaypointPose.IntoBody(openEnd, outward), 10f, false, true).Clamped();
                            }
                            else
                            {
                                bestOther = openEnd;
                            }
                        }
                        else
                        {
                            List<float?> sameDir = ahead.All(d => d.HasValue)
                                ? ahead
                                : (back != null && back.All(d => d.HasValue) ? back : null);

                            int farIdx = sameDir != null
                                ? sameDir.IndexOf(sameDir.Max())
                                : reachable.OrderByDescending(c => c.Distance.Value).First().Index;

                            best = ends[farIdx];
                            bestOther = ends.Count > 1 ? ends[1 - farIdx] : (Location?)null;
                        }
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

        private const float StandingCarClearanceMeters = 4.0f;
        private const float FitToleranceMeters = 2.5f;

        internal static List<TrackSpan> ResolveSpansForPositionId(string positionId, out string trackName)
        {
            trackName = positionId ?? "";
            List<TrackSpan> spans = [];
            if (string.IsNullOrEmpty(positionId) || OpsController.Shared == null)
                return spans;

            try
            {
                OpsCarPosition pos = OpsController.Shared.ResolveOpsCarPosition(positionId);
                if (!string.IsNullOrEmpty(pos.DisplayName))
                    trackName = pos.DisplayName;
                if (pos.Spans != null)
                {
                    spans = pos.Spans
                        .Where(s => s != null && s.IsValid && (s.lower.HasValue || s.upper.HasValue))
                        .ToList();
                }
            }
            catch { }

            if (spans.Count == 0)
            {
                IndustryComponent comp = OpsController.Shared.AllIndustryComponents
                    .FirstOrDefault(c => c != null && c.Identifier == positionId);
                if (comp != null)
                {
                    if (!string.IsNullOrEmpty(comp.DisplayName))
                        trackName = comp.DisplayName;
                    if (comp.TrackSpans != null)
                    {
                        spans = comp.TrackSpans
                            .Where(s => s != null && s.IsValid && (s.lower.HasValue || s.upper.HasValue))
                            .ToList();
                    }
                }
            }

            return spans;
        }

        private static float MeasureFreeSpanMeters(IGraphView view, TrackSpan span, Location outwardMark, HashSet<Car> ownCars, Car standingCar)
        {
            if (view == null || span == null || !outwardMark.IsValid)
                return 0f;

            const float step = 1.0f;
            float maxDist = Math.Max(span.Length, 10f) + 2f;
            float free = 0f;
            Location cursor = outwardMark;

            for (float d = step; d <= maxDist; d += step)
            {
                Location next;
                try
                {
                    next = view.LocationByMoving(outwardMark, d, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true);
                }
                catch
                {
                    break;
                }

                if (!next.IsValid)
                    break;
                if (d > step && Graph.Shared != null && Graph.Shared.GetDistanceBetweenClose(cursor, next) < 0.05f)
                    break;
                cursor = next;

                bool inSpan;
                try { inSpan = span.Contains(next); }
                catch { inSpan = false; }
                if (!inSpan)
                    break;

                Car hit = TrainController.Shared?.CheckForCarAtPoint(Graph.Shared.GetPosition(next));
                if (hit != null && hit != standingCar && !ownCars.Contains(hit))
                    break;

                free = d;
            }

            return free;
        }

        /// <summary>
        /// Plans a delivery to a destination track. If the track is empty, spots cars at the far end.
        /// If standing cars already occupy the track, plans coupling onto the open standing car (so a
        /// post-coupling dropoff spots our delivered cars cleanly behind them) — or reports
        /// CannotFitSpotted if there isn't enough free room on the track to spot our cars.
        /// </summary>
        internal static DeliveryPlanResult PlanSmartDelivery(
            BaseLocomotive locomotive,
            string positionId,
            string trackName,
            IReadOnlyList<TrackSpan> spans = null,
            Location? fallbackLocation = null)
        {
            var result = new DeliveryPlanResult();
            if (locomotive == null || Graph.Shared == null || string.IsNullOrEmpty(positionId))
                return result;

            List<TrackSpan> validSpans = spans != null
                ? spans.Where(s => s != null && s.IsValid && (s.lower.HasValue || s.upper.HasValue)).ToList()
                : [];
            if (validSpans.Count == 0)
            {
                validSpans = ResolveSpansForPositionId(positionId, out string resolvedName);
                if (string.IsNullOrEmpty(trackName))
                    trackName = resolvedName;
            }
            if (string.IsNullOrEmpty(trackName))
                trackName = positionId;
            if (validSpans.Count == 0)
            {
                if (fallbackLocation.HasValue && fallbackLocation.Value.IsValid)
                {
                    result.ResolvedTarget = fallbackLocation.Value.Clamped();
                    result.Order = new OrderWaypoint(Graph.LocationToString(result.ResolvedTarget), null);
                }
                return result;
            }

            List<Car> consist = [.. locomotive.EnumerateCoupled(Car.LogicalEnd.A)];
            HashSet<Car> ownCars = [.. consist];
            bool MatchesDest(Car c) => SmartSwitchingService.IsFreightOrPassengerCar(c)
                && c.Waybill.HasValue
                && c.Waybill.Value.Destination.Identifier == positionId;

            List<Car> deliverCars = [.. consist.Where(MatchesDest)];
            bool atA = deliverCars.Count > 0 && deliverCars.Count < consist.Count
                && consist.TakeWhile(MatchesDest).Count() == deliverCars.Count;
            bool atB = !atA && deliverCars.Count > 0 && deliverCars.Count < consist.Count
                && Enumerable.Reverse(consist).TakeWhile(MatchesDest).Count() == deliverCars.Count;
            float deliverLength = deliverCars.Count > 0 ? AutoEngineerPlanner.CalculateTotalLength(deliverCars) : 0f;

            result.DeliverCount = deliverCars.Count;
            result.CarsAtEnd = atA || atB;
            result.NeededMeters = deliverLength;

            // Partition spans into empty vs occupied by standing cars (excluding our own consist)
            List<TrackSpan> emptySpans = [];
            List<(TrackSpan Span, List<Car> Standing)> occupiedSpans = [];
            foreach (TrackSpan span in validSpans)
            {
                List<Car> onSpan = [];
                try { TrainController.Shared?.GetCarsOnSpan(span, onSpan); }
                catch { }
                onSpan.RemoveAll(c => c == null || c.IsInBardo || ownCars.Contains(c));
                if (onSpan.Count == 0)
                    emptySpans.Add(span);
                else
                    occupiedSpans.Add((span, onSpan));
            }

            // If there is an empty span available, prefer delivering to the empty span normally.
            if (emptySpans.Count > 0)
            {
                result.Order = PlanDeliveryOrderOnSpans(locomotive, positionId, emptySpans, fallbackLocation, out Location resolved, out bool isPosed);
                result.ResolvedTarget = resolved;
                result.IsPosed = isPosed;
                return result;
            }

            // All spans have standing cars. If we have cars to deliver, plan coupling onto the standing cut
            // and verify there is enough remaining span length to get our delivered cars spotted.
            if (occupiedSpans.Count > 0 && deliverCars.Count > 0)
            {
                var view = Graph.Shared.Current;
                bool forward = new AutoEngineerPersistence(locomotive.KeyValueObject).Orders.Forward;
                float totalLength = AutoEngineerPlanner.CalculateTotalLength(consist);
                WaypointEnd[] arrivingEnds = atA
                    ? [WaypointEnd.A]
                    : (atB ? [WaypointEnd.B] : [WaypointEnd.A, WaypointEnd.B]);

                OrderWaypoint? bestFitOrder = null;
                Car bestFitCar = null;
                Car.End? bestFitEnd = null;
                Location bestFitMark = Location.Invalid;
                float bestFitCost = float.MaxValue;
                float bestFitFree = 0f;

                OrderWaypoint? bestAnyOrder = null;
                Location bestAnyMark = Location.Invalid;
                float bestAnyCost = float.MaxValue;

                float maxFreeMeters = 0f;
                int totalStandingCount = 0;

                foreach (var (span, onSpan) in occupiedSpans)
                {
                    totalStandingCount += onSpan.Count;

                    // Expand to full standing cuts so we inspect the true uncoupled outer ends
                    HashSet<Car> seenStanding = [];
                    List<(Car Car, Car.End End)> outerEnds = [];
                    foreach (Car sc in onSpan)
                    {
                        if (!seenStanding.Add(sc)) continue;
                        List<Car> cut = [.. sc.EnumerateCoupled(Car.LogicalEnd.A)];
                        foreach (Car c in cut) seenStanding.Add(c);
                        if (cut.Count == 0) continue;

                        List<Car> endsToCheck = cut.Count > 1 ? [cut[0], cut[cut.Count - 1]] : [cut[0]];
                        foreach (Car cand in endsToCheck.Distinct())
                        {
                            foreach (Car.End end in new[] { Car.End.F, Car.End.R })
                            {
                                if (!cand[cand.EndToLogical(end)].IsCoupled)
                                    outerEnds.Add((cand, end));
                            }
                        }
                    }

                    foreach (var (candCar, candEnd) in outerEnds)
                    {
                        Location mark;
                        try { mark = PosedWaypoint.CouplerMark(view, candCar, candEnd); }
                        catch { continue; }

                        float freeMeters = MeasureFreeSpanMeters(view, span, mark, ownCars, candCar);
                        if (freeMeters > maxFreeMeters)
                            maxFreeMeters = freeMeters;

                        bool fits = freeMeters + FitToleranceMeters >= deliverLength;
                        BodyToward bodyToward = WaypointPose.ToBodyToward(PosedWaypoint.CouplerBodySide(mark));

                        foreach (WaypointEnd arriving in arrivingEnds)
                        {
                            OrderWaypoint? planned = null;
                            float cost = float.MaxValue;

                            try
                            {
                                PlacementPlan plan = PosedWaypoint.Plan(locomotive, view, mark, candCar.id, arriving, bodyToward, null, candEnd);
                                if (plan.IsPlanned && plan.Waypoint.HasValue)
                                {
                                    planned = plan.Waypoint.Value;
                                    cost = plan.RouteDistance;
                                }
                            }
                            catch { }

                            if (!planned.HasValue)
                            {
                                try
                                {
                                    OrderWaypoint revCand = PosedWaypoint.CoupleOrder(locomotive, view, candCar, candEnd, arriving);
                                    if (AutoEngineerPlanner.TryPlanRoute(locomotive, consist, totalLength, !forward, revCand, view, out _, out _, out _, out float revDist, out _))
                                    {
                                        planned = revCand;
                                        cost = revDist + 100f;
                                    }
                                }
                                catch { }
                            }

                            if (!planned.HasValue)
                                continue;

                            if (cost < bestAnyCost)
                            {
                                bestAnyCost = cost;
                                bestAnyOrder = planned;
                                bestAnyMark = mark;
                            }

                            if (fits && cost < bestFitCost)
                            {
                                bestFitCost = cost;
                                bestFitOrder = planned;
                                bestFitCar = candCar;
                                bestFitEnd = candEnd;
                                bestFitMark = mark;
                                bestFitFree = freeMeters;
                            }
                        }
                    }
                }

                if (bestFitOrder.HasValue && bestFitCar != null)
                {
                    result.Order = bestFitOrder.Value;
                    result.ResolvedTarget = bestFitMark;
                    result.IsPosed = true;
                    result.CoupledToStanding = true;
                    result.TargetCar = bestFitCar;
                    result.TargetCarEnd = bestFitEnd;
                    result.FreeMeters = bestFitFree;
                    return result;
                }

                // Standing cars prevent spotting our delivery cars cleanly — report warning + fallback location
                result.CannotFitSpotted = true;
                result.FreeMeters = maxFreeMeters;
                int freeFt = Mathf.RoundToInt(maxFreeMeters * 3.28084f);
                int needFt = Mathf.RoundToInt(deliverLength * 3.28084f);
                string carsWord = deliverCars.Count == 1 ? "1 car" : $"{deliverCars.Count} cars";
                string standingWord = totalStandingCount == 1 ? "1 car" : $"{totalStandingCount} cars";
                if (maxFreeMeters + FitToleranceMeters < deliverLength)
                {
                    result.WarningMessage = $"{trackName} doesn't have enough open room to spot {carsWord} (~{freeFt} ft open, need ~{needFt} ft; {standingWord} already on track). Clear the track or adjust the waypoint, then retry.";
                }
                else
                {
                    result.WarningMessage = $"{trackName} has {standingWord} already on the track and {locomotive.Ident} couldn't route its delivery cut to couple from the open end (try running around first or clearing the track).";
                }

                if (bestAnyOrder.HasValue && bestAnyMark.IsValid)
                {
                    result.Order = bestAnyOrder.Value;
                    result.ResolvedTarget = bestAnyMark;
                    result.IsPosed = true;
                }
                else
                {
                    result.Order = PlanDeliveryOrderOnSpans(locomotive, positionId, validSpans, fallbackLocation, out Location fbLoc, out bool fbPosed);
                    result.ResolvedTarget = fbLoc;
                    result.IsPosed = fbPosed;
                }
                return result;
            }

            result.Order = PlanDeliveryOrderOnSpans(locomotive, positionId, validSpans, fallbackLocation, out Location defaultTarget, out bool defaultPosed);
            result.ResolvedTarget = defaultTarget;
            result.IsPosed = defaultPosed;
            return result;
        }

        private static OrderWaypoint PlanDeliveryOrderOnSpans(
            BaseLocomotive locomotive,
            string positionId,
            IReadOnlyList<TrackSpan> spans,
            Location? fallbackLocation,
            out Location resolvedTarget,
            out bool isPosed)
        {
            isPosed = false;
            resolvedTarget = PickFarEndTarget(locomotive, spans, out Location? otherEnd);
            if (!resolvedTarget.IsValid && fallbackLocation.HasValue)
            {
                resolvedTarget = fallbackLocation.Value.Clamped();
            }

            if (locomotive != null && Graph.Shared != null && resolvedTarget.IsValid)
            {
                try
                {
                    List<Car> consist = [.. locomotive.EnumerateCoupled(Car.LogicalEnd.A)];
                    bool MatchesDest(Car c) => SmartSwitchingService.IsFreightOrPassengerCar(c)
                        && c.Waybill.HasValue
                        && c.Waybill.Value.Destination.Identifier == positionId;

                    int total = consist.Count(MatchesDest);
                    if (total > 0 && total < consist.Count)
                    {
                        bool atA = consist.TakeWhile(MatchesDest).Count() == total;
                        bool atB = !atA && Enumerable.Reverse(consist).TakeWhile(MatchesDest).Count() == total;

                        if (atA || atB)
                        {
                            TrackSegment.End bodySide = ComputeBodySide(resolvedTarget, otherEnd);
                            WaypointEnd carsEnd = atA ? WaypointEnd.A : WaypointEnd.B;
                            BodyToward bodyToward = WaypointPose.ToBodyToward(bodySide);
                            var view = Graph.Shared.Current;

                            PlacementPlan plan = PosedWaypoint.Plan(
                                locomotive,
                                view,
                                resolvedTarget,
                                null,
                                carsEnd,
                                bodyToward);

                            if (plan.IsPlanned && plan.Waypoint.HasValue)
                            {
                                isPosed = true;
                                return plan.Waypoint.Value;
                            }

                            bool forward = new AutoEngineerPersistence(locomotive.KeyValueObject).Orders.Forward;
                            float length = AutoEngineerPlanner.CalculateTotalLength(consist);
                            OrderWaypoint posedCandidate = PosedWaypoint.Order(locomotive, view, resolvedTarget, carsEnd, bodyToward, null, null, null);
                            if (AutoEngineerPlanner.TryPlanRoute(locomotive, consist, length, !forward, posedCandidate, view, out _, out _, out _, out _, out _))
                            {
                                isPosed = true;
                                return posedCandidate;
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    ModLocator.Loader?.LogDebug($"PlanDeliveryOrderOnSpans posed fallback: {e.Message}");
                }
            }

            return new OrderWaypoint(Graph.LocationToString(resolvedTarget.Clamped()), null);
        }

        /// <summary>
        /// When one end of a TrackSpan is open (entry switch) and the opposite end is blocked by
        /// standing cars (e.g. a partially full interchange or industry track), finds the deepest
        /// clear location just short of the nearest standing car so delivered cars spot cleanly
        /// against the existing cut while the locomotive remains on the open switch end.
        /// </summary>
        private static Location FindDeepestOpenSpot(BaseLocomotive locomotive, TrackSpan span, Location openEnd, Location blockedEnd)
        {
            Graph graph = Graph.Shared;
            TrainController tc = TrainController.Shared;
            if (graph == null || tc == null || span == null)
                return openEnd;

            try
            {
                var view = graph.Current;
                HashSet<Car> ownCars = locomotive != null ? [.. locomotive.EnumerateCoupled()] : [];
                List<Car> onSpan = [];
                tc.GetCarsOnSpan(span, onSpan);
                onSpan.RemoveAll(c => c == null || ownCars.Contains(c));

                Vector3 openPos = graph.GetPosition(openEnd);

                if (onSpan.Count > 0)
                {
                    Location? closestMark = null;
                    float closestDist = float.MaxValue;

                    // Prefer uncoupled outer couplers of the standing cut facing the open end
                    foreach (bool uncoupledOnly in new[] { true, false })
                    {
                        foreach (Car car in onSpan)
                        {
                            foreach (Car.End end in new[] { Car.End.F, Car.End.R })
                            {
                                if (uncoupledOnly && car[car.EndToLogical(end)].IsCoupled)
                                    continue;
                                Location mark = PosedWaypoint.CouplerMark(view, car, end);
                                float d = Vector3.Distance(graph.GetPosition(mark), openPos);
                                if (d < closestDist)
                                {
                                    closestDist = d;
                                    closestMark = mark;
                                }
                            }
                        }
                        if (closestMark.HasValue)
                            break;
                    }

                    if (closestMark.HasValue && closestDist > StandingCarClearanceMeters + 1f)
                    {
                        Location mark = closestMark.Value;
                        // Ensure moving +StandingCarClearanceMeters along mark moves TOWARD openEnd
                        Location stepFwd = view.LocationByMoving(mark, StandingCarClearanceMeters, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true).Clamped();
                        Location stepBack = view.LocationByMoving(mark.Flipped(), StandingCarClearanceMeters, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true).Clamped();
                        Location chosen = Vector3.Distance(graph.GetPosition(stepFwd), openPos) <= Vector3.Distance(graph.GetPosition(stepBack), openPos)
                            ? stepFwd
                            : stepBack;
                        if (chosen.IsValid)
                            return chosen;
                    }
                }
                else
                {
                    // No cars on the span itself (e.g. obstacle is just past blockedEnd); back off slightly from blockedEnd toward openEnd
                    Vector3 blockedPos = graph.GetPosition(blockedEnd);
                    if (Vector3.Distance(openPos, blockedPos) > StandingCarClearanceMeters + 2f)
                    {
                        Location stepA = view.LocationByMoving(blockedEnd, StandingCarClearanceMeters, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true).Clamped();
                        Location stepB = view.LocationByMoving(blockedEnd.Flipped(), StandingCarClearanceMeters, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true).Clamped();
                        Location chosen = Vector3.Distance(graph.GetPosition(stepA), openPos) <= Vector3.Distance(graph.GetPosition(stepB), openPos)
                            ? stepA
                            : stepB;
                        if (chosen.IsValid)
                            return chosen;
                    }
                }
            }
            catch (Exception e)
            {
                ModLocator.Loader?.LogDebug($"FindDeepestOpenSpot fallback: {e.Message}");
            }

            return openEnd;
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
            return PlanDeliveryOrderOnSpans(locomotive, option.PositionId, option.Spans, option.TargetLocation, out resolvedTarget, out isPosed);
        }

        /// <summary>
        /// Returns the locomotive's projected consist (after all earlier queued pickups/couplings/cuts)
        /// when available, otherwise its current live consist. Also outputs the set of currently coupled
        /// car IDs so callers can tell which cars are already on the train vs planned to be picked up.
        /// </summary>
        private static List<Car> GetEffectiveConsistForDelivery(BaseLocomotive locomotive, out HashSet<string> liveCarIds)
        {
            liveCarIds = [];
            if (locomotive == null) return [];

            List<Car> live = [.. locomotive.EnumerateCoupled(Car.LogicalEnd.A)];
            foreach (Car c in live)
            {
                if (c != null) liveCarIds.Add(c.id);
            }

            List<Car> projected = ConsistForecastService.GetProjectedConsist(locomotive);
            if (projected != null && projected.Count > 0)
            {
                return projected;
            }
            return live;
        }

        internal static bool HasActiveWaybills(BaseLocomotive locomotive)
        {
            if (locomotive == null) return false;
            foreach (Car car in GetEffectiveConsistForDelivery(locomotive, out _))
            {
                if (SmartSwitchingService.IsFreightOrPassengerCar(car)
                    && car.Waybill.HasValue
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

            List<Car> consist = GetEffectiveConsistForDelivery(locomotive, out HashSet<string> liveCarIds);
            Vector3 locoPos = locomotive.LocationF.GetPosition();

            var groups = consist
                .Where(c => SmartSwitchingService.IsFreightOrPassengerCar(c)
                    && c.Waybill.HasValue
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
                List<Car> groupCars = group.ToList();
                int count = groupCars.Count;
                int plannedCount = groupCars.Count(c => !liveCarIds.Contains(c.id));
                int spottedCount = groupCars.Count(c => c.Waybill.HasValue && c.Waybill.Value.Completed);

                // Check if all cars for this destination sit together at either end of the consist
                bool matchesPos(Car c) => SmartSwitchingService.IsFreightOrPassengerCar(c)
                    && c.Waybill.HasValue
                    && c.Waybill.Value.Destination.Identifier == pos.Identifier;
                bool readyAtEnd = consist.TakeWhile(matchesPos).Count() == count
                    || Enumerable.Reverse(consist).TakeWhile(matchesPos).Count() == count;

                bool isDeadEnd = spans.Any(s =>
                    (s.lower.HasValue && SmartSwitchingService.IsDeadEndTrack(s.lower.Value.segment))
                    || (s.upper.HasValue && SmartSwitchingService.IsDeadEndTrack(s.upper.Value.segment)));

                HashSet<Car> ownSet = [.. consist];
                bool isOccupied = spans.All(s =>
                {
                    List<Car> onSpan = [];
                    try { TrainController.Shared?.GetCarsOnSpan(s, onSpan); }
                    catch { }
                    return onSpan.Any(c => c != null && !c.IsInBardo && !ownSet.Contains(c));
                });

                string baseName = string.IsNullOrEmpty(area) || trackName.IndexOf(area, StringComparison.OrdinalIgnoreCase) >= 0
                    ? trackName
                    : $"{area} — {trackName}";
                string plannedTag = plannedCount == 0
                    ? ""
                    : (plannedCount == count ? " [planned]" : $" [+{plannedCount} planned]");
                string spottedTag = spottedCount == 0
                    ? ""
                    : (spottedCount == count ? " [re-spot]" : $" [+{spottedCount} spotted]");
                string endTag = readyAtEnd ? "" : " [mid-train]";
                string deadTag = isDeadEnd ? " [dead-end]" : "";
                string occTag = isOccupied ? " [occupied]" : "";
                string display = $"{baseName} — {count} car{(count == 1 ? "" : "s")} ({RouteAdvisorService.FormatDistance(dist)}){plannedTag}{spottedTag}{endTag}{deadTag}{occTag}";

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
                    PlannedCarCount = plannedCount,
                    SpottedCarCount = spottedCount,
                    ReadyAtEnd = readyAtEnd,
                    IsDeadEnd = isDeadEnd,
                    IsOccupied = isOccupied,
                    DisplayLabel = display
                });
            }

            return options.OrderBy(o => o.DistanceMeters).ToList();
        }
    }
}
