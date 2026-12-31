using Model;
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

        public bool FindNearbyCoupling(ManagedWaypoint wp, AutoEngineerOrdersHelper ordersHelper)
        {
            return wp.OnlySeekNearbyOnTrackAhead ? FindNearbyCouplingInStraightLine(wp, ordersHelper) : FindNearbyCouplingInRadius(wp, ordersHelper);
        }

        public bool FindNearbyCouplingInStraightLine(ManagedWaypoint wp, AutoEngineerOrdersHelper ordersHelper)
        {
            ModLocator.Loader.LogDebug($"Starting search for nearby coupling in straight line");
            (Location closestTrainEndLocation, Location furthestTrainEndLocation) = carService.GetTrainEndLocations(wp.Locomotive, wp.Location, out float closestDistance, out Car closestCar, out Car furthestCar, out LogicalEnd closestEnd, out _);

            IGraphView view = Graph.Shared.Current;
            Location startMark;
            try
            {
                // PosedWaypoint.CouplerMark always points strictly outward from the open coupler
                // along the track, even when a long/MU consist spans curves or multiple switches.
                startMark = PosedWaypoint.CouplerMark(view, closestCar, closestCar.LogicalToEnd(closestEnd));
            }
            catch
            {
                Location oriented = Graph.Shared.LocationOrientedToward(closestTrainEndLocation, furthestTrainEndLocation);
                startMark = oriented.Flipped();
            }

            float searchRadius = ModLocator.Settings.NearbyCouplingSearchDistanceInCarLengths * AverageCarLengthMeters;
            HashSet<Car> consist = [.. carService.EnumerateCoupled(wp.Locomotive)];

            // Pass 1: walk strictly along the currently lined track ahead (2 m steps so short cars are never skipped).
            Car targetCar = ScanLinedTrackAhead(view, startMark, searchRadius, consist);

            // Pass 2: if nothing was on the currently lined branch (e.g. a facing switch ahead is
            // thrown to an empty track while the target cars sit on the diverging branch), search
            // all forward-reachable switch branches ahead up to searchRadius without reversing.
            if (targetCar == null)
            {
                targetCar = ScanForwardBranchesAhead(view, startMark, searchRadius, consist);
            }

            if (targetCar != null)
            {
                LogicalEnd nearestEnd = carService.ClosestLogicalEndTo(targetCar, closestTrainEndLocation);
                Location bestLocation;
                if (!targetCar[nearestEnd].IsCoupled)
                {
                    bestLocation = GetCouplerLocation(targetCar, nearestEnd);
                }
                else
                {
                    throw new CouplingException($"Closest end of {targetCar.Ident} is not available for {wp.Locomotive.Ident} to couple.", wp);
                }
                wp.StatusLabel = $"Moving to couple {targetCar.Ident}";
                wp.CouplingSearchMode = ManagedWaypoint.CoupleSearchMode.None;
                wp.CurrentlyCouplingNearby = true;
                wp.StopAtWaypoint = true;
                wp.CoupleToCar = targetCar;
                wp.CoupleToCarId = targetCar.id;
                wp.OverwriteLocation(bestLocation);
                WaypointQueueController.Shared.UpdateWaypoint(wp);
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
                wp.CoupleToCarId = bestMatchCar.id;
                wp.StopAtWaypoint = true;
                wp.CurrentlyCouplingNearby = true;
                wp.StatusLabel = "Moving to couple nearby";

                Location orientedTargetLocation = Graph.Shared.LocationOrientedToward(bestMatchLocation, wp.Location);
                Location adjustedLocation = Graph.Shared.LocationByMoving(orientedTargetLocation, 0.5f, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true);
                wp.OverwriteLocation(adjustedLocation);

                WaypointQueueController.Shared.UpdateWaypoint(wp);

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

            Location bestLocation;

            if (!targetCar[nearestEnd].IsCoupled)
            {
                ModLocator.Loader.Log($"Closest end of {targetCar.Ident} is available to couple");
                bestLocation = GetCouplerLocation(targetCar, nearestEnd);
            }
            else if (!targetCar[carService.GetOppositeEnd(nearestEnd)].IsCoupled)
            {
                ModLocator.Loader.Log($"Furthest end of {targetCar.Ident} is available to couple");
                bestLocation = GetCouplerLocation(targetCar, carService.GetOppositeEnd(nearestEnd));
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
                waypoint.OverwriteLocation(bestLocation);
                WaypointQueueController.Shared.UpdateWaypoint(waypoint);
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
