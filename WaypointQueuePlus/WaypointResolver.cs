using Game;
using Game.Messages;
using Game.Notices;
using Game.State;
using Model;
using Model.AI;
using Model.Ops.Timetable;
using System;
using System.Collections.Generic;
using System.Linq;
using Track;
using UI.Common;
using UI.EngineControls;
using UnityEngine;
using WaypointQueue.Model;
using WaypointQueue.Services;
using WaypointQueue.UI;
using WaypointQueue.Wrappers;

namespace WaypointQueue
{
    internal class WaypointResolver(UncouplingService uncouplingService, RefuelService refuelService, CouplingService couplingService, ICarService carService, AutoEngineerService autoEngineerService, IOpsControllerWrapper opsControllerWrapper)
    {
        public static readonly string NoDestinationString = "No destination";
        public static readonly string RemoveTrainSymbolString = "remove-train-symbol";

        private readonly Dictionary<string, float> _timeSpentWaitingBeforeCutLookup = [];

        private readonly Dictionary<string, float> _timeSpentWaitingForRefuel = [];

        private readonly Dictionary<string, HashSet<string>> _locoIdsWithTroubleRefuelingByWaypointLocoId = [];

        private readonly Dictionary<string, int> _refuelRetryAttemptsByLocoId = [];

        // Tracks whether the target Conductor train has come close enough before clearing for WaitType.ConductorTrainPass
        private readonly Dictionary<string, (string seenLocoId, float minDist)> _conductorPassStateByWpId = [];
        private readonly Dictionary<string, TrainPassTracker> _trainPassStateByWpId = [];
        private readonly Dictionary<string, float> _lastPsiLabelUpdateByWpId = [];
        private readonly Dictionary<string, (float lastValue, double lastProgressGameSec)> _loadWaitStateByWpId = [];
        private readonly Dictionary<string, (float lastCondSum, double lastProgressGameSec)> _repairWaitStateByWpId = [];
        private readonly Dictionary<string, float> _mowWaitStartedAtByWpId = [];
        private readonly Dictionary<string, float> _lastWaitLabelUpdateByWpId = [];
        private readonly Dictionary<string, TurntableRunner> _turntableRunnersByWpId = [];
        private readonly Dictionary<string, (string lastSig, double lastChangeGameSec, double leaveAtGameSec, bool hasLeaveAt)> _coachesWaitStateByWpId = [];

        private sealed class TrainPassTracker
        {
            public string PassingLocoId;
            public float MinNearestCarDist = float.MaxValue;
            public readonly Dictionary<string, float> PrevDistByLocoId = [];
        }

        private const double CoachesIdleGameSeconds = 60 * 60;
        private const float LoadProgressEpsilon = 0.001f;
        private const float MowSettleRealSeconds = 2.5f;
        private const float TrainPassApproachMeters = 1500f;
        private const float TrainPassProximityMeters = 180f;
        private const float TrainPassClearDeltaMeters = 120f;
        private const float TrainPassMovingSpeedMps = 0.5f;

        public void ClearRuntimeState()
        {
            _timeSpentWaitingBeforeCutLookup.Clear();
            _timeSpentWaitingForRefuel.Clear();
            _locoIdsWithTroubleRefuelingByWaypointLocoId.Clear();
            _refuelRetryAttemptsByLocoId.Clear();
            _conductorPassStateByWpId.Clear();
            _trainPassStateByWpId.Clear();
            _lastPsiLabelUpdateByWpId.Clear();
            _loadWaitStateByWpId.Clear();
            _repairWaitStateByWpId.Clear();
            _mowWaitStartedAtByWpId.Clear();
            _lastWaitLabelUpdateByWpId.Clear();
            _turntableRunnersByWpId.Clear();
            _coachesWaitStateByWpId.Clear();
        }

        private readonly int _refuelTimeoutSeconds = 15;

        private readonly int _maxRefuelRetryAttempts = 3;

        private readonly string _refuelNoticeKey = "wpq-refuel";

        public bool HandleUnresolvedWaypoint(ManagedWaypoint wp, AutoEngineerOrdersHelper ordersHelper, float tickIntervalSeconds)
        {
            if (wp.Errors.Any())
            {
                return false;
            }

            try
            {
                return TryHandleUnresolvedWaypoint(wp, ordersHelper, tickIntervalSeconds);
            }
            catch (UncouplingException e)
            {
                HandleProcessingError("Uncoupling", e, wp);
                return false;
            }
            catch (CouplingException e)
            {
                HandleProcessingError("Coupling", e, wp);
                return false;
            }
            catch (RefuelException e)
            {
                HandleProcessingError("Refueling", e, wp);
                return false;
            }
            catch (Exception e)
            {
                HandleProcessingError("Waypoint", e, wp);
                return false;
            }
        }

        private void HandleProcessingError(string orderType, Exception exception, ManagedWaypoint wp)
        {
            ModLocator.Loader.LogError($"Exception while processing waypoint: {exception}");
            ModLocator.Loader.Log($"Waypoint configuration:\n{wp}");
            wp.Errors.Add(new WaypointError(errorType: orderType, message: exception.Message));
            wp.StatusLabel = "Paused due to error";
            WaypointQueueController.Shared.UpdateWaypoint(wp);
            ErrorModalController.Shared.ShowProcessingErrorModal(exception.Message, orderType, wp);
        }

        /**
         * Returns false when the waypoint is not yet resolved (i.e. needs to continue)
         */
        private bool TryHandleUnresolvedWaypoint(ManagedWaypoint wp, AutoEngineerOrdersHelper ordersHelper, float tickIntervalSeconds)
        {
            if (wp.WaitingWasSkipped)
            {
                return true;
            }

            if (wp.IsTurntableOrder && !wp.HasCompletedTurntable)
            {
                if (!TryResolveTurntableOrder(wp))
                {
                    return false;
                }
            }

            if (wp.CurrentlyRunningAround && !wp.HasCompletedRunAround)
            {
                if (!TryContinueRunAround(wp, ordersHelper))
                {
                    return false;
                }

                // Run-around just finished: pre-run-around steps (arrival, coupling, fueling, cutting)
                // already ran before TryStartRunAround, so jump straight to post-run-around actions.
                ApplyTimetableSymbolIfRequested(wp);
                ApplyMowActionIfRequested(wp);
                if (wp.WillChangeMaxSpeed)
                {
                    ResolveChangeMaxSpeed(wp);
                }
                if (wp.StopAtWaypoint && TryBeginWaiting(wp))
                {
                    return false;
                }
                return true;
            }

            ApplyTimetableSymbolIfRequested(wp);

            // ModLocator.Loader.LogDebug($"Trying to handle unresolved waypoint for {wp.Locomotive.Ident}:\n {wp.ToString()}");
            if (!wp.StopAtWaypoint)
            {
                if (wp.MoveTrainPastWaypoint && !wp.HasMovedPastWaypoint)
                {
                    if (OrderClearBeyondWaypoint(wp, ordersHelper))
                    {
                        return false;
                    }
                    else
                    {
                        ModLocator.Loader.LogError($"Failed to move {wp.Locomotive.Ident} past the waypoint");
                    }
                }

                // TODO: refactor TryHandleUnresolvedWaypoint to
                // avoid handling orders like this when not stopping at a waypoint

                // Try to begin nearby coupling
                if (wp.WillSeekNearestCoupling && !wp.CurrentlyCouplingNearby)
                {
                    if (couplingService.FindNearbyCoupling(wp, ordersHelper))
                    {
                        return false;
                    }
                    else
                    {
                        wp.CouplingSearchMode = ManagedWaypoint.CoupleSearchMode.None;
                        WaypointQueueController.Shared.UpdateWaypoint(wp);
                        ModLocator.Loader.LogError($"{wp.Locomotive.Ident} cannot find a nearby car to couple.");
                    }
                }

                // Try coupling to target
                if (wp.WillSeekSpecificCarCoupling && !wp.CurrentlyCouplingSpecificCar)
                {
                    if (couplingService.FindSpecificCouplingTarget(wp, ordersHelper))
                    {
                        return false;
                    }
                    else
                    {
                        wp.CouplingSearchMode = ManagedWaypoint.CoupleSearchMode.None;
                    }
                }

                if (wp.HasAnyUncouplingOrders)
                {
                    ResolveUncouplingOrders(wp);
                }
                ApplyMowActionIfRequested(wp);
                if (wp.WillChangeMaxSpeed)
                {
                    ResolveChangeMaxSpeed(wp);
                }
                return true;
            }

            // Check if done waiting
            if (wp.CurrentlyWaiting)
            {
                // We don't want to start waiting until after we resolve the current waypoint orders,
                // but we also don't want that resolving logic to run again after we are finished waiting
                return TryEndWaiting(wp);
            }

            if (wp.MoveTrainPastWaypoint && !wp.HasMovedPastWaypoint)
            {
                if (OrderClearBeyondWaypoint(wp, ordersHelper))
                {
                    return false;
                }
                else
                {
                    ModLocator.Loader.LogError($"Failed to move {wp.Locomotive.Ident} past the waypoint");
                }
            }

            // Try to begin nearby coupling
            if (wp.WillSeekNearestCoupling && !wp.CurrentlyCouplingNearby)
            {
                if (couplingService.FindNearbyCoupling(wp, ordersHelper))
                {
                    return false;
                }
                else
                {
                    wp.CouplingSearchMode = ManagedWaypoint.CoupleSearchMode.None;
                    WaypointQueueController.Shared.UpdateWaypoint(wp);
                    ModLocator.Loader.LogError($"{wp.Locomotive.Ident} cannot find a nearby car to couple.");
                }
            }

            // Try coupling to target
            if (wp.WillSeekSpecificCarCoupling && !wp.CurrentlyCouplingSpecificCar)
            {
                if (couplingService.FindSpecificCouplingTarget(wp, ordersHelper))
                {
                    return false;
                }
                else
                {
                    wp.CouplingSearchMode = ManagedWaypoint.CoupleSearchMode.None;
                }
            }

            // Try Couple Back / Couple to cut from earlier waypoint
            if ((wp.WillCoupleBack || wp.WillCoupleToWaypointCut) && !wp.CurrentlyCouplingBack)
            {
                if (TryStartCoupleBack(wp, ordersHelper))
                {
                    return false;
                }
            }

            // Connecting air and releasing handbrakes may be done before being completely stopped
            if (!wp.HasResolvedBrakeSystemOnCouple && wp.IsCoupling && !wp.CurrentlyRefueling && wp.TryResolveCoupleToCar(out Car _))
            {
                ResolveBrakeSystemOnCouple(wp);
                wp.HasResolvedBrakeSystemOnCouple = true;
                WaypointQueueController.Shared.UpdateWaypoint(wp);
            }

            if (!TryResolveFuelingOrders(wp, ordersHelper, tickIntervalSeconds))
            {
                return false;
            }

            /*
             * Unless explicitly not stopping, loco needs a complete stop before resolving orders that would uncouple.
             * Otherwise, some cars may be uncoupled and then recoupled if the train still has momentum.
             */
            if (!_timeSpentWaitingBeforeCutLookup.ContainsKey(wp.Id))
            {
                _timeSpentWaitingBeforeCutLookup[wp.Id] = 0f;
            }

            if (wp.StopAtWaypoint && !IsTrainStopped(wp) && wp.HasAnyCutOrders && _timeSpentWaitingBeforeCutLookup[wp.Id] < ModLocator.Settings.WaitBeforeCuttingTimeout)
            {
                if (!wp.CurrentlyWaitingBeforeCutting)
                {
                    ModLocator.Loader.Log($"{wp.Locomotive.Ident} is waiting until train is at rest to resolve cut orders");
                    wp.CurrentlyWaitingBeforeCutting = true;
                    wp.StatusLabel = $"Waiting until at rest to cut cars";
                    WaypointQueueController.Shared.UpdateWaypoint(wp);
                }

                if (Mathf.Floor(wp.Locomotive.VelocityMphAbs) == 0)
                {
                    _timeSpentWaitingBeforeCutLookup[wp.Id] += tickIntervalSeconds;
                }

                if (_timeSpentWaitingBeforeCutLookup[wp.Id] < ModLocator.Settings.WaitBeforeCuttingTimeout)
                {
                    return false;
                }
                else
                {
                    ModLocator.Loader.Log($"{wp.Locomotive.Ident} proceeding with cut after waiting {ModLocator.Settings.WaitBeforeCuttingTimeout} seconds from zero absolute velocity floor");
                }
            }

            if (wp.IsCoupling && wp.HasAnyPostCouplingCutOrders && wp.UncouplingMode != ManagedWaypoint.UncoupleMode.None)
            {
                ResolvePostCouplingCut(wp);
            }
            else if (wp.HasAnyUncouplingOrders)
            {
                ResolveUncouplingOrders(wp);
            }

            _timeSpentWaitingBeforeCutLookup.Remove(wp.Id);

            if (wp.RunAroundMode != ManagedWaypoint.RunAroundSide.None && !wp.HasCompletedRunAround && !wp.CurrentlyRunningAround)
            {
                if (TryStartRunAround(wp, ordersHelper))
                {
                    return false;
                }
            }

            ApplyMowActionIfRequested(wp);

            if (wp.WillChangeMaxSpeed)
            {
                ResolveChangeMaxSpeed(wp);
            }

            if (TryBeginWaiting(wp))
            {
                return false;
            }

            return true;
        }

        private void ApplyMowActionIfRequested(ManagedWaypoint wp)
        {
            if (wp.MowAction == ManagedWaypoint.MowWorkCarAction.None || wp.HasAppliedMowAction || wp.Locomotive == null)
                return;

            MowAndLoadService.ApplyWorkCarOrder(wp.Locomotive, wp.MowAction, wp.MowMaintainToClass);
            wp.HasAppliedMowAction = true;
        }

        private void ResolveChangeMaxSpeed(ManagedWaypoint wp)
        {
            var ordersHelper = autoEngineerService.GetOrdersHelper(wp.Locomotive);
            int maxLimit = Mathf.Max(45, TrackSegment.RailroadSpeedLimitMph);
            int maxSpeedToSet = wp.UseTrackSpeedLimitForMaxSpeed
                ? TrackSegment.RailroadSpeedLimitMph
                : Mathf.Clamp(wp.MaxSpeedForChange, 0, maxLimit);
            ordersHelper.SetOrdersValue(null, null, maxSpeedMph: maxSpeedToSet, null, null);
        }

        public bool CleanupBeforeRemovingWaypoint(ManagedWaypoint wp)
        {
            _loadWaitStateByWpId.Remove(wp.Id);
            _repairWaitStateByWpId.Remove(wp.Id);
            _mowWaitStartedAtByWpId.Remove(wp.Id);
            _lastWaitLabelUpdateByWpId.Remove(wp.Id);
            _lastPsiLabelUpdateByWpId.Remove(wp.Id);
            _conductorPassStateByWpId.Remove(wp.Id);
            _trainPassStateByWpId.Remove(wp.Id);
            _turntableRunnersByWpId.Remove(wp.Id);
            _coachesWaitStateByWpId.Remove(wp.Id);
            if (wp.CurrentlyRefueling && wp.Locomotive != null)
            {
                var ordersHelper = autoEngineerService.GetOrdersHelper(wp.Locomotive);
                if (autoEngineerService.IsInWaypointMode(ordersHelper) && ordersHelper.Orders.MaxSpeedMph == wp.RefuelingSpeedLimit)
                {
                    int restoreMph = wp.MaxSpeedAfterRefueling > 0 ? wp.MaxSpeedAfterRefueling : 35;
                    ordersHelper.SetOrdersValue(null, null, maxSpeedMph: restoreMph, null, null);
                    ModLocator.Loader.Log($"Restored {wp.Locomotive.Ident} max speed to {restoreMph} mph after aborting refuel");
                }
                wp.CurrentlyRefueling = false;
            }

            if (_locoIdsWithTroubleRefuelingByWaypointLocoId.ContainsKey(wp.Locomotive.id))
            {
                foreach (var locoId in _locoIdsWithTroubleRefuelingByWaypointLocoId[wp.Locomotive.id])
                {
                    TrainController.Shared.TryGetCarForId(locoId, out Car carLoco);
                    if (carLoco is BaseLocomotive loco)
                    {
                        loco.PostNotice(_refuelNoticeKey, String.Empty);
                    }
                }
                _locoIdsWithTroubleRefuelingByWaypointLocoId.Remove(wp.Locomotive.id);
                // return early since we don't want to put away the loader equipment yet
                return true;
            }

            if (wp.RefuelLoaderAnimated)
            {
                try
                {
                    refuelService.SetCarLoaderSequencerWantsLoading(wp, false);
                }
                catch (Exception e)
                {
                    ModLocator.Loader.LogError($"{wp.Locomotive.Ident} failed to put away the {wp.RefuelLoadId} loader equipment: {e}");
                    Console.Log($"{wp.Locomotive.Ident} failed to put away the {wp.RefuelLoadId} loader equipment.");
                }
            }
            return true;
        }

        private bool TryResolveFuelingOrders(ManagedWaypoint wp, AutoEngineerOrdersHelper ordersHelper, float tickIntervalSeconds)
        {
            if (wp.RepositioningToRetryRefuel)
            {
                wp.RepositioningToRetryRefuel = false;
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                refuelService.OrderToRefuel(wp, ordersHelper, out var locosForRefuelList);
                return false;
            }

            // Reposition to refuel
            if (wp.WillRefuel && !wp.HasCompletedRefueling && !wp.CurrentlyRefueling && !wp.HasAnyCouplingOrders && !wp.MoveTrainPastWaypoint)
            {
                if (wp.RefuelBelowPercent < 100 && !refuelService.NeedsRefuel(wp))
                {
                    ModLocator.Loader.Log($"Skipping {RefuelService.GetLabelForLoadId(wp.RefuelLoadId)} refuel for {wp.Locomotive.Ident}: fuel is already at or above {wp.RefuelBelowPercent}%");
                    wp.HasCompletedRefueling = true;
                    WaypointQueueController.Shared.UpdateWaypoint(wp);
                    return true;
                }

                refuelService.OrderToRefuel(wp, ordersHelper, out var locosForRefuelList);
                locosForRefuelList.ForEach(l =>
                {
                    _timeSpentWaitingForRefuel.Remove(l.id);
                    _refuelRetryAttemptsByLocoId.Remove(l.id);
                });
                return false;
            }

            // After reaching the reposition waypoint, begin refueling with animations
            if (wp.CurrentlyRefueling && !wp.RefuelLoaderAnimated && Mathf.Floor(wp.Locomotive.VelocityMphAbs) == 0)
            {
                refuelService.SetCarLoaderSequencerWantsLoading(wp, true);
                wp.RefuelLoaderAnimated = true;
                wp.StatusLabel = $"Refueling {RefuelService.GetLabelForLoadId(wp.RefuelLoadId)}";
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                return false;
            }

            // Check if done refueling
            if (wp.CurrentlyRefueling)
            {
                // Can't check refueling progress if locomotive is still moving
                if (Mathf.Floor(wp.Locomotive.VelocityMphAbs) > 0)
                {
                    return false;
                }

                BaseLocomotive currentRefuelLoco = GetNextLocomotiveForRefuel(wp);
                bool locoIsFull = refuelService.IsLocoFull(currentRefuelLoco, wp.RefuelLoadId, wp.RefuelMaxCapacity, out bool isIncreasing);
                bool loaderIsEmpty = refuelService.IsLoaderEmpty(wp.RefuelIndustryId, wp.RefuelLoadId);

                if (isIncreasing)
                {
                    _timeSpentWaitingForRefuel[currentRefuelLoco.id] = 0;
                }

                if (locoIsFull || loaderIsEmpty)
                {
                    _timeSpentWaitingForRefuel.Remove(currentRefuelLoco.id);
                    _refuelRetryAttemptsByLocoId.Remove(currentRefuelLoco.id);

                    if (wp.RefuelLocoIdsQueue.Count > 0)
                    {
                        wp.RefuelLocoIdsQueue.RemoveAt(0);
                        wp.RefuelLoaderAnimated = false;
                        refuelService.SetCarLoaderSequencerWantsLoading(wp, false);
                        WaypointQueueController.Shared.UpdateWaypoint(wp);
                    }

                    // check if we need to continue refueling additional locomotives
                    BaseLocomotive nextLocoToRefuel = GetNextLocomotiveForRefuel(wp);
                    if (nextLocoToRefuel != null)
                    {
                        refuelService.OrderLocomotiveToRefuel(nextLocoToRefuel, wp, ordersHelper);
                        return false;
                    }
                    else
                    {
                        refuelService.CleanupAfterRefuel(wp, ordersHelper);
                    }
                }
                else if (!locoIsFull && !loaderIsEmpty && !isIncreasing)
                {
                    HandleIncrementingRefuelWaitingTime(currentRefuelLoco, tickIntervalSeconds);

                    if (_timeSpentWaitingForRefuel[currentRefuelLoco.id] < _refuelTimeoutSeconds)
                    {
                        // wait longer before retrying refuel position
                        return false;
                    }
                    else
                    {
                        if (ShouldRetryRefuel(currentRefuelLoco.id))
                        {
                            HandleRetryRefuel(wp, currentRefuelLoco, ordersHelper);
                        }
                        else
                        {
                            HandleUnableToRefuel(wp, currentRefuelLoco);
                        }
                        return false;
                    }
                }
                else
                {
                    //Loader.LogDebug($"Still refueling");
                    return false;
                }
            }

            return true;
        }

        private void HandleIncrementingRefuelWaitingTime(BaseLocomotive currentRefuelLoco, float tickIntervalSeconds)
        {
            if (_timeSpentWaitingForRefuel.TryGetValue(currentRefuelLoco.id, out float elapsed))
            {
                _timeSpentWaitingForRefuel[currentRefuelLoco.id] = elapsed + tickIntervalSeconds;
            }
            else
            {
                _timeSpentWaitingForRefuel[currentRefuelLoco.id] = tickIntervalSeconds;
            }
        }

        private bool ShouldRetryRefuel(string locoId)
        {
            if (_refuelRetryAttemptsByLocoId.TryGetValue(locoId, out int attempts) && attempts > _maxRefuelRetryAttempts)
            {
                return false;
            }
            return true;
        }

        private void HandleRetryRefuel(ManagedWaypoint wp, BaseLocomotive currentRefuelLoco, AutoEngineerOrdersHelper ordersHelper)
        {
            int nextAttempt = _refuelRetryAttemptsByLocoId.TryGetValue(currentRefuelLoco.id, out int attempts)
                ? attempts + 1
                : 1;
            _refuelRetryAttemptsByLocoId[currentRefuelLoco.id] = nextAttempt;
            _timeSpentWaitingForRefuel.Remove(currentRefuelLoco.id);

            wp.RefuelLoaderAnimated = false;
            refuelService.SetCarLoaderSequencerWantsLoading(wp, false);

            // On the first two retries, nudge directly using live slot-to-loader distance
            // instead of backing off 10 m and repeating the same error.
            float currentErr = refuelService.GetSlotDistanceToLoaderMeters(currentRefuelLoco, wp);
            if (nextAttempt <= 2 && currentErr > 0.35f && currentErr <= 6.0f)
            {
                ordersHelper.SetOrdersValue(null, null, maxSpeedMph: wp.RefuelingSpeedLimit, null, null);
                float bias = nextAttempt == 1 ? 0.25f : 0.45f;
                ModLocator.Loader.Log($"WQP Refuel retry #{nextAttempt} for {currentRefuelLoco.Ident}: direct nudge (err={currentErr:F2}m, bias=+{bias:F2}m)");
                refuelService.OrderLocomotiveToRefuel(currentRefuelLoco, wp, ordersHelper, extraBiasMeters: bias);
                return;
            }

            // Fall back to a gentle back-off + fresh approach on later retries (or if far/jammed)
            int backOffSpeed = Mathf.Max(wp.RefuelingSpeedLimit, 10);
            ordersHelper.SetOrdersValue(null, null, maxSpeedMph: backOffSpeed, null, null);
            wp.RepositioningToRetryRefuel = true;
            refuelService.RepositionToRetryRefueling(wp, currentRefuelLoco, ordersHelper);
            WaypointQueueController.Shared.UpdateWaypoint(wp);
        }

        private void HandleUnableToRefuel(ManagedWaypoint wp, BaseLocomotive currentRefuelLoco)
        {
            if (!_locoIdsWithTroubleRefuelingByWaypointLocoId.ContainsKey(wp.Locomotive.id))
            {
                _locoIdsWithTroubleRefuelingByWaypointLocoId.Add(wp.Locomotive.id, []);
            }
            if (!(_locoIdsWithTroubleRefuelingByWaypointLocoId.TryGetValue(wp.Locomotive.id, out var set) && set.Contains(currentRefuelLoco.id)))
            {
                _locoIdsWithTroubleRefuelingByWaypointLocoId[wp.Locomotive.id].Add(currentRefuelLoco.id);

                string message = $"""
                                The Auto Engineer could not accurately position {currentRefuelLoco.Ident} for refueling.
                                
                                Please switch {wp.Locomotive.Ident} to Manual, position {currentRefuelLoco.Ident} for refueling, and then return {wp.Locomotive.Ident} to AE Waypoint mode to continue the queue.
                                """;
                Console.Log(message);
                currentRefuelLoco.PostNotice("wpq-refuel", "Needs help refueling!");
                ModalAlertController.PresentOkay("Refueling Issue", message);
            }
        }

        private BaseLocomotive GetNextLocomotiveForRefuel(ManagedWaypoint waypoint)
        {
            string nextId = waypoint.RefuelLocoIdsQueue.FirstOrDefault();
            if (string.IsNullOrEmpty(nextId))
            {
                return null;
            }
            return carService.GetLocoById(nextId);
        }

        internal bool IsTrainStopped(ManagedWaypoint wp)
        {
            List<Car> coupled = [.. carService.EnumerateCoupled(wp.Locomotive)];
            Car firstCar = coupled.First();
            Car lastCar = coupled.Last();
            //Loader.LogDebug($"First car {firstCar.Ident} is {(firstCar.IsStopped(2) ? "stopped for 2" : "NOT stopped")} and last car {lastCar.Ident} is {(lastCar.IsStopped(2) ? "stopped for 2" : "NOT stopped")}");

            return firstCar.IsStopped(2) && lastCar.IsStopped(2);
        }

        private bool TryEndWaiting(ManagedWaypoint wp)
        {
            if (wp.WaitMode == ManagedWaypoint.WaitType.CarsNotSpotted)
            {
                var consist = carService.EnumerateCoupled(wp.Locomotive);
                if (!IsAnyCarSpotted(consist))
                {
                    ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} done waiting");
                    wp.FinishWaiting();
                    WaypointQueueController.Shared.UpdateWaypoint(wp);
                    return true;
                }
                else
                {
                    return false;
                }
            }

            if (wp.WaitMode == ManagedWaypoint.WaitType.CarsLoaded || wp.WaitMode == ManagedWaypoint.WaitType.CarsUnloaded)
            {
                return TryEndWaitingLoad(wp, unloading: wp.WaitMode == ManagedWaypoint.WaitType.CarsUnloaded);
            }

            if (wp.WaitMode == ManagedWaypoint.WaitType.CarsRepaired)
            {
                return TryEndWaitingRepaired(wp);
            }

            if (wp.WaitMode == ManagedWaypoint.WaitType.MowWorkDone)
            {
                return TryEndWaitingMowWork(wp);
            }

            if (wp.WaitMode == ManagedWaypoint.WaitType.BrakePipeCharged)
            {
                float minPsi = carService.GetMinimumBrakePipePsi(wp.Locomotive);
                int targetPsi = Mathf.Clamp(wp.WaitBrakePipePsi, 40, 90);
                if (minPsi >= targetPsi)
                {
                    ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} brake pipe charged ({minPsi:0}/{targetPsi} psi)");
                    _lastPsiLabelUpdateByWpId.Remove(wp.Id);
                    wp.FinishWaiting();
                    WaypointQueueController.Shared.UpdateWaypoint(wp);
                    return true;
                }

                float now = Time.realtimeSinceStartup;
                if (!_lastPsiLabelUpdateByWpId.TryGetValue(wp.Id, out float last) || now - last >= 1.5f)
                {
                    _lastPsiLabelUpdateByWpId[wp.Id] = now;
                    SetLiveStatusLabelOnly(wp, $"Charging air ({minPsi:0} / {targetPsi} psi)");
                }
                return false;
            }

            if (wp.WaitMode == ManagedWaypoint.WaitType.ConductorTrainPass)
            {
                if (HasConductorTrainPassed(wp))
                {
                    ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} done waiting for Conductor train");
                    _conductorPassStateByWpId.Remove(wp.Id);
                    wp.FinishWaiting();
                    WaypointQueueController.Shared.UpdateWaypoint(wp);
                    return true;
                }
                return false;
            }

            if (wp.WaitMode == ManagedWaypoint.WaitType.TrainPass)
            {
                return TryEndWaitingTrainPass(wp);
            }

            if (wp.WaitMode == ManagedWaypoint.WaitType.MinCarCount)
            {
                int have = SmartSwitchingService.CountFreightAndPassengerCars(wp.Locomotive);
                int need = Math.Max(1, wp.WaitMinCarCount);
                if (have >= need)
                {
                    ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} reached {have}/{need} cars; done waiting");
                    _lastWaitLabelUpdateByWpId.Remove(wp.Id);
                    wp.FinishWaiting();
                    WaypointQueueController.Shared.UpdateWaypoint(wp);
                    return true;
                }
                UpdateWaitStatusLabelThrottled(wp, $"Waiting for cars ({have}/{need})");
                return false;
            }

            if (wp.WaitMode == ManagedWaypoint.WaitType.CoachesFull)
            {
                return TryEndWaitingCoachesFull(wp);
            }

            if (wp.WaitMode == ManagedWaypoint.WaitType.LocoFinishesOrClears)
            {
                return TryEndWaitingLocoSync(wp);
            }

            if (TimeWeather.Now.TotalSeconds >= wp.WaitUntilGameTotalSeconds)
            {
                ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} done waiting");
                wp.FinishWaiting();
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                return true;
            }
            //Loader.LogDebug($"Loco {wp.Locomotive.Ident} still waiting");
            return false;
        }

        private bool TryEndWaitingLoad(ManagedWaypoint wp, bool unloading)
        {
            var load = MowAndLoadService.MeasureLoads(wp.Locomotive);
            if (load.Total == 0 || (unloading ? load.AllEmpty : load.AllFull))
            {
                ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} done waiting ({(unloading ? "unloaded" : "loaded")})");
                _loadWaitStateByWpId.Remove(wp.Id);
                _lastWaitLabelUpdateByWpId.Remove(wp.Id);
                wp.FinishWaiting();
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                return true;
            }

            double nowGame = TimeWeather.Now.TotalSeconds;
            if (!_loadWaitStateByWpId.TryGetValue(wp.Id, out var tracked))
            {
                tracked = (load.TotalFill, nowGame);
                _loadWaitStateByWpId[wp.Id] = tracked;
            }

            bool progressed = unloading
                ? load.TotalFill < tracked.lastValue - LoadProgressEpsilon
                : load.TotalFill > tracked.lastValue + LoadProgressEpsilon;

            if (progressed)
            {
                tracked = (load.TotalFill, nowGame);
                _loadWaitStateByWpId[wp.Id] = tracked;
            }
            else if (load.ActiveWaybillAtDest == 0
                && (unloading ? load.AllEmptied : load.AllFilled)
                && ModLocator.Settings != null
                && ModLocator.Settings.NoWaybillGraceMinutes > 0
                && nowGame - tracked.lastProgressGameSec > ModLocator.Settings.NoWaybillGraceMinutes * 60.0)
            {
                // MoW supply cars (and cars with no active waybill at their destination) reach 100%/0%
                // without receiving a new waybill; advance cleanly after the configured grace period.
                Toast.Present($"{wp.Locomotive.DisplayName}: cars are {(unloading ? "empty" : "full")} (no active waybill) — continuing", ToastPosition.Bottom);
                ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} finished {(unloading ? "unloading" : "loading")} without active waybill (MoW/no-waybill grace)");
                _loadWaitStateByWpId.Remove(wp.Id);
                _lastWaitLabelUpdateByWpId.Remove(wp.Id);
                wp.FinishWaiting();
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                return true;
            }
            else if (ModLocator.Settings != null
                && ModLocator.Settings.LoadWaitStallTimeoutHours > 0
                && nowGame - tracked.lastProgressGameSec > ModLocator.Settings.LoadWaitStallTimeoutHours * 3600.0)
            {
                int waiting = unloading ? load.Total - load.Empty : load.Total - load.Full;
                _loadWaitStateByWpId.Remove(wp.Id);
                throw new WaypointProcessingException(
                    unloading
                        ? $"Unloading stalled with {waiting} car{(waiting == 1 ? "" : "s")} not empty"
                        : $"Loading stalled with {waiting} car{(waiting == 1 ? "" : "s")} not full",
                    wp);
            }

            UpdateWaitStatusLabelThrottled(wp, $"{(unloading ? "Unloading" : "Loading")} ({MowAndLoadService.FormatLoadProgress(wp.Locomotive, unloading)})");
            return false;
        }

        private bool TryEndWaitingRepaired(ManagedWaypoint wp)
        {
            var progress = MowAndLoadService.MeasureRepairs(wp.Locomotive);
            if (progress.AllRepaired)
            {
                ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} done waiting (repaired)");
                _repairWaitStateByWpId.Remove(wp.Id);
                _lastWaitLabelUpdateByWpId.Remove(wp.Id);
                wp.FinishWaiting();
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                return true;
            }

            double nowGame = TimeWeather.Now.TotalSeconds;
            if (!_repairWaitStateByWpId.TryGetValue(wp.Id, out var tracked))
            {
                tracked = (progress.ConditionSum, nowGame);
                _repairWaitStateByWpId[wp.Id] = tracked;
            }

            if (progress.ConditionSum > tracked.lastCondSum + LoadProgressEpsilon)
            {
                tracked = (progress.ConditionSum, nowGame);
                _repairWaitStateByWpId[wp.Id] = tracked;
            }
            else if (ModLocator.Settings != null
                && ModLocator.Settings.LoadWaitStallTimeoutHours > 0
                && nowGame - tracked.lastProgressGameSec > ModLocator.Settings.LoadWaitStallTimeoutHours * 3600.0)
            {
                int waiting = progress.Total - progress.Repaired;
                _repairWaitStateByWpId.Remove(wp.Id);
                throw new WaypointProcessingException($"Repairs stalled with {waiting} car{(waiting == 1 ? "" : "s")} not repaired", wp);
            }

            UpdateWaitStatusLabelThrottled(wp, $"Repairing ({progress.Repaired}/{progress.Total})");
            return false;
        }

        private bool TryEndWaitingMowWork(ManagedWaypoint wp)
        {
            float nowReal = Time.realtimeSinceStartup;
            if (!_mowWaitStartedAtByWpId.TryGetValue(wp.Id, out float startedAt))
            {
                startedAt = nowReal;
                _mowWaitStartedAtByWpId[wp.Id] = startedAt;
            }

            var eval = MowAndLoadService.EvaluateWorkCars(wp.Locomotive);
            if (eval.Kind == MowAndLoadService.MowWorkStatusKind.NoWorkCars)
            {
                _mowWaitStartedAtByWpId.Remove(wp.Id);
                _lastWaitLabelUpdateByWpId.Remove(wp.Id);
                wp.FinishWaiting();
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                return true;
            }

            bool settled = nowReal - startedAt >= MowSettleRealSeconds && wp.Locomotive.IsStopped(1.5f);

            if (eval.Kind == MowAndLoadService.MowWorkStatusKind.Done && settled)
            {
                ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} completed MoW work in range");
                _mowWaitStartedAtByWpId.Remove(wp.Id);
                _lastWaitLabelUpdateByWpId.Remove(wp.Id);
                wp.FinishWaiting();
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                return true;
            }

            if (eval.Kind == MowAndLoadService.MowWorkStatusKind.MissingMaterials && settled)
            {
                _mowWaitStartedAtByWpId.Remove(wp.Id);
                _lastWaitLabelUpdateByWpId.Remove(wp.Id);
                if (wp.MowContinueIfOutOfMaterials)
                {
                    Toast.Present($"{wp.Locomotive.DisplayName}: {eval.StatusText} — continuing queue", ToastPosition.Bottom);
                    ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident}: {eval.StatusText}; continuing queue as configured");
                    wp.FinishWaiting();
                    WaypointQueueController.Shared.UpdateWaypoint(wp);
                    return true;
                }
                throw new WaypointProcessingException(eval.StatusText, wp);
            }

            if (eval.Kind == MowAndLoadService.MowWorkStatusKind.Failed && settled)
            {
                _mowWaitStartedAtByWpId.Remove(wp.Id);
                throw new WaypointProcessingException(eval.StatusText, wp);
            }

            UpdateWaitStatusLabelThrottled(wp, $"MoW: {eval.StatusText}");
            return false;
        }

        private void UpdateWaitStatusLabelThrottled(ManagedWaypoint wp, string statusText)
        {
            float now = Time.realtimeSinceStartup;
            if (!_lastWaitLabelUpdateByWpId.TryGetValue(wp.Id, out float last) || now - last >= 1.5f)
            {
                _lastWaitLabelUpdateByWpId[wp.Id] = now;
                SetLiveStatusLabelOnly(wp, statusText);
            }
        }

        /// <summary>
        /// Updates the live StatusLabel text in memory without triggering a full queue save / UI rebuild,
        /// preventing periodic card flicker and closing open dropdown menus while waiting.
        /// WaypointWindow reads live status labels via UIPanelBuilder.Frequency.Periodic.
        /// </summary>
        private static void SetLiveStatusLabelOnly(ManagedWaypoint wp, string statusText)
        {
            if (wp == null || wp.StatusLabel == statusText)
                return;
            wp.StatusLabel = statusText;
            if (!string.IsNullOrEmpty(wp.LocomotiveId) && State.ModStateManager.Shared != null
                && State.ModStateManager.Shared.LocoWaypointStates.TryGetValue(wp.LocomotiveId, out var state))
            {
                if (state.UnresolvedWaypoint != null && state.UnresolvedWaypoint.Id == wp.Id)
                    state.UnresolvedWaypoint.StatusLabel = statusText;
                var inList = state.Waypoints?.FirstOrDefault(w => w != null && w.Id == wp.Id);
                if (inList != null)
                    inList.StatusLabel = statusText;
            }
        }

        private bool IsAnyCarSpotted(IEnumerable<Car> consist)
        {
            foreach (var car in consist)
            {
                var hasDestination = opsControllerWrapper.TryGetCarDesination(car, out _, out bool isAtDestination);
                if (hasDestination && isAtDestination)
                {
                    return true;
                }
            }
            return false;
        }

        private bool TryBeginWaiting(ManagedWaypoint wp)
        {
            bool began = wp.WillWait && (
                TryBeginWaitingDuration(wp)
                || TryBeginWaitingUntilTime(wp)
                || TryBeginWaitingUntilMorningOrTomorrow(wp)
                || TryBeginWaitingUntilCarsNotSpotted(wp)
                || TryBeginWaitingLoad(wp)
                || TryBeginWaitingRepaired(wp)
                || TryBeginWaitingMowWork(wp)
                || TryBeginWaitingBrakePipeCharged(wp)
                || TryBeginWaitingMinCarCount(wp)
                || TryBeginWaitingCoachesFull(wp)
                || TryBeginWaitingLocoSync(wp)
                || TryBeginWaitingTrainPass(wp)
                || TryBeginWaitingConductorTrainPass(wp));

            if (began)
            {
                HeadlightAutomationService.OnWaitState(wp.Locomotive, wp);
            }
            return began;
        }

        private const float SyncClearAreaDistanceMeters = 250f;

        private bool TryBeginWaitingLocoSync(ManagedWaypoint wp)
        {
            if (wp.WaitMode != ManagedWaypoint.WaitType.LocoFinishesOrClears)
                return false;
            if (string.IsNullOrEmpty(wp.WaitForSyncLocoId) || wp.Locomotive == null)
                return false;
            if (IsLocoSyncSatisfied(wp, out string statusText))
                return false;

            wp.StatusLabel = statusText;
            wp.CurrentlyWaiting = true;
            ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident}: {statusText}");
            WaypointQueueController.Shared.UpdateWaypoint(wp);
            return true;
        }

        private bool TryEndWaitingLocoSync(ManagedWaypoint wp)
        {
            if (IsLocoSyncSatisfied(wp, out string statusText))
            {
                ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident}: sync wait satisfied");
                _lastWaitLabelUpdateByWpId.Remove(wp.Id);
                wp.FinishWaiting();
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                return true;
            }
            UpdateWaitStatusLabelThrottled(wp, statusText);
            return false;
        }

        private static bool IsLocoSyncSatisfied(ManagedWaypoint wp, out string waitingStatus)
        {
            waitingStatus = "Waiting for locomotive";
            if (string.IsNullOrEmpty(wp.WaitForSyncLocoId) || TrainController.Shared == null)
                return true;

            if (!TrainController.Shared.TryGetCarForId(wp.WaitForSyncLocoId, out Car targetCar) || targetCar == null || targetCar.IsInBardo)
                return true;

            string targetName = targetCar.Ident.ToString();

            if (wp.WaitForSyncClearArea)
            {
                Vector3 wpPos = wp.TryResolveLocation(out Location loc) ? loc.GetPosition() : wp.Locomotive.LocationF.GetPosition();
                float minDist = float.MaxValue;
                foreach (Car c in targetCar.EnumerateCoupled())
                {
                    float d = Vector3.Distance(c.LocationF.GetPosition(), wpPos);
                    if (d < minDist) minDist = d;
                }
                if (minDist >= SyncClearAreaDistanceMeters)
                    return true;
                waitingStatus = $"Waiting for {targetName} to clear ({minDist:0} m / {SyncClearAreaDistanceMeters:0} m)";
                return false;
            }

            // Wait until target locomotive's WQP queue finishes (is empty)
            if (State.ModStateManager.Shared == null)
                return true;

            LocoWaypointState otherState = State.ModStateManager.Shared.GetLocoWaypointState(wp.WaitForSyncLocoId);
            if (otherState == null || otherState.Waypoints == null || otherState.Waypoints.Count == 0)
                return true;

            waitingStatus = $"Waiting for {targetName} to finish ({otherState.Waypoints.Count} left)";
            return false;
        }

        private bool TryBeginWaitingCoachesFull(ManagedWaypoint wp)
        {
            if (wp.WaitMode != ManagedWaypoint.WaitType.CoachesFull || wp.Locomotive == null)
                return false;

            var (riders, seats) = PassengerService.GetSeats(wp.Locomotive);
            if (seats <= 0 || riders >= seats)
                return false;

            double nowGame = TimeWeather.Now.TotalSeconds;
            bool hasLeaveAt = false;
            double leaveAtGameSec = 0;
            string trimmedLeave = (wp.WaitCoachesOrLeaveAtTime ?? "").Trim();
            if (!string.IsNullOrEmpty(trimmedLeave) && TimetableReader.TryParseTime(trimmedLeave, out TimetableTime leaveTime))
            {
                GameDateTime nowDt = TimeWeather.Now;
                GameDateTime candidate = new GameDateTime(nowDt.Day, 0).AddingMinutes(leaveTime.Minutes);
                if (candidate.TotalSeconds <= nowGame)
                    candidate = new GameDateTime(nowDt.Day + 1, 0).AddingMinutes(leaveTime.Minutes);
                leaveAtGameSec = candidate.TotalSeconds;
                hasLeaveAt = true;
            }

            string sig = PassengerService.GetBoardingSignature(wp.Locomotive);
            _coachesWaitStateByWpId[wp.Id] = (sig, nowGame, leaveAtGameSec, hasLeaveAt);

            string leaveSuffix = hasLeaveAt ? $" · leave by {trimmedLeave}" : "";
            wp.StatusLabel = $"Boarding ({riders}/{seats} seats{leaveSuffix})";
            wp.CurrentlyWaiting = true;
            ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} waiting for coaches to fill ({riders}/{seats} seats{leaveSuffix})");
            WaypointQueueController.Shared.UpdateWaypoint(wp);
            return true;
        }

        private bool TryEndWaitingCoachesFull(ManagedWaypoint wp)
        {
            if (wp.Locomotive == null)
                return true;

            var (riders, seats) = PassengerService.GetSeats(wp.Locomotive);
            if (seats <= 0 || riders >= seats)
            {
                ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} coaches full ({riders}/{seats}); departing");
                _coachesWaitStateByWpId.Remove(wp.Id);
                _lastWaitLabelUpdateByWpId.Remove(wp.Id);
                wp.FinishWaiting();
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                return true;
            }

            double nowGame = TimeWeather.Now.TotalSeconds;
            if (!_coachesWaitStateByWpId.TryGetValue(wp.Id, out var tracked))
            {
                bool hasLeaveAt = false;
                double leaveAtGameSec = 0;
                string trimmed = (wp.WaitCoachesOrLeaveAtTime ?? "").Trim();
                if (!string.IsNullOrEmpty(trimmed) && TimetableReader.TryParseTime(trimmed, out TimetableTime lt))
                {
                    GameDateTime nowDt = TimeWeather.Now;
                    GameDateTime candidate = new GameDateTime(nowDt.Day, 0).AddingMinutes(lt.Minutes);
                    if (candidate.TotalSeconds <= nowGame)
                        candidate = new GameDateTime(nowDt.Day + 1, 0).AddingMinutes(lt.Minutes);
                    leaveAtGameSec = candidate.TotalSeconds;
                    hasLeaveAt = true;
                }
                tracked = (PassengerService.GetBoardingSignature(wp.Locomotive), nowGame, leaveAtGameSec, hasLeaveAt);
                _coachesWaitStateByWpId[wp.Id] = tracked;
            }

            if (tracked.hasLeaveAt && nowGame >= tracked.leaveAtGameSec)
            {
                ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} reached leave-by time {wp.WaitCoachesOrLeaveAtTime} ({riders}/{seats} seats); departing");
                _coachesWaitStateByWpId.Remove(wp.Id);
                _lastWaitLabelUpdateByWpId.Remove(wp.Id);
                wp.FinishWaiting();
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                return true;
            }

            string currentSig = PassengerService.GetBoardingSignature(wp.Locomotive);
            if (currentSig != tracked.lastSig)
            {
                tracked = (currentSig, nowGame, tracked.leaveAtGameSec, tracked.hasLeaveAt);
                _coachesWaitStateByWpId[wp.Id] = tracked;
            }
            else if (nowGame - tracked.lastChangeGameSec >= CoachesIdleGameSeconds)
            {
                Toast.Present($"{wp.Locomotive.DisplayName}: no passengers boarded for 1 hour ({riders}/{seats} seats) — departing", ToastPosition.Bottom);
                ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} departing after 1 game hour with no boarding activity ({riders}/{seats} seats)");
                _coachesWaitStateByWpId.Remove(wp.Id);
                _lastWaitLabelUpdateByWpId.Remove(wp.Id);
                wp.FinishWaiting();
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                return true;
            }

            string leaveSuffix = tracked.hasLeaveAt && !string.IsNullOrEmpty(wp.WaitCoachesOrLeaveAtTime)
                ? $" · leave by {wp.WaitCoachesOrLeaveAtTime.Trim()}"
                : "";
            UpdateWaitStatusLabelThrottled(wp, $"Boarding ({riders}/{seats} seats{leaveSuffix})");
            return false;
        }

        private bool TryBeginWaitingMinCarCount(ManagedWaypoint wp)
        {
            if (wp.WaitMode != ManagedWaypoint.WaitType.MinCarCount)
                return false;

            int have = SmartSwitchingService.CountFreightAndPassengerCars(wp.Locomotive);
            int need = Math.Max(1, wp.WaitMinCarCount);
            if (have >= need)
                return false;

            wp.StatusLabel = $"Waiting for cars ({have}/{need})";
            wp.CurrentlyWaiting = true;
            ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} waiting until train has {need} cars (currently {have})");
            WaypointQueueController.Shared.UpdateWaypoint(wp);
            return true;
        }

        private bool TryResolveTurntableOrder(ManagedWaypoint wp)
        {
            if (!_turntableRunnersByWpId.TryGetValue(wp.Id, out TurntableRunner runner))
            {
                TurntableSite site = TurntableService.Find(wp.TurntableId);
                if (site == null)
                {
                    throw new WaypointProcessingException("The selected turntable is not available", wp);
                }

                string refusal = TurntableRunner.CheckRefusal(wp.Locomotive, site);
                if (refusal != null)
                {
                    throw new WaypointProcessingException(refusal, wp);
                }

                TurntablePitTrack goal = null;
                if (wp.TurntableExitIndex.HasValue)
                {
                    goal = site.Tracks.FirstOrDefault(t => t.Index == wp.TurntableExitIndex.Value);
                    if (goal == null)
                    {
                        throw new WaypointProcessingException($"Target track is no longer on {site.Name}", wp);
                    }
                }

                runner = new TurntableRunner(
                    wp.Locomotive,
                    site,
                    goal,
                    wp.TurntableTenderFirst,
                    autoEngineerService,
                    wp.TurntableRunState,
                    saved =>
                    {
                        wp.TurntableRunState = saved;
                        WaypointQueueController.Shared.UpdateWaypoint(wp);
                    });

                _turntableRunnersByWpId[wp.Id] = runner;
                runner.Begin();
            }

            if (runner.Problem == null && !runner.Done)
            {
                runner.Tick();
            }

            if (runner.Problem != null)
            {
                _turntableRunnersByWpId.Remove(wp.Id);
                throw new WaypointProcessingException(runner.Problem, wp);
            }

            if (runner.Done)
            {
                _turntableRunnersByWpId.Remove(wp.Id);
                wp.HasCompletedTurntable = true;
                wp.TurntableRunState = "";
                wp.StatusLabel = "Turntable complete";
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                return true;
            }

            if (!string.IsNullOrEmpty(runner.Detail))
            {
                UpdateWaitStatusLabelThrottled(wp, $"Turntable: {runner.Detail}");
            }
            return false;
        }

        private bool TryStartRunAround(ManagedWaypoint wp, AutoEngineerOrdersHelper ordersHelper)
        {
            if (!IsTrainStopped(wp))
            {
                UpdateWaitStatusLabelThrottled(wp, "Stopping before run-around");
                return true;
            }

            if (!SmartSwitchingService.PlanRunAround(
                wp.Locomotive,
                wp.RunAroundMode,
                out ManagedWaypoint.RunAroundSide resolvedSide,
                out List<Car> leaving,
                out Car cutCar,
                out Car farCar,
                out Car.End farEnd,
                out string problem))
            {
                throw new WaypointProcessingException($"Cannot run around: {problem}", wp);
            }

            wp.CoupleToCarId = null;
            wp.CoupleToCar = null;
            wp.RunAroundFarCarId = farCar.id;
            wp.RunAroundFarCarEnd = farEnd;
            wp.RunAroundResolvedSide = resolvedSide;
            wp.CurrentlyRunningAround = true;
            wp.StatusLabel = $"Cutting {leaving.Count} car{(leaving.Count == 1 ? "" : "s")} for run-around";

            if (ordersHelper.Orders.Waypoint.HasValue)
            {
                ordersHelper.ClearWaypoint();
            }

            uncouplingService.PerformCut(leaving, wp);
            RecordCutCarForWaypoint(wp, cutCar.id);
            WaypointQueueController.Shared.UpdateWaypoint(wp);
            ModLocator.Loader.Log($"WQP Run-Around: {wp.Locomotive.Ident} cut {leaving.Count} car(s) ({resolvedSide}), targeting far end of {farCar.Ident} ({farEnd})");
            return true;
        }

        private bool TryContinueRunAround(ManagedWaypoint wp, AutoEngineerOrdersHelper ordersHelper)
        {
            if (string.IsNullOrEmpty(wp.RunAroundFarCarId)
                || !TrainController.Shared.TryGetCarForId(wp.RunAroundFarCarId, out Car farCar)
                || farCar == null || farCar.IsInBardo)
            {
                wp.CurrentlyRunningAround = false;
                throw new WaypointProcessingException("Run-around target car is no longer available", wp);
            }

            List<Car> coupled = [.. wp.Locomotive.EnumerateCoupled()];
            if (coupled.Contains(farCar))
            {
                // Still on the original side? Wait one tick for cut lever separation.
                if (SmartSwitchingService.SideOfCar(wp.Locomotive, farCar) == wp.RunAroundResolvedSide)
                {
                    return false;
                }

                // Successfully coupled to the opposite end! Connect air, release handbrakes,
                // refresh AE's cached consist immediately, and clear the transient couple order
                // BEFORE saving the waypoint so HostHandleQueueDidChange never re-sends the old mark.
                foreach (Car c in coupled)
                {
                    if (wp.ConnectAirOnCouple) carService.ConnectAir(c);
                    if (wp.ReleaseHandbrakesOnCouple) c.SetHandbrake(false);
                }
                carService.UpdateCarsForAE(wp.Locomotive);
                if (ordersHelper.Orders.Waypoint.HasValue)
                {
                    ordersHelper.ClearWaypoint();
                }
                wp.CoupleToCarId = null;
                wp.CoupleToCar = null;
                wp.CurrentlyRunningAround = false;
                wp.HasCompletedRunAround = true;
                wp.StatusLabel = "Run-around complete";
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                ModLocator.Loader.Log($"WQP Run-Around: {wp.Locomotive.Ident} coupled to far end of {farCar.Ident}; complete.");
                return true;
            }

            // Cut has separated — send the engine around to the far end of the cut!
            if (!wp.Locomotive.IsStopped(0.5f))
            {
                return false;
            }

            Car.End farEnd = wp.RunAroundFarCarEnd ?? SmartSwitchingService.OuterEnd([.. farCar.EnumerateCoupled()], farCar, wp.Locomotive);
            if (!SmartSwitchingService.TryPlanCoupleToCarEnd(wp.Locomotive, farCar, farEnd, wp.RunAroundResolvedSide, out OrderWaypoint coupleOrder, out string problem))
            {
                throw new WaypointProcessingException($"Couldn't run around cars: {problem}. Cars are cut — couple back manually.", wp);
            }

            wp.CoupleToCarId = farCar.id;
            wp.CoupleToCar = farCar;
            wp.StatusLabel = $"Running around to {farCar.Ident}";
            WaypointQueueController.Shared.UpdateWaypoint(wp);
            autoEngineerService.SendToWaypoint(ordersHelper, coupleOrder);
            ModLocator.Loader.Log($"WQP Run-Around: {wp.Locomotive.Ident} heading around bypass to {farCar.Ident} ({farEnd})");
            return false;
        }

        private bool TryStartCoupleBack(ManagedWaypoint wp, AutoEngineerOrdersHelper ordersHelper)
        {
            var locoState = WaypointQueue.State.ModStateManager.Shared?.GetLocoWaypointState(wp.LocomotiveId);
            string targetCarId = wp.WillCoupleToWaypointCut
                ? (!string.IsNullOrEmpty(wp.CoupleBackFromWaypointId) && locoState != null && locoState.CutCarIdByWaypointId.TryGetValue(wp.CoupleBackFromWaypointId, out string mapped) ? mapped : null)
                : locoState?.LastLeftCarId;

            if (string.IsNullOrEmpty(targetCarId)
                || !TrainController.Shared.TryGetCarForId(targetCarId, out Car targetCar)
                || targetCar == null || targetCar.IsInBardo)
            {
                throw new CouplingException(
                    wp.WillCoupleToWaypointCut
                        ? "The cars left by that earlier waypoint are no longer available"
                        : "No left-behind cars recorded to couple back to",
                    wp);
            }

            if (wp.Locomotive.EnumerateCoupled().Contains(targetCar))
            {
                wp.CurrentlyCouplingBack = true;
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                return false;
            }

            Car.End? recordedCutEnd = wp.WillCoupleToWaypointCut
                ? (!string.IsNullOrEmpty(wp.CoupleBackFromWaypointId) && locoState != null && locoState.CutCarEndByWaypointId.TryGetValue(wp.CoupleBackFromWaypointId, out Car.End mappedEnd) ? (Car.End?)mappedEnd : null)
                : locoState?.LastLeftCarEnd;

            if (!SmartSwitchingService.TryPlanCoupleToCut(
                wp.Locomotive,
                targetCar,
                out OrderWaypoint order,
                out Car chosenCar,
                out string problem,
                wp.CoupleBackCutEnd,
                wp.CoupleBackTrainEnd,
                recordedCutEnd))
            {
                if (!string.IsNullOrEmpty(problem)
                    && problem.IndexOf("Already positioned at waypoint", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    wp.CurrentlyCouplingBack = true;
                    wp.CoupleToCarId = targetCar.id;
                    wp.CoupleToCar = targetCar;
                    wp.StopAtWaypoint = true;
                    WaypointQueueController.Shared.UpdateWaypoint(wp);
                    if (WaypointQueueController.Shared.TryStartProactiveBackOffForCouple(wp, ordersHelper, targetCar, forceEvenIfNotClose: true))
                        return true;
                }
                throw new CouplingException(problem, wp);
            }

            wp.CurrentlyCouplingBack = true;
            wp.CoupleToCarId = chosenCar.id;
            wp.CoupleToCar = chosenCar;
            wp.StopAtWaypoint = true;
            wp.StatusLabel = $"Coupling back to {chosenCar.Ident}";
            WaypointQueueController.Shared.UpdateWaypoint(wp);
            if (WaypointQueueController.Shared.TryStartProactiveBackOffForCouple(wp, ordersHelper, chosenCar))
                return true;
            autoEngineerService.SendToWaypoint(ordersHelper, order);
            ModLocator.Loader.Log($"WQP Couple Back: {wp.Locomotive.Ident} heading to couple back to {chosenCar.Ident}");
            return true;
        }

        private static void RecordCutCarForWaypoint(ManagedWaypoint waypoint, string cutCarId)
        {
            if (waypoint == null || string.IsNullOrEmpty(cutCarId) || WaypointQueue.State.ModStateManager.Shared == null)
                return;
            var state = WaypointQueue.State.ModStateManager.Shared.GetLocoWaypointState(waypoint.LocomotiveId);
            state.LastLeftCarId = cutCarId;
            state.CutCarIdByWaypointId[waypoint.Id] = cutCarId;

            Car.End? cutEnd = null;
            try
            {
                if (waypoint.Locomotive != null && Graph.Shared != null
                    && TrainController.Shared != null
                    && TrainController.Shared.TryGetCarForId(cutCarId, out Car cutCar) && cutCar != null)
                {
                    var view = Graph.Shared.Current;
                    Vector3 locoPos = waypoint.Locomotive.GetCenterPosition(view);
                    Vector3 posF = Graph.Shared.GetPosition(global::Model.AI.Waypoints.PosedWaypoint.CouplerMark(view, cutCar, Car.End.F));
                    Vector3 posR = Graph.Shared.GetPosition(global::Model.AI.Waypoints.PosedWaypoint.CouplerMark(view, cutCar, Car.End.R));
                    cutEnd = Vector3.Distance(posF, locoPos) <= Vector3.Distance(posR, locoPos) ? Car.End.F : Car.End.R;
                }
            }
            catch { }

            if (cutEnd.HasValue)
            {
                state.LastLeftCarEnd = cutEnd.Value;
                state.CutCarEndByWaypointId[waypoint.Id] = cutEnd.Value;
            }

            WaypointQueue.State.ModStateManager.Shared.SaveLocoWaypointState(waypoint.LocomotiveId, state);
        }

        private bool TryBeginWaitingTrainPass(ManagedWaypoint wp)
        {
            if (wp.WaitMode != ManagedWaypoint.WaitType.TrainPass)
                return false;

            string label = "approaching/overtaking train";
            if (!string.IsNullOrEmpty(wp.WaitForTrainLocoId) && TrainController.Shared.TryGetCarForId(wp.WaitForTrainLocoId, out Car target) && target != null)
                label = target.Ident.ToString();

            _trainPassStateByWpId[wp.Id] = new TrainPassTracker();
            wp.StatusLabel = $"Waiting for {label} to pass";
            wp.CurrentlyWaiting = true;
            ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} waiting for {label} to pass");
            WaypointQueueController.Shared.UpdateWaypoint(wp);
            return true;
        }

        private bool TryEndWaitingTrainPass(ManagedWaypoint wp)
        {
            BaseLocomotive myLoco = wp?.Locomotive;
            TrainController controller = TrainController.Shared;
            if (myLoco == null || controller == null)
            {
                _trainPassStateByWpId.Remove(wp.Id);
                wp.FinishWaiting();
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                return true;
            }

            if (!_trainPassStateByWpId.TryGetValue(wp.Id, out TrainPassTracker tracker))
            {
                tracker = new TrainPassTracker();
                _trainPassStateByWpId[wp.Id] = tracker;
            }

            List<Car> myConsist = [.. myLoco.EnumerateCoupled()];
            HashSet<Car> mySet = [.. myConsist];

            // Phase 2: locked onto a passing train — wait until its ENTIRE consist (tail car included) clears us
            if (!string.IsNullOrEmpty(tracker.PassingLocoId))
            {
                if (!controller.TryGetCarForId(tracker.PassingLocoId, out Car passingCar)
                    || passingCar == null || passingCar.IsInBardo || mySet.Contains(passingCar))
                {
                    ModLocator.Loader.Log($"Loco {myLoco.Ident}: tracked passing train no longer present; resuming.");
                    _trainPassStateByWpId.Remove(wp.Id);
                    _lastWaitLabelUpdateByWpId.Remove(wp.Id);
                    wp.FinishWaiting();
                    WaypointQueueController.Shared.UpdateWaypoint(wp);
                    return true;
                }

                List<Car> otherConsist = [.. passingCar.EnumerateCoupled()];
                float nearestDist = MinHorizontalConsistDistance(myConsist, otherConsist);
                if (nearestDist < tracker.MinNearestCarDist)
                {
                    tracker.MinNearestCarDist = nearestDist;
                }

                float clearTarget = Mathf.Max(tracker.MinNearestCarDist + TrainPassClearDeltaMeters, TrainPassClearDeltaMeters);
                if (nearestDist >= clearTarget)
                {
                    ModLocator.Loader.Log($"Loco {myLoco.Ident}: {passingCar.Ident} cleared ({nearestDist:0} m); done waiting.");
                    Toast.Present($"{myLoco.DisplayName}: {passingCar.Ident} has passed — continuing", ToastPosition.Bottom);
                    _trainPassStateByWpId.Remove(wp.Id);
                    _lastWaitLabelUpdateByWpId.Remove(wp.Id);
                    wp.FinishWaiting();
                    WaypointQueueController.Shared.UpdateWaypoint(wp);
                    return true;
                }

                UpdateWaitStatusLabelThrottled(wp, $"Waiting for {passingCar.Ident} to clear ({RouteAdvisorService.FormatDistance(nearestDist)})");
                return false;
            }

            // Phase 1: waiting for specific train or any approaching/overtaking train
            if (!string.IsNullOrEmpty(wp.WaitForTrainLocoId))
            {
                if (!controller.TryGetCarForId(wp.WaitForTrainLocoId, out Car targetCar)
                    || targetCar == null || targetCar.IsInBardo || mySet.Contains(targetCar))
                {
                    ModLocator.Loader.Log($"Loco {myLoco.Ident}: target train {wp.WaitForTrainLocoId} not found; finishing wait.");
                    _trainPassStateByWpId.Remove(wp.Id);
                    _lastWaitLabelUpdateByWpId.Remove(wp.Id);
                    wp.FinishWaiting();
                    WaypointQueueController.Shared.UpdateWaypoint(wp);
                    return true;
                }

                List<Car> targetConsist = [.. targetCar.EnumerateCoupled()];
                float dist = MinHorizontalConsistDistance(myConsist, targetConsist);
                bool moving = targetConsist.Any(c => Mathf.Abs(c.velocity) > TrainPassMovingSpeedMps);

                if (dist <= TrainPassProximityMeters && moving)
                {
                    tracker.PassingLocoId = targetCar.id;
                    tracker.MinNearestCarDist = dist;
                    ModLocator.Loader.Log($"Loco {myLoco.Ident}: {targetCar.Ident} is passing ({dist:0} m)");
                    UpdateWaitStatusLabelThrottled(wp, $"Waiting for {targetCar.Ident} to clear ({RouteAdvisorService.FormatDistance(dist)})");
                    return false;
                }

                UpdateWaitStatusLabelThrottled(wp, $"Waiting for {targetCar.Ident} ({RouteAdvisorService.FormatDistance(dist)})");
                return false;
            }

            // "Any approaching / overtaking train"
            HashSet<Car> seen = [.. myConsist];
            BaseLocomotive closestApproaching = null;
            float closestApproachingDist = float.MaxValue;

            foreach (BaseLocomotive other in controller.Cars.OfType<BaseLocomotive>())
            {
                if (other == null || other.IsInBardo || other.set == null || seen.Contains(other))
                    continue;

                List<Car> otherConsist = [.. other.EnumerateCoupled()];
                seen.UnionWith(otherConsist);

                bool moving = otherConsist.Any(c => Mathf.Abs(c.velocity) > TrainPassMovingSpeedMps);
                float dist = MinHorizontalConsistDistance(myConsist, otherConsist);
                bool hadPrev = tracker.PrevDistByLocoId.TryGetValue(other.id, out float prevDist);
                tracker.PrevDistByLocoId[other.id] = dist;

                if (!moving)
                    continue;

                if (dist <= TrainPassProximityMeters)
                {
                    tracker.PassingLocoId = other.id;
                    tracker.MinNearestCarDist = dist;
                    ModLocator.Loader.Log($"Loco {myLoco.Ident}: {other.Ident} is passing ({dist:0} m)");
                    UpdateWaitStatusLabelThrottled(wp, $"Waiting for {other.Ident} to clear ({RouteAdvisorService.FormatDistance(dist)})");
                    return false;
                }

                bool approaching = hadPrev && dist < prevDist - 0.25f && dist <= TrainPassApproachMeters;
                if (approaching && dist < closestApproachingDist)
                {
                    closestApproaching = other;
                    closestApproachingDist = dist;
                }
            }

            if (closestApproaching != null)
            {
                UpdateWaitStatusLabelThrottled(wp, $"Waiting for {closestApproaching.Ident} ({RouteAdvisorService.FormatDistance(closestApproachingDist)})");
            }
            else
            {
                UpdateWaitStatusLabelThrottled(wp, "Waiting for approaching/overtaking train");
            }
            return false;
        }

        private static float MinHorizontalConsistDistance(List<Car> consistA, List<Car> consistB)
        {
            float bestSqr = float.MaxValue;
            foreach (Car a in consistA)
            {
                if (a == null) continue;
                Vector3 pa = a.GetCenterPosition();
                foreach (Car b in consistB)
                {
                    if (b == null) continue;
                    Vector3 pb = b.GetCenterPosition();
                    float dx = pa.x - pb.x;
                    float dz = pa.z - pb.z;
                    float sqr = dx * dx + dz * dz;
                    if (sqr < bestSqr)
                        bestSqr = sqr;
                }
            }
            return bestSqr == float.MaxValue ? float.MaxValue : Mathf.Sqrt(bestSqr);
        }

        private bool TryBeginWaitingUntilMorningOrTomorrow(ManagedWaypoint wp)
        {
            if (wp.WaitMode != ManagedWaypoint.WaitType.UntilMorning && wp.WaitMode != ManagedWaypoint.WaitType.UntilTomorrow)
                return false;

            GameDateTime now = TimeWeather.Now;
            GameDateTime target;
            string label;
            if (wp.WaitMode == ManagedWaypoint.WaitType.UntilTomorrow)
            {
                target = new GameDateTime(now.Day + 1, 0);
                label = "Waiting until tomorrow (00:00)";
            }
            else
            {
                int serveHour = StateManager.Shared?.Storage?.InterchangeServeHour ?? 6;
                target = new GameDateTime(now.Day, 0).AddingMinutes(serveHour * 60);
                if (target.TotalSeconds <= now.TotalSeconds)
                {
                    target = new GameDateTime(now.Day + 1, 0).AddingMinutes(serveHour * 60);
                }
                label = $"Waiting until {serveHour:00}:00";
            }

            wp.WaitUntilGameTotalSeconds = target.TotalSeconds;
            wp.StatusLabel = label;
            wp.CurrentlyWaiting = true;
            ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident}: {label} ({target})");
            WaypointQueueController.Shared.UpdateWaypoint(wp);
            return true;
        }

        private bool TryBeginWaitingLoad(ManagedWaypoint wp)
        {
            if (wp.WaitMode != ManagedWaypoint.WaitType.CarsLoaded && wp.WaitMode != ManagedWaypoint.WaitType.CarsUnloaded)
                return false;

            bool unloading = wp.WaitMode == ManagedWaypoint.WaitType.CarsUnloaded;
            var load = MowAndLoadService.MeasureLoads(wp.Locomotive);
            if (load.Total == 0 || (unloading ? load.AllEmpty : load.AllFull))
                return false;

            _loadWaitStateByWpId[wp.Id] = (load.TotalFill, TimeWeather.Now.TotalSeconds);
            wp.StatusLabel = $"{(unloading ? "Unloading" : "Loading")} ({MowAndLoadService.FormatLoadProgress(wp.Locomotive, unloading)})";
            wp.CurrentlyWaiting = true;
            ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} waiting until {(unloading ? "unloaded" : "loaded")} ({load.Total} loadable car(s))");
            WaypointQueueController.Shared.UpdateWaypoint(wp);
            return true;
        }

        private bool TryBeginWaitingRepaired(ManagedWaypoint wp)
        {
            if (wp.WaitMode != ManagedWaypoint.WaitType.CarsRepaired)
                return false;

            var progress = MowAndLoadService.MeasureRepairs(wp.Locomotive);
            if (progress.AllRepaired)
                return false;

            if (!MowAndLoadService.IsOnRepairTrack(wp.Locomotive))
            {
                throw new WaypointProcessingException("Not on a repair track", wp);
            }

            _repairWaitStateByWpId[wp.Id] = (progress.ConditionSum, TimeWeather.Now.TotalSeconds);
            wp.StatusLabel = $"Repairing ({progress.Repaired}/{progress.Total})";
            wp.CurrentlyWaiting = true;
            ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} waiting until repaired ({progress.Repaired}/{progress.Total})");
            WaypointQueueController.Shared.UpdateWaypoint(wp);
            return true;
        }

        private bool TryBeginWaitingMowWork(ManagedWaypoint wp)
        {
            if (wp.WaitMode != ManagedWaypoint.WaitType.MowWorkDone)
                return false;

            if (!MowAndLoadService.HasWorkCars(wp.Locomotive))
            {
                ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} has no MoW work cars coupled; skipping Wait until MoW work done");
                return false;
            }

            var eval = MowAndLoadService.EvaluateWorkCars(wp.Locomotive);
            if (eval.Kind == MowAndLoadService.MowWorkStatusKind.Disabled)
            {
                MowAndLoadService.ApplyWorkCarOrder(wp.Locomotive, ManagedWaypoint.MowWorkCarAction.Enable, wp.MowMaintainToClass);
            }

            _mowWaitStartedAtByWpId[wp.Id] = Time.realtimeSinceStartup;
            wp.StatusLabel = "MoW: Starting work...";
            wp.CurrentlyWaiting = true;
            ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} waiting until MoW work finishes in range");
            WaypointQueueController.Shared.UpdateWaypoint(wp);
            return true;
        }

        private bool TryBeginWaitingBrakePipeCharged(ManagedWaypoint wp)
        {
            if (wp.WaitMode != ManagedWaypoint.WaitType.BrakePipeCharged)
                return false;
            int targetPsi = Mathf.Clamp(wp.WaitBrakePipePsi, 40, 90);
            float minPsi = carService.GetMinimumBrakePipePsi(wp.Locomotive);
            if (minPsi >= targetPsi)
                return false;
            wp.StatusLabel = $"Charging air ({minPsi:0} / {targetPsi} psi)";
            wp.CurrentlyWaiting = true;
            ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} waiting for brake pipe to charge ({minPsi:0}/{targetPsi} psi)");
            WaypointQueueController.Shared.UpdateWaypoint(wp);
            return true;
        }

        private bool TryBeginWaitingConductorTrainPass(ManagedWaypoint wp)
        {
            if (wp.WaitMode != ManagedWaypoint.WaitType.ConductorTrainPass)
                return false;
            if (!ConductorBridge.IsConductorLoaded)
                return false;

            string label = "any Conductor train";
            if (!string.IsNullOrEmpty(wp.WaitForConductorLocoId) && TrainController.Shared.TryGetCarForId(wp.WaitForConductorLocoId, out Car target))
                label = target.Ident.ToString();

            _conductorPassStateByWpId.Remove(wp.Id);
            wp.StatusLabel = $"Waiting for {label} to pass";
            wp.CurrentlyWaiting = true;
            ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} waiting for {label} to pass");
            WaypointQueueController.Shared.UpdateWaypoint(wp);
            return true;
        }

        private bool HasConductorTrainPassed(ManagedWaypoint wp)
        {
            if (!ConductorBridge.IsConductorLoaded || wp?.Locomotive == null)
                return true;

            Vector3 myPos = Graph.Shared.GetPosition(wp.Locomotive.LocationF);
            List<BaseLocomotive> candidates = [];

            if (!string.IsNullOrEmpty(wp.WaitForConductorLocoId))
            {
                if (TrainController.Shared.TryGetCarForId(wp.WaitForConductorLocoId, out Car c) && c is BaseLocomotive target && !target.IsInBardo && ConductorBridge.IsConductorRunning(target))
                    candidates.Add(target);
                else
                    return true; // Chosen Conductor train is no longer running
            }
            else
            {
                candidates = ConductorBridge.GetAllConductedLocomotives().Where(l => l.id != wp.Locomotive.id).ToList();
                if (candidates.Count == 0)
                    return true;
            }

            const float ApproachRadius = 700f;
            const float ClearDistanceDelta = 180f;

            if (_conductorPassStateByWpId.TryGetValue(wp.Id, out var tracked))
            {
                BaseLocomotive seen = candidates.FirstOrDefault(l => l.id == tracked.seenLocoId);
                if (seen == null)
                    return true;
                float dist = Vector3.Distance(myPos, Graph.Shared.GetPosition(seen.LocationF));
                if (dist < tracked.minDist)
                {
                    _conductorPassStateByWpId[wp.Id] = (seen.id, dist);
                    return false;
                }
                // Once the Conductor train has come close and then moved 180 m past its closest point, it has passed!
                return dist >= tracked.minDist + ClearDistanceDelta;
            }

            foreach (var cand in candidates)
            {
                float dist = Vector3.Distance(myPos, Graph.Shared.GetPosition(cand.LocationF));
                if (dist <= ApproachRadius)
                {
                    _conductorPassStateByWpId[wp.Id] = (cand.id, dist);
                    break;
                }
            }
            return false;
        }

        private bool TryBeginWaitingDuration(ManagedWaypoint wp)
        {
            if (wp.WaitMode == ManagedWaypoint.WaitType.Duration && wp.WaitForDurationMinutes > 0)
            {
                GameDateTime waitUntilTime = TimeWeather.Now.AddingMinutes(wp.WaitForDurationMinutes);
                wp.StatusLabel = "Waiting before continuing";
                wp.WaitUntilGameTotalSeconds = waitUntilTime.TotalSeconds;
                wp.CurrentlyWaiting = true;
                ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} waiting {wp.WaitForDurationMinutes}m until {waitUntilTime}");
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                return true;
            }
            return false;
        }

        private bool TryBeginWaitingUntilTime(ManagedWaypoint wp)
        {
            if (wp.WaitMode == ManagedWaypoint.WaitType.SpecificTime)
            {
                if (TimetableReader.TryParseTime(wp.WaitUntilTimeString, out TimetableTime time))
                {
                    wp.SetWaitUntilByMinutes(time.Minutes, out GameDateTime waitUntilTime);
                    var locoState = WaypointQueue.State.ModStateManager.Shared?.GetLocoWaypointState(wp.LocomotiveId);
                    if (locoState != null && locoState.RepeatQueue && waitUntilTime.TotalSeconds <= TimeWeather.Now.TotalSeconds)
                    {
                        waitUntilTime = new GameDateTime(TimeWeather.Now.Day + 1, 0).AddingMinutes(time.Minutes);
                        wp.WaitUntilGameTotalSeconds = waitUntilTime.TotalSeconds;
                    }
                    wp.StatusLabel = $"Waiting until {wp.WaitUntilTimeString}";
                    wp.CurrentlyWaiting = true;
                    ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} waiting until {waitUntilTime}");
                    WaypointQueueController.Shared.UpdateWaypoint(wp);
                    return true;
                }
                else
                {
                    ModLocator.Loader.LogError($"Error parsing time: \"{wp.WaitUntilTimeString}\"");
                    Toast.Present("Waypoint wait time must be in HH:MM 24-hour format.");
                    return false;
                }
            }
            return false;
        }

        private bool TryBeginWaitingUntilCarsNotSpotted(ManagedWaypoint wp)
        {
            if (wp.WaitMode == ManagedWaypoint.WaitType.CarsNotSpotted)
            {
                wp.StatusLabel = $"Waiting until cars are not spotted";
                wp.CurrentlyWaiting = true;
                ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} waiting until cars are not spotted");
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                return true;
            }
            return false;
        }

        private bool OrderClearBeyondWaypoint(ManagedWaypoint waypoint, AutoEngineerOrdersHelper ordersHelper)
        {
            waypoint.StopAtWaypoint = true;
            waypoint.HasMovedPastWaypoint = true;

            ModLocator.Loader.Log($"Beginning order to clear {waypoint.Locomotive.Ident} train past the waypoint");
            (_, Location furthestCarLocation) = carService.GetTrainEndLocations(waypoint.Locomotive, waypoint.Location, out _, out _, out _, out _, out _);

            float totalTrainLength = GetTrainLength(waypoint.Locomotive as BaseLocomotive);

            Location orientedLocation = Graph.Shared.LocationOrientedToward(waypoint.Location, furthestCarLocation);
            Location locationToMove;

            try
            {
                locationToMove = Graph.Shared.LocationByMoving(orientedLocation, -totalTrainLength, checkSwitchAgainstMovement: false, stopAtEndOfTrack: false);
                locationToMove.AssertValid();
            }
            catch (Exception e)
            {
                WaypointQueueController.Shared.UpdateWaypoint(waypoint);
                throw new WaypointProcessingException($"{waypoint.Locomotive.Ident} cannot fit train past the waypoint", waypoint, e);
            }

            waypoint.StatusLabel = "Sending train past waypoint";
            waypoint.OverwriteLocation(locationToMove);
            WaypointQueueController.Shared.UpdateWaypoint(waypoint);

            ModLocator.Loader.Log($"Sending train of {waypoint.Locomotive.Ident} to {locationToMove} past the waypoint");
            autoEngineerService.SendToWaypoint(ordersHelper, locationToMove);
            return true;
        }

        private float GetTrainLength(BaseLocomotive locomotive)
        {
            return AutoEngineerPlanner.CalculateTotalLength(carService.EnumerateCoupled(locomotive));
        }

        private void ResolveBrakeSystemOnCouple(ManagedWaypoint waypoint)
        {
            if (!waypoint.IsCoupling) return;
            ModLocator.Loader.LogDebug($"Resolving coupling orders for loco {waypoint.Locomotive.Ident}");
            foreach (Car car in carService.EnumerateCoupled(waypoint.Locomotive))
            {
                if (waypoint.ConnectAirOnCouple)
                {
                    carService.ConnectAir(car);
                }

                if (waypoint.ReleaseHandbrakesOnCouple)
                {
                    car.SetHandbrake(false);
                }
            }
            carService.UpdateCarsForAE(waypoint.Locomotive);
        }

        private void ResolvePostCouplingCut(ManagedWaypoint waypoint)
        {
            if (!waypoint.TryResolveCoupleToCar(out Car carCoupledTo))
            {
                throw new UncouplingException($"Cannot perform post coupling cut due to unresolvable CoupledToCarId {waypoint.CoupleToCarId}", waypoint);
            }

            // Take active cut not allowed for pickups or dropoffs
            waypoint.TakeUncoupledCarsAsActiveCut = false;

            bool isPickup = waypoint.PostCouplingCutMode == ManagedWaypoint.PostCoupleCutType.Pickup;

            List<Car> carsToCut = [];
            if (waypoint.WillUncoupleByCount)
            {
                carsToCut = uncouplingService.FindPickupOrDropoffByCount(waypoint, carCoupledTo);
                if (carsToCut.Count == 0)
                {
                    string message = $"Waypoint for {waypoint.Locomotive.Ident} was configured to perform a post-coupling cut by count with {waypoint.NumberOfCarsToCut} cars to cut, but since no cars can be cut it will remain coupled to all cars.";
                    Console.Log(message);
                    ModLocator.Loader.Log(message);
                    ModLocator.Loader.Log($"Waypoint was: {waypoint}");
                    return;
                }
            }
            if (waypoint.WillUncoupleKeepCount)
            {
                carsToCut = isPickup
                    ? uncouplingService.FindPickupOrDropoffByCount(waypoint, carCoupledTo)
                    : uncouplingService.FindDropoffKeepCount(waypoint, carCoupledTo);
                if (carsToCut.Count == 0)
                {
                    string message = $"Waypoint for {waypoint.Locomotive.Ident} was configured to keep {waypoint.NumberOfCarsToCut} car(s), leaving no cars to cut.";
                    Console.Log(message);
                    ModLocator.Loader.Log(message);
                    return;
                }
            }
            if (waypoint.WillUncoupleByDestination && !string.IsNullOrEmpty(waypoint.UncoupleDestinationId))
            {
                carsToCut = isPickup
                    ? uncouplingService.FindPickupByDestination(waypoint, carCoupledTo)
                    : uncouplingService.FindDropoffByDestination(waypoint, carCoupledTo);
            }

            if (waypoint.WillUncoupleBySpecificCar)
            {
                carsToCut = isPickup
                    ? uncouplingService.FindPickupBySpecificCar(waypoint, carCoupledTo)
                    : uncouplingService.FindDropoffBySpecificCar(waypoint, carCoupledTo);
            }

            if (waypoint.WillUncoupleAllExceptLocomotives || waypoint.WillUncoupleAllFrontCars || waypoint.WillUncoupleAllRearCars)
            {
                carsToCut = isPickup
                    ? uncouplingService.FindPickupAllExceptLocomotives(waypoint, carCoupledTo)
                    : uncouplingService.FindDropoffAllExceptLocomotives(waypoint, carCoupledTo);

                if (carsToCut.Count == 0 && isPickup)
                {
                    ModLocator.Loader.Log($"Pickup all except locomotives found zero cars to cut.");
                    return;
                }
            }

            if (waypoint.WillUncoupleByOpsPositionStatus || waypoint.WillUncoupleByLoadStatus)
            {
                carsToCut = isPickup
                    ? uncouplingService.FindPickupByWaybillStatus(waypoint, carCoupledTo)
                    : uncouplingService.FindDropoffByWaybillStatus(waypoint, carCoupledTo);
            }

            if (isPickup && carsToCut.Count == 0)
            {
                string message = $"Waypoint for {waypoint.Locomotive.Ident} was configured to perform a post-coupling cut, but since no cars can be cut it will remain coupled to all cars.";
                Console.Log(message);
                ModLocator.Loader.Log(message);
                ModLocator.Loader.Log($"Waypoint was: {waypoint}");
                return;
            }

            uncouplingService.PerformCut(carsToCut, waypoint);
            if (carsToCut.Count > 0)
            {
                RecordCutCarForWaypoint(waypoint, carsToCut.Last().id);
            }
        }

        private void ResolveUncouplingOrders(ManagedWaypoint waypoint)
        {
            ModLocator.Loader.Log($"Resolving uncoupling orders for {waypoint.Locomotive.Ident}");
            List<Car> carsToCut = [];
            if (waypoint.WillUncoupleByCount && waypoint.NumberOfCarsToCut > 0)
            {
                carsToCut = uncouplingService.FindCutByCount(waypoint);
            }

            if (waypoint.WillUncoupleKeepCount)
            {
                carsToCut = uncouplingService.FindCutKeepCount(waypoint);
                if (carsToCut.Count == 0)
                {
                    ModLocator.Loader.Log($"{waypoint.Locomotive.Ident} keep-count cut ({waypoint.NumberOfCarsToCut}) leaves 0 cars to cut; continuing without uncoupling.");
                    return;
                }
            }

            if (waypoint.WillUncoupleByDestination && !string.IsNullOrEmpty(waypoint.UncoupleDestinationId))
            {
                carsToCut = uncouplingService.FindCutByDestination(waypoint);
            }

            if (waypoint.WillUncoupleBySpecificCar)
            {
                carsToCut = uncouplingService.FindCutBySpecificCar(waypoint);
            }

            if (waypoint.WillUncoupleAllExceptLocomotives)
            {
                Car sampleCutCar = waypoint.Locomotive.EnumerateCoupled().FirstOrDefault(SmartSwitchingService.IsFreightOrPassengerCar);
                uncouplingService.UncoupleAllExceptLocomotives(waypoint);
                if (sampleCutCar != null)
                {
                    RecordCutCarForWaypoint(waypoint, sampleCutCar.id);
                }
                return;
            }

            if (waypoint.WillUncoupleAllFrontCars || waypoint.WillUncoupleAllRearCars)
            {
                bool cutFront = waypoint.WillUncoupleAllFrontCars;
                carsToCut = uncouplingService.FindCutAllOnSide(waypoint, cutFront);
                if (carsToCut.Count == 0)
                {
                    throw new UncouplingException($"No cars in {(cutFront ? "front of" : "rear of")} {waypoint.Locomotive.Ident} to cut.", waypoint);
                }
            }

            if (waypoint.WillUncoupleByOpsPositionStatus || waypoint.WillUncoupleByLoadStatus)
            {
                carsToCut = uncouplingService.FindCutByWaybillStatus(waypoint);
            }

            uncouplingService.PerformCut(carsToCut, waypoint);
            if (carsToCut.Count > 0)
            {
                RecordCutCarForWaypoint(waypoint, carsToCut.Last().id);
            }
        }

        internal void ApplyTimetableSymbolIfRequested(ManagedWaypoint waypoint)
        {
            if (String.IsNullOrEmpty(waypoint.TimetableSymbol)) return;

            string crewId = waypoint.Locomotive?.trainCrewId;

            if (string.IsNullOrEmpty(crewId))
            {
                var ident = (waypoint.Locomotive != null)
                    ? waypoint.Locomotive.Ident.ToString()
                    : "This locomotive";

                ModalAlertController.Present(
                    "No crew assigned to train",
                    $"{ident} has no crew. Assign a crew to use timetable symbols.",
                    new (bool, string)[] { (true, "OK") },
                    _ => { }
                );
                return;
            }

            if (waypoint.TimetableSymbol == RemoveTrainSymbolString)
            {
                waypoint.TimetableSymbol = null;
            }

            StateManager.ApplyLocal(new RequestSetTrainCrewTimetableSymbol(crewId, waypoint.TimetableSymbol));
            ModLocator.Loader.Log($"[Timetable] {(waypoint.TimetableSymbol ?? "None")} for {waypoint.Locomotive.Ident}");
        }
    }
}
