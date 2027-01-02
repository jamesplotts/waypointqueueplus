using Model;
using Model.AI;
using Model.AI.Waypoints;
using Model.Ops;
using System;
using System.Collections.Generic;
using System.Linq;
using Track;
using Track.Search;
using UI.Waypoints;
using UnityEngine;
using WaypointQueue.Model;
using WaypointQueue.State;

namespace WaypointQueue.Services
{
    /// <summary>
    /// Simulates a locomotive's queued waypoints forward from its current consist to produce:
    /// - per-waypoint Before -> After consist strips,
    /// - per-waypoint GhostState (exact track spots of the projected train AND every cut left behind earlier),
    /// - projected FinalTrain for the Auto Engineer waypoint picker.
    /// Adapted from QbanRambo's Train Orders (Forecast.cs — MIT License).
    /// </summary>
    internal sealed class ForecastCar
    {
        public string Id { get; }
        public Car Car { get; }
        public bool IsUnknown => Car == null;
        public bool IsCar => IsUnknown || SmartSwitchingService.IsFreightOrPassengerCar(Car);

        private ForecastCar(string id, Car car)
        {
            Id = id;
            Car = car;
        }

        public static ForecastCar Of(Car car) => new(car.id, car);
        public static ForecastCar Unknown(int number) => new($"__wqp_unknown_{number}", null);
    }

    internal sealed class CarSpot
    {
        public CarSpot(List<Location> path)
        {
            Path = path;
        }

        public List<Location> Path { get; }
        public Location Head => Path[0];

        public CarSpot Reversed() => new(Enumerable.Reverse(Path).Select(l => l.Flipped()).ToList());
    }

    internal sealed class GhostState
    {
        private string _signature;
        public List<(ForecastCar Car, CarSpot Spot)> Train { get; } = [];
        public List<(ForecastCar Car, CarSpot Spot)> Left { get; } = [];

        public bool Any => Train.Count > 0 || Left.Count > 0;

        public string Signature => _signature ??= string.Join(";", Train.Select(Format).Concat(["|"]).Concat(Left.Select(Format)));

        private static string Format((ForecastCar Car, CarSpot Spot) entry)
        {
            Location head = entry.Spot.Head;
            return $"{entry.Car.Id}:{head.segment?.id}:{head.distance:F1}:{head.end}";
        }
    }

    internal sealed class ForecastResult
    {
        public List<ForecastCar> Before { get; set; } = [];
        public List<ForecastCar> After { get; set; } = [];
        public HashSet<string> Added { get; } = [];
        public HashSet<string> Leaving { get; } = [];
        public string Note { get; set; }
        public bool Problem { get; set; }
        public bool Guess { get; set; }
    }

    internal sealed class ForecastRun
    {
        public Dictionary<string, ForecastResult> Results { get; } = [];
        public Dictionary<string, GhostState> Ghosts { get; } = [];
        public List<ForecastCar> FinalTrain { get; set; } = [];
        public bool FrontAtB { get; set; }
    }

    internal static class ConsistForecastService
    {
        private const float PickerCacheSeconds = 1f;
        private static BaseLocomotive _cachedFor;
        private static List<Car> _cachedCars;
        private static float _cachedAt = float.MinValue;

        internal static void InvalidateCache()
        {
            _cachedFor = null;
            _cachedCars = null;
            _cachedAt = float.MinValue;
        }

        internal static List<Car> GetProjectedConsist(BaseLocomotive locomotive)
        {
            if (locomotive == null) return null;
            if (_cachedFor == locomotive && Time.unscaledTime - _cachedAt < PickerCacheSeconds)
                return _cachedCars;

            _cachedFor = locomotive;
            _cachedAt = Time.unscaledTime;
            _cachedCars = null;

            if (ModStateManager.Shared == null)
                return null;

            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(locomotive.id);
            if (state == null || state.Waypoints == null || state.Waypoints.Count == 0)
                return null;

            ForecastRun run = Run(locomotive, state.Waypoints);
            List<Car> cars = run.FinalTrain.Where(c => c.Car != null).Select(c => c.Car).ToList();
            if (run.FrontAtB) cars.Reverse();
            if (!cars.Contains(locomotive))
                return null;

            _cachedCars = cars;
            return cars;
        }

        /// <summary>
        /// Returns the projected consist (in Car.LogicalEnd.A order) arriving at the specified waypoint
        /// after simulating all earlier waypoints in the locomotive's queue.
        /// </summary>
        internal static List<Car> GetProjectedConsistBefore(BaseLocomotive locomotive, string beforeWaypointId)
        {
            if (locomotive == null) return null;
            if (string.IsNullOrEmpty(beforeWaypointId) || ModStateManager.Shared == null)
                return [.. locomotive.EnumerateCoupled(Car.LogicalEnd.A)];

            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(locomotive.id);
            if (state == null || state.Waypoints == null || state.Waypoints.Count == 0)
                return [.. locomotive.EnumerateCoupled(Car.LogicalEnd.A)];

            int idx = state.Waypoints.FindIndex(w => w != null && w.Id == beforeWaypointId);
            if (idx <= 0)
                return [.. locomotive.EnumerateCoupled(Car.LogicalEnd.A)];

            List<ManagedWaypoint> prior = state.Waypoints.Take(idx).ToList();
            ForecastRun run = Run(locomotive, prior);
            List<Car> cars = run.FinalTrain.Where(c => c.Car != null).Select(c => c.Car).ToList();
            if (run.FrontAtB) cars.Reverse();
            if (cars.Count == 0 || !cars.Contains(locomotive))
                return [.. locomotive.EnumerateCoupled(Car.LogicalEnd.A)];

            return cars;
        }

        internal static ForecastRun Run(BaseLocomotive locomotive, IList<ManagedWaypoint> waypoints)
        {
            var run = new ForecastRun();
            if (locomotive == null) return run;

            try
            {
                var sim = new Simulation(locomotive);
                run.FrontAtB = sim.FrontAtB;

                if (waypoints != null)
                {
                    for (int i = 0; i < waypoints.Count; i++)
                    {
                        ManagedWaypoint wp = waypoints[i];
                        if (wp == null) continue;
                        ForecastResult result = sim.Apply(wp, isFirst: i == 0);
                        if (result != null)
                        {
                            run.Results[wp.Id] = result;
                        }
                        GhostState ghost = sim.Snapshot();
                        if (ghost != null && ghost.Any)
                        {
                            run.Ghosts[wp.Id] = ghost;
                        }
                    }
                }

                run.FinalTrain = sim.Train.ToList();
            }
            catch (Exception e)
            {
                ModLocator.Loader?.LogDebug($"ConsistForecastService.Run error: {e.Message}");
            }

            return run;
        }

        private sealed class StandingGroup(List<ForecastCar> cars, List<CarSpot> spots, bool cutFromFront)
        {
            public List<ForecastCar> Cars { get; } = cars;
            public List<CarSpot> Spots { get; } = spots;
            public bool CutFromFront { get; } = cutFromFront;
        }

        private sealed class Simulation
        {
            private const float CouplerGap = 0.25f;
            private const float CouplerOverhang = 0.35f;
            private const float UnknownLength = 14f;
            private const float SampleStep = 4f;
            private const float ProbeDistance = 20f;

            private readonly BaseLocomotive _loco;
            private readonly IGraphView _view;
            private readonly Dictionary<string, StandingGroup> _standing = [];
            private readonly HashSet<string> _placed = [];
            private readonly Dictionary<string, string> _leftByWpId = [];
            private List<CarSpot> _spots;
            private string _lastLeftCarId;
            private int _unknownCounter;
            private bool _hasMoved;

            public List<ForecastCar> Train { get; }
            public bool FrontAtB { get; }

            public Simulation(BaseLocomotive locomotive)
            {
                _loco = locomotive;
                _view = Graph.Shared?.Current;
                FrontAtB = locomotive.EndToLogical(Car.End.F) == Car.LogicalEnd.B;
                List<Car> coupled = [.. locomotive.EnumerateCoupled(Car.LogicalEnd.A)];
                if (FrontAtB) coupled.Reverse();
                Train = coupled.Select(ForecastCar.Of).ToList();
                foreach (var c in Train) _placed.Add(c.Id);

                try
                {
                    _spots = RealSpots();
                }
                catch
                {
                    _spots = null;
                }

                if (ModStateManager.Shared != null)
                {
                    LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(locomotive.id);
                    if (state != null)
                    {
                        if (!string.IsNullOrEmpty(state.LastLeftCarId))
                            _lastLeftCarId = state.LastLeftCarId;
                        if (state.CutCarIdByWaypointId != null)
                        {
                            foreach (var kv in state.CutCarIdByWaypointId)
                            {
                                _leftByWpId[kv.Key] = kv.Value;
                            }
                        }
                    }
                }
            }

            public GhostState Snapshot()
            {
                var state = new GhostState();
                if (_spots != null && _spots.Count == Train.Count)
                {
                    for (int i = 0; i < Train.Count; i++)
                    {
                        if (_spots[i] != null) state.Train.Add((Train[i], _spots[i]));
                    }
                }
                var seen = new HashSet<StandingGroup>();
                foreach (StandingGroup group in _standing.Values)
                {
                    if (!seen.Add(group) || group.Spots == null) continue;
                    int count = Math.Min(group.Cars.Count, group.Spots.Count);
                    for (int i = 0; i < count; i++)
                    {
                        if (group.Spots[i] != null) state.Left.Add((group.Cars[i], group.Spots[i]));
                    }
                }
                return state.Any ? state : null;
            }

            public ForecastResult Apply(ManagedWaypoint wp, bool isFirst)
            {
                if (wp.IsTurntableOrder)
                {
                    _spots = null;
                    _hasMoved = true;
                    return null;
                }

                bool changesConsist = wp.HasAnyCouplingOrders
                    || wp.HasAnyUncouplingOrders
                    || wp.RunAroundMode != ManagedWaypoint.RunAroundSide.None;

                // Pure move / wait / refuel / station step: still place the train spots on track for hover ghost!
                if (!changesConsist)
                {
                    if (!wp.ExecuteInPlace) Place(wp);
                    return null;
                }

                var result = new ForecastResult { Before = Train.ToList() };

                if (wp.HasAnyCouplingOrders)
                {
                    ApplyCoupling(wp, result);
                }
                else
                {
                    if (!wp.ExecuteInPlace) Place(wp);
                    if (wp.HasAnyUncouplingOrders)
                    {
                        ApplyUncoupling(wp, result, isFirst);
                    }
                }

                if (wp.RunAroundMode != ManagedWaypoint.RunAroundSide.None)
                {
                    ApplyRunAround(wp, result);
                }

                result.After = Train.ToList();
                _hasMoved = true;
                return result;
            }

            private void ApplyCoupling(ManagedWaypoint wp, ForecastResult result)
            {
                string targetId = null;
                Car.End? coupleEnd = null;
                bool isBackRef = false;

                if (wp.IsCoupling)
                {
                    targetId = wp.CoupleToCarId;
                    coupleEnd = wp.CoupleToCarEnd;
                }
                else if (wp.WillSeekSpecificCarCoupling)
                {
                    targetId = wp.CouplingSearchResultCar?.id;
                    if (string.IsNullOrEmpty(targetId))
                    {
                        result.Problem = true;
                        result.Note = "No car selected to couple to";
                        Place(wp);
                        return;
                    }
                    if (wp.SpecificCarEnd == ManagedWaypoint.CoupleCarEndPreference.FrontEnd)
                        coupleEnd = Car.End.F;
                    else if (wp.SpecificCarEnd == ManagedWaypoint.CoupleCarEndPreference.RearEnd)
                        coupleEnd = Car.End.R;
                }
                else if (wp.WillCoupleBack)
                {
                    isBackRef = true;
                    targetId = _lastLeftCarId;
                    if (string.IsNullOrEmpty(targetId))
                    {
                        result.Problem = true;
                        result.Note = "No earlier cut to couple back to";
                        return;
                    }
                }
                else if (wp.WillCoupleToWaypointCut)
                {
                    isBackRef = true;
                    if (string.IsNullOrEmpty(wp.CoupleBackFromWaypointId) || !_leftByWpId.TryGetValue(wp.CoupleBackFromWaypointId, out targetId) || string.IsNullOrEmpty(targetId))
                    {
                        result.Problem = true;
                        result.Note = "Referenced waypoint hasn't left its cars yet";
                        return;
                    }
                }
                else if (wp.WillSeekNearestCoupling)
                {
                    result.Guess = true;
                    int count = (wp.WillPostCoupleCutPickup && wp.WillUncoupleByCount && wp.NumberOfCarsToCut > 0)
                        ? wp.NumberOfCarsToCut
                        : 1;
                    result.Note = wp.WillPostCoupleCutPickup && wp.WillUncoupleByCount && wp.NumberOfCarsToCut > 0
                        ? $"Picks up {Cars(count)} from the nearest standing cut"
                        : "Couples to the nearest standing car when the waypoint runs";
                    var unknowns = Enumerable.Range(0, count).Select(_ => ForecastCar.Unknown(_unknownCounter++)).ToList();
                    foreach (var u in unknowns) result.Added.Add(u.Id);
                    bool attachFront = wp.CoupleBackTrainEnd != ManagedWaypoint.ReconnectTrainEnd.Auto
                        ? wp.CoupleBackTrainEnd == ManagedWaypoint.ReconnectTrainEnd.Front
                        : (ArrivingFront(wp) ?? false);
                    if (attachFront) Train.InsertRange(0, unknowns);
                    else Train.AddRange(unknowns);
                    if (!wp.ExecuteInPlace) Place(wp);
                    return;
                }

                if (string.IsNullOrEmpty(targetId))
                {
                    Place(wp);
                    return;
                }

                if (Train.Any(c => c.Id == targetId))
                {
                    result.Note = $"{CarName(targetId)} is already in the train";
                    return;
                }

                ManagedWaypoint.ReconnectCutEnd effectiveCutEnd = isBackRef
                    ? wp.CoupleBackCutEnd
                    : (wp.WillSeekSpecificCarCoupling && wp.SpecificCarEnd == ManagedWaypoint.CoupleCarEndPreference.Opposite
                        ? ManagedWaypoint.ReconnectCutEnd.OppositeEnd
                        : ManagedWaypoint.ReconnectCutEnd.Auto);

                if (!TryTake(targetId, coupleEnd, effectiveCutEnd, out List<ForecastCar> outward, out List<CarSpot> outwardSpots, out bool? cutFront))
                {
                    result.Problem = true;
                    result.Note = isBackRef ? "The cut cars are no longer available" : $"Can't find {CarName(targetId)}";
                    _spots = null;
                    return;
                }

                bool? explicitFront = ArrivingFront(wp);
                if (!wp.IsCoupling && wp.CoupleBackTrainEnd != ManagedWaypoint.ReconnectTrainEnd.Auto)
                {
                    explicitFront = wp.CoupleBackTrainEnd == ManagedWaypoint.ReconnectTrainEnd.Front;
                }
                if (!explicitFront.HasValue) result.Guess = true;
                bool attachAtFront = explicitFront ?? cutFront ?? NearerFront(outward[0]);

                if (wp.WillPostCoupleCutPickup && wp.UncouplingMode != ManagedWaypoint.UncoupleMode.None)
                {
                    ApplyPostCouplePickup(wp, outward, outwardSpots, attachAtFront, result);
                }
                else if (wp.WillPostCoupleCutDropoff && wp.UncouplingMode != ManagedWaypoint.UncoupleMode.None)
                {
                    AttachAll(outward, outwardSpots, attachAtFront, result);
                    ApplyPostCoupleDropoff(wp, outward, attachAtFront, result);
                }
                else
                {
                    AttachAll(outward, outwardSpots, attachAtFront, result);
                }
            }

            private void AttachAll(List<ForecastCar> outward, List<CarSpot> outwardSpots, bool front, ForecastResult result)
            {
                foreach (var car in outward)
                {
                    result.Added.Add(car.Id);
                    _standing.Remove(car.Id);
                    _placed.Add(car.Id);
                }
                List<CarSpot> trainSpots = null;
                try { trainSpots = CoupledSpots(outwardSpots, front); }
                catch { trainSpots = null; }

                if (front) Train.InsertRange(0, Enumerable.Reverse(outward));
                else Train.AddRange(outward);
                _spots = trainSpots;
                _hasMoved = true;
            }

            private void ApplyPostCouplePickup(ManagedWaypoint wp, List<ForecastCar> outward, List<CarSpot> outwardSpots, bool front, ForecastResult result)
            {
                int keepCount = outward.Count;
                if (wp.WillUncoupleByCount)
                {
                    keepCount = wp.NumberOfCarsToCut <= 0 ? outward.Count : Math.Min(wp.NumberOfCarsToCut, outward.Count);
                }
                else if (wp.WillUncoupleByDestination || wp.WillUncoupleByOpsPositionStatus || wp.WillUncoupleByLoadStatus)
                {
                    List<ForecastCar> matched = MatchBlock(outward, wp, isPostCouple: true);
                    if (matched.Count == 0)
                    {
                        result.Note = "No matching cars to pick up (stays coupled)";
                        keepCount = outward.Count;
                    }
                    else
                    {
                        int lastIdx = outward.FindLastIndex(c => matched.Contains(c));
                        keepCount = lastIdx + 1;
                    }
                }
                else if (wp.WillUncoupleBySpecificCar && wp.UncouplingSearchResultCar != null)
                {
                    int idx = outward.FindIndex(c => c.Id == wp.UncouplingSearchResultCar.id);
                    if (idx >= 0) keepCount = wp.ExcludeMatchingCarsFromCut ? idx : idx + 1;
                }

                List<ForecastCar> kept = outward.Take(keepCount).ToList();
                List<CarSpot> keptSpots = outwardSpots?.Take(keepCount).ToList();
                List<ForecastCar> left = outward.Skip(keepCount).ToList();
                List<CarSpot> leftSpots = outwardSpots?.Skip(keepCount).ToList();

                foreach (var car in kept)
                {
                    result.Added.Add(car.Id);
                    _standing.Remove(car.Id);
                    _placed.Add(car.Id);
                }

                List<CarSpot> trainSpots = null;
                try { trainSpots = CoupledSpots(keptSpots, front); }
                catch { trainSpots = null; }

                if (front) Train.InsertRange(0, Enumerable.Reverse(kept));
                else Train.AddRange(kept);
                _spots = trainSpots;
                _hasMoved = true;

                if (left.Count > 0)
                {
                    Stand(left, leftSpots, front);
                    _lastLeftCarId = left[0].Id;
                    _leftByWpId[wp.Id] = left[0].Id;
                }
            }

            private void ApplyPostCoupleDropoff(ManagedWaypoint wp, List<ForecastCar> coupledGroup, bool front, ForecastResult result)
            {
                List<ForecastCar> fromEnd = front ? Train.ToList() : Enumerable.Reverse(Train).ToList();
                List<ForecastCar> ownSide = fromEnd.Skip(coupledGroup.Count).ToList();
                List<ForecastCar> dropOwn = [];

                if (wp.WillUncoupleByCount)
                {
                    if (wp.NumberOfCarsToCut <= 0) return;
                    dropOwn = ownSide.Take(wp.NumberOfCarsToCut).ToList();
                }
                else if (wp.WillUncoupleKeepCount)
                {
                    List<ForecastCar> sideCars = ownSide.TakeWhile(c => c.IsCar).ToList();
                    int keep = Math.Max(0, wp.NumberOfCarsToCut);
                    int toDrop = sideCars.Count - keep;
                    if (toDrop <= 0)
                    {
                        result.Note = $"Keeping {Cars(keep)} (only {sideCars.Count} on that side — nothing dropped)";
                        return;
                    }
                    dropOwn = sideCars.Take(toDrop).ToList();
                }
                else if (wp.WillUncoupleAllExceptLocomotives || wp.WillUncoupleAllFrontCars || wp.WillUncoupleAllRearCars)
                {
                    dropOwn = ownSide.TakeWhile(c => c.IsCar).ToList();
                }
                else if (wp.WillUncoupleByDestination || wp.WillUncoupleByOpsPositionStatus || wp.WillUncoupleByLoadStatus)
                {
                    dropOwn = MatchBlock(ownSide, wp, isPostCouple: true);
                }
                else if (wp.WillUncoupleBySpecificCar && wp.UncouplingSearchResultCar != null)
                {
                    int idx = ownSide.FindIndex(c => c.Id == wp.UncouplingSearchResultCar.id);
                    if (idx >= 0)
                    {
                        int count = wp.ExcludeMatchingCarsFromCut ? idx : idx + 1;
                        dropOwn = ownSide.Take(count).ToList();
                    }
                }

                if (dropOwn.Count == 0)
                {
                    result.Note = "No matching cars from train to drop off";
                    return;
                }

                if (dropOwn.Any(c => c.Id == _loco.id))
                {
                    result.Problem = true;
                    result.Note = "Dropoff cut would include the locomotive";
                    return;
                }

                List<ForecastCar> leavingAll = Enumerable.Reverse(fromEnd.Take(coupledGroup.Count + dropOwn.Count)).ToList();
                List<CarSpot> leavingSpots = ExtractSpots(leavingAll, reverseSpots: front);

                foreach (var c in coupledGroup) result.Added.Remove(c.Id);
                foreach (var c in dropOwn) result.Leaving.Add(c.Id);
                foreach (var c in leavingAll) RemoveFromTrain(c);

                Stand(leavingAll, leavingSpots, front);
                _lastLeftCarId = leavingAll[0].Id;
                _leftByWpId[wp.Id] = leavingAll[0].Id;
            }

            private void ApplyUncoupling(ManagedWaypoint wp, ForecastResult result, bool isFirst)
            {
                bool cutFromFront = CutFromFront(wp, isFirst, out bool guessed);
                if (guessed) result.Guess = true;

                List<ForecastCar> ordered = cutFromFront ? Train.ToList() : Enumerable.Reverse(Train).ToList();
                List<ForecastCar> selected = [];

                switch (wp.UncouplingMode)
                {
                    case ManagedWaypoint.UncoupleMode.ByCount:
                        if (wp.NumberOfCarsToCut <= 0)
                        {
                            result.Note = "Cut count is 0";
                            return;
                        }
                        selected = ordered.Take(wp.NumberOfCarsToCut).ToList();
                        break;

                    case ManagedWaypoint.UncoupleMode.KeepCount:
                        {
                            List<ForecastCar> sideCars = ordered.TakeWhile(c => c.IsCar).ToList();
                            if (sideCars.Count == 0)
                            {
                                result.Problem = true;
                                result.Note = "Cut starts at the locomotive end — switch Count cars from";
                                return;
                            }
                            int keep = Math.Max(0, wp.NumberOfCarsToCut);
                            int toCut = sideCars.Count - keep;
                            if (toCut <= 0)
                            {
                                result.Note = $"Keeping {Cars(keep)} (only {sideCars.Count} on that side — nothing cut)";
                                return;
                            }
                            selected = sideCars.Take(toCut).ToList();
                            break;
                        }

                    case ManagedWaypoint.UncoupleMode.AllExceptLocomotives:
                        selected = Train.Where(c => c.IsCar).ToList();
                        break;

                    case ManagedWaypoint.UncoupleMode.AllFrontCars:
                        selected = Train.TakeWhile(c => c.IsCar).ToList();
                        cutFromFront = true;
                        result.Guess = false;
                        break;

                    case ManagedWaypoint.UncoupleMode.AllRearCars:
                        selected = Enumerable.Reverse(Train).TakeWhile(c => c.IsCar).ToList();
                        selected.Reverse(); // inner cut car first so StandingGroup[0] is the cut car
                        cutFromFront = false;
                        result.Guess = false;
                        break;

                    case ManagedWaypoint.UncoupleMode.BySpecificCar:
                        if (wp.UncouplingSearchResultCar == null)
                        {
                            result.Problem = true;
                            result.Note = "No car selected for cut";
                            return;
                        }
                        int idx = ordered.FindIndex(c => c.Id == wp.UncouplingSearchResultCar.id);
                        if (idx < 0)
                        {
                            result.Problem = true;
                            result.Note = $"{wp.UncouplingSearchResultCar.Ident} isn't in the train";
                            return;
                        }
                        int count = wp.ExcludeMatchingCarsFromCut ? idx : idx + 1;
                        selected = ordered.Take(count).ToList();
                        break;

                    case ManagedWaypoint.UncoupleMode.ByDestinationTrack:
                    case ManagedWaypoint.UncoupleMode.ByDestinationIndustry:
                    case ManagedWaypoint.UncoupleMode.ByDestinationArea:
                    case ManagedWaypoint.UncoupleMode.ByOpsPositionStatus:
                    case ManagedWaypoint.UncoupleMode.ByLoadStatus:
                        selected = MatchBlock(ordered, wp, isPostCouple: false);
                        if (!string.IsNullOrEmpty(wp.DeliveryTrackPositionId)
                            && !wp.ExcludeMatchingCarsFromCut
                            && !wp.TakeUncoupledCarsAsActiveCut
                            && (selected.Count == 0 || selected.Any(c => !c.IsCar)))
                        {
                            List<ForecastCar> reversed = Enumerable.Reverse(ordered).ToList();
                            List<ForecastCar> alt = MatchBlock(reversed, wp, isPostCouple: false);
                            if (alt.Count > 0 && alt.All(c => c.IsCar))
                            {
                                selected = alt;
                                cutFromFront = !cutFromFront;
                            }
                        }
                        break;
                }

                List<ForecastCar> leaving;
                if (wp.TakeUncoupledCarsAsActiveCut
                    && wp.UncouplingMode != ManagedWaypoint.UncoupleMode.AllExceptLocomotives
                    && wp.UncouplingMode != ManagedWaypoint.UncoupleMode.AllFrontCars
                    && wp.UncouplingMode != ManagedWaypoint.UncoupleMode.AllRearCars
                    && wp.UncouplingMode != ManagedWaypoint.UncoupleMode.KeepCount)
                {
                    HashSet<string> activeIds = [.. selected.Select(c => c.Id)];
                    leaving = Train.Where(c => !activeIds.Contains(c.Id)).ToList();
                }
                else
                {
                    leaving = selected;
                }

                if (leaving.Any(c => c.Id == _loco.id))
                {
                    if (!wp.TakeUncoupledCarsAsActiveCut)
                    {
                        result.Problem = true;
                        result.Note = "Cut starts at the locomotive end — switch Cut From to Furthest (or enable Make uncoupled cars active)";
                        return;
                    }
                    HashSet<string> leavingIds = [.. leaving.Select(c => c.Id)];
                    List<ForecastCar> otherSide = Train.Where(c => !leavingIds.Contains(c.Id)).ToList();
                    if (otherSide.Count == 0)
                    {
                        result.Problem = true;
                        result.Note = "Cut includes the entire train";
                        return;
                    }
                    leaving = otherSide;
                }

                if (leaving.Count == 0)
                {
                    result.Problem = true;
                    result.Note = "No matching cars to cut";
                    return;
                }

                if (leaving.Count >= Train.Count)
                {
                    result.Problem = true;
                    result.Note = "No locomotive would remain in the train";
                    return;
                }

                // Order leaving cars from the cut coupler outward so StandingGroup[0] is the inner cut car
                List<ForecastCar> leavingOrdered = cutFromFront
                    ? Enumerable.Reverse(leaving).ToList()
                    : leaving.ToList();
                List<CarSpot> leavingSpots = ExtractSpots(leavingOrdered, reverseSpots: cutFromFront);

                foreach (var car in leavingOrdered)
                {
                    result.Leaving.Add(car.Id);
                    RemoveFromTrain(car);
                }

                Stand(leavingOrdered, leavingSpots, cutFromFront);
                _lastLeftCarId = leavingOrdered[0].Id;
                _leftByWpId[wp.Id] = leavingOrdered[0].Id;
            }

            private void ApplyRunAround(ManagedWaypoint wp, ForecastResult result)
            {
                int locoIdx = Train.FindIndex(c => c.Id == _loco.id);
                if (locoIdx < 0) return;

                List<ForecastCar> ahead = Train.Take(locoIdx).ToList();
                List<ForecastCar> behind = Train.Skip(locoIdx + 1).ToList();

                bool cutFront = wp.RunAroundMode switch
                {
                    ManagedWaypoint.RunAroundSide.Front => true,
                    ManagedWaypoint.RunAroundSide.Rear => false,
                    _ => ahead.Count(c => c.IsCar) > behind.Count(c => c.IsCar)
                };

                List<ForecastCar> side = cutFront ? ahead : Enumerable.Reverse(behind).ToList();
                List<ForecastCar> leaving = [];
                foreach (var car in side)
                {
                    if (!car.IsCar) break;
                    leaving.Add(car);
                }

                if (leaving.Count == 0)
                {
                    result.Problem = true;
                    result.Note = side.Count > 0 ? "No cars to run around (a locomotive is at that end)" : "No cars on that side to run around";
                    return;
                }

                if (!cutFront) leaving.Reverse();
                List<CarSpot> carSpots = ExtractSpots(leaving, reverseSpots: false);
                foreach (var car in leaving)
                {
                    result.Leaving.Add(car.Id);
                    RemoveFromTrain(car);
                    _placed.Add(car.Id);
                }

                if (cutFront) Train.AddRange(leaving);
                else Train.InsertRange(0, leaving);

                // Approximate train spots by re-walking from the far car's spot if known
                _spots = null;
                if (carSpots != null && carSpots.Count > 0 && carSpots[0] != null)
                {
                    try
                    {
                        CarSpot farSpot = cutFront ? carSpots[0] : carSpots[carSpots.Count - 1];
                        if (farSpot != null)
                        {
                            _spots = Walk(farSpot.Head, Train);
                        }
                    }
                    catch { _spots = null; }
                }

                result.Note = $"Runs around {Cars(leaving.Count)} and couples to their far end";
            }

            private void RemoveFromTrain(ForecastCar car)
            {
                int idx = Train.IndexOf(car);
                if (idx < 0) return;
                Train.RemoveAt(idx);
                if (_spots != null && idx < _spots.Count)
                    _spots.RemoveAt(idx);
            }

            private List<CarSpot> ExtractSpots(List<ForecastCar> cars, bool reverseSpots)
            {
                if (_spots == null || _spots.Count != Train.Count) return null;
                var list = new List<CarSpot>(cars.Count);
                foreach (var car in cars)
                {
                    int idx = Train.IndexOf(car);
                    CarSpot spot = idx >= 0 && idx < _spots.Count ? _spots[idx] : null;
                    list.Add(reverseSpots ? spot?.Reversed() : spot);
                }
                return list;
            }

            private void Place(ManagedWaypoint wp)
            {
                List<CarSpot> previous = _spots;
                _spots = null;
                _hasMoved = true;

                if (_view == null || wp == null || !wp.TryResolveLocation(out Location mark) || !mark.IsValid)
                    return;

                try
                {
                    ResolvePoseForForecast(wp, mark, out _, out BodyToward bodyToward);
                    TrackSegment.End side = bodyToward != BodyToward.Unspecified
                        ? WaypointPose.ToSegmentEnd(bodyToward)
                        : GuessSide(mark, previous);

                    bool? explicitFront = ArrivingFront(wp);
                    bool frontArrives = explicitFront ?? FrontLeads(mark, previous);
                    Location start = WaypointPose.IntoBody(mark, side);

                    if (frontArrives)
                    {
                        _spots = Walk(start, Train);
                    }
                    else
                    {
                        List<CarSpot> revSpots = Walk(start, Enumerable.Reverse(Train).ToList());
                        revSpots.Reverse();
                        _spots = revSpots.Select(s => s?.Reversed()).ToList();
                    }
                }
                catch
                {
                    _spots = null;
                }
            }

            private TrackSegment.End GuessSide(Location mark, List<CarSpot> previous)
            {
                Vector3? center = Center(previous);
                if (!center.HasValue) return TrackSegment.End.B;
                TrackSegment.End best = TrackSegment.End.B;
                float bestDist = float.MaxValue;
                foreach (TrackSegment.End side in new[] { TrackSegment.End.A, TrackSegment.End.B })
                {
                    Location probe;
                    try
                    {
                        probe = _view.LocationByMoving(WaypointPose.IntoBody(mark, side), ProbeDistance, false, true);
                    }
                    catch { continue; }
                    float dist = Vector3.Distance(probe.GetPosition(), center.Value);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        best = side;
                    }
                }
                return best;
            }

            private static bool FrontLeads(Location mark, List<CarSpot> previous)
            {
                if (previous == null || previous.Count == 0 || previous[0] == null || previous[previous.Count - 1] == null)
                    return true;
                Vector3 target = mark.GetPosition();
                List<Location> frontPath = previous[0].Path;
                List<Location> rearPath = previous[previous.Count - 1].Path;
                return Vector3.Distance(frontPath[0].GetPosition(), target) <= Vector3.Distance(rearPath[rearPath.Count - 1].GetPosition(), target);
            }

            private static Vector3? Center(List<CarSpot> spots)
            {
                List<CarSpot> known = spots?.Where(s => s != null && s.Path.Count > 0).ToList();
                if (known == null || known.Count == 0) return null;
                List<Location> mid = known[known.Count / 2].Path;
                return mid[mid.Count / 2].GetPosition();
            }

            private List<CarSpot> CoupledSpots(List<CarSpot> keptSpots, bool front)
            {
                if (_view == null || keptSpots == null || keptSpots.Count == 0 || keptSpots[0] == null)
                    return null;
                Location start = _view.LocationByMoving(keptSpots[0].Head.Flipped(), CouplerGap, false, true);
                List<ForecastCar> order = front ? Train.ToList() : Enumerable.Reverse(Train).ToList();
                List<CarSpot> own = Walk(start, order);
                if (!front)
                {
                    own.Reverse();
                    own = own.Select(s => s?.Reversed()).ToList();
                }
                List<CarSpot> coupled = front
                    ? Enumerable.Reverse(keptSpots).Select(s => s?.Reversed()).ToList()
                    : keptSpots;
                return front ? coupled.Concat(own).ToList() : own.Concat(coupled).ToList();
            }

            private List<CarSpot> RealSpots()
            {
                if (_view == null || Train.Count == 0 || Train[0].Car == null) return null;
                Car front = Train[0].Car;
                Car.End outer = Car.End.F;
                if (Train.Count > 1 && Train[1].Car != null)
                {
                    Vector3 next = Train[1].Car.LocationF.GetPosition();
                    Vector3 markF = PosedWaypoint.CouplerMark(_view, front, Car.End.F).GetPosition();
                    Vector3 markR = PosedWaypoint.CouplerMark(_view, front, Car.End.R).GetPosition();
                    outer = Vector3.Distance(markF, next) >= Vector3.Distance(markR, next) ? Car.End.F : Car.End.R;
                }
                return Walk(IntoCar(front, outer), Train);
            }

            private Location IntoCar(Car car, Car.End end)
            {
                Location mark = PosedWaypoint.CouplerMark(_view, car, end);
                return _view.LocationByMoving(mark.Flipped(), CouplerOverhang, false, true);
            }

            private List<CarSpot> Walk(Location start, IList<ForecastCar> cars)
            {
                List<float> lengths = cars.Select(c => c.Car != null ? c.Car.carLength : UnknownLength).ToList();
                float total = lengths.Sum() + CouplerGap * Mathf.Max(0, lengths.Count - 1);
                var spans = new List<WalkSegment>();
                TrackPlacement.Walk(_view, start, total, null, spans);
                var spots = new List<CarSpot>(cars.Count);
                float at = 0f;
                foreach (float len in lengths)
                {
                    spots.Add(Fill(spans, at, at + len));
                    at += len + CouplerGap;
                }
                return spots;
            }

            private static CarSpot Fill(List<WalkSegment> spans, float from, float to)
            {
                var points = new List<Location>();
                for (float d = from; ; d += SampleStep)
                {
                    float clamped = Mathf.Min(d, to);
                    if (!TryAt(spans, clamped, out Location loc)) break;
                    points.Add(loc);
                    if (clamped >= to) break;
                }
                return points.Count >= 2 ? new CarSpot(points) : null;
            }

            private static bool TryAt(List<WalkSegment> spans, float distance, out Location location)
            {
                foreach (WalkSegment span in spans)
                {
                    if (distance < span.EntryDistance - 0.001f || distance > span.ExitDistance + 0.001f) continue;
                    location = span.EntryLocation.Moving(distance - span.EntryDistance);
                    return true;
                }
                location = default;
                return false;
            }

            private List<ForecastCar> MatchBlock(List<ForecastCar> ordered, ManagedWaypoint wp, bool isPostCouple)
            {
                bool exclude = wp.ExcludeMatchingCarsFromCut;
                if (isPostCouple && !wp.CountUncoupledFromNearestToWaypoint)
                    exclude = !exclude;

                Func<ForecastCar, bool> predicate = BuildPredicate(wp);
                if (predicate == null) return [];

                List<ForecastCar> cut = [];
                bool foundBlock = false;
                foreach (var fc in ordered)
                {
                    bool matches = predicate(fc);
                    if (matches)
                    {
                        foundBlock = true;
                        if (!exclude) cut.Add(fc);
                    }
                    else
                    {
                        if (foundBlock) break;
                        cut.Add(fc);
                    }
                }
                return foundBlock ? cut : [];
            }

            private static Func<ForecastCar, bool> BuildPredicate(ManagedWaypoint wp)
            {
                OpsController ops = OpsController.Shared;
                if (ops == null) return null;

                if (wp.WillUncoupleByNoDestination)
                    return fc => fc.Car != null && !ops.TryGetDestinationInfo(fc.Car, out _, out _, out _, out _);

                if (wp.WillUncoupleByDestinationTrack)
                {
                    if (string.IsNullOrEmpty(wp.UncoupleDestinationId)) return null;
                    string targetName = ops.AllIndustryComponents.FirstOrDefault(c => c.Identifier == wp.UncoupleDestinationId)?.DisplayName;
                    return fc =>
                    {
                        if (fc.Car == null || !fc.Car.Waybill.HasValue) return false;
                        OpsCarPosition dest = fc.Car.Waybill.Value.Destination;
                        return dest.Identifier == wp.UncoupleDestinationId
                            || (!string.IsNullOrEmpty(targetName) && dest.DisplayName == targetName);
                    };
                }

                if (wp.WillUncoupleByDestinationIndustry)
                {
                    if (string.IsNullOrEmpty(wp.UncoupleDestinationId)) return null;
                    return fc =>
                    {
                        if (fc.Car == null || !fc.Car.Waybill.HasValue) return false;
                        string destId = fc.Car.Waybill.Value.Destination.Identifier;
                        IndustryComponent comp = ops.AllIndustryComponents.FirstOrDefault(c => c != null && c.Identifier == destId);
                        return comp?.Industry?.identifier == wp.UncoupleDestinationId;
                    };
                }

                if (wp.WillUncoupleByDestinationArea)
                {
                    if (string.IsNullOrEmpty(wp.UncoupleDestinationId)) return null;
                    return fc =>
                    {
                        if (fc.Car == null || !fc.Car.Waybill.HasValue) return false;
                        Area area = ops.AreaForCarPosition(fc.Car.Waybill.Value.Destination);
                        return area?.identifier == wp.UncoupleDestinationId;
                    };
                }

                if (wp.WillUncoupleByOpsPositionStatus)
                {
                    return fc =>
                    {
                        if (fc.Car == null) return false;
                        bool hasDest = ops.TryGetDestinationInfo(fc.Car, out _, out bool isAtDest, out _, out _);
                        return wp.MatchOpsPositionStatus switch
                        {
                            ManagedWaypoint.OpsPositionStatus.None => !hasDest,
                            ManagedWaypoint.OpsPositionStatus.Spotted => hasDest && isAtDest,
                            _ => hasDest && !isAtDest
                        };
                    };
                }

                if (wp.WillUncoupleByLoadStatus)
                {
                    return fc =>
                    {
                        if (fc.Car == null) return false;
                        if (wp.MatchLoadStatus == ManagedWaypoint.LoadStatusFilter.WaybillCompleted)
                            return fc.Car.Waybill.HasValue && fc.Car.Waybill.Value.Completed;

                        bool isLoaded = false;
                        var slots = fc.Car.Definition?.LoadSlots;
                        if (slots != null)
                        {
                            for (int i = 0; i < slots.Count; i++)
                            {
                                var info = fc.Car.GetLoadInfo(i);
                                if (info.HasValue && info.Value.Quantity > 0.01f)
                                {
                                    isLoaded = true;
                                    break;
                                }
                            }
                        }
                        return wp.MatchLoadStatus == ManagedWaypoint.LoadStatusFilter.Loaded ? isLoaded : !isLoaded;
                    };
                }

                return null;
            }

            private void ResolvePoseForForecast(ManagedWaypoint wp, Location mark, out WaypointEnd arrivingEnd, out BodyToward bodyToward)
            {
                arrivingEnd = wp.ArrivingEnd;
                bodyToward = wp.BodyToward;
                if (wp.PoseIndex >= 0 && wp.PoseIndex < WaypointPoseCycle.Options.Length && _view != null && mark.IsValid)
                {
                    var poseOption = WaypointPoseCycle.Options[wp.PoseIndex];
                    var nearSide = WaypointPoseCycle.NearSideOf(_view, mark, _loco, out _);
                    (arrivingEnd, bodyToward) = poseOption.ToOrderFields(_loco, nearSide);
                }
                else if (wp.LocomotiveFrontEnd.HasValue && arrivingEnd != WaypointEnd.Nearest)
                {
                    ConsistEnd currentFront = PosedWaypoint.FrontEnd(_loco);
                    if (currentFront != wp.LocomotiveFrontEnd.Value)
                    {
                        arrivingEnd = PosedWaypoint.Flipped(arrivingEnd);
                    }
                }
            }

            private bool? ArrivingFront(ManagedWaypoint wp)
            {
                Location mark = Location.Invalid;
                if (wp != null) wp.TryResolveLocation(out mark);
                ResolvePoseForForecast(wp, mark, out WaypointEnd arrivingEnd, out _);
                if (arrivingEnd == WaypointEnd.Nearest) return null;
                bool arrivesAtB = arrivingEnd == WaypointEnd.B;
                return arrivesAtB == FrontAtB;
            }

            private bool CutFromFront(ManagedWaypoint wp, bool isFirst, out bool guessed)
            {
                guessed = false;
                if (wp.ExecuteInPlace)
                    return wp.CountUncoupledFromNearestToWaypoint;
                bool? explicitFront = ArrivingFront(wp);
                if (explicitFront.HasValue)
                    return wp.CountUncoupledFromNearestToWaypoint ? explicitFront.Value : !explicitFront.Value;

                if (_spots != null && _spots.Count == Train.Count && _spots.Count > 1 && _spots[0] != null && _spots[_spots.Count - 1] != null
                    && wp.TryResolveLocation(out Location wpLoc) && wpLoc.IsValid)
                {
                    Vector3 target = wpLoc.GetPosition();
                    Vector3 frontPos = _spots[0].Head.GetPosition();
                    List<Location> rearPath = _spots[_spots.Count - 1].Path;
                    Vector3 rearPos = rearPath[rearPath.Count - 1].GetPosition();
                    bool frontCloser = Vector3.Distance(frontPos, target) <= Vector3.Distance(rearPos, target);
                    return wp.CountUncoupledFromNearestToWaypoint ? frontCloser : !frontCloser;
                }

                if (isFirst && !_hasMoved && wp.TryResolveLocation(out Location loc0) && Train.Count > 1)
                {
                    Car first = Train[0].Car;
                    Car last = Train[Train.Count - 1].Car;
                    if (first != null && last != null)
                    {
                        Vector3 target = loc0.GetPosition();
                        bool frontCloser = Vector3.Distance(first.LocationF.GetPosition(), target) <= Vector3.Distance(last.LocationF.GetPosition(), target);
                        return wp.CountUncoupledFromNearestToWaypoint ? frontCloser : !frontCloser;
                    }
                }

                int locoIdx = Train.FindIndex(c => c.Id == _loco.id);
                if (locoIdx >= 0)
                {
                    int aheadCars = Train.Take(locoIdx).Count(c => c.IsCar);
                    int behindCars = Train.Skip(locoIdx + 1).Count(c => c.IsCar);
                    if (aheadCars == 0 && behindCars > 0)
                    {
                        guessed = true;
                        return false;
                    }
                    if (behindCars == 0 && aheadCars > 0)
                    {
                        guessed = true;
                        return true;
                    }
                }

                guessed = true;
                return wp.CountUncoupledFromNearestToWaypoint;
            }

            private bool NearerFront(ForecastCar target)
            {
                if (target.Car == null || Train.Count < 2) return false;
                Vector3 pos = target.Car.LocationF.GetPosition();
                if (_spots != null && _spots.Count > 0 && _spots[0] != null && _spots[_spots.Count - 1] != null)
                {
                    List<Location> rearPath = _spots[_spots.Count - 1].Path;
                    return Vector3.Distance(pos, _spots[0].Head.GetPosition()) < Vector3.Distance(pos, rearPath[rearPath.Count - 1].GetPosition());
                }
                Car first = Train.FirstOrDefault(c => c.Car != null)?.Car;
                Car last = Train.LastOrDefault(c => c.Car != null)?.Car;
                if (first == null || last == null || first == last) return false;
                return Vector3.Distance(pos, first.LocationF.GetPosition()) < Vector3.Distance(pos, last.LocationF.GetPosition());
            }

            private Car.End NearerEnd(Car target)
            {
                Vector3? center = Center(_spots);
                if (!center.HasValue || _view == null) return Car.End.F;
                Vector3 front = PosedWaypoint.CouplerMark(_view, target, Car.End.F).GetPosition();
                Vector3 rear = PosedWaypoint.CouplerMark(_view, target, Car.End.R).GetPosition();
                return Vector3.Distance(front, center.Value) <= Vector3.Distance(rear, center.Value) ? Car.End.F : Car.End.R;
            }

            private void Stand(List<ForecastCar> cars, List<CarSpot> spots, bool cutFromFront)
            {
                var group = new StandingGroup(cars, spots, cutFromFront);
                foreach (var car in cars)
                {
                    _standing[car.Id] = group;
                    _placed.Add(car.Id);
                }
            }

            private bool TryTake(string targetId, Car.End? coupleEnd, ManagedWaypoint.ReconnectCutEnd cutEndPref, out List<ForecastCar> outward, out List<CarSpot> spots, out bool? cutFront)
            {
                outward = null;
                spots = null;
                cutFront = null;

                if (_standing.TryGetValue(targetId, out StandingGroup group))
                {
                    int idx = group.Cars.FindIndex(c => c.Id == targetId);
                    List<ForecastCar> cars = group.Cars;
                    bool fromOuter = cutEndPref == ManagedWaypoint.ReconnectCutEnd.OppositeEnd
                        || (cutEndPref == ManagedWaypoint.ReconnectCutEnd.Auto && idx > 0 && idx == cars.Count - 1);
                    outward = fromOuter ? Enumerable.Reverse(cars).ToList() : cars.Skip(idx).ToList();
                    if (group.Spots != null)
                    {
                        spots = fromOuter
                            ? Enumerable.Reverse(group.Spots).Select(s => s?.Reversed()).ToList()
                            : group.Spots.Skip(idx).ToList();
                    }
                    foreach (var c in cars) _standing.Remove(c.Id);
                    if (!fromOuter && idx > 0) Stand(cars.Take(idx).ToList(), group.Spots?.Take(idx).ToList(), group.CutFromFront);
                    cutFront = cutEndPref == ManagedWaypoint.ReconnectCutEnd.OppositeEnd ? !group.CutFromFront : group.CutFromFront;
                    return true;
                }

                if (TrainController.Shared == null || !TrainController.Shared.TryGetCarForId(targetId, out Car target) || target == null || target.IsInBardo)
                    return false;

                List<Car> real = target.EnumerateCoupled(Car.LogicalEnd.A).Where(c => !_placed.Contains(c.id)).ToList();
                int at = real.IndexOf(target);
                if (at < 0) return false;

                List<Car> ordered;
                Car.End end;
                if (cutEndPref == ManagedWaypoint.ReconnectCutEnd.OppositeEnd && real.Count > 1)
                {
                    bool targetNearA = at <= real.Count / 2;
                    Car farTarget = targetNearA ? real[real.Count - 1] : real[0];
                    end = farTarget.LogicalToEnd(targetNearA ? Car.LogicalEnd.B : Car.LogicalEnd.A);
                    ordered = targetNearA ? Enumerable.Reverse(real).ToList() : real;
                    target = farTarget;
                }
                else if (coupleEnd.HasValue && at > 0 && at < real.Count - 1)
                {
                    end = coupleEnd.Value;
                    ordered = target.EndToLogical(end) == Car.LogicalEnd.B
                        ? Enumerable.Reverse(real.Take(at + 1)).ToList()
                        : real.Skip(at).ToList();
                }
                else if (real.Count == 1)
                {
                    if (coupleEnd.HasValue)
                    {
                        end = coupleEnd.Value;
                    }
                    else
                    {
                        Car.End nearer = NearerEnd(target);
                        end = cutEndPref == ManagedWaypoint.ReconnectCutEnd.OppositeEnd
                            ? (nearer == Car.End.F ? Car.End.R : Car.End.F)
                            : nearer;
                    }
                    ordered = real;
                }
                else if (at == 0)
                {
                    end = target.LogicalToEnd(Car.LogicalEnd.A);
                    ordered = real;
                }
                else if (at == real.Count - 1)
                {
                    end = target.LogicalToEnd(Car.LogicalEnd.B);
                    ordered = Enumerable.Reverse(real).ToList();
                }
                else
                {
                    end = target.LogicalToEnd(Car.LogicalEnd.A);
                    ordered = real.Skip(at).ToList();
                }

                outward = ordered.Select(ForecastCar.Of).ToList();
                try
                {
                    if (_view != null)
                        spots = Walk(IntoCar(target, end), outward);
                }
                catch { spots = null; }
                return true;
            }

            private static string CarName(string carId)
            {
                if (TrainController.Shared != null && TrainController.Shared.TryGetCarForId(carId, out Car car) && car != null)
                    return car.DisplayName;
                return carId;
            }

            private static string Cars(int count) => count == 1 ? "1 car" : $"{count} cars";
        }
    }
}
