using Game.Messages;
using Game.State;
using HarmonyLib;
using Helpers;
using Model;
using Model.AI.Waypoints;
using Model.Definition.Data;
using Model.Ops;
using Model.Ops.Definition;
using RollingStock;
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
    internal class RefuelService(ICarService carService, AutoEngineerService autoEngineerService, IOpsControllerWrapper opsControllerWrapper)
    {
        private List<CarLoadTargetLoader> _carLoadTargetLoaders = [];
        private List<CarLoaderSequencer> _carLoaderSequencers = [];

        private readonly Dictionary<string, float> _cachedCarLoadQuantityByFuelCarId = [];

        public static string WaterLoadId => "rr/water";
        public static string CoalLoadId => "rr/coal";
        public static string DieselLoadId => "rr/diesel-fuel";

        public static string GetLabelForLoadId(string loadId)
        {
            Load load = null;
            Load.Resolve(ref load, loadId);
            if (load != null)
            {
                return load.description;
            }
            return "Unknown Load Id";
        }


        internal readonly struct RefuelStopOption
        {
            public RefuelStopOption(string label, string areaName, string loadId, string industryId, string loaderRegisteredId, Vector3 gamePoint, Location trackLocation, float distanceMeters, bool outOfStock)
            {
                Label = label;
                AreaName = areaName;
                LoadId = loadId;
                IndustryId = industryId;
                LoaderRegisteredId = loaderRegisteredId;
                GamePoint = gamePoint;
                TrackLocation = trackLocation;
                DistanceMeters = distanceMeters;
                OutOfStock = outOfStock;
            }

            public string Label { get; }
            public string AreaName { get; }
            public string LoadId { get; }
            public string IndustryId { get; }
            public string LoaderRegisteredId { get; }
            public Vector3 GamePoint { get; }
            public Location TrackLocation { get; }
            public float DistanceMeters { get; }
            public bool OutOfStock { get; }
        }

        public List<RefuelStopOption> GetAvailableRefuelStops(BaseLocomotive locomotive)
        {
            List<RefuelStopOption> results = [];
            if (locomotive == null || Graph.Shared == null)
                return results;

            if (_carLoadTargetLoaders.Count == 0)
            {
                RebuildCollections();
            }

            List<string> validLoads = locomotive.CarType.IsLocomotiveSteam
                ? [CoalLoadId, WaterLoadId]
                : (locomotive.CarType.IsLocomotiveDiesel ? [DieselLoadId] : [CoalLoadId, WaterLoadId, DieselLoadId]);

            Vector3 locoPos = locomotive.LocationF.GetPosition();
            HashSet<string> seenKeys = [];
            List<(CarLoadTargetLoader Loader, Location TrackLoc, Vector3 GamePos, string RegId, string IndustryId, string AreaName, float DistMeters, bool OutOfStock, string LoadLabel)> raw = [];

            foreach (CarLoadTargetLoader loader in _carLoadTargetLoaders)
            {
                if (loader == null || loader.load == null)
                    continue;
                string loadIdLower = loader.load.id?.ToLowerInvariant();
                if (!validLoads.Contains(loadIdLower))
                    continue;

                Location trackLoc;
                try
                {
                    if (!Graph.Shared.TryGetLocationFromWorldPoint(loader.transform.position, 10f, out trackLoc))
                        continue;
                }
                catch
                {
                    continue;
                }

                if (trackLoc.segment == null || !trackLoc.segment.Available || trackLoc.segment.ConstructionState != TrackConstructionState.Complete)
                    continue;

                Vector3 gamePos = WorldTransformer.WorldToGame(loader.transform.position);
                string regId = loader.keyValueObject?.RegisteredId ?? "";
                string dedupKey = !string.IsNullOrEmpty(regId) ? regId : $"{loadIdLower}|{gamePos.x:F0}|{gamePos.z:F0}";
                if (!seenKeys.Add(dedupKey))
                    continue;

                string industryId = GetSourceIndustryId(loader);
                bool outOfStock = !string.IsNullOrEmpty(industryId) && IsLoaderEmpty(industryId, loader.load.id);
                string areaName = OpsController.Shared?.ClosestAreaForGamePosition(trackLoc.GetPosition())?.name ?? "Unknown";
                float distMeters = Vector3.Distance(locoPos, trackLoc.GetPosition());
                string loadLabel = GetLabelForLoadId(loader.load.id);

                raw.Add((loader, trackLoc.Clamped(), gamePos, regId, industryId, areaName, distMeters, outOfStock, loadLabel));
            }

            // Collect coal loader positions so nearby water columns can be labeled "by coal"
            List<Vector3> coalPositions = _carLoadTargetLoaders
                .Where(l => l != null && l.load != null && string.Equals(l.load.id, CoalLoadId, StringComparison.OrdinalIgnoreCase))
                .Select(l => WorldTransformer.WorldToGame(l.transform.position))
                .ToList();

            // Group by (areaName, loadId) so duplicate loaders in the same town (e.g. multiple water towers in Bryson)
            // get clear landmark + compass disambiguators
            var groupCentroids = raw
                .GroupBy(r => (r.AreaName, LoadId: r.Loader.load.id.ToLowerInvariant()))
                .ToDictionary(
                    g => g.Key,
                    g => (Count: g.Count(), Center: g.Aggregate(Vector3.zero, (acc, item) => acc + item.TrackLoc.GetPosition()) / g.Count()));

            var rawWithHints = raw.Select(r =>
            {
                var key = (r.AreaName, LoadId: r.Loader.load.id.ToLowerInvariant());
                var grp = groupCentroids[key];
                string hint = BuildLoaderLocationHint(r.Loader, r.TrackLoc, r.AreaName, coalPositions, grp.Count > 1 ? grp.Center : (Vector3?)null);
                return (Raw: r, Hint: hint);
            }).ToList();

            // If any two loaders in the same (area, load) still have identical hints, append #1, #2
            var dupGroups = rawWithHints
                .GroupBy(x => (x.Raw.AreaName, LoadId: x.Raw.Loader.load.id.ToLowerInvariant(), x.Hint))
                .Where(g => g.Count() > 1)
                .ToList();
            Dictionary<string, int> dupIndexByReg = [];
            foreach (var g in dupGroups)
            {
                int idx = 1;
                foreach (var item in g.OrderBy(i => i.Raw.TrackLoc.GetPosition().x).ThenBy(i => i.Raw.TrackLoc.GetPosition().z))
                {
                    string k = !string.IsNullOrEmpty(item.Raw.RegId) ? item.Raw.RegId : $"{item.Raw.GamePos.x:F1},{item.Raw.GamePos.z:F1}";
                    dupIndexByReg[k] = idx++;
                }
            }

            foreach (var item in rawWithHints)
            {
                var r = item.Raw;
                string hint = item.Hint;
                string k = !string.IsNullOrEmpty(r.RegId) ? r.RegId : $"{r.GamePos.x:F1},{r.GamePos.z:F1}";
                if (dupIndexByReg.TryGetValue(k, out int num))
                {
                    hint = string.IsNullOrEmpty(hint) ? $"#{num}" : $"{hint} #{num}";
                }

                string distText = RouteAdvisorService.FormatDistance(r.DistMeters);
                string stockSuffix = r.OutOfStock ? " [Empty]" : "";
                string hintSegment = string.IsNullOrEmpty(hint) ? "" : $" ({hint})";
                string label = $"{r.AreaName} {r.LoadLabel}{hintSegment} · {distText}{stockSuffix}";

                results.Add(new RefuelStopOption(
                    label,
                    r.AreaName,
                    r.Loader.load.id,
                    r.IndustryId,
                    r.RegId,
                    r.GamePos,
                    r.TrackLoc,
                    r.DistMeters,
                    r.OutOfStock));
            }

            // Sort nearest town first; within the same town, list Coal before Water so steam
            // locomotives refuel coal first (where a water tower is usually right beside it).
            if (locomotive.CarType.IsLocomotiveSteam)
            {
                Dictionary<string, float> areaMinDist = results
                    .GroupBy(r => r.AreaName ?? "", StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Min(x => x.DistanceMeters), StringComparer.OrdinalIgnoreCase);

                results = results
                    .OrderBy(r => areaMinDist.TryGetValue(r.AreaName ?? "", out float md) ? md : r.DistanceMeters)
                    .ThenBy(r => string.Equals(r.LoadId, CoalLoadId, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(r => r.DistanceMeters)
                    .ToList();
            }
            else
            {
                results.Sort((a, b) => a.DistanceMeters.CompareTo(b.DistanceMeters));
            }
            return results;
        }

        internal static bool TryFindCoalAndWaterPair(List<RefuelStopOption> stops, RefuelStopOption selected, out RefuelStopOption coalStop, out RefuelStopOption waterStop)
        {
            coalStop = default;
            waterStop = default;
            if (stops == null || stops.Count == 0)
                return false;

            List<RefuelStopOption> coals = stops.Where(s => string.Equals(s.LoadId, CoalLoadId, StringComparison.OrdinalIgnoreCase)).ToList();
            List<RefuelStopOption> waters = stops.Where(s => string.Equals(s.LoadId, WaterLoadId, StringComparison.OrdinalIgnoreCase)).ToList();
            if (coals.Count == 0 || waters.Count == 0)
                return false;

            if (string.Equals(selected.LoadId, CoalLoadId, StringComparison.OrdinalIgnoreCase))
            {
                coalStop = selected;
            }
            else
            {
                // Pick the coal loader closest to the selected water loader (preferring same town)
                coalStop = coals
                    .OrderBy(c => string.Equals(c.AreaName, selected.AreaName, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(c => Vector3.Distance(c.GamePoint, selected.GamePoint))
                    .First();
            }

            // Pick the water loader closest to that coal loader so both happen at the same service rack
            Vector3 coalPos = coalStop.GamePoint;
            waterStop = waters
                .OrderBy(w => Vector3.Distance(w.GamePoint, coalPos))
                .First();
            return true;
        }

        private static string BuildLoaderLocationHint(CarLoadTargetLoader loader, Location trackLoc, string areaName, List<Vector3> coalPositions, Vector3? groupCenter)
        {
            Vector3 pos = trackLoc.GetPosition();
            List<string> parts = [];

            // 1. Check nearby landmark (coal tower, turntable, passenger station, or named industry track)
            string landmark = FindNearestLandmark(loader, trackLoc, pos, areaName, coalPositions);
            if (!string.IsNullOrEmpty(landmark))
                parts.Add(landmark);

            // 2. If there are multiple loaders of the same type in this town and we don't already have a unique landmark,
            // include compass side relative to group center (keep hints short so dropdown rows stay crisp)
            if (groupCenter.HasValue)
            {
                Vector3 delta = pos - groupCenter.Value;
                delta.y = 0f;
                if (delta.sqrMagnitude > 25f) // > 5 m apart
                {
                    string[] compass = ["N", "NE", "E", "SE", "S", "SW", "W", "NW"];
                    float angle = Mathf.Repeat(Mathf.Atan2(delta.x, delta.z) * Mathf.Rad2Deg, 360f);
                    string dir = compass[Mathf.RoundToInt(angle / 45f) % compass.Length];
                    parts.Add(dir);
                }
            }

            return string.Join(", ", parts);
        }

        private static string FindNearestLandmark(CarLoadTargetLoader loader, Location trackLoc, Vector3 pos, string areaName, List<Vector3> coalPositions)
        {
            try
            {
                // Water column right next to a coal tower (engine service area)
                if (string.Equals(loader.load?.id, WaterLoadId, StringComparison.OrdinalIgnoreCase))
                {
                    if (coalPositions.Any(cp => Vector3.Distance(cp, pos) <= 55f))
                        return "by coal";
                }

                // Near a turntable
                if (Graph.Shared?.Turntables != null)
                {
                    foreach (Turntable tt in Graph.Shared.Turntables)
                    {
                        if (tt != null && Vector3.Distance(tt.Position, pos) <= 70f)
                            return "by turntable";
                    }
                }

                // On or right beside a passenger station platform
                if (OpsController.Shared?.Areas != null)
                {
                    foreach (var stop in OpsController.Shared.Areas
                        .Where(a => a != null)
                        .SelectMany(a => a.Industries)
                        .Select(i => i?.PassengerStop)
                        .Where(s => s != null && s.Spans != null))
                    {
                        foreach (TrackSpan span in stop.Spans)
                        {
                            if (span == null || !span.lower.HasValue) continue;
                            if (Vector3.Distance(Graph.Shared.GetPosition(span.lower.Value), pos) <= 75f
                                || (span.upper.HasValue && Vector3.Distance(Graph.Shared.GetPosition(span.upper.Value), pos) <= 75f))
                            {
                                return "by station";
                            }
                        }
                    }

                    // On a named industry track (e.g. Repair / Engine Service / Depot)
                    IndustryComponent onComp = OpsController.Shared.AllIndustryComponents
                        .FirstOrDefault(c => c != null && c.TrackSpans != null && c.TrackSpans.Any(s => s != null && s.Contains(trackLoc)));
                    if (onComp != null && !string.IsNullOrEmpty(onComp.DisplayName))
                    {
                        string compName = onComp.DisplayName;
                        if (!string.IsNullOrEmpty(areaName) && compName.StartsWith(areaName, StringComparison.OrdinalIgnoreCase))
                            compName = compName.Substring(areaName.Length).Trim(' ', '-', '—');
                        if (!string.IsNullOrEmpty(compName))
                            return compName;
                    }
                }
            }
            catch { }
            return string.Empty;
        }

        public void RebuildCollections()
        {
            _carLoadTargetLoaders.Clear();
            _carLoaderSequencers.Clear();

            _carLoadTargetLoaders = [.. UnityEngine.Object.FindObjectsByType<CarLoadTargetLoader>(FindObjectsSortMode.None)];
            _carLoaderSequencers = [.. UnityEngine.Object.FindObjectsByType<CarLoaderSequencer>(FindObjectsSortMode.None)];
        }

        public void OrderToRefuel(ManagedWaypoint waypoint, AutoEngineerOrdersHelper ordersHelper, out List<BaseLocomotive> locosForRefuelList)
        {
            ModLocator.Loader.Log($"Beginning order to refuel {waypoint.Locomotive.Ident} for waypoint");

            BaseLocomotive locoForRefuel = null;
            // Only populate the refuel loco id queue if it is currently empty
            if (waypoint.RefuelLocoIdsQueue.Count > 0)
            {
                locoForRefuel = carService.GetLocoById(waypoint.RefuelLocoIdsQueue.First());
                locosForRefuelList = [waypoint.Locomotive];
            }
            else
            {
                locosForRefuelList = waypoint.EnableMultipleRefueling
                    ? GetCoupledLocosForRefuel(waypoint.Locomotive, waypoint.RefuelLoadId, waypoint.Location)
                    : [waypoint.Locomotive];

                waypoint.RefuelLocoIdsQueue = locosForRefuelList.Select(l => l.id).ToList();
                locoForRefuel = locosForRefuelList.First();
            }

            waypoint.CurrentlyRefueling = true;

            if (waypoint.MaxSpeedAfterRefueling == 0 || (ordersHelper.Orders.MaxSpeedMph != waypoint.RefuelingSpeedLimit && ordersHelper.Orders.MaxSpeedMph > 0))
            {
                waypoint.MaxSpeedAfterRefueling = ordersHelper.Orders.MaxSpeedMph > 0 ? ordersHelper.Orders.MaxSpeedMph : 35;
            }
            // Set speed limit to help prevent train from overrunning waypoint
            int speedWhileRefueling = waypoint.RefuelingSpeedLimit;
            ordersHelper.SetOrdersValue(null, null, maxSpeedMph: speedWhileRefueling, null, null);

            // Make sure AE knows how many cars in case we coupled just before this
            carService.UpdateCarsForAE(waypoint.Locomotive as BaseLocomotive);

            OrderLocomotiveToRefuel(locoForRefuel, waypoint, ordersHelper);
        }

        public void OrderLocomotiveToRefuel(BaseLocomotive locoForRefuel, ManagedWaypoint waypoint, AutoEngineerOrdersHelper ordersHelper, float extraBiasMeters = 0f)
        {
            Location locationToMove = GetRefuelLocation(locoForRefuel, waypoint, extraBiasMeters, out bool alreadyAligned);
            _cachedCarLoadQuantityByFuelCarId.Remove(locoForRefuel.id);

            if (alreadyAligned)
            {
                ModLocator.Loader.Log($"WQP Refuel: {locoForRefuel.Ident} is already aligned under {waypoint.RefuelLoadId} loader; starting load in place.");
                waypoint.StatusLabel = $"Refueling {GetLabelForLoadId(waypoint.RefuelLoadId)}";
                waypoint.StopAtWaypoint = true;
                WaypointQueueController.Shared.UpdateWaypoint(waypoint);
                return;
            }

            ModLocator.Loader.Log($"Sending refueling waypoint for {waypoint.Locomotive.Ident} to {locationToMove} to refuel {locoForRefuel.Ident}");
            waypoint.StatusLabel = $"Moving to refuel {waypoint.RefuelLoadId}";
            waypoint.OverwriteLocation(locationToMove);
            waypoint.StopAtWaypoint = true;
            WaypointQueueController.Shared.UpdateWaypoint(waypoint);
            autoEngineerService.SendToWaypoint(ordersHelper, locationToMove);
        }

        public float GetSlotDistanceToLoaderMeters(BaseLocomotive locoForRefuel, ManagedWaypoint waypoint)
        {
            try
            {
                Car fuelCar = GetFuelCar(locoForRefuel);
                if (fuelCar == null) return float.MaxValue;
                Vector3 slotPos = GetFuelCarLoadSlotPosition(fuelCar, waypoint.RefuelLoadId, out _);
                return Vector3.Distance(slotPos.ZeroY(), waypoint.RefuelPoint.ZeroY());
            }
            catch
            {
                return float.MaxValue;
            }
        }

        private List<BaseLocomotive> GetCoupledLocosForRefuel(BaseLocomotive locomotive, string refuelLoadName, Location location)
        {
            carService.GetTrainEndLocations(locomotive, location, out _, out _, out _, out LogicalEnd closestEnd, out LogicalEnd furthestEnd);

            if (refuelLoadName == WaterLoadId || refuelLoadName == CoalLoadId)
            {
                return [.. carService.EnumerateCoupled(locomotive, closestEnd).Where(c => c.CarType.IsLocomotiveSteam).Cast<BaseLocomotive>()];
            }
            if (refuelLoadName == DieselLoadId)
            {
                return [.. carService.EnumerateCoupled(locomotive, closestEnd).Where(c => c.CarType.IsLocomotiveDiesel).Cast<BaseLocomotive>()];
            }
            return [];
        }

        private static float TrackOrLinearDistance(Location a, Location b)
        {
            if (Graph.Shared != null && GraphRouteSearchExtension.TryFindDistance(Graph.Shared, a, b, out float trackDist) && trackDist >= 0f && trackDist < 5000f)
            {
                return trackDist;
            }
            return Vector3.Distance(a.GetPosition().ZeroY(), b.GetPosition().ZeroY());
        }

        private Location GetRefuelLocation(BaseLocomotive locomotive, ManagedWaypoint waypoint, float extraBiasMeters, out bool alreadyAligned)
        {
            alreadyAligned = false;
            Car fuelCar = GetFuelCar(locomotive);

            Vector3 loadSlotPosition = GetFuelCarLoadSlotPosition(fuelCar, waypoint.RefuelLoadId, out float slotMaxCapacity);
            waypoint.RefuelMaxCapacity = slotMaxCapacity;

            if (!Graph.Shared.TryGetLocationFromGamePoint(waypoint.RefuelPoint, 10f, out Location targetLoaderLocation))
            {
                throw new RefuelException($"Failed to get track graph location from refuel game point {waypoint.RefuelPoint}.", waypoint);
            }

            float straightSlotToLoader = Vector3.Distance(loadSlotPosition.ZeroY(), waypoint.RefuelPoint.ZeroY());
            if (extraBiasMeters == 0f && straightSlotToLoader <= 0.40f)
            {
                alreadyAligned = true;
                return targetLoaderLocation;
            }

            // Live-delta track-graph positioning: measure the actual distance from fuelCar's current
            // load slot to the loader along the track, then step that exact delta outward from the
            // leading outer coupler of the consist. This avoids stretched-vs-compressed coupler slack
            // error, curved-track chord error, and the straddling sign bug in length-difference math.
            try
            {
                List<Car> consist = [.. carService.EnumerateCoupled(locomotive, LogicalEnd.A)];
                if (consist.Count > 0 && Graph.Shared.TryGetLocationFromGamePoint(loadSlotPosition, 10f, out Location currentSlotLocation))
                {
                    IGraphView view = Graph.Shared.Current;
                    float deltaMeters = TrackOrLinearDistance(currentSlotLocation, targetLoaderLocation);
                    if (deltaMeters < 0.05f) deltaMeters = straightSlotToLoader;

                    // Determine which direction along fuelCar (toward consist End A vs End B) moves closer to targetLoaderLocation
                    Location fuelEndA = fuelCar.LocationFor(LogicalEnd.A);
                    Location fuelEndB = fuelCar.LocationFor(LogicalEnd.B);
                    Location slotFacingA = Vector3.Distance(currentSlotLocation.GetPosition(), fuelEndA.GetPosition()) > 0.25f
                        ? Graph.Shared.LocationOrientedToward(currentSlotLocation, fuelEndA)
                        : Graph.Shared.LocationOrientedToward(currentSlotLocation, fuelEndB).Flipped();

                    Location probeA = view.LocationByMoving(slotFacingA, 0.5f, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true);
                    Location probeB = view.LocationByMoving(slotFacingA.Flipped(), 0.5f, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true);

                    bool moveTowardEndA = TrackOrLinearDistance(probeA, targetLoaderLocation) <= TrackOrLinearDistance(probeB, targetLoaderLocation);

                    Car leadingCar = moveTowardEndA ? consist[0] : consist[consist.Count - 1];
                    LogicalEnd leadingEnd = moveTowardEndA ? LogicalEnd.A : LogicalEnd.B;
                    Location leadingMark = PosedWaypoint.CouplerMark(view, leadingCar, leadingCar.LogicalToEnd(leadingEnd));

                    // AutoEngineerPlanner.IsUnderTrain triggers at < 1.0 m from the train's outer end.
                    // CouplerMark is already 0.5 m outward from LocationFor(leadingEnd), so stepping
                    // deltaMeters + 0.35 m outward from CouplerMark (= deltaMeters + 0.85 m from outer end)
                    // accounts for IsUnderTrain's 1.0 m threshold minus ~0.15 m stopping coast at 5 mph.
                    float moveOut = Mathf.Max(0.75f, deltaMeters + 0.35f + extraBiasMeters);
                    Location targetLoc = view.LocationByMoving(leadingMark, moveOut, checkSwitchAgainstMovement: false, stopAtEndOfTrack: true).Clamped();
                    if (targetLoc.IsValid)
                    {
                        ModLocator.Loader.Log($"WQP Refuel live-delta for {locomotive.Ident}: slot->loader={deltaMeters:F2}m (straight={straightSlotToLoader:F2}m), leading={leadingCar.Ident}({leadingEnd}), moveOut={moveOut:F2}m -> {targetLoc}");
                        return targetLoc;
                    }
                }
            }
            catch (Exception ex)
            {
                ModLocator.Loader.LogDebug($"WQP Refuel live-delta fallback: {ex.Message}");
            }

            // Legacy fallback if live-delta projection failed
            (Location closestTrainEndLocation, Location furthestTrainEndLocation) = carService.GetTrainEndLocations(locomotive, targetLoaderLocation, out _, out _, out _, out _, out _);

            LogicalEnd furthestFuelCarEnd = carService.ClosestLogicalEndTo(fuelCar, furthestTrainEndLocation);
            LogicalEnd closestFuelCarEnd = carService.GetOppositeEnd(furthestFuelCarEnd);

            List<Car> coupledCarsToEnd = carService.EnumerateAdjacentCarsTowardEnd(fuelCar, furthestFuelCarEnd, inclusive: true);
            float distanceFromFurthestEndOfTrainToFuelCarInclusive = CarService.CalculateTotalLength(coupledCarsToEnd);

            float distanceFromClosestFuelCarEndToSlot = Vector3.Distance(fuelCar.LocationFor(closestFuelCarEnd).GetPosition().ZeroY(), loadSlotPosition.ZeroY());

            float totalTrainLength = CarService.CalculateTotalLength([.. carService.EnumerateCoupled(locomotive)]);

            Location locationToMoveToward = new();
            float distanceToMove = 0;

            Vector3 targetLoaderPosition = targetLoaderLocation.GetPosition();
            Vector3 closestTrainEndPosition = closestTrainEndLocation.GetPosition();
            Vector3 furthestTrainEndPosition = furthestTrainEndLocation.GetPosition();

            bool slotBeyondFurthestEnd = IsTargetBetween(furthestTrainEndPosition, loadSlotPosition, closestTrainEndPosition, inclusive: true);
            bool slotBeyondClosestEnd = IsTargetBetween(closestTrainEndPosition, loadSlotPosition, furthestTrainEndPosition, inclusive: true);

            var clampedSlotPosition = loadSlotPosition;
            if (slotBeyondClosestEnd) clampedSlotPosition = closestTrainEndPosition;
            else if (slotBeyondFurthestEnd) clampedSlotPosition = furthestTrainEndPosition;

            if (IsTargetBetween(clampedSlotPosition, targetLoaderPosition, closestTrainEndPosition, inclusive: true))
            {
                distanceToMove = distanceFromFurthestEndOfTrainToFuelCarInclusive - distanceFromClosestFuelCarEndToSlot;
                locationToMoveToward = furthestTrainEndLocation;
            }

            if (IsTargetBetween(clampedSlotPosition, targetLoaderPosition, furthestTrainEndPosition, inclusive: true))
            {
                distanceToMove = totalTrainLength - distanceFromFurthestEndOfTrainToFuelCarInclusive + distanceFromClosestFuelCarEndToSlot;
                locationToMoveToward = closestTrainEndLocation;
            }

            float adjustedMagnitude = distanceToMove + 0.85f + extraBiasMeters;
            bool isStraddling = IsTargetBetween(targetLoaderPosition, closestTrainEndPosition, furthestTrainEndPosition);
            float signedMove = isStraddling ? adjustedMagnitude : -adjustedMagnitude;

            Location orientedTargetLocation = Graph.Shared.LocationOrientedToward(targetLoaderLocation, locationToMoveToward);
            Location locationToMove = Graph.Shared.LocationByMoving(orientedTargetLocation, signedMove, false, true);

            return locationToMove;
        }

        private Vector3 GetFuelCarLoadSlotPosition(Car fuelCar, string refuelLoadName, out float maxCapacity)
        {
            LoadSlot loadSlot = fuelCar.Definition.LoadSlots.Find(slot => slot.RequiredLoadIdentifier == refuelLoadName);

            maxCapacity = loadSlot.MaximumCapacity;

            int loadSlotIndex = fuelCar.Definition.LoadSlots.IndexOf(loadSlot);

            List<CarLoadTarget> carLoadTargets = fuelCar.GetComponentsInChildren<CarLoadTarget>().ToList();
            CarLoadTarget loadTarget = carLoadTargets.Find(clt => clt.slotIndex == loadSlotIndex);

            Vector3 loadSlotPosition = CalculatePositionFromLoadTarget(fuelCar, loadTarget);

            return loadSlotPosition;
        }

        private Vector3 CalculatePositionFromLoadTarget(Car fuelCar, CarLoadTarget loadTarget)
        {
            // This logic is based on CarLoadTargetLoader.LoadSlotFromCar
            Matrix4x4 transformMatrix = fuelCar.GetTransformMatrix(Graph.Shared);
            Vector3 point2 = fuelCar.transform.InverseTransformPoint(loadTarget.transform.position);
            Vector3 vector = transformMatrix.MultiplyPoint3x4(point2);
            return vector;
        }

        private bool IsTargetBetween(Vector3 target, Vector3 positionA, Vector3 positionB, bool inclusive = false)
        {
            // If target is in the middle, the distance between either end to the target will always be less than the length from one end to the other
            float distanceAToTarget = Vector3.Distance(positionA.ZeroY(), target.ZeroY());

            if (inclusive && distanceAToTarget == 0)
            {
                return true;
            }

            float distanceBToTarget = Vector3.Distance(positionB.ZeroY(), target.ZeroY());

            if (inclusive && distanceBToTarget == 0)
            {
                return true;
            }

            float distanceAtoB = Vector3.Distance(positionA.ZeroY(), positionB.ZeroY());

            if (distanceAToTarget < distanceAtoB && distanceBToTarget < distanceAtoB)
            {
                return true;
            }
            return false;
        }

        private List<string> GetValidLoadsForWaypoint(ManagedWaypoint waypoint)
        {
            BaseLocomotive locomotive = waypoint.Locomotive;

            if (locomotive == null)
            {
                return [WaterLoadId, CoalLoadId, DieselLoadId];
            }
            if (locomotive.CarType.IsLocomotiveSteam)
            {
                return [CoalLoadId, WaterLoadId];
            }
            if (locomotive.CarType.IsLocomotiveDiesel)
            {
                return [DieselLoadId];
            }
            return null;
        }

        public void CheckNearbyFuelLoaders(ManagedWaypoint waypoint)
        {
            List<string> validLoads = GetValidLoadsForWaypoint(waypoint);

            CarLoadTargetLoader closestLoader = null;
            float shortestDistance = 0;

            foreach (CarLoadTargetLoader targetLoader in _carLoadTargetLoaders)
            {
                if (!validLoads.Contains(targetLoader.load?.id?.ToLower()))
                {
                    continue;
                }

                bool hasLocation = false;
                Location loaderLocation;
                try
                {
                    hasLocation = Graph.Shared.TryGetLocationFromWorldPoint(targetLoader.transform.position, 10f, out loaderLocation);
                }
                catch (NullReferenceException)
                {
                    continue;
                }

                if (hasLocation)
                {
                    float distanceFromWaypointToLoader = Vector3.Distance(waypoint.Location.GetPosition(), loaderLocation.GetPosition());

                    float radiusToSearch = 5f;

                    if (distanceFromWaypointToLoader < radiusToSearch)
                    {
                        ModLocator.Loader.LogDebug($"Found {targetLoader.load.id} loader within {distanceFromWaypointToLoader}");
                        bool isCoal = string.Equals(targetLoader.load?.id, CoalLoadId, StringComparison.OrdinalIgnoreCase);
                        bool closestIsCoal = closestLoader != null && string.Equals(closestLoader.load?.id, CoalLoadId, StringComparison.OrdinalIgnoreCase);
                        bool preferThis = closestLoader == null
                            || (isCoal && !closestIsCoal && distanceFromWaypointToLoader <= shortestDistance + 1.5f)
                            || (!(closestIsCoal && !isCoal && shortestDistance <= distanceFromWaypointToLoader + 1.5f) && distanceFromWaypointToLoader < shortestDistance);
                        if (preferThis)
                        {
                            shortestDistance = distanceFromWaypointToLoader;
                            closestLoader = targetLoader;
                        }
                    }
                }
            }

            if (closestLoader != null)
            {
                ModLocator.Loader.Log($"Using loader named \"{closestLoader.load.id}\" with key value registered id {closestLoader.keyValueObject.RegisteredId} loader at {closestLoader.transform?.position}");
                Vector3 loaderPosition = WorldTransformer.WorldToGame(closestLoader.transform.position);
                // CarLoadTargetLoader uses game position for loading logic, not graph Location
                waypoint.SerializableRefuelPoint = new SerializableVector3(loaderPosition.x, loaderPosition.y, loaderPosition.z);
                // Water towers will have a null source industry
                waypoint.RefuelIndustryId = GetSourceIndustryId(closestLoader);
                waypoint.RefuelLoaderRegisteredId = closestLoader.keyValueObject.RegisteredId;
                waypoint.RefuelLoadId = closestLoader.load.id;
                waypoint.WillRefuel = true;
            }
        }

        private string GetSourceIndustryId(CarLoadTargetLoader targetLoader)
        {
            return Traverse.Create(targetLoader).Field("sourceIndustryId").GetValue<string>();
        }

        private Car GetFuelCar(BaseLocomotive locomotive)
        {
            Car fuelCar = locomotive;
            if (locomotive.CarType.IsLocomotiveSteam)
            {
                fuelCar = PatchSteamLocomotive.FuelCar(locomotive);
            }
            return fuelCar;
        }

        public bool IsLocoFull(BaseLocomotive locomotive, string refuelLoadName, float refuelMaxCapacity, out bool isIncreasing)
        {
            Car fuelCar = GetFuelCar(locomotive);
            CarLoadInfo? carLoadInfo = fuelCar.GetLoadInfo(refuelLoadName, out int slotIndex);
            isIncreasing = false;

            if (!carLoadInfo.HasValue)
            {
                ModLocator.Loader.LogError($"Locomotive {locomotive.Ident} had a null CarLoadInfo");
                return true;
            }

            if (_cachedCarLoadQuantityByFuelCarId.TryGetValue(locomotive.id, out var oldQuantity) && oldQuantity < carLoadInfo.Value.Quantity)
            {
                isIncreasing = true;
            }
            _cachedCarLoadQuantityByFuelCarId[locomotive.id] = carLoadInfo.Value.Quantity;

            LoadSlot loadSlot = fuelCar.Definition.LoadSlots[slotIndex];

            bool isFullVanilla = carLoadInfo.Value.Quantity / loadSlot.MaximumCapacity > 0.999f;

            if (isFullVanilla)
            {
                ModLocator.Loader.Log($"Fuel car {fuelCar.Ident} is full");
            }
            return isFullVanilla;
        }

        public bool IsLoaderEmpty(string industryId, string refuelLoadId)
        {
            if (!opsControllerWrapper.TryGetIndustryById(industryId, out Industry industry))
            {
                // Water towers are unlimited and have a null industry
                return false;
            }

            if (industry.Storage == null)
            {
                ModLocator.Loader.Log($"Storage is null for {industry.name}");
                return true;
            }

            Load matchingLoad = industry.Storage.Loads().ToList().Find(l => l.id == refuelLoadId);

            if (matchingLoad == null)
            {
                ModLocator.Loader.Log($"Industry {industry.name} is empty, did not find matching load for {refuelLoadId}");
                return true;
            }

            if (industry.Storage.QuantityInStorage(matchingLoad) <= 0f)
            {
                ModLocator.Loader.Log($"Industry {industry.name} is empty, quantity in storage was zero");
                return true;
            }
            return false;
        }

        public bool NeedsRefuel(ManagedWaypoint waypoint)
        {
            if (waypoint == null || waypoint.Locomotive == null)
                return false;

            if (waypoint.RefuelBelowPercent >= 100)
                return true;

            float threshold = Mathf.Clamp(waypoint.RefuelBelowPercent, 1, 99) / 100f;
            List<BaseLocomotive> locos = waypoint.EnableMultipleRefueling
                ? GetCoupledLocosForRefuel(waypoint.Locomotive, waypoint.RefuelLoadId, waypoint.Location)
                : [waypoint.Locomotive];

            if (locos.Count == 0)
                locos = [waypoint.Locomotive];

            foreach (BaseLocomotive loco in locos)
            {
                Car fuelCar = GetFuelCar(loco);
                if (fuelCar == null)
                    continue;
                CarLoadInfo? info = fuelCar.GetLoadInfo(waypoint.RefuelLoadId, out int slotIndex);
                if (!info.HasValue || slotIndex < 0 || slotIndex >= fuelCar.Definition.LoadSlots.Count)
                    continue;
                float capacity = fuelCar.Definition.LoadSlots[slotIndex].MaximumCapacity;
                if (capacity <= 0f)
                    continue;
                float level = Mathf.Clamp01(info.Value.Quantity / capacity);
                if (level < threshold)
                    return true;
            }

            return false;
        }

        public void CleanupAfterRefuel(ManagedWaypoint wp, AutoEngineerOrdersHelper ordersHelper)
        {
            ModLocator.Loader.Log($"Done refueling {wp.Locomotive.Ident}");
            wp.HasCompletedRefueling = true;
            wp.CurrentlyRefueling = false;
            SetCarLoaderSequencerWantsLoading(wp, false);
            WaypointQueueController.Shared.UpdateWaypoint(wp);

            int maxSpeed = wp.MaxSpeedAfterRefueling;
            if (maxSpeed == 0) maxSpeed = 35;
            ordersHelper.SetOrdersValue(null, null, maxSpeedMph: maxSpeed, null, null);
        }

        public void SetCarLoaderSequencerWantsLoading(ManagedWaypoint waypoint, bool value)
        {
            CarLoadTargetLoader loaderTarget = FindCarLoadTargetLoader(waypoint);
            if (loaderTarget == null)
            {
                ModLocator.Loader.LogError($"_carLoadTargetLoaders: {String.Join("-", _carLoadTargetLoaders.Select(c => $"[{c.keyValueObject.RegisteredId}, {waypoint.RefuelLoadId} loader]"))}");
                var message = $"Cannot find valid CarLoadTargetLoader for \"{waypoint.RefuelLoadId}\" at point {waypoint.RefuelPoint} with registered id {waypoint.RefuelLoaderRegisteredId}.";
                ModLocator.Loader.LogError(message);
                if (value)
                {
                    // Only throw if we are trying to activate the loader. If we're just cleaning up then it can fail silently.
                    throw new RefuelException(message, waypoint);
                }
            }
            CarLoaderSequencer sequencer = _carLoaderSequencers.Find(x => x.keyValueObject.RegisteredId == loaderTarget.keyValueObject.RegisteredId);
            if (sequencer != null)
            {
                StateManager.ApplyLocal(new PropertyChange(sequencer.keyValueObject.RegisteredId, sequencer.readWantsLoadingKey, new BoolPropertyValue(value)));
            }
            else
            {
                ModLocator.Loader.LogError($"_carLoaderSequencers: {String.Join("-", _carLoaderSequencers.Select(c => $"[{c.keyValueObject.RegisteredId}, {waypoint.RefuelLoadId} sequencer]"))}");
                var message = $"Cannot find valid CarLoaderSequencer for loader target {loaderTarget.name} with load \"{waypoint.RefuelLoadId}\" at point {waypoint.RefuelPoint} with registered id {loaderTarget.keyValueObject.RegisteredId}.";
                ModLocator.Loader.LogError(message);
                if (value)
                {
                    // Only throw if we are trying to activate the loader. If we're just cleaning up then it can fail silently.
                    throw new RefuelException(message, waypoint);
                }
            }
        }

        private CarLoadTargetLoader FindCarLoadTargetLoader(ManagedWaypoint waypoint)
        {
            CarLoadTargetLoader loader = null;
            // First try to find by registered id
            if (!String.IsNullOrEmpty(waypoint.RefuelLoaderRegisteredId))
            {
                loader = _carLoadTargetLoaders.Find(l => l.keyValueObject.RegisteredId == waypoint.RefuelLoaderRegisteredId);
            }

            // If that fails, then try to find by position
            if (loader == null)
            {
                Vector3 worldPosition = WorldTransformer.GameToWorld(waypoint.RefuelPoint);
                //Loader.LogDebug($"Starting search for target loader matching world point {worldPosition}");
                loader = _carLoadTargetLoaders.Find(l => l.transform.position == worldPosition);
                //Loader.LogDebug($"Found matching {loader.load.name} loader at game point {waypoint.RefuelPoint}");
            }

            return loader;
        }

        public void RepositionToRetryRefueling(ManagedWaypoint waypoint, BaseLocomotive currentRefuelLoco, AutoEngineerOrdersHelper ordersHelper)
        {
            _cachedCarLoadQuantityByFuelCarId.Remove(currentRefuelLoco.id);

            BaseLocomotive locomotive = waypoint.Locomotive;

            if (!Graph.Shared.TryGetLocationFromGamePoint(waypoint.RefuelPoint, 10f, out Location targetLoaderLocation))
            {
                throw new RefuelException($"Failed to get track graph location from refuel game point {waypoint.RefuelPoint}.", waypoint);
            }

            (Location closestTrainEndLocation, Location furthestTrainEndLocation) = carService.GetTrainEndLocations(locomotive, targetLoaderLocation, out _, out _, out _, out _, out _);

            Location orientedFurthestEnd = Graph.Shared.LocationOrientedToward(furthestTrainEndLocation, targetLoaderLocation);

            float distanceToMoveAwayFromLoader = 10;
            Location locationToMove = Graph.Shared.LocationByMoving(orientedFurthestEnd, -distanceToMoveAwayFromLoader);

            ModLocator.Loader.Log($"Sending retry refueling waypoint for {waypoint.Locomotive.Ident} to {locationToMove} to refuel {currentRefuelLoco.Ident}");
            waypoint.StatusLabel = $"Moving to refuel {waypoint.RefuelLoadId}";
            waypoint.OverwriteLocation(locationToMove);
            waypoint.StopAtWaypoint = true;
            autoEngineerService.SendToWaypoint(ordersHelper, locationToMove);
        }
    }
}
