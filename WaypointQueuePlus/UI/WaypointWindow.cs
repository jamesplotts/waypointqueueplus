using Game;
using Game.Events;
using HarmonyLib;
using Model;
using Model.Ops;
using Model.Ops.Timetable;
using Network;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using TMPro;
using Track;
using UI;
using UI.Builder;
using UI.Common;
using UI.CompanyWindow;
using UI.Windows;
using UnityEngine;
using UnityEngine.UI;
using WaypointQueue.Model;
using WaypointQueue.Services;
using WaypointQueue.State;
using WaypointQueue.State.Events;

namespace WaypointQueue.UI
{
    public class WaypointWindow : MonoBehaviour
    {
        public static string WindowIdentifier => "WaypointPanel";
        public static string Title => "Waypoints";

        public static Vector2Int DefaultSize => new Vector2Int(450, 500);

        public static Window.Position DefaultPosition => Window.Position.LowerRight;

        public static Vector2Int DefaultMaxSize => new Vector2Int(650, Screen.height);

        public static WaypointWindow Shared { get; private set; }

        public bool IsVisible => WindowManager.Shared.IsWindowOpen(WindowIdentifier);

        private static readonly Dictionary<string, UIPanelBuilder> panelsByWaypointId = [];

        private static readonly Dictionary<string, List<DropdownOption>> _opsDestinationOptionsByWaypointId = [];

        public static void ClearStaticCaches()
        {
            panelsByWaypointId.Clear();
            _opsDestinationOptionsByWaypointId.Clear();
        }

        public static void EvictDestinationOptionsCache(string waypointId)
        {
            if (!string.IsNullOrEmpty(waypointId))
                _opsDestinationOptionsByWaypointId.Remove(waypointId);
        }

        private static CrewsPanelBuilder _crewsPanelBuilder => new();

        private string _selectedLocomotiveId;
        private float _scrollPosition;

        private UIPanelBuilder _scrollViewBuilder;

        private ICarService _carService;
        private RouteAdvisorService _routeAdvisorService;
        private ConductorMeetService _conductorMeetService;
        private QueueHistoryService _historyService;
        private UncouplingService _uncouplingService;
        private StuckWatchdogService _stuckWatchdog;

        private CustomWindow _customWindow;

        private readonly HashSet<string> _expandedWaypointIds = [];
        private readonly HashSet<string> _collapsedWaypointIds = [];
        private bool _showHistory;
        private bool _showFleetView;
        private ForecastRun _currentForecast;
        private QueueValidationReport _currentValidation;
        private bool _pendingFullRebuild;
        private readonly HashSet<string> _pendingWaypointRebuilds = [];
        private int _lastActiveFleetCount = -1;

        public void Register()
        {
            var waypointWindowDef = new CustomWindowDefinition
            {
                Title = Title,
                Identifier = WindowIdentifier,
                Config = WindowConfig.Resizable(DefaultSize, DefaultSize, DefaultMaxSize, DefaultPosition),
                BuilderAction = Populate
            };
            WindowManager.Shared.RegisterCustomWindow(waypointWindowDef);
        }

        public void Toggle()
        {
            if (WindowManager.Shared.IsWindowOpen(WindowIdentifier))
            {
                Hide();
            }
            else
            {
                Show();
            }

            CaptureCustomWindow();
        }

        private void CaptureCustomWindow()
        {
            if (_customWindow == null)
            {
                _customWindow = WindowManager.Shared.GetCustomWindow(WindowIdentifier);
                WindowManager.Shared.RegisterActiveWindow(WindowIdentifier, _customWindow.Window);
            }
        }

        protected void Awake()
        {
            Shared = this;
        }

        protected void OnDestroy()
        {
            Shared = null;
        }

        protected void OnEnable()
        {
            EventBus.Subscribe<WaypointDidUpdate>(this, OnWaypointDidUpdate);
            EventBus.Subscribe<QueueDidUpdate>(this, OnQueueDidUpdate);
            EventBus.Subscribe<WaypointWasAppended>(this, OnWaypointWasAppended);
            EventBus.Subscribe<SelectedCarChanged>(this, OnSelectedCarChanged);
            _carService = ModLocator.ServiceProvider.GetService<ICarService>();
            _routeAdvisorService = ModLocator.ServiceProvider.GetService<RouteAdvisorService>();
            _conductorMeetService = ModLocator.ServiceProvider.GetService<ConductorMeetService>();
            _historyService = ModLocator.ServiceProvider.GetService<QueueHistoryService>();
            _uncouplingService = ModLocator.ServiceProvider.GetService<UncouplingService>();
            _stuckWatchdog = ModLocator.ServiceProvider.GetService<StuckWatchdogService>();
        }

        protected void OnDisable()
        {
            EventBus.Unsubscribe(this);
        }

        private void Update()
        {
            if (!_pendingFullRebuild && _pendingWaypointRebuilds.Count == 0)
                return;

            if (!IsVisible || _customWindow == null)
            {
                _pendingFullRebuild = false;
                _pendingWaypointRebuilds.Clear();
                return;
            }

            if (IsAnyDropdownOpen())
                return;

            if (_pendingFullRebuild)
            {
                _pendingFullRebuild = false;
                _pendingWaypointRebuilds.Clear();
                RebuildWithScroll();
                return;
            }

            List<string> ids = [.. _pendingWaypointRebuilds];
            _pendingWaypointRebuilds.Clear();
            BaseLocomotive sel = TrainController.Shared?.SelectedLocomotive;
            LocoWaypointState st = sel != null ? ModStateManager.Shared.GetLocoWaypointState(sel.id) : null;
            _currentForecast = sel != null && st != null ? ConsistForecastService.Run(sel, st.Waypoints) : null;
            _currentValidation = sel != null && st != null ? QueueValidatorService.Validate(sel, st.Waypoints, _currentForecast) : null;
            foreach (string wpId in ids)
            {
                if (panelsByWaypointId.TryGetValue(wpId, out UIPanelBuilder pb))
                {
                    pb.Rebuild();
                }
            }
        }

        private bool IsAnyDropdownOpen()
        {
            if (_customWindow == null) return false;
            try
            {
                Transform content = _customWindow.Window?.contentRectTransform;
                if (content != null)
                {
                    foreach (TMP_Dropdown dd in content.GetComponentsInChildren<TMP_Dropdown>(false))
                    {
                        if (dd != null && dd.IsExpanded)
                            return true;
                    }
                }
                DropdownMenuItem openMenu = FindAnyObjectByType<DropdownMenuItem>();
                if (openMenu != null && openMenu.isActiveAndEnabled)
                    return true;
            }
            catch { }
            return false;
        }

        private void OnQueueDidUpdate(QueueDidUpdate queueDidUpdateEvent)
        {
            ModLocator.Loader.LogDebug($"OnQueueDidUpdate for {queueDidUpdateEvent.LocomotiveId}");
            ConsistForecastService.InvalidateCache();
            if (!IsVisible || _customWindow == null)
                return;

            int activeFleetCount = ModStateManager.Shared.LocoWaypointStates.Values
                .Count(s => s.Locomotive != null && (s.Waypoints.Count > 0 || s.ResumeConductorWhenDone));
            bool fleetCountChanged = activeFleetCount != _lastActiveFleetCount;

            string selectedId = TrainController.Shared?.SelectedLocomotive?.id;
            bool isSelectedLoco = !string.IsNullOrEmpty(selectedId) && queueDidUpdateEvent.LocomotiveId == selectedId;

            // Ignore background updates for other locomotives unless we're on the Fleet tab or the fleet count itself changed
            if (!_showFleetView && !isSelectedLoco && !fleetCountChanged)
                return;

            if (IsAnyDropdownOpen())
            {
                _pendingFullRebuild = true;
                return;
            }

            RebuildWithScroll();
        }

        private void OnWaypointDidUpdate(WaypointDidUpdate waypointDidUpdateEvent)
        {
            ModLocator.Loader.LogDebug($"OnWaypointDidUpdate for {waypointDidUpdateEvent.LocomotiveId}");
            ConsistForecastService.InvalidateCache();
            if (waypointDidUpdateEvent.LocomotiveId == TrainController.Shared.SelectedLocomotive?.id && panelsByWaypointId.TryGetValue(waypointDidUpdateEvent.WaypointId, out UIPanelBuilder panelBuilder) && IsVisible)
            {
                if (IsAnyDropdownOpen())
                {
                    _pendingWaypointRebuilds.Add(waypointDidUpdateEvent.WaypointId);
                    return;
                }

                BaseLocomotive sel = TrainController.Shared.SelectedLocomotive;
                LocoWaypointState st = sel != null ? ModStateManager.Shared.GetLocoWaypointState(sel.id) : null;
                _currentForecast = sel != null && st != null ? ConsistForecastService.Run(sel, st.Waypoints) : null;
                _currentValidation = sel != null && st != null ? QueueValidatorService.Validate(sel, st.Waypoints, _currentForecast) : null;
                ModLocator.Loader.LogDebug($"Rebuilding single waypoint {waypointDidUpdateEvent.WaypointId} for {TrainController.Shared.SelectedLocomotive.Ident}");
                panelBuilder.Rebuild();
            }
        }

        private void OnWaypointWasAppended(WaypointWasAppended waypointWasAppendedEvent)
        {
            ModLocator.Loader.LogDebug($"OnWaypointWasAppended for {waypointWasAppendedEvent.LocomotiveId}");
            ConsistForecastService.InvalidateCache();
            if (!String.IsNullOrEmpty(waypointWasAppendedEvent.RouteId))
            {
                return;
            }

            if (waypointWasAppendedEvent.LocomotiveId == TrainController.Shared.SelectedLocomotive?.id && IsVisible && _customWindow != null)
            {
                RebuildWithScroll();
                Invoke(nameof(ScrollToBottom), 0f);
            }
        }

        private void RebuildWithScroll()
        {
            if (_customWindow == null)
            {
                ModLocator.Loader.LogError("Cannot RebuildWithScroll on WaypointWindow with a null custom window");
                return;
            }

            ScrollRect scrollRect = _customWindow.Window.contentRectTransform.GetComponentInChildren<ScrollRect>();
            bool setScrollOnNextUpdate = false;
            if (scrollRect != null)
            {
                _scrollPosition = scrollRect.verticalNormalizedPosition;
                setScrollOnNextUpdate = true;
            }

            _customWindow.Rebuild();

            if (setScrollOnNextUpdate)
            {
                Invoke(nameof(HandleScrollUpdate), 0f);
            }
        }

        private void ScrollToBottom()
        {
            if (_customWindow == null)
            {
                ModLocator.Loader.LogError("Cannot ScrollToBottom on WaypointWindow with a null custom window");
                return;
            }

            ScrollRect scrollRect = _customWindow.Window.contentRectTransform.GetComponentInChildren<ScrollRect>();
            if (scrollRect == null) return;
            LayoutRebuilder.ForceRebuildLayoutImmediate(scrollRect.content);
            scrollRect.verticalNormalizedPosition = 0f;
        }

        private void HandleScrollUpdate()
        {
            ScrollRect scrollRect = _customWindow.Window.contentRectTransform.GetComponentInChildren<ScrollRect>();
            if (scrollRect != null)
            {
                scrollRect.verticalNormalizedPosition = _scrollPosition;
            }
        }

        private void OnSelectedCarChanged(SelectedCarChanged _)
        {
            if (TrainController.Shared.SelectedLocomotive == null)
            {
                _selectedLocomotiveId = null;
            }
            if (!IsVisible || _customWindow == null)
            {
                return;
            }
            ModLocator.Loader.LogDebug($"Selected locomotive changed, rebuilding waypoint window");
            RebuildWithScroll();
        }

        public void RebuildIfVisible()
        {
            if (IsVisible && _customWindow != null)
            {
                RebuildWithScroll();
            }
        }

        public void ExpandAndShowWaypoint(string waypointId)
        {
            if (!string.IsNullOrEmpty(waypointId))
            {
                _collapsedWaypointIds.Remove(waypointId);
                _expandedWaypointIds.Add(waypointId);
            }
            Show();
        }

        public void Show()
        {
            ModLocator.Loader.LogDebug($"Rebuilding and showing waypoint panel");
            WindowManager.Shared.ShowWindow(WindowIdentifier);
            CaptureCustomWindow();
            _customWindow.Rebuild();
        }

        public void Hide()
        {
            WindowManager.Shared.CloseWindow(WindowIdentifier);
        }

        public void Populate(UIPanelBuilder builder)
        {
            ModLocator.Loader.LogDebug($"Populating WaypointWindow");

            panelsByWaypointId.Clear();
            TrackGhostPreviewer.Shared?.Clear();

            BaseLocomotive selectedLocomotive = TrainController.Shared.SelectedLocomotive;
            _selectedLocomotiveId = selectedLocomotive?.id;

            int activeFleetCount = ModStateManager.Shared.LocoWaypointStates.Values
                .Count(s => s.Locomotive != null && (s.Waypoints.Count > 0 || s.ResumeConductorWhenDone));
            _lastActiveFleetCount = activeFleetCount;

            if (activeFleetCount > 0 || _showFleetView)
            {
                BuildViewModeTabs(builder, activeFleetCount);
            }

            if (_showFleetView)
            {
                BuildFleetOverview(builder, selectedLocomotive);
                return;
            }

            BuildActiveQueuesSwitcher(builder, selectedLocomotive);

            if (selectedLocomotive == null)
            {
                builder.VScrollView(scroll =>
                {
                    _scrollViewBuilder = scroll;
                    scroll.AddLabel("No locomotive is currently selected").HorizontalTextAlignment(TMPro.HorizontalAlignmentOptions.Center);
                    scroll.Spacer(8f);
                    scroll.HStack(row =>
                    {
                        row.Spacer();
                        row.AddButtonCompact("Routes", () => ModLocator.Loader.RouteManagerWindow.Toggle());
                        row.Spacer(6f);
                        row.AddButtonCompact("Keys", () => ModLocator.Loader.KeybindingsWindow.Toggle());
                        row.Spacer(6f);
                        row.AddButtonCompact("Settings", () => ModLocator.Loader.ModSettingsWindow.Toggle());
                        row.Spacer();
                    });
                });
                return;
            }

            LocoWaypointState locoWaypointState = ModStateManager.Shared.GetLocoWaypointState(_selectedLocomotiveId);
            List<ManagedWaypoint> waypointList = locoWaypointState.Waypoints;

            bool blockedByConductor = ConductorBridge.IsConductorLoaded && ConductorBridge.IsActivelyConducted(selectedLocomotive);
            if (blockedByConductor)
            {
                builder.VScrollView(scroll =>
                {
                    _scrollViewBuilder = scroll;
                    BuildConductorBanner(scroll, selectedLocomotive, locoWaypointState);
                    BuildHistorySection(scroll, selectedLocomotive.id);
                });
                return;
            }

            if (waypointList == null || waypointList.Count == 0)
            {
                builder.VScrollView(scroll =>
                {
                    _scrollViewBuilder = scroll;
                    BuildConductorBanner(scroll, selectedLocomotive, locoWaypointState);
                    scroll.AddLabel($"Locomotive {selectedLocomotive.Ident} has no waypoints.").HorizontalTextAlignment(TMPro.HorizontalAlignmentOptions.Center);
                    scroll.Spacer(4f);
                    scroll.AddLabel("<size=84%><color=#9a9a9a>Click on track to queue waypoints, or use the quick-add buttons below.</color></size>").HorizontalTextAlignment(TMPro.HorizontalAlignmentOptions.Center);
                    scroll.Spacer(8f);
                    scroll.HStack(row =>
                    {
                        row.Spacer();
                        row.AddButtonCompact("Quick Job…", () => PresentQuickJobModal(selectedLocomotive))
                            .Tooltip("Quick Job Builder", "Build a repeating freight shuttle, passenger shuttle, or MoW work loop in one step.");
                        row.Spacer(6f);
                        if (ModStateManager.Shared.Routes.Count > 0)
                        {
                            row.AddButtonCompact("Load route...", () => PresentAppendRouteModal(selectedLocomotive));
                            row.Spacer(6f);
                        }
                        if (WaypointQueueController.Shared != null && WaypointQueueController.Shared.CanUndo(selectedLocomotive.id))
                        {
                            row.AddButtonCompact("Undo", () => WaypointQueueController.Shared.UndoQueue(selectedLocomotive.id));
                            row.Spacer(6f);
                        }
                        row.AddButtonCompact("Keys", () => ModLocator.Loader.KeybindingsWindow.Toggle());
                        row.Spacer(6f);
                        row.AddButtonCompact("Settings", () => ModLocator.Loader.ModSettingsWindow.Toggle());
                        row.Spacer();
                    });
                    BuildHistorySection(scroll, selectedLocomotive.id);
                });
                BuildBottomActionBar(builder, selectedLocomotive, hasWaypoints: false);
                return;
            }

            _currentForecast = ConsistForecastService.Run(selectedLocomotive, waypointList);
            _currentValidation = QueueValidatorService.Validate(selectedLocomotive, waypointList, _currentForecast);

            // Pinned top header & status bar
            BuildQueueTopBar(builder, selectedLocomotive, locoWaypointState, waypointList);

            if (_currentValidation != null && _currentValidation.QueueWarnings.Count > 0)
            {
                foreach (string warn in _currentValidation.QueueWarnings)
                {
                    builder.AddLabel($"<size=84%><color=#f0b040>⚠ {warn}</color></size>");
                }
                builder.Spacer(4f);
            }

            // Scrollable waypoint list + history
            builder.VScrollView(scroll =>
            {
                _scrollViewBuilder = scroll;
                BuildConductorBanner(scroll, selectedLocomotive, locoWaypointState);

                for (int i = 0; i < waypointList.Count; i++)
                {
                    ManagedWaypoint waypoint = waypointList[i];
                    BuildWaypointSection(waypoint.Id, waypoint.LocomotiveId, i, waypointList.Count, scroll, onWaypointChange: OnWaypointChange, onWaypointDelete: OnWaypointDelete, onWaypointReorder: OnWaypointReorder, onWaypointInsert: OnWaypointInsert, CachePanelBuilderByWaypointId, false);
                    scroll.Spacer(ModLocator.Settings.CompactWaypointCards && !IsWaypointExpanded(waypoint, i, false) ? 6f : 12f);
                }

                BuildHistorySection(scroll, selectedLocomotive.id);
            });

            // Pinned bottom quick-add & queue toolbar
            BuildBottomActionBar(builder, selectedLocomotive, hasWaypoints: true);
        }

        private void BuildQueueTopBar(UIPanelBuilder builder, BaseLocomotive selectedLocomotive, LocoWaypointState locoWaypointState, List<ManagedWaypoint> waypointList)
        {
            builder.HStack(delegate (UIPanelBuilder headerBuilder)
            {
                string stateTag = locoWaypointState.IsPaused
                    ? " <color=#e0a040>(Paused)</color>"
                    : (locoWaypointState.PauseAfterCurrent ? " <color=#e0a040>(Hold after #1)</color>" : "");
                if (locoWaypointState.RepeatQueue)
                {
                    string repeatDetail = locoWaypointState.RepeatMaxLaps > 0
                        ? $"Lap {locoWaypointState.RepeatLapsCompleted + 1}/{locoWaypointState.RepeatMaxLaps}"
                        : (!string.IsNullOrEmpty(locoWaypointState.RepeatUntilTimeString)
                            ? $"Repeat → {locoWaypointState.RepeatUntilTimeString}"
                            : "Repeat");
                    stateTag += $" <color=#6ec87a>({repeatDetail})</color>";
                }
                if (!string.IsNullOrEmpty(locoWaypointState.ChainRouteId))
                {
                    var chainRoute = RouteRegistry.GetById(locoWaypointState.ChainRouteId);
                    if (chainRoute != null)
                    {
                        stateTag += $" <color=#7cc4ff>(→ {chainRoute.Name})</color>";
                    }
                }
                if (locoWaypointState.Priority == LocoPriority.Express)
                    stateTag += " <color=#7cc4ff>[EXP]</color>";
                else if (locoWaypointState.Priority == LocoPriority.Local)
                    stateTag += " <color=#c0a070>[LOC]</color>";
                if (_stuckWatchdog != null && _stuckWatchdog.IsStuck(selectedLocomotive.id))
                    stateTag += " <color=#ff6060>[STUCK]</color>";
                if (_currentValidation != null && _currentValidation.TotalWarnings > 0)
                    stateTag += $" <color=#f0b040>⚠{_currentValidation.TotalWarnings}</color>";
                headerBuilder.AddLabel($"{selectedLocomotive.Ident} ({waypointList.Count}){stateTag}");
                headerBuilder.Spacer();

                if (WaypointQueueController.Shared != null && WaypointQueueController.Shared.CanUndo(selectedLocomotive.id))
                {
                    headerBuilder.AddButtonCompact("↶", () => WaypointQueueController.Shared.UndoQueue(selectedLocomotive.id))
                        .Width(26f).Height(28f)
                        .Tooltip("Undo", "Undo the last queue edit for this locomotive.");
                }
                if (WaypointQueueController.Shared != null && WaypointQueueController.Shared.CanRedo(selectedLocomotive.id))
                {
                    headerBuilder.AddButtonCompact("↷", () => WaypointQueueController.Shared.RedoQueue(selectedLocomotive.id))
                        .Width(26f).Height(28f)
                        .Tooltip("Redo", "Redo the undone queue edit.");
                }

                string pauseBtnLabel = locoWaypointState.IsPaused
                    ? (locoWaypointState.UnresolvedWaypoint == null ? "Start" : "Resume")
                    : "Pause";
                headerBuilder.AddButtonCompact(pauseBtnLabel, () =>
                {
                    WaypointQueueController.Shared.SetPaused(selectedLocomotive.id, !locoWaypointState.IsPaused);
                });

                headerBuilder.AddButtonCompact("Skip", () =>
                {
                    if (waypointList.Count > 0)
                        WaypointQueueController.Shared.SkipWaypoint(waypointList[0]);
                }).Tooltip("Skip current waypoint", "Cancel waypoint #1, log it under Completed, and immediately advance to the next waypoint.");

                if (ModLocator.Settings.CompactWaypointCards && waypointList.Count > 1)
                {
                    bool anyCollapsed = waypointList.Select((w, i) => !IsWaypointExpanded(w, i, false)).Any(c => c);
                    headerBuilder.AddButtonCompact(anyCollapsed ? "Expand" : "Compact", () =>
                    {
                        if (anyCollapsed)
                        {
                            _collapsedWaypointIds.Clear();
                            foreach (var w in waypointList) _expandedWaypointIds.Add(w.Id);
                        }
                        else
                        {
                            _expandedWaypointIds.Clear();
                            for (int idx = 1; idx < waypointList.Count; idx++) _collapsedWaypointIds.Add(waypointList[idx].Id);
                        }
                        RebuildWithScroll();
                    });
                }

                headerBuilder.AddButtonCompact("?", () => ModLocator.Loader.KeybindingsWindow.Toggle())
                    .Width(26f).Height(28f)
                    .Tooltip("Key Bindings & Help", "View or change Waypoint Queue Plus hotkeys and shortcuts");

                List<DropdownMenu.RowData> options = [];
                List<Action> actions = [];
                void AddOpt(DropdownMenu.RowData row, Action act) { options.Add(row); actions.Add(act); }

                AddOpt(new("Reroute", "Reroute the current waypoint"), () =>
                    WaypointQueueController.Shared.RerouteCurrentWaypoint(selectedLocomotive.id));
                AddOpt(new("Skip current waypoint", "Cancel waypoint #1 and advance to the next waypoint"), () =>
                {
                    if (waypointList.Count > 0)
                        WaypointQueueController.Shared.SkipWaypoint(waypointList[0]);
                });
                AddOpt(new(locoWaypointState.PauseAfterCurrent ? DropdownMenu.CheckState.Checked : DropdownMenu.CheckState.Unchecked, "Hold after current", "Pause the queue after waypoint 1 completes"), () =>
                    WaypointQueueController.Shared.TogglePauseAfterCurrent(selectedLocomotive.id));
                AddOpt(new(locoWaypointState.RepeatQueue ? DropdownMenu.CheckState.Checked : DropdownMenu.CheckState.Unchecked, "Repeat queue", "Rotate completed waypoints to the back to loop this queue"), () =>
                    WaypointQueueController.Shared.ToggleRepeatQueue(selectedLocomotive.id));
                AddOpt(new("Loop & chain options...", "Configure repeat lap limit, stop time, or a saved route to run next"), () =>
                    PresentLoopAndChainModal(selectedLocomotive, locoWaypointState));
                bool smartSignalsEnabled = locoWaypointState.SmartSignals ?? ModLocator.Settings.SmartSignalsByDefault;
                AddOpt(new(smartSignalsEnabled ? DropdownMenu.CheckState.Checked : DropdownMenu.CheckState.Unchecked, "Smart ABS signals", "Pass red ABS interlocking signals at restricted speed when clear (never in CTC)"), () =>
                    WaypointQueueController.Shared.ToggleSmartSignals(selectedLocomotive.id));
                if (ConductorBridge.IsConductorLoaded)
                {
                    bool yieldingEnabled = locoWaypointState.YieldToConductor ?? ModLocator.Settings.YieldToConductorByDefault;
                    AddOpt(new(yieldingEnabled ? DropdownMenu.CheckState.Checked : DropdownMenu.CheckState.Unchecked, "Yield to Conductor", "Take a passing siding for oncoming Conductor passenger trains"), () =>
                        WaypointQueueController.Shared.ToggleYieldToConductor(selectedLocomotive.id));
                }
                AddOpt(new(_carService.ShouldPeriodicReroute(selectedLocomotive) ? DropdownMenu.CheckState.Checked : DropdownMenu.CheckState.Unchecked, "Periodic reroute", "Reroutes every few seconds"), () =>
                {
                    _carService.TogglePeriodicRerouteForLoco(selectedLocomotive);
                    headerBuilder.Rebuild();
                });
                AddOpt(new(ModLocator.Settings.ShowQueuedWaypointMarkers ? DropdownMenu.CheckState.Checked : DropdownMenu.CheckState.Unchecked, "Show track markers", "Highlight queued waypoints on the track when Tab display is on"), () =>
                {
                    ModLocator.Settings.ShowQueuedWaypointMarkers = !ModLocator.Settings.ShowQueuedWaypointMarkers;
                    ModLocator.Settings.Save();
                    QueueOverlayController.Shared?.Refresh();
                    headerBuilder.Rebuild();
                });
                AddOpt(new(ModLocator.Settings.ShowMapWaypointIndicators ? DropdownMenu.CheckState.Checked : DropdownMenu.CheckState.Unchecked, "Show map markers", "Show numbered waypoint pins and order line on the Map"), () =>
                {
                    ModLocator.Settings.ShowMapWaypointIndicators = !ModLocator.Settings.ShowMapWaypointIndicators;
                    ModLocator.Settings.Save();
                    MapWaypointIndicators.Shared?.Refresh();
                    headerBuilder.Rebuild();
                });
                AddOpt(new(locoWaypointState.Priority == LocoPriority.Express ? DropdownMenu.CheckState.Checked : DropdownMenu.CheckState.Unchecked, "Priority: Express (High)", "Highest priority — lower-priority WQP trains yield in sidings for this train"), () =>
                    WaypointQueueController.Shared.SetPriority(selectedLocomotive.id, LocoPriority.Express));
                AddOpt(new(locoWaypointState.Priority == LocoPriority.Manifest ? DropdownMenu.CheckState.Checked : DropdownMenu.CheckState.Unchecked, "Priority: Manifest (Normal)", "Standard freight priority — yields to Express, holds over Local"), () =>
                    WaypointQueueController.Shared.SetPriority(selectedLocomotive.id, LocoPriority.Manifest));
                AddOpt(new(locoWaypointState.Priority == LocoPriority.Local ? DropdownMenu.CheckState.Checked : DropdownMenu.CheckState.Unchecked, "Priority: Local / MoW (Low)", "Lowest priority — yields in passing sidings for Express and Manifest WQP trains"), () =>
                    WaypointQueueController.Shared.SetPriority(selectedLocomotive.id, LocoPriority.Local));
                AddOpt(new("Quick job builder...", "Build a repeating freight shuttle, passenger shuttle, or MoW work loop in one step"), () =>
                    PresentQuickJobModal(selectedLocomotive));
                AddOpt(new("Add industry track...", "Append a waypoint for an industry track or passenger station without moving the camera"), () =>
                    PresentAddIndustryTrackModal(selectedLocomotive));
                AddOpt(new("Add passenger station...", "Append a passenger station stop with platform track selection and boarding wait"), () =>
                    PresentAddStationModal(selectedLocomotive));
                if (WaybillDeliveryService.HasActiveWaybills(selectedLocomotive))
                {
                    AddOpt(new("Deliver waybills...", "Queue one-click delivery stops for cars with active waybills in this consist"), () =>
                        PresentDeliverWaybillsModal(selectedLocomotive));
                }
                AddOpt(new("Pick up ready cars...", "Scan nearby industries and interchanges for completed or outbound cars to pull"), () =>
                    PresentPickUpCarsModal(selectedLocomotive));
                if (HasReconnectTargets(locoWaypointState))
                {
                    AddOpt(new("Reconnect to earlier cut...", "Add a one-click order to couple back to cars left by an earlier step (no track click or car name needed)"), () =>
                        PresentAddReconnectModal(selectedLocomotive));
                }
                AddOpt(new("Add refuel stop...", "Append a coal, water, or diesel refuel stop without moving the camera"), () =>
                    PresentAddRefuelStopModal(selectedLocomotive));
                if (TurntableService.GetSites().Count > 0)
                {
                    AddOpt(new("Add turntable...", "Turn the engine around, park in a roundhouse stall, or exit on a lead"), () =>
                        PresentAddTurntableModal(selectedLocomotive));
                }
                AddOpt(new("Save queue as route...", "Save this queue as a reusable route"), () =>
                    PresentSaveQueueAsRouteModal(selectedLocomotive));
                if (ModStateManager.Shared.Routes.Count > 0)
                {
                    AddOpt(new("Append saved route...", "Append a saved route to this queue"), () =>
                        PresentAppendRouteModal(selectedLocomotive));
                }
                if (waypointList.Count > 1)
                {
                    AddOpt(new("Reverse queue order", "Reverse the order of queued waypoints"), () =>
                        WaypointQueueController.Shared.ReverseQueue(selectedLocomotive.id));
                }
                AddOpt(new("Refresh", "Forces a refresh of the waypoint window"), () => RebuildWithScroll());
                AddOpt(new("Key bindings...", "View or change Waypoint Queue Plus hotkeys and shortcuts"), () => ModLocator.Loader.KeybindingsWindow.Toggle());
                AddOpt(new("Settings...", "Open Waypoint Queue Plus settings"), () => ModLocator.Loader.ModSettingsWindow.Toggle());
                AddOpt(new("Delete all", "Deletes all waypoints"), () => PresentDeleteAllModal(selectedLocomotive));

                headerBuilder.AddOptionsDropdown(options, (int value) =>
                {
                    if (value >= 0 && value < actions.Count)
                        actions[value]();
                });
                headerBuilder.Spacer(8f);
            });

            // Live AE Engineer status + total queue trip estimate + quick Repeat / Smart ABS toggles
            string tripSummary = FormatTotalQueueTrip(selectedLocomotive, waypointList);
            builder.Spacer(4f);
            builder.HStack(row =>
            {
                row.AddLabel(() =>
                {
                    string stuck = _stuckWatchdog != null && _stuckWatchdog.IsStuck(selectedLocomotive.id)
                        ? $" <color=#ff6060>(STUCK: {_stuckWatchdog.GetStuckReason(selectedLocomotive.id)})</color>"
                        : "";
                    string trip = !string.IsNullOrEmpty(tripSummary) ? $"  ·  {tripSummary}" : "";
                    return $"<size=84%><color=#b8b8b8>AE: {GetLiveEngineerStatus(selectedLocomotive)}{trip}</color>{stuck}</size>";
                }, UIPanelBuilder.Frequency.Periodic);
                row.Spacer();
                row.AddToggle(() => locoWaypointState.RepeatQueue, _ =>
                {
                    WaypointQueueController.Shared.ToggleRepeatQueue(selectedLocomotive.id);
                }).Tooltip("Repeat queue", "Rotate completed waypoints to the back to loop this queue.");
                row.Spacer(3f);
                row.AddLabel("<size=84%>Repeat</size>");
                row.Spacer(4f);
                row.AddButtonCompact("Loop…", () => PresentLoopAndChainModal(selectedLocomotive, locoWaypointState))
                    .Tooltip("Loop & chain options", "Set max laps, stop time (HH:MM), or a saved route to run next.");
                row.Spacer(8f);
                bool smartAbs = locoWaypointState.SmartSignals ?? ModLocator.Settings.SmartSignalsByDefault;
                row.AddToggle(() => smartAbs, _ =>
                {
                    WaypointQueueController.Shared.ToggleSmartSignals(selectedLocomotive.id);
                }).Tooltip("Smart ABS signals", "Pass red ABS interlocking signals at restricted speed when clear (never in CTC).");
                row.Spacer(3f);
                row.AddLabel("<size=84%>Smart ABS</size>");
            });
            builder.Spacer(4f);
        }

        private void BuildBottomActionBar(UIPanelBuilder builder, BaseLocomotive selectedLocomotive, bool hasWaypoints)
        {
            LocoWaypointState st = selectedLocomotive != null && ModStateManager.Shared != null
                ? ModStateManager.Shared.GetLocoWaypointState(selectedLocomotive.id)
                : null;
            bool hasReconnect = HasReconnectTargets(st);

            builder.Spacer(4f);
            builder.AddHRule();
            builder.Spacer(5f);
            builder.HStack(row =>
            {
                row.AddButtonCompact("+ Here", () => PresentAddInPlaceActionModal(selectedLocomotive))
                    .Tooltip("Action at current position", "Add an in-place step right where the train stands (cut cars, run around, wait, MoW, etc.) without setting a track waypoint.");
                row.Spacer(4f);
                row.AddButtonCompact("+ Track", () => PresentAddIndustryTrackModal(selectedLocomotive))
                    .Tooltip("Add track or station", "Append an industry track, passenger station, or repair track without moving the camera.");
                row.Spacer(4f);
                row.AddButtonCompact("+ Refuel", () => PresentAddRefuelStopModal(selectedLocomotive))
                    .Tooltip("Add refuel stop", "Append a nearby water, coal, or diesel loader without moving the camera.");
                row.Spacer(4f);
                bool hasDeliveries = WaybillDeliveryService.HasActiveWaybills(selectedLocomotive);
                row.AddButtonCompact(hasDeliveries ? "+ Deliver" : "+ Pickup", () => PresentFreightModal(selectedLocomotive, defaultToDeliver: hasDeliveries))
                    .Tooltip("Freight deliveries & pickups", "Deliver waybills on this train or scan nearby industries for cars ready to pick up.");
                if (hasReconnect)
                {
                    row.Spacer(4f);
                    row.AddButtonCompact("+ Reconnect", () => PresentAddReconnectModal(selectedLocomotive))
                        .Tooltip("Reconnect to earlier cut", "Couple back to cars left behind by an earlier step — no track click or car name needed.");
                }
                if (TurntableService.GetSites().Count > 0)
                {
                    row.Spacer(4f);
                    row.AddButtonCompact("+ Turn", () => PresentAddTurntableModal(selectedLocomotive))
                        .Tooltip("Add turntable move", "Turn the engine around 180°, park in a stall, or exit on a lead.");
                }
                row.Spacer();
            });
            builder.Spacer(4f);
            builder.HStack(row =>
            {
                row.AddButtonCompact("Quick Job", () => PresentQuickJobModal(selectedLocomotive))
                    .Tooltip("Quick Job Builder", "Build a repeating freight shuttle, passenger shuttle, or MoW work loop in one step.");
                row.Spacer();
                if (hasWaypoints)
                {
                    row.AddButtonCompact("Copy", () => WaypointQueueController.Shared.CopyQueueToClipboard(selectedLocomotive))
                        .Tooltip("Copy queue", "Copy this locomotive's waypoints and loop settings to paste into another locomotive.");
                    row.Spacer(4f);
                }
                bool hasClip = WaypointQueueController.Shared != null && WaypointQueueController.Shared.HasClipboardQueue;
                string pasteTip = hasClip
                    ? $"Append {WaypointQueueController.Shared.ClipboardSummary} to {selectedLocomotive.Ident}"
                    : "Copy another locomotive's queue first";
                row.AddButtonCompact("Paste", () => WaypointQueueController.Shared.PasteQueueFromClipboard(selectedLocomotive))
                    .Disable(!hasClip)
                    .Tooltip("Paste queue", pasteTip);
                row.Spacer(4f);
                row.AddButtonCompact("Routes", () => ModLocator.Loader.RouteManagerWindow.Toggle())
                    .Tooltip("Routes", "Open the Saved Routes window.");
            });
        }

        private static string GetLiveEngineerStatus(BaseLocomotive locomotive)
        {
            if (locomotive == null)
                return "None";
            try
            {
                var persistence = new global::Model.AI.AutoEngineerPersistence(locomotive.KeyValueObject);
                string plannerStatus = persistence.PlannerStatus;
                if (!string.IsNullOrEmpty(plannerStatus))
                    return plannerStatus;
                if (persistence.Orders.Mode != Game.Messages.AutoEngineerMode.Waypoint)
                    return persistence.Orders.Mode.ToString();
                return persistence.Orders.Waypoint.HasValue ? "Moving" : "Idle";
            }
            catch
            {
                return "Idle";
            }
        }

        private void OnWaypointChange(ManagedWaypoint waypoint)
        {
            WaypointQueueController.Shared.UpdateWaypoint(waypoint);
        }

        private void OnWaypointDelete(ManagedWaypoint waypoint)
        {
            _opsDestinationOptionsByWaypointId.Remove(waypoint.Id);
            WaypointQueueController.Shared.RemoveWaypoint(waypoint);
        }

        private void OnWaypointReorder(ManagedWaypoint waypoint, int newIndex)
        {
            WaypointQueueController.Shared.ReorderWaypoint(waypoint, newIndex);
        }

        private void OnWaypointInsert(ManagedWaypoint waypoint, string beforeWaypointId)
        {
            WaypointQueueController.Shared.InsertWaypoint(waypoint.Locomotive, waypoint, beforeWaypointId);
        }

        private void CachePanelBuilderByWaypointId(string waypointId, UIPanelBuilder builder)
        {
            panelsByWaypointId[waypointId] = builder;
        }

        private void PresentDeleteAllModal(BaseLocomotive selectedLocomotive)
        {
            ModalAlertController.Present($"Delete all waypoints for {selectedLocomotive.Ident}?", "This cannot be undone.", new (bool, string)[2]
                {
                    (true, "Delete"),
                    (false, "Cancel")
                }, delegate (bool b)
                {
                    if (b)
                    {
                        WaypointQueueController.Shared.DeleteAllWithUndo(selectedLocomotive);
                    }
                });
        }

        internal void BuildWaypointSection(
            string waypointId,
            string waypointOwnerId,
            int index,
            int totalWaypoints,
            UIPanelBuilder parentBuilder,
            Action<ManagedWaypoint> onWaypointChange,
            Action<ManagedWaypoint> onWaypointDelete,
            Action<ManagedWaypoint, int> onWaypointReorder,
            Action<ManagedWaypoint, string> onWaypointInsert,
            Action<string, UIPanelBuilder> cachePanelByWaypointId,
            bool isRouteWindow)
        {
            parentBuilder.VStack(builder =>
            {
                cachePanelByWaypointId(waypointId, builder);
                ManagedWaypoint waypoint = ModStateManager.Shared.GetWaypointById(waypointId, waypointOwnerId, isRouteWindow);

                ForecastResult forecastResult = null;
                GhostState ghostState = null;
                if (!isRouteWindow && _currentForecast != null)
                {
                    _currentForecast.Results.TryGetValue(waypoint.Id, out forecastResult);
                    _currentForecast.Ghosts.TryGetValue(waypoint.Id, out ghostState);
                }

                ModLocator.Loader.LogDebug($"Building waypoint section for {waypoint.Id}, at index {index} out of {totalWaypoints}");
                builder.AddHRule();
                builder.Spacer(ModLocator.Settings.CompactWaypointCards ? 6f : 12f);
                var headerRow = builder.HStack(delegate (UIPanelBuilder rowBuilder)
                {
                    BuildWaypointItemHeader(waypoint, index, totalWaypoints, onWaypointChange, onWaypointDelete, onWaypointReorder, onWaypointInsert, rowBuilder, isRouteWindow);
                });

                if (!isRouteWindow && headerRow != null)
                {
                    if (headerRow.GetComponent<Graphic>() == null)
                    {
                        var hoverBg = headerRow.gameObject.AddComponent<Image>();
                        hoverBg.color = new Color(0f, 0f, 0f, 0f);
                        hoverBg.raycastTarget = true;
                    }
                    var hover = headerRow.gameObject.AddComponent<UIHoverHook>();
                    ManagedWaypoint capturedWp = waypoint;
                    GhostState capturedGhost = ghostState;
                    ForecastResult capturedForecast = forecastResult;
                    hover.OnEnter = () => TrackGhostPreviewer.Shared?.Show(capturedWp, capturedGhost, capturedForecast);
                    hover.OnExit = () => TrackGhostPreviewer.Shared?.Clear(capturedWp.Id);
                }

                if (waypoint.Errors.Any())
                {
                    BuildErrorSection(waypoint, builder, isRouteWindow);
                }

                if (!isRouteWindow && _currentValidation != null && _currentValidation.WarningsByWaypointId.TryGetValue(waypoint.Id, out List<string> wpWarns) && wpWarns.Count > 0)
                {
                    foreach (string warn in wpWarns)
                    {
                        builder.AddLabel($"<size=83%><color=#f0b040>⚠ {warn}</color></size>");
                    }
                }

                bool expanded = IsWaypointExpanded(waypoint, index, isRouteWindow);
                if (!expanded)
                {
                    string summaryLine = BuildCompactSummaryLine(waypoint, index, isRouteWindow);
                    if (!string.IsNullOrEmpty(summaryLine))
                    {
                        builder.AddLabel($"<size=85%><color=#b0b0b0>{summaryLine}</color></size>");
                    }
                    if (forecastResult != null && ModLocator.Settings.ShowConsistForecastStrip)
                    {
                        builder.Spacer(2f);
                        ConsistStripWidget.AddToBuilder(builder, forecastResult);
                    }
                    return;
                }

                if (forecastResult != null && ModLocator.Settings.ShowConsistForecastStrip)
                {
                    builder.Spacer(3f);
                    ConsistStripWidget.AddToBuilder(builder, forecastResult);
                    builder.Spacer(3f);
                }

                if (index == 0 && !isRouteWindow)
                {
                    BuildStatusLabelField(waypoint, builder);
                    BuildRouteSummarySection(waypoint, builder);
                }

                if (waypoint.IsStationOrder)
                {
                    BuildStationOrderSection(waypoint, builder, onWaypointChange);
                }

                if (waypoint.IsTurntableOrder)
                {
                    BuildTurntableOrderSection(waypoint, builder, onWaypointChange);
                    if (waypoint.WillWait || waypoint.CurrentlyWaiting)
                    {
                        BuildWaitingSection(waypoint, builder, onWaypointChange);
                    }
                    if (!string.IsNullOrEmpty(waypoint.Notes))
                    {
                        builder.AddField("Notes", builder.AddLabel(waypoint.Notes));
                    }
                    return;
                }

                bool showAll = ModLocator.Settings.ShowAllWaypointFields;

                if (showAll)
                {
                    BuildDestinationField(waypoint, builder);

                    builder.HStack(row =>
                    {
                        BuildStopAtWaypointField(waypoint, row, onWaypointChange, isRouteWindow);

                        BuildSendPastWaypointField(waypoint, row, onWaypointChange);
                    });

                    if (isRouteWindow || waypoint.Locomotive.TryGetTimetableTrainCrewId(out string trainCrewId))
                    {
                        BuildTrainSymbolField(waypoint, builder, onWaypointChange);
                    }
                }
                else
                {
                    // Progressive disclosure: only show Stop/MovePast/TrainSymbol when non-default
                    if (!waypoint.StopAtWaypoint || waypoint.MoveTrainPastWaypoint)
                    {
                        builder.HStack(row =>
                        {
                            BuildStopAtWaypointField(waypoint, row, onWaypointChange, isRouteWindow);
                            BuildSendPastWaypointField(waypoint, row, onWaypointChange);
                        });
                    }

                    if (!string.IsNullOrEmpty(waypoint.TimetableSymbol)
                        && (isRouteWindow || (waypoint.Locomotive != null && waypoint.Locomotive.TryGetTimetableTrainCrewId(out _))))
                    {
                        BuildTrainSymbolField(waypoint, builder, onWaypointChange);
                    }
                }

                if (!waypoint.StopAtWaypoint && !waypoint.IsCoupling)
                {
                    BuildPassingSpeedLimitField(waypoint, builder, onWaypointChange);
                }

                if (waypoint.IsCoupling && !waypoint.CurrentlyWaiting)
                {
                    BuildCouplingFieldSection(waypoint, builder, onWaypointChange, isRouteWindow);
                }

                if (showAll && !waypoint.HasAnyCouplingOrders && !waypoint.HasAnyUncouplingOrders && !waypoint.CurrentlyWaiting)
                {
                    builder.HStack(row =>
                    {
                        BuildCoupleToggle(waypoint, row, onWaypointChange);
                        BuildUncoupleToggle(waypoint, row, onWaypointChange);
                    });
                }

                if (!waypoint.HasAnyCouplingOrders && waypoint.UncouplingMode != ManagedWaypoint.UncoupleMode.None && !waypoint.CurrentlyWaiting)
                {
                    BuildUncouplingModeField(waypoint, builder, onWaypointChange);
                }

                if (!waypoint.HasAnyCouplingOrders && (waypoint.WillUncoupleByCount || waypoint.WillUncoupleKeepCount))
                {
                    BuildUncoupleByCountField(waypoint, builder, onWaypointChange);
                }

                if (!waypoint.HasAnyCouplingOrders && waypoint.WillUncoupleByDestination)
                {
                    BuildUncoupleByDestinationField(waypoint, builder, onWaypointChange);
                }

                if (!waypoint.HasAnyCouplingOrders && waypoint.WillUncoupleBySpecificCar)
                {
                    BuildUncoupleBySpecificCarField(waypoint, builder, onWaypointChange);
                }

                if (!waypoint.HasAnyCouplingOrders && (waypoint.WillUncoupleAllExceptLocomotives || waypoint.WillUncoupleAllFrontCars || waypoint.WillUncoupleAllRearCars))
                {
                    BuildUncoupleAllExceptLocomotive(waypoint, builder, onWaypointChange);
                }

                if (!waypoint.HasAnyCouplingOrders && waypoint.WillUncoupleByOpsPositionStatus)
                {
                    BuildUncoupleByOpsPositionStatusField(waypoint, builder, onWaypointChange);
                }

                if (!waypoint.HasAnyCouplingOrders && waypoint.WillUncoupleByLoadStatus)
                {
                    BuildUncoupleByLoadStatusField(waypoint, builder, onWaypointChange);
                }

                if (!isRouteWindow && !waypoint.HasAnyCouplingOrders && waypoint.HasAnyUncouplingOrders && !waypoint.CurrentlyWaiting)
                {
                    BuildCutPreviewField(waypoint, builder);
                }

                if ((waypoint.HasAnyPostCouplingCutOrders || (!waypoint.IsCoupling && !waypoint.HasAnyUncouplingOrders)) && waypoint.CouplingSearchMode != ManagedWaypoint.CoupleSearchMode.None && !waypoint.CurrentlyWaiting)
                {
                    BuildCouplingModeField(waypoint, builder, onWaypointChange);
                }

                if (!waypoint.IsCoupling && waypoint.WillSeekSpecificCarCoupling)
                {
                    BuildCouplingSearchField(waypoint, builder, onWaypointChange);
                }

                if (!waypoint.IsCoupling && waypoint.WillCoupleToWaypointCut)
                {
                    BuildCoupleFromWaypointField(waypoint, waypointOwnerId, index, isRouteWindow, builder, onWaypointChange);
                }

                if (!waypoint.IsCoupling && (waypoint.WillSeekNearestCoupling || waypoint.WillSeekSpecificCarCoupling || waypoint.WillCoupleBack || waypoint.WillCoupleToWaypointCut) && !waypoint.CurrentlyWaiting)
                {
                    BuildCoupleBackEndFields(waypoint, builder, onWaypointChange);
                }

                if ((waypoint.WillSeekNearestCoupling || waypoint.WillSeekSpecificCarCoupling || waypoint.WillCoupleBack || waypoint.WillCoupleToWaypointCut) && !waypoint.IsCoupling && !waypoint.CurrentlyWaiting)
                {
                    BuildCouplingFieldSection(waypoint, builder, onWaypointChange, isRouteWindow);
                }

                if (waypoint.HasAnyCouplingOrders && !waypoint.CurrentlyWaiting)
                {
                    if (waypoint.PostCouplingCutMode == ManagedWaypoint.PostCoupleCutType.None)
                    {
                        if (showAll)
                        {
                            BuildThenPerformCutToggle(waypoint, builder, onWaypointChange);
                        }
                    }
                    else
                    {
                        BuildPostCouplingCutSection(waypoint, builder, onWaypointChange);
                    }
                }

                if (waypoint.SmartDeadEndEntrance && !waypoint.IsCoupling && !waypoint.CurrentlyWaiting)
                {
                    var deadEndField = builder.AddField("Smart dead-end", builder.AddToggle(() => waypoint.SmartDeadEndEntrance, val =>
                    {
                        waypoint.SmartDeadEndEntrance = val;
                        onWaypointChange(waypoint);
                    }));
                    AddLabelOnlyTooltip(deadEndField, "Smart dead-end entrance", "Pushes cars into a dead-end spur so the locomotive stays at the open end and never boxes itself in.");
                }

                if (waypoint.RunAroundMode != ManagedWaypoint.RunAroundSide.None && !waypoint.CurrentlyWaiting)
                {
                    BuildRunAroundSection(waypoint, builder, onWaypointChange);
                }

                bool canShowRefuel = waypoint.CanRefuelNearby && !waypoint.CurrentlyWaiting && waypoint.StopAtWaypoint && !waypoint.HasAnyCouplingOrders && !waypoint.MoveTrainPastWaypoint;
                if (canShowRefuel && (showAll || waypoint.WillRefuel))
                {
                    BuildRefuelField(waypoint, builder, onWaypointChange);
                }

                if (showAll || waypoint.WillChangeMaxSpeed)
                {
                    BuildThenChangeSpeedField(waypoint, builder, onWaypointChange, isRouteWindow);
                }

                if (waypoint.WillChangeMaxSpeed && !waypoint.CurrentlyWaiting)
                {
                    BuildChangeMaxSpeedField(waypoint, builder, onWaypointChange);
                }

                bool canShowMow = !waypoint.CurrentlyWaiting && (isRouteWindow || waypoint.MowAction != ManagedWaypoint.MowWorkCarAction.None || (waypoint.Locomotive != null && MowAndLoadService.HasWorkCars(waypoint.Locomotive)));
                if (canShowMow && (showAll || waypoint.MowAction != ManagedWaypoint.MowWorkCarAction.None))
                {
                    BuildMowSection(waypoint, builder, onWaypointChange);
                }

                if (showAll || waypoint.WillWait || waypoint.CurrentlyWaiting)
                {
                    BuildWaitingSection(waypoint, builder, onWaypointChange);
                }

                if (ConductorBridge.IsConductorLoaded && !waypoint.CurrentlyWaiting && (showAll || waypoint.StartConductorOnComplete))
                {
                    var handoffField = builder.AddField("Then start Conductor", builder.AddToggle(() => waypoint.StartConductorOnComplete, val =>
                    {
                        waypoint.StartConductorOnComplete = val;
                        onWaypointChange(waypoint);
                    }));
                    AddLabelOnlyTooltip(handoffField, "Start Conductor", "After finishing all orders at this waypoint, automatically hand this locomotive over to Conductor.");
                }

                if (!string.IsNullOrEmpty(waypoint.Notes))
                {
                    builder.AddField("Notes", builder.AddLabel(waypoint.Notes));
                }

                if (!showAll && !waypoint.CurrentlyWaiting)
                {
                    BuildQuickActionChips(waypoint, builder, onWaypointChange, isRouteWindow);
                }
            });
        }

        private void BuildQuickActionChips(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange, bool isRouteWindow)
        {
            bool canCoupleOrCut = !waypoint.HasAnyCouplingOrders && !waypoint.HasAnyUncouplingOrders;
            bool canPostCoupleCut = waypoint.HasAnyCouplingOrders && waypoint.PostCouplingCutMode == ManagedWaypoint.PostCoupleCutType.None;
            bool canWait = !waypoint.WillWait && waypoint.StopAtWaypoint;
            bool canSpeed = !waypoint.WillChangeMaxSpeed;
            bool canRefuel = waypoint.CanRefuelNearby && !waypoint.WillRefuel && waypoint.StopAtWaypoint && !waypoint.HasAnyCouplingOrders && !waypoint.MoveTrainPastWaypoint;
            bool canMow = waypoint.MowAction == ManagedWaypoint.MowWorkCarAction.None
                && (isRouteWindow || (waypoint.Locomotive != null && MowAndLoadService.HasWorkCars(waypoint.Locomotive)));

            builder.Spacer(4f);
            builder.HStack(row =>
            {
                if (canCoupleOrCut)
                {
                    row.AddButtonCompact("+ Couple", () =>
                    {
                        waypoint.CouplingSearchMode = (ManagedWaypoint.CoupleSearchMode)ModLocator.Settings.DefaultCouplingSearchMode;
                        onWaypointChange(waypoint);
                    }).Tooltip("Couple", "Couple to the nearest car or a specific car at this waypoint.");
                    row.Spacer(4f);
                    row.AddButtonCompact("+ Cut", () =>
                    {
                        waypoint.UncouplingMode = (ManagedWaypoint.UncoupleMode)ModLocator.Settings.DefaultUncouplingMode;
                        onWaypointChange(waypoint);
                    }).Tooltip("Uncouple", "Cut cars by count, destination, load status, spotted status, or car number.");
                    row.Spacer(4f);
                }
                else if (canPostCoupleCut)
                {
                    row.AddButtonCompact("+ Pickup", () =>
                    {
                        waypoint.PostCouplingCutMode = ManagedWaypoint.PostCoupleCutType.Pickup;
                        waypoint.UncouplingMode = (ManagedWaypoint.UncoupleMode)ModLocator.Settings.DefaultPostCouplingCutUncouplingMode;
                        onWaypointChange(waypoint);
                    }).Tooltip("Post-coupling pickup", "Pick up a specific number or block of cars from the cut you're coupling to.");
                    row.Spacer(4f);
                    row.AddButtonCompact("+ Dropoff", () =>
                    {
                        waypoint.PostCouplingCutMode = ManagedWaypoint.PostCoupleCutType.Dropoff;
                        waypoint.UncouplingMode = (ManagedWaypoint.UncoupleMode)ModLocator.Settings.DefaultPostCouplingCutUncouplingMode;
                        onWaypointChange(waypoint);
                    }).Tooltip("Post-coupling dropoff", "Drop off cars from your train against the cars you're coupling to.");
                    row.Spacer(4f);
                }

                if (canWait)
                {
                    row.AddButtonCompact("+ Wait", () =>
                    {
                        waypoint.WillWait = true;
                        onWaypointChange(waypoint);
                    }).Tooltip("Wait", "Wait for duration, clock time, loaded/unloaded, repaired, MoW work, brake pipe, or Conductor train.");
                    row.Spacer(4f);
                }

                if (canSpeed)
                {
                    row.AddButtonCompact("+ Speed", () =>
                    {
                        waypoint.WillChangeMaxSpeed = true;
                        if (waypoint.MaxSpeedForChange <= 0 && !waypoint.UseTrackSpeedLimitForMaxSpeed)
                        {
                            int maxSpeed = 35;
                            if (!isRouteWindow && Multiplayer.IsHost && waypoint.Locomotive != null)
                            {
                                AutoEngineerService ae = ModLocator.ServiceProvider.GetService<AutoEngineerService>();
                                maxSpeed = ae.GetOrdersMaxSpeed(waypoint.Locomotive);
                            }
                            waypoint.MaxSpeedForChange = maxSpeed > 0 ? maxSpeed : 35;
                        }
                        onWaypointChange(waypoint);
                    }).Tooltip("Change max speed", "Set a new AE max speed (or Max track limit) upon reaching this waypoint.");
                    row.Spacer(4f);
                }

                if (canRefuel)
                {
                    row.AddButtonCompact("+ Refuel", () =>
                    {
                        waypoint.WillRefuel = true;
                        onWaypointChange(waypoint);
                    }).Tooltip("Refuel", $"Refuel {RefuelService.GetLabelForLoadId(waypoint.RefuelLoadId)} at the nearby loader.");
                    row.Spacer(4f);
                }

                if (canMow)
                {
                    row.AddButtonCompact("+ MoW", () =>
                    {
                        waypoint.MowAction = ManagedWaypoint.MowWorkCarAction.Enable;
                        onWaypointChange(waypoint);
                    }).Tooltip("MoW work cars", "Enable or disable coupled Maintenance-of-Way work cars at this waypoint.");
                    row.Spacer(4f);
                }

                row.Spacer();

                List<DropdownMenu.RowData> moreOpts = [];
                List<Action> moreActs = [];
                void AddMore(DropdownMenu.RowData d, Action a) { moreOpts.Add(d); moreActs.Add(a); }

                if (waypoint.StopAtWaypoint && !waypoint.IsCoupling)
                {
                    AddMore(new("Pass without stopping", "Pass through this waypoint at a passing speed limit instead of stopping"), () =>
                    {
                        waypoint.StopAtWaypoint = false;
                        waypoint.ClearWaiting();
                        waypoint.ClearRefueling();
                        if (!isRouteWindow && Multiplayer.IsHost && waypoint.Locomotive != null)
                        {
                            AutoEngineerService ae = ModLocator.ServiceProvider.GetService<AutoEngineerService>();
                            waypoint.WaypointTargetSpeed = ae.GetOrdersMaxSpeed(waypoint.Locomotive);
                        }
                        onWaypointChange(waypoint);
                    });
                }
                if (!waypoint.MoveTrainPastWaypoint && !waypoint.IsCoupling)
                {
                    AddMore(new("Send train past waypoint", "Pull the full train length past this waypoint"), () =>
                    {
                        waypoint.MoveTrainPastWaypoint = true;
                        waypoint.WillRefuel = false;
                        onWaypointChange(waypoint);
                    });
                }
                if (!waypoint.SmartDeadEndEntrance && !waypoint.IsCoupling)
                {
                    AddMore(new("Smart dead-end entrance", "Push cars into a dead-end spur so the engine stays at the open end"), () =>
                    {
                        waypoint.SmartDeadEndEntrance = true;
                        onWaypointChange(waypoint);
                    });
                }
                if (waypoint.RunAroundMode == ManagedWaypoint.RunAroundSide.None && waypoint.StopAtWaypoint)
                {
                    AddMore(new("Run around cars", "Cut cars, run the engine around via a bypass siding, and couple to the far end"), () =>
                    {
                        waypoint.RunAroundMode = ManagedWaypoint.RunAroundSide.Auto;
                        onWaypointChange(waypoint);
                    });
                }
                if (string.IsNullOrEmpty(waypoint.TimetableSymbol)
                    && (isRouteWindow || (waypoint.Locomotive != null && waypoint.Locomotive.TryGetTimetableTrainCrewId(out _))))
                {
                    AddMore(new("Change timetable symbol", "Assign or clear a timetable train symbol upon arrival"), () =>
                    {
                        waypoint.TimetableSymbol = WaypointResolver.RemoveTrainSymbolString;
                        onWaypointChange(waypoint);
                    });
                }
                if (ConductorBridge.IsConductorLoaded && !waypoint.StartConductorOnComplete)
                {
                    AddMore(new("Then start Conductor", "Hand this locomotive over to Conductor when this waypoint finishes"), () =>
                    {
                        waypoint.StartConductorOnComplete = true;
                        onWaypointChange(waypoint);
                    });
                }
                AddMore(new("Edit name & notes...", "Give this waypoint a custom name or note"), () =>
                {
                    PresentWaypointNotesModal("Edit waypoint", "Save", waypoint.Name, waypoint.Notes, (string name, string notes) =>
                    {
                        waypoint.Name = name;
                        waypoint.Notes = notes;
                        onWaypointChange(waypoint);
                    });
                });

                if (moreOpts.Count > 0)
                {
                    row.AddOptionsDropdown(moreOpts, idx =>
                    {
                        if (idx >= 0 && idx < moreActs.Count)
                            moreActs[idx]();
                    });
                }
            });
        }

        private void BuildNoLocomotiveSelectedOptionsMenu(UIPanelBuilder builder)
        {
            List<DropdownMenu.RowData> options = [];
            options.Add(new("Delete all Waypoint Queue save data", "Removes all Waypoint Queue data stored on this save file"));
            builder.AddOptionsDropdown(options, value =>
            {
                if (value == 0)
                {
                    ModalAlertController.Present($"Delete ALL Waypoint Queue data stored on this save?", """
                                    It is highly recommended to first backup your save and export any saved routes.
                                    
                                    This will delete ALL queues and routes stored on this save.
                                    
                                    This cannot be undone!
                                    """,
                    [
                        (true, "Delete"),
                                    (false, "Cancel")
                    ], delegate (bool b)
                    {
                        if (b)
                        {
                            ModalAlertController.Present($"Are you REALLY sure you want to delete ALL Waypoint Queue save data?", "This cannot be undone!", [(true, "Delete"), (false, "Cancel")], b =>
                            {
                                if (b)
                                {
                                    ModStateManager.Shared.ResetAllWaypointModSaveData();
                                }
                            });
                        }
                    });
                }
            });
        }

        private void BuildErrorSection(ManagedWaypoint waypoint, UIPanelBuilder builder, bool isRouteWindow)
        {
            WaypointError error = waypoint.Errors.First();
            builder.AddField("<color=#ff7070>Error</color>", builder.HStack(field =>
            {
                if (!isRouteWindow)
                {
                    field.AddButtonCompact("Retry", () => WaypointQueueController.Shared.RetryWaypointError(waypoint));
                    field.AddButtonCompact("Skip", () => WaypointQueueController.Shared.SkipWaypoint(waypoint));
                    field.AddButtonCompact("Reroute", () =>
                    {
                        WaypointQueueController.Shared.RetryWaypointError(waypoint);
                        WaypointQueueController.Shared.RerouteCurrentWaypoint(waypoint.LocomotiveId);
                    });
                }
                field.AddButtonCompact("Details", () =>
                {
                    ErrorModalController.Shared.ShowProcessingErrorModal(error.Message, error.ErrorType, waypoint);
                });
            }));
            if (!string.IsNullOrEmpty(error.Message))
            {
                builder.AddLabel($"<size=85%><color=#ff9090>{error.Message}</color></size>");
            }
        }

        private void BuildUncoupleAllExceptLocomotive(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            builder.HStack(delegate (UIPanelBuilder builder)
            {
                AddBleedAirAndSetBrakeToggles(waypoint, builder, onWaypointChange);
            });
            AddLeaveAirBottledToggle(waypoint, builder, onWaypointChange);
        }

        private void BuildUncoupleToggle(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            builder.AddField("Then uncouple", builder.AddToggle(() => waypoint.UncouplingMode != ManagedWaypoint.UncoupleMode.None, (bool value) =>
            {
                if (value)
                {
                    waypoint.UncouplingMode = (ManagedWaypoint.UncoupleMode)ModLocator.Settings.DefaultUncouplingMode;
                    onWaypointChange(waypoint);
                }
            }));
        }

        private void BuildCoupleToggle(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            builder.AddField("Then couple", builder.AddToggle(() => waypoint.CouplingSearchMode != ManagedWaypoint.CoupleSearchMode.None, (bool value) =>
            {
                if (value)
                {
                    waypoint.CouplingSearchMode = (ManagedWaypoint.CoupleSearchMode)ModLocator.Settings.DefaultCouplingSearchMode;
                    onWaypointChange(waypoint);
                }
            }));
        }

        private void BuildWaypointItemHeader(ManagedWaypoint waypoint, int index, int totalWaypoints, Action<ManagedWaypoint> onWaypointChange, Action<ManagedWaypoint> onWaypointDelete, Action<ManagedWaypoint, int> onWaypointReorder, Action<ManagedWaypoint, string> onWaypointInsert, UIPanelBuilder builder, bool isRouteWindow)
        {
            string waypointName = string.Empty;
            if (!string.IsNullOrEmpty(waypoint.Name))
            {
                waypointName = $" - {waypoint.Name}";
            }
            else if (ModLocator.Settings.DescribeUnnamedWaypoints)
            {
                // Greyed out so it's clear the mod wrote it, not the player
                string description = WaypointDescriber.Describe(waypoint);
                if (!string.IsNullOrEmpty(description))
                    waypointName = $" - <color=#9a9a9a>{description}</color>";
            }
            void ToggleCardExpanded()
            {
                bool isExp = IsWaypointExpanded(waypoint, index, isRouteWindow);
                if (isExp)
                {
                    _expandedWaypointIds.Remove(waypoint.Id);
                    _collapsedWaypointIds.Add(waypoint.Id);
                }
                else
                {
                    _collapsedWaypointIds.Remove(waypoint.Id);
                    _expandedWaypointIds.Add(waypoint.Id);
                }
                if (isRouteWindow)
                    RouteManagerWindow.Shared?.Show();
                else
                    RebuildWithScroll();
            }

            if (ModLocator.Settings.CompactWaypointCards)
            {
                bool expanded = IsWaypointExpanded(waypoint, index, isRouteWindow);
                builder.AddButtonCompact(expanded ? "-" : "+", ToggleCardExpanded).Width(26f).Height(28f);
            }

            var headerLabel = builder.AddLabel($"Waypoint {index + 1}{waypointName}");
            if (ModLocator.Settings.CompactWaypointCards && headerLabel != null)
            {
                var tmp = headerLabel.GetComponent<TMP_Text>();
                if (tmp != null) tmp.raycastTarget = true;
                var clickHook = headerLabel.gameObject.AddComponent<UIClickHook>();
                clickHook.OnClick = ToggleCardExpanded;
            }
            builder.Spacer();
            builder.AddButtonCompact("▲", () =>
            {
                if (GameInput.IsControlDown || GameInput.IsShiftDown)
                {
                    // move to top
                    onWaypointReorder(waypoint, 0);
                }
                else
                {
                    // move up one
                    onWaypointReorder(waypoint, index - 1);
                }
            }).Width(30f).Height(30f).Disable(index == 0);

            builder.AddButtonCompact("▼", () =>
            {
                if (GameInput.IsControlDown || GameInput.IsShiftDown)
                {
                    // move to bottom
                    onWaypointReorder(waypoint, totalWaypoints);
                }
                else
                {
                    // move down one
                    // incrementing by 2 to account for index shifting after removal
                    onWaypointReorder(waypoint, index + 2);
                }
            }).Width(30f).Height(30f).Disable(index == totalWaypoints - 1);

            builder.AddIconButton("Locate", () =>
            {
                if (ModLocator.Loader.WaypointPreviewer.IsDisplayingPreview(waypoint))
                {
                    ModLocator.Loader.WaypointPreviewer.EndPreview();
                }
                else
                {
                    JumpCameraToWaypoint(waypoint);
                    ModLocator.Loader.WaypointPreviewer.ShowWaypointPreview(waypoint);
                }
            }).Width(30f).Height(30f);

            List<DropdownMenu.RowData> options = new List<DropdownMenu.RowData>();
            var jumpToWaypointRow = new DropdownMenu.RowData("Jump to waypoint", "");
            var makeNextWaypointRow = new DropdownMenu.RowData("Make next waypoint", "Moves this waypoint to after current waypoint");
            var insertWaypointAbove = new DropdownMenu.RowData("Insert waypoint above", "");
            var insertHereAboveRow = new DropdownMenu.RowData("Insert action here above", "Insert an in-place step (cut, wait, run around, etc.) right before this step");
            var adjustWaypointRow = new DropdownMenu.RowData("Adjust waypoint", "");
            var flipEndRow = new DropdownMenu.RowData("Flip arriving end", "Reverse which end of the train leads into this waypoint");
            var flipCarEndRow = new DropdownMenu.RowData("Flip target car end", "Couple to the opposite end (F/R) of the target car");
            var flipSideRow = new DropdownMenu.RowData("Flip body side", "Extend the train body to the opposite side of this waypoint mark");
            var duplicateWaypointRow = new DropdownMenu.RowData("Duplicate waypoint", "Insert a copy right below this waypoint");
            var removeCouplingRow = new DropdownMenu.RowData("Remove coupling", "");
            var editNameAndNotesRow = new DropdownMenu.RowData("Edit name and notes", "");
            var removeWaitRow = new DropdownMenu.RowData("Remove wait", "");
            var skipWaypointRow = new DropdownMenu.RowData("Skip waypoint", "Skip this step, log it under Completed, and advance to the next waypoint");
            var deleteWaypointRow = new DropdownMenu.RowData("Delete", "");

            // Ordering
            options.Add(jumpToWaypointRow);
            options.Add(insertWaypointAbove);
            if (!isRouteWindow && waypoint.Locomotive != null)
            {
                options.Add(insertHereAboveRow);
            }
            if (!waypoint.ExecuteInPlace)
            {
                options.Add(adjustWaypointRow);
            }
            if (!isRouteWindow && !waypoint.IsTurntableOrder && !waypoint.IsStationOrder && !waypoint.ExecuteInPlace)
            {
                options.Add(flipEndRow);
                if (waypoint.IsCoupling)
                {
                    options.Add(flipCarEndRow);
                }
                options.Add(flipSideRow);
            }
            if (!isRouteWindow)
            {
                options.Add(duplicateWaypointRow);
            }

            if (index != 0)
            {
                options.Add(makeNextWaypointRow);
            }

            options.Add(editNameAndNotesRow);

            if (!String.IsNullOrEmpty(waypoint.CoupleToCarId))
            {
                options.Add(removeCouplingRow);
            }
            if (waypoint.WillWait)
            {
                options.Add(removeWaitRow);
            }
            if (!isRouteWindow)
            {
                options.Add(skipWaypointRow);
            }
            options.Add(deleteWaypointRow);

            // Handling
            builder.AddOptionsDropdown(options, (int value) =>
            {
                if (value == options.IndexOf(jumpToWaypointRow))
                {
                    JumpCameraToWaypoint(waypoint);
                }

                if (value == options.IndexOf(makeNextWaypointRow))
                {
                    onWaypointReorder(waypoint, 1);
                }

                if (value == options.IndexOf(insertWaypointAbove))
                {
                    WaypointPicker.Shared.StartInsertingWaypoint(beforeWaypoint: waypoint, onWaypointInsert: onWaypointInsert, isRouteWindow);
                }

                if (!isRouteWindow && value == options.IndexOf(insertHereAboveRow))
                {
                    PresentAddInPlaceActionModal(waypoint.Locomotive, beforeWaypointId: waypoint.Id);
                }

                if (value == options.IndexOf(adjustWaypointRow))
                {
                    WaypointPicker.Shared.StartAdjustingWaypoint(waypoint, onWaypointChange, isRouteWindow);
                }

                if (!isRouteWindow && value == options.IndexOf(flipEndRow))
                {
                    WaypointQueueController.Shared.FlipWaypointPose(waypoint);
                }

                if (!isRouteWindow && waypoint.IsCoupling && value == options.IndexOf(flipCarEndRow))
                {
                    WaypointQueueController.Shared.FlipCoupleCarEnd(waypoint);
                }

                if (!isRouteWindow && value == options.IndexOf(flipSideRow))
                {
                    WaypointQueueController.Shared.FlipWaypointBodySide(waypoint);
                }

                if (!isRouteWindow && value == options.IndexOf(duplicateWaypointRow))
                {
                    WaypointQueueController.Shared.DuplicateWaypoint(waypoint);
                }

                if (value == options.IndexOf(removeCouplingRow))
                {
                    waypoint.ClearCoupling();
                    onWaypointChange(waypoint);
                }

                if (value == options.IndexOf(editNameAndNotesRow))
                {
                    PresentWaypointNotesModal("Edit waypoint", "Save", waypoint.Name, waypoint.Notes, (string name, string notes) =>
                    {
                        waypoint.Name = name;
                        waypoint.Notes = notes;
                        onWaypointChange(waypoint);
                    });
                }

                if (value == options.IndexOf(removeWaitRow))
                {
                    waypoint.ClearWaiting();
                    onWaypointChange(waypoint);
                }

                if (!isRouteWindow && value == options.IndexOf(skipWaypointRow))
                {
                    WaypointQueueController.Shared.SkipWaypoint(waypoint);
                }

                if (value == options.IndexOf(deleteWaypointRow))
                {
                    onWaypointDelete(waypoint);
                }
            }).Width(30f).Height(30f);
            builder.Spacer(8f);
        }

        private static void PresentWaypointNotesModal(string title, string submitText, string editName, string editNotes, Action<string, string> onSubmit)
        {
            ModalAlertController.Present(delegate (UIPanelBuilder builder, Action dismiss)
            {
                builder.AddLabel(title, delegate (TMP_Text text)
                {
                    text.fontSize = 22f;
                    text.horizontalAlignment = HorizontalAlignmentOptions.Center;
                });
                builder.AddSection("Name", delegate (UIPanelBuilder builder)
                {
                    builder.AddInputField(editName, delegate (string newName)
                    {
                        editName = newName;
                    }, "Name");
                });
                builder.AddSection("Notes", delegate (UIPanelBuilder builder)
                {
                    builder.AddMultilineTextEditor(editNotes, "Notes", delegate (string newNotes)
                    {
                        editNotes = newNotes;
                    }, delegate
                    {
                    }).Height(200f);
                });
                builder.Spacer(16f);
                builder.AlertButtons(delegate (UIPanelBuilder builder)
                {
                    builder.AddButtonMedium("Cancel", dismiss);
                    builder.AddButtonMedium(submitText, delegate
                    {
                        onSubmit(editName.Trim(), editNotes.Trim());
                        dismiss();
                    });
                });
            }, false, 500);
        }

        private UIPanelBuilder BuildStatusLabelField(ManagedWaypoint waypoint, UIPanelBuilder builder)
        {
            string locoId = waypoint.LocomotiveId;
            string wpId = waypoint.Id;
            string fallback = waypoint.StatusLabel;
            builder.AddField("Status", builder.HStack(field =>
            {
                field.AddLabel(() => GetLiveWaypointStatusLabel(locoId, wpId, fallback), UIPanelBuilder.Frequency.Periodic);
            }));
            return builder;
        }

        private static string GetLiveWaypointStatusLabel(string locoId, string wpId, string fallback)
        {
            try
            {
                if (!string.IsNullOrEmpty(locoId) && ModStateManager.Shared != null
                    && ModStateManager.Shared.LocoWaypointStates.TryGetValue(locoId, out var st))
                {
                    if (st.UnresolvedWaypoint != null && st.UnresolvedWaypoint.Id == wpId)
                        return st.UnresolvedWaypoint.StatusLabel ?? fallback;
                    var inList = st.Waypoints?.FirstOrDefault(w => w != null && w.Id == wpId);
                    if (inList != null)
                        return inList.StatusLabel ?? fallback;
                }
            }
            catch { }
            return fallback ?? "";
        }

        private UIPanelBuilder BuildDestinationField(ManagedWaypoint waypoint, UIPanelBuilder builder)
        {
            builder.AddField($"Destination", builder.HStack(delegate (UIPanelBuilder field)
            {
                field.AddLabel(waypoint.AreaName?.Length > 0 ? waypoint.AreaName : "Unknown").Width(160f);
            }));
            return builder;
        }

        private UIPanelBuilder BuildTrainSymbolField(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            var (labels, values, selectedIndex) = BuildTimetableSymbolChoices(waypoint.TimetableSymbol);

            var trainSymbolField = builder.AddField($"Then change symbol",
            builder.AddDropdown(labels, selectedIndex, (int idx) =>
            {
                // Map: 0 = No change (null), 1 = None (""), 2+ = actual symbol names
                waypoint.TimetableSymbol = values[idx];                 // null or "" or actual symbol
                onWaypointChange(waypoint);
            }));

            AddLabelOnlyTooltip(trainSymbolField, "Then change symbol", "Change to this timetable train symbol once this waypoint is reached.");
            return builder;
        }

        private UIPanelBuilder BuildStopAtWaypointField(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange, bool isRouteWindow)
        {
            var stopAtWaypointField = builder.AddField($"Stop at waypoint", builder.AddToggle(() => waypoint.StopAtWaypoint || waypoint.IsCoupling, delegate (bool value)
            {
                waypoint.StopAtWaypoint = value;
                if (!waypoint.StopAtWaypoint && !isRouteWindow)
                {
                    int maxSpeed = 35;
                    if (Multiplayer.IsHost)
                    {
                        AutoEngineerService autoEngineerService = ModLocator.ServiceProvider.GetService<AutoEngineerService>();
                        maxSpeed = autoEngineerService.GetOrdersMaxSpeed(waypoint.Locomotive);
                    }
                    waypoint.WaypointTargetSpeed = maxSpeed;
                }
                onWaypointChange(waypoint);
            }, interactable: !waypoint.IsCoupling));

            AddLabelOnlyTooltip(stopAtWaypointField, "Stop at waypoint", "Controls whether the train will come to a complete stop at the waypoint.\n\nIf you are not stopping, you cannot perform refueling orders.");
            return builder;
        }

        private UIPanelBuilder BuildThenChangeSpeedField(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange, bool isRouteWindow)
        {
            builder.AddField("Then change speed", builder.AddToggle(() => waypoint.WillChangeMaxSpeed, value =>
            {
                waypoint.WillChangeMaxSpeed = value;
                if (value && waypoint.MaxSpeedForChange <= 0 && !waypoint.UseTrackSpeedLimitForMaxSpeed)
                {
                    int maxSpeed = 35;
                    if (!isRouteWindow && Multiplayer.IsHost && waypoint.Locomotive != null)
                    {
                        AutoEngineerService autoEngineerService = ModLocator.ServiceProvider.GetService<AutoEngineerService>();
                        maxSpeed = autoEngineerService.GetOrdersMaxSpeed(waypoint.Locomotive);
                    }
                    waypoint.MaxSpeedForChange = maxSpeed > 0 ? maxSpeed : 35;
                }
                onWaypointChange(waypoint);
            }));
            return builder;
        }

        private UIPanelBuilder BuildChangeMaxSpeedField(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            int limit = Mathf.Max(45, Track.TrackSegment.RailroadSpeedLimitMph);
            var changeMaxSpeedField = builder.AddField($"Max speed", builder.HStack((UIPanelBuilder field) =>
            {
                string speedText = waypoint.UseTrackSpeedLimitForMaxSpeed
                    ? $"Max ({Track.TrackSegment.RailroadSpeedLimitMph} mph)"
                    : $"{waypoint.MaxSpeedForChange} mph";
                field.AddLabel(speedText)
                        .TextWrap(TextOverflowModes.Overflow, TextWrappingModes.NoWrap)
                        .Width(110f);
                field.AddButtonCompact("-", delegate
                {
                    int baseSpeed = waypoint.UseTrackSpeedLimitForMaxSpeed ? Track.TrackSegment.RailroadSpeedLimitMph : waypoint.MaxSpeedForChange;
                    waypoint.UseTrackSpeedLimitForMaxSpeed = false;
                    waypoint.MaxSpeedForChange = Mathf.Max(baseSpeed - GetOffsetAmount(), 0);
                    onWaypointChange(waypoint);
                }).Disable(!waypoint.UseTrackSpeedLimitForMaxSpeed && waypoint.MaxSpeedForChange <= 0).Width(24f);
                field.AddButtonCompact("+", delegate
                {
                    int baseSpeed = waypoint.UseTrackSpeedLimitForMaxSpeed ? Track.TrackSegment.RailroadSpeedLimitMph : waypoint.MaxSpeedForChange;
                    waypoint.UseTrackSpeedLimitForMaxSpeed = false;
                    waypoint.MaxSpeedForChange = Mathf.Min(baseSpeed + GetOffsetAmount(), limit);
                    onWaypointChange(waypoint);
                }).Disable(!waypoint.UseTrackSpeedLimitForMaxSpeed && waypoint.MaxSpeedForChange >= limit).Width(24f);
                field.Spacer(6f);
                field.AddButtonCompact(waypoint.UseTrackSpeedLimitForMaxSpeed ? "Fixed" : "Max", delegate
                {
                    waypoint.UseTrackSpeedLimitForMaxSpeed = !waypoint.UseTrackSpeedLimitForMaxSpeed;
                    if (!waypoint.UseTrackSpeedLimitForMaxSpeed && waypoint.MaxSpeedForChange <= 0)
                    {
                        waypoint.MaxSpeedForChange = Track.TrackSegment.RailroadSpeedLimitMph;
                    }
                    onWaypointChange(waypoint);
                });
            }));

            AddLabelOnlyTooltip(changeMaxSpeedField, "Change max speed", "Assigns a new max speed for the locomotive after reaching this waypoint. Click Max to restore the railroad's speed limit.");
            return builder;
        }

        private UIPanelBuilder BuildMowSection(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            List<string> mowOptions = ["No change", "Enable work cars", "Disable work cars"];
            var mowField = builder.AddField("MoW work cars", builder.AddDropdown(mowOptions, (int)waypoint.MowAction, val =>
            {
                waypoint.MowAction = (ManagedWaypoint.MowWorkCarAction)val;
                onWaypointChange(waypoint);
            }).Width(200f));
            AddLabelOnlyTooltip(mowField, "MoW work cars", "Automatically enable or disable coupled Maintenance-of-Way work cars upon arriving at this waypoint.");

            if (waypoint.MowAction == ManagedWaypoint.MowWorkCarAction.Enable)
            {
                List<string> classOptions = ["Keep current", "Class 1", "Class 2", "Class 3", "Class 4", "Class 5"];
                int clsIdx = Mathf.Clamp(waypoint.MowMaintainToClass, 0, 5);
                builder.AddField("Maintain to class", builder.AddDropdown(classOptions, clsIdx, val =>
                {
                    waypoint.MowMaintainToClass = val;
                    onWaypointChange(waypoint);
                }).Width(200f));
            }

            return builder;
        }

        private UIPanelBuilder BuildPassingSpeedLimitField(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            var passingSpeedField = builder.AddField($"Passing speed limit", builder.HStack((UIPanelBuilder field) =>
            {
                if (waypoint.WillLimitPassingSpeed)
                {
                    field.AddLabel($"{waypoint.WaypointTargetSpeed} mph")
                        .TextWrap(TextOverflowModes.Overflow, TextWrappingModes.NoWrap)
                        .Width(100f);
                    field.AddButtonCompact("-", delegate
                    {
                        int result = Mathf.Max(waypoint.WaypointTargetSpeed - GetOffsetAmount(), 0);
                        waypoint.WaypointTargetSpeed = result;
                        onWaypointChange(waypoint);
                    }).Disable(waypoint.WaypointTargetSpeed <= 0).Width(24f);
                    field.AddButtonCompact("+", delegate
                    {
                        waypoint.WaypointTargetSpeed += GetOffsetAmount();
                        onWaypointChange(waypoint);
                    }).Width(24f);
                    field.AddButtonCompact("Kick", delegate
                    {
                        waypoint.ConfigureForKicking();
                        onWaypointChange(waypoint);
                    });
                }
                else
                {
                    field.AddLabel($"No passing speed limit");
                }
                field.Spacer();

                string setOrUnsetLimit = waypoint.WillLimitPassingSpeed ? "Unset" : "Set";
                field.AddButtonCompact(setOrUnsetLimit, delegate
                {
                    waypoint.WillLimitPassingSpeed = !waypoint.WillLimitPassingSpeed;
                    onWaypointChange(waypoint);
                });
                field.Spacer(8f);
            }));

            AddLabelOnlyTooltip(passingSpeedField, "Passing speed limit", "When passing this waypoint, the engineer will aim to be traveling at or below this speed.\n\nIf there is a track speed restriction, the engineer will not exceed that speed restriction to ensure safety.");
            return builder;
        }

        private UIPanelBuilder BuildSendPastWaypointField(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            var sendPastWaypointField = builder.AddField("Send past waypoint", builder.AddToggle(() => waypoint.MoveTrainPastWaypoint, (bool value) =>
            {
                waypoint.MoveTrainPastWaypoint = value;
                onWaypointChange(waypoint);
            }));

            AddLabelOnlyTooltip(sendPastWaypointField, "Send past waypoint", "The engineer will attempt to move the train's length past the waypoint so that the end of the train is at the waypoint.");
            return builder;
        }

        private UIPanelBuilder BuildCouplingFieldSection(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange, bool isRouteWindow = false)
        {
            builder.AddField($"Couple to ", builder.HStack(delegate (UIPanelBuilder field)
            {
                string labelText = "Failed to find car";
                if (!string.IsNullOrEmpty(waypoint.CoupleToCarId) && waypoint.TryResolveCoupleToCar(out Car coupleToCar))
                {
                    string endTag = waypoint.CoupleToCarEnd.HasValue ? $" ({waypoint.CoupleToCarEnd.Value})" : "";
                    labelText = $"{coupleToCar.Ident}{endTag}";
                }
                else if (waypoint.CouplingSearchResultCar != null)
                {
                    labelText = waypoint.CouplingSearchResultCar.Ident.ToString();
                }
                else if (waypoint.WillSeekSpecificCarCoupling && string.IsNullOrEmpty(waypoint.CouplingSearchText))
                {
                    labelText = "None";
                }
                else if (waypoint.WillSeekNearestCoupling)
                {
                    labelText = "Nearest car upon arrival";
                }
                else if (waypoint.WillCoupleBack)
                {
                    labelText = "Last cut upon arrival";
                }
                else if (waypoint.WillCoupleToWaypointCut)
                {
                    labelText = "Referenced cut upon arrival";
                }

                field.AddLabel(labelText);
                if (!isRouteWindow && waypoint.IsCoupling)
                {
                    field.Spacer(8f);
                    field.AddButtonCompact("Flip car end", () =>
                    {
                        WaypointQueueController.Shared.FlipCoupleCarEnd(waypoint);
                    }).Tooltip("Flip target car end", "Switch to coupling onto the opposite end (F/R) of this car.");
                }
            }));

            if (waypoint.WillSeekNearestCoupling)
            {
                var searchTrackAheadField = builder.AddField("Search straight ahead", builder.AddToggle(() => waypoint.OnlySeekNearbyOnTrackAhead, (value) =>
                {
                    waypoint.OnlySeekNearbyOnTrackAhead = value;
                    onWaypointChange(waypoint);
                }));
                AddLabelOnlyTooltip(searchTrackAheadField, "Search straight ahead", "Limit the search for a nearby car to couple to only the track straight ahead. If this option is disabled, the mod will check in a search radius instead of a line.");
            }

            builder.HStack(delegate (UIPanelBuilder builder)
            {
                AddConnectAirAndReleaseBrakeToggles(waypoint, builder, onWaypointChange);
            });


            return builder;
        }

        private UIPanelBuilder BuildUncouplingModeField(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            string label = "Then uncouple";
            string uncouplingModeTooltip = $"""
                None - No cars will uncouple.

                By count - Choose a number of cars to uncouple and which direction to count cars from.

                Keep count - Choose how many cars to keep with the locomotive and cut the rest from that end.

                By area destination - Choose an area to uncouple a block of cars with destinations for that area.

                By industry destination - Choose an industry to uncouple a block of cars with destinations for that industry.

                By track destination - Choose a specific industry track to uncouple a block of cars with destinations for that track.

                By specific car - Choose a specific car to uncouple and which direction to cut the consist.

                By waybill status - Choose either complete or incomplete waybills to uncouple a block of cars with matching waybill status.

                All except locomotives - Uncouples all cars except locomotives and tenders.

                All front cars - Uncouples all cars in front of the locomotive (keeping locomotives, tenders, and rear cars).

                All rear cars - Uncouples all cars behind the locomotive/tender (keeping locomotives, tenders, and front cars).
                """;

            if (waypoint.WillPostCoupleCutPickup)
            {
                label = "Then pickup";
                uncouplingModeTooltip = $"""
                None - No cars will be picked up.
                
                By count - Choose a number of cars to pickup.
                
                By area destination - Choose an area to pickup a block of cars with destinations for that area.
                
                By industry destination - Choose an industry to pickup a block of cars with destinations for that industry.
                
                By track destination - Choose a specific industry track to pickup a block of cars with destinations for that track.
                
                By specific car - Choose a specific car to pickup.

                By waybill status - Choose either complete or incomplete waybills to pickup a block of cars with matching waybill status.
                
                All except locomotives - Pickup all cars except locomotives and tenders.
                """;
            }

            if (waypoint.WillPostCoupleCutDropoff)
            {
                label = "Then dropoff";
                uncouplingModeTooltip = $"""
                None - No cars will be dropped off.
                
                By count - Choose a number of cars to dropoff.

                Keep count - Choose how many cars to keep with the locomotive and drop off the rest.
                
                By area destination - Choose an area to dropoff a block of cars with destinations for that area.
                
                By industry destination - Choose an industry to dropoff a block of cars with destinations for that industry.
                
                By track destination - Choose a specific industry track to dropoff a block of cars with destinations for that track.
                
                By specific car - Choose a specific car to dropoff.

                By waybill status - Choose either complete or incomplete waybills to dropoff a block of cars with matching waybill status.
                
                All except locomotives - Dropoff all cars except locomotives and tenders.
                """;
            }

            var uncoupleModeDropdownOrder = new List<(ManagedWaypoint.UncoupleMode, string)>
            {
                (ManagedWaypoint.UncoupleMode.None, "None" ),
                (ManagedWaypoint.UncoupleMode.ByCount, "By count" ),
            };

            if (!waypoint.WillPostCoupleCutPickup)
            {
                uncoupleModeDropdownOrder.Add((ManagedWaypoint.UncoupleMode.KeepCount, "Keep count"));
            }

            uncoupleModeDropdownOrder.AddRange(
            [
                (ManagedWaypoint.UncoupleMode.ByDestinationArea, "By area destination" ),
                (ManagedWaypoint.UncoupleMode.ByDestinationIndustry, "By industry destination" ),
                (ManagedWaypoint.UncoupleMode.ByDestinationTrack, "By track destination" ),
                (ManagedWaypoint.UncoupleMode.BySpecificCar, "By specific car" ),
                (ManagedWaypoint.UncoupleMode.ByOpsPositionStatus, "By waybill status" ),
                (ManagedWaypoint.UncoupleMode.ByLoadStatus, "By load status" ),
                (ManagedWaypoint.UncoupleMode.AllExceptLocomotives, "All except locomotives" )
            ]);

            if (!waypoint.WillPostCoupleCutPickup && !waypoint.WillPostCoupleCutDropoff)
            {
                uncoupleModeDropdownOrder.Add((ManagedWaypoint.UncoupleMode.AllFrontCars, "All front cars"));
                uncoupleModeDropdownOrder.Add((ManagedWaypoint.UncoupleMode.AllRearCars, "All rear cars"));
            }

            var uncoupleModeValues = uncoupleModeDropdownOrder.Select(x => x.Item1).ToList();
            var uncoupleModeLabels = uncoupleModeDropdownOrder.Select(x => x.Item2).ToList();

            int currentSelected = uncoupleModeValues.FindIndex(x => x == waypoint.UncouplingMode);
            if (currentSelected < 0) currentSelected = 0;
            var uncouplingModeField = builder.AddField(label, builder.AddDropdown(uncoupleModeLabels, currentSelected, (int value) =>
                {
                    var newMode = uncoupleModeValues[value];
                    waypoint.UncouplingMode = newMode;
                    if (newMode == ManagedWaypoint.UncoupleMode.KeepCount && waypoint.NumberOfCarsToCut <= 0)
                    {
                        waypoint.NumberOfCarsToCut = 1;
                    }
                    _opsDestinationOptionsByWaypointId.Remove(waypoint.Id);
                    onWaypointChange(waypoint);
                }));


            AddLabelOnlyTooltip(uncouplingModeField, "Uncoupling mode", uncouplingModeTooltip);
            return builder;
        }

        private UIPanelBuilder BuildUncoupleByCountField(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            string countFieldLabel = waypoint.WillUncoupleKeepCount
                ? "Cars to keep"
                : (waypoint.WillPostCoupleCutPickup ? "Cars to pickup" : (waypoint.WillPostCoupleCutDropoff ? "Cars to dropoff" : "Cars to cut"));

            builder.HStack(delegate (UIPanelBuilder builder)
            {
                builder.AddField(countFieldLabel, builder.HStack(delegate (UIPanelBuilder field)
                {
                    AddCarCutButtons(waypoint, field, onWaypointChange, null);
                }));
            });

            if (waypoint.WillUncoupleKeepCount || waypoint.NumberOfCarsToCut > 0)
            {
                // Pickup and dropoff already have an implicit direction
                if (!waypoint.WillPostCoupleCutDropoff && !waypoint.WillPostCoupleCutPickup)
                {
                    List<string> countFromOpts = waypoint.ExecuteInPlace
                        ? ["Front of train", "Rear of train"]
                        : ["Closest to waypoint", "Furthest from waypoint"];
                    builder.AddField($"Count cars from",
                    builder.AddDropdown(countFromOpts, waypoint.CountUncoupledFromNearestToWaypoint ? 0 : 1, (int value) =>
                    {
                        waypoint.CountUncoupledFromNearestToWaypoint = !waypoint.CountUncoupledFromNearestToWaypoint;
                        onWaypointChange(waypoint);
                    }));
                }

                builder.HStack(delegate (UIPanelBuilder builder)
                {
                    AddBleedAirAndSetBrakeToggles(waypoint, builder, onWaypointChange);
                });

                builder.HStack(row =>
                {
                    AddLeaveAirBottledToggle(waypoint, row, onWaypointChange);

                    if (!waypoint.WillPostCoupleCutPickup && !waypoint.WillPostCoupleCutDropoff && !waypoint.WillUncoupleKeepCount)
                    {
                        BuildMakeUncoupledCarsActiveField(waypoint, row, onWaypointChange);
                    }
                });
            }

            return builder;
        }

        private UIPanelBuilder BuildUncoupleByOpsPositionStatusField(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            builder.HStack(delegate (UIPanelBuilder builder)
            {
                builder.AddField("Waybill status", builder.AddDropdown(["Spotted cars", "Unspotted cars", "No destination"], (int)waypoint.MatchOpsPositionStatus, (int val) =>
                {
                    waypoint.MatchOpsPositionStatus = (ManagedWaypoint.OpsPositionStatus)val;
                    onWaypointChange(waypoint);
                }));
            });

            BuildExcludeMatchingCarsFromCutField(waypoint, builder, onWaypointChange);

            BuildCutBlockFromField(waypoint, builder, onWaypointChange);

            builder.HStack(delegate (UIPanelBuilder builder)
            {
                AddBleedAirAndSetBrakeToggles(waypoint, builder, onWaypointChange);
            });

            builder.HStack(row =>
            {
                AddLeaveAirBottledToggle(waypoint, row, onWaypointChange);

                if (!waypoint.WillPostCoupleCutPickup && !waypoint.WillPostCoupleCutDropoff)
                {
                    BuildMakeUncoupledCarsActiveField(waypoint, row, onWaypointChange);
                }
            });

            return builder;
        }

        private UIPanelBuilder BuildUncoupleByDestinationField(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            var searchFilterField = builder.AddField("Search filter", builder.AddInputField(waypoint.DestinationSearchText, placeholder: "Type to filter destination options", onApply: (string value) =>
            {
                waypoint.DestinationSearchText = value;
                _opsDestinationOptionsByWaypointId.Remove(waypoint.Id);
                onWaypointChange(waypoint);
            }));

            AddLabelOnlyTooltip(searchFilterField, "Search filter", "Filters the dropdown list of destination options");

            if (!_opsDestinationOptionsByWaypointId.TryGetValue(waypoint.Id, out var destinationChoices))
            {
                switch (waypoint.UncouplingMode)
                {
                    case ManagedWaypoint.UncoupleMode.ByDestinationTrack:
                        destinationChoices = BuildTrackDestinationMatchDropdown(waypoint);
                        break;
                    case ManagedWaypoint.UncoupleMode.ByDestinationIndustry:
                        destinationChoices = BuildIndustryDestinationMatchDropdown(waypoint);
                        break;
                    case ManagedWaypoint.UncoupleMode.ByDestinationArea:
                        destinationChoices = BuildAreaDestinationMatchDropdown(waypoint);
                        break;
                    default:
                        destinationChoices = [];
                        break;
                }
            }

            int currentIndex = destinationChoices.FindIndex(x => x.Value == waypoint.UncoupleDestinationId);

            if (currentIndex == -1)
            {
                currentIndex = 0;
            }

            var matchingDestinationField = builder.AddField("Matching destination", builder.AddDropdown(destinationChoices.Select(x => x.Label).ToList(), currentIndex, index =>
            {
                waypoint.UncoupleDestinationId = destinationChoices[index].Value;
                bool choiceIsEmpty = string.IsNullOrEmpty(destinationChoices[index].Value);
                waypoint.DestinationSearchText = choiceIsEmpty ? string.Empty : destinationChoices[index].Label;
                onWaypointChange(waypoint);
            }));

            string matchingDestinationTooltip = """
                Select an option to uncouple a block of cars with matching destinations. When uncoupling, the mod will check cars starting from the train end you select to cut a block from. These cars will be added to the uncoupled cut until it finds the first matching contiguous block of cars. The matching block is included in the uncoupled cut by default, but you can also choose to exclude the match.
                """;

            if (waypoint.WillPostCoupleCutPickup)
            {
                matchingDestinationTooltip = """
                    Select an option to pickup a block of cars with matching destinations. When picking up cars after coupling, the mod will start from the car you coupled to and search for a block of matching cars in the direction that you coupled. Each car will be picked up until it finds the end of the matching block, either the closest block or furthest block depending on your choice.
                    """;
            }

            if (waypoint.WillPostCoupleCutDropoff)
            {
                matchingDestinationTooltip = """
                    Select an option to dropoff a block of cars with matching destinations. When dropping off cars after coupling, the mod will start from your original consist car that coupled to the other car and search for a block of matching cars in the direction of your original consist before coupling. Each car will be dropped off until it finds the end of the matching block, either the closest block or furthest block depending on your choice.
                    """;
            }

            AddLabelOnlyTooltip(matchingDestinationField, "Matching destination", matchingDestinationTooltip);

            BuildExcludeMatchingCarsFromCutField(waypoint, builder, onWaypointChange);

            BuildCutBlockFromField(waypoint, builder, onWaypointChange);

            builder.HStack(delegate (UIPanelBuilder builder)
            {
                AddBleedAirAndSetBrakeToggles(waypoint, builder, onWaypointChange);
            });

            builder.HStack(row =>
            {
                AddLeaveAirBottledToggle(waypoint, row, onWaypointChange);

                if (!waypoint.WillPostCoupleCutPickup && !waypoint.WillPostCoupleCutDropoff)
                {
                    BuildMakeUncoupledCarsActiveField(waypoint, row, onWaypointChange);
                }
            });

            return builder;
        }

        private UIPanelBuilder BuildExcludeMatchingCarsFromCutField(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            var excludeMatchingCarsFromCutField = builder.AddField("Exclude match from cut", builder.AddToggle(() => waypoint.ExcludeMatchingCarsFromCut, (bool value) =>
            {
                waypoint.ExcludeMatchingCarsFromCut = value;
                onWaypointChange(waypoint);
            }));

            string excludeMatchingCarsFromCutTooltip = """
                If this is enabled, the matching cars won't be included in the uncoupled cut.

                Example: your train will arrive at a waypoint with the locomotive closest to the waypoint. Behind the locomotive, the consist has a large block of Whittier cars followed by a mix of non-Whittier cars at the end. You want to uncouple all non-Whittier cars without counting the individual cars.

                To do that, you can select the matching destination as Whittier, exclude this match from the cut, and choose to cut the block from the furthest train end from waypoint. When uncoupling, the mod will begin checking cars from that end to add to the list of cars to cut and stop once it finds a matching Whittier car. If this option were not enabled, then the matching Whittier cars would also be included in this uncoupled cut.
                """;

            AddLabelOnlyTooltip(excludeMatchingCarsFromCutField, "Exclude matching cars from cut", excludeMatchingCarsFromCutTooltip);

            return builder;
        }

        private UIPanelBuilder BuildCutBlockFromField(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            string cutBlockLabel = "Cut block from";
            List<string> cutBlockFromOptions = waypoint.ExecuteInPlace
                ? ["Front of train", "Rear of train"]
                : ["Closest end to waypoint", "Furthest end from waypoint"];

            if (waypoint.WillPostCoupleCutDropoff || waypoint.WillPostCoupleCutPickup)
            {
                cutBlockLabel = "Block to match";
                cutBlockFromOptions = ["Closest block", "Furthest block"];
            }

            var cutBlockFromField = builder.AddField(cutBlockLabel,
            builder.AddDropdown(cutBlockFromOptions, waypoint.CountUncoupledFromNearestToWaypoint ? 0 : 1, (int value) =>
            {
                waypoint.CountUncoupledFromNearestToWaypoint = !waypoint.CountUncoupledFromNearestToWaypoint;
                onWaypointChange(waypoint);
            }));

            string cutBlockFromTooltip = """
                This option determines which end of the train the matching block cut starts from. This is needed to determine your intent particularly if the matching block is in the middle of the consist.

                When uncoupling, the mod will check cars starting from the train end you selected. These cars will be added to the uncoupled cut until it finds the first matching contiguous block of cars which are included in the uncoupled cut by default, but you can choose to exclude the match with a different option.

                Example: your train will arrive at a waypoint with the locomotive closest to the waypoint. Behind the locomotive, the consist has a large block of Whittier cars followed by non-Whittier cars. You want to dropoff the Whittier cars without counting how many cars you have.

                To do that, you can select the matching Whittier destination, cut the block from closest end to the waypoint which will include the locomotive since that it at the closest end, and in this case very importantly also select make uncoupled cars active.
                """;

            if (waypoint.WillPostCoupleCutPickup)
            {
                cutBlockFromTooltip = """
                This option determines whether to pickup the closest block of matching cars or the furthest block.

                The matching block will always start from the car you coupled to and search for cars in the direction that you coupled.

                Example: You want to pickup Whittier cars from a consist of Whittier (W) and Sylva (S) cars. The locomotive (L) just coupled to the right most Sylva car.
                S-W-W-S-W-W-S-S-L

                Picking up the closest block of Whittier cars will result in:
                W-W-S-S-L

                Picking up the furthest block of Whittier cars will result in:
                W-W-S-W-W-S-S-L
                """;
            }

            if (waypoint.WillPostCoupleCutDropoff)
            {
                cutBlockFromTooltip = """
                This option determines whether to dropoff the closest block of matching cars or the furthest block.

                The matching block will always start from your original consist car that coupled to the other car. It will search for matching cars in the direction of your original consist before coupling.

                Example: You want to dropoff Whittier cars from your consist of Whittier (W) and Sylva (S) cars. The locomotive (L) couples its consist to the car (C).
                C-W-W-S-W-W-S-S-L

                Dropping off closest block of Whittier cars will cut:
                C-W-W

                Dropping off furthest block of Whittier cars will cut:
                C-W-W-S-W-W
                """;
            }

            AddLabelOnlyTooltip(cutBlockFromField, cutBlockLabel, cutBlockFromTooltip);
            return builder;
        }

        private UIPanelBuilder BuildUncoupleBySpecificCarField(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            var searchForCarField = builder.AddField("Search for car", builder.HStack(field =>
            {
                field.AddInputField(waypoint.UncouplingSearchText ?? "", (string value) =>
                {
                    waypoint.UncouplingSearchText = value;
                    Car foundCar = waypoint.UncouplingSearchResultCar;
                    if (foundCar != null)
                    {
                        waypoint.UncouplingSearchText = foundCar.Ident.ToString();
                    }
                    onWaypointChange(waypoint);
                }, "Enter car id").FlexibleWidth();

                field.Spacer();

                field.AddButton("Clear", () =>
                {
                    waypoint.UncouplingSearchText = "";
                    waypoint.UncouplingSearchResultCarId = "";
                    onWaypointChange(waypoint);
                });
            }));

            builder.Spacer(8f);

            var buttonsField = builder.AddField("", builder.HStack(field =>
            {
                field.AddButton("Select by click", () =>
                {
                    WaypointCarPicker.Shared.StartPickingCar(waypoint, onWaypointChange, forUncoupling: true);
                });
                field.AddButton("Jump to", () =>
                {
                    if (waypoint.UncouplingSearchResultCar != null)
                    {
                        CameraSelector.shared.JumpToPoint(waypoint.UncouplingSearchResultCar.OpsLocation.GetPosition(), waypoint.UncouplingSearchResultCar.OpsLocation.GetRotation(), CameraSelector.CameraIdentifier.Strategy);
                    }
                }).Disable(waypoint.UncouplingSearchResultCar == null);
            }));

            builder.Spacer(8f);

            string searchResult = "Search or select a car";
            if (waypoint.UncouplingSearchResultCar != null)
            {
                searchResult = $"Found {waypoint.UncouplingSearchResultCar.Ident}";
            }
            else if (!string.IsNullOrEmpty(waypoint.UncouplingSearchText))
            {
                searchResult = $"Cannot find \"{waypoint.UncouplingSearchText}\"";
            }
            var labelField = builder.AddField("Search result", builder.AddLabel(searchResult));

            // Pickup and dropoff already have an implicit direction
            if (!waypoint.WillPostCoupleCutDropoff && !waypoint.WillPostCoupleCutPickup)
            {
                List<string> dirOpts = waypoint.ExecuteInPlace
                    ? ["Toward front of train", "Toward rear of train"]
                    : ["Toward waypoint", "Away from waypoint"];
                builder.AddField($"Direction to cut",
                builder.AddDropdown(dirOpts, waypoint.CountUncoupledFromNearestToWaypoint ? 0 : 1, (int value) =>
                {
                    waypoint.CountUncoupledFromNearestToWaypoint = !waypoint.CountUncoupledFromNearestToWaypoint;
                    onWaypointChange(waypoint);
                }));

                var excludeMatchingCarsFromCutField = builder.AddField("Exclude car from cut", builder.AddToggle(() => waypoint.ExcludeMatchingCarsFromCut, value =>
                {
                    waypoint.ExcludeMatchingCarsFromCut = value;
                    onWaypointChange(waypoint);
                }));

                AddLabelOnlyTooltip(excludeMatchingCarsFromCutField, "Exclude car from cut", "If this is enabled, the selected car will NOT be included in the uncoupled cut." +
                    "\n\nThis can be useful to uncouple all cars past the locomotive tender by selecting the tender, excluding it from the cut, and choosing the appropriate direction to cut the cars.");
            }

            builder.HStack(delegate (UIPanelBuilder builder)
            {
                AddBleedAirAndSetBrakeToggles(waypoint, builder, onWaypointChange);
            });

            builder.HStack(row =>
            {
                AddLeaveAirBottledToggle(waypoint, row, onWaypointChange);

                if (!waypoint.WillPostCoupleCutPickup && !waypoint.WillPostCoupleCutDropoff)
                {
                    BuildMakeUncoupledCarsActiveField(waypoint, row, onWaypointChange);
                }
            });

            return builder;
        }

        private UIPanelBuilder BuildMakeUncoupledCarsActiveField(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            var makeUncoupledCarsActiveField = builder.AddField($"Make uncoupled cars active", builder.AddToggle(() => waypoint.TakeUncoupledCarsAsActiveCut, delegate (bool value)
            {
                waypoint.TakeUncoupledCarsAsActiveCut = value;
                onWaypointChange(waypoint);
            }));

            AddLabelOnlyTooltip(makeUncoupledCarsActiveField, "Make uncoupled cars active", "If this is active, the number of cars to uncouple will still be part of the active train. " +
                "The rest of the train will be treated as an uncoupled cut which may bleed air and apply handbrakes. " +
                "This is particularly useful for local freight switching." +
                "\n\nA train of 10 cars arrives in Whittier. The 2 cars behind the locomotive need to be delivered. " +
                "By checking \"Make uncoupled cars active\", you can order the engineer to travel to a waypoint, uncouple 4 cars including the locomotive and tender, and travel to another waypoint to the industry track to deliver the 2 cars, all while knowing that the rest of the local freight consist has handbrakes applied.");
            return builder;
        }

        private static UIPanelBuilder BuildWaitingBeforeCuttingField(UIPanelBuilder builder)
        {
            builder.AddField("", builder.HStack((UIPanelBuilder field) =>
            {
                field.AddLabel("Waiting until train is at rest before cutting cars", (TMP_Text text) =>
                {
                    text.fontStyle = FontStyles.Bold;
                });
            }));
            return builder;
        }

        private void BuildPostCouplingCutSection(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            BuildPostCouplingCutModeField(waypoint, builder, onWaypointChange);

            BuildUncouplingModeField(waypoint, builder, onWaypointChange);

            if (waypoint.WillUncoupleByCount || waypoint.WillUncoupleKeepCount)
            {
                BuildUncoupleByCountField(waypoint, builder, onWaypointChange);
            }

            if (waypoint.WillUncoupleByDestination)
            {
                BuildUncoupleByDestinationField(waypoint, builder, onWaypointChange);
            }

            if (waypoint.WillUncoupleBySpecificCar)
            {
                BuildUncoupleBySpecificCarField(waypoint, builder, onWaypointChange);
            }

            if (waypoint.WillUncoupleAllExceptLocomotives || waypoint.WillUncoupleAllFrontCars || waypoint.WillUncoupleAllRearCars)
            {
                BuildUncoupleAllExceptLocomotive(waypoint, builder, onWaypointChange);
            }

            if (waypoint.WillUncoupleByOpsPositionStatus)
            {
                BuildUncoupleByOpsPositionStatusField(waypoint, builder, onWaypointChange);
            }

            if (waypoint.WillUncoupleByLoadStatus)
            {
                BuildUncoupleByLoadStatusField(waypoint, builder, onWaypointChange);
            }
        }

        private UIPanelBuilder BuildThenPerformCutToggle(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            builder.HStack(row =>
            {
                var thenPickupField = row.AddField("Then pickup", builder.AddToggle(() => waypoint.PostCouplingCutMode != ManagedWaypoint.PostCoupleCutType.None, value =>
                {
                    if (value)
                    {
                        waypoint.PostCouplingCutMode = ManagedWaypoint.PostCoupleCutType.Pickup;
                        waypoint.UncouplingMode = (ManagedWaypoint.UncoupleMode)ModLocator.Settings.DefaultPostCouplingCutUncouplingMode;
                        onWaypointChange(waypoint);
                    }
                }));
                AddLabelOnlyTooltip(thenPickupField, "Pickup", "Enabling this allows you to perform a cut immediately after coupling in order to pickup cars from that cut.");

                var thenDropoffField = row.AddField("Then dropoff", builder.AddToggle(() => waypoint.PostCouplingCutMode != ManagedWaypoint.PostCoupleCutType.None, value =>
                {
                    if (value)
                    {
                        waypoint.PostCouplingCutMode = ManagedWaypoint.PostCoupleCutType.Dropoff;
                        waypoint.UncouplingMode = (ManagedWaypoint.UncoupleMode)ModLocator.Settings.DefaultPostCouplingCutUncouplingMode;
                        onWaypointChange(waypoint);
                    }
                }));
                AddLabelOnlyTooltip(thenDropoffField, "Dropoff", "Enabling this allows you to perform a cut immediately after coupling in order to dropoff cars from your consist.");
            });

            return builder;
        }

        private UIPanelBuilder BuildPostCouplingCutModeField(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            List<ManagedWaypoint.PostCoupleCutType> postCoupleCutTypesOrdered = [
                ManagedWaypoint.PostCoupleCutType.None,
                ManagedWaypoint.PostCoupleCutType.Pickup,
                ManagedWaypoint.PostCoupleCutType.Dropoff];

            var postCouplingCutField = builder.AddField($"After coupling", builder.AddDropdown(["Remove post-coupling cut", "Pickup", "Dropoff"], postCoupleCutTypesOrdered.IndexOf(waypoint.PostCouplingCutMode), index =>
            {
                waypoint.PostCouplingCutMode = postCoupleCutTypesOrdered[index];
                onWaypointChange(waypoint);
            }));

            string postCouplingCutTooltip = """
                After coupling, you can pickup or dropoff cars relative to the car you are coupling to. This is very useful when queueing switching orders.

                If you couple to a cut of 3 cars and "Pickup by count" 2 cars, you will leave with the 2 closest cars and the 3rd car will be left behind.

                You "Pickup" cars from the cut you are coupling to.

                If you are coupling 2 additional cars to 1 car already spotted, you can "Dropoff" 2 cars and continue to the next queued waypoint.

                You "Dropoff" cars from your current consist.

                If you Pickup or Dropoff 0 cars, you will NOT perform a post-coupling cut. In other words, you will remain coupled to all cars.
                """;

            AddLabelOnlyTooltip(postCouplingCutField, "Pickup or dropoff", postCouplingCutTooltip);

            return builder;
        }

        private UIPanelBuilder BuildCouplingModeField(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            List<string> modeLabels = [
                "None",
                "To nearest car",
                "To a specific car",
                "Couple back to last cut",
                "Couple to cut from waypoint"
            ];
            var couplingModeField = builder.AddField($"Then couple", builder.AddDropdown(modeLabels, (int)waypoint.CouplingSearchMode, (int value) =>
                {
                    var selectedMode = (ManagedWaypoint.CoupleSearchMode)value;
                    waypoint.CouplingSearchMode = selectedMode;
                    if (selectedMode == ManagedWaypoint.CoupleSearchMode.None)
                    {
                        waypoint.RemovePostCouplingCut();
                    }
                    onWaypointChange(waypoint);
                }));

            string tooltipTitle = "Coupling mode";
            string body = "To nearest car - Couple to the nearest car to the waypoint.\n\n"
                + "To a specific car - Search or click a specific car to couple to.\n\n"
                + "Couple back to last cut - Return to whichever cars this train last uncoupled.\n\n"
                + "Couple to cut from waypoint - Return to the exact cars left behind by a chosen earlier waypoint (survives saved routes).";

            AddLabelOnlyTooltip(couplingModeField, tooltipTitle, body);
            return builder;
        }

        private void BuildCoupleFromWaypointField(ManagedWaypoint waypoint, string ownerId, int currentIndex, bool isRouteWindow, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            List<ManagedWaypoint> allWaypoints = isRouteWindow
                ? (RouteRegistry.GetById(ownerId)?.Waypoints ?? [])
                : ModStateManager.Shared.GetLocoWaypointState(ownerId).Waypoints;

            List<string> labels = [];
            List<string> ids = [];
            for (int i = 0; i < currentIndex && i < allWaypoints.Count; i++)
            {
                ManagedWaypoint earlier = allWaypoints[i];
                if (earlier.HasAnyCutOrders || earlier.RunAroundMode != ManagedWaypoint.RunAroundSide.None)
                {
                    string desc = !string.IsNullOrEmpty(earlier.Name) ? earlier.Name : WaypointDescriber.Describe(earlier);
                    labels.Add($"Waypoint {i + 1}: {desc}");
                    ids.Add(earlier.Id);
                }
            }

            if (ids.Count == 0)
            {
                builder.AddField("Cut from", builder.AddLabel("<color=#e0a040>No earlier uncoupling waypoint</color>"));
                return;
            }

            int selectedIdx = ids.IndexOf(waypoint.CoupleBackFromWaypointId ?? "");
            if (selectedIdx < 0)
            {
                selectedIdx = 0;
                waypoint.CoupleBackFromWaypointId = ids[0];
            }

            builder.AddField("Cut from", builder.AddDropdown(labels, selectedIdx, idx =>
            {
                waypoint.CoupleBackFromWaypointId = ids[idx];
                onWaypointChange(waypoint);
            }));
        }

        private void BuildCoupleBackEndFields(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            if (waypoint.WillCoupleBack || waypoint.WillCoupleToWaypointCut)
            {
                List<string> cutEndLabels = ["Auto (nearest)", "Same end (where cut)", "Opposite end (far end)"];
                var cutEndField = builder.AddField("Cut end", builder.AddDropdown(cutEndLabels, (int)waypoint.CoupleBackCutEnd, idx =>
                {
                    waypoint.CoupleBackCutEnd = (ManagedWaypoint.ReconnectCutEnd)idx;
                    onWaypointChange(waypoint);
                }));
                AddLabelOnlyTooltip(cutEndField, "Cut end to couple to", "Choose which end of the cut cars to couple to: Auto picks the shortest route, Same end couples where you uncoupled, Opposite end couples to the far end of the cut.");
            }
            else if (waypoint.WillSeekSpecificCarCoupling)
            {
                List<string> carEndLabels = ["Auto (nearest)", "Opposite (far end)", "Front end (F)", "Rear end (R)"];
                var carEndField = builder.AddField("Car end", builder.AddDropdown(carEndLabels, (int)waypoint.SpecificCarEnd, idx =>
                {
                    waypoint.SpecificCarEnd = (ManagedWaypoint.CoupleCarEndPreference)idx;
                    onWaypointChange(waypoint);
                }));
                AddLabelOnlyTooltip(carEndField, "Target car end to couple to", "Choose which end of the target car to couple onto: Auto picks the nearest open end, Opposite picks the farther open end, or force the car's F or R end.");
            }

            List<string> trainEndLabels = ["Auto (nearest)", "Front of train", "Rear of train"];
            var trainEndField = builder.AddField("Train end", builder.AddDropdown(trainEndLabels, (int)waypoint.CoupleBackTrainEnd, idx =>
            {
                waypoint.CoupleBackTrainEnd = (ManagedWaypoint.ReconnectTrainEnd)idx;
                onWaypointChange(waypoint);
            }));
            AddLabelOnlyTooltip(trainEndField, "Train end to couple with", "Choose which end of this train couples onto the target car: Auto picks the shortest zero-reversal route, or force Front or Rear of the locomotive/consist.");
        }

        private void BuildRunAroundSection(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            List<string> sideLabels = ["Off", "Auto (either side)", "Cars in front", "Cars behind"];
            var field = builder.AddField("Run around", builder.AddDropdown(sideLabels, (int)waypoint.RunAroundMode, val =>
            {
                waypoint.RunAroundMode = (ManagedWaypoint.RunAroundSide)val;
                onWaypointChange(waypoint);
            }).Width(200f));
            AddLabelOnlyTooltip(field, "Run around cars", "Pre-checks for a bypass siding or loop with switch clearance before cutting; cuts the cars, runs the engine around, and couples to the far end.");
        }

        private void BuildTurntableOrderSection(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            TurntableSite site = TurntableService.Find(waypoint.TurntableId);
            if (site == null)
            {
                builder.AddField("Turntable", builder.AddLabel("<color=#e0a040>Turntable not found on this map</color>"));
                return;
            }

            builder.AddField("Turntable", builder.AddLabel(site.Name));

            List<string> exitLabels = ["Turn around (180°)"];
            List<int?> exitIndices = [null];
            HashSet<Car> own = waypoint.Locomotive != null ? [.. waypoint.Locomotive.EnumerateCoupled()] : [];
            foreach (TurntablePitTrack track in site.Tracks)
            {
                string occ = track.Stall && TurntableService.IsOccupied(track, own) ? " [Occupied]" : "";
                exitLabels.Add($"{track.Label}{occ}");
                exitIndices.Add(track.Index);
            }

            int chosenIdx = exitIndices.FindIndex(e => e == waypoint.TurntableExitIndex);
            if (chosenIdx < 0) chosenIdx = 0;

            builder.AddField("Action", builder.AddDropdown(exitLabels, chosenIdx, idx =>
            {
                waypoint.TurntableExitIndex = exitIndices[idx];
                if (!waypoint.TurntableExitIndex.HasValue)
                    waypoint.TurntableTenderFirst = false;
                onWaypointChange(waypoint);
            }).Width(210f));

            if (waypoint.TurntableExitIndex.HasValue)
            {
                List<string> facingLabels = ["Front first", TurntableService.BackFirstLabel(waypoint.Locomotive)];
                builder.AddField("Exit facing", builder.AddDropdown(facingLabels, waypoint.TurntableTenderFirst ? 1 : 0, idx =>
                {
                    waypoint.TurntableTenderFirst = idx == 1;
                    onWaypointChange(waypoint);
                }).Width(160f));
            }
        }

        private UIPanelBuilder BuildCouplingSearchField(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            var searchForCarField = builder.AddField("Search for car", builder.HStack(field =>
            {
                field.AddInputField(waypoint.CouplingSearchText ?? "", (string value) =>
                {
                    waypoint.CouplingSearchText = value;
                    Car foundCar = waypoint.CouplingSearchResultCar;
                    if (foundCar != null)
                    {
                        waypoint.CouplingSearchText = foundCar.Ident.ToString();
                    }
                    onWaypointChange(waypoint);
                }, "Enter car id").FlexibleWidth();

                field.Spacer();

                field.AddButton("Clear", () =>
                {
                    waypoint.CouplingSearchText = "";
                    waypoint.CouplingSearchResultCarId = "";
                    onWaypointChange(waypoint);
                });
            }));

            builder.Spacer(8f);

            var buttonsField = builder.AddField("", builder.HStack(field =>
            {
                field.AddButton("Select by click", () =>
                {
                    WaypointCarPicker.Shared.StartPickingCar(waypoint, onWaypointChange);
                });
                field.AddButton("Jump to", () =>
                {
                    if (waypoint.CouplingSearchResultCar != null)
                    {
                        CameraSelector.shared.JumpToPoint(waypoint.CouplingSearchResultCar.OpsLocation.GetPosition(), waypoint.CouplingSearchResultCar.OpsLocation.GetRotation(), CameraSelector.CameraIdentifier.Strategy);
                    }
                }).Disable(waypoint.CouplingSearchResultCar == null);
            }));

            builder.Spacer(8f);

            string searchResult = "Search or select a car";
            if (waypoint.CouplingSearchResultCar != null)
            {
                searchResult = $"Found {waypoint.CouplingSearchResultCar.Ident}";
            }
            else if (!string.IsNullOrEmpty(waypoint.CouplingSearchText))
            {
                searchResult = $"Cannot find \"{waypoint.CouplingSearchText}\"";
            }
            var labelField = builder.AddField("Search result", builder.AddLabel(searchResult));

            return builder;
        }

        private UIPanelBuilder BuildRefuelField(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            builder.HStack(row =>
            {
                row.AddField($"Refuel {RefuelService.GetLabelForLoadId(waypoint.RefuelLoadId)}", row.AddToggle(() => waypoint.WillRefuel, delegate (bool value)
                {
                    waypoint.WillRefuel = value;
                    onWaypointChange(waypoint);
                }));
                row.AddField($"Refuel All Locomotives", row.AddToggle(() => waypoint.EnableMultipleRefueling, val =>
                {
                    waypoint.EnableMultipleRefueling = val;
                    onWaypointChange(waypoint);
                }));
            });


            if (waypoint.WillRefuel)
            {
                int[] thresholds = [100, 75, 50, 25];
                List<string> thresholdLabels = ["Always", "Below 75%", "Below 50%", "Below 25%"];
                int selectedThresholdIdx = Array.IndexOf(thresholds, waypoint.RefuelBelowPercent);
                if (selectedThresholdIdx < 0) selectedThresholdIdx = 0;

                var thresholdField = builder.AddField("Only refuel when", builder.AddDropdown(thresholdLabels, selectedThresholdIdx, idx =>
                {
                    waypoint.RefuelBelowPercent = thresholds[idx];
                    onWaypointChange(waypoint);
                }).Width(160f));
                AddLabelOnlyTooltip(thresholdField, "Refuel threshold", "On repeating loops, skips refueling if fuel is already at or above this level.");

                var refuelSpeedLimitField = builder.AddField($"Refuel speed limit", builder.HStack((UIPanelBuilder field) =>
                {
                    field.AddLabel($"{waypoint.RefuelingSpeedLimit} mph")
                            .TextWrap(TextOverflowModes.Overflow, TextWrappingModes.NoWrap)
                            .Width(100f);
                    field.AddButtonCompact("-", delegate
                    {
                        int result = Mathf.Max(waypoint.RefuelingSpeedLimit - GetOffsetAmount(), 1);
                        waypoint.RefuelingSpeedLimit = result;
                        onWaypointChange(waypoint);
                    }).Disable(waypoint.RefuelingSpeedLimit <= 1).Width(24f);
                    field.AddButtonCompact("+", delegate
                    {
                        waypoint.RefuelingSpeedLimit += GetOffsetAmount();
                        onWaypointChange(waypoint);
                    }).Width(24f).Disable(waypoint.RefuelingSpeedLimit >= 45);
                }));

                AddLabelOnlyTooltip(refuelSpeedLimitField, "Refuel speed limit", "The engineer will temporarily be restricted to this speed limit while repositioning the locomotive to refuel." +
                    "\n\nThe default 5 mph is generally okay, but some locomotives tend to overshoot the repositioning waypoint when coupled to multiple cars. " +
                    "The lower the speed, the more likely the engineer will accurately align the locomotive when refuel.");
            }

            return builder;
        }

        private void AddConnectAirAndReleaseBrakeToggles(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            builder.AddField("Connect air", builder.AddToggle(() => waypoint.ConnectAirOnCouple, delegate (bool value)
            {
                waypoint.ConnectAirOnCouple = value;
                onWaypointChange(waypoint);
            }));

            builder.AddField("Release handbrakes", builder.AddToggle(() => waypoint.ReleaseHandbrakesOnCouple, delegate (bool value)
            {
                waypoint.ReleaseHandbrakesOnCouple = value;
                onWaypointChange(waypoint);
            }));
        }

        private void AddBleedAirAndSetBrakeToggles(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            builder.AddField("Bleed cylinders", builder.AddToggle(() => waypoint.BleedAirOnUncouple, delegate (bool value)
            {
                waypoint.BleedAirOnUncouple = value;
                onWaypointChange(waypoint);
            }));
            builder.AddField("Apply handbrakes", builder.AddToggle(() => waypoint.ApplyHandbrakesOnUncouple, delegate (bool value)
            {
                waypoint.ApplyHandbrakesOnUncouple = value;
                onWaypointChange(waypoint);
            }));
        }

        private void AddLeaveAirBottledToggle(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            builder.AddField("Leave air bottled", builder.AddToggle(() => waypoint.BottleAirOnUncouple, delegate (bool value)
            {
                waypoint.BottleAirOnUncouple = value;
                onWaypointChange(waypoint);
            }));
        }

        private void AddCarCutButtons(ManagedWaypoint waypoint, UIPanelBuilder field, Action<ManagedWaypoint> onWaypointChange, string prefix = null)
        {
            field.AddLabel($"{prefix}{waypoint.NumberOfCarsToCut}")
                            .TextWrap(TextOverflowModes.Overflow, TextWrappingModes.NoWrap)
                            .Width(string.IsNullOrEmpty(prefix) ? 36f : 54f);
            field.AddButtonCompact("-", delegate
            {
                int result = Mathf.Max(waypoint.NumberOfCarsToCut - GetOffsetAmount(), 0);
                waypoint.NumberOfCarsToCut = result;
                onWaypointChange(waypoint);
            }).Disable(waypoint.NumberOfCarsToCut <= 0).Width(24f);
            field.AddButtonCompact("+", delegate
            {
                waypoint.NumberOfCarsToCut += GetOffsetAmount();
                onWaypointChange(waypoint);
            }).Width(24f);
            if (!waypoint.WillPostCoupleCutPickup)
            {
                if (waypoint.WillUncoupleKeepCount)
                {
                    field.AddButtonCompact("Cut", () =>
                    {
                        waypoint.UncouplingMode = ManagedWaypoint.UncoupleMode.ByCount;
                        onWaypointChange(waypoint);
                    }).Width(34f).Tooltip("Switch to Cut X", "Switch from keeping X cars to cutting X cars from that end.");
                }
                else
                {
                    field.AddButtonCompact("Keep", () =>
                    {
                        waypoint.UncouplingMode = ManagedWaypoint.UncoupleMode.KeepCount;
                        if (waypoint.NumberOfCarsToCut <= 0)
                            waypoint.NumberOfCarsToCut = 1;
                        onWaypointChange(waypoint);
                    }).Width(40f).Tooltip("Switch to Keep X", "Keep this many cars with the locomotive and cut the rest from that end.");
                }
            }
            field.AddButtonCompact("All", () =>
            {
                if (waypoint.WillPostCoupleCutPickup)
                {
                    waypoint.PostCouplingCutMode = ManagedWaypoint.PostCoupleCutType.Dropoff;
                }
                waypoint.UncouplingMode = ManagedWaypoint.UncoupleMode.AllExceptLocomotives;
                onWaypointChange(waypoint);
            }).Width(30f);
            if (!waypoint.WillPostCoupleCutPickup && !waypoint.WillPostCoupleCutDropoff)
            {
                field.AddButtonCompact("Front", () =>
                {
                    waypoint.UncouplingMode = ManagedWaypoint.UncoupleMode.AllFrontCars;
                    onWaypointChange(waypoint);
                }).Width(42f);
                field.AddButtonCompact("Rear", () =>
                {
                    waypoint.UncouplingMode = ManagedWaypoint.UncoupleMode.AllRearCars;
                    onWaypointChange(waypoint);
                }).Width(38f);
            }
        }

        private int GetOffsetAmount()
        {
            int offsetAmount = 1;
            if (GameInput.IsShiftDown) offsetAmount = 5;
            if (GameInput.IsControlDown) offsetAmount = 10;
            return offsetAmount;
        }

        private string FormatLiveWaitingLabel(ManagedWaypoint waypoint, string locoId, string wpId)
        {
            try
            {
                if (waypoint.WaitMode == ManagedWaypoint.WaitType.CarsNotSpotted)
                    return "cars are not spotted";
                if (waypoint.WaitMode == ManagedWaypoint.WaitType.CarsLoaded)
                    return $"loaded ({MowAndLoadService.FormatLoadProgress(waypoint.Locomotive, false)})";
                if (waypoint.WaitMode == ManagedWaypoint.WaitType.CarsUnloaded)
                    return $"unloaded ({MowAndLoadService.FormatLoadProgress(waypoint.Locomotive, true)})";
                if (waypoint.WaitMode == ManagedWaypoint.WaitType.CarsRepaired)
                    return $"repaired ({MowAndLoadService.FormatRepairProgress(waypoint.Locomotive)})";
                if (waypoint.WaitMode == ManagedWaypoint.WaitType.MowWorkDone)
                {
                    var eval = MowAndLoadService.EvaluateWorkCars(waypoint.Locomotive);
                    return $"MoW ({eval.StatusText})";
                }
                if (waypoint.WaitMode == ManagedWaypoint.WaitType.BrakePipeCharged)
                {
                    float psi = _carService?.GetMinimumBrakePipePsi(waypoint.Locomotive) ?? 0f;
                    return $"brake pipe {psi:0} / {waypoint.WaitBrakePipePsi} psi";
                }
                if (waypoint.WaitMode == ManagedWaypoint.WaitType.MinCarCount)
                {
                    int have = SmartSwitchingService.CountFreightAndPassengerCars(waypoint.Locomotive);
                    return $"train has {have} / {Math.Max(1, waypoint.WaitMinCarCount)} cars";
                }
                if (waypoint.WaitMode == ManagedWaypoint.WaitType.CoachesFull)
                {
                    var (riders, seats) = PassengerService.GetSeats(waypoint.Locomotive);
                    string byStr = !string.IsNullOrEmpty(waypoint.WaitCoachesOrLeaveAtTime) ? $" (or {waypoint.WaitCoachesOrLeaveAtTime})" : "";
                    return $"coaches full ({riders}/{seats} seats){byStr}";
                }
                if (waypoint.WaitMode == ManagedWaypoint.WaitType.LocoFinishesOrClears)
                {
                    string status = GetLiveWaypointStatusLabel(locoId, wpId, waypoint.StatusLabel);
                    return !string.IsNullOrEmpty(status) ? status : "locomotive sync";
                }
                if (waypoint.WaitMode == ManagedWaypoint.WaitType.TrainPass)
                {
                    string status = GetLiveWaypointStatusLabel(locoId, wpId, waypoint.StatusLabel);
                    if (status.StartsWith("Waiting for ", StringComparison.OrdinalIgnoreCase))
                        status = status.Substring("Waiting for ".Length);
                    return !string.IsNullOrEmpty(status) ? status : "approaching/overtaking train passes";
                }
                if (waypoint.WaitMode == ManagedWaypoint.WaitType.ConductorTrainPass)
                {
                    string targetName = "any Conductor train";
                    if (!string.IsNullOrEmpty(waypoint.WaitForConductorLocoId) && TrainController.Shared.TryGetCarForId(waypoint.WaitForConductorLocoId, out Car tc))
                        targetName = tc.Ident.ToString();
                    return $"{targetName} passes";
                }
                return $"{new GameDateTime(waypoint.WaitUntilGameTotalSeconds)}";
            }
            catch
            {
                return waypoint.StatusLabel ?? "waiting";
            }
        }

        private void BuildWaitingSection(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            if (waypoint.CurrentlyWaiting)
            {
                string locoId = waypoint.LocomotiveId;
                string wpId = waypoint.Id;
                builder.AddField("Waiting until", builder.HStack((UIPanelBuilder field) =>
                {
                    field.AddLabel(() => FormatLiveWaitingLabel(waypoint, locoId, wpId), UIPanelBuilder.Frequency.Periodic);
                    field.Spacer();
                    field.AddButtonCompact("Skip wait", delegate
                    {
                        waypoint.SkipCurrentWait();
                        onWaypointChange(waypoint);
                    });
                    field.Spacer(8f);
                }));
                return;
            }
            if (!waypoint.WillWait)
            {
                builder.AddField("Then wait", builder.AddToggle(() => waypoint.WillWait, (bool _) =>
                {
                    waypoint.WillWait = true;
                    onWaypointChange(waypoint);
                }));
                return;
            }
            builder.AddField("Then wait", builder.HStack((UIPanelBuilder builder) =>
            {
                int serveHour = Game.State.StateManager.Shared?.Storage?.InterchangeServeHour ?? 6;
                List<(string Label, ManagedWaypoint.WaitType? Mode)> waitEntries = [
                    ("Remove wait", null),
                    ("For a duration of time", ManagedWaypoint.WaitType.Duration),
                    ("Until a specific time", ManagedWaypoint.WaitType.SpecificTime),
                    ($"Until morning ({serveHour:00}:00)", ManagedWaypoint.WaitType.UntilMorning),
                    ("Until tomorrow (00:00)", ManagedWaypoint.WaitType.UntilTomorrow),
                    ("Until cars are not spotted", ManagedWaypoint.WaitType.CarsNotSpotted),
                    ("Until loaded (freight / MoW)", ManagedWaypoint.WaitType.CarsLoaded),
                    ("Until unloaded (freight / MoW)", ManagedWaypoint.WaitType.CarsUnloaded),
                    ("Until repaired", ManagedWaypoint.WaitType.CarsRepaired),
                    ("Until MoW work done", ManagedWaypoint.WaitType.MowWorkDone),
                    ("Until brake pipe charged", ManagedWaypoint.WaitType.BrakePipeCharged),
                    ("Until train has N cars", ManagedWaypoint.WaitType.MinCarCount),
                    ("Until coaches are full", ManagedWaypoint.WaitType.CoachesFull),
                    ("Until train passes (meet / overtake)", ManagedWaypoint.WaitType.TrainPass),
                    ("Until another loco finishes / clears", ManagedWaypoint.WaitType.LocoFinishesOrClears),
                ];
                if (ConductorBridge.IsConductorLoaded)
                {
                    waitEntries.Add(("Until Conductor train passes", ManagedWaypoint.WaitType.ConductorTrainPass));
                }

                List<string> waitOptions = waitEntries.Select(e => e.Label).ToList();
                int selectedIndex = waitEntries.FindIndex(e => e.Mode == waypoint.WaitMode);
                if (selectedIndex < 0) selectedIndex = 1;

                builder.AddDropdown(waitOptions, selectedIndex, (int value) =>
                {
                    if (value < 0 || value >= waitEntries.Count) return;
                    var chosen = waitEntries[value].Mode;
                    if (!chosen.HasValue)
                    {
                        waypoint.WillWait = false;
                    }
                    else
                    {
                        waypoint.WaitMode = chosen.Value;
                        if (chosen.Value == ManagedWaypoint.WaitType.BrakePipeCharged && waypoint.WaitBrakePipePsi < 45)
                        {
                            waypoint.WaitBrakePipePsi = ModLocator.Settings.DefaultTargetBrakePipePsi;
                        }
                    }
                    onWaypointChange(waypoint);
                }).Width(250f);
            }));

            builder.Spacer(8f);

            if (waypoint.WaitMode == ManagedWaypoint.WaitType.MowWorkDone)
            {
                var mowContField = builder.AddField("If out of materials", builder.HStack(row =>
                {
                    row.AddToggle(() => waypoint.MowContinueIfOutOfMaterials, val =>
                    {
                        waypoint.MowContinueIfOutOfMaterials = val;
                        onWaypointChange(waypoint);
                    });
                    row.Spacer(6f);
                    row.AddLabel("Continue queue (e.g. return to reload)");
                }));
                AddLabelOnlyTooltip(mowContField, "MoW out of materials", "When checked, finishes waiting and moves on to the next waypoint if MoW supplies run out. When unchecked, pauses with an error.");
            }

            if (waypoint.WaitMode == ManagedWaypoint.WaitType.CarsLoaded || waypoint.WaitMode == ManagedWaypoint.WaitType.CarsUnloaded)
            {
                int stallHrs = ModLocator.Settings?.LoadWaitStallTimeoutHours ?? 0;
                string stallText = stallHrs <= 0
                    ? "waits indefinitely until finished"
                    : $"pauses if stalled for {stallHrs} game hrs";
                int noWbMin = ModLocator.Settings?.NoWaybillGraceMinutes ?? 30;
                string noWbText = noWbMin <= 0
                    ? "no-waybill grace off"
                    : $"MoW/no-waybill grace {noWbMin} min";
                builder.AddLabel($"<size=82%><color=#9a9a9a>Waits until all cars are loaded/unloaded ({stallText}; {noWbText}). Adjustable in WQP Settings.</color></size>");
            }

            if (waypoint.WaitMode == ManagedWaypoint.WaitType.BrakePipeCharged)
            {
                builder.AddField("Target pressure", builder.HStack(field =>
                {
                    field.AddLabel($"{waypoint.WaitBrakePipePsi} psi").Width(80f);
                    field.AddButtonCompact("-", () =>
                    {
                        waypoint.WaitBrakePipePsi = Mathf.Max(45, waypoint.WaitBrakePipePsi - 5);
                        onWaypointChange(waypoint);
                    }).Disable(waypoint.WaitBrakePipePsi <= 45).Width(24f);
                    field.AddButtonCompact("+", () =>
                    {
                        waypoint.WaitBrakePipePsi = Mathf.Min(85, waypoint.WaitBrakePipePsi + 5);
                        onWaypointChange(waypoint);
                    }).Disable(waypoint.WaitBrakePipePsi >= 85).Width(24f);
                }));
            }

            if (waypoint.WaitMode == ManagedWaypoint.WaitType.MinCarCount)
            {
                int currentCars = SmartSwitchingService.CountFreightAndPassengerCars(waypoint.Locomotive);
                var minCarsField = builder.AddField("Target cars", builder.HStack(field =>
                {
                    field.AddLabel($"{Math.Max(1, waypoint.WaitMinCarCount)} car{(waypoint.WaitMinCarCount == 1 ? "" : "s")} (now {currentCars})").Width(140f);
                    field.AddButtonCompact("-", () =>
                    {
                        waypoint.WaitMinCarCount = Mathf.Max(1, waypoint.WaitMinCarCount - GetOffsetAmount());
                        onWaypointChange(waypoint);
                    }).Disable(waypoint.WaitMinCarCount <= 1).Width(24f);
                    field.AddButtonCompact("+", () =>
                    {
                        waypoint.WaitMinCarCount = Mathf.Min(60, waypoint.WaitMinCarCount + GetOffsetAmount());
                        onWaypointChange(waypoint);
                    }).Disable(waypoint.WaitMinCarCount >= 60).Width(24f);
                }));
                AddLabelOnlyTooltip(minCarsField, "Wait until train has N cars", "Holds the train here while other locomotives add cars until at least this many freight/passenger cars are coupled.");
            }

            if (waypoint.WaitMode == ManagedWaypoint.WaitType.CoachesFull)
            {
                var (riders, seats) = PassengerService.GetSeats(waypoint.Locomotive);
                string leaveVal = waypoint.WaitCoachesOrLeaveAtTime ?? "";
                var coachesField = builder.AddField("Or leave at (HH:MM)", builder.HStack(row =>
                {
                    row.AddInputField(leaveVal, v =>
                    {
                        string trimmed = (v ?? "").Trim();
                        if (string.IsNullOrEmpty(trimmed) || TimetableReader.TryParseTime(trimmed, out _))
                        {
                            waypoint.WaitCoachesOrLeaveAtTime = trimmed;
                            onWaypointChange(waypoint);
                        }
                        else
                        {
                            Toast.Present("Leave time must be HH:MM (24-hour), e.g. 08:30.");
                        }
                    }, "Optional, e.g. 08:30", 5).Width(130f);
                    row.Spacer(6f);
                    row.AddButtonCompact("Clear", () =>
                    {
                        waypoint.WaitCoachesOrLeaveAtTime = "";
                        onWaypointChange(waypoint);
                    });
                }));
                AddLabelOnlyTooltip(coachesField, "Wait until coaches are full", "Waits until all coach seats fill, nobody boards for 1 game hour, or the optional leave-by clock time is reached.");
                builder.AddLabel($"<size=82%><color=#9a9a9a>Currently {riders}/{seats} seats filled. Also departs if nobody boards for 1 game hour.</color></size>");
            }

            if (waypoint.WaitMode == ManagedWaypoint.WaitType.LocoFinishesOrClears)
            {
                List<string> labels = ["Select a locomotive..."];
                List<string> ids = [""];
                if (TrainController.Shared != null)
                {
                    HashSet<Car> ownConsist = waypoint.Locomotive != null ? [.. waypoint.Locomotive.EnumerateCoupled()] : [];
                    var otherLocos = TrainController.Shared.Cars
                        .OfType<BaseLocomotive>()
                        .Where(l => l != null && !l.IsInBardo && !ownConsist.Contains(l))
                        .OrderBy(l => l.Ident.ToString(), StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    foreach (var l in otherLocos)
                    {
                        labels.Add(l.DisplayName);
                        ids.Add(l.id);
                    }
                }
                int idx = Math.Max(0, ids.IndexOf(waypoint.WaitForSyncLocoId ?? ""));
                builder.AddField("Locomotive", builder.AddDropdown(labels, idx, chosen =>
                {
                    waypoint.WaitForSyncLocoId = ids[chosen];
                    onWaypointChange(waypoint);
                }));
                builder.AddField("Condition", builder.AddDropdown(["Finishes its queue", "Clears this area (250 m)"], waypoint.WaitForSyncClearArea ? 1 : 0, chosen =>
                {
                    waypoint.WaitForSyncClearArea = chosen == 1;
                    onWaypointChange(waypoint);
                }));
            }

            if (waypoint.WaitMode == ManagedWaypoint.WaitType.TrainPass)
            {
                List<string> labels = ["Any approaching / overtaking train"];
                List<string> ids = [""];
                if (TrainController.Shared != null)
                {
                    HashSet<Car> ownConsist = waypoint.Locomotive != null ? [.. waypoint.Locomotive.EnumerateCoupled()] : [];
                    var otherLocos = TrainController.Shared.Cars
                        .OfType<BaseLocomotive>()
                        .Where(l => l != null && !l.IsInBardo && !ownConsist.Contains(l))
                        .OrderBy(l => l.Ident.ToString(), StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    foreach (var l in otherLocos)
                    {
                        string movingTag = Mathf.Abs(l.velocity) > 0.5f ? " (moving)" : "";
                        labels.Add($"{l.DisplayName}{movingTag}");
                        ids.Add(l.id);
                    }
                }
                int idx = Math.Max(0, ids.IndexOf(waypoint.WaitForTrainLocoId ?? ""));
                var trainPassField = builder.AddField("Train", builder.AddDropdown(labels, idx, chosen =>
                {
                    waypoint.WaitForTrainLocoId = ids[chosen];
                    onWaypointChange(waypoint);
                }));
                AddLabelOnlyTooltip(trainPassField, "Wait for train to pass", "Waits until the selected train (or any approaching/overtaking moving train) passes alongside and its entire consist clears by at least 120 m.");
            }

            if (waypoint.WaitMode == ManagedWaypoint.WaitType.ConductorTrainPass && ConductorBridge.IsConductorLoaded)
            {
                var conducted = ConductorBridge.GetAllConductedLocomotives();
                List<string> labels = ["Any Conductor train"];
                List<string> ids = [""];
                foreach (var cl in conducted)
                {
                    labels.Add(cl.DisplayName);
                    ids.Add(cl.id);
                }
                int idx = Math.Max(0, ids.IndexOf(waypoint.WaitForConductorLocoId ?? ""));
                builder.AddField("Conductor train", builder.AddDropdown(labels, idx, chosen =>
                {
                    waypoint.WaitForConductorLocoId = ids[chosen];
                    onWaypointChange(waypoint);
                }));
            }

            if (waypoint.WaitMode == ManagedWaypoint.WaitType.Duration)
            {
                var waitForDurationField = builder.AddField("Wait for", builder.HStack((UIPanelBuilder builder) =>
                {
                    builder.VStack((UIPanelBuilder builder) =>
                    {
                        builder.HStack((UIPanelBuilder field) =>
                        {
                            field.AddInputField(waypoint.WaitUntilTimeString, (string value) =>
                            {
                                if (TryParseDurationInput(value, out int minutes))
                                {
                                    ModLocator.Loader.Log($"Parsed duration as {minutes}");
                                    waypoint.WaitUntilTimeString = value;
                                    waypoint.WaitForDurationMinutes = minutes;
                                    onWaypointChange(waypoint);
                                }
                                else
                                {
                                    ModLocator.Loader.LogError($"Error parsing duration: \"{value}\"");
                                    Toast.Present("Duration must be in HH:MM, HH MM, or MM format");
                                }
                            }, placeholder: "HH:MM").Width(80f);
                            string durationLabel = BuildDurationString(waypoint.WaitForDurationMinutes);
                            field.AddLabel(durationLabel).FlexibleWidth();
                            field.AddButtonCompact("Reset", () =>
                            {
                                waypoint.WaitForDurationMinutes = 0;
                                waypoint.WaitUntilTimeString = BuildDurationString(waypoint.WaitForDurationMinutes);
                                onWaypointChange(waypoint);
                            }).Width(70f);
                        });
                        builder.Spacer(8f);
                        builder.HStack((UIPanelBuilder field) =>
                        {
                            field.AddButtonCompact("+5m", delegate
                            {
                                waypoint.WaitForDurationMinutes += 5;
                                waypoint.WaitUntilTimeString = BuildDurationString(waypoint.WaitForDurationMinutes);
                                onWaypointChange(waypoint);
                            }).Width(50f);
                            field.AddButtonCompact("+15m", () =>
                            {
                                waypoint.WaitForDurationMinutes += 15;
                                waypoint.WaitUntilTimeString = BuildDurationString(waypoint.WaitForDurationMinutes);
                                onWaypointChange(waypoint);
                            }).Width(60f);
                            field.AddButtonCompact("+30m", () =>
                            {
                                waypoint.WaitForDurationMinutes += 30;
                                waypoint.WaitUntilTimeString = BuildDurationString(waypoint.WaitForDurationMinutes);
                                onWaypointChange(waypoint);
                            }).Width(60f);
                        });
                    });
                }));

                AddLabelOnlyTooltip(waitForDurationField, "Wait for duration", "Upon arriving at this waypoint, the engineer will begin waiting for this amount of time before proceeding to the next waypoint.");
            }

            if (waypoint.WaitMode == ManagedWaypoint.WaitType.SpecificTime)
            {
                var waitUntilTimeField = builder.AddField("Wait until", builder.HStack((UIPanelBuilder field) =>
                {
                    field.AddInputField(waypoint.WaitUntilTimeString, (string value) =>
                    {
                        if (TimetableReader.TryParseTime(value, out TimetableTime time))
                        {
                            ModLocator.Loader.Log($"Parsed minutes as {time.Minutes}");
                            waypoint.WaitUntilTimeString = value;
                            onWaypointChange(waypoint);
                        }
                        else
                        {
                            ModLocator.Loader.LogError($"Error parsing time: \"{value}\"");
                            Toast.Present("Time must be in HH:MM 24-hour format.");
                        }
                    }, placeholder: "HH:MM", 5).Width(80f);

                    field.AddDropdown(["Today", "Tomorrow"], waypoint.WaitUntilDay == ManagedWaypoint.TodayOrTomorrow.Today ? 0 : 1, (int value) =>
                    {
                        waypoint.WaitUntilDay = (ManagedWaypoint.TodayOrTomorrow)value;
                        onWaypointChange(waypoint);
                    }).Width(116f);
                }));

                AddLabelOnlyTooltip(waitUntilTimeField, "Wait until", "The engineer will not proceed to the next waypoint until the specified time has passed.\n\nIf the train arrives at the waypoint past this time already, the engineer will still come to a complete stop before proceeding to the next waypoint.");
            }
        }

        private bool TryParseDurationInput(string input, out int outputMinutes)
        {
            input = Regex.Replace(input, @"[^\d\s:]", "").Trim();

            int hours = 0;
            int minutes = 0;

            if (int.TryParse(input, out int totalMinutes))
            {
                outputMinutes = totalMinutes;
                return true;
            }
            else
            {
                Regex regex = new Regex(@"(\d+)(?:[:\s])(\d+)");
                Match match = regex.Match(input);

                if (!match.Success)
                {
                    outputMinutes = -1;
                    return false;
                }
                else
                {
                    if (match.Groups[1].Success)
                    {
                        hours = int.Parse(match.Groups[1].Value);
                    }
                    if (match.Groups[2].Success)
                    {
                        minutes = int.Parse(match.Groups[2].Value);
                    }
                    outputMinutes = hours * 60 + minutes;
                    return true;
                }
            }
        }

        private string BuildDurationString(int waitForMinutes)
        {
            int hours = waitForMinutes / 60;
            int minutes = waitForMinutes % 60;

            if (hours > 0)
            {
                return $"{hours}h {minutes}m";
            }
            return $"{minutes}m";
        }

        private void JumpCameraToWaypoint(ManagedWaypoint waypoint)
        {
            CameraSelector.shared.JumpToPoint(waypoint.Location.GetPosition(), waypoint.Location.GetRotation(), CameraSelector.CameraIdentifier.Strategy);
        }

        private static string DropdownLabelForTimetableTrain(Timetable.Train train)
        {
            MethodInfo dropdownMI = AccessTools.Method(typeof(CrewsPanelBuilder), "DropdownLabelForTimetableTrain", [typeof(Timetable.Train)]);
            string value = (string)dropdownMI.Invoke(_crewsPanelBuilder, [train]);
            return value;
        }

        private static (List<string> labels, List<string> values, int selected) BuildTimetableSymbolChoices(string current)
        {
            // 0 = "No change" → do nothing
            List<string> labels = ["No change", "Remove train symbol"];
            List<string> values = [null, WaypointResolver.RemoveTrainSymbolString];

            try
            {
                var timetable = TimetableController.Shared?.Current; // active timetable
                if (timetable?.Trains != null && timetable.Trains.Count > 0)
                {
                    // Sort by SortName; store actual symbol in values = Train.Name
                    var sortedTrains = timetable.Trains
                        .Values
                        .Where(t => !string.IsNullOrEmpty(t.Name))
                        .OrderBy(t => t.SortName)
                        .ToList();

                    foreach (var t in sortedTrains)
                    {
                        labels.Add(ModLocator.Settings.ShowTimeInTrainSymbolDropdown ? DropdownLabelForTimetableTrain(t) : t.DisplayStringLong);
                        values.Add(t.Name);   // value = symbol
                    }

                    //Loader.LogDebug($"[TimetableSymbolDropdown] Loaded {sortedTrains.Count} symbols from TimetableController.Current.");
                }
                else
                {
                    ModLocator.Loader.LogDebug("[TimetableSymbolDropdown] TimetableController.Current is null or has no trains.");
                }
            }
            catch (Exception ex)
            {
                ModLocator.Loader.LogError($"[TimetableSymbolDropdown] Error building choices: {ex}");
            }

            // Selected index: default to "No change" (0); if current is set, select it if present
            int selected = 0;
            if (!string.IsNullOrEmpty(current))
            {
                int idx = values.IndexOf(current);
                if (idx >= 0) selected = idx;
            }
            return (labels, values, selected);
        }

        private List<DropdownOption> BuildTrackDestinationMatchDropdown(ManagedWaypoint waypoint)
        {
            ModLocator.Loader.LogDebug($"Building track destination options for {waypoint.Id}");
            List<DropdownOption> options = [new DropdownOption("Select a destination", ""), new DropdownOption(WaypointResolver.NoDestinationString, WaypointResolver.NoDestinationString)];

            var opsCarPositions = OpsController.Shared.AllIndustryComponents.Select(c => new OpsCarPosition(c.DisplayName, c.Identifier, c.trackSpans));

            string filter = waypoint.DestinationSearchText?.Trim().ToLower() ?? "";

            foreach (var item in opsCarPositions)
            {
                if (item.Identifier.ToLower().EndsWith(".formula"))
                {
                    continue;
                }

                if (item.Identifier.ToLower().Contains(filter) || item.DisplayName.ToLower().Contains(filter))
                {
                    options.Add(new DropdownOption(item.DisplayName, item.Identifier));
                }
            }

            options = options.GroupBy(x => x.Label).Select(x => x.First()).ToList();

            _opsDestinationOptionsByWaypointId[waypoint.Id] = options;

            return options;
        }

        private List<DropdownOption> BuildIndustryDestinationMatchDropdown(ManagedWaypoint waypoint)
        {
            ModLocator.Loader.LogDebug($"Building industry destination options for {waypoint.Id}");
            List<DropdownOption> options = [new DropdownOption("Select a destination", ""), new DropdownOption(WaypointResolver.NoDestinationString, WaypointResolver.NoDestinationString)];

            string filter = waypoint.DestinationSearchText?.Trim().ToLower() ?? "";

            foreach (var industry in OpsController.Shared.AllIndustries)
            {
                if (industry.name.ToLower().Contains(filter) || industry.name.ToLower().Contains(filter))
                {
                    options.Add(new DropdownOption(industry.name, industry.identifier));
                }
            }

            options = options.GroupBy(x => x.Label).Select(x => x.First()).ToList();

            _opsDestinationOptionsByWaypointId[waypoint.Id] = options;

            return options;
        }

        private List<DropdownOption> BuildAreaDestinationMatchDropdown(ManagedWaypoint waypoint)
        {
            ModLocator.Loader.LogDebug($"Building area destination options for {waypoint.Id}");
            List<DropdownOption> options = [new DropdownOption("Select a destination", ""), new DropdownOption(WaypointResolver.NoDestinationString, WaypointResolver.NoDestinationString)];

            string filter = waypoint.DestinationSearchText?.Trim().ToLower() ?? "";

            foreach (var area in OpsController.Shared.Areas)
            {
                if (area.name.ToLower().Contains(filter) || area.name.ToLower().Contains(filter))
                {
                    options.Add(new DropdownOption(area.name, area.identifier));
                }
            }

            options = options.GroupBy(x => x.Label).Select(x => x.First()).ToList();

            _opsDestinationOptionsByWaypointId[waypoint.Id] = options;

            return options;
        }

        private void AddLabelOnlyTooltip(IConfigurableElement element, string title, string message)
        {
            element.RectTransform.Find("Label").GetComponent<TMP_Text>().rectTransform.Tooltip(title, message);
        }

        private bool IsWaypointExpanded(ManagedWaypoint waypoint, int index, bool isRouteWindow)
        {
            if (!ModLocator.Settings.CompactWaypointCards)
                return true;
            if (waypoint.Errors.Any())
                return true;
            if (_expandedWaypointIds.Contains(waypoint.Id))
                return true;
            if (_collapsedWaypointIds.Contains(waypoint.Id))
                return false;
            return index == 0 && !isRouteWindow;
        }

        private string BuildCompactSummaryLine(ManagedWaypoint waypoint, int index, bool isRouteWindow)
        {
            var badges = new List<string>();
            if (waypoint.ExecuteInPlace) badges.Add("<color=#60e0d0>[Here]</color>");
            if (waypoint.IsTurntableOrder) badges.Add("<color=#d4a4ff>[Turn]</color>");
            if (waypoint.IsStationOrder) badges.Add("<color=#7cc4ff>[Station]</color>");
            if (waypoint.HasAnyCouplingOrders) badges.Add("<color=#ffc060>[Couple]</color>");
            if (waypoint.HasAnyUncouplingOrders || waypoint.HasAnyPostCouplingCutOrders) badges.Add("<color=#ff8888>[Cut]</color>");
            if (waypoint.RunAroundMode != ManagedWaypoint.RunAroundSide.None) badges.Add("<color=#ffb070>[Run-Around]</color>");
            if (waypoint.WillRefuel) badges.Add("<color=#80d8ff>[Refuel]</color>");
            if (waypoint.MowAction != ManagedWaypoint.MowWorkCarAction.None) badges.Add("<color=#e6d060>[MoW]</color>");
            if (waypoint.WillWait) badges.Add("<color=#90e090>[Wait]</color>");

            var parts = new List<string>();
            if (badges.Count > 0)
                parts.Add(string.Join(" ", badges));
            if (index == 0 && !isRouteWindow && !string.IsNullOrEmpty(waypoint.StatusLabel))
                parts.Add(waypoint.StatusLabel);
            if (!waypoint.StopAtWaypoint && !waypoint.IsCoupling)
                parts.Add(waypoint.WillLimitPassingSpeed ? $"Pass ≤{waypoint.WaypointTargetSpeed} mph" : "Pass");
            if (waypoint.MoveTrainPastWaypoint)
                parts.Add("Clear past");
            if (waypoint.SmartDeadEndEntrance)
                parts.Add("Dead-end");
            if (waypoint.WillChangeMaxSpeed)
                parts.Add(waypoint.UseTrackSpeedLimitForMaxSpeed ? "Set Max mph" : $"Set {waypoint.MaxSpeedForChange} mph");
            if (waypoint.StartConductorOnComplete)
                parts.Add("Start Conductor");
            if (index == 0 && !isRouteWindow && waypoint.Locomotive != null && _routeAdvisorService != null)
            {
                var summary = _routeAdvisorService.GetRouteSummary(waypoint.Locomotive);
                if (summary.HasRoute)
                {
                    parts.Add($"{RouteAdvisorService.FormatDistance(summary.DistanceMeters)} (~{RouteAdvisorService.FormatEta(summary.EtaMinutes)})");
                    if (summary.Reversals > 0)
                        parts.Add($"<color=#e0a040>{summary.Reversals} rev</color>");
                }
            }
            return string.Join(" · ", parts);
        }

        private void BuildActiveQueuesSwitcher(UIPanelBuilder builder, BaseLocomotive selectedLocomotive)
        {
            var states = ModStateManager.Shared.LocoWaypointStates.Values
                .Where(s => s.Locomotive != null && (s.Waypoints.Count > 0 || s.ResumeConductorWhenDone))
                .OrderBy(s => s.Locomotive.Ident.ToString(), StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (states.Count == 0)
                return;

            // Show switcher whenever there are multiple active queues or the currently selected loco isn't in the active list
            bool selectedHasQueue = selectedLocomotive != null && states.Any(s => s.LocomotiveId == selectedLocomotive.id);
            if (states.Count == 1 && selectedHasQueue)
                return;

            List<string> labels = [];
            List<BaseLocomotive> locos = [];

            if (!selectedHasQueue)
            {
                labels.Add(selectedLocomotive != null ? $"{selectedLocomotive.Ident} (no queue)" : "Switch to active queue...");
                locos.Add(selectedLocomotive);
            }

            foreach (var st in states)
            {
                string tag = "";
                if (st.Waypoints.Any(w => w.Errors.Any())) tag = " [ERR]";
                else if (_stuckWatchdog != null && _stuckWatchdog.IsStuck(st.LocomotiveId)) tag = " [STUCK]";
                else if (st.IsPaused) tag = " [Paused]";
                else if (_conductorMeetService != null && _conductorMeetService.IsYielding(st.LocomotiveId)) tag = " [Yielding]";
                else if (st.RepeatQueue) tag = " [Repeat]";
                labels.Add($"{st.Locomotive.Ident} ({st.Waypoints.Count}){tag}");
                locos.Add(st.Locomotive);
            }

            int currentIdx = selectedHasQueue ? locos.FindIndex(l => l != null && l.id == selectedLocomotive.id) : 0;
            if (currentIdx < 0) currentIdx = 0;

            builder.AddField("Active queues", builder.AddDropdown(labels, currentIdx, idx =>
            {
                var chosen = locos[idx];
                if (chosen != null && chosen != TrainController.Shared.SelectedLocomotive)
                {
                    TrainController.Shared.SelectedCar = chosen;
                }
            }));
            builder.Spacer(8f);
        }

        private bool BuildConductorBanner(UIPanelBuilder builder, BaseLocomotive loco, LocoWaypointState state)
        {
            if (!ConductorBridge.IsConductorLoaded || loco == null)
                return false;

            if (ConductorBridge.IsActivelyConducted(loco))
            {
                string status = ConductorBridge.GetConductorStatus(loco);
                builder.AddLabel($"<color=#7cc4ff><b>Managed by Conductor</b></color> — {status}");
                builder.Spacer(6f);
                builder.HStack(row =>
                {
                    row.AddButtonCompact("Open Conductor", () => ConductorBridge.OpenConductorWindow(loco));
                    row.Spacer(6f);
                    row.AddButtonCompact("Pause & Queue Orders", () =>
                    {
                        if (ConductorBridge.PauseConductor(loco))
                        {
                            WaypointQueueController.Shared.SetResumeConductorWhenDone(loco.id, true);
                            RebuildWithScroll();
                        }
                    });
                    row.Spacer();
                    row.AddButtonCompact("?", () => ModLocator.Loader.KeybindingsWindow.Toggle())
                        .Width(26f).Height(28f)
                        .Tooltip("Key Bindings & Help", "View or change Waypoint Queue Plus hotkeys and shortcuts");
                });
                builder.Spacer(10f);
                return true;
            }

            if (ConductorBridge.IsConductorPaused(loco))
            {
                builder.AddLabel("<color=#e0a040><b>Conductor paused</b></color> — queue waypoints below, or resume Conductor.");
                builder.HStack(row =>
                {
                    row.AddToggle(() => state.ResumeConductorWhenDone, val =>
                    {
                        WaypointQueueController.Shared.SetResumeConductorWhenDone(loco.id, val);
                    });
                    row.Spacer(6f);
                    row.AddLabel("Resume Conductor when queue finishes");
                    row.Spacer();
                    row.AddButtonCompact("Resume now", () =>
                    {
                        ModStateManager.Shared.RemoveLocoWaypointState(loco.id);
                        ConductorBridge.ResumeConductor(loco);
                        RebuildWithScroll();
                    });
                });
                builder.Spacer(8f);
            }

            return false;
        }

        private void BuildRouteSummarySection(ManagedWaypoint waypoint, UIPanelBuilder builder)
        {
            if (waypoint?.Locomotive == null || _routeAdvisorService == null)
                return;

            var summary = _routeAdvisorService.GetRouteSummary(waypoint.Locomotive);
            if (!summary.HasRoute)
                return;

            string distStr = RouteAdvisorService.FormatDistance(summary.DistanceMeters);
            string etaStr = RouteAdvisorService.FormatEta(summary.EtaMinutes);
            string info = $"{distStr}  (~{etaStr})";

            builder.AddField("Route", builder.HStack(row =>
            {
                if (summary.Reversals > 0)
                {
                    row.AddLabel($"{info}  <color=#e0a040>({summary.Reversals} reversal{(summary.Reversals == 1 ? "" : "s")})</color>");
                    row.Spacer();
                    row.AddButtonCompact("Reroute", () => WaypointQueueController.Shared.RerouteCurrentWaypoint(waypoint.LocomotiveId));
                }
                else
                {
                    row.AddLabel(info);
                }
            }));
        }

        private UIPanelBuilder BuildUncoupleByLoadStatusField(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            builder.AddField("Load status", builder.AddDropdown(
                ["Loaded cars", "Empty cars", "Completed waybills"],
                (int)waypoint.MatchLoadStatus,
                val =>
                {
                    waypoint.MatchLoadStatus = (ManagedWaypoint.LoadStatusFilter)val;
                    onWaypointChange(waypoint);
                }));

            BuildExcludeMatchingCarsFromCutField(waypoint, builder, onWaypointChange);
            BuildCutBlockFromField(waypoint, builder, onWaypointChange);

            builder.HStack(row => AddBleedAirAndSetBrakeToggles(waypoint, row, onWaypointChange));
            builder.HStack(row =>
            {
                AddLeaveAirBottledToggle(waypoint, row, onWaypointChange);
                if (!waypoint.WillPostCoupleCutPickup && !waypoint.WillPostCoupleCutDropoff)
                {
                    BuildMakeUncoupledCarsActiveField(waypoint, row, onWaypointChange);
                }
            });

            return builder;
        }

        private void BuildCutPreviewField(ManagedWaypoint waypoint, UIPanelBuilder builder)
        {
            if (_uncouplingService == null || waypoint?.Locomotive == null)
                return;

            // Prefer ConsistForecastService when available because it accounts for arriving orientation,
            // LocomotiveFrontEnd flips, PoseIndex, and earlier queued cuts/couplings.
            if (_currentForecast != null && _currentForecast.Results.TryGetValue(waypoint.Id, out ForecastResult fc) && fc != null)
            {
                string fcText;
                if (fc.Problem && !string.IsNullOrEmpty(fc.Note))
                {
                    fcText = $"<color=#ff8070>{fc.Note}</color>";
                }
                else
                {
                    var leavingCars = fc.Before.Where(c => fc.Leaving.Contains(c.Id)).ToList();
                    if (leavingCars.Count == 0)
                    {
                        fcText = "<color=#9a9a9a>No matching cars to cut</color>";
                    }
                    else
                    {
                        const int maxShow = 4;
                        string sample = string.Join(", ", leavingCars.Take(maxShow).Select(c => c.Car != null ? c.Car.Ident.ToString() : "car"));
                        if (leavingCars.Count > maxShow) sample += $", +{leavingCars.Count - maxShow} more";
                        fcText = $"<color=#a8d8a8>{leavingCars.Count} car{(leavingCars.Count == 1 ? "" : "s")}: {sample}</color>";
                    }
                }
                builder.AddField("Cut preview", builder.AddLabel($"<size=85%>{fcText}</size>"));
                return;
            }

            var preview = _uncouplingService.PreviewCutCars(waypoint);
            if (preview == null)
                return;

            string text;
            if (preview.Count == 0)
            {
                text = "<color=#9a9a9a>No matching cars in current consist</color>";
            }
            else
            {
                const int maxShow = 4;
                string sample = string.Join(", ", preview.Take(maxShow).Select(c => c.Ident.ToString()));
                if (preview.Count > maxShow) sample += $", +{preview.Count - maxShow} more";
                text = $"<color=#a8d8a8>{preview.Count} car{(preview.Count == 1 ? "" : "s")}: {sample}</color>";
            }

            builder.AddField("Cut preview", builder.AddLabel($"<size=85%>{text}</size>"));
        }

        private void BuildHistorySection(UIPanelBuilder builder, string locoId)
        {
            if (_historyService == null || string.IsNullOrEmpty(locoId))
                return;

            var entries = _historyService.GetHistory(locoId);
            if (entries.Count == 0)
                return;

            BaseLocomotive loco = TrainController.Shared != null && TrainController.Shared.TryGetCarForId(locoId, out Car lc) ? lc as BaseLocomotive : null;
            bool anyRequeueable = loco != null && entries.Any(e => e.CanRequeue);

            builder.Spacer(8f);
            builder.AddHRule();
            builder.Spacer(6f);
            builder.HStack(row =>
            {
                row.AddButtonCompact(_showHistory ? "-" : "+", () =>
                {
                    _showHistory = !_showHistory;
                    RebuildWithScroll();
                }).Width(26f).Height(26f);
                row.AddLabel($"<color=#9a9a9a>Completed ({entries.Count})</color>");
                row.Spacer();
                if (anyRequeueable)
                {
                    row.AddButtonCompact("Re-run all", () =>
                    {
                        WaypointQueueController.Shared.RerunAllHistory(loco);
                    }).Tooltip("Re-run completed steps", "Re-adds all completed steps in chronological order (preserving reconnect links).");
                }
                if (_showHistory)
                {
                    row.Spacer(4f);
                    row.AddButtonCompact("Clear", () =>
                    {
                        _historyService.Clear(locoId);
                        RebuildWithScroll();
                    });
                }
            });

            if (_showHistory)
            {
                builder.Spacer(4f);
                foreach (var entry in entries)
                {
                    var captured = entry;
                    string prefix = string.IsNullOrEmpty(entry.GameTime) ? "" : $"[{entry.GameTime}] ";
                    builder.HStack(row =>
                    {
                        row.AddLabel($"<size=84%><color=#9a9a9a>{prefix}{captured.Description} ({captured.Outcome})</color></size>").FlexibleWidth();
                        if (loco != null && captured.CanRequeue)
                        {
                            row.Spacer(4f);
                            row.AddButtonCompact("+ Add", () =>
                            {
                                WaypointQueueController.Shared.ReaddHistoryEntry(loco, captured);
                            }).Tooltip("Re-add to queue", "Append a fresh copy of this completed step back onto the locomotive's queue.");
                        }
                    });
                    builder.Spacer(2f);
                }
            }
        }

        private void PresentLoopAndChainModal(BaseLocomotive loco, LocoWaypointState state)
        {
            bool repeat = state.RepeatQueue;
            int maxLaps = state.RepeatMaxLaps;
            string untilTime = state.RepeatUntilTimeString ?? "";
            string chainRouteId = state.ChainRouteId ?? "";

            var routes = ModStateManager.Shared.Routes.Values
                .OrderBy(r => r.Section ?? "", StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Name ?? "", StringComparer.OrdinalIgnoreCase)
                .ToList();

            List<string> routeLabels = ["None (stop when done)"];
            List<string> routeIds = [""];
            foreach (var r in routes)
            {
                routeLabels.Add(string.IsNullOrEmpty(r.Section) ? r.Name : $"[{r.Section}] {r.Name}");
                routeIds.Add(r.Id);
            }
            int chainIdx = Math.Max(0, routeIds.IndexOf(chainRouteId));

            ModalAlertController.Present((UIPanelBuilder builder, Action dismiss) =>
            {
                builder.AddLabel($"Loop & chain — {loco.Ident}", t =>
                {
                    t.fontSize = 20f;
                    t.horizontalAlignment = HorizontalAlignmentOptions.Center;
                });
                builder.Spacer(8f);

                builder.AddField("Repeat queue", builder.AddToggle(() => repeat, val =>
                {
                    repeat = val;
                    builder.Rebuild();
                }));

                if (repeat)
                {
                    builder.AddField("Max laps", builder.HStack(row =>
                    {
                        row.AddLabel(maxLaps == 0 ? "Unlimited" : $"{maxLaps} lap{(maxLaps == 1 ? "" : "s")}").Width(100f);
                        row.AddButtonCompact("-", () =>
                        {
                            maxLaps = Mathf.Max(0, maxLaps - 1);
                            builder.Rebuild();
                        }).Disable(maxLaps <= 0).Width(24f);
                        row.AddButtonCompact("+", () =>
                        {
                            maxLaps = Mathf.Min(99, maxLaps + 1);
                            builder.Rebuild();
                        }).Width(24f);
                    }));

                    builder.AddField("Stop after (HH:MM)", builder.HStack(row =>
                    {
                        row.AddInputField(untilTime, v => untilTime = v ?? "", "Optional, e.g. 18:00", 5).Width(130f);
                        row.Spacer(6f);
                        row.AddButtonCompact("Clear", () =>
                        {
                            untilTime = "";
                            builder.Rebuild();
                        });
                    }));
                }

                builder.AddField("Then run route", builder.AddDropdown(routeLabels, chainIdx, idx =>
                {
                    chainIdx = idx;
                    chainRouteId = routeIds[idx];
                }));

                builder.AddLabel("<size=82%><color=#9a9a9a>When the queue (or repeat loop) finishes, it automatically loads and starts the chosen saved route.</color></size>");
                builder.Spacer(12f);

                builder.AlertButtons(btns =>
                {
                    btns.AddButtonMedium("Cancel", dismiss);
                    btns.AddButtonMedium("Apply", () =>
                    {
                        string trimmedUntil = (untilTime ?? "").Trim();
                        if (repeat && !string.IsNullOrEmpty(trimmedUntil) && !TimetableReader.TryParseTime(trimmedUntil, out _))
                        {
                            Toast.Present("Stop time must be in HH:MM 24-hour format (e.g. 18:00).");
                            return;
                        }
                        WaypointQueueController.Shared.SetRepeatAndChainOptions(loco.id, repeat, maxLaps, trimmedUntil, chainRouteId);
                        dismiss();
                    });
                });
            }, false, 480);
        }

        private void PresentSaveQueueAsRouteModal(BaseLocomotive loco)
        {
            string routeName = $"{loco.Ident} Route";
            string section = "";
            ModalAlertController.Present((UIPanelBuilder builder, Action dismiss) =>
            {
                builder.AddLabel("Save queue as route", t =>
                {
                    t.fontSize = 20f;
                    t.horizontalAlignment = HorizontalAlignmentOptions.Center;
                });
                builder.AddField("Name", builder.AddInputField(routeName, v => routeName = v, "Route name"));
                builder.AddField("Section", builder.AddInputField(section, v => section = v, "Optional section"));
                builder.Spacer(12f);
                builder.AlertButtons(btns =>
                {
                    btns.AddButtonMedium("Cancel", dismiss);
                    btns.AddButtonMedium("Save", () =>
                    {
                        if (string.IsNullOrWhiteSpace(routeName))
                        {
                            Toast.Present("Enter a route name.");
                            return;
                        }
                        WaypointQueueController.Shared.SaveQueueAsRoute(loco, routeName, section);
                        Toast.Present($"Saved route \"{routeName.Trim()}\".");
                        dismiss();
                    });
                });
            }, false, 440);
        }

        private void PresentAppendRouteModal(BaseLocomotive loco)
        {
            var routes = ModStateManager.Shared.Routes.Values
                .OrderBy(r => r.Section ?? "", StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Name ?? "", StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (routes.Count == 0)
            {
                Toast.Present("No saved routes available.");
                return;
            }

            List<string> labels = routes.Select(r => string.IsNullOrEmpty(r.Section) ? r.Name : $"[{r.Section}] {r.Name}").ToList();
            int selectedIdx = 0;

            ModalAlertController.Present((UIPanelBuilder builder, Action dismiss) =>
            {
                builder.AddLabel($"Append route to {loco.Ident}", t =>
                {
                    t.fontSize = 20f;
                    t.horizontalAlignment = HorizontalAlignmentOptions.Center;
                });
                builder.AddField("Route", builder.AddDropdown(labels, selectedIdx, i => selectedIdx = i));
                builder.Spacer(12f);
                builder.AlertButtons(btns =>
                {
                    btns.AddButtonMedium("Cancel", dismiss);
                    btns.AddButtonMedium("Append", () =>
                    {
                        WaypointQueueController.Shared.AddWaypointsFromRoute(loco, routes[selectedIdx]);
                        dismiss();
                    });
                });
            }, false, 440);
        }

        private void PresentAddTurntableModal(BaseLocomotive loco)
        {
            List<TurntableSite> sites = TurntableService.GetSitesNearestFirst(loco);
            if (sites.Count == 0)
            {
                Toast.Present("No unlocked turntables available on this map.");
                return;
            }

            Vector3 locoPos = loco.LocationF.GetPosition();
            List<string> siteLabels = sites
                .Select(s => $"{s.Name} ({RouteAdvisorService.FormatDistance(Vector3.Distance(locoPos, s.Turntable.Position))})")
                .ToList();
            int siteIdx = 0;
            int exitChoiceIdx = 0;
            bool tenderFirst = false;

            HashSet<Car> own = [.. loco.EnumerateCoupled()];
            string backFirstLabel = TurntableService.BackFirstLabel(loco);

            ModalAlertController.Present((UIPanelBuilder builder, Action dismiss) =>
            {
                builder.AddLabel($"Add turntable — {loco.Ident}", t =>
                {
                    t.fontSize = 20f;
                    t.horizontalAlignment = HorizontalAlignmentOptions.Center;
                });
                builder.Spacer(8f);

                TurntableSite site = sites[siteIdx];
                List<string> exitLabels = ["Turn around (180°)"];
                List<int?> exitIndices = [null];
                foreach (TurntablePitTrack track in site.Tracks)
                {
                    string occ = track.Stall && TurntableService.IsOccupied(track, own) ? " [Occupied]" : "";
                    exitLabels.Add($"{track.Label}{occ}");
                    exitIndices.Add(track.Index);
                }
                if (exitChoiceIdx >= exitLabels.Count) exitChoiceIdx = 0;

                builder.AddField("Turntable", builder.AddDropdown(siteLabels, siteIdx, i =>
                {
                    siteIdx = i;
                    exitChoiceIdx = 0;
                    builder.Rebuild();
                }));

                builder.AddField("Action", builder.AddDropdown(exitLabels, exitChoiceIdx, i =>
                {
                    exitChoiceIdx = i;
                    if (!exitIndices[exitChoiceIdx].HasValue) tenderFirst = false;
                    builder.Rebuild();
                }));

                if (exitIndices[exitChoiceIdx].HasValue)
                {
                    builder.AddField("Exit facing", builder.AddDropdown(["Front first", backFirstLabel], tenderFirst ? 1 : 0, i =>
                    {
                        tenderFirst = i == 1;
                    }));
                }

                builder.AddLabel("<size=82%><color=#9a9a9a>Engine + tender only: add an uncouple step beforehand if hauling cars.</color></size>");
                builder.Spacer(12f);

                builder.AlertButtons(btns =>
                {
                    btns.AddButtonMedium("Cancel", dismiss);
                    btns.AddButtonMedium("Add Turntable", () =>
                    {
                        TurntableSite chosenSite = sites[siteIdx];
                        int? chosenExit = exitChoiceIdx >= 0 && exitChoiceIdx < exitIndices.Count ? exitIndices[exitChoiceIdx] : null;
                        WaypointQueueController.Shared.AddTurntableWaypoint(loco, chosenSite, chosenExit, tenderFirst);
                        dismiss();
                    });
                });
            }, false, 480);
        }

        private void PresentAddRefuelStopModal(BaseLocomotive loco)
        {
            RefuelService refuelService = ModLocator.ServiceProvider.GetService<RefuelService>();
            var stops = refuelService?.GetAvailableRefuelStops(loco) ?? [];
            if (stops.Count == 0)
            {
                Toast.Present($"No compatible fuel loaders available for {loco.Ident}.");
                return;
            }

            List<string> labels = stops.Select(s => s.Label).ToList();
            int selectedIdx = 0;

            int[] thresholds = [100, 75, 50, 25];
            List<string> thresholdLabels = ["Always", "Only below 75%", "Only below 50%", "Only below 25%"];
            int thresholdIdx = 0;

            ModalAlertController.Present((UIPanelBuilder builder, Action dismiss) =>
            {
                builder.AddLabel($"Add refuel stop — {loco.Ident}", t =>
                {
                    t.fontSize = 20f;
                    t.horizontalAlignment = HorizontalAlignmentOptions.Center;
                });
                builder.Spacer(8f);
                builder.FieldLabelWidth = 105f;
                builder.AddField("Loader", builder.AddDropdown(labels, selectedIdx, i => selectedIdx = i));
                builder.AddField("Refuel when", builder.AddDropdown(thresholdLabels, thresholdIdx, i => thresholdIdx = i));
                builder.AddLabel("<size=82%><color=#9a9a9a>Sorted nearest town first with Coal before Water. Use \"Add Coal + Water\" on steam engines to queue coal first, then its paired water spout.</color></size>");
                builder.Spacer(12f);
                bool canPairCoalWater = loco.CarType.IsLocomotiveSteam
                    && stops.Any(s => string.Equals(s.LoadId, RefuelService.CoalLoadId, StringComparison.OrdinalIgnoreCase))
                    && stops.Any(s => string.Equals(s.LoadId, RefuelService.WaterLoadId, StringComparison.OrdinalIgnoreCase));

                builder.AlertButtons(btns =>
                {
                    btns.AddButtonMedium("Cancel", dismiss);
                    btns.AddButtonMedium("Locate", () =>
                    {
                        if (selectedIdx < 0 || selectedIdx >= stops.Count) return;
                        Location loc = stops[selectedIdx].TrackLocation;
                        if (loc.IsValid)
                        {
                            CameraSelector.shared.JumpToPoint(loc.GetPosition(), loc.GetRotation(), CameraSelector.CameraIdentifier.Strategy);
                        }
                    });
                    if (canPairCoalWater)
                    {
                        btns.AddButtonMedium("Add Coal + Water", () =>
                        {
                            if (selectedIdx < 0 || selectedIdx >= stops.Count)
                                return;
                            if (RefuelService.TryFindCoalAndWaterPair(stops, stops[selectedIdx], out var coalStop, out var waterStop))
                            {
                                WaypointQueueController.Shared.AddRefuelStopWaypoint(loco, coalStop, thresholds[thresholdIdx]);
                                WaypointQueueController.Shared.AddRefuelStopWaypoint(loco, waterStop, thresholds[thresholdIdx]);
                                Toast.Present($"Queued Coal then Water at {coalStop.AreaName} for {loco.Ident}.");
                            }
                            dismiss();
                        });
                    }
                    btns.AddButtonMedium("Add Refuel Stop", () =>
                    {
                        if (selectedIdx < 0 || selectedIdx >= stops.Count)
                            return;
                        WaypointQueueController.Shared.AddRefuelStopWaypoint(loco, stops[selectedIdx], thresholds[thresholdIdx]);
                        dismiss();
                    });
                });
            }, false, 620);
        }

        private void BuildStationOrderSection(ManagedWaypoint waypoint, UIPanelBuilder builder, Action<ManagedWaypoint> onWaypointChange)
        {
            PassengerStop stop = PassengerService.FindStop(waypoint.StationId);
            string stationName = stop?.DisplayName ?? PassengerService.GetStationName(waypoint.StationId);
            builder.AddField("Station", builder.AddLabel(stationName));

            if (stop == null) return;
            var trackOptions = PassengerService.GetTrackOptions(stop);
            if (trackOptions.Count <= 1) return;

            List<string> labels = ["Shortest route"];
            List<string> spanIds = [""];
            foreach (var opt in trackOptions)
            {
                labels.Add(opt.Label);
                spanIds.Add(opt.SpanId);
            }
            int currentIdx = Math.Max(0, spanIds.IndexOf(waypoint.StationTrackSpanId ?? ""));
            var trackField = builder.AddField("Platform track", builder.AddDropdown(labels, currentIdx, idx =>
            {
                waypoint.StationTrackSpanId = spanIds[idx];
                Location loc = PassengerService.GetFallbackStopLocation(stop, waypoint.StationTrackSpanId);
                if (loc.IsValid) waypoint.OverwriteLocation(loc);
                onWaypointChange(waypoint);
            }));
            AddLabelOnlyTooltip(trackField, "Platform track", "Choose whether to enter the shortest track, main track, or siding at this station. Automatically falls back to the shortest route if blocked.");
        }

        private void PresentDeliverWaybillsModal(BaseLocomotive loco)
        {
            List<WaybillDeliveryOption> options = WaybillDeliveryService.GetDeliveryOptions(loco);
            if (options.Count == 0)
            {
                Toast.Present($"{loco.Ident} has no current or planned cars with waybill destinations.");
                return;
            }

            bool anyPlanned = options.Any(o => o.HasPlannedCars);
            bool anySpotted = options.Any(o => o.HasSpottedCars);
            List<string> labels = options.Select(o => o.DisplayLabel).ToList();
            int selectedIdx = 0;
            bool uncoupleCars = true;

            ModalAlertController.Present((UIPanelBuilder builder, Action dismiss) =>
            {
                builder.FieldLabelWidth = 105f;
                builder.AddLabel($"Deliver waybills — {loco.Ident}", t =>
                {
                    t.fontSize = 20f;
                    t.horizontalAlignment = HorizontalAlignmentOptions.Center;
                });
                builder.Spacer(8f);

                builder.AddField("Destination", builder.AddDropdown(labels, selectedIdx, i => selectedIdx = i));
                builder.AddField("Uncouple cars", builder.AddToggle(() => uncoupleCars, val => uncoupleCars = val));
                string hint = "Targets the far end of empty tracks, couples & drops off cleanly against standing cars on occupied tracks, and pauses with a warning if the track doesn't have enough room to spot your cars. Sorted nearest first.";
                if (anyPlanned)
                {
                    hint += " Destinations tagged [planned] come from queued pickups/couplings and will auto-plan against the live consist when reached.";
                }
                if (anySpotted)
                {
                    hint += " Destinations tagged [re-spot] are already-spotted cars you can re-deliver after switching around them.";
                }
                builder.AddLabel($"<size=82%><color=#9a9a9a>{hint}</color></size>");
                builder.Spacer(12f);

                builder.AlertButtons(btns =>
                {
                    btns.AddButtonMedium("Cancel", dismiss);
                    btns.AddButtonMedium("Pick up…", () =>
                    {
                        dismiss();
                        PresentPickUpCarsModal(loco);
                    });
                    if (options.Count > 1)
                    {
                        btns.AddButtonMedium($"Add All ({options.Count})", () =>
                        {
                            foreach (WaybillDeliveryOption opt in options)
                            {
                                WaypointQueueController.Shared.AddWaybillDeliveryWaypoint(loco, opt, uncoupleCars);
                            }
                            Toast.Present($"Queued {options.Count} delivery stops for {loco.Ident}.");
                            dismiss();
                        });
                    }
                    btns.AddButtonMedium("Add Delivery", () =>
                    {
                        if (selectedIdx < 0 || selectedIdx >= options.Count) return;
                        WaypointQueueController.Shared.AddWaybillDeliveryWaypoint(loco, options[selectedIdx], uncoupleCars);
                        dismiss();
                    });
                });
            }, false, 620);
        }

        private void PresentAddStationModal(BaseLocomotive loco)
        {
            List<PassengerStop> stations = PassengerService.GetAvailableStations(loco);
            if (stations.Count == 0)
            {
                Toast.Present("No enabled passenger stations available.");
                return;
            }

            Vector3 locoPos = loco.LocationF.GetPosition();
            var entries = stations.Select(s =>
            {
                float dist = Vector3.Distance(locoPos, PassengerService.GetStopCenter(s));
                return (Stop: s, Display: $"{s.DisplayName} ({RouteAdvisorService.FormatDistance(dist)})");
            }).ToList();

            string filter = "";
            var filtered = entries;
            int stationIdx = 0;
            int trackIdx = 0;
            bool waitCoachesFull = false;
            string leaveAtTime = "";

            ModalAlertController.Present((UIPanelBuilder builder, Action dismiss) =>
            {
                builder.FieldLabelWidth = 115f;
                builder.AddLabel($"Add passenger station — {loco.Ident}", t =>
                {
                    t.fontSize = 20f;
                    t.horizontalAlignment = HorizontalAlignmentOptions.Center;
                });
                builder.Spacer(6f);

                UIPanelBuilder? detailsPanel = null;
                builder.AddField("Filter", builder.AddInputField(filter, v =>
                {
                    filter = v ?? "";
                    filtered = string.IsNullOrWhiteSpace(filter)
                        ? entries
                        : entries.Where(e => e.Stop.DisplayName.IndexOf(filter.Trim(), StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                    stationIdx = 0;
                    trackIdx = 0;
                    if (detailsPanel.HasValue) detailsPanel.Value.Rebuild();
                }, "Type station name"));

                builder.VStack(panel =>
                {
                    detailsPanel = panel;
                    if (filtered.Count == 0)
                    {
                        panel.AddLabel("No matching stations.");
                        return;
                    }

                    if (stationIdx >= filtered.Count) stationIdx = 0;
                    var chosenStop = filtered[stationIdx].Stop;
                    panel.AddField("Station", panel.AddDropdown(filtered.Select(e => e.Display).ToList(), stationIdx, i =>
                    {
                        stationIdx = i;
                        trackIdx = 0;
                        panel.Rebuild();
                    }));

                    var trackOptions = PassengerService.GetTrackOptions(chosenStop);
                    if (trackOptions.Count > 1)
                    {
                        List<string> tLabels = ["Shortest route"];
                        tLabels.AddRange(trackOptions.Select(o => o.Label));
                        if (trackIdx >= tLabels.Count) trackIdx = 0;
                        panel.AddField("Platform track", panel.AddDropdown(tLabels, trackIdx, i => trackIdx = i));
                    }

                    panel.AddField("Wait until full", panel.AddToggle(() => waitCoachesFull, val =>
                    {
                        waitCoachesFull = val;
                        panel.Rebuild();
                    }));

                    if (waitCoachesFull)
                    {
                        panel.AddField("Or leave at (HH:MM)", panel.AddInputField(leaveAtTime, v => leaveAtTime = v ?? "", "Optional, e.g. 08:30", 5));
                    }
                });

                builder.AddLabel("<size=82%><color=#9a9a9a>Automatically pulls coaches onto the platform and ticks upcoming stations on coaches when not on a timetable.</color></size>");
                builder.Spacer(12f);

                builder.AlertButtons(btns =>
                {
                    btns.AddButtonMedium("Cancel", dismiss);
                    btns.AddButtonMedium("Add Station", () =>
                    {
                        if (filtered.Count == 0 || stationIdx < 0 || stationIdx >= filtered.Count) return;
                        string trimmedLeave = (leaveAtTime ?? "").Trim();
                        if (waitCoachesFull && !string.IsNullOrEmpty(trimmedLeave) && !TimetableReader.TryParseTime(trimmedLeave, out _))
                        {
                            Toast.Present("Leave time must be HH:MM (24-hour), e.g. 08:30.");
                            return;
                        }
                        PassengerStop chosenStop = filtered[stationIdx].Stop;
                        var trackOptions = PassengerService.GetTrackOptions(chosenStop);
                        string chosenSpanId = (trackIdx > 0 && trackIdx - 1 < trackOptions.Count)
                            ? trackOptions[trackIdx - 1].SpanId
                            : "";
                        WaypointQueueController.Shared.AddStationWaypoint(loco, chosenStop, chosenSpanId, waitCoachesFull, trimmedLeave);
                        dismiss();
                    });
                });
            }, false, 580);
        }

        private void PresentAddIndustryTrackModal(BaseLocomotive loco)
        {
            Vector3 locoPos = loco.LocationF.GetPosition();

            var industryItems = WaybillDeliveryService.GetIndustryTrackChoices(loco)
                .Select(c => (
                    IsStation: false,
                    Station: (PassengerStop)null,
                    Track: c,
                    Distance: c.DistanceMeters,
                    Display: c.DisplayLabel,
                    SearchText: c.SearchText
                ));

            var stationItems = PassengerService.GetAvailableStations(loco)
                .Select(s =>
                {
                    Vector3 center = PassengerService.GetStopCenter(s);
                    float dist = Vector3.Distance(locoPos, center);
                    string display = $"[Station] {s.DisplayName} ({RouteAdvisorService.FormatDistance(dist)})";
                    return (
                        IsStation: true,
                        Station: s,
                        Track: (IndustryTrackChoice)null,
                        Distance: dist,
                        Display: display,
                        SearchText: $"station {s.DisplayName}"
                    );
                });

            var allTracks = stationItems.Concat(industryItems).OrderBy(t => t.Distance).ToList();

            string filter = "";
            int typeFilter = 0; // 0 = All, 1 = Stations, 2 = Industries
            int selectedIdx = 0;
            int stationTrackIdx = 0;
            bool waitCoachesFull = false;
            var filtered = allTracks;

            void ApplyFilter()
            {
                IEnumerable<(bool IsStation, PassengerStop Station, IndustryTrackChoice Track, float Distance, string Display, string SearchText)> seq = allTracks;
                if (typeFilter == 1) seq = seq.Where(t => t.IsStation);
                else if (typeFilter == 2) seq = seq.Where(t => !t.IsStation);
                if (!string.IsNullOrWhiteSpace(filter))
                {
                    string q = filter.Trim();
                    seq = seq.Where(t => t.SearchText.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
                }
                filtered = seq.ToList();
                selectedIdx = 0;
                stationTrackIdx = 0;
            }

            ModalAlertController.Present((UIPanelBuilder builder, Action dismiss) =>
            {
                builder.FieldLabelWidth = 90f;
                builder.AddLabel($"Add track or station — {loco.Ident}", t =>
                {
                    t.fontSize = 20f;
                    t.horizontalAlignment = HorizontalAlignmentOptions.Center;
                });

                UIPanelBuilder? listPanel = null;
                builder.AddField("Type", builder.AddDropdown(["All", "Passenger stations", "Industry & repair tracks"], typeFilter, idx =>
                {
                    typeFilter = idx;
                    ApplyFilter();
                    if (listPanel.HasValue) listPanel.Value.Rebuild();
                }));

                builder.AddField("Filter", builder.AddInputField(filter, v =>
                {
                    filter = v ?? "";
                    ApplyFilter();
                    if (listPanel.HasValue) listPanel.Value.Rebuild();
                }, "Type town, station, industry, or repair track"));

                builder.VStack(panel =>
                {
                    panel.FieldLabelWidth = 90f;
                    listPanel = panel;
                    if (filtered.Count == 0)
                    {
                        panel.AddLabel("No matching tracks or stations.");
                        return;
                    }

                    var labels = filtered.Select(t => t.Display).ToList();
                    if (selectedIdx >= labels.Count) selectedIdx = 0;
                    panel.AddField("Destination", panel.AddDropdown(labels, selectedIdx, i =>
                    {
                        selectedIdx = i;
                        stationTrackIdx = 0;
                        panel.Rebuild();
                    }));

                    var chosen = filtered[selectedIdx];
                    if (chosen.IsStation && chosen.Station != null)
                    {
                        var trackOpts = PassengerService.GetTrackOptions(chosen.Station);
                        if (trackOpts.Count > 1)
                        {
                            List<string> tLabels = ["Shortest route"];
                            tLabels.AddRange(trackOpts.Select(o => o.Label));
                            if (stationTrackIdx >= tLabels.Count) stationTrackIdx = 0;
                            panel.AddField("Platform track", panel.AddDropdown(tLabels, stationTrackIdx, i => stationTrackIdx = i));
                        }
                        panel.AddField("Wait until full", panel.AddToggle(() => waitCoachesFull, val => waitCoachesFull = val));
                    }
                });

                builder.Spacer(12f);
                builder.AlertButtons(btns =>
                {
                    btns.AddButtonMedium("Cancel", dismiss);
                    btns.AddButtonMedium("Add Waypoint", () =>
                    {
                        if (filtered.Count == 0 || selectedIdx < 0 || selectedIdx >= filtered.Count)
                            return;
                        var chosen = filtered[selectedIdx];
                        if (chosen.IsStation && chosen.Station != null)
                        {
                            var trackOpts = PassengerService.GetTrackOptions(chosen.Station);
                            string spanId = (stationTrackIdx > 0 && stationTrackIdx - 1 < trackOpts.Count)
                                ? trackOpts[stationTrackIdx - 1].SpanId
                                : "";
                            WaypointQueueController.Shared.AddStationWaypoint(loco, chosen.Station, spanId, waitCoachesFull, "");
                        }
                        else if (chosen.Track != null)
                        {
                            WaypointQueueController.Shared.AddIndustryTrackWaypoint(loco, chosen.Track.Spans, chosen.Track.DisplayName);
                        }
                        dismiss();
                    });
                });
            }, false, 640);
        }

        private void BuildViewModeTabs(UIPanelBuilder builder, int activeFleetCount)
        {
            builder.HStack(tabs =>
            {
                string queueLabel = !_showFleetView ? "<b>Queue</b>" : "Queue";
                string fleetLabel = _showFleetView ? $"<b>Fleet ({activeFleetCount})</b>" : $"Fleet ({activeFleetCount})";
                tabs.AddButtonCompact(queueLabel, () =>
                {
                    if (!_showFleetView) return;
                    _showFleetView = false;
                    RebuildWithScroll();
                });
                tabs.Spacer(4f);
                tabs.AddButtonCompact(fleetLabel, () =>
                {
                    if (_showFleetView) return;
                    _showFleetView = true;
                    RebuildWithScroll();
                });
                tabs.Spacer();
                if (_showFleetView)
                {
                    tabs.AddButtonCompact("Refresh", () => RebuildWithScroll());
                }
            });
            builder.Spacer(4f);
        }

        private void BuildFleetOverview(UIPanelBuilder builder, BaseLocomotive selectedLocomotive)
        {
            var states = ModStateManager.Shared.LocoWaypointStates.Values
                .Where(s => s.Locomotive != null && (s.Waypoints.Count > 0 || s.ResumeConductorWhenDone))
                .OrderByDescending(s => s.Waypoints.Any(w => w.Errors.Any()))
                .ThenByDescending(s => _stuckWatchdog != null && _stuckWatchdog.IsStuck(s.LocomotiveId))
                .ThenByDescending(s => (int)s.Priority)
                .ThenBy(s => s.Locomotive.Ident.ToString(), StringComparer.OrdinalIgnoreCase)
                .ToList();

            builder.VScrollView(scroll =>
            {
                _scrollViewBuilder = scroll;
                if (states.Count == 0)
                {
                    scroll.AddLabel("No locomotives currently have active waypoint queues.").HorizontalTextAlignment(HorizontalAlignmentOptions.Center);
                    return;
                }

                foreach (var st in states)
                {
                    BaseLocomotive loco = st.Locomotive;
                    ManagedWaypoint activeWp = st.Waypoints.FirstOrDefault();
                    bool hasErr = st.Waypoints.Any(w => w.Errors.Any());
                    bool isStuck = _stuckWatchdog != null && _stuckWatchdog.IsStuck(st.LocomotiveId);
                    bool isYielding = _conductorMeetService != null && _conductorMeetService.IsYielding(st.LocomotiveId);
                    bool isSelected = selectedLocomotive != null && selectedLocomotive.id == loco.id;

                    scroll.AddHRule();
                    scroll.Spacer(6f);

                    scroll.HStack(row =>
                    {
                        string prioTag = st.Priority switch
                        {
                            LocoPriority.Express => " <color=#7cc4ff>[EXP]</color>",
                            LocoPriority.Local => " <color=#c0a070>[LOC]</color>",
                            _ => ""
                        };
                        string statusTag = "";
                        if (hasErr) statusTag = " <color=#ff6060>[ERR]</color>";
                        else if (isStuck) statusTag = " <color=#ff6060>[STUCK]</color>";
                        else if (st.IsPaused) statusTag = " <color=#e0a040>[Paused]</color>";
                        else if (isYielding) statusTag = " <color=#e0a040>[Yielding]</color>";
                        else if (activeWp != null && activeWp.CurrentlyWaiting) statusTag = " <color=#90e090>[Waiting]</color>";
                        else if (st.RepeatQueue) statusTag = " <color=#6ec87a>[Repeat]</color>";

                        string title = isSelected ? $"<b>{loco.Ident}</b>" : loco.Ident.ToString();
                        row.AddLabel($"{title} ({st.Waypoints.Count}){prioTag}{statusTag}");
                        row.Spacer();

                        row.AddButtonCompact("Open", () =>
                        {
                            TrainController.Shared.SelectedCar = loco;
                            _showFleetView = false;
                            RebuildWithScroll();
                        });
                        row.Spacer(3f);
                        row.AddButtonCompact("Jump", () =>
                        {
                            CameraSelector.shared.JumpToPoint(loco.LocationF.GetPosition(), loco.LocationF.GetRotation(), CameraSelector.CameraIdentifier.Strategy);
                        });
                        row.Spacer(3f);
                        row.AddButtonCompact(st.IsPaused ? "Start" : "Pause", () =>
                        {
                            WaypointQueueController.Shared.SetPaused(loco.id, !st.IsPaused);
                            RebuildWithScroll();
                        });
                        if (activeWp != null)
                        {
                            row.Spacer(3f);
                            row.AddButtonCompact("Skip", () =>
                            {
                                WaypointQueueController.Shared.SkipWaypoint(activeWp);
                                RebuildWithScroll();
                            });
                        }
                    });

                    string desc = activeWp != null
                        ? (!string.IsNullOrEmpty(activeWp.Name) ? activeWp.Name : WaypointDescriber.Describe(activeWp))
                        : "Idle";
                    string trip = FormatTotalQueueTrip(loco, st.Waypoints);
                    string aeStatus = GetLiveEngineerStatus(loco);
                    string detail = !string.IsNullOrEmpty(trip) ? $"{aeStatus} · {trip}" : aeStatus;
                    scroll.AddLabel($"<size=84%><color=#b0b0b0>{desc}</color></size>");
                    scroll.AddLabel($"<size=82%><color=#8f8f8f>{detail}</color></size>");
                    scroll.Spacer(6f);
                }
            });
        }

        private string FormatTotalQueueTrip(BaseLocomotive loco, List<ManagedWaypoint> waypoints)
        {
            if (loco == null || waypoints == null || waypoints.Count == 0)
                return string.Empty;

            float totalMeters = 0f;
            float totalMinutes = 0f;

            Vector3 prevPos = loco.LocationF.GetPosition();
            int startIdx = 0;

            if (_routeAdvisorService != null)
            {
                var activeSummary = _routeAdvisorService.GetRouteSummary(loco);
                if (activeSummary.HasRoute)
                {
                    totalMeters += activeSummary.DistanceMeters;
                    totalMinutes += activeSummary.EtaMinutes;
                    if (waypoints[0].TryResolveLocation(out Location wp0Loc) && wp0Loc.IsValid)
                        prevPos = wp0Loc.GetPosition();
                    startIdx = 1;
                }
            }

            const float AvgStraightMps = 8.5f; // ~19 mph average including curves/stops
            for (int i = startIdx; i < waypoints.Count; i++)
            {
                if (!waypoints[i].TryResolveLocation(out Location loc) || !loc.IsValid)
                    continue;
                Vector3 nextPos = loc.GetPosition();
                float leg = Vector3.Distance(prevPos, nextPos) * 1.15f;
                totalMeters += leg;
                totalMinutes += (leg / AvgStraightMps) / 60f;
                prevPos = nextPos;
            }

            if (totalMeters < 20f)
                return string.Empty;

            return $"Total ~{RouteAdvisorService.FormatDistance(totalMeters)} (~{RouteAdvisorService.FormatEta(totalMinutes)})";
        }

        private void PresentFreightModal(BaseLocomotive loco, bool defaultToDeliver)
        {
            if (defaultToDeliver && WaybillDeliveryService.HasActiveWaybills(loco))
            {
                PresentDeliverWaybillsModal(loco);
            }
            else
            {
                PresentPickUpCarsModal(loco);
            }
        }

        private void PresentPickUpCarsModal(BaseLocomotive loco)
        {
            PickupFilterMode filterMode = PickupFilterMode.AllReady;
            string areaFilterId = "";

            var areas = (OpsController.Shared?.Areas ?? Enumerable.Empty<Area>())
                .Where(a => a != null && !string.IsNullOrEmpty(a.identifier))
                .OrderBy(a => a.name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            List<string> areaLabels = ["Any destination"];
            List<string> areaIds = [""];
            foreach (var a in areas)
            {
                areaLabels.Add($"Destined for {a.name}");
                areaIds.Add(a.identifier);
            }

            int selectedIdx = 0;
            List<WaybillPickupOption> options = WaybillPickupService.GetPickupOptions(loco, filterMode, areaFilterId);

            ModalAlertController.Present((UIPanelBuilder builder, Action dismiss) =>
            {
                builder.FieldLabelWidth = 95f;
                builder.AddLabel($"Pick up ready cars — {loco.Ident}", t =>
                {
                    t.fontSize = 20f;
                    t.horizontalAlignment = HorizontalAlignmentOptions.Center;
                });
                builder.Spacer(6f);

                builder.AddField("Show", builder.AddDropdown(["All ready (completed + outbound)", "Completed waybills only", "Outbound waybills only"], (int)filterMode, idx =>
                {
                    filterMode = (PickupFilterMode)idx;
                    options = WaybillPickupService.GetPickupOptions(loco, filterMode, areaFilterId);
                    selectedIdx = 0;
                    builder.Rebuild();
                }));

                int areaIdx = Math.Max(0, areaIds.IndexOf(areaFilterId));
                builder.AddField("Destination", builder.AddDropdown(areaLabels, areaIdx, idx =>
                {
                    areaFilterId = areaIds[idx];
                    options = WaybillPickupService.GetPickupOptions(loco, filterMode, areaFilterId);
                    selectedIdx = 0;
                    builder.Rebuild();
                }));

                if (options.Count == 0)
                {
                    builder.AddLabel("<color=#9a9a9a>No matching standing cars ready to pick up on industry tracks.</color>");
                }
                else
                {
                    if (selectedIdx >= options.Count) selectedIdx = 0;
                    builder.AddField("Track", builder.AddDropdown(options.Select(o => o.DisplayLabel).ToList(), selectedIdx, i => selectedIdx = i));
                }

                builder.AddLabel("<size=82%><color=#9a9a9a>Queues coupling to the nearest outer car of the cut with air connected and handbrakes released. Sorted nearest first.</color></size>");
                builder.Spacer(12f);

                builder.AlertButtons(btns =>
                {
                    btns.AddButtonMedium("Cancel", dismiss);
                    if (WaybillDeliveryService.HasActiveWaybills(loco))
                    {
                        btns.AddButtonMedium("Deliver…", () =>
                        {
                            dismiss();
                            PresentDeliverWaybillsModal(loco);
                        });
                    }
                    if (options.Count > 1)
                    {
                        btns.AddButtonMedium($"Add All ({options.Count})", () =>
                        {
                            foreach (var opt in options)
                                WaypointQueueController.Shared.AddWaybillPickupWaypoint(loco, opt);
                            Toast.Present($"Queued {options.Count} pickup stops for {loco.Ident}.");
                            dismiss();
                        });
                    }
                    btns.AddButtonMedium("Add Pickup", () =>
                    {
                        if (options.Count == 0 || selectedIdx < 0 || selectedIdx >= options.Count) return;
                        WaypointQueueController.Shared.AddWaybillPickupWaypoint(loco, options[selectedIdx]);
                        dismiss();
                    }).Disable(options.Count == 0);
                });
            }, false, 620);
        }

        private void PresentQuickJobModal(BaseLocomotive loco)
        {
            int jobType = 0; // 0 = Freight Shuttle, 1 = Passenger Shuttle, 2 = MoW Work Loop
            bool repeatLoop = true;
            bool includeRefuel = false;
            int refuelIdx = 0;

            var tracks = WaybillDeliveryService.GetIndustryTrackChoices(loco);

            var stations = PassengerService.GetAvailableStations(loco);
            var refuelStops = ModLocator.ServiceProvider.GetService<RefuelService>()?.GetAvailableRefuelStops(loco) ?? [];

            int trackAIdx = 0;
            int trackBIdx = tracks.Count > 1 ? 1 : 0;
            int stationAIdx = 0;
            int stationBIdx = stations.Count > 1 ? 1 : 0;
            bool waitCoachesFull = true;
            int mowClass = 3;

            ModalAlertController.Present((UIPanelBuilder builder, Action dismiss) =>
            {
                builder.FieldLabelWidth = 130f;
                builder.AddLabel($"Quick Job Builder — {loco.Ident}", t =>
                {
                    t.fontSize = 20f;
                    t.horizontalAlignment = HorizontalAlignmentOptions.Center;
                });
                builder.Spacer(6f);

                builder.AddField("Job type", builder.AddDropdown(["Freight Shuttle (Load ↔ Unload)", "Passenger Shuttle (Station A ↔ B)", "MoW Work Loop (Work ↔ Supply)"], jobType, idx =>
                {
                    jobType = idx;
                    builder.Rebuild();
                }));

                if (jobType == 0)
                {
                    if (tracks.Count < 2)
                    {
                        builder.AddLabel("<color=#ff9090>Need at least 2 industry tracks.</color>");
                    }
                    else
                    {
                        var tLabels = tracks.Select(t => t.DisplayLabel).ToList();
                        builder.AddField("Load track", builder.AddDropdown(tLabels, trackAIdx, i => trackAIdx = i));
                        builder.AddField("Unload track", builder.AddDropdown(tLabels, trackBIdx, i => trackBIdx = i));
                    }
                }
                else if (jobType == 1)
                {
                    if (stations.Count < 2)
                    {
                        builder.AddLabel("<color=#ff9090>Need at least 2 enabled passenger stations.</color>");
                    }
                    else
                    {
                        var sLabels = stations.Select(s => s.DisplayName).ToList();
                        builder.AddField("Station A", builder.AddDropdown(sLabels, stationAIdx, i => stationAIdx = i));
                        builder.AddField("Station B", builder.AddDropdown(sLabels, stationBIdx, i => stationBIdx = i));
                        builder.AddField("Wait until coaches full", builder.AddToggle(() => waitCoachesFull, v => waitCoachesFull = v));
                    }
                }
                else
                {
                    if (tracks.Count < 2)
                    {
                        builder.AddLabel("<color=#ff9090>Need at least 2 tracks.</color>");
                    }
                    else
                    {
                        var tLabels = tracks.Select(t => t.DisplayLabel).ToList();
                        builder.AddField("Work zone track", builder.AddDropdown(tLabels, trackAIdx, i => trackAIdx = i));
                        builder.AddField("Supply loader", builder.AddDropdown(tLabels, trackBIdx, i => trackBIdx = i));
                        builder.AddField("Maintain to class", builder.AddDropdown(["Keep current", "Class 1", "Class 2", "Class 3", "Class 4", "Class 5"], mowClass, i => mowClass = i));
                    }
                }

                if (refuelStops.Count > 0)
                {
                    builder.AddField("Add <50% refuel stop", builder.AddToggle(() => includeRefuel, v => { includeRefuel = v; builder.Rebuild(); }));
                    if (includeRefuel)
                    {
                        builder.AddField("Fuel loader", builder.AddDropdown(refuelStops.Select(r => r.Label).ToList(), refuelIdx, i => refuelIdx = i));
                    }
                }

                builder.AddField("Repeat loop", builder.AddToggle(() => repeatLoop, v => repeatLoop = v));
                builder.Spacer(12f);

                builder.AlertButtons(btns =>
                {
                    btns.AddButtonMedium("Cancel", dismiss);
                    btns.AddButtonMedium("Build Queue", () =>
                    {
                        List<ManagedWaypoint> built = [];
                        LocoPriority? prio = null;

                        if (jobType == 0 && tracks.Count >= 2)
                        {
                            var loadT = tracks[trackAIdx];
                            var unloadT = tracks[trackBIdx];
                            Location loadLoc = WaybillDeliveryService.PickFarEndTarget(loco, loadT.Spans, out _);
                            Location unloadLoc = WaybillDeliveryService.PickFarEndTarget(loco, unloadT.Spans, out _);
                            if (loadLoc.IsValid && unloadLoc.IsValid)
                            {
                                var wpLoad = new ManagedWaypoint(loco, new global::Model.AI.OrderWaypoint(Graph.LocationToString(loadLoc), null))
                                {
                                    Name = $"Load at {loadT.DisplayName}",
                                    StopAtWaypoint = true,
                                    WillWait = true,
                                    WaitMode = ManagedWaypoint.WaitType.CarsLoaded,
                                    SmartDeadEndEntrance = loadT.IsDeadEnd
                                };
                                var wpUnload = new ManagedWaypoint(loco, new global::Model.AI.OrderWaypoint(Graph.LocationToString(unloadLoc), null))
                                {
                                    Name = $"Unload at {unloadT.DisplayName}",
                                    StopAtWaypoint = true,
                                    WillWait = true,
                                    WaitMode = ManagedWaypoint.WaitType.CarsUnloaded,
                                    SmartDeadEndEntrance = unloadT.IsDeadEnd
                                };
                                built.Add(wpLoad);
                                built.Add(wpUnload);
                                prio = LocoPriority.Manifest;
                            }
                        }
                        else if (jobType == 1 && stations.Count >= 2)
                        {
                            foreach (var st in new[] { stations[stationAIdx], stations[stationBIdx] })
                            {
                                Location loc = PassengerService.GetFallbackStopLocation(st);
                                if (!loc.IsValid) continue;
                                var wpSt = new ManagedWaypoint(loco, new global::Model.AI.OrderWaypoint(Graph.LocationToString(loc), null))
                                {
                                    StationId = st.identifier,
                                    StopAtWaypoint = true,
                                    WillWait = waitCoachesFull,
                                    WaitMode = ManagedWaypoint.WaitType.CoachesFull
                                };
                                built.Add(wpSt);
                            }
                            prio = LocoPriority.Express;
                        }
                        else if (jobType == 2 && tracks.Count >= 2)
                        {
                            var workT = tracks[trackAIdx];
                            var supplyT = tracks[trackBIdx];
                            Location workLoc = WaybillDeliveryService.PickFarEndTarget(loco, workT.Spans, out _);
                            Location supplyLoc = WaybillDeliveryService.PickFarEndTarget(loco, supplyT.Spans, out _);
                            if (workLoc.IsValid && supplyLoc.IsValid)
                            {
                                var wpWork = new ManagedWaypoint(loco, new global::Model.AI.OrderWaypoint(Graph.LocationToString(workLoc), null))
                                {
                                    Name = $"MoW work at {workT.DisplayName}",
                                    StopAtWaypoint = true,
                                    MowAction = ManagedWaypoint.MowWorkCarAction.Enable,
                                    MowMaintainToClass = mowClass,
                                    WillWait = true,
                                    WaitMode = ManagedWaypoint.WaitType.MowWorkDone,
                                    MowContinueIfOutOfMaterials = true
                                };
                                var wpSupply = new ManagedWaypoint(loco, new global::Model.AI.OrderWaypoint(Graph.LocationToString(supplyLoc), null))
                                {
                                    Name = $"Reload MoW at {supplyT.DisplayName}",
                                    StopAtWaypoint = true,
                                    MowAction = ManagedWaypoint.MowWorkCarAction.Disable,
                                    WillWait = true,
                                    WaitMode = ManagedWaypoint.WaitType.CarsLoaded,
                                    SmartDeadEndEntrance = supplyT.IsDeadEnd
                                };
                                built.Add(wpWork);
                                built.Add(wpSupply);
                                prio = LocoPriority.Local;
                            }
                        }

                        if (includeRefuel && refuelStops.Count > 0 && refuelIdx < refuelStops.Count)
                        {
                            var r = refuelStops[refuelIdx];
                            // For steam engines choosing a coal loader with a water spout nearby, queue Coal first then Water
                            if (loco.CarType.IsLocomotiveSteam
                                && string.Equals(r.LoadId, RefuelService.CoalLoadId, StringComparison.OrdinalIgnoreCase)
                                && RefuelService.TryFindCoalAndWaterPair(refuelStops, r, out var coalS, out var waterS)
                                && Vector3.Distance(coalS.GamePoint, waterS.GamePoint) <= 200f)
                            {
                                foreach (var stopOpt in new[] { coalS, waterS })
                                {
                                    built.Add(new ManagedWaypoint(loco, new global::Model.AI.OrderWaypoint(Graph.LocationToString(stopOpt.TrackLocation.Clamped()), null))
                                    {
                                        SerializableRefuelPoint = new SerializableVector3(stopOpt.GamePoint.x, stopOpt.GamePoint.y, stopOpt.GamePoint.z),
                                        RefuelIndustryId = stopOpt.IndustryId,
                                        RefuelLoaderRegisteredId = stopOpt.LoaderRegisteredId,
                                        RefuelLoadId = stopOpt.LoadId,
                                        WillRefuel = true,
                                        RefuelBelowPercent = 50,
                                        StopAtWaypoint = true
                                    });
                                }
                            }
                            else
                            {
                                built.Add(new ManagedWaypoint(loco, new global::Model.AI.OrderWaypoint(Graph.LocationToString(r.TrackLocation.Clamped()), null))
                                {
                                    SerializableRefuelPoint = new SerializableVector3(r.GamePoint.x, r.GamePoint.y, r.GamePoint.z),
                                    RefuelIndustryId = r.IndustryId,
                                    RefuelLoaderRegisteredId = r.LoaderRegisteredId,
                                    RefuelLoadId = r.LoadId,
                                    WillRefuel = true,
                                    RefuelBelowPercent = 50,
                                    StopAtWaypoint = true
                                });
                            }
                        }

                        if (built.Count == 0)
                        {
                            Toast.Present("Couldn't build job with the selected tracks.");
                            return;
                        }

                        WaypointQueueController.Shared.AddQuickJobWaypoints(loco, built, repeatLoop, prio);
                        Toast.Present($"Built {built.Count}-step job for {loco.Ident}.");
                        dismiss();
                    });
                });
            }, false, 620);
        }

        private static bool HasReconnectTargets(LocoWaypointState state)
        {
            if (state == null) return false;
            if (!string.IsNullOrEmpty(state.LastLeftCarId)) return true;
            if (state.Waypoints != null && state.Waypoints.Any(w => w != null && (w.HasAnyUncouplingOrders || w.HasAnyPostCouplingCutOrders)))
                return true;
            return false;
        }

        private void PresentAddReconnectModal(BaseLocomotive loco)
        {
            if (loco == null || ModStateManager.Shared == null) return;
            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            List<string> labels = [];
            List<string> wpIds = [];

            if (state?.Waypoints != null)
            {
                for (int i = 0; i < state.Waypoints.Count; i++)
                {
                    ManagedWaypoint wp = state.Waypoints[i];
                    if (wp == null || (!wp.HasAnyUncouplingOrders && !wp.HasAnyPostCouplingCutOrders))
                        continue;
                    string desc = !string.IsNullOrEmpty(wp.Name) ? wp.Name : WaypointDescriber.Describe(wp);
                    labels.Add($"Cars left by Waypoint #{i + 1} ({desc})");
                    wpIds.Add(wp.Id);
                }
            }

            if (!string.IsNullOrEmpty(state?.LastLeftCarId) && TrainController.Shared != null
                && TrainController.Shared.TryGetCarForId(state.LastLeftCarId, out Car lastCar) && lastCar != null)
            {
                labels.Add($"Last cut left by this train ({lastCar.Ident})");
                wpIds.Add("");
            }
            else if (labels.Count > 0)
            {
                labels.Add("Whichever cut this train leaves last");
                wpIds.Add("");
            }

            if (labels.Count == 0)
            {
                Toast.Present("Add an uncoupling step first so there is a cut to reconnect to.");
                return;
            }

            int selectedIdx = 0;
            int cutEndIdx = 0;
            int trainEndIdx = 0;
            List<string> cutEndOptions = ["Auto (nearest)", "Same end (where cut)", "Opposite end (far end)"];
            List<string> trainEndOptions = ["Auto (nearest)", "Front of train", "Rear of train"];

            ModalAlertController.Present((UIPanelBuilder builder, Action dismiss) =>
            {
                builder.FieldLabelWidth = 100f;
                builder.AddLabel($"Reconnect to earlier cut — {loco.Ident}", t =>
                {
                    t.fontSize = 20f;
                    t.horizontalAlignment = HorizontalAlignmentOptions.Center;
                });
                builder.Spacer(8f);
                builder.AddField("Reconnect to", builder.AddDropdown(labels, selectedIdx, i => selectedIdx = i));
                builder.AddField("Cut end", builder.AddDropdown(cutEndOptions, cutEndIdx, i => cutEndIdx = i));
                builder.AddField("Train end", builder.AddDropdown(trainEndOptions, trainEndIdx, i => trainEndIdx = i));
                builder.AddLabel("<size=82%><color=#9a9a9a>Adds a direct couple-back order with air connected and handbrakes released — no track click or car name needed. Survives saved routes and Copy/Paste.</color></size>");
                builder.Spacer(12f);

                builder.AlertButtons(btns =>
                {
                    btns.AddButtonMedium("Cancel", dismiss);
                    btns.AddButtonMedium("Add Reconnect", () =>
                    {
                        if (selectedIdx < 0 || selectedIdx >= wpIds.Count) return;
                        WaypointQueueController.Shared.AddReconnectWaypoint(
                            loco,
                            wpIds[selectedIdx],
                            (ManagedWaypoint.ReconnectCutEnd)cutEndIdx,
                            (ManagedWaypoint.ReconnectTrainEnd)trainEndIdx);
                        dismiss();
                    });
                });
            }, false, 600);
        }

        private void PresentAddInPlaceActionModal(BaseLocomotive loco, string beforeWaypointId = null)
        {
            if (loco == null) return;

            void AddAndExpand(Action<ManagedWaypoint> configure, bool pauseIfFirst, bool autoExpand, string toastIfPaused = null)
            {
                ManagedWaypoint added = WaypointQueueController.Shared.AddInPlaceWaypoint(loco, configure, pauseIfFirst, beforeWaypointId);
                if (added != null && autoExpand)
                {
                    _expandedWaypointIds.Add(added.Id);
                    _collapsedWaypointIds.Remove(added.Id);
                    RebuildWithScroll();
                }
                if (added != null && !string.IsNullOrEmpty(toastIfPaused))
                {
                    var st = ModStateManager.Shared?.GetLocoWaypointState(loco.id);
                    if (st != null && st.IsPaused)
                    {
                        Toast.Present(toastIfPaused);
                    }
                }
            }

            string title = string.IsNullOrEmpty(beforeWaypointId)
                ? $"Action at current position — {loco.Ident}"
                : $"Insert action here — {loco.Ident}";

            ModalAlertController.Present((UIPanelBuilder builder, Action dismiss) =>
            {
                builder.AddLabel(title, t =>
                {
                    t.fontSize = 20f;
                    t.horizontalAlignment = HorizontalAlignmentOptions.Center;
                });
                builder.Spacer(6f);
                builder.AddLabel("<size=85%><color=#b0b0b0>Executes right where the train stands (or where the previous step stops) — no track waypoint needed.</color></size>");
                builder.Spacer(8f);

                builder.HStack(row =>
                {
                    row.AddButtonMedium("Cut / uncouple cars here", () =>
                    {
                        dismiss();
                        AddAndExpand(wp =>
                        {
                            wp.UncouplingMode = (ManagedWaypoint.UncoupleMode)ModLocator.Settings.DefaultUncouplingMode;
                            if (wp.UncouplingMode == ManagedWaypoint.UncoupleMode.None)
                                wp.UncouplingMode = ManagedWaypoint.UncoupleMode.ByCount;
                            if (wp.UncouplingMode == ManagedWaypoint.UncoupleMode.ByCount && wp.NumberOfCarsToCut <= 0)
                                wp.NumberOfCarsToCut = 1;
                        }, pauseIfFirst: true, autoExpand: true, toastIfPaused: "Added in-place cut (paused — choose cars to cut, then click Start).");
                    }).Width(256f);
                    row.Spacer(6f);
                    row.AddButtonMedium("Run around cars here", () =>
                    {
                        dismiss();
                        AddAndExpand(wp =>
                        {
                            wp.RunAroundMode = ManagedWaypoint.RunAroundSide.Auto;
                        }, pauseIfFirst: false, autoExpand: false);
                    }).Width(256f);
                });

                builder.Spacer(6f);
                builder.HStack(row =>
                {
                    row.AddButtonMedium("Cut all front cars here", () =>
                    {
                        dismiss();
                        AddAndExpand(wp =>
                        {
                            wp.UncouplingMode = ManagedWaypoint.UncoupleMode.AllFrontCars;
                        }, pauseIfFirst: false, autoExpand: false);
                    }).Width(256f);
                    row.Spacer(6f);
                    row.AddButtonMedium("Cut all rear cars here", () =>
                    {
                        dismiss();
                        AddAndExpand(wp =>
                        {
                            wp.UncouplingMode = ManagedWaypoint.UncoupleMode.AllRearCars;
                        }, pauseIfFirst: false, autoExpand: false);
                    }).Width(256f);
                });

                builder.Spacer(6f);
                builder.HStack(row =>
                {
                    row.AddButtonMedium("Wait until loaded here", () =>
                    {
                        dismiss();
                        AddAndExpand(wp =>
                        {
                            wp.WillWait = true;
                            wp.WaitMode = ManagedWaypoint.WaitType.CarsLoaded;
                        }, pauseIfFirst: false, autoExpand: false);
                    }).Width(256f);
                    row.Spacer(6f);
                    row.AddButtonMedium("Wait until unloaded here", () =>
                    {
                        dismiss();
                        AddAndExpand(wp =>
                        {
                            wp.WillWait = true;
                            wp.WaitMode = ManagedWaypoint.WaitType.CarsUnloaded;
                        }, pauseIfFirst: false, autoExpand: false);
                    }).Width(256f);
                });

                builder.Spacer(6f);
                builder.HStack(row =>
                {
                    row.AddButtonMedium("Wait here (configure…)", () =>
                    {
                        dismiss();
                        AddAndExpand(wp =>
                        {
                            wp.WillWait = true;
                            wp.WaitMode = ManagedWaypoint.WaitType.Duration;
                            wp.WaitForDurationMinutes = 10;
                        }, pauseIfFirst: true, autoExpand: true, toastIfPaused: "Added in-place wait (paused — configure wait mode, then click Start).");
                    }).Width(256f);
                    row.Spacer(6f);
                    row.AddButtonMedium("Enable MoW & work here", () =>
                    {
                        dismiss();
                        AddAndExpand(wp =>
                        {
                            wp.MowAction = ManagedWaypoint.MowWorkCarAction.Enable;
                            wp.WillWait = true;
                            wp.WaitMode = ManagedWaypoint.WaitType.MowWorkDone;
                            wp.MowContinueIfOutOfMaterials = true;
                        }, pauseIfFirst: false, autoExpand: false);
                    }).Width(256f);
                });

                builder.Spacer(6f);
                builder.AddButtonMedium("Blank action here (combine Cut / Wait / Couple / MoW / Speed)", () =>
                {
                    dismiss();
                    AddAndExpand(_ => { }, pauseIfFirst: true, autoExpand: true, toastIfPaused: "Added in-place step (paused — add actions, then click Start).");
                }).Width(518f);

                builder.Spacer(10f);
                builder.AlertButtons(btns =>
                {
                    btns.AddButtonMedium("Cancel", dismiss);
                });
            }, false, 560);
        }
    }
}
