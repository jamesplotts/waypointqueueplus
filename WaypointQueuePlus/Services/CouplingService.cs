using Model;
using Model.AI;
using Model.AI.Waypoints;
using System;
using System.Collections.Generic;
using System.Linq;
using Track;
using Track.Search;
using UI.EngineControls;
using UnityEngine;
using WaypointQueue.Model;
using WaypointQueue.Wrappers;
using static Model.Car;

namespace WaypointQueue.Services
{
    internal class CouplingService(ICarService carService, AutoEngineerService autoEngineerService, TrainControllerWrapper trainControllerWrapper)
    {
        private static readonly float AverageCarLengthMeters = 12.2f;
        private const float StraightSearchStepMeters = 2.0f;
        private const float CoupleReversalCost = 200f;

        private static WaypointEnd[] GetCandidateArrivingEnds(BaseLocomotive loco, ManagedWaypoint.ReconnectTrainEnd pref)
        {
            bool frontAtB = loco.EndToLogical(End.F) == LogicalEnd.B;
            WaypointEnd frontEnd = frontAtB ? WaypointEnd.B : WaypointEnd.A;
            WaypointEnd rearEnd = frontEnd == WaypointEnd.A ? WaypointEnd.B : WaypointEnd.A;
            return pref switch
            {
                ManagedWaypoint.ReconnectTrainEnd.Front => [frontEnd],
                ManagedWaypoint.ReconnectTrainEnd.Rear => [rearEnd],
                _ => [WaypointEnd.A, WaypointEnd.B]
            };
        }

        /// <summary>
        /// Plans a posed couple order to targetCar respecting trainEndPref (Auto/Front/Rear),
        /// minimizing reversals and checking both forward and reverse starts so AE never flips
        /// the locomotive around unnecessarily.
        /// </summary>
        private static bool TryPlanDirectCoupleOrder(
            BaseLocomotive loco,
            Car targetCar,
            End? preferredCarEnd,
            ManagedWaypoint.ReconnectTrainEnd trainEndPref,
            out OrderWaypoint order,
            out End chosenCarEnd)
        {
            order = default;
            chosenCarEnd = End.F;
            if (loco == null || targetCar == null || Graph.Shared == null)
                return false;

            IGraphView view = Graph.Shared.Current;
            List<End> openCarEnds = [];
            if (preferredCarEnd.HasValue && !targetCar[targetCar.EndToLogical(preferredCarEnd.Value)].IsCoupled)
            {
                openCarEnds.Add(preferredCarEnd.Value);
            }
            else
            {
                foreach (End e in new[] { End.F, End.R })
                {
                    if (!targetCar[targetCar.EndToLogical(e)].IsCoupled)
                        openCarEnds.Add(e);
                }
            }
            if (openCarEnds.Count == 0)
                return false;

            WaypointEnd[] arrivingEnds = GetCandidateArrivingEnds(loco, trainEndPref);
            List<Car> trainCars = [.. loco.EnumerateCoupled(LogicalEnd.A)];
            float trainLen = AutoEngineerPlanner.CalculateTotalLength(trainCars);
            bool forward = new AutoEngineerPersistence(loco.KeyValueObject).Orders.Forward;

            OrderWaypoint? bestOrder = null;
            float bestCost = float.MaxValue;

            foreach (End carEnd in openCarEnds)
            {
                Location mark;
                try { mark = PosedWaypoint.CouplerMark(view, targetCar, carEnd); }
                catch { continue; }

                BodyToward bodyToward = WaypointPose.ToBodyToward(PosedWaypoint.CouplerBodySide(mark));

                foreach (WaypointEnd arriving in arrivingEnds)
                {
                    bool planned = false;
                    try
                    {
                        PlacementPlan plan = PosedWaypoint.Plan(loco, view, mark, targetCar.id, arriving, bodyToward, null, carEnd);
                        if (plan.IsPlanned && plan.Waypoint.HasValue)
                        {
                            planned = true;
                            int reversals = 0;
                            float dist = plan.RouteDistance;
                            if (plan.Route != null && plan.Route.Count > 0)
                            {
                                dist = 0f;
                                for (int i = 0; i < plan.Route.Count; i++)
                                {
                                    dist += plan.Route[i].Distance;
                                    if (i > 0 && plan.Route[i].LeadingEnd != plan.Route[i - 1].LeadingEnd) reversals++;
                                }
                            }
                            float cost = dist + reversals * CoupleReversalCost;
                            if (!bestOrder.HasValue || cost < bestCost)
                            {
                                bestOrder = plan.Waypoint.Value;
                                bestCost = cost;
                                chosenCarEnd = carEnd;
                            }
                        }
                    }
                    catch { }

                    if (!planned)
                    {
                        try
                        {
                            OrderWaypoint revCand = PosedWaypoint.CoupleOrder(loco, view, targetCar, carEnd, arriving);
                            if (AutoEngineerPlanner.TryPlanRoute(loco, trainCars, trainLen, !forward, revCand, view, out _, out _, out _, out float revDist, out _))
                            {
                                float cost = revDist + CoupleReversalCost;
                                if (!bestOrder.HasValue || cost < bestCost)
                                {
                                    bestOrder = revCand;
                                    bestCost = cost;
                                    chosenCarEnd = carEnd;
                                }
                            }
                        }
                        catch { }
                    }
                }
            }

            if (bestOrder.HasValue)
            {
                order = bestOrder.Value;
                return true;
            }
            return false;
        }

        public bool FindNearbyCoupling(ManagedWaypoint wp, AutoEngineerOrdersHelper ordersHelper)
        {
            return wp.OnlySeekNearbyOnTrackAhead ? FindNearbyCouplingInStraightLine(wp, ordersHelper) : FindNearbyCouplingInRadius(wp, ordersHelper);
        }

        public bool FindNearbyCouplingInStraightLine(ManagedWaypoint wp, AutoEngineerOrdersHelper ordersHelper)
        {
            ModLocator.Loader.LogDebug($"Starting search for nearby coupling in straight line");
            IGraphView view = Graph.Shared.Current;
            float searchRadius = ModLocator.Settings.NearbyCouplingSearchDistanceInCarLengths * AverageCarLengthMeters;
            HashSet<Car> consist = [.. carService.EnumerateCoupled(wp.Locomotive)];

            // Determine which outer end(s) of our consist to scan from
            List<(Car EndCar, LogicalEnd EndDir, ManagedWaypoint.ReconnectTrainEnd Side)> endsToScan = [];
            LogicalEnd frontLogical = wp.Locomotive.EndToLogical(End.F);
            LogicalEnd rearLogical = wp.Locomotive.EndToLogical(End.R);

            if (wp.CoupleBackTrainEnd == ManagedWaypoint.ReconnectTrainEnd.Front)
            {
                Car frontCar = carService.EnumerateCoupled(wp.Locomotive, frontLogical).FirstOrDefault();
                if (frontCar != null) endsToScan.Add((frontCar, frontLogical, ManagedWaypoint.ReconnectTrainEnd.Front));
            }
            else if (wp.CoupleBackTrainEnd == ManagedWaypoint.ReconnectTrainEnd.Rear)
            {
                Car rearCar = carService.EnumerateCoupled(wp.Locomotive, rearLogical).FirstOrDefault();
                if (rearCar != null) endsToScan.Add((rearCar, rearLogical, ManagedWaypoint.ReconnectTrainEnd.Rear));
            }
            else if (wp.ExecuteInPlace)
            {
                // For "+ Here" with Auto train end, scan BOTH front and rear ends and pick whichever car is closer!
                Car frontCar = carService.EnumerateCoupled(wp.Locomotive, frontLogical).FirstOrDefault();
                Car rearCar = carService.EnumerateCoupled(wp.Locomotive, rearLogical).FirstOrDefault();
                if (frontCar != null) endsToScan.Add((frontCar, frontLogical, ManagedWaypoint.ReconnectTrainEnd.Front));
                if (rearCar != null) endsToScan.Add((rearCar, rearLogical, ManagedWaypoint.ReconnectTrainEnd.Rear));
            }
            else
            {
                (Location _, Location _) = carService.GetTrainEndLocations(wp.Locomotive, wp.Location, out _, out Car closestCar, out _, out LogicalEnd closestEnd, out _);
                ManagedWaypoint.ReconnectTrainEnd side = closestEnd == frontLogical
                    ? ManagedWaypoint.ReconnectTrainEnd.Front
                    : ManagedWaypoint.ReconnectTrainEnd.Rear;
                endsToScan.Add((closestCar, closestEnd, side));
            }

            Car targetCar = null;
            Location bestStartMark = Location.Invalid;
            float bestTargetDist = float.MaxValue;
            ManagedWaypoint.ReconnectTrainEnd matchedSide = wp.CoupleBackTrainEnd;

            foreach (var (endCar, endDir, side) in endsToScan)
            {
                Location startMark;
                try
                {
                    startMark = PosedWaypoint.CouplerMark(view, endCar, endCar.LogicalToEnd(endDir));
                }
                catch
                {
                    continue;
                }

                Car found = ScanLinedTrackAhead(view, startMark, searchRadius, consist)
                    ?? ScanForwardBranchesAhead(view, startMark, searchRadius, consist);

                if (found != null)
                {
                    float d = Vector3.Distance(Graph.Shared.GetPosition(startMark), found.GetCenterPosition(view));
                    if (d < bestTargetDist)
                    {
                        bestTargetDist = d;
                        targetCar = found;
                        bestStartMark = startMark;
                        matchedSide = side;
                    }
                }
            }

            if (targetCar != null)
            {
                LogicalEnd nearestEnd = carService.ClosestLogicalEndTo(targetCar, bestStartMark);
                if (targetCar[nearestEnd].IsCoupled)
                {
                    throw new CouplingException($"Closest end of {targetCar.Ident} is not available for {wp.Locomotive.Ident} to couple.", wp);
                }

                End targetCarEnd = targetCar.LogicalToEnd(nearestEnd);
                ManagedWaypoint.ReconnectTrainEnd effectiveTrainEnd = wp.CoupleBackTrainEnd != ManagedWaypoint.ReconnectTrainEnd.Auto
                    ? wp.CoupleBackTrainEnd
                    : matchedSide;

                wp.StatusLabel = $"Moving to couple {targetCar.Ident}";
                wp.CouplingSearchMode = ManagedWaypoint.CoupleSearchMode.None;
                wp.CurrentlyCouplingNearby = true;
                wp.StopAtWaypoint = true;
                wp.CoupleToCar = targetCar;
                wp.CoupleToCarId = targetCar.id;

                if (TryPlanDirectCoupleOrder(wp.Locomotive, targetCar, targetCarEnd, effectiveTrainEnd, out OrderWaypoint posedOrder, out End chosenEnd))
                {
                    wp.CoupleToCarEnd = chosenEnd;
                    wp.ArrivingEnd = posedOrder.ArrivingEnd;
                    wp.BodyToward = posedOrder.BodyToward;
                    wp.LocomotiveFrontEnd = PosedWaypoint.FrontEnd(wp.Locomotive);
                    wp.OverwriteLocation(Graph.Shared.ResolveLocationString(posedOrder.LocationString));
                    WaypointQueueController.Shared.UpdateWaypoint(wp);
                    if (WaypointQueueController.Shared.TryStartProactiveBackOffForCouple(wp, ordersHelper, targetCar))
                        return true;
                    ModLocator.Loader.Log($"Sending posed nearby coupling waypoint for {wp.Locomotive.Ident} to {targetCar.Ident} ({chosenEnd}, trainEnd={effectiveTrainEnd})");
                    autoEngineerService.SendToWaypoint(ordersHelper, posedOrder);
                    return true;
                }

                Location bestLocation = GetCouplerLocation(targetCar, nearestEnd);
                wp.OverwriteLocation(bestLocation);
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                if (WaypointQueueController.Shared.TryStartProactiveBackOffForCouple(wp, ordersHelper, targetCar))
                    return true;
                ModLocator.Loader.Log($"Sending target coupling waypoint for {wp.Locomotive.Ident} to {bestLocation} with coupling to {targetCar.Ident}");
                autoEngineerService.SendToWaypoint(ordersHelper, bestLocation, targetCar.id);
                return true;
            }

            throw new CouplingException($"Found no nearby cars to couple for {wp.Locomotive.Ident} within straight line track search distance of {ModLocator.Settings.NearbyCouplingSearchDistanceInCarLengths} car lengths.", wp);
        }

        private Car ScanLinedTrackAhead(IGraphView view, Location startMark, float searchRadius, HashSet<Car> consist)
        {
            Location prev = startMark;
            for (float dist = 1.0f; dist <= searchRadius; dist += StraightSearchStepMeters)
            {
                try
                {
                    Location checkLocation = view.LocationByMoving(startMark, dist, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true);
                    Car candidate = trainControllerWrapper.CheckForCarAtLocation(checkLocation);
                    if (candidate != null && !consist.Contains(candidate))
                    {
                        return candidate;
                    }
                    if (dist > 1.0f && Graph.Shared.GetDistanceBetweenClose(prev, checkLocation) < 0.05f)
                    {
                        break; // Reached end of track
                    }
                    prev = checkLocation;
                }
                catch (Exception)
                {
                    break;
                }
            }
            return null;
        }

        private Car ScanForwardBranchesAhead(IGraphView view, Location startMark, float searchRadius, HashSet<Car> consist)
        {
            Graph graph = Graph.Shared;
            if (graph == null || startMark.segment == null)
                return null;

            // BFS forward from startMark across facing switches (never reversing at a trailing node)
            var queue = new Queue<(Location Entry, float DistSoFar)>();
            var visited = new HashSet<(TrackSegment Segment, TrackSegment.End Dir)>();
            queue.Enqueue((startMark, 0f));

            Car bestCar = null;
            float bestDist = float.MaxValue;

            int safety = 0;
            while (queue.Count > 0 && ++safety <= 200)
            {
                var (entry, distSoFar) = queue.Dequeue();
                TrackSegment seg = entry.segment;
                if (seg == null) continue;

                // Direction of travel along seg: moving +distance goes toward entry.end.Flipped()
                // Wait: in Railroader, Location.Moving(+d) moves AWAY from Location.end (toward Location.end.Flipped()).
                TrackSegment.End exitEnd = entry.end.Flipped();
                if (!visited.Add((seg, exitEnd)))
                    continue;

                float segLen = seg.GetLength();
                float remainingInSeg = Mathf.Max(0f, segLen - entry.distance);
                float maxStepInSeg = Mathf.Min(remainingInSeg, searchRadius - distSoFar);

                for (float d = 1.0f; d <= maxStepInSeg; d += StraightSearchStepMeters)
                {
                    try
                    {
                        Location probe = entry.Moving(d);
                        Car candidate = trainControllerWrapper.CheckForCarAtLocation(probe);
                        if (candidate != null && !consist.Contains(candidate))
                        {
                            float totalDist = distSoFar + d;
                            if (totalDist < bestDist)
                            {
                                bestDist = totalDist;
                                bestCar = candidate;
                            }
                            break; // Nearest car on this branch found
                        }
                    }
                    catch { break; }
                }

                float nextDist = distSoFar + remainingInSeg;
                if (nextDist >= searchRadius || nextDist >= bestDist)
                    continue;

                TrackNode exitNode = seg.NodeForEnd(exitEnd);
                if (exitNode == null) continue;

                foreach (TrackSegment nextSeg in graph.SegmentsConnectedTo(exitNode))
                {
                    if (nextSeg == null || nextSeg == seg || !SmartSwitchingService.IsUsableSegment(nextSeg))
                        continue;

                    // Only follow forward-continuing segments (skip sharp reverse legs at trailing switches)
                    TrackSegment.End nextEntryEnd = nextSeg.EndForNode(exitNode);
                    Location nextEntry = new Location(nextSeg, 0f, nextEntryEnd);
                    Vector3 outDir = graph.GetPosition(entry.Moving(Mathf.Min(1f, remainingInSeg))) - graph.GetPosition(entry);
                    Vector3 inDir = graph.GetPosition(nextEntry.Moving(Mathf.Min(1f, nextSeg.GetLength()))) - graph.GetPosition(nextEntry);
                    if (outDir.sqrMagnitude > 0.0001f && inDir.sqrMagnitude > 0.0001f && Vector3.Dot(outDir.normalized, inDir.normalized) < 0f)
                        continue;

                    queue.Enqueue((nextEntry, nextDist));
                }
            }

            return bestCar;
        }

        public bool FindNearbyCouplingInRadius(ManagedWaypoint wp, AutoEngineerOrdersHelper ordersHelper)
        {
            ModLocator.Loader.LogDebug($"Starting search for nearby coupling in radius");
            float searchRadius = ModLocator.Settings.NearbyCouplingSearchDistanceInCarLengths * AverageCarLengthMeters;
            List<string> alreadyCoupledIds = [.. carService.EnumerateCoupled(wp.Locomotive).Select(c => c.id)];
            List<string> nearbyCarIds = [.. trainControllerWrapper
                .GetNearbyCarIds(wp.Location, searchRadius)
                .Where(cid => !alreadyCoupledIds.Contains(cid))];

            Car bestMatchCar = null;
            Location bestMatchLocation = default;
            float bestMatchDistance = 100000;

            foreach (var carId in nearbyCarIds)
            {
                if (trainControllerWrapper.TryGetCarForId(carId, out Car car))
                {
                    if (car.EndGearA.IsCoupled && car.EndGearB.IsCoupled)
                    {
                        continue;
                    }

                    LogicalEnd nearestEnd = carService.ClosestLogicalEndTo(car, wp.Location);
                    GraphRouteSearchExtension.TryFindDistance(Graph.Shared, wp.Location, car.LocationFor(nearestEnd), out float totalDistance);
                    if (totalDistance < bestMatchDistance)
                    {
                        bestMatchCar = car;
                        bestMatchLocation = car.LocationFor(nearestEnd);
                        bestMatchDistance = totalDistance;
                    }
                }
            }
            if (bestMatchCar != null)
            {
                wp.CouplingSearchMode = ManagedWaypoint.CoupleSearchMode.None;
                wp.CoupleToCar = bestMatchCar;
                wp.CoupleToCarId = bestMatchCar.id;
                wp.StopAtWaypoint = true;
                wp.CurrentlyCouplingNearby = true;
                wp.StatusLabel = "Moving to couple nearby";

                if (TryPlanDirectCoupleOrder(wp.Locomotive, bestMatchCar, null, wp.CoupleBackTrainEnd, out OrderWaypoint posedOrder, out End chosenEnd))
                {
                    wp.CoupleToCarEnd = chosenEnd;
                    wp.ArrivingEnd = posedOrder.ArrivingEnd;
                    wp.BodyToward = posedOrder.BodyToward;
                    wp.LocomotiveFrontEnd = PosedWaypoint.FrontEnd(wp.Locomotive);
                    wp.OverwriteLocation(Graph.Shared.ResolveLocationString(posedOrder.LocationString));
                    WaypointQueueController.Shared.UpdateWaypoint(wp);
                    if (WaypointQueueController.Shared.TryStartProactiveBackOffForCouple(wp, ordersHelper, bestMatchCar))
                        return true;
                    ModLocator.Loader.Log($"Sending posed nearby-radius coupling waypoint for {wp.Locomotive.Ident} to {bestMatchCar.Ident} ({chosenEnd}, trainEnd={wp.CoupleBackTrainEnd})");
                    autoEngineerService.SendToWaypoint(ordersHelper, posedOrder);
                    return true;
                }

                Location orientedTargetLocation = Graph.Shared.LocationOrientedToward(bestMatchLocation, wp.Location);
                Location adjustedLocation = Graph.Shared.LocationByMoving(orientedTargetLocation, 0.5f, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true);
                wp.OverwriteLocation(adjustedLocation);

                WaypointQueueController.Shared.UpdateWaypoint(wp);
                if (WaypointQueueController.Shared.TryStartProactiveBackOffForCouple(wp, ordersHelper, bestMatchCar))
                    return true;

                ModLocator.Loader.Log($"Sending nearby coupling waypoint for {wp.Locomotive.Ident} to {adjustedLocation} with coupling to {bestMatchCar.Ident}");
                autoEngineerService.SendToWaypoint(ordersHelper, adjustedLocation, bestMatchCar.id);
                return true;
            }

            throw new CouplingException($"Found no nearby cars to couple for {wp.Locomotive.Ident} within search radius of {ModLocator.Settings.NearbyCouplingSearchDistanceInCarLengths} car lengths.", wp);
        }

        public bool FindSpecificCouplingTarget(ManagedWaypoint waypoint, AutoEngineerOrdersHelper ordersHelper)
        {
            Car targetCar = waypoint.CouplingSearchResultCar;
            if (targetCar == null)
            {
                throw new CouplingException($"Cannot find valid car matching \"{waypoint.CouplingSearchText}\" for {waypoint.Locomotive.Ident} to couple", waypoint);
            }

            LogicalEnd nearestEnd = carService.ClosestLogicalEndTo(targetCar, waypoint.Locomotive.OpsLocation);
            LogicalEnd oppositeEnd = carService.GetOppositeEnd(nearestEnd);

            Location bestLocation;
            End? preferredEnd = null;

            if (waypoint.SpecificCarEnd == ManagedWaypoint.CoupleCarEndPreference.FrontEnd
                || waypoint.SpecificCarEnd == ManagedWaypoint.CoupleCarEndPreference.RearEnd)
            {
                End requestedEnd = waypoint.SpecificCarEnd == ManagedWaypoint.CoupleCarEndPreference.FrontEnd ? End.F : End.R;
                LogicalEnd reqLogical = targetCar.EndToLogical(requestedEnd);
                if (targetCar[reqLogical].IsCoupled)
                {
                    throw new CouplingException($"Requested {requestedEnd} end of {targetCar.Ident} is already coupled for {waypoint.Locomotive.Ident}", waypoint);
                }
                bestLocation = GetCouplerLocation(targetCar, reqLogical);
                preferredEnd = requestedEnd;
            }
            else if (waypoint.SpecificCarEnd == ManagedWaypoint.CoupleCarEndPreference.Opposite)
            {
                if (!targetCar[oppositeEnd].IsCoupled)
                {
                    ModLocator.Loader.Log($"Opposite (farther) end of {targetCar.Ident} selected to couple");
                    bestLocation = GetCouplerLocation(targetCar, oppositeEnd);
                    preferredEnd = targetCar.LogicalToEnd(oppositeEnd);
                }
                else if (!targetCar[nearestEnd].IsCoupled)
                {
                    ModLocator.Loader.Log($"Opposite end of {targetCar.Ident} is coupled; falling back to open nearest end");
                    bestLocation = GetCouplerLocation(targetCar, nearestEnd);
                    preferredEnd = targetCar.LogicalToEnd(nearestEnd);
                }
                else
                {
                    ModLocator.Loader.LogError($"Both ends of {targetCar.Ident} are unavailable to couple");
                    throw new CouplingException($"Both ends of {targetCar.Ident} are unavailable for {waypoint.Locomotive.Ident} to couple", waypoint);
                }
            }
            else if (!targetCar[nearestEnd].IsCoupled)
            {
                ModLocator.Loader.Log($"Closest end of {targetCar.Ident} is available to couple");
                bestLocation = GetCouplerLocation(targetCar, nearestEnd);
                preferredEnd = targetCar.LogicalToEnd(nearestEnd);
            }
            else if (!targetCar[oppositeEnd].IsCoupled)
            {
                ModLocator.Loader.Log($"Furthest end of {targetCar.Ident} is available to couple");
                bestLocation = GetCouplerLocation(targetCar, oppositeEnd);
                preferredEnd = targetCar.LogicalToEnd(oppositeEnd);
            }
            else
            {
                ModLocator.Loader.LogError($"Both ends of {targetCar.Ident} are unavailable to couple");
                throw new CouplingException($"Both ends of {targetCar.Ident} are unavailable for {waypoint.Locomotive.Ident} to couple", waypoint);
            }

            if (bestLocation.IsValid)
            {
                waypoint.StatusLabel = $"Moving to couple {targetCar.Ident}";
                waypoint.CouplingSearchMode = ManagedWaypoint.CoupleSearchMode.None;
                waypoint.CurrentlyCouplingSpecificCar = true;
                waypoint.StopAtWaypoint = true;
                waypoint.CoupleToCar = targetCar;
                waypoint.CoupleToCarId = targetCar.id;
                waypoint.CoupleToCarEnd = preferredEnd;

                // Plan a posed couple order respecting SpecificCarEnd & CoupleBackTrainEnd (Auto/Front/Rear) so AE
                // couples to the chosen end of the car and doesn't unnecessarily turn the locomotive around.
                if (TryPlanDirectCoupleOrder(waypoint.Locomotive, targetCar, preferredEnd, waypoint.CoupleBackTrainEnd, out OrderWaypoint posedOrder, out End chosenEnd))
                {
                    waypoint.CoupleToCarEnd = chosenEnd;
                    waypoint.ArrivingEnd = posedOrder.ArrivingEnd;
                    waypoint.BodyToward = posedOrder.BodyToward;
                    waypoint.LocomotiveFrontEnd = PosedWaypoint.FrontEnd(waypoint.Locomotive);
                    waypoint.OverwriteLocation(Graph.Shared.ResolveLocationString(posedOrder.LocationString));
                    WaypointQueueController.Shared.UpdateWaypoint(waypoint);
                    if (WaypointQueueController.Shared.TryStartProactiveBackOffForCouple(waypoint, ordersHelper, targetCar))
                        return true;
                    ModLocator.Loader.Log($"Sending posed specific-car coupling waypoint for {waypoint.Locomotive.Ident} to {targetCar.Ident} ({chosenEnd}, trainEnd={waypoint.CoupleBackTrainEnd})");
                    autoEngineerService.SendToWaypoint(ordersHelper, posedOrder);
                    return true;
                }

                waypoint.OverwriteLocation(bestLocation);
                WaypointQueueController.Shared.UpdateWaypoint(waypoint);
                if (WaypointQueueController.Shared.TryStartProactiveBackOffForCouple(waypoint, ordersHelper, targetCar))
                    return true;
                ModLocator.Loader.Log($"Sending target coupling waypoint for {waypoint.Locomotive.Ident} to {bestLocation} with coupling to {targetCar.Ident}");
                autoEngineerService.SendToWaypoint(ordersHelper, bestLocation, targetCar.id);
                return true;
            }

            throw new CouplingException($"Location {bestLocation} is not valid for {waypoint.Locomotive.Ident} to couple to {targetCar.Ident}.", waypoint);
        }

        private Location GetCouplerLocation(Car car, LogicalEnd logicalEnd)
        {
            End carEnd = car.LogicalToEnd(logicalEnd);
            if (carEnd == End.F)
            {
                return Graph.Shared.LocationByMoving(car.LocationF, 0.5f, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true);
            }
            else
            {
                return Graph.Shared.LocationByMoving(car.LocationR, -0.5f, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true).Flipped();
            }
        }
    }
}
