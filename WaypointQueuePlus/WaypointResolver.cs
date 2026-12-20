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
        private readonly Dictionary<string, float> _lastPsiLabelUpdateByWpId = [];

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

            ApplyTimetableSymbolIfRequested(wp);

            // ModLocator.Loader.LogDebug($"Trying to handle unresolved waypoint for {wp.Locomotive.Ident}:\n {wp.ToString()}");
            if (!wp.StopAtWaypoint)
            {
                if (wp.MoveTrainPastWaypoint)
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

            if (wp.MoveTrainPastWaypoint)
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

        private void ResolveChangeMaxSpeed(ManagedWaypoint wp)
        {
            var ordersHelper = autoEngineerService.GetOrdersHelper(wp.Locomotive);
            int maxSpeedToSet = Mathf.Clamp(wp.MaxSpeedForChange, 0, 45);
            ordersHelper.SetOrdersValue(null, null, maxSpeedMph: maxSpeedToSet, null, null);
        }

        public bool CleanupBeforeRemovingWaypoint(ManagedWaypoint wp)
        {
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
            if (wp.WillRefuel && !wp.CurrentlyRefueling && !wp.HasAnyCouplingOrders && !wp.MoveTrainPastWaypoint)
            {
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

            // Can't check refueling progress if locomotive is still moving
            if (Mathf.Floor(wp.Locomotive.VelocityMphAbs) > 0)
            {
                return false;
            }

            // Check if done refueling
            if (wp.CurrentlyRefueling)
            {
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
            if (_refuelRetryAttemptsByLocoId.TryGetValue(currentRefuelLoco.id, out int attempts))
            {
                _refuelRetryAttemptsByLocoId[currentRefuelLoco.id] = attempts + 1;
            }
            else
            {
                _refuelRetryAttemptsByLocoId[currentRefuelLoco.id] = 1;
            }
            _timeSpentWaitingForRefuel.Remove(currentRefuelLoco.id);

            int maxSpeed = wp.MaxSpeedAfterRefueling;
            if (maxSpeed == 0) maxSpeed = 35;
            ordersHelper.SetOrdersValue(null, null, maxSpeedMph: maxSpeed, null, null);

            wp.RefuelLoaderAnimated = false;
            wp.RepositioningToRetryRefuel = true;
            refuelService.SetCarLoaderSequencerWantsLoading(wp, false);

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
                    wp.ClearWaiting();
                    WaypointQueueController.Shared.UpdateWaypoint(wp);
                    return true;
                }
                else
                {
                    return false;
                }
            }

            if (wp.WaitMode == ManagedWaypoint.WaitType.BrakePipeCharged)
            {
                float minPsi = carService.GetMinimumBrakePipePsi(wp.Locomotive);
                int targetPsi = Mathf.Clamp(wp.WaitBrakePipePsi, 40, 90);
                if (minPsi >= targetPsi)
                {
                    ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} brake pipe charged ({minPsi:0}/{targetPsi} psi)");
                    _lastPsiLabelUpdateByWpId.Remove(wp.Id);
                    wp.ClearWaiting();
                    WaypointQueueController.Shared.UpdateWaypoint(wp);
                    return true;
                }

                float now = Time.realtimeSinceStartup;
                if (!_lastPsiLabelUpdateByWpId.TryGetValue(wp.Id, out float last) || now - last >= 1.5f)
                {
                    _lastPsiLabelUpdateByWpId[wp.Id] = now;
                    wp.StatusLabel = $"Charging air ({minPsi:0} / {targetPsi} psi)";
                    WaypointQueueController.Shared.UpdateWaypoint(wp);
                }
                return false;
            }

            if (wp.WaitMode == ManagedWaypoint.WaitType.ConductorTrainPass)
            {
                if (HasConductorTrainPassed(wp))
                {
                    ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} done waiting for Conductor train");
                    _conductorPassStateByWpId.Remove(wp.Id);
                    wp.ClearWaiting();
                    WaypointQueueController.Shared.UpdateWaypoint(wp);
                    return true;
                }
                return false;
            }

            if (TimeWeather.Now.TotalSeconds >= wp.WaitUntilGameTotalSeconds)
            {
                ModLocator.Loader.Log($"Loco {wp.Locomotive.Ident} done waiting");
                wp.ClearWaiting();
                WaypointQueueController.Shared.UpdateWaypoint(wp);
                return true;
            }
            //Loader.LogDebug($"Loco {wp.Locomotive.Ident} still waiting");
            return false;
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
            return wp.WillWait && (
                TryBeginWaitingDuration(wp)
                || TryBeginWaitingUntilTime(wp)
                || TryBeginWaitingUntilCarsNotSpotted(wp)
                || TryBeginWaitingBrakePipeCharged(wp)
                || TryBeginWaitingConductorTrainPass(wp));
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
                    wp.StatusLabel = "Waiting before continuing";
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
            waypoint.MoveTrainPastWaypoint = false;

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

            if (waypoint.WillUncoupleAllExceptLocomotives)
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
        }

        private void ResolveUncouplingOrders(ManagedWaypoint waypoint)
        {
            ModLocator.Loader.Log($"Resolving uncoupling orders for {waypoint.Locomotive.Ident}");
            List<Car> carsToCut = [];
            if (waypoint.WillUncoupleByCount && waypoint.NumberOfCarsToCut > 0)
            {
                carsToCut = uncouplingService.FindCutByCount(waypoint);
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
                uncouplingService.UncoupleAllExceptLocomotives(waypoint);
                return;
            }

            if (waypoint.WillUncoupleByOpsPositionStatus || waypoint.WillUncoupleByLoadStatus)
            {
                carsToCut = uncouplingService.FindCutByWaybillStatus(waypoint);
            }

            uncouplingService.PerformCut(carsToCut, waypoint);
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
