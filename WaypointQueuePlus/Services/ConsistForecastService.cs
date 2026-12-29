using Model;
using Model.AI;
using Model.Ops;
using System;
using System.Collections.Generic;
using System.Linq;
using Track;
using UnityEngine;
using WaypointQueue.Model;
using WaypointQueue.State;

namespace WaypointQueue.Services
{
    /// <summary>
    /// Simulates a locomotive's queued waypoints forward from its current consist to produce
    /// per-waypoint Before -> After consist strips and the projected future consist for the
    /// Auto Engineer waypoint picker.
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

        private sealed class StandingGroup(List<ForecastCar> cars, bool cutFromFront)
        {
            public List<ForecastCar> Cars { get; } = cars;
            public bool CutFromFront { get; } = cutFromFront;
        }

        private sealed class Simulation
        {
            private readonly BaseLocomotive _loco;
            private readonly Dictionary<string, StandingGroup> _standing = [];
            private readonly HashSet<string> _placed = [];
            private readonly Dictionary<string, string> _leftByWpId = [];
            private string _lastLeftCarId;
            private int _unknownCounter;
            private bool _hasMoved;

            public List<ForecastCar> Train { get; }
            public bool FrontAtB { get; }

            public Simulation(BaseLocomotive locomotive)
            {
                _loco = locomotive;
                FrontAtB = locomotive.EndToLogical(Car.End.F) == Car.LogicalEnd.B;
                List<Car> coupled = [.. locomotive.EnumerateCoupled(Car.LogicalEnd.A)];
                if (FrontAtB) coupled.Reverse();
                Train = coupled.Select(ForecastCar.Of).ToList();
                foreach (var c in Train) _placed.Add(c.Id);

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

            public ForecastResult Apply(ManagedWaypoint wp, bool isFirst)
            {
                if (wp.IsTurntableOrder)
                {
                    _hasMoved = true;
                    return null;
                }

                bool changesConsist = wp.HasAnyCouplingOrders
                    || wp.HasAnyUncouplingOrders
                    || wp.RunAroundMode != ManagedWaypoint.RunAroundSide.None;

                if (!changesConsist)
                {
                    _hasMoved = true;
                    return null;
                }

                var result = new ForecastResult { Before = Train.ToList() };

                if (wp.HasAnyCouplingOrders)
                {
                    ApplyCoupling(wp, result);
                }
                else if (wp.HasAnyUncouplingOrders)
                {
                    ApplyUncoupling(wp, result, isFirst);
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
                        return;
                    }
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
                    bool attachFront = ArrivingFront(wp) ?? false;
                    if (attachFront) Train.InsertRange(0, unknowns);
                    else Train.AddRange(unknowns);
                    return;
                }

                if (string.IsNullOrEmpty(targetId))
                    return;

                if (Train.Any(c => c.Id == targetId))
                {
                    result.Note = $"{CarName(targetId)} is already in the train";
                    return;
                }

                if (!TryTake(targetId, coupleEnd, out List<ForecastCar> outward, out bool? cutFront))
                {
                    result.Problem = true;
                    result.Note = isBackRef ? "The cut cars are no longer available" : $"Can't find {CarName(targetId)}";
                    return;
                }

                bool? explicitFront = ArrivingFront(wp);
                if (!explicitFront.HasValue) result.Guess = true;
                bool attachAtFront = explicitFront ?? cutFront ?? NearerFront(outward[0]);

                if (wp.WillPostCoupleCutPickup && wp.UncouplingMode != ManagedWaypoint.UncoupleMode.None)
                {
                    ApplyPostCouplePickup(wp, outward, attachAtFront, result);
                }
                else if (wp.WillPostCoupleCutDropoff && wp.UncouplingMode != ManagedWaypoint.UncoupleMode.None)
                {
                    AttachAll(outward, attachAtFront, result);
                    ApplyPostCoupleDropoff(wp, outward, attachAtFront, result);
                }
                else
                {
                    AttachAll(outward, attachAtFront, result);
                }
            }

            private void AttachAll(List<ForecastCar> outward, bool front, ForecastResult result)
            {
                foreach (var car in outward)
                {
                    result.Added.Add(car.Id);
                    _standing.Remove(car.Id);
                    _placed.Add(car.Id);
                }
                if (front) Train.InsertRange(0, Enumerable.Reverse(outward));
                else Train.AddRange(outward);
            }

            private void ApplyPostCouplePickup(ManagedWaypoint wp, List<ForecastCar> outward, bool front, ForecastResult result)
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
                        // Keep from the coupled car outward through the last matched car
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
                List<ForecastCar> left = outward.Skip(keepCount).ToList();

                foreach (var car in kept)
                {
                    result.Added.Add(car.Id);
                    _standing.Remove(car.Id);
                    _placed.Add(car.Id);
                }
                if (front) Train.InsertRange(0, Enumerable.Reverse(kept));
                else Train.AddRange(kept);

                if (left.Count > 0)
                {
                    Stand(left, front);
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
                else if (wp.WillUncoupleAllExceptLocomotives)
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
                foreach (var c in coupledGroup) result.Added.Remove(c.Id);
                foreach (var c in dropOwn) result.Leaving.Add(c.Id);
                foreach (var c in leavingAll) Train.Remove(c);

                Stand(leavingAll, front);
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

                    case ManagedWaypoint.UncoupleMode.AllExceptLocomotives:
                        selected = Train.Where(c => c.IsCar).ToList();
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
                        break;
                }

                // Respect "Make uncoupled cars active" (inverts which side stays with the loco)
                List<ForecastCar> leaving;
                if (wp.TakeUncoupledCarsAsActiveCut && wp.UncouplingMode != ManagedWaypoint.UncoupleMode.AllExceptLocomotives)
                {
                    HashSet<string> activeIds = [.. selected.Select(c => c.Id)];
                    leaving = Train.Where(c => !activeIds.Contains(c.Id)).ToList();
                }
                else
                {
                    leaving = selected;
                }

                // Ensure the locomotive stays in the active train
                if (leaving.Any(c => c.Id == _loco.id))
                {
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

                foreach (var car in leaving)
                {
                    result.Leaving.Add(car.Id);
                    Train.Remove(car);
                }

                Stand(leaving, cutFromFront);
                _lastLeftCarId = leaving[0].Id;
                _leftByWpId[wp.Id] = leaving[0].Id;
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
                foreach (var car in leaving)
                {
                    result.Leaving.Add(car.Id);
                    Train.Remove(car);
                    _placed.Add(car.Id);
                }

                if (cutFront) Train.AddRange(leaving);
                else Train.InsertRange(0, leaving);

                result.Note = $"Runs around {Cars(leaving.Count)} and couples to their far end";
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
                {
                    return fc => fc.Car != null && !ops.TryGetDestinationInfo(fc.Car, out _, out _, out _, out _);
                }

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

            private bool? ArrivingFront(ManagedWaypoint wp)
            {
                if (wp.ArrivingEnd == WaypointEnd.Nearest) return null;
                bool arrivesAtB = wp.ArrivingEnd == WaypointEnd.B;
                return arrivesAtB == FrontAtB;
            }

            private bool CutFromFront(ManagedWaypoint wp, bool isFirst, out bool guessed)
            {
                guessed = false;
                bool? explicitFront = ArrivingFront(wp);
                if (explicitFront.HasValue)
                {
                    return wp.CountUncoupledFromNearestToWaypoint ? explicitFront.Value : !explicitFront.Value;
                }

                if (isFirst && !_hasMoved && wp.TryResolveLocation(out Location wpLoc) && Train.Count > 1)
                {
                    Car first = Train[0].Car;
                    Car last = Train[Train.Count - 1].Car;
                    if (first != null && last != null)
                    {
                        Vector3 target = wpLoc.GetPosition();
                        bool frontCloser = Vector3.Distance(first.LocationF.GetPosition(), target) <= Vector3.Distance(last.LocationF.GetPosition(), target);
                        return wp.CountUncoupledFromNearestToWaypoint ? frontCloser : !frontCloser;
                    }
                }

                // Default heuristic: locomotive leads, so cars behind it are furthest from the waypoint unless reversed
                int locoIdx = Train.FindIndex(c => c.Id == _loco.id);
                if (locoIdx >= 0)
                {
                    int aheadCars = Train.Take(locoIdx).Count(c => c.IsCar);
                    int behindCars = Train.Skip(locoIdx + 1).Count(c => c.IsCar);
                    if (aheadCars == 0 && behindCars > 0)
                    {
                        guessed = true;
                        return !wp.CountUncoupledFromNearestToWaypoint ? false : false;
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
                Car first = Train.FirstOrDefault(c => c.Car != null)?.Car;
                Car last = Train.LastOrDefault(c => c.Car != null)?.Car;
                if (first == null || last == null || first == last) return false;
                Vector3 pos = target.Car.LocationF.GetPosition();
                return Vector3.Distance(pos, first.LocationF.GetPosition()) < Vector3.Distance(pos, last.LocationF.GetPosition());
            }

            private void Stand(List<ForecastCar> cars, bool cutFromFront)
            {
                var group = new StandingGroup(cars, cutFromFront);
                foreach (var car in cars)
                {
                    _standing[car.Id] = group;
                    _placed.Add(car.Id);
                }
            }

            private bool TryTake(string targetId, Car.End? coupleEnd, out List<ForecastCar> outward, out bool? cutFront)
            {
                outward = null;
                cutFront = null;

                if (_standing.TryGetValue(targetId, out StandingGroup group))
                {
                    int idx = group.Cars.FindIndex(c => c.Id == targetId);
                    List<ForecastCar> cars = group.Cars;
                    bool fromOuter = idx > 0 && idx == cars.Count - 1;
                    outward = fromOuter ? Enumerable.Reverse(cars).ToList() : cars.Skip(idx).ToList();
                    foreach (var c in cars) _standing.Remove(c.Id);
                    if (!fromOuter && idx > 0) Stand(cars.Take(idx).ToList(), group.CutFromFront);
                    cutFront = group.CutFromFront;
                    return true;
                }

                if (TrainController.Shared == null || !TrainController.Shared.TryGetCarForId(targetId, out Car target) || target == null || target.IsInBardo)
                    return false;

                List<Car> real = target.EnumerateCoupled(Car.LogicalEnd.A).Where(c => !_placed.Contains(c.id)).ToList();
                int at = real.IndexOf(target);
                if (at < 0) return false;

                List<Car> ordered;
                if (coupleEnd.HasValue && at > 0 && at < real.Count - 1)
                {
                    ordered = target.EndToLogical(coupleEnd.Value) == Car.LogicalEnd.B
                        ? Enumerable.Reverse(real.Take(at + 1)).ToList()
                        : real.Skip(at).ToList();
                }
                else if (at == real.Count - 1 && real.Count > 1)
                {
                    ordered = Enumerable.Reverse(real).ToList();
                }
                else
                {
                    ordered = real.Skip(at).ToList();
                }

                outward = ordered.Select(ForecastCar.Of).ToList();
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
