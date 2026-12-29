using Game;
using Game.Messages;
using Model;
using Model.AI;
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
    /// Coordinates freight-yields-to-Conductor meets: when a WQP locomotive with YieldToConductor enabled
    /// approaches an oncoming Conductor passenger train, WQP finds a passing siding ahead along its route,
    /// pulls into the track the Conductor train is not using, waits until the Conductor train clears, and
    /// then resumes the active waypoint.
    /// </summary>
    internal class ConductorMeetService
    {
        internal sealed class ActiveYield
        {
            public string ConductorLocoId;
            public string ConductorName;
            public string Where;
            public string SpotLocationString;
            public HashSet<TrackSegment> SidingSegments;
            public double StartedAtGameSeconds;
            public bool ArrivedInSiding;
            public bool IsWqpPriorityMeet;
        }

        private const float CheckEverySeconds = 3f;
        private const float LookAheadMeters = 3600f;
        private const float MinSwitchClearanceMeters = 32f;
        private const double YieldTimeoutGameSeconds = 20 * 60;
        private const double YieldCooldownGameSeconds = 10 * 60;

        private readonly Dictionary<string, ActiveYield> _activeYields = [];
        private readonly Dictionary<string, float> _lastCheckByLocoId = [];
        private readonly Dictionary<string, (string otherId, double until)> _cooldownByLocoId = [];

        private readonly RouteAdvisorService _routeAdvisor;
        private readonly AutoEngineerService _aeService;

        public ConductorMeetService(RouteAdvisorService routeAdvisor, AutoEngineerService aeService)
        {
            _routeAdvisor = routeAdvisor;
            _aeService = aeService;
        }

        public bool IsYielding(string locoId) => !string.IsNullOrEmpty(locoId) && _activeYields.ContainsKey(locoId);

        public ActiveYield GetActiveYield(string locoId)
        {
            if (string.IsNullOrEmpty(locoId)) return null;
            return _activeYields.TryGetValue(locoId, out var y) ? y : null;
        }

        public void CancelYield(string locoId)
        {
            if (!string.IsNullOrEmpty(locoId))
                _activeYields.Remove(locoId);
        }

        public void ClearAll()
        {
            _activeYields.Clear();
            _lastCheckByLocoId.Clear();
            _cooldownByLocoId.Clear();
        }

        /// <summary>
        /// Called each queue tick for an active, unpaused, non-conducted WQP locomotive.
        /// Coordinates both Conductor meets and priority-based WQP-to-WQP auto-meets.
        /// Returns true if the locomotive is currently yielding (caller should skip normal resolution).
        /// </summary>
        public bool TickYield(LocoWaypointState state, AutoEngineerOrdersHelper ordersHelper)
        {
            if (state?.Locomotive == null)
                return false;

            BaseLocomotive loco = state.Locomotive;

            // If currently yielding, monitor until the opposing train clears.
            if (_activeYields.TryGetValue(loco.id, out ActiveYield active))
            {
                bool shouldRelease = false;
                string releaseReason = null;

                TrainController.Shared.TryGetCarForId(active.ConductorLocoId, out Car otherCar);
                BaseLocomotive otherLoco = otherCar as BaseLocomotive;

                if (otherLoco == null || otherLoco.IsInBardo)
                {
                    shouldRelease = true;
                    releaseReason = "opposing train gone";
                }
                else if (!active.IsWqpPriorityMeet && !ConductorBridge.IsActivelyConducted(otherLoco))
                {
                    shouldRelease = true;
                    releaseReason = "Conductor train stopped";
                }
                else if (active.IsWqpPriorityMeet && !IsActiveWqpTrain(otherLoco))
                {
                    shouldRelease = true;
                    releaseReason = $"{active.ConductorName} finished or paused";
                }
                else if (HasPassedSiding(otherLoco, active.SidingSegments))
                {
                    shouldRelease = true;
                    releaseReason = $"{active.ConductorName} passed {active.Where}";
                }
                else if (TimeWeather.Now.TotalSeconds - active.StartedAtGameSeconds > YieldTimeoutGameSeconds)
                {
                    shouldRelease = true;
                    releaseReason = "meet timeout";
                    _cooldownByLocoId[loco.id] = (active.ConductorLocoId, TimeWeather.Now.TotalSeconds + YieldCooldownGameSeconds);
                }

                if (shouldRelease)
                {
                    _activeYields.Remove(loco.id);
                    ModLocator.Loader?.Log($"WQP Meet: {loco.Ident} resuming after yielding ({releaseReason}).");
                    if (state.Waypoints.Count > 0)
                    {
                        WaypointQueueController.Shared.SendToFirstWaypoint(state);
                    }
                    // Return true so this tick does not fall straight into IsReadyToResolve
                    // before the resumed waypoint order has taken effect.
                    return true;
                }

                // Update waypoint status label while holding in siding.
                bool hasOrder = _aeService.HasActiveWaypoint(ordersHelper);
                if (!hasOrder && !active.ArrivedInSiding)
                {
                    active.ArrivedInSiding = true;
                    if (state.UnresolvedWaypoint != null)
                    {
                        state.UnresolvedWaypoint.StatusLabel = $"Holding at {active.Where} for {active.ConductorName}";
                        WaypointQueueController.Shared.UpdateWaypoint(state.UnresolvedWaypoint);
                    }
                }
                return true;
            }

            if (state.Waypoints.Count == 0 || !_aeService.HasActiveWaypoint(ordersHelper))
                return false;

            bool wantConductorYield = ConductorBridge.IsConductorLoaded && (state.YieldToConductor ?? ModLocator.Settings.YieldToConductorByDefault);
            bool wantWqpPriorityYield = ModLocator.Settings.EnableWqpPriorityMeets && state.Priority < LocoPriority.Express;
            if (!wantConductorYield && !wantWqpPriorityYield)
                return false;

            float now = Time.realtimeSinceStartup;
            if (_lastCheckByLocoId.TryGetValue(loco.id, out float last) && now - last < CheckEverySeconds)
                return false;
            _lastCheckByLocoId[loco.id] = now;

            try
            {
                if (wantConductorYield && TryInitiateYield(loco, state, ordersHelper))
                    return true;
                if (wantWqpPriorityYield && TryInitiateWqpPriorityYield(loco, state, ordersHelper))
                    return true;
                return false;
            }
            catch (Exception ex)
            {
                ModLocator.Loader?.LogDebug($"ConductorMeetService error for {loco.Ident}: {ex.Message}");
                return false;
            }
        }

        private bool IsActiveWqpTrain(BaseLocomotive other)
        {
            if (other == null || State.ModStateManager.Shared == null) return false;
            if (!State.ModStateManager.Shared.LocoWaypointStates.TryGetValue(other.id, out var st)) return false;
            return !st.IsPaused && st.UnresolvedWaypoint != null && _aeService.HasActiveWaypoint(_aeService.GetOrdersHelper(other));
        }

        private bool TryInitiateWqpPriorityYield(BaseLocomotive loco, LocoWaypointState state, AutoEngineerOrdersHelper ordersHelper)
        {
            if (State.ModStateManager.Shared == null) return false;

            var ourSteps = _routeAdvisor.GetRemainingSteps(loco);
            if (ourSteps == null || ourSteps.Count < 2)
                return false;

            var ourSegs = ExtractForwardSegments(ourSteps, LookAheadMeters);
            if (ourSegs.Count < 2)
                return false;

            var train = loco.EnumerateCoupled().ToList();
            float trainLen = AutoEngineerPlanner.CalculateTotalLength(train);
            var mine = new HashSet<Car>(train);

            foreach (LocoWaypointState otherState in State.ModStateManager.Shared.LocoWaypointStates.Values)
            {
                if (otherState == null || otherState.LocomotiveId == loco.id || otherState.IsPaused || otherState.UnresolvedWaypoint == null)
                    continue;
                if (otherState.Priority <= state.Priority)
                    continue;

                BaseLocomotive other = otherState.Locomotive;
                if (other == null || other.IsInBardo || mine.Contains(other))
                    continue;
                if (IsYielding(other.id))
                    continue;
                if (!_aeService.HasActiveWaypoint(_aeService.GetOrdersHelper(other)))
                    continue;

                if (_cooldownByLocoId.TryGetValue(loco.id, out var cd) && cd.otherId == other.id && TimeWeather.Now.TotalSeconds < cd.until)
                    continue;

                var theirSteps = _routeAdvisor.GetRemainingSteps(other);
                if (theirSteps == null || theirSteps.Count < 2)
                    continue;

                var theirSegs = ExtractForwardSegments(theirSteps, LookAheadMeters);
                if (theirSegs.Count == 0)
                    continue;

                if (!AreOpposing(ourSegs, theirSegs))
                    continue;

                var theirSegSet = new HashSet<TrackSegment>(theirSegs.Select(l => l.seg));

                if (TryFindPassingSidingAhead(Graph.Shared, ourSegs, theirSegSet, trainLen, out Location spot, out HashSet<TrackSegment> sidingSegs, out string where))
                {
                    var active = new ActiveYield
                    {
                        ConductorLocoId = other.id,
                        ConductorName = other.DisplayName,
                        Where = where,
                        SpotLocationString = Graph.LocationToString(spot),
                        SidingSegments = sidingSegs,
                        StartedAtGameSeconds = TimeWeather.Now.TotalSeconds,
                        ArrivedInSiding = false,
                        IsWqpPriorityMeet = true,
                    };
                    _activeYields[loco.id] = active;

                    if (state.UnresolvedWaypoint != null)
                    {
                        state.UnresolvedWaypoint.StatusLabel = $"Yielding to {other.DisplayName} ({otherState.Priority}) at {where}";
                        WaypointQueueController.Shared.UpdateWaypoint(state.UnresolvedWaypoint);
                    }

                    _aeService.SendToWaypoint(ordersHelper, spot);
                    ModLocator.Loader?.Log($"WQP Priority Meet: {loco.Ident} ({state.Priority}) yielding to {other.DisplayName} ({otherState.Priority}) at {where}.");
                    Console.Log($"Waypoint Queue Plus: {loco.DisplayName} taking siding at {where} for higher-priority {other.DisplayName}.");
                    return true;
                }
            }

            return false;
        }

        private bool TryInitiateYield(BaseLocomotive loco, LocoWaypointState state, AutoEngineerOrdersHelper ordersHelper)
        {
            var ourSteps = _routeAdvisor.GetRemainingSteps(loco);
            if (ourSteps == null || ourSteps.Count < 2)
                return false;

            var ourSegs = ExtractForwardSegments(ourSteps, LookAheadMeters);
            if (ourSegs.Count < 2)
                return false;

            var ourSegSet = new HashSet<TrackSegment>(ourSegs.Select(l => l.seg));
            var train = loco.EnumerateCoupled().ToList();
            float trainLen = AutoEngineerPlanner.CalculateTotalLength(train);
            var mine = new HashSet<Car>(train);

            foreach (BaseLocomotive other in ConductorBridge.GetAllConductedLocomotives())
            {
                if (other == null || mine.Contains(other) || !ConductorBridge.IsActivelyConducted(other))
                    continue;

                // Don't yield if the Conductor train is already in a siding meeting us.
                if (ConductorBridge.IsConductorInMeetingPhase(other) && ConductorBridge.GetConductorMeetWith(other) == loco.id)
                    continue;

                if (_cooldownByLocoId.TryGetValue(loco.id, out var cd) && cd.otherId == other.id && TimeWeather.Now.TotalSeconds < cd.until)
                    continue;

                var theirSteps = _routeAdvisor.GetRemainingSteps(other);
                if (theirSteps == null || theirSteps.Count < 2)
                    continue;

                var theirSegs = ExtractForwardSegments(theirSteps, LookAheadMeters);
                if (theirSegs.Count == 0)
                    continue;

                if (!AreOpposing(ourSegs, theirSegs))
                    continue;

                var theirSegSet = new HashSet<TrackSegment>(theirSegs.Select(l => l.seg));

                // Look ahead along our route for a passing siding between switches X and Y.
                if (TryFindPassingSidingAhead(Graph.Shared, ourSegs, theirSegSet, trainLen, out Location spot, out HashSet<TrackSegment> sidingSegs, out string where))
                {
                    var active = new ActiveYield
                    {
                        ConductorLocoId = other.id,
                        ConductorName = other.DisplayName,
                        Where = where,
                        SpotLocationString = Graph.LocationToString(spot),
                        SidingSegments = sidingSegs,
                        StartedAtGameSeconds = TimeWeather.Now.TotalSeconds,
                        ArrivedInSiding = false,
                    };
                    _activeYields[loco.id] = active;

                    if (state.UnresolvedWaypoint != null)
                    {
                        state.UnresolvedWaypoint.StatusLabel = $"Yielding to {other.DisplayName} at {where}";
                        WaypointQueueController.Shared.UpdateWaypoint(state.UnresolvedWaypoint);
                    }

                    _aeService.SendToWaypoint(ordersHelper, spot);
                    ModLocator.Loader?.Log($"WQP Meet: {loco.Ident} yielding to Conductor train {other.DisplayName} at {where} ({active.SpotLocationString}).");
                    Console.Log($"Waypoint Queue Plus: {loco.DisplayName} taking siding at {where} for {other.DisplayName}.");
                    return true;
                }
            }

            return false;
        }

        private readonly struct SegLeg
        {
            public readonly TrackSegment seg;
            public readonly TrackNode exit;
            public readonly float at;

            public SegLeg(TrackSegment seg, TrackNode exit, float at)
            {
                this.seg = seg;
                this.exit = exit;
                this.at = at;
            }
        }

        private static List<SegLeg> ExtractForwardSegments(List<RouteSearch.Step> steps, float maxDist)
        {
            var legs = new List<SegLeg>();
            float dist = 0f;
            ConsistEnd startEnd = steps[0].LeadingEnd;
            StepDirection startDir = steps[0].Direction;
            for (int i = 0; i < steps.Count && dist < maxDist; i++)
            {
                var s = steps[i];
                if (i > 0 && (s.LeadingEnd != startEnd || s.Direction != startDir))
                    break; // Stop at first reversal (switching move)
                TrackSegment seg = s.Location.segment;
                if (seg != null && (legs.Count == 0 || legs[legs.Count - 1].seg != seg))
                {
                    legs.Add(new SegLeg(seg, s.Node, dist));
                }
                dist += Mathf.Max(0f, s.Distance);
            }
            return legs;
        }

        private static bool AreOpposing(List<SegLeg> ours, List<SegLeg> theirs)
        {
            var theirExitBySeg = new Dictionary<TrackSegment, TrackNode>();
            foreach (var l in theirs)
            {
                if (l.exit != null && !theirExitBySeg.ContainsKey(l.seg))
                    theirExitBySeg[l.seg] = l.exit;
            }

            foreach (var l in ours)
            {
                if (l.exit != null && theirExitBySeg.TryGetValue(l.seg, out TrackNode theirExit) && theirExit != l.exit)
                    return true;
            }
            return false;
        }

        private bool HasPassedSiding(BaseLocomotive other, HashSet<TrackSegment> siding)
        {
            if (other == null || siding == null || siding.Count == 0)
                return true;
            foreach (Car c in other.EnumerateCoupled())
            {
                if (siding.Contains(c.LocationF.segment) || siding.Contains(c.LocationR.segment))
                    return false;
            }
            var steps = _routeAdvisor.GetRemainingSteps(other);
            if (steps == null || steps.Count == 0)
                return true;
            var legs = ExtractForwardSegments(steps, LookAheadMeters);
            return !legs.Any(l => siding.Contains(l.seg));
        }

        private static bool TryFindPassingSidingAhead(
            Graph graph,
            List<SegLeg> ourSegs,
            HashSet<TrackSegment> theirSegSet,
            float trainLen,
            out Location spot,
            out HashSet<TrackSegment> sidingSegs,
            out string where)
        {
            spot = Location.Invalid;
            sidingSegs = null;
            where = "";

            // Find the nearest passing siding ahead (at least 60m away so we can enter cleanly).
            for (int i = 0; i < ourSegs.Count; i++)
            {
                if (ourSegs[i].at < 60f)
                    continue;
                TrackNode entry = ourSegs[i].exit;
                if (entry == null || !graph.IsSwitch(entry))
                    continue;

                // Walk the alternate branch from `entry` to see if it rejoins our route at another switch `exit`.
                var connected = graph.SegmentsConnectedTo(entry).ToList();
                if (connected.Count != 3)
                    continue;

                TrackSegment enteringSeg = ourSegs[i].seg;
                if (!graph.DecodeSwitchAt(entry, out TrackSegment enter, out TrackSegment normal, out TrackSegment reversed))
                    continue;
                if (enter != enteringSeg)
                    continue;

                TrackSegment mainAhead = i + 1 < ourSegs.Count ? ourSegs[i + 1].seg : null;
                TrackSegment altStart = mainAhead == normal ? reversed : normal;
                if (altStart == null || altStart == mainAhead)
                    continue;

                if (!WalkBranchToRejoin(graph, entry, altStart, ourSegs, i + 1, out List<TrackSegment> altTrack, out float altLength, out int rejoinIndex))
                    continue;

                // Gather the main track segments between entry and rejoin.
                var mainTrack = new List<TrackSegment>();
                float mainLength = 0f;
                for (int k = i + 1; k <= rejoinIndex && k < ourSegs.Count; k++)
                {
                    mainTrack.Add(ourSegs[k].seg);
                    mainLength += ourSegs[k].seg.GetLength();
                }

                // Make sure the oncoming train actually passes through this siding area.
                bool theirUsesMain = mainTrack.Any(theirSegSet.Contains);
                bool theirUsesAlt = altTrack.Any(theirSegSet.Contains);
                if (!theirUsesMain && !theirUsesAlt)
                    continue;

                // Pick the track the Conductor train is NOT taking.
                List<TrackSegment> holdTrack = theirUsesMain ? altTrack : mainTrack;
                float holdLen = theirUsesMain ? altLength : mainLength;

                // Check fit with switch clearance at both ends.
                float clearance = MinSwitchClearanceMeters;
                if (holdLen < trainLen + clearance * 2f)
                    continue;

                // Make sure the holding track is currently unoccupied.
                if (IsAnyTrackOccupied(holdTrack))
                    continue;

                // Place stop location near the far switch of the holding track (with clearance) so
                // the trailing consist clears the entry switch behind it (AE stops the leading end).
                float targetOffset = holdLen - clearance;
                if (!TryPointAlongTrack(graph, entry, holdTrack, targetOffset, out spot))
                    continue;

                sidingSegs = new HashSet<TrackSegment>(mainTrack);
                sidingSegs.UnionWith(altTrack);

                Vector3 midPos = graph.GetPosition(spot);
                where = OpsController.Shared?.ClosestAreaForGamePosition(midPos)?.name ?? entry.id;
                return true;
            }

            return false;
        }

        private static bool WalkBranchToRejoin(
            Graph graph,
            TrackNode startNode,
            TrackSegment firstSeg,
            List<SegLeg> ourSegs,
            int searchFrom,
            out List<TrackSegment> path,
            out float length,
            out int rejoinIndex)
        {
            path = [];
            length = 0f;
            rejoinIndex = -1;

            var ourExitIndex = new Dictionary<TrackNode, int>();
            for (int k = searchFrom; k < ourSegs.Count; k++)
            {
                if (ourSegs[k].exit != null && !ourExitIndex.ContainsKey(ourSegs[k].exit))
                    ourExitIndex[ourSegs[k].exit] = k;
            }

            TrackSegment cur = firstSeg;
            TrackNode prev = startNode;
            for (int step = 0; step < 16 && length < 1500f; step++)
            {
                path.Add(cur);
                length += cur.GetLength();
                TrackNode next = cur.GetOtherNode(prev);
                if (next == null)
                    return false;

                if (ourExitIndex.TryGetValue(next, out int rIdx))
                {
                    rejoinIndex = rIdx;
                    return true;
                }

                var segs = graph.SegmentsConnectedTo(next).Where(s => s != cur).ToList();
                if (segs.Count != 1)
                    return false; // Diverging/dead-end before rejoining
                prev = next;
                cur = segs[0];
            }
            return false;
        }

        private static bool IsAnyTrackOccupied(List<TrackSegment> segs)
        {
            var set = new HashSet<TrackSegment>(segs);
            foreach (Car c in TrainController.Shared.Cars)
            {
                if (c.IsInBardo) continue;
                if (set.Contains(c.LocationF.segment) || set.Contains(c.LocationR.segment))
                    return true;
            }
            return false;
        }

        private static bool TryPointAlongTrack(Graph graph, TrackNode startNode, List<TrackSegment> track, float distance, out Location loc)
        {
            loc = Location.Invalid;
            float rem = distance;
            TrackNode prev = startNode;
            foreach (TrackSegment seg in track)
            {
                float len = seg.GetLength();
                if (rem <= len)
                {
                    TrackSegment.End fromEnd = seg.a == prev ? TrackSegment.End.A : TrackSegment.End.B;
                    loc = new Location(seg, rem, fromEnd).Clamped();
                    return true;
                }
                rem -= len;
                prev = seg.GetOtherNode(prev);
                if (prev == null)
                    return false;
            }
            return false;
        }
    }
}
