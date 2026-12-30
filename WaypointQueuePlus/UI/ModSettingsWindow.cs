using System.Collections.Generic;
using System.Linq;
using UI;
using UI.Builder;
using UI.Common;
using UI.InputRebind;
using UI.Windows;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Utilities;
using WaypointQueue.Settings;

namespace WaypointQueue.UI
{
    public class ModSettingsWindow : MonoBehaviour
    {
        public string Identifier => "WaypointQueueSettings";

        protected string Title => "Waypoint Queue Plus Settings";
        public Vector2Int DefaultSize => new Vector2Int(800, 560);

        public WindowConfig Config => WindowConfig.Resizable(DefaultSize, DefaultSize);

        private HashSet<InputAction> _conflicts = [];

        private UIPanelBuilder _keybindBuilder;

        private UIPanelBuilder _builder;

        private InputAction[] RebindableActions => ModLocator.Settings.Input.GetRebindableActions();

        private WaypointQueueSettings Settings => ModLocator.Settings;

        private CustomWindow _customWindow;

        public void Register()
        {
            var windowDef = new CustomWindowDefinition
            {
                Title = Title,
                Identifier = Identifier,
                Config = Config,
                BuilderAction = BuildContent,
            };
            WindowManager.Shared.RegisterCustomWindow(windowDef);
        }

        protected void BuildContent(UIPanelBuilder builder)
        {
            _builder = builder;
            builder.VScrollView(builder =>
            {
                builder.FieldLabelWidth = 200f;
                builder.AddSection("Keybindings");
                BuildKeybindingSection(builder);

                builder.Spacer(16f);

                builder.AddSection("Waypoint list");
                BuildWaypointListSection(builder);
                builder.Spacer(16f);

                builder.AddSection("Routing & Conductor");
                BuildRoutingAndConductorSection(builder);
                builder.Spacer(16f);

                builder.AddSection("Brake system");
                BuildBrakeSystemSection(builder);

                builder.Spacer(16f);

                builder.AddSection("Coupling options");
                BuildCouplingBehaviorSection(builder);

                builder.Spacer(16f);

                builder.AddSection("Uncoupling options");
                BuildUncouplingBehaviorSection(builder);

                builder.Spacer(16f);

                builder.AddSection("Post-coupling cut options");
                BuildPostCouplingCutSection(builder);

                builder.Spacer(16f);

                builder.AddSection("Speed options");
                BuildSpeedOptionsSection(builder);

                builder.Spacer(16f);

                builder.AddSection("Experimental");
                BuildExperimentalOptionsSection(builder);

                builder.Spacer(16f);

                builder.AddSection("Diagnostics");
                BuildDiagnosticsOptionsSection(builder);

                builder.Spacer(16f);
                builder.AddSection("Reset");
                BuildResetToDefaultSection(builder);
            });
        }

        public void Toggle()
        {
            WindowManager.Shared.ToggleWindow(Identifier);

            if (_customWindow == null)
            {
                _customWindow = WindowManager.Shared.GetCustomWindow(Identifier);
            }
        }

        public void RebuildIfVisible()
        {
            if (!WindowManager.Shared.IsWindowOpen(Identifier))
                return;

            if (_customWindow == null)
            {
                _customWindow = WindowManager.Shared.GetCustomWindow(Identifier);
            }
            _customWindow?.Rebuild();
        }

        private void Save()
        {
            Settings.Save();
        }

        private void BuildResetToDefaultSection(UIPanelBuilder builder)
        {
            builder.AddButtonMedium("Reset to defaults", () =>
            {
                ModalAlertController.Present($"Are you sure you want to reset all Waypoint Queue Settings to default?", "This cannot be undone!", [(true, "Yes"), (false, "No")], b =>
                {
                    if (b)
                    {
                        ModLocator.Settings.ResetToDefaults();
                        _customWindow.Rebuild();
                    }
                });
            });
        }

        private void BuildWaypointListSection(UIPanelBuilder builder)
        {
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.DescribeUnnamedWaypoints, (bool val) =>
                {
                    Settings.DescribeUnnamedWaypoints = val;
                    Save();
                });
                row.Spacer(8f);
                row.AddLabel("Describe waypoints you haven't named, e.g. \"Couple with D&RGW 251\" or \"Stop at Dillsboro Repair Track\"");
            });

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.CompactWaypointCards, (bool val) =>
                {
                    Settings.CompactWaypointCards = val;
                    Save();
                    WaypointWindow.Shared?.RebuildIfVisible();
                });
                row.Spacer(8f);
                row.AddLabel("Compact waypoint cards (collapse queued waypoints #2+ to a summary line until expanded)");
            });

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.ShowAllWaypointFields, (bool val) =>
                {
                    Settings.ShowAllWaypointFields = val;
                    Save();
                    WaypointWindow.Shared?.RebuildIfVisible();
                });
                row.Spacer(8f);
                row.AddLabel("Classic expanded cards (show all waypoint toggles instead of compact + Action chips)");
            });

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.StartPausedWhenWindowOpen, (bool val) =>
                {
                    Settings.StartPausedWhenWindowOpen = val;
                    Save();
                });
                row.Spacer(8f);
                row.AddLabel("Plan before moving (start new queues paused when adding waypoints while the Waypoints window is open)");
            });

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.ShowQueuedWaypointMarkers, (bool val) =>
                {
                    Settings.ShowQueuedWaypointMarkers = val;
                    Save();
                    QueueOverlayController.Shared?.Refresh();
                });
                row.Spacer(8f);
                row.AddLabel("Highlight queued waypoint locations on the track for the selected locomotive (shown only when Tab display is on)");
            });

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.ShowMapWaypointIndicators, (bool val) =>
                {
                    Settings.ShowMapWaypointIndicators = val;
                    Save();
                    MapWaypointIndicators.Shared?.Refresh();
                });
                row.Spacer(8f);
                row.AddLabel("Show numbered waypoint markers on the Map for the selected locomotive");
            });

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.ShowMapOrderLine, (bool val) =>
                {
                    Settings.ShowMapOrderLine = val;
                    Save();
                    MapWaypointIndicators.Shared?.Refresh();
                });
                row.Spacer(8f);
                row.AddLabel("Draw connecting order line between map waypoint markers");
            });

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.ShowConsistForecastStrip, (bool val) =>
                {
                    Settings.ShowConsistForecastStrip = val;
                    Save();
                    WaypointWindow.Shared?.RebuildIfVisible();
                });
                row.Spacer(8f);
                row.AddLabel("Show visual before -> after consist silhouette strips on coupling/cutting cards");
            });

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.EnablePickerLengthForecast, (bool val) =>
                {
                    Settings.EnablePickerLengthForecast = val;
                    Save();
                });
                row.Spacer(8f);
                row.AddLabel("Preview projected future consist length in the waypoint picker while Waypoints window is open");
            });
        }

        private void BuildRoutingAndConductorSection(UIPanelBuilder builder)
        {
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.SmartDetourReroute, (bool val) =>
                {
                    Settings.SmartDetourReroute = val;
                    Save();
                });
                row.Spacer(8f);
                row.AddLabel("Smart detour auto-reroute: if AE plans reversals around a moving train, reroute once the direct track clears");
            });

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.StopButtonPausesQueue, (bool val) =>
                {
                    Settings.StopButtonPausesQueue = val;
                    Save();
                });
                row.Spacer(8f);
                row.AddLabel("Clicking Stop pauses the queue instead of deleting the active waypoint");
            });

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.YieldToConductorByDefault, (bool val) =>
                {
                    Settings.YieldToConductorByDefault = val;
                    Save();
                });
                row.Spacer(8f);
                row.AddLabel("Yield to oncoming Conductor passenger trains in passing sidings by default");
            });

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.SmartSignalsByDefault, (bool val) =>
                {
                    Settings.SmartSignalsByDefault = val;
                    Save();
                });
                row.Spacer(8f);
                row.AddLabel("Smart ABS signals by default: pass red ABS interlocking signals when clear (never in CTC)");
            });

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.EnableWqpPriorityMeets, (bool val) =>
                {
                    Settings.EnableWqpPriorityMeets = val;
                    Save();
                });
                row.Spacer(8f);
                row.AddLabel("Priority WQP auto-meets: lower-priority WQP trains yield in passing sidings to oncoming higher-priority WQP trains");
            });

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.EnableStuckTrainWatchdog, (bool val) =>
                {
                    Settings.EnableStuckTrainWatchdog = val;
                    Save();
                });
                row.Spacer(8f);
                row.AddLabel("Stuck-train watchdog: flag [STUCK] and notify if a moving WQP train sits at 0 mph too long");
            });

            if (Settings.EnableStuckTrainWatchdog)
            {
                builder.Spacer(4f);
                builder.AddLabel("Stuck-train watchdog timeout (game minutes at 0 mph)");
                builder.AddSliderQuantized(
                    () => Settings.StuckTrainMinutes,
                    () => $"{Settings.StuckTrainMinutes} min",
                    val => { Settings.StuckTrainMinutes = (int)val; Save(); },
                    increment: 2, minValue: 2, maxValue: 30);
            }

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.AutoDimHeadlightsWhenWaiting, (bool val) =>
                {
                    Settings.AutoDimHeadlightsWhenWaiting = val;
                    Save();
                });
                row.Spacer(8f);
                row.AddLabel("Auto-dim/off locomotive headlights during extended waits (30+ min / overnight) and restore when moving");
            });

            builder.Spacer(12f);
            builder.AddLabel("Default target brake pipe pressure (psi) for \"Wait until brake pipe charged\"");
            builder.AddSliderQuantized(
                () => Settings.DefaultTargetBrakePipePsi,
                () => $"{Settings.DefaultTargetBrakePipePsi} psi",
                val => { Settings.DefaultTargetBrakePipePsi = (int)val; Save(); },
                increment: 5, minValue: 45, maxValue: 85);

            builder.Spacer(12f);
            builder.AddLabel("Wait until loaded/unloaded/repaired stall timeout (0 = wait indefinitely)");
            builder.AddSliderQuantized(
                () => Settings.LoadWaitStallTimeoutHours,
                () => Settings.LoadWaitStallTimeoutHours <= 0 ? "Never (wait forever)" : $"{Settings.LoadWaitStallTimeoutHours} game hrs",
                val => { Settings.LoadWaitStallTimeoutHours = (int)val; Save(); WaypointWindow.Shared?.RebuildIfVisible(); },
                increment: 2, minValue: 0, maxValue: 24);

            builder.Spacer(12f);
            builder.AddLabel("No-waybill load/unload grace time for MoW / unassigned cars (0 = wait forever)");
            builder.AddSliderQuantized(
                () => Settings.NoWaybillGraceMinutes,
                () => Settings.NoWaybillGraceMinutes <= 0 ? "Never (wait forever)" : $"{Settings.NoWaybillGraceMinutes} game min",
                val => { Settings.NoWaybillGraceMinutes = (int)val; Save(); WaypointWindow.Shared?.RebuildIfVisible(); },
                increment: 10, minValue: 0, maxValue: 120);
        }

        private void BuildBrakeSystemSection(UIPanelBuilder builder)
        {
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.ConnectAirByDefault, (bool val) =>
                {
                    Settings.ConnectAirByDefault = val;
                    Save();
                });
                row.Spacer(8f);
                row.AddLabel("Connect air by default when coupling");
            });

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.ReleaseHandbrakesByDefault, (bool val) =>
                {
                    Settings.ReleaseHandbrakesByDefault = val;
                    Save();
                });
                row.Spacer(8f);
                row.AddLabel("Release handbrakes by default when coupling");
            });

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.BleedAirByDefault, val =>
                {
                    Settings.BleedAirByDefault = val;
                    Save();
                });
                row.Spacer(8f);
                row.AddLabel("Bleed air cylinders by default when uncoupling");
            });

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.DoNotBottleAir, val =>
                {
                    Settings.DoNotBottleAir = val;
                    Save();
                });
                row.Spacer(8f);
                row.AddLabel("Leave anglecock open by default after cutting cars (do not bottle air)");
            });

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.UncheckAirAndBrakesForKick, val => { Settings.UncheckAirAndBrakesForKick = val; Save(); });
                row.Spacer(8f);
                row.AddLabel("Kick button unchecks bleeding air and applying handbrakes on uncouple");
            });

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.ApplyHandbrakesByDefault, val => { Settings.ApplyHandbrakesByDefault = val; Save(); });
                row.Spacer(8f);
                row.AddLabel("Apply handbrakes by default when uncoupling");
            });

            builder.Spacer(16f);
            builder.AddLabel("Percentage of uncoupled cars to set handbrakes on");
            builder.AddSliderQuantized(
                    () => Settings.HandbrakePercentOnUncouple * 100,
                    () => $"{Settings.HandbrakePercentOnUncouple * 100}%",
                    val => { Settings.HandbrakePercentOnUncouple = val / 100; Save(); },
                    increment: 1, minValue: 0, maxValue: 100
                );

            builder.Spacer(16f);
            builder.AddLabel("Mandatory minimum handbrakes to set regardless of cut length");
            builder.AddSliderQuantized(
                    () => Settings.MinimumHandbrakesOnUncouple,
                    () => $"{Settings.MinimumHandbrakesOnUncouple}",
                    val => { Settings.MinimumHandbrakesOnUncouple = (int)val; Save(); },
                    increment: 1, minValue: 0, maxValue: 20
                );
        }

        private void BuildCouplingBehaviorSection(UIPanelBuilder builder)
        {
            builder.AddLabel("Distance to search for nearby coupling, measured in car lengths");
            builder.AddSliderQuantized(
                () => Settings.NearbyCouplingSearchDistanceInCarLengths,
                () => Settings.NearbyCouplingSearchDistanceInCarLengths.ToString(),
                (float val) =>
                {
                    Settings.NearbyCouplingSearchDistanceInCarLengths = val;
                    Save();
                },
                increment: 1, minValue: 1, maxValue: 100);

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddLabel("Default coupling mode");
                row.Spacer(8f);
                row.AddDropdown(["Nearest car", "Specific car"], (int)Settings.DefaultCouplingSearchMode, (int val) =>
                {
                    // + 1 for correct enum
                    Settings.DefaultCouplingSearchMode = (WaypointQueueSettings.CoupleSearchModeDefaultOptions)val + 1;
                    Save();
                }).FlexibleWidth();
            });
        }

        private void BuildUncouplingBehaviorSection(UIPanelBuilder builder)
        {
            builder.HStack(row =>
            {
                row.AddLabel("Default uncoupling mode");
                row.Spacer(8f);
                row.AddDropdown(["By count", "By destination area", "By destination industry", "By destination track", "By specific car", "All except locomotives"], (int)Settings.DefaultUncouplingMode, (int val) =>
                {
                    // + 1 for correct enum
                    Settings.DefaultUncouplingMode = (WaypointQueueSettings.UncoupleModeDefaultOptions)val + 1;
                    Save();
                }).FlexibleWidth();
            });
            builder.Spacer(16f);

            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.PreventTenderUncoupling, (bool val) =>
                {
                    Settings.PreventTenderUncoupling = val;
                    Save();
                });
                row.Spacer(8f);
                row.AddLabel("Prevent tenders being uncoupled from locomotive");
            });
            builder.Spacer(16f);


            builder.AddLabel("Max seconds to wait for train to fully stop before uncoupling");
            builder.Spacer(8f);
            builder.AddSliderQuantized(
                () => Settings.WaitBeforeCuttingTimeout,
                () => Settings.WaitBeforeCuttingTimeout.ToString(),
                (float val) => { Settings.WaitBeforeCuttingTimeout = val; Save(); },
                increment: 1, minValue: 5, maxValue: 120);

            builder.Spacer(8f);
            builder.AddLabel("Trains will wait to uncouple until the consist is considered at fully rest or until this many seconds have passed, whichever happens sooner. If you are encountering trains unexpectedly re-coupling after being uncoupled, it is recommended to increase this timeout value.");

            builder.Spacer(16f);
        }

        private void BuildPostCouplingCutSection(UIPanelBuilder builder)
        {
            builder.HStack(row =>
            {
                row.AddLabel("Default post-coupling cut mode");
                row.Spacer(8f);
                row.AddDropdown(["Pickup", "Dropoff"], (int)Settings.DefaultPostCouplingCutMode, (int val) =>
                {
                    // enum starts at 0 so no + 1
                    Settings.DefaultPostCouplingCutMode = (WaypointQueueSettings.PostCoupleCutModeDefaultOptions)val;
                    Save();
                }).FlexibleWidth();
            });

            builder.Spacer(8f);
            builder.HStack(row =>
            {
                row.AddLabel("Default uncoupling mode when performing post-coupling cuts");
                row.Spacer(8f);
                row.AddDropdown(["By count", "By destination area", "By destination industry", "By destination track", "By specific car", "All except locomotives"], (int)Settings.DefaultPostCouplingCutUncouplingMode, (int val) =>
                {
                    // + 1 for correct enum
                    Settings.DefaultPostCouplingCutUncouplingMode = (WaypointQueueSettings.UncoupleModeDefaultOptions)val + 1;
                    Save();
                }).FlexibleWidth();
            });
        }

        private void BuildSpeedOptionsSection(UIPanelBuilder builder)
        {
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.DoNotLimitPassingSpeedDefault, (bool val) =>
                {
                    Settings.DoNotLimitPassingSpeedDefault = val;
                    Save();
                });
                row.Spacer(8f);
                row.AddLabel("Do not automatically set passing speed limit when not stopping at waypoint");
            });

            builder.Spacer(16f);
            builder.AddLabel("Passing speed for kicking cars");
            builder.Spacer(8f);
            builder.AddSliderQuantized(
                () => Settings.PassingSpeedForKickingCars,
                () => $"{Settings.PassingSpeedForKickingCars} mph",
                (float val) => { Settings.PassingSpeedForKickingCars = (int)val; Save(); },
                increment: 1, minValue: 0, maxValue: 100);
        }

        private void BuildExperimentalOptionsSection(UIPanelBuilder builder)
        {
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.EnableWaypointOrientationFeature, (bool val) =>
                {
                    Settings.EnableWaypointOrientationFeature = val;
                    Save();
                });
                row.Spacer(8f);
                row.AddLabel("Enable support for the base game's new AE waypoint orientation and direction feature.");
            });
        }

        private void BuildDiagnosticsOptionsSection(UIPanelBuilder builder)
        {
            builder.Spacer(16f);
            builder.HStack(row =>
            {
                row.AddToggle(() => Settings.EnableVerboseLogging, (bool val) =>
                {
                    Settings.EnableVerboseLogging = val;
                    Save();
                });
                row.Spacer(8f);
                row.AddLabel("Enable verbose logging.");
            });
        }

        private void BuildKeybindingSection(UIPanelBuilder builder)
        {
            HashSet<InputAction> conflicts = FindConflicts(RebindableActions);
            _conflicts = conflicts;
            _keybindBuilder = builder;

            InputAction[] readonlyArray = RebindableActions;
            foreach (var inputAction in readonlyArray)
            {
                builder.AddInputBindingControl(inputAction, conflicts.Contains(inputAction), DidRebind);
            }

            builder.AddField("Use legacy hotkey options", builder.AddToggle(() => Settings.UseLegacyHotkeyOptions, (bool val) =>
            {
                Settings.UseLegacyHotkeyOptions = val;
                if (val)
                {
                    Settings.Input.EnableLegacyHotkeys();
                }
                else
                {
                    Settings.Input.EnableShortcutHotkeys();
                }
                Save();
                _customWindow?.Rebuild();
                ModLocator.Loader.KeybindingsWindow?.RebuildIfVisible();
            }));
        }

        private void DidRebind()
        {
            Save();
            if (!FindConflicts(RebindableActions).SetEquals(_conflicts))
            {
                ModLocator.Loader.LogDebug("Conflicts changed, rebuilding");
                _keybindBuilder.Rebuild();
            }
            ModLocator.Loader.KeybindingsWindow?.RebuildIfVisible();
        }

        internal static HashSet<InputAction> FindConflicts(IEnumerable<InputAction> actions)
        {
            HashSet<InputAction> hashSet = new HashSet<InputAction>();
            GameInput shared = GameInput.Shared;
            foreach (IGrouping<string, InputAction> item in actions.Where((InputAction a) => a.bindings.Count > 0).GroupBy(UniquingKey))
            {
                InputAction[] array = item.ToArray();
                for (int i = 0; i < array.Length; i++)
                {
                    for (int j = i + 1; j < array.Length; j++)
                    {
                        if (shared.CanConflictWith(array[i], array[j]))
                        {
                            hashSet.Add(array[i]);
                            hashSet.Add(array[j]);
                        }
                    }
                }
            }

            return hashSet;
            static string UniquingKey(InputAction action)
            {
                ReadOnlyArray<InputBinding> bindings = action.bindings;
                List<string> list = new List<string>();
                for (int num = 0; num < bindings.Count; num = BindingChord.GroupEnd(bindings, num))
                {
                    list.Add(BindingChord.Signature(bindings, num));
                }

                return string.Join(" ", list);
            }
        }
    }
}
