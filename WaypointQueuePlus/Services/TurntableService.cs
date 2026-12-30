using Helpers;
using Model;
using Model.AI;
using Model.AI.Waypoints;
using Model.Ops;
using System;
using System.Collections.Generic;
using System.Linq;
using Track;
using Track.Search;
using UI.EngineControls;
using UnityEngine;

namespace WaypointQueue.Services
{
    /// <summary>
    /// Discovers map turntables and executes automated turntable orders (Turn around 180°, park in Stall N,
    /// or exit on Lead … — Front first or Tender/Rear first), with centering retries and save/load resume.
    /// Adapted from QbanRambo's Train Orders (Turntables.cs &amp; TurntableRun.cs — MIT License).
    /// </summary>
    internal sealed class TurntableSite
    {
        public TurntableSite(Turntable turntable, string name, List<TurntablePitTrack> tracks)
        {
            Turntable = turntable;
            Name = name;
            Tracks = tracks;
        }

        public Turntable Turntable { get; }
        public TurntableController Controller => Graph.Shared?.TurntableControllerForId(Turntable.id);
        public string Name { get; }
        public List<TurntablePitTrack> Tracks { get; }
        public TrackSegment Bridge => Turntable.BridgeSegment;
        public int Stops => Turntable.subdivisions;
    }

    internal sealed class TurntablePitTrack
    {
        public TurntablePitTrack(int index, TrackNode node, bool stall, string label, HashSet<TrackSegment> segments)
        {
            Index = index;
            Node = node;
            Stall = stall;
            Label = label;
            Segments = segments;
        }

        public int Index { get; }
        public TrackNode Node { get; }
        public bool Stall { get; }
        public string Label { get; }
        public HashSet<TrackSegment> Segments { get; }
    }

    internal static class TurntableService
    {
        private const float WalkDistance = 400f;
        private const int MaxSegments = 60;
        private static readonly string[] Compass = ["N", "NE", "E", "SE", "S", "SW", "W", "NW"];

        internal static List<TurntableSite> GetSites()
        {
            List<TurntableSite> sites = [];
            Graph graph = Graph.Shared;
            if (graph == null) return sites;

            foreach (Turntable turntable in graph.Turntables)
            {
                try
                {
                    TurntableSite site = BuildSite(graph, turntable);
                    if (site != null) sites.Add(site);
                }
                catch (Exception e)
                {
                    ModLocator.Loader?.LogDebug($"WQP: skipped turntable {turntable?.id}: {e.Message}");
                }
            }
            return sites;
        }

        internal static List<TurntableSite> GetSitesNearestFirst(BaseLocomotive locomotive)
        {
            List<TurntableSite> sites = GetSites();
            if (locomotive == null) return sites;
            Vector3 locoPos = locomotive.LocationF.GetPosition();
            return [.. sites.OrderBy(s => Vector3.Distance(locoPos, s.Turntable.Position))];
        }

        internal static TurntableSite Find(string id) => string.IsNullOrEmpty(id) ? null : GetSites().FirstOrDefault(s => s.Turntable.id == id);

        internal static string ExitLabel(TurntableSite site, int? exitIndex)
        {
            if (!exitIndex.HasValue) return "Turn around";
            return site?.Tracks.FirstOrDefault(t => t.Index == exitIndex.Value)?.Label ?? $"Track {exitIndex.Value}";
        }

        internal static string BackFirstLabel(BaseLocomotive locomotive)
        {
            return locomotive != null && locomotive.EnumerateCoupled().Any(c => c.CarType.IsTender)
                ? "Tender first"
                : "Rear first";
        }

        internal static TurntablePitTrack TrackUnder(TurntableSite site, List<Car> cars)
        {
            foreach (TurntablePitTrack track in site.Tracks)
            {
                if (cars.Any(c => track.Segments.Contains(c.LocationA.segment) || track.Segments.Contains(c.LocationB.segment)))
                    return track;
            }
            return null;
        }

        internal static bool IsOccupied(TurntablePitTrack track, HashSet<Car> except)
        {
            var cars = TrainController.Shared?.Cars;
            if (cars == null) return false;
            return cars.Any(c => c != null && !except.Contains(c) && (track.Segments.Contains(c.LocationA.segment) || track.Segments.Contains(c.LocationB.segment)));
        }

        private static TurntableSite BuildSite(Graph graph, Turntable turntable)
        {
            if (turntable?.nodes == null || turntable.BridgeSegment == null || !turntable.IsInitialized)
                return null;
            if (graph.TurntableControllerForId(turntable.id) == null || !SmartSwitchingService.IsUsableSegment(turntable.BridgeSegment))
                return null;

            List<(int Index, TrackNode Node, bool Stall, HashSet<TrackSegment> Segments)> found = [];
            for (int i = 0; i < turntable.nodes.Count; i++)
            {
                TrackNode node = turntable.nodes[i];
                if (node == null) continue;
                TrackSegment segment = graph.SegmentsConnectedTo(node).FirstOrDefault(other => other != turntable.BridgeSegment && SmartSwitchingService.IsUsableSegment(other));
                if (segment == null) continue;
                HashSet<TrackSegment> segments = [];
                bool stall = WalkPitTrack(graph, node, segment, segments);
                found.Add((i, node, stall, segments));
            }
            if (found.Count == 0) return null;

            List<TurntablePitTrack> tracks = [];
            int stallNum = 0;
            Dictionary<string, int> bearingCounts = found
                .Where(e => !e.Stall)
                .GroupBy(e => Bearing(turntable.Position, e.Node.Position))
                .ToDictionary(g => g.Key, g => g.Count());
            Dictionary<string, int> bearingSeen = [];

            foreach (var entry in found)
            {
                string label;
                if (entry.Stall)
                {
                    label = $"Stall {++stallNum}";
                }
                else
                {
                    string bearing = Bearing(turntable.Position, entry.Node.Position);
                    bearingSeen[bearing] = bearingSeen.TryGetValue(bearing, out int count) ? count + 1 : 1;
                    label = bearingCounts[bearing] > 1 ? $"Lead {bearing} {bearingSeen[bearing]}" : $"Lead {bearing}";
                }
                tracks.Add(new TurntablePitTrack(entry.Index, entry.Node, entry.Stall, label, entry.Segments));
            }

            string town = OpsController.Shared?.ClosestAreaForGamePosition(turntable.Position)?.name;
            string name = string.IsNullOrEmpty(town) ? "Turntable" : $"{town} turntable";
            return new TurntableSite(turntable, name, tracks);
        }

        private static bool WalkPitTrack(Graph graph, TrackNode pit, TrackSegment first, HashSet<TrackSegment> segments)
        {
            TrackSegment current = first;
            TrackNode node = first.GetOtherNode(pit);
            float distance = first.GetLength();
            segments.Add(first);
            for (int i = 0; i < MaxSegments && node != null; i++)
            {
                List<TrackSegment> next = [.. graph.SegmentsConnectedTo(node).Where(other => other != current && SmartSwitchingService.IsUsableSegment(other))];
                if (next.Count == 0) return true;
                if (next.Count > 1) return false;
                current = next[0];
                segments.Add(current);
                distance += current.GetLength();
                if (distance > WalkDistance) return false;
                node = current.GetOtherNode(node);
            }
            return false;
        }

        private static string Bearing(Vector3 from, Vector3 to)
        {
            float angle = Mathf.Repeat(Mathf.Atan2(to.x - from.x, to.z - from.z) * Mathf.Rad2Deg, 360f);
            return Compass[Mathf.RoundToInt(angle / 45f) % Compass.Length];
        }
    }

    internal sealed class TurntableRunner
    {
        private const float SettleSeconds = 2f;
        private const float MovingSpeed = 0.5f;
        private const float StartSeconds = 10f;
        private const float OrderSettleSeconds = 2f;
        private const float TurnTimeout = 180f;
        private const float MoveTimeout = 900f;
        private const float EntryOffset = 2f;
        private const float ClearMeters = 6f;
        private const float StallMargin = 2f;
        private const float StallSearch = 500f;
        private const float MinCorrection = 0.12f;
        private const int MaxRetries = 4;
        private const float MetersToFeet = 3.28084f;
        private const float IdleSeconds = 1.5f;
        private const int MaxReissues = 3;

        private readonly BaseLocomotive _locomotive;
        private readonly TurntableSite _site;
        private readonly TurntablePitTrack _goal;
        private readonly bool _tenderFirst;
        private readonly AutoEngineerService _autoEngineerService;
        private readonly List<Car> _cars;
        private readonly string _saved;
        private readonly Action<string> _save;

        private readonly List<TurntablePitTrack> _candidateLeads = [];
        private int _candidateLeadIndex;
        private TurntablePitTrack _entry;
        private Phase _phase;
        private int _targetStop;
        private float _phaseStarted;
        private bool _moved;
        private int _retries;
        private float _shift;
        private string _locationString;
        private float _idleSince = -1f;
        private int _reissues;

        private enum Phase
        {
            Lining = 0,
            Entering = 1,
            Turning = 2,
            Leaving = 3,
            Approaching = 4
        }

        internal TurntableRunner(BaseLocomotive locomotive, TurntableSite site, TurntablePitTrack goal, bool tenderFirst, AutoEngineerService autoEngineerService, string savedState, Action<string> saveState)
        {
            _locomotive = locomotive;
            _site = site;
            _goal = goal;
            _tenderFirst = tenderFirst;
            _autoEngineerService = autoEngineerService;
            _saved = savedState;
            _save = saveState;
            _cars = [.. locomotive.EnumerateCoupled(Car.LogicalEnd.A)];
        }

        private TurntableController Controller => _site.Controller;

        internal bool Done { get; private set; }
        internal string Problem { get; private set; }

        internal string Detail => Done || Problem != null ? null : _phase switch
        {
            Phase.Lining => "lining bridge",
            Phase.Approaching => "approaching turntable",
            Phase.Entering => "entering bridge",
            Phase.Turning => "turning bridge",
            Phase.Leaving => "leaving bridge",
            _ => null
        };

        internal static float CalculateWheelbase(List<Car> cars, out float overhangA, out float overhangB)
        {
            overhangA = 0f;
            overhangB = 0f;
            if (cars == null || cars.Count == 0) return 0f;
            float total = AutoEngineerPlanner.CalculateTotalLength(cars);
            Graph graph = Graph.Shared;
            if (graph == null) return total;

            try
            {
                Car first = cars[0];
                Car last = cars[cars.Count - 1];
                if (first.LocationA.IsValid && first.WheelBoundsA.IsValid)
                    overhangA = Mathf.Clamp(Vector3.Distance(graph.GetPosition(first.LocationA), graph.GetPosition(first.WheelBoundsA)), 0f, first.carLength * 0.4f);
                if (last.LocationB.IsValid && last.WheelBoundsB.IsValid)
                    overhangB = Mathf.Clamp(Vector3.Distance(graph.GetPosition(last.LocationB), graph.GetPosition(last.WheelBoundsB)), 0f, last.carLength * 0.4f);
            }
            catch { }

            return Mathf.Max(0f, total - overhangA - overhangB);
        }

        internal static string CheckRefusal(BaseLocomotive locomotive, TurntableSite site)
        {
            List<Car> cars = [.. locomotive.EnumerateCoupled(Car.LogicalEnd.A)];
            if (cars.Any(SmartSwitchingService.IsFreightOrPassengerCar))
                return "Uncouple cars before using the turntable";
            float totalLength = AutoEngineerPlanner.CalculateTotalLength(cars);
            float wheelbase = CalculateWheelbase(cars, out _, out _);
            float bridge = site.Bridge.GetLength();
            return wheelbase > bridge + 0.05f
                ? $"Too long for the turntable: {wheelbase * MetersToFeet:0} ft wheelbase ({totalLength * MetersToFeet:0} ft overall) on a {bridge * MetersToFeet:0} ft bridge"
                : null;
        }

        internal void Begin()
        {
            foreach (Car car in _cars)
            {
                if (car.air != null && car.air.handbrakeApplied)
                    car.SetHandbrake(false);
            }

            if (TryResume()) return;

            if (OnBridge())
            {
                if (_site.Turntable.TryGetCarBlockingMovement(out _)) Enter();
                else Turn();
                return;
            }

            string failure = null;
            _candidateLeads.Clear();
            _candidateLeadIndex = 0;

            TurntablePitTrack under = TurntableService.TrackUnder(_site, _cars);
            if (under != null)
            {
                _candidateLeads.Add(under);
            }
            else
            {
                _candidateLeads.AddRange(FindCandidateLeads(out failure));
            }

            if (_candidateLeads.Count == 0)
            {
                Fail($"Can't reach the {_site.Name}{(failure == null ? "" : $": {failure}")}");
                return;
            }

            BeginWithCurrentCandidate();
        }

        private void BeginWithCurrentCandidate()
        {
            if (_candidateLeadIndex < 0 || _candidateLeadIndex >= _candidateLeads.Count)
            {
                Fail($"Can't reach the {_site.Name}");
                return;
            }

            TurntablePitTrack entry = _candidateLeads[_candidateLeadIndex];
            if (_goal != null && _goal.Index == entry.Index)
            {
                Done = true;
                return;
            }

            _entry = entry;
            _retries = 0;
            _shift = 0f;
            if (_site.Turntable.IsLinedTo(entry.Node)) Enter();
            else Line(StopFacing(entry.Index, _site.Turntable.Angle), Phase.Lining);
        }

        private bool TryAdvanceCandidateLead(string reason)
        {
            _candidateLeadIndex++;
            if (_candidateLeadIndex < _candidateLeads.Count)
            {
                TurntablePitTrack next = _candidateLeads[_candidateLeadIndex];
                ModLocator.Loader.Log($"WQP Turntable {_site.Turntable.id}: {_locomotive.Ident} switching to alternate lead {next.Label} ({reason})");
                BeginWithCurrentCandidate();
                return true;
            }
            return false;
        }

        private bool TryResume()
        {
            string[] parts = (_saved ?? "").Split(',');
            if (parts.Length != 3 || !int.TryParse(parts[0], out int phase) || !int.TryParse(parts[1], out int entry) || !int.TryParse(parts[2], out int stop))
                return false;

            _entry = entry < 0 ? null : _site.Tracks.FirstOrDefault(t => t.Index == entry);
            if (phase == (int)Phase.Turning && OnBridge())
            {
                ModLocator.Loader.Log($"WQP Turntable {_site.Turntable.id}: resuming turn for {_locomotive.Ident}");
                Line(stop, Phase.Turning);
                return true;
            }
            if (phase != (int)Phase.Leaving) return false;
            if (!Touching())
            {
                Done = true;
                return true;
            }
            ModLocator.Loader.Log($"WQP Turntable {_site.Turntable.id}: resuming exit for {_locomotive.Ident}");
            _targetStop = stop;
            if (IsLined()) Leave();
            else Line(stop, Phase.Turning);
            return true;
        }

        private void SaveProgress() => _save?.Invoke($"{(int)_phase},{_entry?.Index ?? -1},{_targetStop}");

        internal void Tick()
        {
            if (Done || Problem != null || _locomotive == null) return;
            if (Mathf.Abs(_locomotive.velocity) > MovingSpeed) _moved = true;

            switch (_phase)
            {
                case Phase.Lining:
                case Phase.Turning:
                    if (_phase == Phase.Turning && WasTakenOver(out _)) return;
                    if (IsLined())
                    {
                        if (_phase == Phase.Lining) Enter();
                        else Leave();
                        return;
                    }
                    if (CheckReissue()) return;
                    if (Time.time - _phaseStarted >= TurnTimeout)
                        Fail($"The {_site.Name} didn't turn{BlockingReason()}");
                    return;
                case Phase.Approaching:
                    CheckApproaching();
                    return;
                case Phase.Entering:
                    CheckEntering();
                    return;
                case Phase.Leaving:
                    CheckLeaving();
                    return;
            }
        }

        private List<TurntablePitTrack> FindCandidateLeads(out string failure)
        {
            failure = null;
            float length = AutoEngineerPlanner.CalculateTotalLength(_cars);
            bool forward = _autoEngineerService.GetOrdersHelper(_locomotive).Orders.Forward;
            HashSet<Car> ownSet = [.. _cars];
            float deepOffset = Mathf.Clamp(length * 0.6f, 6f, 18f);
            float[] offsets = [EntryOffset, deepOffset];

            List<(TurntablePitTrack Track, bool Occupied, float Distance)> candidates = [];

            foreach (TurntablePitTrack track in _site.Tracks.Where(t => !t.Stall))
            {
                bool occupied = TurntableService.IsOccupied(track, ownSet);
                float bestDist = float.MaxValue;

                foreach (float offset in offsets)
                {
                    Location? loc = _site.Turntable.PitLocation(track.Index, offset);
                    if (!loc.HasValue) continue;
                    OrderWaypoint wp = new(Graph.LocationToString(loc.Value), null);
                    foreach (bool dir in new[] { forward, !forward })
                    {
                        if (!AutoEngineerPlanner.TryPlanRoute(_locomotive, _cars, length, dir, wp, Graph.Shared, out _, out var route, out string msg, out float dist, out _))
                        {
                            failure ??= msg;
                            continue;
                        }
                        if (route != null && route.Any(step => step.Location.segment == _site.Bridge))
                            continue;
                        if (dist < bestDist)
                        {
                            bestDist = dist;
                        }
                    }
                    if (bestDist < float.MaxValue)
                        break;
                }

                if (bestDist < float.MaxValue)
                {
                    candidates.Add((track, occupied, bestDist));
                }
            }

            if (candidates.Count > 0) failure = null;
            return candidates
                .OrderBy(c => c.Occupied ? 1 : 0)
                .ThenBy(c => c.Distance)
                .Select(c => c.Track)
                .ToList();
        }

        private int StopFacing(int nodeIndex, float angle)
        {
            int stops = _site.Stops;
            int first = nodeIndex % stops;
            int second = (nodeIndex + stops - stops / 2) % stops;
            Turntable tt = _site.Turntable;
            return Mathf.Abs(Mathf.DeltaAngle(angle, tt.AngleForIndex(first))) <= Mathf.Abs(Mathf.DeltaAngle(angle, tt.AngleForIndex(second)))
                ? first
                : second;
        }

        private void Line(int stop, Phase phase)
        {
            _targetStop = stop;
            _phase = phase;
            _phaseStarted = Time.time;
            _idleSince = -1f;
            if (phase == Phase.Turning) SaveProgress();
            if (IsLined())
            {
                if (phase == Phase.Lining) Enter();
                else Leave();
                return;
            }
            TurntableController ctrl = Controller;
            if (ctrl != null) ctrl.TargetAngle = _site.Turntable.AngleForIndex(stop);
        }

        private bool IsLined()
        {
            TurntableController ctrl = Controller;
            return ctrl != null && _site.Turntable.StopIndex == _targetStop && !ctrl.TargetAngle.HasValue;
        }

        private bool CheckReissue()
        {
            TurntableController ctrl = Controller;
            if (ctrl == null || ctrl.TargetAngle.HasValue)
            {
                _idleSince = -1f;
                return ctrl == null;
            }
            if (_idleSince < 0f)
            {
                _idleSince = Time.time;
                return true;
            }
            if (Time.time - _idleSince < IdleSeconds) return true;
            if (++_reissues > MaxReissues)
            {
                Fail($"The {_site.Name} didn't turn{BlockingReason()}");
                return true;
            }
            if (_phase == Phase.Turning && _goal != null) _targetStop = GoalStop();
            _idleSince = -1f;
            ctrl.TargetAngle = _site.Turntable.AngleForIndex(_targetStop);
            return true;
        }

        private void Enter()
        {
            OrderWaypoint? wp = BuildCenterWaypoint(out string message, out bool? preferredForward);
            if (wp.HasValue)
            {
                Send(wp.Value, Phase.Entering, preferredForward);
                return;
            }

            // If a direct posed route onto the bridge failed (e.g. yard cars on the direct track
            // require a multi-switch detour), try an unposed approach onto the lead track first so
            // Auto Engineer can route around obstacles before pulling onto the bridge.
            if (_entry != null && !IsNearTrack(_entry) && TryBuildApproachWaypoint(_entry, out OrderWaypoint approachWp, out bool? approachForward))
            {
                ModLocator.Loader.Log($"WQP Turntable {_site.Turntable.id}: {_locomotive.Ident} routing to {_entry.Label} approach first ({message})");
                Send(approachWp, Phase.Approaching, approachForward);
                return;
            }

            if (TryAdvanceCandidateLead(message ?? "blocked"))
            {
                return;
            }

            Fail($"Can't enter the {_site.Name}{(message == null ? "" : $": {message}")}");
        }

        private bool IsNearTrack(TurntablePitTrack track)
        {
            if (track == null) return false;
            if (_cars.Any(c => track.Segments.Contains(c.LocationA.segment) || track.Segments.Contains(c.LocationB.segment)))
                return true;
            if (track.Node == null) return false;
            float maxDist = AutoEngineerPlanner.CalculateTotalLength(_cars) + 15f;
            return Vector3.Distance(_locomotive.LocationF.GetPosition(), track.Node.Position) <= maxDist;
        }

        private bool TryBuildApproachWaypoint(TurntablePitTrack track, out OrderWaypoint approachWp, out bool? preferredForward)
        {
            approachWp = default;
            preferredForward = null;
            if (track == null) return false;

            float length = AutoEngineerPlanner.CalculateTotalLength(_cars);
            bool forward = _autoEngineerService.GetOrdersHelper(_locomotive).Orders.Forward;
            float[] offsets = [EntryOffset, Mathf.Clamp(length * 0.6f, 6f, 18f)];

            OrderWaypoint? bestWp = null;
            bool? bestDir = null;
            float bestDist = float.MaxValue;

            foreach (float offset in offsets)
            {
                Location? loc = _site.Turntable.PitLocation(track.Index, offset);
                if (!loc.HasValue) continue;
                OrderWaypoint candidate = new(Graph.LocationToString(loc.Value), null);
                foreach (bool dir in new[] { forward, !forward })
                {
                    if (!AutoEngineerPlanner.TryPlanRoute(_locomotive, _cars, length, dir, candidate, Graph.Shared, out _, out var route, out _, out float dist, out _))
                        continue;
                    if (route != null && route.Any(step => step.Location.segment == _site.Bridge))
                        continue;
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestWp = candidate;
                        bestDir = dir;
                    }
                }
                if (bestWp.HasValue)
                    break;
            }

            if (!bestWp.HasValue) return false;
            approachWp = bestWp.Value;
            preferredForward = bestDir;
            return true;
        }

        private OrderWaypoint? BuildCenterWaypoint(out string message, out bool? preferredForward)
        {
            message = null;
            preferredForward = null;
            Graph graph = Graph.Shared;
            var view = graph.Current;
            TrackSegment bridge = _site.Bridge;
            float totalLength = AutoEngineerPlanner.CalculateTotalLength(_cars);
            bool currentForward = _autoEngineerService.GetOrdersHelper(_locomotive).Orders.Forward;
            float wheelbase = CalculateWheelbase(_cars, out float overhangA, out float overhangB);
            Location center = view.LocationByMoving(new Location(bridge, bridge.GetLength() / 2f, TrackSegment.End.A), _shift, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true);
            Vector3 centerPos = graph.GetPosition(center);

            OrderWaypoint? bestWp = null;
            bool? bestForward = null;
            float bestScore = float.MaxValue;

            foreach (WaypointEnd end in new[] { WaypointEnd.A, WaypointEnd.B })
            {
                // Place the leading coupler so the wheel-to-wheel span is centered on the bridge,
                // accounting for asymmetric pilot vs tender overhangs (e.g. Berkshire on a 98 ft bridge).
                float leadOverhang = end == WaypointEnd.A ? overhangA : overhangB;
                float targetReach = wheelbase / 2f + leadOverhang;

                foreach (float sign in new[] { 1f, -1f })
                {
                    Location moved;
                    Location mark;
                    try
                    {
                        moved = view.LocationByMoving(center, sign * targetReach, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true);
                        mark = graph.LocationOrientedToward(moved, center);
                    }
                    catch
                    {
                        continue;
                    }

                    BodyToward bodyToward = WaypointPose.ToBodyToward(mark.end.Flipped());
                    float actualReach = Vector3.Distance(centerPos, graph.GetPosition(moved));
                    float clampPenalty = Mathf.Max(0f, targetReach - actualReach) * 50f;

                    PlacementPlan plan = PosedWaypoint.Plan(_locomotive, view, mark, null, end, bodyToward);
                    if (plan.IsPlanned && plan.Waypoint.HasValue)
                    {
                        float score = plan.RouteDistance + clampPenalty;
                        if (score < bestScore)
                        {
                            bestWp = plan.Waypoint.Value;
                            bestForward = currentForward;
                            bestScore = score;
                        }
                        continue;
                    }

                    message ??= plan.Message;

                    // PosedWaypoint.Plan only tries Orders.Forward; if the direct path in that
                    // direction is blocked by cars, try planning from the opposite starting direction
                    // so Auto Engineer can reverse out and reroute around the obstacle.
                    try
                    {
                        OrderWaypoint posedCandidate = PosedWaypoint.Order(_locomotive, view, mark, end, bodyToward, null, null, null);
                        if (AutoEngineerPlanner.TryPlanRoute(_locomotive, _cars, totalLength, !currentForward, posedCandidate, view, out _, out _, out string revMsg, out float revDist, out _))
                        {
                            float score = revDist + clampPenalty;
                            if (score < bestScore)
                            {
                                bestWp = posedCandidate;
                                bestForward = !currentForward;
                                bestScore = score;
                            }
                        }
                        else
                        {
                            message ??= revMsg;
                        }
                    }
                    catch { }
                }
            }

            if (!bestWp.HasValue) return null;
            message = null;
            preferredForward = bestForward;
            return bestWp;
        }

        private void CheckApproaching()
        {
            if (WasTakenOver(out bool ours)) return;
            float elapsed = Time.time - _phaseStarted;
            if (!_locomotive.IsStopped(SettleSeconds)) return;
            if (!_moved && elapsed < StartSeconds) return;

            if (IsNearTrack(_entry))
            {
                if (ours) _autoEngineerService.GetOrdersHelper(_locomotive).ClearWaypoint();
                if (_site.Turntable.IsLinedTo(_entry.Node)) Enter();
                else Line(StopFacing(_entry.Index, _site.Turntable.Angle), Phase.Lining);
                return;
            }

            if (ours && elapsed < MoveTimeout)
                return;

            if (TryAdvanceCandidateLead("approach interrupted"))
                return;

            Fail($"Didn't reach {_entry?.Label ?? "lead"} on the {_site.Name}");
        }

        private void CheckEntering()
        {
            if (WasTakenOver(out bool ours)) return;
            float elapsed = Time.time - _phaseStarted;
            if (!_locomotive.IsStopped(SettleSeconds)) return;
            if (!_moved && elapsed < StartSeconds) return;

            bool blocking = _site.Turntable.TryGetCarBlockingMovement(out _);
            if (!blocking && OnBridge())
            {
                if (ours) _autoEngineerService.GetOrdersHelper(_locomotive).ClearWaypoint();
                Turn();
                return;
            }
            if (!Touching())
            {
                if (ours && elapsed < MoveTimeout)
                    return;

                // Stopped off the bridge (e.g. AE dropped the route because a car blocked the lead):
                // try an alternate lead instead of failing with a centering error.
                if (TryAdvanceCandidateLead("path to bridge blocked"))
                    return;

                Fail($"Didn't reach the {_site.Name}");
                return;
            }

            float error = CenterError();
            if (_retries++ >= MaxRetries || Mathf.Abs(error) < MinCorrection)
            {
                if (ours) _autoEngineerService.GetOrdersHelper(_locomotive).ClearWaypoint();
                Fail($"Couldn't center cleanly on the {_site.Name}");
                return;
            }
            ModLocator.Loader.Log($"WQP Turntable {_site.Turntable.id}: {_locomotive.Ident} stopped {error:0.00} m off center, retry {_retries + 1}");
            _shift -= error;
            Enter();
        }

        private void Turn()
        {
            int stops = _site.Stops;
            int current = _site.Turntable.StopIndex ?? StopFacing(0, _site.Turntable.Angle);
            Line(_goal == null ? (current + stops / 2) % stops : GoalStop(), Phase.Turning);
        }

        private int GoalStop()
        {
            int stops = _site.Stops;
            Graph graph = Graph.Shared;
            Vector3 front = graph.GetPosition(_locomotive.LocationFor(Car.End.F));
            Vector3 endA = graph.GetPosition(_site.Turntable.BridgeLocation(TrackSegment.End.A, 0f));
            Vector3 endB = graph.GetPosition(_site.Turntable.BridgeLocation(TrackSegment.End.B, 0f));
            bool frontIsA = Vector3.Distance(front, endA) <= Vector3.Distance(front, endB);
            return frontIsA != _tenderFirst ? _goal.Index % stops : (_goal.Index + stops - stops / 2) % stops;
        }

        private void Leave()
        {
            TurntablePitTrack exit = _goal ?? _entry;
            if (exit == null)
            {
                Done = true;
                return;
            }
            Location? start = _site.Turntable.PitLocation(exit.Index, 0f);
            if (!start.HasValue)
            {
                Fail($"{exit.Label} is gone from the {_site.Name}");
                return;
            }
            var view = Graph.Shared.Current;
            Location target = exit.Stall
                ? view.LocationByMoving(view.LocationByMoving(start.Value, StallSearch, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true), -StallMargin, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true)
                : view.LocationByMoving(start.Value, AutoEngineerPlanner.CalculateTotalLength(_cars) + ClearMeters, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true);

            Send(new OrderWaypoint(Graph.LocationToString(target), null), Phase.Leaving);
        }

        private void CheckLeaving()
        {
            if (WasTakenOver(out bool ours)) return;
            float elapsed = Time.time - _phaseStarted;
            if (!_locomotive.IsStopped(SettleSeconds)) return;
            if (!_moved && elapsed < StartSeconds) return;

            if (!Touching())
            {
                if (ours) _autoEngineerService.GetOrdersHelper(_locomotive).ClearWaypoint();
                Done = true;
                return;
            }
            if (elapsed < MoveTimeout) return;
            string status = new AutoEngineerPersistence(_locomotive.KeyValueObject).PlannerStatus;
            Fail($"Couldn't leave the {_site.Name}{(string.IsNullOrEmpty(status) ? "" : $": {status}")}");
        }

        private bool WasTakenOver(out bool ours)
        {
            var orders = _autoEngineerService.GetOrdersHelper(_locomotive).Orders;
            string current = orders.Waypoint?.LocationString;
            ours = current != null && current == _locationString;
            if (Time.time - _phaseStarted <= OrderSettleSeconds) return false;
            if (orders.Mode == Game.Messages.AutoEngineerMode.Waypoint && (current == null || ours)) return false;
            Fail("The engineer's orders were changed");
            return true;
        }

        private void Send(OrderWaypoint waypoint, Phase phase, bool? preferredForward = null)
        {
            AutoEngineerOrdersHelper helper = _autoEngineerService.GetOrdersHelper(_locomotive);
            if (preferredForward.HasValue && helper.Orders.Forward != preferredForward.Value)
            {
                helper.SetOrdersValue(null, preferredForward.Value, null, null, null);
            }
            _autoEngineerService.SendToWaypoint(helper, waypoint);
            _locationString = waypoint.LocationString;
            _phase = phase;
            _phaseStarted = Time.time;
            _moved = false;
            if (phase == Phase.Leaving) SaveProgress();
        }

        private bool OnBridge()
        {
            TrackSegment bridge = _site.Bridge;
            return _cars.All(c =>
            {
                Location a = c.WheelBoundsA.IsValid ? c.WheelBoundsA : c.LocationA;
                Location b = c.WheelBoundsB.IsValid ? c.WheelBoundsB : c.LocationB;
                return a.segment == bridge && b.segment == bridge;
            });
        }

        private bool Touching()
        {
            TrackSegment bridge = _site.Bridge;
            return _cars.Any(c => c.LocationA.segment == bridge || c.LocationB.segment == bridge || c.WheelBoundsA.segment == bridge || c.WheelBoundsB.segment == bridge)
                || _site.Turntable.TryGetCarBlockingMovement(out _);
        }

        private float CenterError()
        {
            Graph graph = Graph.Shared;
            Vector3 endA = graph.GetPosition(_site.Turntable.BridgeLocation(TrackSegment.End.A, 0f));
            Vector3 endB = graph.GetPosition(_site.Turntable.BridgeLocation(TrackSegment.End.B, 0f));
            Vector3 axis = (endB - endA).ZeroY();
            if (axis.sqrMagnitude < 0.01f) return 0f;
            Location firstLoc = _cars[0].WheelBoundsA.IsValid ? _cars[0].WheelBoundsA : _cars[0].LocationA;
            Location lastLoc = _cars[_cars.Count - 1].WheelBoundsB.IsValid ? _cars[_cars.Count - 1].WheelBoundsB : _cars[_cars.Count - 1].LocationB;
            Vector3 first = graph.GetPosition(firstLoc);
            Vector3 last = graph.GetPosition(lastLoc);
            return Vector3.Dot(((first + last) / 2f - (endA + endB) / 2f).ZeroY(), axis.normalized);
        }

        private string BlockingReason() => _site.Turntable.TryGetCarBlockingMovement(out Car car) && car != null
            ? $": {car.DisplayName} is over the bridge edge"
            : "";

        private void Fail(string problem) => Problem ??= problem;
    }
}
