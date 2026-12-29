using Game.Messages;
using Game.State;
using Model;
using Model.AI;
using Model.Ops;
using System;
using System.Collections.Generic;
using System.Linq;
using Track;
using Track.Signals;
using UnityEngine;

namespace WaypointQueue.Services
{
    /// <summary>
    /// Passenger station selection, multi-track station labeling (Main track / Siding),
    /// platform pass-through target planning, coach seat tracking, and automatic coach
    /// destination ticking for non-timetable passenger trains.
    /// Adapted from QbanRambo's Train Orders (Passengers.cs, StationTracks.cs, TrackWalk.cs — MIT License).
    /// </summary>
    internal static class PassengerService
    {
        private const string PassengerLoadId = "rr/passengers";
        private const float WalkLimit = 2000f;
        private const int UnsignalledWeight = 10;
        private const float SwitchClearance = 15f;
        private const float EndClearance = 2f;
        private const int MaxWalkSegments = 200;

        private static readonly string[] CardinalSides = ["north", "northeast", "east", "southeast", "south", "southwest", "west", "northwest"];
        private static readonly Dictionary<string, List<(string SpanId, string Label)>> TrackOptionsCache = [];
        private static HashSet<TrackSegment> _signalledSegments;

        internal static void ResetCache()
        {
            TrackOptionsCache.Clear();
            _signalledSegments = null;
        }

        internal static List<Car> Coaches(Car locomotive)
        {
            if (locomotive == null) return [];
            return locomotive.EnumerateCoupled().Where(c => c.IsPassengerCar()).ToList();
        }

        internal static (int Riders, int Seats) GetSeats(Car locomotive)
        {
            int riders = 0;
            int seats = 0;
            foreach (Car coach in Coaches(locomotive))
            {
                var slot = coach.Definition?.LoadSlots?.FirstOrDefault(s => s.RequiredLoadIdentifier == PassengerLoadId);
                if (slot == null) continue;
                seats += (int)Math.Round(slot.MaximumCapacity);
                riders += coach.GetPassengerMarker()?.TotalPassengers ?? 0;
            }
            return (riders, seats);
        }

        internal static string GetBoardingSignature(Car locomotive)
        {
            return string.Join("|", Coaches(locomotive).Select(coach =>
            {
                var marker = coach.GetPassengerMarker();
                return marker.HasValue ? $"{coach.id}:{marker.Value.TotalPassengers}:{marker.Value.Groups.Count}" : coach.id;
            }));
        }

        internal static List<PassengerStop> GetAvailableStations(BaseLocomotive locomotive = null)
        {
            List<PassengerStop> stops = GetAllStops().Values
                .Where(s => s != null && s.IsEnabledReachable)
                .ToList();

            if (locomotive == null)
                return stops.OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();

            Vector3 locoPos = locomotive.LocationF.GetPosition();
            return stops.OrderBy(s => Vector3.Distance(locoPos, GetStopCenter(s))).ToList();
        }

        internal static PassengerStop FindStop(string stationId)
        {
            if (string.IsNullOrEmpty(stationId)) return null;
            return GetAllStops().TryGetValue(stationId, out PassengerStop stop) ? stop : null;
        }

        internal static string GetStationName(string stationId) => FindStop(stationId)?.DisplayName ?? "station";

        internal static Vector3 GetStopCenter(PassengerStop stop)
        {
            if (stop == null || Graph.Shared == null) return Vector3.zero;
            List<TrackSpan> spans = GetSpans(stop);
            if (spans.Count == 0) return Vector3.zero;
            return SpanCenter(Graph.Shared, spans[0]);
        }

        internal static Location GetFallbackStopLocation(PassengerStop stop, string spanId = null)
        {
            List<TrackSpan> spans = GetChosenSpans(stop, spanId);
            TrackSpan span = spans.FirstOrDefault(s => s != null && s.IsValid && s.lower.HasValue);
            if (span == null) return Location.Invalid;
            try
            {
                return Graph.Shared.LocationByMoving(span.lower.Value, span.Length * 0.5f, false, true).Clamped();
            }
            catch
            {
                return span.lower.Value.Clamped();
            }
        }

        internal static List<TrackSpan> GetSpans(PassengerStop stop)
        {
            return (stop?.Spans ?? Array.Empty<TrackSpan>()).Where(s => s != null).ToList();
        }

        internal static List<(string SpanId, string Label)> GetTrackOptions(PassengerStop stop)
        {
            if (stop == null || string.IsNullOrEmpty(stop.identifier)) return [];
            if (TrackOptionsCache.TryGetValue(stop.identifier, out var cached)) return cached;

            List<(string SpanId, string Label)> options = [];
            try
            {
                options = BuildTrackOptions(stop);
            }
            catch (Exception ex)
            {
                ModLocator.Loader?.LogDebug($"PassengerService: couldn't classify tracks for {stop.DisplayName}: {ex.Message}");
            }
            TrackOptionsCache[stop.identifier] = options;
            return options;
        }

        internal static string GetTrackLabel(PassengerStop stop, string spanId)
        {
            if (string.IsNullOrEmpty(spanId)) return "Shortest route";
            var match = GetTrackOptions(stop).FirstOrDefault(o => o.SpanId == spanId);
            return string.IsNullOrEmpty(match.Label) ? "Shortest route" : match.Label;
        }

        internal static List<TrackSpan> GetChosenSpans(PassengerStop stop, string spanId)
        {
            List<TrackSpan> spans = GetSpans(stop);
            if (string.IsNullOrEmpty(spanId)) return spans;
            List<TrackSpan> chosen = spans.Where(s => s.id == spanId).ToList();
            return chosen.Count > 0 ? chosen : spans;
        }

        internal static bool IsOnStop(PassengerStop stop, ICollection<Car> train)
        {
            List<Car> onSpan = [];
            foreach (TrackSpan span in GetSpans(stop))
            {
                onSpan.Clear();
                TrainController.Shared.GetCarsOnSpan(span, onSpan);
                if (onSpan.Any(train.Contains)) return true;
            }
            return false;
        }

        internal static bool IsOnTimetable(Car locomotive)
        {
            if (locomotive == null || string.IsNullOrEmpty(locomotive.trainCrewId)) return false;
            var controller = global::Model.Ops.Timetable.TimetableController.Shared;
            return controller != null && controller.TryGetTrainForTrainCrewId(locomotive.trainCrewId, out _);
        }

        /// <summary>
        /// Automatically ticks upcoming queued station stops on coupled coaches when the train
        /// is not assigned to a timetable, so passengers board for the stops in this queue.
        /// </summary>
        internal static void KeepUpcomingCoachDestinations(BaseLocomotive locomotive, IList<ManagedWaypoint> queue)
        {
            if (locomotive == null || queue == null || queue.Count == 0 || IsOnTimetable(locomotive))
                return;

            List<Car> coaches = Coaches(locomotive);
            if (coaches.Count == 0) return;

            List<string> upcomingStationIds = queue
                .Where(w => w != null && w.IsStationOrder)
                .Select(w => w.StationId)
                .Distinct()
                .ToList();

            if (upcomingStationIds.Count == 0) return;

            Dictionary<string, PassengerStop> stops = GetAllStops();
            HashSet<Car> train = [.. locomotive.EnumerateCoupled()];
            HashSet<string> here = [.. upcomingStationIds.Where(id => stops.TryGetValue(id, out var s) && IsOnStop(s, train))];

            foreach (Car coach in coaches)
            {
                HashSet<string> current = coach.GetPassengerMarker()?.Destinations ?? [];
                List<string> missing = upcomingStationIds
                    .Where(id => stops.ContainsKey(id) && !here.Contains(id) && !current.Contains(id))
                    .ToList();
                if (missing.Count == 0) continue;

                List<string> updated = current.Concat(missing).Distinct().ToList();
                StateManager.ApplyLocal(new SetPassengerDestinations(coach.id, updated));
            }
        }

        internal static bool TryPlanStationTarget(
            BaseLocomotive locomotive,
            PassengerStop stop,
            string trackSpanId,
            out Location target,
            out bool fellBackToShortest,
            out string failure)
        {
            target = Location.Invalid;
            fellBackToShortest = false;
            failure = null;

            if (locomotive == null || stop == null || Graph.Shared == null)
            {
                failure = "Station or locomotive unavailable";
                return false;
            }

            bool hasSpecificTrack = !string.IsNullOrEmpty(trackSpanId);
            List<TrackSpan> chosenSpans = GetChosenSpans(stop, trackSpanId);
            Location? planned = PlanOnSpans(locomotive, stop, chosenSpans, keepTrack: hasSpecificTrack, out failure);

            if (!planned.HasValue && hasSpecificTrack)
            {
                planned = PlanOnSpans(locomotive, stop, GetSpans(stop), keepTrack: false, out failure);
                if (planned.HasValue)
                    fellBackToShortest = true;
            }

            if (!planned.HasValue)
                return false;

            target = planned.Value;
            return true;
        }

        private static Location? PlanOnSpans(BaseLocomotive locomotive, PassengerStop stop, IReadOnlyList<TrackSpan> spans, bool keepTrack, out string failure)
        {
            failure = null;
            List<Car> cars = [.. locomotive.EnumerateCoupled()];
            float length = AutoEngineerPlanner.CalculateTotalLength(cars);
            bool forward = new AutoEngineerPersistence(locomotive.KeyValueObject).Orders.Forward;

            Location? best = null;
            float bestFar = 0f;
            float bestNear = float.MaxValue;

            foreach (TrackSpan span in spans)
            {
                if (span == null) continue;
                var reachable = new List<(Location Location, float Distance)>();
                foreach (Location? end in new[] { span.lower, span.upper })
                {
                    if (!end.HasValue) continue;
                    float? distance = RouteDistance(locomotive, cars, length, forward, end.Value, ref failure)
                        ?? RouteDistance(locomotive, cars, length, !forward, end.Value, ref failure);
                    if (distance.HasValue) reachable.Add((end.Value, distance.Value));
                }
                if (reachable.Count == 0) continue;

                float near = reachable.Min(c => c.Distance);
                if (near >= bestNear) continue;

                bestNear = near;
                var far = reachable.OrderByDescending(c => c.Distance).First();
                best = far.Location;
                bestFar = far.Distance;
            }

            if (!best.HasValue || Coaches(locomotive).Count == 0)
                return best;

            return BeyondPlatform(locomotive, cars, length, forward, stop, best.Value, bestFar, keepTrack) ?? best;
        }

        private static Location? BeyondPlatform(BaseLocomotive locomotive, List<Car> cars, float length, bool forward, PassengerStop stop, Location end, float endDistance, bool keepTrack)
        {
            string ignored = null;
            foreach (bool ahead in new[] { true, false })
            {
                Location? walked = WalkTrackAhead(end, ahead, length, stopAtSwitch: keepTrack);
                if (!walked.HasValue) continue;
                Location candidate = walked.Value;
                if (GetSpans(stop).Any(span => SafeContains(span, candidate))) continue;

                float? distance = RouteDistance(locomotive, cars, length, forward, candidate, ref ignored)
                    ?? RouteDistance(locomotive, cars, length, !forward, candidate, ref ignored);
                if (distance.HasValue && distance.Value > endDistance + 1f)
                    return candidate;
            }
            return null;
        }

        private static Location? WalkTrackAhead(Location start, bool ahead, float distance, bool stopAtSwitch)
        {
            Graph graph = Graph.Shared;
            if (graph == null || distance < 1f) return null;
            Location location = ahead ? start : start.Flipped();
            TrackSegment segment = location.segment;
            if (segment == null) return null;

            float travelled = location.DistanceUntilEnd();
            if (travelled >= distance) return location.Moving(distance);

            TrackNode node = segment.NodeForEnd(location.EndIsA ? TrackSegment.End.B : TrackSegment.End.A);
            for (int i = 0; i < MaxWalkSegments && node != null; i++)
            {
                TrackSegment next;
                if (graph.IsSwitch(node))
                {
                    if (stopAtSwitch || !graph.DecodeSwitchAt(node, out TrackSegment enter, out TrackSegment normal, out _))
                        return WalkTrackShort(start, ahead, travelled - SwitchClearance, stopAtSwitch);
                    next = segment == enter ? normal : enter;
                }
                else
                {
                    List<TrackSegment> others = [.. graph.SegmentsConnectedTo(node).Where(other => other != segment)];
                    next = others.Count == 1 ? others[0] : null;
                }

                if (next == null || !SmartSwitchingService.IsUsableSegment(next))
                    return WalkTrackShort(start, ahead, travelled - EndClearance, stopAtSwitch);

                float len = next.GetLength();
                TrackSegment.End entryEnd = next.NodeForEnd(TrackSegment.End.A) == node ? TrackSegment.End.A : TrackSegment.End.B;
                if (travelled + len >= distance) return new Location(next, distance - travelled, entryEnd);

                travelled += len;
                segment = next;
                node = next.GetOtherNode(node);
            }

            return WalkTrackShort(start, ahead, travelled - EndClearance, stopAtSwitch);
        }

        private static Location? WalkTrackShort(Location start, bool ahead, float distance, bool stopAtSwitch)
            => distance < 1f ? null : WalkTrackAhead(start, ahead, distance, stopAtSwitch);

        private static bool SafeContains(TrackSpan span, Location location)
        {
            try { return span != null && span.Contains(location); }
            catch { return false; }
        }

        private static float? RouteDistance(BaseLocomotive locomotive, List<Car> cars, float length, bool forward, Location location, ref string failure)
        {
            var waypoint = new OrderWaypoint(Graph.LocationToString(location), null);
            if (AutoEngineerPlanner.TryPlanRoute(locomotive, cars, length, forward, waypoint, Graph.Shared, out _, out _, out string message, out float distance, out _))
                return distance;
            failure ??= message;
            return null;
        }

        private static Dictionary<string, PassengerStop> GetAllStops()
        {
            return (OpsController.Shared?.Areas ?? Enumerable.Empty<Area>())
                .Where(a => a != null)
                .SelectMany(a => a.Industries)
                .Select(i => i?.PassengerStop)
                .Where(s => s != null && !string.IsNullOrEmpty(s.identifier))
                .GroupBy(s => s.identifier)
                .ToDictionary(g => g.Key, g => g.First());
        }

        // --- Multi-track station labeling (StationTracks) ---

        private static List<(string SpanId, string Label)> BuildTrackOptions(PassengerStop stop)
        {
            List<TrackSpan> spans = GetSpans(stop).Where(s => !string.IsNullOrEmpty(s.id)).ToList();
            if (spans.Count < 2) return [];

            Graph graph = Graph.Shared;
            Dictionary<TrackSpan, Vector3> centers = spans.ToDictionary(s => s, s => SpanCenter(graph, s));
            Vector3 mean = centers.Values.Aggregate(Vector3.zero, (sum, c) => sum + c) / centers.Count;
            Vector3 along = SpanAlong(graph, spans[0]);
            Vector3 across = new(along.z, 0f, -along.x);

            Dictionary<TrackSpan, string> sides = spans.ToDictionary(s => s, s =>
            {
                float offset = Vector3.Dot(centers[s] - mean, across);
                return CompassSide(offset >= 0f ? across : -across);
            });

            Dictionary<TrackSpan, int> scores = spans.ToDictionary(s => s, s => TrackScore(graph, s));
            bool knownMainAndSiding = spans.Count == 2 && scores[spans[0]] != scores[spans[1]];

            Dictionary<TrackSpan, string> labels = spans.ToDictionary(s => s, s =>
            {
                if (!knownMainAndSiding) return $"{Capitalize(sides[s])} track";
                bool isMain = scores[s] == scores.Values.Min();
                return isMain ? $"Main track ({sides[s]})" : $"Siding ({sides[s]})";
            });

            foreach (var group in labels.GroupBy(p => p.Value).Where(g => g.Count() > 1).ToList())
            {
                int number = 0;
                foreach (var pair in group.ToList()) labels[pair.Key] = $"{pair.Value} {++number}";
            }

            return spans
                .OrderBy(s => knownMainAndSiding ? scores[s] : 0)
                .Select(s => (s.id, labels[s]))
                .ToList();
        }

        private static int TrackScore(Graph graph, TrackSpan span)
        {
            HashSet<TrackSegment> segments = [.. span.GetSegments().Where(s => s != null)];
            if (segments.Count == 0) return 0;
            int score = segments.Any(SignalledSegments().Contains) ? 0 : UnsignalledWeight;
            foreach (TrackSegment segment in segments)
            {
                foreach (TrackSegment.End end in new[] { TrackSegment.End.A, TrackSegment.End.B })
                {
                    TrackNode node = segment.NodeForEnd(end);
                    if (node == null) continue;
                    List<TrackSegment> outside = [.. graph.SegmentsConnectedTo(node).Where(o => o != null && !segments.Contains(o))];
                    if (outside.Count == 0) continue;
                    if (graph.IsSwitch(node))
                    {
                        if (IsDiverging(graph, node, segment)) score++;
                        continue;
                    }
                    foreach (TrackSegment next in outside)
                    {
                        if (ArrivesDiverging(graph, next, next.GetOtherNode(node))) score++;
                    }
                }
            }
            return score;
        }

        private static bool ArrivesDiverging(Graph graph, TrackSegment segment, TrackNode node)
        {
            float distance = segment.GetLength();
            while (node != null && distance < WalkLimit)
            {
                if (graph.IsSwitch(node)) return IsDiverging(graph, node, segment);
                List<TrackSegment> next = [.. graph.SegmentsConnectedTo(node).Where(o => o != segment)];
                if (next.Count != 1) return false;
                segment = next[0];
                distance += segment.GetLength();
                node = segment.GetOtherNode(node);
            }
            return false;
        }

        private static bool IsDiverging(Graph graph, TrackNode node, TrackSegment segment)
        {
            return graph.DecodeSwitchAt(node, out _, out _, out TrackSegment reversed) && reversed == segment;
        }

        private static HashSet<TrackSegment> SignalledSegments()
        {
            if (_signalledSegments != null) return _signalledSegments;
            _signalledSegments = [];
            var blocks = CTCPanelController.Shared?.AllBlocks;
            if (blocks == null) return _signalledSegments;
            foreach (var block in blocks.Values)
            {
                if (block == null) continue;
                foreach (TrackSpan span in block.GetComponentsInChildren<TrackSpan>())
                {
                    foreach (TrackSegment seg in span.GetSegments())
                    {
                        if (seg != null) _signalledSegments.Add(seg);
                    }
                }
            }
            return _signalledSegments;
        }

        private static Vector3 SpanCenter(Graph graph, TrackSpan span)
        {
            List<Vector3> points = new[] { span.lower, span.upper }
                .Where(l => l.HasValue)
                .Select(l => graph.GetPosition(l.Value))
                .ToList();
            return points.Count == 0 ? Vector3.zero : points.Aggregate(Vector3.zero, (sum, p) => sum + p) / points.Count;
        }

        private static Vector3 SpanAlong(Graph graph, TrackSpan span)
        {
            if (!span.lower.HasValue || !span.upper.HasValue) return Vector3.forward;
            Vector3 dir = graph.GetPosition(span.upper.Value) - graph.GetPosition(span.lower.Value);
            dir.y = 0f;
            return dir.sqrMagnitude < 0.01f ? Vector3.forward : dir.normalized;
        }

        private static string CompassSide(Vector3 direction)
        {
            float angle = Mathf.Repeat(Mathf.Atan2(direction.x, direction.z) * Mathf.Rad2Deg, 360f);
            return CardinalSides[Mathf.RoundToInt(angle / 45f) % CardinalSides.Length];
        }

        private static string Capitalize(string text) => string.IsNullOrEmpty(text) ? text : char.ToUpperInvariant(text[0]) + text.Substring(1);
    }
}
