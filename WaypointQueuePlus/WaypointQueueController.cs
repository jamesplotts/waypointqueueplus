using Game;
using Game.Events;
using Game.Messages;
using Game.State;
using HarmonyLib;
using Model;
using Model.AI;
using Model.AI.Waypoints;
using Network;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Track;
using Track.Search;
using UI.EngineControls;
using UI.Waypoints;
using UnityEngine;
using WaypointQueue.Model;
using WaypointQueue.Services;
using WaypointQueue.State;
using WaypointQueue.UI;

namespace WaypointQueue
{
    [HarmonyPatch]
    public class WaypointQueueController : MonoBehaviour
    {
        private Coroutine _coroutine;

        private WaypointResolver _waypointResolver;
        private RefuelService _refuelService;
        private ICarService _carService;
        private AutoEngineerService _autoEngineerService;
        private RouteAdvisorService _routeAdvisorService;
        private ConductorMeetService _conductorMeetService;
        private QueueHistoryService _historyService;
        private SmartSignalService _smartSignalService;
        private StuckWatchdogService _stuckWatchdog;
        private QueueUndoService _undoService;

        private static WaypointQueueController _shared;

        public static WaypointQueueController Shared
        {
            get
            {
                if (_shared == null)
                {
                    _shared = FindAnyObjectByType<WaypointQueueController>();
                }
                return _shared;
            }
        }

        public static float WaypointTickInterval = 0.5f;
        private readonly Dictionary<string, float> _timeSinceLastRerouteByLocoId = [];
        private readonly Queue<string> _rerouteRequestLocoIdQueue = [];
        private readonly HashSet<string> _pendingRouteOccupancyCheck = [];
        private readonly HashSet<string> _rerouteRetriedForOccupancy = [];
        private readonly Dictionary<string, float> _suppressRouteMessagesUntilByLocoId = [];
        private readonly Dictionary<string, float> _lapStartTimeByLocoId = [];
        private readonly HashSet<string> _pendingBackOffRecoupleByLocoId = [];
        private readonly HashSet<string> _awaitingBackOffFinishByLocoId = [];
        private readonly HashSet<string> _backOffAttemptedWpIds = [];
        private readonly Dictionary<string, int> _lastNonZeroSpeedByLocoId = [];

        internal int GetPreferredSpeedMph(string locoId)
        {
            return !string.IsNullOrEmpty(locoId) && _lastNonZeroSpeedByLocoId.TryGetValue(locoId, out int mph) && mph > 0
                ? mph
                : 35;
        }

        private void EnsureNonZeroWaypointSpeed(BaseLocomotive loco, AutoEngineerOrdersHelper ordersHelper, bool notify = false)
        {
            if (loco == null || !loco.HasFuel) return;
            if (ordersHelper.Orders.Mode == AutoEngineerMode.Waypoint && ordersHelper.Orders.MaxSpeedMph == 0)
            {
                int restoreMph = GetPreferredSpeedMph(loco.id);
                ordersHelper.SetOrdersValue(AutoEngineerMode.Waypoint, null, maxSpeedMph: restoreMph, null, null);
                ModLocator.Loader.Log($"WQP: restored {loco.Ident} max speed from 0 to {restoreMph} mph");
                if (notify)
                {
                    global::UI.Common.Toast.Present($"{loco.Ident}: restored max speed to {restoreMph} mph");
                }
            }
        }

        private static bool IsSittingAgainstTargetCar(BaseLocomotive loco, Car targetCar, float thresholdMeters = 3.0f)
        {
            if (loco == null || targetCar == null || Graph.Shared == null)
                return false;

            try
            {
                List<Car> consist = [.. loco.EnumerateCoupled(Car.LogicalEnd.A)];
                if (consist.Count == 0 || consist.Contains(targetCar))
                    return false;

                var view = Graph.Shared.Current;
                List<Vector3> ownOpenEnds = [];
                Car first = consist[0];
                Car last = consist[consist.Count - 1];
                foreach (var (car, lEnd) in new[] { (first, Car.LogicalEnd.A), (last, Car.LogicalEnd.B) })
                {
                    if (!car[lEnd].IsCoupled)
                        ownOpenEnds.Add(Graph.Shared.GetPosition(PosedWaypoint.CouplerMark(view, car, car.LogicalToEnd(lEnd))));
                }
                if (ownOpenEnds.Count == 0) return false;

                foreach (Car.End tEnd in new[] { Car.End.F, Car.End.R })
                {
                    if (targetCar[targetCar.EndToLogical(tEnd)].IsCoupled)
                        continue;
                    Vector3 targetPos = Graph.Shared.GetPosition(PosedWaypoint.CouplerMark(view, targetCar, tEnd));
                    foreach (Vector3 ownPos in ownOpenEnds)
                    {
                        if (Vector3.Distance(ownPos, targetPos) <= thresholdMeters)
                            return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private sealed class QueueClipboardData
        {
            public string SourceLabel;
            public List<KeyValue.Runtime.Value> WaypointValues = [];
            public bool RepeatQueue;
            public int RepeatMaxLaps;
            public string RepeatUntilTimeString = "";
            public string ChainRouteId = "";
            public bool? SmartSignals;
            public LocoPriority Priority = LocoPriority.Manifest;
        }

        private QueueClipboardData _clipboard;

        public bool HasClipboardQueue => _clipboard != null && _clipboard.WaypointValues.Count > 0;
        public string ClipboardSummary => HasClipboardQueue
            ? $"{_clipboard.WaypointValues.Count} from {_clipboard.SourceLabel}"
            : "";

        private void Awake()
        {
            _waypointResolver = ModLocator.ServiceProvider.GetService<WaypointResolver>();
            _refuelService = ModLocator.ServiceProvider.GetService<RefuelService>();
            _carService = ModLocator.ServiceProvider.GetService<ICarService>();
            _autoEngineerService = ModLocator.ServiceProvider.GetService<AutoEngineerService>();
            _routeAdvisorService = ModLocator.ServiceProvider.GetService<RouteAdvisorService>();
            _conductorMeetService = ModLocator.ServiceProvider.GetService<ConductorMeetService>();
            _historyService = ModLocator.ServiceProvider.GetService<QueueHistoryService>();
            _smartSignalService = ModLocator.ServiceProvider.GetService<SmartSignalService>();
            _stuckWatchdog = ModLocator.ServiceProvider.GetService<StuckWatchdogService>();
            _undoService = ModLocator.ServiceProvider.GetService<QueueUndoService>();
        }

        protected void OnEnable()
        {
            EventBus.Subscribe<MapWillUnloadEvent>(this, OnMapWillUnload);
        }

        protected void OnDisable()
        {
            EventBus.Unsubscribe(this);
        }

        private void OnMapWillUnload(MapWillUnloadEvent @event)
        {
            if (_coroutine != null)
            {
                ModLocator.Loader.LogDebug($"OnMapWillUnload stopping coroutine in WaypointQueueController OnMapWillUnload");
                StopCoroutine(_coroutine);
                _coroutine = null;
            }
            _routeAdvisorService?.ClearAll();
            _conductorMeetService?.ClearAll();
            _historyService?.ClearAll();
            _smartSignalService?.ClearAll();
            _stuckWatchdog?.ClearAll();
            _undoService?.ClearAll();
            HeadlightAutomationService.ClearAll();
            _waypointResolver?.ClearRuntimeState();
            _pendingRouteOccupancyCheck.Clear();
            _rerouteRetriedForOccupancy.Clear();
            _suppressRouteMessagesUntilByLocoId.Clear();
            _lapStartTimeByLocoId.Clear();
            _pendingBackOffRecoupleByLocoId.Clear();
            _awaitingBackOffFinishByLocoId.Clear();
            _backOffAttemptedWpIds.Clear();
            _lastNonZeroSpeedByLocoId.Clear();
            _clipboard = null;
            _timeSinceLastRerouteByLocoId.Clear();
            _rerouteRequestLocoIdQueue.Clear();
            WaypointWindow.ClearStaticCaches();
            ConsistSilhouettes.Reset();
            ConsistForecastService.InvalidateCache();
            PassengerService.ResetCache();
            ConductorBridge.ResetCache();
        }

        private IEnumerator Ticker()
        {
            WaitForSeconds t = new(WaypointTickInterval);
            while (true)
            {
                yield return t;
                Tick();
            }
        }

        private void Tick()
        {
            try
            {
                using (StateManager.TransactionScope())
                {
                    DoQueueTickUpdate();
                    HandleDelayedBleedAir();
                    HandleRerouteRequestQueue();
                }
            }
            catch (Exception e)
            {
                ModLocator.Loader.LogError(e.ToString());
                ErrorModalController.Shared.ShowTickErrorModal(e.Message);
                StopCoroutine(_coroutine);
                _coroutine = null;
            }
        }

        private void DoQueueTickUpdate()
        {
            HandleLoopingRoutes();

            List<LocoWaypointState> listForRemoval = [];

            List<LocoWaypointState> statesToProcess = [.. ModStateManager.Shared.LocoWaypointStates.Values];

            foreach (LocoWaypointState entry in statesToProcess)
            {
                List<ManagedWaypoint> waypointList = entry.Waypoints;

                if (entry.Locomotive == null)
                {
                    ModLocator.Loader.LogError($"Removing orphaned queue for missing locomotive id {entry.LocomotiveId}");
                    ModStateManager.Shared.RemoveLocoWaypointState(entry.LocomotiveId);
                    continue;
                }

                // Native cooperation: never interfere with an engine Conductor is actively driving.
                if (ConductorBridge.IsActivelyConducted(entry.Locomotive))
                {
                    _stuckWatchdog?.ClearLoco(entry.Locomotive);
                    continue;
                }

                // Paused queues hold until resumed, unless the queue is already empty (clean up stale paused empty states).
                if (entry.IsPaused)
                {
                    _stuckWatchdog?.ClearLoco(entry.Locomotive);
                    if (waypointList.Count > 0)
                    {
                        continue;
                    }
                    entry.IsPaused = false;
                    if (!entry.ResumeConductorWhenDone)
                    {
                        listForRemoval.Add(entry);
                        continue;
                    }
                    ModStateManager.Shared.SaveLocoWaypointState(entry.LocomotiveId, entry);
                }

                AutoEngineerOrdersHelper ordersHelper = _autoEngineerService.GetOrdersHelper(entry.Locomotive);

                if (!_autoEngineerService.IsInWaypointMode(ordersHelper))
                {
                    _stuckWatchdog?.ClearLoco(entry.Locomotive);
                    if (entry.UnresolvedWaypoint != null)
                    {
                        entry.UnresolvedWaypoint = null;
                        ModStateManager.Shared.SaveLocoWaypointState(entry.LocomotiveId, entry);
                    }
                    continue;
                }

                if (ordersHelper.Orders.MaxSpeedMph > 0)
                {
                    _lastNonZeroSpeedByLocoId[entry.LocomotiveId] = ordersHelper.Orders.MaxSpeedMph;
                }

                // Recover if AE stalled against an adjacent uncoupled target car and zeroed MaxSpeedMph
                if (entry.UnresolvedWaypoint != null
                    && entry.UnresolvedWaypoint.IsCoupling
                    && ordersHelper.Orders.MaxSpeedMph == 0
                    && entry.Locomotive.HasFuel
                    && entry.Locomotive.IsStopped(1f)
                    && entry.UnresolvedWaypoint.TryResolveCoupleToCar(out Car stalledTarget)
                    && stalledTarget != null
                    && !entry.Locomotive.EnumerateCoupled().Contains(stalledTarget)
                    && IsSittingAgainstTargetCar(entry.Locomotive, stalledTarget, 3.5f)
                    && _backOffAttemptedWpIds.Add(entry.UnresolvedWaypoint.Id))
                {
                    EnsureNonZeroWaypointSpeed(entry.Locomotive, ordersHelper, notify: true);
                    _pendingBackOffRecoupleByLocoId.Add(entry.LocomotiveId);
                }

                // Back-off-to-recouple recovery when AE reports "Already positioned at waypoint." / blocked / stalled against an adjacent uncoupled car.
                if (_pendingBackOffRecoupleByLocoId.Remove(entry.LocomotiveId)
                    && entry.UnresolvedWaypoint != null
                    && entry.UnresolvedWaypoint.IsCoupling
                    && entry.UnresolvedWaypoint.TryResolveCoupleToCar(out Car backOffTarget))
                {
                    EnsureNonZeroWaypointSpeed(entry.Locomotive, ordersHelper);
                    if (SmartSwitchingService.TryPlanBackOff(entry.Locomotive, backOffTarget, out OrderWaypoint backOffOrder))
                    {
                        _awaitingBackOffFinishByLocoId.Add(entry.LocomotiveId);
                        entry.UnresolvedWaypoint.StatusLabel = $"Backing off to couple {backOffTarget.Ident}";
                        ModStateManager.Shared.SaveLocoWaypointState(entry.LocomotiveId, entry);
                        _autoEngineerService.SendToWaypoint(ordersHelper, backOffOrder);
                        ModLocator.Loader.Log($"WQP: {entry.Locomotive.Ident} stands against {backOffTarget.Ident}; backing off 6 m to re-couple");
                        continue;
                    }
                }

                if (_awaitingBackOffFinishByLocoId.Contains(entry.LocomotiveId))
                {
                    if (!_autoEngineerService.HasActiveWaypoint(ordersHelper) && entry.Locomotive.IsStopped(1f))
                    {
                        _awaitingBackOffFinishByLocoId.Remove(entry.LocomotiveId);
                        EnsureNonZeroWaypointSpeed(entry.Locomotive, ordersHelper);
                        if (entry.Waypoints.Count > 0)
                        {
                            SendToFirstWaypoint(entry, ordersHelper);
                        }
                    }
                    continue;
                }

                // Only run WQP yield/reroute logic when WQP actually owns the active AE order
                // (not while another mod like Runaround or Refuel is driving an active waypoint).
                bool wqpOwnsActiveOrder = entry.UnresolvedWaypoint != null && _autoEngineerService.HasActiveWaypoint(ordersHelper);

                // Smart ABS signals: pass red ABS interlocking signals at restricted speed when clear.
                if (wqpOwnsActiveOrder && (entry.SmartSignals ?? ModLocator.Settings.SmartSignalsByDefault))
                {
                    _smartSignalService?.TryPassIfClear(entry);
                }

                // Coordinated meets: freight yields to oncoming Conductor passenger train or higher-priority WQP train.
                bool isYielding = _conductorMeetService != null
                    && (wqpOwnsActiveOrder || _conductorMeetService.IsYielding(entry.LocomotiveId))
                    && _conductorMeetService.TickYield(entry, ordersHelper);
                if (isYielding)
                {
                    _stuckWatchdog?.ClearLoco(entry.Locomotive);
                    continue;
                }

                _stuckWatchdog?.Tick(entry, isYielding: false, hasActiveAeOrder: wqpOwnsActiveOrder);

                // Run the post-reroute occupancy check BEFORE requesting any new reroute so it
                // evaluates one tick after the previous reroute was applied by AutoEngineerPlanner.
                if (wqpOwnsActiveOrder && _pendingRouteOccupancyCheck.Remove(entry.LocomotiveId))
                {
                    CheckReroutedRouteForOccupancy(entry, ordersHelper);
                }

                if (wqpOwnsActiveOrder && _carService.ShouldPeriodicReroute(entry.Locomotive))
                {
                    if (_timeSinceLastRerouteByLocoId.TryGetValue(entry.LocomotiveId, out float elapsed))
                    {
                        _timeSinceLastRerouteByLocoId[entry.LocomotiveId] = elapsed + WaypointTickInterval;
                    }
                    else
                    {
                        _timeSinceLastRerouteByLocoId[entry.LocomotiveId] = 0;
                    }

                    if (_timeSinceLastRerouteByLocoId[entry.LocomotiveId] > 4f)
                    {
                        _rerouteRequestLocoIdQueue.Enqueue(entry.LocomotiveId);
                    }
                }
                else if (wqpOwnsActiveOrder && _routeAdvisorService != null)
                {
                    if (_routeAdvisorService.ShouldSmartReroute(entry.Locomotive, ordersHelper, out string smartReason))
                    {
                        ModLocator.Loader.Log($"WQP Smart Reroute: {entry.Locomotive.Ident} — {smartReason}");
                        _timeSinceLastRerouteByLocoId[entry.LocomotiveId] = 0;
                        RerouteCurrentWaypoint(entry.LocomotiveId);
                    }
                }

                if (!IsReadyToResolve(entry, ordersHelper))
                {
                    continue;
                }

                // Resolve waypoint order
                /**
                 * Unresolved waypoint should be the latest waypoint that this coroutine sent to the loco.
                 * We can't simply always resolve the first waypoint because we wouldn't know whether the loco has 
                 * actually performed the AE move order yet.
                 */
                bool handoffToConductor = false;
                if (entry.UnresolvedWaypoint != null)
                {
                    ManagedWaypoint resolvedWp = entry.UnresolvedWaypoint;
                    if (!_waypointResolver.HandleUnresolvedWaypoint(resolvedWp, ordersHelper, WaypointTickInterval))
                    {
                        continue;
                    }
                    else
                    {
                        handoffToConductor = resolvedWp.StartConductorOnComplete && ConductorBridge.IsConductorLoaded;
                        _historyService?.Record(entry.LocomotiveId, resolvedWp, handoffToConductor ? "Handed off to Conductor" : "Completed");
                        if (!handoffToConductor && entry.RepeatQueue)
                        {
                            HandleRepeatOnWaypointComplete(entry.LocomotiveId, resolvedWp);
                        }
                        else
                        {
                            RemoveWaypoint(resolvedWp);
                        }
                    }
                }

                _timeSinceLastRerouteByLocoId.Remove(entry.LocomotiveId);
                _routeAdvisorService?.Forget(entry.LocomotiveId);
                _pendingRouteOccupancyCheck.Remove(entry.LocomotiveId);
                _rerouteRetriedForOccupancy.Remove(entry.LocomotiveId);
                _suppressRouteMessagesUntilByLocoId.Remove(entry.LocomotiveId);

                if (handoffToConductor)
                {
                    BaseLocomotive handoffLoco = entry.Locomotive;
                    ModStateManager.Shared.RemoveLocoWaypointState(entry.LocomotiveId);
                    string problem = ConductorBridge.StartConductor(handoffLoco);
                    if (!string.IsNullOrEmpty(problem))
                    {
                        global::UI.Common.Toast.Present($"Conductor: {problem}");
                    }
                    continue;
                }

                // Refresh state reference after RemoveWaypoint / HandleRepeatOnWaypointComplete
                LocoWaypointState refreshed = ModStateManager.Shared.GetLocoWaypointState(entry.LocomotiveId);
                waypointList = refreshed.Waypoints;

                if (refreshed.IsPaused)
                {
                    continue;
                }

                if (refreshed.PauseAfterCurrent && waypointList.Count > 0)
                {
                    refreshed.PauseAfterCurrent = false;
                    refreshed.IsPaused = true;
                    ModStateManager.Shared.SaveLocoWaypointState(refreshed.LocomotiveId, refreshed);
                    ModLocator.Loader.Log($"WQP: paused {refreshed.Locomotive.Ident} after completing waypoint (Hold after current).");
                    continue;
                }

                // Send next waypoint
                if (waypointList.Count > 0)
                {
                    ModLocator.Loader.LogDebug("Sending next waypoint from QueueTickUpdate");
                    SendToFirstWaypoint(refreshed, ordersHelper);
                }

                // Mark if empty
                if (waypointList.Count == 0)
                {
                    if (!string.IsNullOrEmpty(refreshed.ChainRouteId))
                    {
                        if (TryStartChainedRoute(refreshed, ordersHelper))
                        {
                            continue;
                        }
                    }

                    bool resumeConductor = refreshed.ResumeConductorWhenDone && ConductorBridge.IsConductorPaused(refreshed.Locomotive);
                    if (resumeConductor)
                    {
                        BaseLocomotive resumeLoco = refreshed.Locomotive;
                        ModStateManager.Shared.RemoveLocoWaypointState(refreshed.LocomotiveId);
                        ConductorBridge.ResumeConductor(resumeLoco);
                        ModLocator.Loader.Log($"WQP: queue finished for {resumeLoco.Ident}; resumed Conductor.");
                        Console.Log($"Waypoint Queue Plus: {resumeLoco.DisplayName} finished queued orders and resumed Conductor.");
                        continue;
                    }

                    var (assignedRouteId, loop) = RouteAssignmentRegistry.Get(entry.Locomotive.id);
                    if (loop && !string.IsNullOrEmpty(assignedRouteId))
                    {
                        var assignedRoute = RouteRegistry.GetById(assignedRouteId);
                        if (assignedRoute != null)
                        {
                            ModLocator.Loader.Log($"Loco {entry.Locomotive.Ident}: queue empty & looping enabled → reassigning route '{assignedRoute.Name}' (apply mode).");
                            AddWaypointsFromRoute(entry.Locomotive, assignedRoute);

                            // After reassigning, continue to next loco without marking for removal
                            continue;
                        }
                    }
                    listForRemoval.Add(entry);
                }
            }

            // Update list of states
            foreach (var entry in listForRemoval)
            {
                ModStateManager.Shared.RemoveLocoWaypointState(entry.LocomotiveId);
            }
        }

        private void HandleDelayedBleedAir()
        {
            var entries = ModStateManager.Shared.GetDelayedBleedAirCars();

            if (entries.Count == 0)
            {
                return;
            }

            List<DelayedBleedAirCutEntry> entriesToPersist = [];
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (TimeWeather.Now.TotalSeconds >= entry.DelayBleedUntilGameTotalSeconds)
                {
                    List<Car> nonnullCars = [.. entry.CarIds.Select(id => TrainController.Shared.CarForId(id)).Where(c => c != null)];
                    _carService.BleedAirOnCut(nonnullCars);
                }
                else
                {
                    entriesToPersist.Add(entry);
                }
            }
            ModStateManager.Shared.OverwriteDelayedBleedAirCars(entriesToPersist);
        }

        private void HandleRerouteRequestQueue()
        {
            if (_rerouteRequestLocoIdQueue.Count > 0)
            {
                string locoId = _rerouteRequestLocoIdQueue.Dequeue();
                _timeSinceLastRerouteByLocoId[locoId] = 0;
                RerouteCurrentWaypoint(locoId);
            }
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(AutoEngineerPlanner), "SendMessageToRouteRequester")]
        static bool SendMessageToRouteRequesterPrefix(AutoEngineerPlanner __instance, string message, Network.Messages.AlertLevel alertLevel)
        {
            BaseLocomotive loco = Traverse.Create(__instance).Field("_locomotive").GetValue<BaseLocomotive>();
            if (alertLevel == Network.Messages.AlertLevel.Error)
            {
                bool isAlreadyPositioned = message != null && message.IndexOf("Already positioned at waypoint", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isRouteBlocked = message != null && message.IndexOf("Route to waypoint is blocked", StringComparison.OrdinalIgnoreCase) >= 0;
                if (loco != null
                    && (isAlreadyPositioned || isRouteBlocked)
                    && Shared != null && Shared.TryQueueBackOffForRecouple(loco, requireCloseRange: isRouteBlocked))
                {
                    return false;
                }
                return true;
            }
            if (loco != null
                && Shared._suppressRouteMessagesUntilByLocoId.TryGetValue(loco.id, out float suppressUntil)
                && Time.realtimeSinceStartup < suppressUntil)
            {
                return false;
            }
            return true;
        }

        private bool TryQueueBackOffForRecouple(BaseLocomotive loco, bool requireCloseRange = false)
        {
            if (loco == null || ModStateManager.Shared == null)
                return false;

            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            ManagedWaypoint wp = state?.UnresolvedWaypoint ?? state?.Waypoints?.FirstOrDefault();
            if (wp == null || !wp.IsCoupling || !wp.TryResolveCoupleToCar(out Car target) || target == null)
                return false;

            if (loco.EnumerateCoupled().Contains(target))
                return false;

            if (requireCloseRange && !IsSittingAgainstTargetCar(loco, target, 4.5f))
                return false;

            if (!_backOffAttemptedWpIds.Add(wp.Id))
                return false;

            _pendingBackOffRecoupleByLocoId.Add(loco.id);
            return true;
        }

        internal bool TryStartProactiveBackOffForCouple(ManagedWaypoint waypoint, AutoEngineerOrdersHelper ordersHelper, Car targetCar, bool forceEvenIfNotClose = false)
        {
            if (waypoint == null || targetCar == null || ModStateManager.Shared == null)
                return false;

            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(waypoint.LocomotiveId);
            BaseLocomotive loco = state?.Locomotive ?? waypoint.Locomotive;
            if (loco == null || loco.EnumerateCoupled().Contains(targetCar))
                return false;

            if (!forceEvenIfNotClose && !IsSittingAgainstTargetCar(loco, targetCar, 4.0f))
                return false;

            if (_backOffAttemptedWpIds.Contains(waypoint.Id))
                return false;

            if (!SmartSwitchingService.TryPlanBackOff(loco, targetCar, out OrderWaypoint proactiveBackOff))
                return false;

            _backOffAttemptedWpIds.Add(waypoint.Id);
            _awaitingBackOffFinishByLocoId.Add(loco.id);
            waypoint.StatusLabel = $"Backing off to couple {targetCar.Ident}";
            EnsureNonZeroWaypointSpeed(loco, ordersHelper);
            HeadlightAutomationService.OnMoving(loco);
            if (state != null)
            {
                state.UnresolvedWaypoint = waypoint;
                ModStateManager.Shared.SaveLocoWaypointState(loco.id, state);
            }
            _autoEngineerService.SendToWaypoint(ordersHelper, proactiveBackOff);
            ModLocator.Loader.Log($"WQP: {loco.Ident} already sitting against {targetCar.Ident}; proactively backing off to couple");
            return true;
        }

        private bool IsReadyToResolve(LocoWaypointState entry, AutoEngineerOrdersHelper ordersHelper)
        {
            try
            {
                if (entry.UnresolvedWaypoint != null && entry.UnresolvedWaypoint.IsTurntableOrder && !entry.UnresolvedWaypoint.HasCompletedTurntable)
                {
                    return _autoEngineerService.IsInWaypointMode(ordersHelper);
                }
                bool readyToResolve = !_autoEngineerService.HasActiveWaypoint(ordersHelper) && _autoEngineerService.IsInWaypointMode(ordersHelper);
                return readyToResolve || NeedsForceResolve(entry);
            }
            catch (Exception e)
            {
                throw new QueueTickException($"Exception while checking if waypoint for {entry.Locomotive.Ident} is ready to resolve: {e.Message}", e);
            }
        }

        private bool NeedsForceResolve(LocoWaypointState entry)
        {
            if (entry.UnresolvedWaypoint == null)
            {
                return false;
            }

            bool atEndOfTrack = _autoEngineerService.AtEndOfTrack(entry.Locomotive as BaseLocomotive);
            bool isNearWaypoint = _autoEngineerService.IsNearWaypoint(entry.UnresolvedWaypoint);
            bool isTrainStopped = _waypointResolver.IsTrainStopped(entry.UnresolvedWaypoint);
            bool needsEndOfTrackResolve = atEndOfTrack && isNearWaypoint && isTrainStopped;

            bool needsResolveFromWaitingSkipped = entry.UnresolvedWaypoint?.WaitingWasSkipped ?? false;

            bool needsAlreadyCoupledResolve = IsUnresolvedWaypointAlreadyCoupled(entry.UnresolvedWaypoint);

            return needsEndOfTrackResolve || needsAlreadyCoupledResolve || needsResolveFromWaitingSkipped;
        }

        private bool IsUnresolvedWaypointAlreadyCoupled(ManagedWaypoint wp)
        {
            if (wp.IsCoupling && wp.TryResolveCoupleToCar(out Car car))
            {
                List<Car> consist = [.. _carService.EnumerateCoupled(wp.Locomotive)];
                if (consist.Contains(car))
                {
                    return true;
                }
            }
            return false;
        }

        public void AddWaypoint(BaseLocomotive loco, OrderWaypoint orderWaypoint, bool isReplacing, bool isInsertingNext)
        {
            Location location = Graph.Shared.ResolveLocationString(orderWaypoint.LocationString);
            Location clampedLocation = location.Clamped();

            string couplingLogSegment = orderWaypoint.WantsCouple ? $"coupling to ${orderWaypoint.CoupleToCarId}" : "no coupling";
            string actionName = "add";
            if (isReplacing) actionName = "replace";
            if (isInsertingNext) actionName = "insert next";
            ModLocator.Loader.Log($"Trying to {actionName} waypoint for loco {loco.Ident} to {clampedLocation} with {couplingLogSegment}");

            LocoWaypointState entry = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            _undoService?.RecordSnapshot(entry);
            bool wasEmpty = entry.Waypoints.Count == 0;
            if (wasEmpty && entry.IsPaused)
            {
                entry.IsPaused = false;
            }

            bool startPaused = wasEmpty && ShouldStartPausedForPlanning();

            ManagedWaypoint waypoint = new ManagedWaypoint(loco, orderWaypoint);
            _refuelService.CheckNearbyFuelLoaders(waypoint);

            if (isReplacing && entry.Waypoints.Count > 0)
            {
                bool wasActive = entry.UnresolvedWaypoint != null && entry.Waypoints[0].Id == entry.UnresolvedWaypoint.Id;
                if (wasActive)
                {
                    waypoint.StatusLabel = "Running to waypoint";
                    _waypointResolver.CleanupBeforeRemovingWaypoint(entry.UnresolvedWaypoint);
                    entry.UnresolvedWaypoint = waypoint;
                }
                entry.Waypoints[0] = waypoint;
                ModStateManager.Shared.SaveLocoWaypointState(loco.id, entry);
                if (!wasActive && !entry.IsPaused)
                {
                    var ordersHelper = _autoEngineerService.GetOrdersHelper(loco);
                    if (_autoEngineerService.IsInWaypointMode(ordersHelper) && !_autoEngineerService.HasActiveWaypoint(ordersHelper))
                    {
                        ModLocator.Loader.LogDebug("Sending next waypoint from replacing waypoint");
                        SendToFirstWaypoint(entry, ordersHelper);
                    }
                }
                ModLocator.Loader.LogDebug($"Replaced waypoint for {waypoint.Locomotive.Ident} to {waypoint.Location}");
                RestartCoroutine();
                return;
            }
            else if (isInsertingNext && entry.Waypoints.Count > 0)
            {
                entry.Waypoints.Insert(1, waypoint);
            }
            else
            {
                entry.Waypoints.Add(waypoint);
            }

            if (startPaused)
            {
                entry.IsPaused = true;
                waypoint.StatusLabel = "Paused (planning)";
            }

            ModLocator.Loader.LogDebug($"Saving loco queue state after adding waypoint for loco id: {loco.id}");
            ModStateManager.Shared.SaveLocoWaypointState(loco.id, entry);
            ConsistForecastService.InvalidateCache();
            ModLocator.Loader.Log($"Added waypoint for {waypoint.Locomotive.Ident} to {waypoint.Location} with coupling to {orderWaypoint.CoupleToCarId ?? "none"} on end {(waypoint.CoupleToCarEnd.HasValue ? waypoint.CoupleToCarEnd.Value : "null")} with arriving end {waypoint.ArrivingEnd} and body toward {waypoint.BodyToward}");
            RestartCoroutine();
        }

        private static bool ShouldStartPausedForPlanning()
        {
            return ModLocator.Settings.StartPausedWhenWindowOpen
                && WaypointWindow.Shared != null
                && WaypointWindow.Shared.IsVisible;
        }

        internal void AddRefuelStopWaypoint(BaseLocomotive loco, RefuelService.RefuelStopOption stop, int refuelBelowPercent)
        {
            if (loco == null || !stop.TrackLocation.IsValid)
                return;

            var ordersHelper = _autoEngineerService.GetOrdersHelper(loco);
            if (ordersHelper.Mode != AutoEngineerMode.Waypoint)
            {
                int mph = ordersHelper.Orders.MaxSpeedMph > 0 ? ordersHelper.Orders.MaxSpeedMph : 35;
                ordersHelper.SetOrdersValue(AutoEngineerMode.Waypoint, null, mph, null, null);
            }

            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            _undoService?.RecordSnapshot(state);
            bool wasEmpty = state.Waypoints.Count == 0;
            if (wasEmpty && state.IsPaused)
                state.IsPaused = false;
            bool startPaused = wasEmpty && ShouldStartPausedForPlanning();

            var orderWpt = new OrderWaypoint(Graph.LocationToString(stop.TrackLocation.Clamped()), null);
            ManagedWaypoint waypoint = new ManagedWaypoint(loco, orderWpt)
            {
                SerializableRefuelPoint = new SerializableVector3(stop.GamePoint.x, stop.GamePoint.y, stop.GamePoint.z),
                RefuelIndustryId = stop.IndustryId,
                RefuelLoaderRegisteredId = stop.LoaderRegisteredId,
                RefuelLoadId = stop.LoadId,
                WillRefuel = true,
                RefuelBelowPercent = refuelBelowPercent,
                StopAtWaypoint = true,
            };

            state.Waypoints.Add(waypoint);
            if (startPaused)
            {
                state.IsPaused = true;
                waypoint.StatusLabel = "Paused (planning)";
            }

            ModStateManager.Shared.SaveLocoWaypointState(loco.id, state);
            ModLocator.Loader.Log($"WQP: added refuel stop ({stop.Label}, below {refuelBelowPercent}%) for {loco.Ident}");
            RestartCoroutine();
        }

        internal void AddTurntableWaypoint(BaseLocomotive loco, TurntableSite site, int? exitIndex, bool tenderFirst)
        {
            if (loco == null || site == null)
                return;

            var ordersHelper = _autoEngineerService.GetOrdersHelper(loco);
            if (ordersHelper.Mode != AutoEngineerMode.Waypoint)
            {
                int mph = ordersHelper.Orders.MaxSpeedMph > 0 ? ordersHelper.Orders.MaxSpeedMph : 35;
                ordersHelper.SetOrdersValue(AutoEngineerMode.Waypoint, null, mph, null, null);
            }

            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            _undoService?.RecordSnapshot(state);
            bool wasEmpty = state.Waypoints.Count == 0;
            if (wasEmpty && state.IsPaused)
                state.IsPaused = false;
            bool startPaused = wasEmpty && ShouldStartPausedForPlanning();

            Location bridgeLoc = new Location(site.Bridge, site.Bridge.GetLength() * 0.5f, TrackSegment.End.A).Clamped();
            var orderWpt = new OrderWaypoint(Graph.LocationToString(bridgeLoc), null);
            ManagedWaypoint waypoint = new ManagedWaypoint(loco, orderWpt)
            {
                TurntableId = site.Turntable.id,
                TurntableExitIndex = exitIndex,
                TurntableTenderFirst = exitIndex.HasValue && tenderFirst,
                StopAtWaypoint = true,
            };

            state.Waypoints.Add(waypoint);
            if (startPaused)
            {
                state.IsPaused = true;
                waypoint.StatusLabel = "Paused (planning)";
            }

            ModStateManager.Shared.SaveLocoWaypointState(loco.id, state);
            ConsistForecastService.InvalidateCache();
            ModLocator.Loader.Log($"WQP: added turntable order ({site.Name} — {TurntableService.ExitLabel(site, exitIndex)}) for {loco.Ident}");
            RestartCoroutine();
        }

        internal void AddStationWaypoint(BaseLocomotive loco, global::Model.Ops.PassengerStop stop, string trackSpanId, bool waitCoachesFull, string leaveAtTime)
        {
            if (loco == null || stop == null)
                return;

            Location fallbackLoc = PassengerService.GetFallbackStopLocation(stop, trackSpanId);
            if (!fallbackLoc.IsValid)
            {
                global::UI.Common.Toast.Present($"Couldn't find a valid track for {stop.DisplayName}.");
                return;
            }

            var ordersHelper = _autoEngineerService.GetOrdersHelper(loco);
            if (ordersHelper.Mode != AutoEngineerMode.Waypoint)
            {
                int mph = ordersHelper.Orders.MaxSpeedMph > 0 ? ordersHelper.Orders.MaxSpeedMph : 35;
                ordersHelper.SetOrdersValue(AutoEngineerMode.Waypoint, null, mph, null, null);
            }

            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            _undoService?.RecordSnapshot(state);
            bool wasEmpty = state.Waypoints.Count == 0;
            if (wasEmpty && state.IsPaused)
                state.IsPaused = false;
            bool startPaused = wasEmpty && ShouldStartPausedForPlanning();

            var orderWpt = new OrderWaypoint(Graph.LocationToString(fallbackLoc), null);
            ManagedWaypoint waypoint = new ManagedWaypoint(loco, orderWpt)
            {
                StationId = stop.identifier,
                StationTrackSpanId = trackSpanId ?? "",
                StopAtWaypoint = true,
            };

            if (waitCoachesFull)
            {
                waypoint.WillWait = true;
                waypoint.WaitMode = ManagedWaypoint.WaitType.CoachesFull;
                waypoint.WaitCoachesOrLeaveAtTime = (leaveAtTime ?? "").Trim();
            }

            state.Waypoints.Add(waypoint);
            if (startPaused)
            {
                state.IsPaused = true;
                waypoint.StatusLabel = "Paused (planning)";
            }

            ModStateManager.Shared.SaveLocoWaypointState(loco.id, state);
            ConsistForecastService.InvalidateCache();
            PassengerService.KeepUpcomingCoachDestinations(loco, state.Waypoints);
            ModLocator.Loader.Log($"WQP: added passenger station stop ({stop.DisplayName}, track={PassengerService.GetTrackLabel(stop, trackSpanId)}) for {loco.Ident}");
            RestartCoroutine();
        }

        internal void AddWaybillDeliveryWaypoint(BaseLocomotive loco, WaybillDeliveryOption option, bool uncoupleCars)
        {
            if (loco == null || option == null)
                return;

            bool allPlanned = option.PlannedCarCount >= option.CarCount && option.CarCount > 0;
            DeliveryPlanResult plan;
            if (allPlanned)
            {
                // Cars for this delivery are planned via earlier queued pickups/couplings and aren't
                // coupled yet. Place the far-end track waypoint now; SendToFirstWaypoint will re-run
                // PlanSmartDelivery live against the real consist when this step executes.
                OrderWaypoint plannedOrder = WaybillDeliveryService.PlanDeliveryOrder(loco, option, out Location plannedTarget, out bool plannedPosed);
                plan = new DeliveryPlanResult
                {
                    Order = plannedOrder,
                    ResolvedTarget = plannedTarget,
                    IsPosed = plannedPosed,
                    DeliverCount = option.CarCount
                };
            }
            else
            {
                plan = WaybillDeliveryService.PlanSmartDelivery(loco, option.PositionId, option.TrackName, option.Spans, option.TargetLocation);
            }
            if (!plan.ResolvedTarget.IsValid)
                return;

            var ordersHelper = _autoEngineerService.GetOrdersHelper(loco);
            if (ordersHelper.Mode != AutoEngineerMode.Waypoint)
            {
                int mph = ordersHelper.Orders.MaxSpeedMph > 0 ? ordersHelper.Orders.MaxSpeedMph : 35;
                ordersHelper.SetOrdersValue(AutoEngineerMode.Waypoint, null, mph, null, null);
            }

            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            _undoService?.RecordSnapshot(state);
            bool wasEmpty = state.Waypoints.Count == 0;
            if (wasEmpty && state.IsPaused)
                state.IsPaused = false;
            bool startPaused = wasEmpty && ShouldStartPausedForPlanning();

            ManagedWaypoint waypoint = new ManagedWaypoint(loco, plan.Order)
            {
                StopAtWaypoint = true,
                DeliveryTrackPositionId = option.PositionId ?? "",
                DestinationSearchText = option.TrackName ?? "",
                SmartDeadEndEntrance = option.IsDeadEnd && !plan.IsPosed && !plan.CoupledToStanding,
                Name = uncoupleCars
                    ? $"Deliver {option.CarCount} to {option.TrackName}"
                    : option.TrackName
            };

            if (plan.CoupledToStanding && plan.TargetCar != null)
            {
                waypoint.CoupleToCarId = plan.TargetCar.id;
                waypoint.CoupleToCar = plan.TargetCar;
                waypoint.CoupleToCarEnd = plan.TargetCarEnd;
                waypoint.ConnectAirOnCouple = false;
                waypoint.ReleaseHandbrakesOnCouple = false;

                if (uncoupleCars)
                {
                    // Always use ByDestinationTrack (not a frozen ByCount) so the dropoff adapts
                    // automatically if cars are added or cut before this delivery step runs.
                    waypoint.PostCouplingCutMode = ManagedWaypoint.PostCoupleCutType.Dropoff;
                    waypoint.UncouplingMode = ManagedWaypoint.UncoupleMode.ByDestinationTrack;
                    waypoint.UncoupleDestinationId = option.PositionId;
                    waypoint.CountUncoupledFromNearestToWaypoint = true;
                }
            }
            else if (uncoupleCars)
            {
                waypoint.UncouplingMode = ManagedWaypoint.UncoupleMode.ByDestinationTrack;
                waypoint.UncoupleDestinationId = option.PositionId;
                waypoint.CountUncoupledFromNearestToWaypoint = plan.IsPosed || option.IsDeadEnd;
            }

            state.Waypoints.Add(waypoint);
            if (startPaused)
            {
                state.IsPaused = true;
                waypoint.StatusLabel = "Paused (planning)";
            }

            ModStateManager.Shared.SaveLocoWaypointState(loco.id, state);
            ConsistForecastService.InvalidateCache();
            if (plan.CannotFitSpotted && !string.IsNullOrEmpty(plan.WarningMessage))
            {
                global::UI.Common.Toast.Present($"Warning: {plan.WarningMessage}");
            }
            else if (plan.CoupledToStanding && plan.TargetCar != null)
            {
                global::UI.Common.Toast.Present($"{option.TrackName} has standing cars — will couple to {plan.TargetCar.Ident} and drop off.");
            }
            ModLocator.Loader.Log($"WQP: added waybill delivery ({option.TrackName}, {option.CarCount} cars, uncouple={uncoupleCars}, posed={plan.IsPosed}, coupledStanding={plan.CoupledToStanding}, cannotFit={plan.CannotFitSpotted}) for {loco.Ident}");
            RestartCoroutine();
        }

        internal void AddWaybillPickupWaypoint(BaseLocomotive loco, WaybillPickupOption option)
        {
            if (loco == null || option == null || option.TargetCar == null)
                return;

            var ordersHelper = _autoEngineerService.GetOrdersHelper(loco);
            if (ordersHelper.Mode != AutoEngineerMode.Waypoint)
            {
                int mph = ordersHelper.Orders.MaxSpeedMph > 0 ? ordersHelper.Orders.MaxSpeedMph : 35;
                ordersHelper.SetOrdersValue(AutoEngineerMode.Waypoint, null, mph, null, null);
            }

            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            _undoService?.RecordSnapshot(state);
            bool wasEmpty = state.Waypoints.Count == 0;
            if (wasEmpty && state.IsPaused)
                state.IsPaused = false;
            bool startPaused = wasEmpty && ShouldStartPausedForPlanning();

            var orderWpt = new OrderWaypoint(Graph.LocationToString(option.TargetLocation.Clamped()), option.TargetCar.id);
            ManagedWaypoint waypoint = new ManagedWaypoint(loco, orderWpt)
            {
                CoupleToCarEnd = option.TargetCarEnd,
                StopAtWaypoint = true,
                ConnectAirOnCouple = true,
                ReleaseHandbrakesOnCouple = true,
                Name = $"Pick up {option.ReadyCarCount} at {option.TrackName}"
            };

            state.Waypoints.Add(waypoint);
            if (startPaused)
            {
                state.IsPaused = true;
                waypoint.StatusLabel = "Paused (planning)";
            }

            ModStateManager.Shared.SaveLocoWaypointState(loco.id, state);
            ConsistForecastService.InvalidateCache();
            ModLocator.Loader.Log($"WQP: added waybill pickup ({option.TrackName}, {option.ReadyCarCount} cars via {option.TargetCar.Ident}) for {loco.Ident}");
            RestartCoroutine();
        }

        internal void AddReconnectWaypoint(
            BaseLocomotive loco,
            string sourceWaypointId,
            ManagedWaypoint.ReconnectCutEnd cutEnd = ManagedWaypoint.ReconnectCutEnd.Auto,
            ManagedWaypoint.ReconnectTrainEnd trainEnd = ManagedWaypoint.ReconnectTrainEnd.Auto)
        {
            if (loco == null) return;

            var ordersHelper = _autoEngineerService.GetOrdersHelper(loco);
            if (ordersHelper.Mode != AutoEngineerMode.Waypoint)
            {
                int mph = ordersHelper.Orders.MaxSpeedMph > 0 ? ordersHelper.Orders.MaxSpeedMph : 35;
                ordersHelper.SetOrdersValue(AutoEngineerMode.Waypoint, null, mph, null, null);
            }

            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            _undoService?.RecordSnapshot(state);
            bool wasEmpty = state.Waypoints.Count == 0;
            if (wasEmpty && state.IsPaused)
                state.IsPaused = false;
            bool startPaused = wasEmpty && ShouldStartPausedForPlanning();

            // Use the source cut waypoint's location (or last left car's location / loco location) as reference location for map pins & jump
            Location refLoc = loco.LocationF.Clamped();
            if (!string.IsNullOrEmpty(sourceWaypointId))
            {
                ManagedWaypoint srcWp = state.Waypoints.FirstOrDefault(w => w.Id == sourceWaypointId);
                if (srcWp != null && srcWp.TryResolveLocation(out Location srcLoc) && srcLoc.IsValid)
                    refLoc = srcLoc.Clamped();
            }
            else if (!string.IsNullOrEmpty(state.LastLeftCarId) && TrainController.Shared.TryGetCarForId(state.LastLeftCarId, out Car leftCar) && leftCar != null)
            {
                refLoc = leftCar.LocationF.Clamped();
            }

            var orderWpt = new OrderWaypoint(Graph.LocationToString(refLoc), null);
            ManagedWaypoint waypoint = new ManagedWaypoint(loco, orderWpt)
            {
                StopAtWaypoint = true,
                ConnectAirOnCouple = true,
                ReleaseHandbrakesOnCouple = true,
                CouplingSearchMode = string.IsNullOrEmpty(sourceWaypointId)
                    ? ManagedWaypoint.CoupleSearchMode.CoupleBack
                    : ManagedWaypoint.CoupleSearchMode.CoupleToWaypointCut,
                CoupleBackFromWaypointId = sourceWaypointId ?? "",
                CoupleBackCutEnd = cutEnd,
                CoupleBackTrainEnd = trainEnd
            };

            state.Waypoints.Add(waypoint);
            if (startPaused)
            {
                state.IsPaused = true;
                waypoint.StatusLabel = "Paused (planning)";
            }

            ModStateManager.Shared.SaveLocoWaypointState(loco.id, state);
            ConsistForecastService.InvalidateCache();
            ModLocator.Loader.Log($"WQP: added reconnect waypoint (source={sourceWaypointId ?? "last cut"}, cutEnd={cutEnd}, trainEnd={trainEnd}) for {loco.Ident}");
            RestartCoroutine();
        }

        internal void ReaddHistoryEntry(BaseLocomotive loco, CompletedWaypointEntry entry)
        {
            if (loco == null || entry == null || !entry.CanRequeue) return;

            ManagedWaypoint orig = ManagedWaypoint.FromPropertyValue(entry.SerializedWaypoint);
            if (orig == null || !orig.TryCopyForRoute(out ManagedWaypoint copy, loco: loco))
            {
                global::UI.Common.Toast.Present("Couldn't re-add that waypoint (location or target car no longer valid).");
                return;
            }

            var ordersHelper = _autoEngineerService.GetOrdersHelper(loco);
            if (ordersHelper.Mode != AutoEngineerMode.Waypoint)
            {
                int mph = ordersHelper.Orders.MaxSpeedMph > 0 ? ordersHelper.Orders.MaxSpeedMph : 35;
                ordersHelper.SetOrdersValue(AutoEngineerMode.Waypoint, null, mph, null, null);
            }

            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            _undoService?.RecordSnapshot(state);
            bool wasEmpty = state.Waypoints.Count == 0;
            if (wasEmpty && state.IsPaused)
                state.IsPaused = false;
            bool startPaused = wasEmpty && ShouldStartPausedForPlanning();

            state.Waypoints.Add(copy);
            if (startPaused)
            {
                state.IsPaused = true;
                copy.StatusLabel = "Paused (planning)";
            }

            ModStateManager.Shared.SaveLocoWaypointState(loco.id, state);
            ConsistForecastService.InvalidateCache();
            global::UI.Common.Toast.Present($"Re-added \"{entry.Description}\" to {loco.Ident}.");
            RestartCoroutine();
        }

        internal void RerunAllHistory(BaseLocomotive loco)
        {
            if (loco == null || _historyService == null) return;
            List<CompletedWaypointEntry> entries = _historyService.GetChronologicalHistory(loco.id)
                .Where(e => e.CanRequeue)
                .ToList();
            if (entries.Count == 0)
            {
                global::UI.Common.Toast.Present("No re-queueable history entries.");
                return;
            }

            List<ManagedWaypoint> originals = entries
                .Select(e => ManagedWaypoint.FromPropertyValue(e.SerializedWaypoint))
                .Where(w => w != null)
                .ToList();
            List<ManagedWaypoint> copies = CopyWaypointsRemappingLinks(originals, loco: loco);
            if (copies.Count == 0)
            {
                global::UI.Common.Toast.Present("Couldn't re-queue history entries.");
                return;
            }

            var ordersHelper = _autoEngineerService.GetOrdersHelper(loco);
            if (ordersHelper.Mode != AutoEngineerMode.Waypoint)
            {
                int mph = ordersHelper.Orders.MaxSpeedMph > 0 ? ordersHelper.Orders.MaxSpeedMph : 35;
                ordersHelper.SetOrdersValue(AutoEngineerMode.Waypoint, null, mph, null, null);
            }

            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            _undoService?.RecordSnapshot(state);
            bool wasEmpty = state.Waypoints.Count == 0;
            if (wasEmpty && state.IsPaused)
                state.IsPaused = false;
            bool startPaused = wasEmpty && ShouldStartPausedForPlanning();

            state.Waypoints.AddRange(copies);
            if (startPaused)
            {
                state.IsPaused = true;
                state.Waypoints[0].StatusLabel = "Paused (planning)";
            }

            ModStateManager.Shared.SaveLocoWaypointState(loco.id, state);
            ConsistForecastService.InvalidateCache();
            global::UI.Common.Toast.Present($"Re-queued {copies.Count} step{(copies.Count == 1 ? "" : "s")} from history.");
            RestartCoroutine();
        }

        internal void AddQuickJobWaypoints(BaseLocomotive loco, List<ManagedWaypoint> waypoints, bool repeat, LocoPriority? priority = null)
        {
            if (loco == null || waypoints == null || waypoints.Count == 0)
                return;

            var ordersHelper = _autoEngineerService.GetOrdersHelper(loco);
            if (ordersHelper.Mode != AutoEngineerMode.Waypoint)
            {
                int mph = ordersHelper.Orders.MaxSpeedMph > 0 ? ordersHelper.Orders.MaxSpeedMph : 35;
                ordersHelper.SetOrdersValue(AutoEngineerMode.Waypoint, null, mph, null, null);
            }

            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            _undoService?.RecordSnapshot(state);
            bool wasEmpty = state.Waypoints.Count == 0;
            if (wasEmpty && state.IsPaused)
                state.IsPaused = false;
            bool startPaused = wasEmpty && ShouldStartPausedForPlanning();

            state.Waypoints.AddRange(waypoints);
            if (wasEmpty)
            {
                state.RepeatQueue = repeat;
                state.RepeatLapsCompleted = 0;
                state.RepeatLapAnchorWaypointId = repeat ? state.Waypoints[0].Id : "";
                if (priority.HasValue) state.Priority = priority.Value;
                if (startPaused)
                {
                    state.IsPaused = true;
                    state.Waypoints[0].StatusLabel = "Paused (planning)";
                }
            }

            ModStateManager.Shared.SaveLocoWaypointState(loco.id, state);
            ConsistForecastService.InvalidateCache();
            PassengerService.KeepUpcomingCoachDestinations(loco, state.Waypoints);
            RestartCoroutine();
        }

        public void SetPriority(string locoId, LocoPriority priority)
        {
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(locoId);
            if (state.Priority == priority) return;
            state.Priority = priority;
            ModStateManager.Shared.SaveLocoWaypointState(locoId, state);
        }

        public void DeleteAllWithUndo(BaseLocomotive loco)
        {
            if (loco == null) return;
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            if (state.Waypoints.Count > 0)
            {
                _undoService?.RecordSnapshot(state);
            }
            _stuckWatchdog?.ClearLoco(loco);
            ModStateManager.Shared.RemoveLocoWaypointState(loco.id);
            ConsistForecastService.InvalidateCache();
        }

        public bool CanUndo(string locoId) => _undoService != null && _undoService.CanUndo(locoId);
        public bool CanRedo(string locoId) => _undoService != null && _undoService.CanRedo(locoId);

        public void UndoQueue(string locoId)
        {
            if (_undoService == null || string.IsNullOrEmpty(locoId)) return;
            LocoWaypointState current = ModStateManager.Shared.GetLocoWaypointState(locoId);
            LocoWaypointState restored = _undoService.PopUndo(locoId, current);
            if (restored == null) return;
            RestoreUndoState(locoId, restored);
            global::UI.Common.Toast.Present("Undid last queue edit.");
        }

        public void RedoQueue(string locoId)
        {
            if (_undoService == null || string.IsNullOrEmpty(locoId)) return;
            LocoWaypointState current = ModStateManager.Shared.GetLocoWaypointState(locoId);
            LocoWaypointState restored = _undoService.PopRedo(locoId, current);
            if (restored == null) return;
            RestoreUndoState(locoId, restored);
            global::UI.Common.Toast.Present("Redid queue edit.");
        }

        private void RestoreUndoState(string locoId, LocoWaypointState restored)
        {
            _conductorMeetService?.CancelYield(locoId);
            if (restored.Waypoints.Count == 0)
            {
                ModStateManager.Shared.RemoveLocoWaypointState(locoId);
            }
            else
            {
                restored.UnresolvedWaypoint = null;
                ModStateManager.Shared.SaveLocoWaypointState(locoId, restored);
                if (!restored.IsPaused && restored.Locomotive != null)
                {
                    var helper = _autoEngineerService.GetOrdersHelper(restored.Locomotive);
                    if (_autoEngineerService.IsInWaypointMode(helper))
                        SendToFirstWaypoint(restored, helper);
                }
            }
            ConsistForecastService.InvalidateCache();
            RestartCoroutine();
        }

        public void FlipWaypointPose(ManagedWaypoint waypoint)
        {
            FlipWaypointOrientation(waypoint, flipArrivingEnd: true, flipBodySide: false);
        }

        public void FlipWaypointBodySide(ManagedWaypoint waypoint)
        {
            FlipWaypointOrientation(waypoint, flipArrivingEnd: false, flipBodySide: true);
        }

        public void FlipCoupleCarEnd(ManagedWaypoint waypoint)
        {
            if (waypoint == null || !waypoint.IsCoupling) return;
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(waypoint.LocomotiveId);
            BaseLocomotive loco = state?.Locomotive;
            if (loco == null) return;

            if (!waypoint.TryResolveCoupleToCar(out Car targetCar) || targetCar == null || targetCar.IsInBardo)
            {
                global::UI.Common.Toast.Present("Target car is no longer available");
                return;
            }

            var view = Graph.Shared.Current;
            Car.End currentEnd;
            if (waypoint.CoupleToCarEnd.HasValue)
            {
                currentEnd = waypoint.CoupleToCarEnd.Value;
            }
            else
            {
                Vector3 wpPos = waypoint.Location.GetPosition();
                float distF = Vector3.Distance(Graph.Shared.GetPosition(PosedWaypoint.CouplerMark(view, targetCar, Car.End.F)), wpPos);
                float distR = Vector3.Distance(Graph.Shared.GetPosition(PosedWaypoint.CouplerMark(view, targetCar, Car.End.R)), wpPos);
                currentEnd = distF <= distR ? Car.End.F : Car.End.R;
            }

            Car.End oppositeEnd = currentEnd == Car.End.F ? Car.End.R : Car.End.F;
            if (targetCar[targetCar.EndToLogical(oppositeEnd)].IsCoupled)
            {
                global::UI.Common.Toast.Present($"Other end ({oppositeEnd}) of {targetCar.Ident} is already coupled");
                return;
            }

            _undoService?.RecordSnapshot(state);
            _backOffAttemptedWpIds.Remove(waypoint.Id);

            Location newMark = PosedWaypoint.CouplerMark(view, targetCar, oppositeEnd);
            waypoint.CoupleToCarEnd = oppositeEnd;
            waypoint.PoseIndex = -1;
            waypoint.MarkLocationString = null;
            waypoint.OverwriteLocation(newMark);
            waypoint.BodyToward = WaypointPose.ToBodyToward(PosedWaypoint.CouplerBodySide(newMark));

            UpdateWaypoint(waypoint);
            ConsistForecastService.InvalidateCache();

            bool isActive = state.UnresolvedWaypoint != null && state.UnresolvedWaypoint.Id == waypoint.Id;
            if (isActive && !state.IsPaused)
            {
                var helper = _autoEngineerService.GetOrdersHelper(loco);
                if (_autoEngineerService.IsInWaypointMode(helper))
                {
                    SendToFirstWaypoint(state, helper);
                }
            }

            if (ModLocator.Loader.WaypointPreviewer != null && ModLocator.Loader.WaypointPreviewer.IsDisplayingPreview(waypoint))
            {
                ModLocator.Loader.WaypointPreviewer.ShowWaypointPreview(waypoint);
            }

            global::UI.Common.Toast.Present($"Coupling to other end of {targetCar.Ident} ({oppositeEnd})");
        }

        private void FlipWaypointOrientation(ManagedWaypoint waypoint, bool flipArrivingEnd, bool flipBodySide)
        {
            if (waypoint == null || waypoint.IsTurntableOrder || waypoint.IsStationOrder) return;
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(waypoint.LocomotiveId);
            BaseLocomotive loco = state?.Locomotive;
            if (loco == null) return;

            _undoService?.RecordSnapshot(state);
            _backOffAttemptedWpIds.Remove(waypoint.Id);

            // Restore the original mark location if AE previously shifted LocationString
            if (!string.IsNullOrEmpty(waypoint.MarkLocationString))
            {
                try
                {
                    Location originalMark = Graph.Shared.ResolveLocationString(waypoint.MarkLocationString);
                    if (originalMark.IsValid)
                        waypoint.OverwriteLocation(originalMark);
                }
                catch { }
            }

            // Resolve the current effective (arrivingEnd, bodyToward) before flipping so the first click ALWAYS flips cleanly
            WaypointEnd currentEnd = waypoint.ArrivingEnd;
            BodyToward currentBody = waypoint.BodyToward;
            var view = Graph.Shared.Current;

            if (waypoint.PoseIndex >= 0 && waypoint.PoseIndex < WaypointPoseCycle.Options.Length)
            {
                var poseOption = WaypointPoseCycle.Options[waypoint.PoseIndex];
                var nearSide = WaypointPoseCycle.NearSideOf(view, waypoint.Location, loco, out _);
                (currentEnd, currentBody) = poseOption.ToOrderFields(loco, nearSide);
            }
            else if (waypoint.LocomotiveFrontEnd.HasValue && waypoint.LocomotiveFrontEnd.Value != PosedWaypoint.FrontEnd(loco))
            {
                currentEnd = PosedWaypoint.Flipped(currentEnd);
            }

            ConsistEnd currentFront = PosedWaypoint.FrontEnd(loco);

            if (currentEnd == WaypointEnd.Nearest)
            {
                // Infer which end of the train would naturally arrive first so flipping goes to the opposite end
                List<Car> coupled = [.. loco.EnumerateCoupled(Car.LogicalEnd.A)];
                Vector3 wpPos = waypoint.Location.GetPosition();
                float distA = Vector3.Distance(coupled[0].LocationF.GetPosition(), wpPos);
                float distB = Vector3.Distance(coupled[coupled.Count - 1].LocationF.GetPosition(), wpPos);
                currentEnd = distA <= distB ? WaypointEnd.A : WaypointEnd.B;
            }

            if (currentBody == BodyToward.Unspecified)
            {
                TrackSegment.End nearSide = WaypointPoseCycle.NearSideOf(view, waypoint.Location, loco, out _);
                currentBody = WaypointPose.ToBodyToward(nearSide);
            }

            if (flipArrivingEnd)
            {
                currentEnd = currentEnd == WaypointEnd.A ? WaypointEnd.B : WaypointEnd.A;
            }
            if (flipBodySide)
            {
                BodyToward sideA = WaypointPose.ToBodyToward(TrackSegment.End.A);
                BodyToward sideB = WaypointPose.ToBodyToward(TrackSegment.End.B);
                currentBody = currentBody == sideA ? sideB : sideA;
            }

            waypoint.PoseIndex = -1;
            waypoint.ArrivingEnd = currentEnd;
            waypoint.BodyToward = currentBody;
            waypoint.LocomotiveFrontEnd = currentFront;

            UpdateWaypoint(waypoint);
            ConsistForecastService.InvalidateCache();

            // If this is the active waypoint #1 and the queue isn't paused, immediately re-send to AE
            bool isActive = state.UnresolvedWaypoint != null && state.UnresolvedWaypoint.Id == waypoint.Id;
            if (isActive && !state.IsPaused)
            {
                var helper = _autoEngineerService.GetOrdersHelper(loco);
                if (_autoEngineerService.IsInWaypointMode(helper))
                {
                    SendToFirstWaypoint(state, helper);
                }
            }

            if (ModLocator.Loader.WaypointPreviewer != null && ModLocator.Loader.WaypointPreviewer.IsDisplayingPreview(waypoint))
            {
                ModLocator.Loader.WaypointPreviewer.ShowWaypointPreview(waypoint);
            }

            if (flipArrivingEnd)
            {
                bool frontArrives = (currentEnd == WaypointEnd.A) == (currentFront == ConsistEnd.A);
                global::UI.Common.Toast.Present($"Arriving end flipped: {(frontArrives ? "Front" : "Rear")} of train leads");
            }
            else if (flipBodySide)
            {
                global::UI.Common.Toast.Present("Flipped train body side at waypoint");
            }
        }

        private static List<ManagedWaypoint> CopyWaypointsRemappingLinks(IEnumerable<ManagedWaypoint> source, BaseLocomotive loco)
        {
            List<ManagedWaypoint> copies = [];
            Dictionary<string, string> idMap = [];
            foreach (ManagedWaypoint orig in source)
            {
                if (orig.TryCopyForRoute(out ManagedWaypoint copy, loco: loco))
                {
                    idMap[orig.Id] = copy.Id;
                    copies.Add(copy);
                }
            }
            foreach (ManagedWaypoint copy in copies)
            {
                if (!string.IsNullOrEmpty(copy.CoupleBackFromWaypointId) && idMap.TryGetValue(copy.CoupleBackFromWaypointId, out string newId))
                {
                    copy.CoupleBackFromWaypointId = newId;
                }
            }
            return copies;
        }

        public void CopyQueueToClipboard(BaseLocomotive loco)
        {
            if (loco == null) return;
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            if (state.Waypoints.Count == 0)
            {
                global::UI.Common.Toast.Present("No waypoints to copy.");
                return;
            }

            var clip = new QueueClipboardData
            {
                SourceLabel = loco.Ident.ToString(),
                RepeatQueue = state.RepeatQueue,
                RepeatMaxLaps = state.RepeatMaxLaps,
                RepeatUntilTimeString = state.RepeatUntilTimeString ?? "",
                ChainRouteId = state.ChainRouteId ?? "",
                SmartSignals = state.SmartSignals,
                Priority = state.Priority,
            };

            List<ManagedWaypoint> copied = CopyWaypointsRemappingLinks(state.Waypoints, loco: null);
            foreach (ManagedWaypoint cleanCopy in copied)
            {
                clip.WaypointValues.Add(cleanCopy.ToPropertyValue());
            }

            _clipboard = clip;
            global::UI.Common.Toast.Present($"Copied {clip.WaypointValues.Count} waypoint{(clip.WaypointValues.Count == 1 ? "" : "s")} from {loco.Ident}.");
            WaypointWindow.Shared?.RebuildIfVisible();
        }

        public void PasteQueueFromClipboard(BaseLocomotive loco)
        {
            if (loco == null || !HasClipboardQueue) return;

            var ordersHelper = _autoEngineerService.GetOrdersHelper(loco);
            if (ordersHelper.Mode != AutoEngineerMode.Waypoint)
            {
                int mph = ordersHelper.Orders.MaxSpeedMph > 0 ? ordersHelper.Orders.MaxSpeedMph : 35;
                ordersHelper.SetOrdersValue(AutoEngineerMode.Waypoint, null, mph, null, null);
            }

            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            _undoService?.RecordSnapshot(state);
            bool wasEmpty = state.Waypoints.Count == 0;
            if (wasEmpty && state.IsPaused)
                state.IsPaused = false;
            bool startPaused = wasEmpty && ShouldStartPausedForPlanning();

            List<ManagedWaypoint> rawClipboard = _clipboard.WaypointValues
                .Select(ManagedWaypoint.FromPropertyValue)
                .Where(w => w != null)
                .ToList();
            List<ManagedWaypoint> pastedCopies = CopyWaypointsRemappingLinks(rawClipboard, loco: loco);
            state.Waypoints.AddRange(pastedCopies);
            int pasted = pastedCopies.Count;

            if (pasted == 0)
                return;

            if (wasEmpty)
            {
                state.RepeatQueue = _clipboard.RepeatQueue;
                state.RepeatMaxLaps = _clipboard.RepeatMaxLaps;
                state.RepeatLapsCompleted = 0;
                state.RepeatUntilTimeString = _clipboard.RepeatUntilTimeString ?? "";
                state.RepeatLapAnchorWaypointId = _clipboard.RepeatQueue ? state.Waypoints[0].Id : "";
                state.ChainRouteId = _clipboard.ChainRouteId ?? "";
                if (_clipboard.SmartSignals.HasValue)
                    state.SmartSignals = _clipboard.SmartSignals;
                state.Priority = _clipboard.Priority;
                if (startPaused)
                {
                    state.IsPaused = true;
                    state.Waypoints[0].StatusLabel = "Paused (planning)";
                }
            }

            ModStateManager.Shared.SaveLocoWaypointState(loco.id, state);
            global::UI.Common.Toast.Present($"Pasted {pasted} waypoint{(pasted == 1 ? "" : "s")} to {loco.Ident}.");
            RestartCoroutine();
        }

        public void InsertWaypoint(BaseLocomotive loco, ManagedWaypoint waypoint, string beforeWaypointId)
        {
            LocoWaypointState locoState = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            _undoService?.RecordSnapshot(locoState);

            _refuelService.CheckNearbyFuelLoaders(waypoint);

            int beforeWaypointIndex = locoState.Waypoints.FindIndex(w => w.Id == beforeWaypointId);

            if (beforeWaypointIndex < 0)
            {
                ModLocator.Loader.LogError($"Insert waypoint for loco {loco.Ident} could not find the index for the before waypoint id {beforeWaypointId}. Setting to 0 instead.");
                beforeWaypointIndex = 0;
            }

            if (beforeWaypointIndex == 0 && locoState.Waypoints.Count > 0)
            {
                ManagedWaypoint displaced = locoState.Waypoints[0];
                if (displaced != null)
                {
                    displaced.StatusLabel = string.Empty;
                    displaced.CurrentlyWaiting = false;
                }
            }

            ModLocator.Loader.LogDebug($"Attempting to insert waypoint at {beforeWaypointIndex} for loco {waypoint.Locomotive.Ident} with existing waypoint list of {locoState.Waypoints.Count}");
            locoState.Waypoints.Insert(beforeWaypointIndex, waypoint);

            ModLocator.Loader.LogDebug($"Saving loco queue state after inserting waypoint for loco id: {loco.id}");
            ModStateManager.Shared.SaveLocoWaypointState(loco.id, locoState);
            ConsistForecastService.InvalidateCache();

            // If inserted at index 0 while active (not paused), immediately dispatch the new waypoint #1 to Auto Engineer.
            if (beforeWaypointIndex == 0 && !locoState.IsPaused && locoState.Locomotive != null)
            {
                AutoEngineerOrdersHelper ordersHelper = _autoEngineerService.GetOrdersHelper(locoState.Locomotive);
                if (_autoEngineerService.IsInWaypointMode(ordersHelper))
                {
                    SendToFirstWaypoint(locoState, ordersHelper);
                }
            }

            ModLocator.Loader.Log($"Inserted waypoint for {waypoint.Locomotive.Ident} to {waypoint.Location} at index {beforeWaypointIndex}");
            RestartCoroutine();
        }

        public void AddWaypointsFromRoute(BaseLocomotive loco, RouteDefinition route)
        {
            if (loco == null || route == null) return;

            if (route.Waypoints == null || route.Waypoints.Count == 0) return;

            ModLocator.Loader.LogDebug($"Adding waypoints from {route.Name} to {loco.Ident} queue");

            var state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            bool wasEmpty = state.Waypoints.Count == 0;
            if (wasEmpty && state.IsPaused)
            {
                state.IsPaused = false;
            }

            List<ManagedWaypoint> copiedFromRoute = CopyWaypointsRemappingLinks(route.Waypoints, loco: loco);
            state.Waypoints.AddRange(copiedFromRoute);
            int validWaypointsAdded = copiedFromRoute.Count;

            if (wasEmpty && validWaypointsAdded > 0)
            {
                state.RepeatQueue = route.RepeatQueue;
                state.RepeatMaxLaps = route.RepeatMaxLaps;
                state.RepeatLapsCompleted = 0;
                state.RepeatUntilTimeString = route.RepeatUntilTimeString ?? "";
                state.RepeatLapAnchorWaypointId = route.RepeatQueue ? state.Waypoints[0].Id : "";
                state.ChainRouteId = route.ChainRouteId ?? "";
                if (route.SmartSignals.HasValue)
                {
                    state.SmartSignals = route.SmartSignals;
                }
                if (route.Priority.HasValue)
                {
                    state.Priority = route.Priority.Value;
                }
            }
            ModLocator.Loader.LogDebug($"Saving loco queue state after adding waypoints from route id {route.Id} for loco id: {loco.id}");
            ModStateManager.Shared.SaveLocoWaypointState(loco.id, state);
            ModLocator.Loader.Log($"Added {validWaypointsAdded} waypoints for {loco.Ident} from route {route.Name}");
            RestartCoroutine();
        }

        private void HandleLoopingRoutes()
        {
            try
            {
                TryHandleLoopingRoutes();
            }
            catch (Exception e)
            {
                throw new QueueTickException("Failed to handle looping routes", e);
            }
        }

        private void TryHandleLoopingRoutes()
        {
            IEnumerable<RouteAssignment> assignmentsToCheck = ModStateManager.Shared.RouteAssignments.Values.Where(ra => ra.Loop);

            foreach (var assignment in assignmentsToCheck)
            {
                LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(assignment.LocoId);
                if (state.Waypoints.Count == 0)
                {
                    if (TrainController.Shared.TryGetCarForId(assignment.LocoId, out Car loco) && loco is BaseLocomotive)
                    {
                        RouteDefinition route = RouteRegistry.GetById(assignment.RouteId);
                        if (route == null)
                        {
                            ModLocator.Loader.LogError($"Failed to find route matching id {assignment.RouteId}");
                            ModStateManager.Shared.RemoveRouteAssignment(assignment.LocoId);
                            continue;
                        }
                        AddWaypointsFromRoute((BaseLocomotive)loco, route);
                    }
                    else
                    {
                        ModLocator.Loader.LogError($"Failed to find loco matching id {assignment.LocoId}");
                        ModStateManager.Shared.RemoveRouteAssignment(assignment.LocoId);
                        continue;
                    }
                }
            }
        }

        public void RemoveWaypoint(ManagedWaypoint waypoint)
        {
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(waypoint.LocomotiveId);
            int index = state.Waypoints.FindIndex(w => w.Id == waypoint.Id);

            if (index < 0)
            {
                ModLocator.Loader.LogError($"Failed to find waypoint to remove by id {waypoint.Id}");
                return;
            }

            // Record undo snapshot when the user manually deletes (skip when auto-completing active unresolved waypoint)
            bool isAutoCompleting = state.UnresolvedWaypoint != null && state.UnresolvedWaypoint.Id == waypoint.Id;
            if (!isAutoCompleting)
            {
                _undoService?.RecordSnapshot(state);
            }

            ManagedWaypoint waypointToRemove = state.Waypoints[index];

            if (state.UnresolvedWaypoint != null && waypointToRemove.Id == state.UnresolvedWaypoint.Id)
            {
                state.UnresolvedWaypoint = null;
                _conductorMeetService?.CancelYield(state.LocomotiveId);
                _stuckWatchdog?.ClearLoco(state.Locomotive);
            }

            state.Waypoints.RemoveAt(index);
            WaypointWindow.EvictDestinationOptionsCache(waypoint.Id);

            if (state.Waypoints.Count == 0)
            {
                state.IsPaused = false;
                state.PauseAfterCurrent = false;
                state.RepeatQueue = false;
                state.RepeatLapsCompleted = 0;
                state.RepeatLapAnchorWaypointId = "";
            }

            ModLocator.Loader.LogDebug($"Saving loco queue state after removing waypoint {waypoint.Id} for loco id: {waypoint.LocomotiveId}");
            ModStateManager.Shared.SaveLocoWaypointState(state.LocomotiveId, state);
            ConsistForecastService.InvalidateCache();
        }

        public void SetPaused(string locoId, bool paused)
        {
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(locoId);
            _stuckWatchdog?.ClearLoco(state.Locomotive);
            if (paused)
            {
                // Never persist an empty paused state: otherwise future waypoints added to this
                // locomotive silently sit paused without starting to move.
                if (state.Waypoints.Count == 0)
                {
                    if (state.Locomotive != null)
                    {
                        _autoEngineerService.CancelActiveOrders(state.Locomotive);
                    }
                    if (state.IsPaused)
                    {
                        state.IsPaused = false;
                        state.PauseAfterCurrent = false;
                        ModStateManager.Shared.SaveLocoWaypointState(locoId, state);
                    }
                    return;
                }

                if (state.IsPaused) return;
                state.IsPaused = true;
                state.PauseAfterCurrent = false;
                state.UnresolvedWaypoint = null;
                _conductorMeetService?.CancelYield(locoId);
                if (state.Locomotive != null)
                {
                    _autoEngineerService.CancelActiveOrders(state.Locomotive);
                }
                state.Waypoints[0].StatusLabel = "Paused";
                ModStateManager.Shared.SaveLocoWaypointState(locoId, state);
                return;
            }

            if (!state.IsPaused) return;
            state.IsPaused = false;
            ModStateManager.Shared.SaveLocoWaypointState(locoId, state);

            if (state.Waypoints.Count > 0 && state.Locomotive != null)
            {
                AutoEngineerOrdersHelper ordersHelper = _autoEngineerService.GetOrdersHelper(state.Locomotive);
                if (!_autoEngineerService.IsInWaypointMode(ordersHelper))
                {
                    int mph = ordersHelper.Orders.MaxSpeedMph > 0 ? ordersHelper.Orders.MaxSpeedMph : GetPreferredSpeedMph(state.LocomotiveId);
                    ordersHelper.SetOrdersValue(AutoEngineerMode.Waypoint, null, maxSpeedMph: mph, null, null);
                }
                else
                {
                    EnsureNonZeroWaypointSpeed(state.Locomotive, ordersHelper, notify: true);
                }
                SendToFirstWaypoint(state, ordersHelper);
                RestartCoroutine();
            }
        }

        public void TogglePauseAfterCurrent(string locoId)
        {
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(locoId);
            state.PauseAfterCurrent = !state.PauseAfterCurrent;
            ModStateManager.Shared.SaveLocoWaypointState(locoId, state);
        }

        public void ToggleYieldToConductor(string locoId)
        {
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(locoId);
            bool current = state.YieldToConductor ?? ModLocator.Settings.YieldToConductorByDefault;
            state.YieldToConductor = !current;
            if (!state.YieldToConductor.Value)
            {
                _conductorMeetService?.CancelYield(locoId);
            }
            ModStateManager.Shared.SaveLocoWaypointState(locoId, state);
        }

        public void ToggleSmartSignals(string locoId)
        {
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(locoId);
            bool current = state.SmartSignals ?? ModLocator.Settings.SmartSignalsByDefault;
            state.SmartSignals = !current;
            ModStateManager.Shared.SaveLocoWaypointState(locoId, state);
        }

        public void ToggleRepeatQueue(string locoId)
        {
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(locoId);
            state.RepeatQueue = !state.RepeatQueue;
            if (state.RepeatQueue)
            {
                state.RepeatLapsCompleted = 0;
                state.RepeatLapAnchorWaypointId = state.Waypoints.FirstOrDefault()?.Id ?? "";
                _lapStartTimeByLocoId[locoId] = Time.unscaledTime;
            }
            else
            {
                state.RepeatLapAnchorWaypointId = "";
            }
            ModStateManager.Shared.SaveLocoWaypointState(locoId, state);
        }

        public void SetRepeatAndChainOptions(string locoId, bool repeat, int maxLaps, string untilTime, string chainRouteId)
        {
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(locoId);
            bool wasRepeating = state.RepeatQueue;
            state.RepeatQueue = repeat;
            state.RepeatMaxLaps = Math.Max(0, maxLaps);
            state.RepeatUntilTimeString = (untilTime ?? "").Trim();
            state.ChainRouteId = chainRouteId ?? "";

            if (repeat && !wasRepeating)
            {
                state.RepeatLapsCompleted = 0;
                state.RepeatLapAnchorWaypointId = state.Waypoints.FirstOrDefault()?.Id ?? "";
                _lapStartTimeByLocoId[locoId] = Time.unscaledTime;
            }
            else if (repeat && string.IsNullOrEmpty(state.RepeatLapAnchorWaypointId))
            {
                state.RepeatLapAnchorWaypointId = state.Waypoints.FirstOrDefault()?.Id ?? "";
            }
            else if (!repeat)
            {
                state.RepeatLapAnchorWaypointId = "";
            }

            ModStateManager.Shared.SaveLocoWaypointState(locoId, state);
        }

        private void HandleRepeatOnWaypointComplete(string locoId, ManagedWaypoint completedWp)
        {
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(locoId);
            int idx = state.Waypoints.FindIndex(w => w.Id == completedWp.Id);
            if (idx < 0)
                return;

            if (state.UnresolvedWaypoint != null && state.UnresolvedWaypoint.Id == completedWp.Id)
            {
                state.UnresolvedWaypoint = null;
                _conductorMeetService?.CancelYield(locoId);
            }

            if (string.IsNullOrEmpty(state.RepeatLapAnchorWaypointId))
            {
                state.RepeatLapAnchorWaypointId = completedWp.Id;
                _lapStartTimeByLocoId[locoId] = Time.unscaledTime;
            }
            else if (!state.Waypoints.Any(w => w.Id == state.RepeatLapAnchorWaypointId))
            {
                state.RepeatLapAnchorWaypointId = state.Waypoints[0].Id;
            }

            ManagedWaypoint wp = state.Waypoints[idx];
            state.Waypoints.RemoveAt(idx);
            wp.ResetForNextLap();
            state.Waypoints.Add(wp);

            bool completedLap = state.Waypoints.Count == 1 || state.Waypoints[0].Id == state.RepeatLapAnchorWaypointId;
            if (completedLap)
            {
                float now = Time.unscaledTime;
                if (_lapStartTimeByLocoId.TryGetValue(locoId, out float lastStart) && now - lastStart < 2f)
                {
                    state.IsPaused = true;
                    state.Waypoints[0].StatusLabel = "Paused (loop finished immediately)";
                    ModStateManager.Shared.SaveLocoWaypointState(locoId, state);
                    global::UI.Common.Toast.Present($"{state.Locomotive?.DisplayName ?? locoId}: repeat paused — loop finished immediately");
                    ModLocator.Loader.Log($"WQP: repeat anti-spin paused {locoId}");
                    return;
                }
                _lapStartTimeByLocoId[locoId] = now;
                state.RepeatLapsCompleted++;

                bool reachedMaxLaps = state.RepeatMaxLaps > 0 && state.RepeatLapsCompleted >= state.RepeatMaxLaps;
                bool reachedUntilTime = !string.IsNullOrEmpty(state.RepeatUntilTimeString)
                    && IsWithinRepeatStopWindow(state.RepeatUntilTimeString);

                if (reachedMaxLaps || reachedUntilTime)
                {
                    string reason = reachedMaxLaps
                        ? $"completed {state.RepeatLapsCompleted} lap{(state.RepeatLapsCompleted == 1 ? "" : "s")}"
                        : $"reached {state.RepeatUntilTimeString}";
                    ModLocator.Loader.Log($"WQP: {state.Locomotive?.Ident.ToString() ?? locoId} ending repeat loop ({reason})");
                    global::UI.Common.Toast.Present($"{state.Locomotive?.DisplayName ?? locoId}: repeat finished ({reason})");
                    state.RepeatQueue = false;
                    state.RepeatLapsCompleted = 0;
                    state.RepeatLapAnchorWaypointId = "";
                    state.Waypoints.Clear();
                }
            }

            ModStateManager.Shared.SaveLocoWaypointState(locoId, state);
        }

        private bool TryStartChainedRoute(LocoWaypointState state, AutoEngineerOrdersHelper ordersHelper)
        {
            string chainId = state.ChainRouteId;
            state.ChainRouteId = "";

            RouteDefinition chainRoute = RouteRegistry.GetById(chainId);
            if (chainRoute == null || chainRoute.Waypoints == null || chainRoute.Waypoints.Count == 0)
            {
                ModLocator.Loader.Log($"WQP: chained route '{chainId}' for {state.Locomotive?.Ident} is missing or empty.");
                ModStateManager.Shared.SaveLocoWaypointState(state.LocomotiveId, state);
                return false;
            }

            float now = Time.unscaledTime;
            if (_lapStartTimeByLocoId.TryGetValue(state.LocomotiveId, out float lastStart) && now - lastStart < 2f)
            {
                ModLocator.Loader.Log($"WQP: chained route anti-spin stopped chain to '{chainRoute.Name}' for {state.Locomotive?.Ident}");
                ModStateManager.Shared.SaveLocoWaypointState(state.LocomotiveId, state);
                return false;
            }
            _lapStartTimeByLocoId[state.LocomotiveId] = now;

            int added = 0;
            foreach (var rw in chainRoute.Waypoints)
            {
                if (rw.TryCopyForRoute(out ManagedWaypoint copy, loco: state.Locomotive))
                {
                    state.Waypoints.Add(copy);
                    added++;
                }
            }

            if (added == 0)
            {
                ModStateManager.Shared.SaveLocoWaypointState(state.LocomotiveId, state);
                return false;
            }

            state.RepeatQueue = chainRoute.RepeatQueue;
            state.RepeatMaxLaps = chainRoute.RepeatMaxLaps;
            state.RepeatLapsCompleted = 0;
            state.RepeatUntilTimeString = chainRoute.RepeatUntilTimeString ?? "";
            state.RepeatLapAnchorWaypointId = chainRoute.RepeatQueue ? state.Waypoints[0].Id : "";
            state.ChainRouteId = chainRoute.ChainRouteId ?? "";
            if (chainRoute.SmartSignals.HasValue)
            {
                state.SmartSignals = chainRoute.SmartSignals;
            }

            ModStateManager.Shared.SaveLocoWaypointState(state.LocomotiveId, state);
            ModLocator.Loader.Log($"WQP: {state.Locomotive.Ident} chained to saved route '{chainRoute.Name}' ({added} waypoints).");
            global::UI.Common.Toast.Present($"{state.Locomotive.DisplayName}: starting route \"{chainRoute.Name}\"");
            SendToFirstWaypoint(state, ordersHelper);
            return true;
        }

        private static bool IsWithinRepeatStopWindow(string timeString)
        {
            if (!global::Model.Ops.Timetable.TimetableReader.TryParseTime(timeString, out global::Model.Ops.Timetable.TimetableTime stopTime))
                return false;

            const int MinutesPerDay = 24 * 60;
            const int StopWindowMinutes = 6 * 60;
            int nowMin = ((int)(TimeWeather.Now.TotalSeconds / 60)) % MinutesPerDay;
            int elapsedSinceTarget = (nowMin - stopTime.Minutes + MinutesPerDay) % MinutesPerDay;
            return elapsedSinceTarget < StopWindowMinutes;
        }

        public void SetResumeConductorWhenDone(string locoId, bool resume)
        {
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(locoId);
            state.ResumeConductorWhenDone = resume;
            ModStateManager.Shared.SaveLocoWaypointState(locoId, state);
        }

        public void DuplicateWaypoint(ManagedWaypoint waypoint)
        {
            if (waypoint == null) return;
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(waypoint.LocomotiveId);
            int idx = state.Waypoints.FindIndex(w => w.Id == waypoint.Id);
            if (idx < 0) return;

            ManagedWaypoint copy = waypoint.DuplicateForSameLoco();
            state.Waypoints.Insert(idx + 1, copy);
            ModStateManager.Shared.SaveLocoWaypointState(state.LocomotiveId, state);
        }

        public void ReverseQueue(string locoId)
        {
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(locoId);
            if (state.Waypoints.Count < 2) return;
            _undoService?.RecordSnapshot(state);

            _conductorMeetService?.CancelYield(locoId);
            bool hadActive = state.UnresolvedWaypoint != null;
            state.Waypoints.Reverse();
            if (hadActive && !state.IsPaused)
            {
                state.UnresolvedWaypoint = state.Waypoints.FirstOrDefault();
            }
            // HostHandleQueueDidChange will send the new first waypoint if hadActive && !IsPaused;
            // otherwise the next tick sends it once active/unpaused.
            ModStateManager.Shared.SaveLocoWaypointState(locoId, state);
        }

        public void RetryWaypointError(ManagedWaypoint waypoint)
        {
            if (waypoint == null) return;
            _backOffAttemptedWpIds.Remove(waypoint.Id);
            waypoint.Errors.Clear();
            waypoint.StatusLabel = "Retrying";
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(waypoint.LocomotiveId);
            if (state != null)
            {
                int idx = state.Waypoints.FindIndex(w => w.Id == waypoint.Id);
                if (idx >= 0) state.Waypoints[idx] = waypoint;
                if (state.IsPaused) state.IsPaused = false;
                ModStateManager.Shared.SaveLocoWaypointState(waypoint.LocomotiveId, state);
            }
            else
            {
                UpdateWaypoint(waypoint);
            }
            RestartCoroutine();
        }

        public void SkipWaypoint(ManagedWaypoint waypoint)
        {
            if (waypoint == null) return;
            LocoWaypointState before = ModStateManager.Shared.GetLocoWaypointState(waypoint.LocomotiveId);
            bool isActive = (before.UnresolvedWaypoint != null && before.UnresolvedWaypoint.Id == waypoint.Id)
                || (before.Waypoints.Count > 0 && before.Waypoints[0].Id == waypoint.Id);

            _historyService?.Record(waypoint.LocomotiveId, waypoint, "Skipped");
            if (isActive && waypoint.Locomotive != null)
            {
                _stuckWatchdog?.ClearLoco(waypoint.Locomotive);
                _autoEngineerService.CancelActiveOrders(waypoint.Locomotive);
            }
            RemoveWaypoint(waypoint);
            if (!isActive)
            {
                return;
            }

            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(waypoint.LocomotiveId);
            if (!state.IsPaused && state.Waypoints.Count > 0 && state.Locomotive != null)
            {
                AutoEngineerOrdersHelper ordersHelper = _autoEngineerService.GetOrdersHelper(state.Locomotive);
                if (_autoEngineerService.IsInWaypointMode(ordersHelper))
                {
                    SendToFirstWaypoint(state, ordersHelper);
                }
            }
        }

        public ManagedWaypoint AddInPlaceWaypoint(BaseLocomotive loco, Action<ManagedWaypoint> configure, bool pauseIfFirst, string beforeWaypointId = null)
        {
            if (loco == null || !loco.LocationF.IsValid)
                return null;

            var ordersHelper = _autoEngineerService.GetOrdersHelper(loco);
            if (ordersHelper.Mode != AutoEngineerMode.Waypoint)
            {
                int mph = ordersHelper.Orders.MaxSpeedMph > 0 ? ordersHelper.Orders.MaxSpeedMph : 35;
                ordersHelper.SetOrdersValue(AutoEngineerMode.Waypoint, null, mph, null, null);
            }

            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            _undoService?.RecordSnapshot(state);
            bool wasEmpty = state.Waypoints.Count == 0;
            if (wasEmpty && state.IsPaused)
                state.IsPaused = false;

            Location loc = loco.LocationF.Clamped();
            var orderWpt = new OrderWaypoint(Graph.LocationToString(loc), null);
            ManagedWaypoint waypoint = new ManagedWaypoint(loco, orderWpt)
            {
                ExecuteInPlace = true,
                StopAtWaypoint = true,
                CountUncoupledFromNearestToWaypoint = false, // default: cut from rear of train
            };
            configure?.Invoke(waypoint);

            int insertIdx = state.Waypoints.Count;
            if (!string.IsNullOrEmpty(beforeWaypointId))
            {
                int found = state.Waypoints.FindIndex(w => w.Id == beforeWaypointId);
                if (found >= 0) insertIdx = found;
            }

            if (insertIdx == 0 && state.Waypoints.Count > 0)
            {
                ManagedWaypoint displaced = state.Waypoints[0];
                if (displaced != null)
                {
                    displaced.StatusLabel = string.Empty;
                    displaced.CurrentlyWaiting = false;
                }
            }

            state.Waypoints.Insert(insertIdx, waypoint);

            bool shouldPause = insertIdx == 0 && (pauseIfFirst || (wasEmpty && ShouldStartPausedForPlanning()));
            if (shouldPause)
            {
                state.IsPaused = true;
                waypoint.StatusLabel = pauseIfFirst ? "Paused (configure & Start)" : "Paused (planning)";
                if (ordersHelper.Orders.Waypoint.HasValue)
                {
                    ordersHelper.ClearWaypoint();
                }
            }

            ModStateManager.Shared.SaveLocoWaypointState(loco.id, state);
            ConsistForecastService.InvalidateCache();

            if (insertIdx == 0 && !state.IsPaused && _autoEngineerService.IsInWaypointMode(ordersHelper))
            {
                SendToFirstWaypoint(state, ordersHelper);
            }

            ModLocator.Loader.Log($"WQP: added in-place action at index {insertIdx} (paused={shouldPause}) for {loco.Ident}");
            RestartCoroutine();
            return waypoint;
        }

        public void AddIndustryTrackWaypoint(BaseLocomotive loco, IEnumerable<TrackSpan> spans, string name = null)
        {
            if (loco == null || spans == null) return;
            Location target = WaybillDeliveryService.PickFarEndTarget(loco, spans, out _);
            if (!target.IsValid) return;
            AddLocationWaypoint(loco, target, name);
        }

        public void AddLocationWaypoint(BaseLocomotive loco, Location loc, string name = null)
        {
            if (loco == null || !loc.IsValid) return;
            var ordersHelper = _autoEngineerService.GetOrdersHelper(loco);
            if (ordersHelper.Mode != AutoEngineerMode.Waypoint)
            {
                int mph = ordersHelper.Orders.MaxSpeedMph > 0 ? ordersHelper.Orders.MaxSpeedMph : 35;
                ordersHelper.SetOrdersValue(AutoEngineerMode.Waypoint, null, mph, null, null);
            }

            var orderWpt = new OrderWaypoint(Graph.LocationToString(loc.Clamped()), null);
            AddWaypoint(loco, orderWpt, isReplacing: false, isInsertingNext: false);

            if (!string.IsNullOrEmpty(name) || SmartSwitchingService.IsDeadEndTrack(loc.segment))
            {
                LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
                var added = state.Waypoints.LastOrDefault();
                if (added != null)
                {
                    if (!string.IsNullOrEmpty(name))
                        added.Name = name;
                    if (SmartSwitchingService.IsDeadEndTrack(loc.segment))
                        added.SmartDeadEndEntrance = true;
                    UpdateWaypoint(added);
                }
            }
        }

        public void SaveQueueAsRoute(BaseLocomotive loco, string routeName, string section)
        {
            if (loco == null || string.IsNullOrWhiteSpace(routeName)) return;
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            if (state.Waypoints.Count == 0) return;

            RouteDefinition route = new RouteDefinition
            {
                Name = routeName.Trim(),
                Section = section?.Trim() ?? "",
                RepeatQueue = state.RepeatQueue,
                RepeatMaxLaps = state.RepeatMaxLaps,
                RepeatUntilTimeString = state.RepeatUntilTimeString ?? "",
                ChainRouteId = state.ChainRouteId ?? "",
                SmartSignals = state.SmartSignals,
                Priority = state.Priority,
            };
            route.Waypoints = CopyWaypointsRemappingLinks(state.Waypoints, loco: null);
            ModStateManager.Shared.SaveRoute(route);
            ModLocator.Loader.Log($"WQP: saved {route.Waypoints.Count} waypoints from {loco.Ident} as route '{route.Name}'.");
        }

        public void RemoveCurrentWaypoint(string locoId)
        {
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(locoId);
            if (state.Waypoints.Count > 0)
            {
                RemoveWaypoint(state.Waypoints[0]);
            }
        }

        public void UpdateWaypoint(ManagedWaypoint waypoint)
        {
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(waypoint.LocomotiveId);

            int index = state.Waypoints.FindIndex(w => w.Id == waypoint.Id);

            if (index < 0)
            {
                ModLocator.Loader.LogError($"Failed to find waypoint to update by id {waypoint.Id}");
                return;
            }

            state.Waypoints[index] = waypoint;

            // Only keep UnresolvedWaypoint in sync if this waypoint is already the active
            // unresolved waypoint; never promote a null UnresolvedWaypoint without sending to AE.
            if (state.UnresolvedWaypoint != null && state.UnresolvedWaypoint.Id == waypoint.Id)
            {
                state.UnresolvedWaypoint = waypoint;
            }

            ModLocator.Loader.LogDebug($"Saving loco queue state after updating waypoint {waypoint.Id} for loco id: {waypoint.LocomotiveId}");
            ModStateManager.Shared.SaveLocoWaypointState(state.LocomotiveId, state);
            ConsistForecastService.InvalidateCache();
        }

        internal void OnWaypointLocationAdjusted(ManagedWaypoint waypoint)
        {
            if (waypoint == null || string.IsNullOrEmpty(waypoint.LocomotiveId))
                return;

            ConsistForecastService.InvalidateCache();
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(waypoint.LocomotiveId);
            if (state == null || state.IsPaused || state.Locomotive == null || state.Waypoints.Count == 0)
                return;

            if (state.Waypoints[0].Id == waypoint.Id && !waypoint.CurrentlyWaiting && !waypoint.CurrentlyRefueling)
            {
                AutoEngineerOrdersHelper ordersHelper = _autoEngineerService.GetOrdersHelper(state.Locomotive);
                if (_autoEngineerService.IsInWaypointMode(ordersHelper))
                {
                    SendToFirstWaypoint(state, ordersHelper);
                }
            }
        }

        public void ReorderWaypoint(ManagedWaypoint waypoint, int newIndex)
        {
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(waypoint.LocomotiveId);
            int oldIndex = state.Waypoints.FindIndex(w => w.Id == waypoint.Id);
            if (oldIndex < 0) return;
            _undoService?.RecordSnapshot(state);

            state.Waypoints.RemoveAt(oldIndex);

            if (newIndex > oldIndex)
            {
                newIndex--; // the actual index could have shifted due to the removal
            }

            state.Waypoints.Insert(newIndex, waypoint);

            if (state.UnresolvedWaypoint != null && !state.IsPaused)
            {
                state.UnresolvedWaypoint = state.Waypoints.FirstOrDefault();
            }

            ModLocator.Loader.LogDebug($"Saving loco queue state after reordering waypoint {waypoint.Id} for loco id: {waypoint.LocomotiveId}");
            ModStateManager.Shared.SaveLocoWaypointState(state.LocomotiveId, state);
        }

        public void RerouteCurrentWaypoint(string locoId)
        {
            _pendingRouteOccupancyCheck.Add(locoId);
            if (ModStateManager.Shared != null)
            {
                var st = ModStateManager.Shared.GetLocoWaypointState(locoId);
                if (st?.UnresolvedWaypoint != null)
                    _backOffAttemptedWpIds.Remove(st.UnresolvedWaypoint.Id);
            }
            // Suppress route-requester chatter for a few seconds around a reroute, but
            // keep planning errors (e.g. "Route to waypoint is blocked.") visible after.
            _suppressRouteMessagesUntilByLocoId[locoId] = Time.realtimeSinceStartup + 5f;
            ModLocator.Loader.Log($"WQP: reroute requested for {DescribeLocoForLog(locoId)}.");
            StateManager.ApplyLocal(new AutoEngineerWaypointRerouteRequest(locoId));
        }

        private static string DescribeLocoForLog(string locoId)
        {
            try
            {
                if (TrainController.Shared != null && TrainController.Shared.TryGetCarForId(locoId, out Car car) && car != null)
                    return (car as BaseLocomotive)?.DisplayName ?? car.Ident.ToString();
            }
            catch { }
            return locoId;
        }

        /// <summary>
        /// Runs one tick after a reroute was applied: the game's planner only avoids cars at
        /// plan time, so check the new route's head for enemy cars and ask for another route
        /// once if it passes occupied track. Diagnostic logs make the next occurrence traceable.
        /// </summary>
        private void CheckReroutedRouteForOccupancy(LocoWaypointState entry, AutoEngineerOrdersHelper ordersHelper)
        {
            try
            {
                BaseLocomotive loco = entry.Locomotive;
                if (loco == null)
                    return;

                OrderWaypoint? waypoint = ordersHelper.Orders.Waypoint;

                List<Car> enemies = _routeAdvisorService.FindEnemyCarsOnRouteHead(loco, waypoint);
                if (enemies.Count == 0)
                {
                    ModLocator.Loader.LogDebug($"WQP: post-reroute occupancy check for {loco.Ident}: path ahead clear.");
                    return;
                }

                string carList = string.Join(", ", enemies.Take(4).Select(c => c.Ident.ToString()));
                if (enemies.Count > 4)
                    carList += $", +{enemies.Count - 4} more";

                ModLocator.Loader.Log($"WQP: rerouted route for {loco.Ident} passes occupied track ({carList}).");

                if (_rerouteRetriedForOccupancy.Add(entry.LocomotiveId))
                {
                    global::UI.Common.Toast.Present($"Waypoint Queue Plus: {loco.Ident} rerouted onto occupied track — requesting another route.");
                    RerouteCurrentWaypoint(entry.LocomotiveId);
                }
                else
                {
                    ModLocator.Loader.Log($"WQP: {loco.Ident} route still occupied after one retry ({carList}); following current route.");
                }
            }
            catch (Exception ex)
            {
                ModLocator.Loader?.LogDebug($"WQP: occupancy check failed for {entry.LocomotiveId}: {ex.Message}");
            }
        }

        public void RefreshCurrentWaypoint(BaseLocomotive locomotive, AutoEngineerOrdersHelper ordersHelper)
        {
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(locomotive.id);
            if (state.Waypoints.Count > 0)
            {
                ModLocator.Loader.Log($"Resetting current waypoint as active");
                SendToFirstWaypoint(state, ordersHelper);
            }
        }

        public bool TryGetActiveWaypointFor(BaseLocomotive loco, out ManagedWaypoint waypoint)
        {
            waypoint = null;

            if (loco == null)
                return false;

            // Find the LocoWaypointState for this locomotive
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);

            // The "active" waypoint is the unresolved one if present, otherwise the first in the list
            var active = state.UnresolvedWaypoint ?? state.Waypoints.FirstOrDefault();
            if (active == null)
                return false;

            waypoint = active;
            return true;
        }

        internal void SendToFirstWaypoint(LocoWaypointState state)
        {
            SendToFirstWaypoint(state, _autoEngineerService.GetOrdersHelper(state.Locomotive));
        }

        private void SendToFirstWaypoint(LocoWaypointState state, AutoEngineerOrdersHelper ordersHelper)
        {
            state = ModStateManager.Shared.GetLocoWaypointState(state.LocomotiveId);
            if (state.Waypoints.Count == 0) return;

            if (state.Locomotive != null)
            {
                _stuckWatchdog?.ClearLoco(state.Locomotive);
                _carService.UpdateCarsForAE(state.Locomotive);
            }

            ManagedWaypoint waypoint = state.Waypoints.First();

            if (waypoint.IsTurntableOrder && !waypoint.HasCompletedTurntable)
            {
                waypoint.StatusLabel = "Turntable: starting";
                state.UnresolvedWaypoint = waypoint;
                ModStateManager.Shared.SaveLocoWaypointState(state.LocomotiveId, state);
                ModLocator.Loader.Log($"Starting turntable order for {state.Locomotive?.Ident} at {waypoint.TurntableId}");
                return;
            }

            if (waypoint.ExecuteInPlace)
            {
                if (state.Locomotive != null && state.Locomotive.LocationF.IsValid)
                {
                    waypoint.OverwriteLocation(state.Locomotive.LocationF.Clamped());
                }
                waypoint.StatusLabel = "Executing here";
                state.UnresolvedWaypoint = waypoint;
                if (ordersHelper.Orders.Waypoint.HasValue)
                {
                    ordersHelper.ClearWaypoint();
                }
                ModStateManager.Shared.SaveLocoWaypointState(state.LocomotiveId, state);
                ModLocator.Loader.Log($"WQP: executing in-place step {waypoint.Id} for {state.Locomotive?.Ident}");
                return;
            }

            waypoint.StatusLabel = "Running to waypoint";

            state.UnresolvedWaypoint = waypoint;

            // Handle if the location needs to be reset back to the original mark in case the player reordered the waypoints
            if (!string.IsNullOrEmpty(waypoint.MarkLocationString))
            {
                Location originalLocation = Graph.Shared.ResolveLocationString(waypoint.MarkLocationString);
                waypoint.OverwriteLocation(originalLocation);
            }

            OrderWaypoint orderWaypoint;
            bool usedSpecializedPlan = false;
            if (!string.IsNullOrEmpty(waypoint.DeliveryTrackPositionId)
                && waypoint.CouplingSearchMode == ManagedWaypoint.CoupleSearchMode.None
                && !waypoint.CurrentlyCouplingBack
                && !waypoint.IsTurntableOrder
                && state.Locomotive != null)
            {
                DeliveryPlanResult delivPlan = WaybillDeliveryService.PlanSmartDelivery(
                    state.Locomotive,
                    waypoint.DeliveryTrackPositionId,
                    waypoint.DestinationSearchText);

                if (delivPlan.CannotFitSpotted)
                {
                    string warn = string.IsNullOrEmpty(delivPlan.WarningMessage)
                        ? $"Destination track doesn't have enough room to spot cars for {state.Locomotive.Ident}."
                        : delivPlan.WarningMessage;
                    waypoint.Errors.Clear();
                    waypoint.Errors.Add(new WaypointError(errorType: "Delivery", message: warn));
                    waypoint.StatusLabel = "Paused (track full)";
                    state.IsPaused = true;
                    state.UnresolvedWaypoint = null;
                    if (ordersHelper.Orders.Waypoint.HasValue)
                    {
                        ordersHelper.ClearWaypoint();
                    }
                    ModStateManager.Shared.SaveLocoWaypointState(state.LocomotiveId, state);
                    global::UI.Common.Toast.Present($"{state.Locomotive.Ident}: {warn}");
                    ErrorModalController.Shared?.ShowProcessingErrorModal(warn, "Delivery", waypoint);
                    ModLocator.Loader.Log($"WQP Delivery paused (track full): {state.Locomotive.Ident} — {warn}");
                    return;
                }

                bool wantsUncouple = waypoint.HasAnyUncouplingOrders || waypoint.HasAnyPostCouplingCutOrders;
                if (delivPlan.DeliverCount == 0)
                {
                    // No cars for this destination remain in the consist — clear stale cut/couple orders so we don't fail on arrival
                    if (waypoint.IsCoupling)
                    {
                        waypoint.CoupleToCarId = null;
                        waypoint.CoupleToCar = null;
                        waypoint.CoupleToCarEnd = null;
                    }
                    if (wantsUncouple)
                    {
                        waypoint.PostCouplingCutMode = ManagedWaypoint.PostCoupleCutType.None;
                        waypoint.UncouplingMode = ManagedWaypoint.UncoupleMode.None;
                        string tName = string.IsNullOrEmpty(waypoint.DestinationSearchText) ? waypoint.DeliveryTrackPositionId : waypoint.DestinationSearchText;
                        global::UI.Common.Toast.Present($"{state.Locomotive.Ident}: no cars left for {tName} — skipping uncouple");
                    }
                    orderWaypoint = delivPlan.ResolvedTarget.IsValid ? delivPlan.Order : default;
                    usedSpecializedPlan = delivPlan.ResolvedTarget.IsValid;
                }
                else if (delivPlan.CoupledToStanding && delivPlan.TargetCar != null)
                {
                    waypoint.CoupleToCarId = delivPlan.TargetCar.id;
                    waypoint.CoupleToCar = delivPlan.TargetCar;
                    waypoint.CoupleToCarEnd = delivPlan.TargetCarEnd;
                    waypoint.ArrivingEnd = delivPlan.Order.ArrivingEnd;
                    waypoint.BodyToward = delivPlan.Order.BodyToward;
                    waypoint.LocomotiveFrontEnd = PosedWaypoint.FrontEnd(state.Locomotive);
                    waypoint.ConnectAirOnCouple = false;
                    waypoint.ReleaseHandbrakesOnCouple = false;
                    waypoint.SmartDeadEndEntrance = false;
                    if (wantsUncouple)
                    {
                        waypoint.PostCouplingCutMode = ManagedWaypoint.PostCoupleCutType.Dropoff;
                        waypoint.UncouplingMode = ManagedWaypoint.UncoupleMode.ByDestinationTrack;
                        waypoint.UncoupleDestinationId = waypoint.DeliveryTrackPositionId;
                        waypoint.CountUncoupledFromNearestToWaypoint = true;
                    }
                    waypoint.StatusLabel = $"Delivering against {delivPlan.TargetCar.Ident}";
                    orderWaypoint = delivPlan.Order;
                    usedSpecializedPlan = true;
                    ModLocator.Loader.Log($"WQP Smart Delivery: {state.Locomotive.Ident} coupling to standing {delivPlan.TargetCar.Ident} for delivery ({delivPlan.DeliverCount} cars)");
                }
                else if (delivPlan.ResolvedTarget.IsValid)
                {
                    // Track is clear now — reset any prior standing-car coupling and refresh uncoupling direction from the live consist
                    if (waypoint.IsCoupling)
                    {
                        waypoint.CoupleToCarId = null;
                        waypoint.CoupleToCar = null;
                        waypoint.CoupleToCarEnd = null;
                        waypoint.PostCouplingCutMode = ManagedWaypoint.PostCoupleCutType.None;
                    }
                    if (wantsUncouple)
                    {
                        waypoint.UncouplingMode = ManagedWaypoint.UncoupleMode.ByDestinationTrack;
                        waypoint.UncoupleDestinationId = waypoint.DeliveryTrackPositionId;
                        waypoint.CountUncoupledFromNearestToWaypoint = delivPlan.IsPosed;
                    }
                    waypoint.ArrivingEnd = delivPlan.Order.ArrivingEnd;
                    waypoint.BodyToward = delivPlan.Order.BodyToward;
                    waypoint.LocomotiveFrontEnd = PosedWaypoint.FrontEnd(state.Locomotive);
                    orderWaypoint = delivPlan.Order;
                    usedSpecializedPlan = true;
                }
                else
                {
                    orderWaypoint = default;
                }
            }
            else if ((waypoint.WillCoupleBack || waypoint.WillCoupleToWaypointCut) && !waypoint.CurrentlyCouplingBack && !waypoint.IsCoupling && !waypoint.IsTurntableOrder)
            {
                string targetCarId = waypoint.WillCoupleToWaypointCut && !string.IsNullOrEmpty(waypoint.CoupleBackFromWaypointId)
                    ? (state.CutCarIdByWaypointId.TryGetValue(waypoint.CoupleBackFromWaypointId, out string byWp) ? byWp : null)
                    : state.LastLeftCarId;
                Car.End? recordedCutEnd = waypoint.WillCoupleToWaypointCut && !string.IsNullOrEmpty(waypoint.CoupleBackFromWaypointId)
                    ? (state.CutCarEndByWaypointId.TryGetValue(waypoint.CoupleBackFromWaypointId, out Car.End byEnd) ? (Car.End?)byEnd : null)
                    : state.LastLeftCarEnd;

                if (!string.IsNullOrEmpty(targetCarId)
                    && TrainController.Shared.TryGetCarForId(targetCarId, out Car cutCar)
                    && cutCar != null
                    && !cutCar.IsInBardo
                    && !state.Locomotive.EnumerateCoupled().Contains(cutCar)
                    && SmartSwitchingService.TryPlanCoupleToCut(
                        state.Locomotive,
                        cutCar,
                        out OrderWaypoint directCoupleOrder,
                        out Car chosenCar,
                        out _,
                        waypoint.CoupleBackCutEnd,
                        waypoint.CoupleBackTrainEnd,
                        recordedCutEnd))
                {
                    waypoint.CoupleToCarId = chosenCar.id;
                    waypoint.CurrentlyCouplingBack = true;
                    waypoint.StatusLabel = $"Coupling back to {chosenCar.Ident}";
                    orderWaypoint = directCoupleOrder;
                    usedSpecializedPlan = true;
                    ModLocator.Loader.Log($"WQP Direct Reconnect: {state.Locomotive?.Ident} routing directly to cut car {chosenCar.Ident} (cutEnd={waypoint.CoupleBackCutEnd}, trainEnd={waypoint.CoupleBackTrainEnd})");
                }
                else
                {
                    orderWaypoint = default;
                }
            }
            else if (waypoint.IsStationOrder && !waypoint.IsCoupling && !waypoint.IsTurntableOrder)
            {
                PassengerService.KeepUpcomingCoachDestinations(state.Locomotive, state.Waypoints);
                var stop = PassengerService.FindStop(waypoint.StationId);
                if (stop != null && PassengerService.TryPlanStationTarget(state.Locomotive, stop, waypoint.StationTrackSpanId, out Location stationTarget, out bool fellBack, out string stationFailure))
                {
                    if (fellBack)
                    {
                        global::UI.Common.Toast.Present($"{state.Locomotive?.DisplayName}: chosen track at {stop.DisplayName} wasn't reachable — using shortest route");
                    }
                    orderWaypoint = new OrderWaypoint(Graph.LocationToString(stationTarget.Clamped()), null);
                    usedSpecializedPlan = true;
                    ModLocator.Loader.Log($"WQP Station: {state.Locomotive?.Ident} routed to {stop.DisplayName} ({PassengerService.GetTrackLabel(stop, waypoint.StationTrackSpanId)})");
                }
                else
                {
                    orderWaypoint = default;
                }
            }
            else if (waypoint.SmartDeadEndEntrance && !waypoint.IsCoupling && !waypoint.IsTurntableOrder)
            {
                if (SmartSwitchingService.TryPlanSmartDeadEndOrder(state.Locomotive, waypoint.Location, out OrderWaypoint smartOrder, out string smartProblem))
                {
                    orderWaypoint = smartOrder;
                    usedSpecializedPlan = true;
                    ModLocator.Loader.Log($"WQP Smart Dead-End: {state.Locomotive?.Ident} pushing cars into dead end at {waypoint.Location}");
                }
                else
                {
                    if (!string.IsNullOrEmpty(smartProblem))
                    {
                        global::UI.Common.Toast.Present($"{state.Locomotive?.DisplayName}: couldn't push cars into dead end ({smartProblem}) — entering normally");
                    }
                    orderWaypoint = default;
                }
            }
            else
            {
                orderWaypoint = default;
            }

            if (usedSpecializedPlan)
            {
                // Station or smart dead-end order already planned above
            }
            else if (ModLocator.Settings.EnableWaypointOrientationFeature)
            {
                // Default to zero body length so it doesn't use a potentially outdated body length from when the waypoint was originally placed
                ModLocator.Loader.LogDebug($"Preparing to create orderWaypoint for {waypoint.ToString()}");
                ModLocator.Loader.LogDebug($"Location {waypoint.LocationString} | couple to car id {waypoint.CoupleToCarId} | couple to car end {(waypoint.CoupleToCarEnd == Car.End.F ? 'F' : 'R')} | arriving end {waypoint.ArrivingEnd} | body toward {waypoint.BodyToward}");

                var arrivingEndToUse = waypoint.ArrivingEnd;
                var bodyTowardToUse = waypoint.BodyToward;
                if (waypoint.PoseIndex != -1)
                {
                    var poseOption = WaypointPoseCycle.Options[waypoint.PoseIndex];

                    var currentNearSide = WaypointPoseCycle.NearSideOf(Graph.Shared.Current, waypoint.Location, waypoint.Locomotive, out _);

                    (WaypointEnd end, BodyToward side) = poseOption.ToOrderFields(waypoint.Locomotive, currentNearSide);
                    arrivingEndToUse = end;
                    bodyTowardToUse = side;
                }
                else if (waypoint.LocomotiveFrontEnd.HasValue)
                {
                    var currentLocoFrontEnd = PosedWaypoint.FrontEnd(state.Locomotive);
                    if (currentLocoFrontEnd != waypoint.LocomotiveFrontEnd.Value)
                    {
                        arrivingEndToUse = PosedWaypoint.Flipped(arrivingEndToUse);
                    }
                }

                if (waypoint.IsCoupling && waypoint.TryResolveCoupleToCar(out Car coupleTarget)
                    && SmartSwitchingService.TryPlanQueuedCoupleOrder(
                        state.Locomotive,
                        coupleTarget,
                        waypoint.CoupleToCarEnd,
                        waypoint.Location,
                        arrivingEndToUse,
                        out OrderWaypoint validatedCoupleOrder))
                {
                    orderWaypoint = validatedCoupleOrder;
                }
                else if (waypoint.IsCoupling && waypoint.CoupleToCarEnd.HasValue && waypoint.TryResolveCoupleToCar(out _))
                {
                    orderWaypoint = PosedWaypoint.CoupleOrder(state.Locomotive, Graph.Shared.Current, waypoint.CoupleToCar, waypoint.CoupleToCarEnd.Value, arrivingEndToUse);
                }
                else
                {
                    orderWaypoint = PosedWaypoint.Order(state.Locomotive, Graph.Shared.Current, waypoint.Location, arrivingEndToUse, bodyTowardToUse, coupleToCarId: waypoint.CoupleToCarId);
                }

                ModLocator.Loader.LogDebug($"PosedWaypoint.Order created the following orderWaypoint: location {orderWaypoint.LocationString} | couple to car id {orderWaypoint.CoupleToCarId} | couple to car end {(orderWaypoint.CoupleToCarEnd == Car.End.F ? 'F' : 'R')} | arriving end {orderWaypoint.ArrivingEnd} | body toward {orderWaypoint.BodyToward} | body length {orderWaypoint.BodyLength}");
            }
            else
            {
                orderWaypoint = new OrderWaypoint(waypoint.LocationString, waypoint.CoupleToCarId);
            }

            waypoint.MarkLocationString = waypoint.LocationString;
            Location orderLocation = Graph.Shared.ResolveLocationString(orderWaypoint.LocationString);
            waypoint.OverwriteLocation(orderLocation);

            EnsureNonZeroWaypointSpeed(state.Locomotive, ordersHelper);

            // If we're told to couple to a car we're ALREADY sitting right against (couplers within 4 m),
            // proactively back off first so AE has run-up distance instead of stalling or refusing to move.
            if (orderWaypoint.WantsCouple
                && state.Locomotive != null
                && TrainController.Shared.TryGetCarForId(orderWaypoint.CoupleToCarId, out Car closeTarget)
                && closeTarget != null
                && TryStartProactiveBackOffForCouple(waypoint, ordersHelper, closeTarget))
            {
                return;
            }

            // Persist UnresolvedWaypoint BEFORE SendToWaypoint so synchronous AutoEngineerPlanner
            // route-requester messages (e.g. "Already positioned at waypoint.") immediately see it.
            ModStateManager.Shared.SaveLocoWaypointState(state.LocomotiveId, state);

            ModLocator.Loader.Log($"Sending next waypoint for {state.Locomotive?.Ident} to {waypoint.Location}");
            HeadlightAutomationService.OnMoving(state.Locomotive);
            _autoEngineerService.SendToWaypoint(ordersHelper, orderWaypoint);
        }

        internal void RestartCoroutine()
        {
            if (Multiplayer.IsHost)
            {
                if (_coroutine == null)
                {
                    ModLocator.Loader.LogDebug($"Starting waypoint coroutine");
                    _coroutine = StartCoroutine(Ticker());
                }
                else
                {
                    ModLocator.Loader.LogDebug($"Restarting waypoint coroutine");
                    StopCoroutine(_coroutine);
                    _coroutine = StartCoroutine(Ticker());
                }
            }
        }
    }

}
