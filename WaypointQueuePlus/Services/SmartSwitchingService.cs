using Model;
using Model.AI;
using Model.AI.Waypoints;
using System;
using System.Collections.Generic;
using System.Linq;
using Track;
using Track.Search;
using UnityEngine;

namespace WaypointQueue.Services
{
    /// <summary>
    /// Smart switching maneuvers: dead-end smart entrance, bypass-checked automated run-around,
    /// optimal end-to-end couple planning (for Couple Back / Couple to Cut), and back-off-to-recouple recovery.
    /// Adapted from QbanRambo's Train Orders (DeadEnds.cs, RunAround.cs, Pickups.cs, Maneuvers.cs — MIT License).
    /// </summary>
    internal static class SmartSwitchingService
    {
        private const float DeadEndSearchDistance = 300f;
        private const int DeadEndMaxSegments = 50;

        private const float RunAroundClearance = 15f;
        private const float RunAroundSideReach = 1500f;
        private const float RunAroundBypassReach = 3000f;
        private const int RunAroundMaxCandidates = 16;
        private const int RunAroundMaxSegments = 400;

        private const float CoupleReversalCost = 200f;
        private const float BackOffMeters = 6f;

        internal const string NoBypassReason = "run arounds need a siding or loop beside the cars with a switch at each end";

        internal static bool IsFreightOrPassengerCar(Car car) => car != null && car is not BaseLocomotive && !car.CarType.IsTender;

        internal static bool IsUsableSegment(TrackSegment segment) => segment != null && segment.Available && segment.ConstructionState == TrackConstructionState.Complete;

        internal static int CountFreightAndPassengerCars(BaseLocomotive locomotive)
        {
            if (locomotive == null) return 0;
            return locomotive.EnumerateCoupled().Count(IsFreightOrPassengerCar);
        }

        // --- Dead-end smart entrance ---

        internal static bool IsDeadEndTrack(TrackSegment segment)
        {
            return segment != null && TryFindDeadEndExit(segment, out _);
        }

        internal static bool TryPlanSmartDeadEndOrder(BaseLocomotive locomotive, Location target, out OrderWaypoint waypoint, out string problem)
        {
            waypoint = default;
            problem = null;
            if (locomotive == null || Graph.Shared == null || target.segment == null)
                return false;

            List<Car> cars = [.. locomotive.EnumerateCoupled(Car.LogicalEnd.A)];
            if (!cars.Any(IsFreightOrPassengerCar) || !TryFindDeadEndExit(target.segment, out TrackSegment.End exitSide))
                return false;

            int index = cars.IndexOf(locomotive);
            if (index < 0) return false;

            WaypointEnd carsEnd = cars.Take(index).Count(IsFreightOrPassengerCar) > cars.Skip(index + 1).Count(IsFreightOrPassengerCar)
                ? WaypointEnd.A
                : WaypointEnd.B;

            PlacementPlan plan = PosedWaypoint.Plan(locomotive, Graph.Shared.Current, target, null, carsEnd, WaypointPose.ToBodyToward(exitSide));
            if (plan.IsPlanned && plan.Waypoint.HasValue)
            {
                waypoint = plan.Waypoint.Value;
                return true;
            }
            problem = plan.Message;
            return false;
        }

        internal static bool TryFindDeadEndExit(TrackSegment segment, out TrackSegment.End exitSide)
        {
            exitSide = TrackSegment.End.A;
            bool deadAtA = LeadsToDeadEnd(segment, TrackSegment.End.A);
            bool deadAtB = LeadsToDeadEnd(segment, TrackSegment.End.B);
            if (deadAtA == deadAtB)
                return false;
            exitSide = deadAtA ? TrackSegment.End.B : TrackSegment.End.A;
            return true;
        }

        private static bool LeadsToDeadEnd(TrackSegment segment, TrackSegment.End toward)
        {
            Graph graph = Graph.Shared;
            if (graph == null) return false;
            TrackSegment current = segment;
            TrackNode node = segment.NodeForEnd(toward);
            float distance = 0f;
            for (int i = 0; i < DeadEndMaxSegments && node != null; i++)
            {
                List<TrackSegment> next = [.. graph.SegmentsConnectedTo(node).Where(other => other != current && IsUsableSegment(other))];
                if (next.Count == 0) return true;
                if (next.Count > 1) return false;
                current = next[0];
                distance += current.GetLength();
                if (distance > DeadEndSearchDistance) return false;
                node = current.GetOtherNode(node);
            }
            return false;
        }

        // --- Automated Run-Around ---

        private static bool FrontAtB(Car locomotive) => locomotive.EndToLogical(Car.End.F) == Car.LogicalEnd.B;

        internal static ManagedWaypoint.RunAroundSide SideOfCar(BaseLocomotive locomotive, Car car)
        {
            List<Car> cars = [.. locomotive.EnumerateCoupled(Car.LogicalEnd.A)];
            bool atB = cars.IndexOf(car) > cars.IndexOf(locomotive);
            return atB == FrontAtB(locomotive) ? ManagedWaypoint.RunAroundSide.Front : ManagedWaypoint.RunAroundSide.Rear;
        }

        internal static WaypointEnd EndAwayFrom(BaseLocomotive locomotive, ManagedWaypoint.RunAroundSide side)
        {
            WaypointEnd front = FrontAtB(locomotive) ? WaypointEnd.B : WaypointEnd.A;
            WaypointEnd back = front == WaypointEnd.A ? WaypointEnd.B : WaypointEnd.A;
            return side == ManagedWaypoint.RunAroundSide.Rear ? front : back;
        }

        internal static bool PlanRunAround(
            BaseLocomotive locomotive,
            ManagedWaypoint.RunAroundSide requestedSide,
            out ManagedWaypoint.RunAroundSide resolvedSide,
            out List<Car> leaving,
            out Car cutCar,
            out Car farCar,
            out Car.End farEnd,
            out string problem)
        {
            resolvedSide = ManagedWaypoint.RunAroundSide.None;
            leaving = [];
            cutCar = null;
            farCar = null;
            farEnd = Car.End.F;
            problem = null;

            List<Car> cars = [.. locomotive.EnumerateCoupled(Car.LogicalEnd.A)];
            int locoIdx = cars.IndexOf(locomotive);
            if (locoIdx < 0)
            {
                problem = "Locomotive not in consist";
                return false;
            }

            int carsAtA = cars.Take(locoIdx).Count(IsFreightOrPassengerCar);
            int carsAtB = cars.Skip(locoIdx + 1).Count(IsFreightOrPassengerCar);

            bool cutAtB = requestedSide switch
            {
                ManagedWaypoint.RunAroundSide.Front => FrontAtB(locomotive),
                ManagedWaypoint.RunAroundSide.Rear => !FrontAtB(locomotive),
                _ => carsAtB >= carsAtA
            };

            resolvedSide = cutAtB == FrontAtB(locomotive)
                ? ManagedWaypoint.RunAroundSide.Front
                : ManagedWaypoint.RunAroundSide.Rear;

            List<Car> sideCars = cutAtB
                ? [.. cars.Skip(locoIdx + 1).Reverse()]
                : [.. cars.Take(locoIdx)];

            foreach (Car c in sideCars)
            {
                if (!IsFreightOrPassengerCar(c))
                    break;
                leaving.Add(c);
            }

            if (leaving.Count == 0)
            {
                problem = sideCars.Count > 0 ? "No cars to run around (another locomotive is at that end)" : "No cars on that side to run around";
                return false;
            }

            farCar = leaving[0];
            cutCar = leaving[leaving.Count - 1];
            List<Car> cutList = leaving;
            List<Car> staying = [.. cars.Where(c => !cutList.Contains(c))];
            float stayingLength = AutoEngineerPlanner.CalculateTotalLength(staying);
            farEnd = OuterEnd(leaving, farCar, locomotive);

            if (!CanGoAround(leaving, farCar, farEnd, stayingLength, out problem))
            {
                return false;
            }

            return true;
        }

        internal static Car.End OuterEnd(List<Car> group, Car far, BaseLocomotive locomotive)
        {
            List<Car> ordered = OrderedGroup(group, far);
            if (ordered.Count > 1)
                return far.LogicalToEnd(ordered[0] == far ? Car.LogicalEnd.A : Car.LogicalEnd.B);

            List<Car.End> free = [.. new[] { Car.End.F, Car.End.R }.Where(end => !far[far.EndToLogical(end)].IsCoupled)];
            if (free.Count == 1)
                return free[0];

            var view = Graph.Shared.Current;
            Vector3 origin = locomotive.GetCenterPosition(view);
            return free.Count == 0 ? Car.End.F : free.OrderByDescending(end =>
            {
                try
                {
                    return Vector3.Distance(Graph.Shared.GetPosition(PosedWaypoint.CouplerMark(view, far, end)), origin);
                }
                catch
                {
                    return 0f;
                }
            }).First();
        }

        private readonly struct MergeNode(TrackNode node, TrackSegment other, TrackSegment enter, float distance)
        {
            public TrackNode Node { get; } = node;
            public TrackSegment Other { get; } = other;
            public TrackSegment Enter { get; } = enter;
            public float Distance { get; } = distance;
        }

        internal static bool CanGoAround(List<Car> group, Car far, Car.End farEnd, float trainLength, out string problem)
        {
            problem = NoBypassReason;
            Graph graph = Graph.Shared;
            if (graph == null || group.Count == 0 || !group.Contains(far))
                return false;

            var view = graph.Current;
            Car near = NearEnd(group, far, farEnd, out Car.End nearEnd);
            if (near == null)
                return false;

            Location farMark;
            Location nearMark;
            try
            {
                farMark = PosedWaypoint.CouplerMark(view, far, farEnd);
                nearMark = PosedWaypoint.CouplerMark(view, near, nearEnd);
            }
            catch
            {
                return false;
            }

            HashSet<TrackSegment> blocked = [];
            foreach (Car car in group)
            {
                if (car.LocationA.segment != null) blocked.Add(car.LocationA.segment);
                if (car.LocationB.segment != null) blocked.Add(car.LocationB.segment);
            }

            float need = trainLength + RunAroundClearance;
            foreach (MergeNode first in FindMerges(graph, nearMark, RunAroundSideReach + trainLength, blocked))
            {
                if (blocked.Contains(first.Other) || MeasureRoom(graph, first.Node, first.Enter) < need)
                    continue;
                foreach (MergeNode second in FindMerges(graph, farMark, RunAroundSideReach, blocked))
                {
                    if (second.Node == first.Node || blocked.Contains(second.Other) || MeasureRoom(graph, second.Node, second.Enter) < need)
                        continue;
                    if (!HasBypass(graph, first, second, blocked))
                        continue;
                    problem = null;
                    return true;
                }
            }
            return false;
        }

        private static List<Car> OrderedGroup(List<Car> group, Car far)
        {
            List<Car> consist = [.. far.EnumerateCoupled(Car.LogicalEnd.A)];
            HashSet<Car> set = [.. group];
            return [.. consist.Where(set.Contains)];
        }

        private static Car NearEnd(List<Car> group, Car far, Car.End farEnd, out Car.End nearEnd)
        {
            List<Car> ordered = OrderedGroup(group, far);
            nearEnd = Car.End.F;
            if (ordered.Count == 0) return null;
            if (ordered.Count == 1)
            {
                nearEnd = farEnd == Car.End.F ? Car.End.R : Car.End.F;
                return far;
            }
            Car near = ordered[0] == far ? ordered[ordered.Count - 1] : ordered[0];
            nearEnd = near.LogicalToEnd(near == ordered[0] ? Car.LogicalEnd.A : Car.LogicalEnd.B);
            return near;
        }

        private static List<MergeNode> FindMerges(Graph graph, Location start, float reach, HashSet<TrackSegment> blocked)
        {
            List<MergeNode> found = [];
            TrackSegment segment = start.segment;
            if (segment == null) return found;

            List<(TrackSegment Segment, TrackNode Node, float Travelled)> open =
            [
                (segment, segment.NodeForEnd(start.EndIsA ? TrackSegment.End.B : TrackSegment.End.A), start.DistanceUntilEnd())
            ];
            HashSet<(TrackSegment, TrackNode)> seen = [];

            for (int i = 0; i < RunAroundMaxSegments && open.Count > 0 && found.Count < RunAroundMaxCandidates; i++)
            {
                int nearest = 0;
                for (int j = 1; j < open.Count; j++)
                {
                    if (open[j].Travelled < open[nearest].Travelled) nearest = j;
                }
                var (current, node, travelled) = open[nearest];
                open.RemoveAt(nearest);
                if (node == null || travelled >= reach || !seen.Add((current, node)))
                    continue;

                TrackSegment[] onward;
                if (graph.IsSwitch(node) && graph.DecodeSwitchAt(node, out TrackSegment enter, out TrackSegment normal, out TrackSegment reversed))
                {
                    if (current == enter)
                    {
                        onward = [normal, reversed];
                    }
                    else
                    {
                        found.Add(new MergeNode(node, current == normal ? reversed : normal, enter, travelled));
                        onward = [enter];
                    }
                }
                else
                {
                    List<TrackSegment> others = [.. graph.SegmentsConnectedTo(node).Where(other => other != current)];
                    onward = others.Count == 1 ? [others[0]] : [];
                }

                foreach (TrackSegment next in onward)
                {
                    if (next == null || !IsUsableSegment(next) || blocked.Contains(next))
                        continue;
                    open.Add((next, next.GetOtherNode(node), travelled + next.GetLength()));
                }
            }
            return found;
        }

        private static bool HasBypass(Graph graph, MergeNode first, MergeNode second, HashSet<TrackSegment> blocked)
        {
            if (!IsUsableSegment(first.Other)) return false;
            Dictionary<TrackSegment, TrackNode> froms = new() { [first.Other] = first.Node };
            Dictionary<TrackSegment, float> distances = new() { [first.Other] = first.Other.GetLength() };
            Queue<TrackSegment> queue = new();
            queue.Enqueue(first.Other);
            int steps = 0;

            while (queue.Count > 0 && steps++ < RunAroundMaxSegments)
            {
                TrackSegment segment = queue.Dequeue();
                TrackNode node = segment.GetOtherNode(froms[segment]);
                if (node == null) continue;
                if (node == second.Node)
                {
                    if (segment == second.Other) return true;
                    continue;
                }

                foreach (TrackSegment next in Onward(graph, node, segment))
                {
                    if (next == null || froms.ContainsKey(next) || blocked.Contains(next) || !IsUsableSegment(next))
                        continue;
                    float dist = distances[segment] + next.GetLength();
                    if (dist > RunAroundBypassReach) continue;
                    froms[next] = node;
                    distances[next] = dist;
                    queue.Enqueue(next);
                }
            }
            return false;
        }

        private static IEnumerable<TrackSegment> Onward(Graph graph, TrackNode node, TrackSegment from)
        {
            if (graph.IsSwitch(node) && graph.DecodeSwitchAt(node, out TrackSegment enter, out TrackSegment normal, out TrackSegment reversed))
            {
                return from == enter ? [normal, reversed] : [enter];
            }
            return graph.SegmentsConnectedTo(node).Where(other => other != from);
        }

        private static float MeasureRoom(Graph graph, TrackNode node, TrackSegment segment)
        {
            float room = 0f;
            for (int i = 0; i < RunAroundMaxSegments && segment != null && IsUsableSegment(segment); i++)
            {
                room += segment.GetLength();
                TrackNode next = node == null ? null : segment.GetOtherNode(node);
                if (next == null || room > RunAroundSideReach) return room;
                TrackSegment onward;
                if (graph.IsSwitch(next) && graph.DecodeSwitchAt(next, out TrackSegment enter, out TrackSegment normal, out _))
                {
                    onward = segment == enter ? normal : enter;
                }
                else
                {
                    List<TrackSegment> others = [.. graph.SegmentsConnectedTo(next).Where(other => other != segment)];
                    onward = others.Count == 1 ? others[0] : null;
                }
                node = next;
                segment = onward;
            }
            return room;
        }

        // --- Couple planning (Queued couples, Run-Around far end + Couple Back) ---

        /// <summary>
        /// Plans a validated coupling OrderWaypoint for a queued coupling step.
        /// Unlike raw PosedWaypoint.CoupleOrder (which returns an unvalidated PlacementPlan.Waypoint
        /// with arbitrary switch turns when Plan fails, and only tests Orders.Forward), this resolves
        /// the car's actual uncoupled end, tests both travel directions and natural clear arrival turns,
        /// and falls back cleanly before letting AE hit a false "Route to waypoint is blocked."
        /// </summary>
        internal static bool TryPlanQueuedCoupleOrder(
            BaseLocomotive locomotive,
            Car targetCar,
            Car.End? preferredCarEnd,
            Location referenceLocation,
            WaypointEnd arrivingEnd,
            out OrderWaypoint order)
        {
            order = default;
            if (locomotive == null || targetCar == null || Graph.Shared == null)
                return false;

            List<Car.End> candidateEnds = [];
            if (preferredCarEnd.HasValue && !targetCar[targetCar.EndToLogical(preferredCarEnd.Value)].IsCoupled)
            {
                candidateEnds.Add(preferredCarEnd.Value);
            }

            List<Car.End> otherOpen = [];
            foreach (Car.End e in new[] { Car.End.F, Car.End.R })
            {
                if (!candidateEnds.Contains(e) && !targetCar[targetCar.EndToLogical(e)].IsCoupled)
                    otherOpen.Add(e);
            }
            if (otherOpen.Count > 1 && referenceLocation.IsValid)
            {
                Vector3 refPos = Graph.Shared.GetPosition(referenceLocation);
                otherOpen = otherOpen.OrderBy(e =>
                {
                    try { return Vector3.Distance(Graph.Shared.GetPosition(PosedWaypoint.CouplerMark(Graph.Shared.Current, targetCar, e)), refPos); }
                    catch { return float.MaxValue; }
                }).ToList();
            }
            candidateEnds.AddRange(otherOpen);

            if (candidateEnds.Count == 0)
                return false;

            var view = Graph.Shared.Current;
            List<Car> trainCars = [.. locomotive.EnumerateCoupled(Car.LogicalEnd.A)];
            float trainLen = AutoEngineerPlanner.CalculateTotalLength(trainCars);
            bool forward = new AutoEngineerPersistence(locomotive.KeyValueObject).Orders.Forward;

            bool CanPlanEitherDir(OrderWaypoint candidate)
            {
                return AutoEngineerPlanner.TryPlanRoute(locomotive, trainCars, trainLen, forward, candidate, view, out _, out _, out _, out _, out _)
                    || AutoEngineerPlanner.TryPlanRoute(locomotive, trainCars, trainLen, !forward, candidate, view, out _, out _, out _, out _, out _);
            }

            // Evaluate each candidate car end in priority order (explicit preferredCarEnd first,
            // running Pass 1 + Pass 2 on that end before ever falling back to the opposite end).
            foreach (Car.End carEnd in candidateEnds)
            {
                Location mark;
                try { mark = PosedWaypoint.CouplerMark(view, targetCar, carEnd); }
                catch { continue; }

                BodyToward bodyToward = WaypointPose.ToBodyToward(PosedWaypoint.CouplerBodySide(mark));

                // 1a. Standard PosedWaypoint.Plan (only accept if IsPlanned == true!)
                try
                {
                    PlacementPlan plan = PosedWaypoint.Plan(locomotive, view, mark, targetCar.id, arrivingEnd, bodyToward, null, carEnd);
                    if (plan.IsPlanned && plan.Waypoint.HasValue)
                    {
                        order = plan.Waypoint.Value;
                        return true;
                    }
                }
                catch { }

                // 1b. Derive natural clear arrival turns in both travel directions, then build posed placement along those turns
                foreach (bool tryFwd in new[] { forward, !forward })
                {
                    try
                    {
                        List<JunctionTurn> naturalTurns = [];
                        OrderWaypoint probe = new(Graph.LocationToString(mark), targetCar.id);
                        if (!AutoEngineerPlanner.TryPlanRoute(locomotive, trainCars, trainLen, tryFwd, probe, view, out _, out _, out _, out _, out _, null, 0f, naturalTurns))
                            continue;

                        Location start = WaypointPose.IntoBody(mark, bodyToward);
                        List<JunctionTurn> pinnedTurns = [];
                        PlacementResult placement = TrackPlacement.Walk(view, start, trainLen, naturalTurns, null, pinnedTurns);
                        if (placement.IsComplete)
                        {
                            OrderWaypoint posed = PosedWaypoint.FromPlacement(mark, arrivingEnd, bodyToward, placement, pinnedTurns, targetCar.id, carEnd);
                            if (CanPlanEitherDir(posed))
                            {
                                order = posed;
                                return true;
                            }
                        }
                    }
                    catch { }
                }

                // 1c. Posed coupler order without over-constrained pinned switch turns
                try
                {
                    OrderWaypoint flexPosed = new(Graph.LocationToString(mark), targetCar.id, arrivingEnd, bodyToward, null, 0f, carEnd);
                    if (CanPlanEitherDir(flexPosed))
                    {
                        order = flexPosed;
                        return true;
                    }
                }
                catch { }

                // Pass 2 for this carEnd: if the requested arrivingEnd could not route (e.g. consist
                // flipped/reordered or needs to run around), relax arrivingEnd to Nearest or plain unposed
                // coupling on THIS end before ever considering the opposite end of the car.
                if (arrivingEnd != WaypointEnd.Nearest)
                {
                    try
                    {
                        OrderWaypoint nearestPosed = new(Graph.LocationToString(mark), targetCar.id, WaypointEnd.Nearest, bodyToward, null, 0f, carEnd);
                        if (CanPlanEitherDir(nearestPosed))
                        {
                            order = nearestPosed;
                            return true;
                        }
                    }
                    catch { }
                }

                try
                {
                    OrderWaypoint unposed = new(Graph.LocationToString(mark), targetCar.id);
                    if (CanPlanEitherDir(unposed))
                    {
                        order = unposed;
                        return true;
                    }
                }
                catch { }
            }

            // Final fallback: open coupler mark unposed so AE reports accurate live status without polluted RequiredTurns
            try
            {
                Location fallbackMark = PosedWaypoint.CouplerMark(view, targetCar, candidateEnds[0]);
                order = new OrderWaypoint(Graph.LocationToString(fallbackMark), targetCar.id);
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryPlanCoupleToCarEnd(BaseLocomotive locomotive, Car car, Car.End end, ManagedWaypoint.RunAroundSide cutSide, out OrderWaypoint order, out string problem)
        {
            order = default;
            problem = null;
            var view = Graph.Shared.Current;
            try
            {
                Location mark = PosedWaypoint.CouplerMark(view, car, end);
                WaypointEnd arriving = EndAwayFrom(locomotive, cutSide);
                PlacementPlan plan = PosedWaypoint.Plan(locomotive, view, mark, car.id, arriving, WaypointPose.ToBodyToward(PosedWaypoint.CouplerBodySide(mark)), null, end);
                if (plan.IsPlanned && plan.Waypoint.HasValue)
                {
                    order = plan.Waypoint.Value;
                    return true;
                }
                problem = string.IsNullOrEmpty(plan.Message) ? $"Can't couple to {car.DisplayName}" : plan.Message;
                return false;
            }
            catch (Exception e)
            {
                problem = e.Message;
                return false;
            }
        }

        internal static bool TryPlanCoupleToCut(
            BaseLocomotive locomotive,
            Car carInCut,
            out OrderWaypoint order,
            out Car chosenCar,
            out string problem,
            ManagedWaypoint.ReconnectCutEnd cutEndPref = ManagedWaypoint.ReconnectCutEnd.Auto,
            ManagedWaypoint.ReconnectTrainEnd trainEndPref = ManagedWaypoint.ReconnectTrainEnd.Auto,
            Car.End? recordedCutEnd = null)
        {
            order = default;
            chosenCar = null;
            problem = null;

            List<Car> group = [.. carInCut.EnumerateCoupled(Car.LogicalEnd.A)];
            List<(Car Car, Car.End End)> candidateEnds = [];

            if (group.Count > 1)
            {
                Car first = group[0];
                Car last = group[group.Count - 1];
                int cutIdx = group.IndexOf(carInCut);
                Car sameCar = cutIdx <= group.Count / 2 ? first : last;
                Car oppositeCar = sameCar == first ? last : first;

                List<Car> chosenCars = cutEndPref switch
                {
                    ManagedWaypoint.ReconnectCutEnd.SameEnd => [sameCar],
                    ManagedWaypoint.ReconnectCutEnd.OppositeEnd => [oppositeCar],
                    _ => [first, last]
                };

                foreach (Car c in chosenCars.Distinct())
                {
                    foreach (Car.End e in new[] { Car.End.F, Car.End.R })
                    {
                        if (!c[c.EndToLogical(e)].IsCoupled)
                            candidateEnds.Add((c, e));
                    }
                }
            }
            else
            {
                if (recordedCutEnd.HasValue && cutEndPref != ManagedWaypoint.ReconnectCutEnd.Auto)
                {
                    Car.End targetEnd = cutEndPref == ManagedWaypoint.ReconnectCutEnd.SameEnd
                        ? recordedCutEnd.Value
                        : (recordedCutEnd.Value == Car.End.F ? Car.End.R : Car.End.F);
                    if (!carInCut[carInCut.EndToLogical(targetEnd)].IsCoupled)
                        candidateEnds.Add((carInCut, targetEnd));
                }
                else
                {
                    foreach (Car.End e in new[] { Car.End.F, Car.End.R })
                    {
                        if (!carInCut[carInCut.EndToLogical(e)].IsCoupled)
                            candidateEnds.Add((carInCut, e));
                    }
                }
            }

            WaypointEnd locoFrontEnd = FrontAtB(locomotive) ? WaypointEnd.B : WaypointEnd.A;
            WaypointEnd locoRearEnd = locoFrontEnd == WaypointEnd.A ? WaypointEnd.B : WaypointEnd.A;
            WaypointEnd[] arrivingEnds = trainEndPref switch
            {
                ManagedWaypoint.ReconnectTrainEnd.Front => [locoFrontEnd],
                ManagedWaypoint.ReconnectTrainEnd.Rear => [locoRearEnd],
                _ => [WaypointEnd.A, WaypointEnd.B]
            };

            var view = Graph.Shared.Current;
            List<Car> trainCars = [.. locomotive.EnumerateCoupled(Car.LogicalEnd.A)];
            float trainLen = AutoEngineerPlanner.CalculateTotalLength(trainCars);
            bool forward = new AutoEngineerPersistence(locomotive.KeyValueObject).Orders.Forward;

            OrderWaypoint? bestOrder = null;
            float bestCost = float.MaxValue;

            foreach (var (candidate, end) in candidateEnds)
            {
                Location mark;
                try
                {
                    mark = PosedWaypoint.CouplerMark(view, candidate, end);
                }
                catch
                {
                    continue;
                }

                BodyToward bodyToward = WaypointPose.ToBodyToward(PosedWaypoint.CouplerBodySide(mark));

                foreach (WaypointEnd arriving in arrivingEnds)
                {
                    PlacementPlan plan = default;
                    bool planned = false;
                    try
                    {
                        plan = PosedWaypoint.Plan(locomotive, view, mark, candidate.id, arriving, bodyToward, null, end);
                        planned = plan.IsPlanned && plan.Waypoint.HasValue;
                    }
                    catch { }

                    if (planned)
                    {
                        var (dist, reversals) = MeasurePlan(plan);
                        float cost = dist + reversals * CoupleReversalCost;
                        if (!bestOrder.HasValue || cost < bestCost)
                        {
                            bestOrder = plan.Waypoint.Value;
                            bestCost = cost;
                            chosenCar = candidate;
                        }
                        continue;
                    }

                    if (!string.IsNullOrEmpty(plan.Message))
                    {
                        problem ??= plan.Message;
                    }

                    // PosedWaypoint.Plan only checks Orders.Forward; also try !Orders.Forward so
                    // explicit Same/Opposite/Front/Rear choices can reverse out to reach the chosen end.
                    try
                    {
                        OrderWaypoint revCand = PosedWaypoint.CoupleOrder(locomotive, view, candidate, end, arriving);
                        if (AutoEngineerPlanner.TryPlanRoute(locomotive, trainCars, trainLen, !forward, revCand, view, out _, out _, out _, out float revDist, out _))
                        {
                            float cost = revDist + CoupleReversalCost;
                            if (!bestOrder.HasValue || cost < bestCost)
                            {
                                bestOrder = revCand;
                                bestCost = cost;
                                chosenCar = candidate;
                            }
                        }
                    }
                    catch { }
                }
            }

            if (bestOrder.HasValue)
            {
                order = bestOrder.Value;
                problem = null;
                return true;
            }

            problem ??= $"Can't reach {carInCut.DisplayName}";
            return false;
        }

        private static (float Distance, int Reversals) MeasurePlan(PlacementPlan plan)
        {
            var route = plan.Route;
            if (route == null || route.Count == 0) return (plan.RouteDistance, 0);
            float distance = 0f;
            int reversals = 0;
            for (int i = 0; i < route.Count; i++)
            {
                distance += route[i].Distance;
                if (i > 0 && route[i].LeadingEnd != route[i - 1].LeadingEnd) reversals++;
            }
            return (distance, reversals);
        }

        // --- Back-Off-to-Recouple Recovery ---

        internal static bool TryPlanBackOff(BaseLocomotive locomotive, Car targetCar, out OrderWaypoint backOffWaypoint)
        {
            backOffWaypoint = default;
            Graph graph = Graph.Shared;
            if (locomotive == null || targetCar == null || graph == null)
                return false;

            List<Car> cars = [.. locomotive.EnumerateCoupled(Car.LogicalEnd.A)];
            if (cars.Count == 0) return false;

            var view = graph.Current;
            Vector3 targetPos = targetCar.GetCenterPosition(view);
            Car first = cars[0];
            Car last = cars[cars.Count - 1];

            var ends = new[]
            {
                (Car: first, End: first.LogicalToEnd(Car.LogicalEnd.A)),
                (Car: last, End: last.LogicalToEnd(Car.LogicalEnd.B))
            }.OrderByDescending(e => Vector3.Distance(graph.GetPosition(e.End == Car.End.F ? e.Car.LocationF : e.Car.LocationR), targetPos));

            float length = AutoEngineerPlanner.CalculateTotalLength(cars);
            bool forward = new AutoEngineerPersistence(locomotive.KeyValueObject).Orders.Forward;
            float[] backOffDistances = [10f, BackOffMeters, 4f];

            foreach (var (endCar, end) in ends)
            {
                Location endLoc = end == Car.End.F ? endCar.LocationF : endCar.LocationR;
                Vector3 endPos = graph.GetPosition(endLoc);
                float currentDistFromTarget = Vector3.Distance(endPos, targetPos);

                foreach (float distMeters in backOffDistances)
                {
                    Location loc;
                    try
                    {
                        loc = end == Car.End.F
                            ? view.LocationByMoving(endCar.LocationF, distMeters, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true)
                            : view.LocationByMoving(endCar.LocationR, -distMeters, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true).Flipped();
                    }
                    catch
                    {
                        continue;
                    }

                    Vector3 candidatePos = graph.GetPosition(loc);
                    // Must move at least 2 m away from current end AND strictly farther from targetCar
                    if (Vector3.Distance(candidatePos, endPos) < 2.0f)
                        continue;
                    if (Vector3.Distance(candidatePos, targetPos) <= currentDistFromTarget + 1.0f)
                        continue;

                    OrderWaypoint candidate = new(Graph.LocationToString(loc), null);
                    if (AutoEngineerPlanner.TryPlanRoute(locomotive, cars, length, forward, candidate, graph, out _, out _, out _, out _, out _)
                        || AutoEngineerPlanner.TryPlanRoute(locomotive, cars, length, !forward, candidate, graph, out _, out _, out _, out _, out _))
                    {
                        backOffWaypoint = candidate;
                        return true;
                    }
                }
            }
            return false;
        }
    }
}
