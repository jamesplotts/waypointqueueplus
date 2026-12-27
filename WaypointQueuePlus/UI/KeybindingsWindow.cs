using System.Collections.Generic;
using UI.Builder;
using UI.Common;
using UI.Windows;
using UnityEngine;
using UnityEngine.InputSystem;
using WaypointQueue.Settings;

namespace WaypointQueue.UI
{
    public class KeybindingsWindow : MonoBehaviour
    {
        public string Identifier => "WaypointQueueKeybindings";

        protected string Title => "Waypoint Queue Plus — Key Bindings";
        public Vector2Int DefaultSize => new Vector2Int(520, 560);
        public Vector2Int MinSize => new Vector2Int(420, 380);

        public WindowConfig Config => WindowConfig.Resizable(DefaultSize, MinSize);

        private HashSet<InputAction> _conflicts = [];
        private CustomWindow _customWindow;

        private InputAction[] RebindableActions => ModLocator.Settings.Input.GetRebindableActions();
        private WaypointQueueSettings Settings => ModLocator.Settings;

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

        public void Toggle()
        {
            WindowManager.Shared.ToggleWindow(Identifier);
            CaptureCustomWindow();
        }

        public void RebuildIfVisible()
        {
            if (!WindowManager.Shared.IsWindowOpen(Identifier))
                return;

            CaptureCustomWindow();
            _customWindow?.Rebuild();
        }

        private void CaptureCustomWindow()
        {
            if (_customWindow == null)
            {
                _customWindow = WindowManager.Shared.GetCustomWindow(Identifier);
            }
        }

        private void BuildContent(UIPanelBuilder builder)
        {
            CaptureCustomWindow();
            builder.VScrollView(scroll =>
            {
                scroll.FieldLabelWidth = 210f;

                scroll.AddSection("Hotkeys (click any binding to change)");

                string modeSummary = Settings.UseLegacyHotkeyOptions
                    ? "Legacy mode: plain click replaces the queue; hold a modifier to append, replace #1, or insert next."
                    : "Shortcut mode: plain click appends to the queue; hold a modifier while placing to set quick orders.";
                scroll.AddLabel($"<size=88%><color=#b8b8b8>{modeSummary}</color></size>");
                scroll.Spacer(6f);

                HashSet<InputAction> conflicts = ModSettingsWindow.FindConflicts(RebindableActions);
                _conflicts = conflicts;

                foreach (var inputAction in RebindableActions)
                {
                    scroll.AddInputBindingControl(inputAction, conflicts.Contains(inputAction), DidRebind);
                    string desc = GetActionDescription(inputAction.name);
                    if (!string.IsNullOrEmpty(desc))
                    {
                        scroll.AddLabel($"<size=82%><color=#9a9a9a>{desc}</color></size>");
                    }
                    scroll.Spacer(4f);
                }

                scroll.Spacer(6f);
                scroll.AddField("Use legacy hotkey options", scroll.AddToggle(() => Settings.UseLegacyHotkeyOptions, (bool val) =>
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
                    Settings.Save();
                    _customWindow?.Rebuild();
                    ModLocator.Loader.ModSettingsWindow?.RebuildIfVisible();
                }));

                scroll.Spacer(12f);
                scroll.AddSection("Built-in Shortcuts & Tips");

                AddShortcutRow(scroll, "Space (placing/adjusting)", "Cycle arrival orientation / pose.");
                AddShortcutRow(scroll, "Shift + Click Set Waypoint", "Reroute the active waypoint (vanilla AE).");
                AddShortcutRow(scroll, "Click Map waypoint pin", "Jump camera to that waypoint.");
                AddShortcutRow(scroll, "Shift + Click Map pin", "Open Waypoints window and expand that waypoint.");
                AddShortcutRow(scroll, "Shift / Ctrl + Click ▲ / ▼", "Move waypoint to the top or bottom of the queue.");
                AddShortcutRow(scroll, "Shift + Click + / -", "Step speed or car count by 5 instead of 1.");
                AddShortcutRow(scroll, "Ctrl + Click + / -", "Step speed or car count by 10 instead of 1.");
                AddShortcutRow(scroll, "Esc (picking car / track)", "Cancel current selection.");

                scroll.Spacer(12f);
                scroll.AddHRule();
                scroll.Spacer(8f);
                scroll.HStack(row =>
                {
                    row.AddButtonCompact("Reset Key Bindings", () =>
                    {
                        ModalAlertController.Present(
                            "Reset Waypoint Queue Plus key bindings?",
                            "This restores all Waypoint Queue Plus hotkeys to their defaults without changing your other settings.",
                            [(true, "Reset"), (false, "Cancel")],
                            confirmed =>
                            {
                                if (confirmed)
                                {
                                    Settings.ResetInputBindingsToDefaults();
                                    _customWindow?.Rebuild();
                                    ModLocator.Loader.ModSettingsWindow?.RebuildIfVisible();
                                }
                            });
                    });
                    row.Spacer();
                    row.AddButtonCompact("Full Settings...", () => ModLocator.Loader.ModSettingsWindow.Toggle());
                });
            });
        }

        private static void AddShortcutRow(UIPanelBuilder builder, string keys, string description)
        {
            builder.AddField(keys, builder.AddLabel($"<size=88%><color=#c8c8c8>{description}</color></size>"));
        }

        private static string GetActionDescription(string actionName)
        {
            return actionName switch
            {
                "CoupleToNearestShortcut" => "Hold while placing a waypoint to auto-couple to the nearest car.",
                "UncoupleShortcut" => "Hold while placing a waypoint to enable uncoupling on arrival.",
                "KickingShortcut" => "Hold while placing a waypoint to pass through and kick cars.",
                "AppendWaypointMode" => "Hold while placing a waypoint to append it to the end of the queue.",
                "ReplaceWaypointMode" => "Hold while placing a waypoint to replace only waypoint #1.",
                "InsertNextWaypointMode" => "Hold while placing a waypoint to insert right after waypoint #1.",
                "ToggleWaypointPanel" => "Show or hide the Waypoints window.",
                "ToggleRoutesPanel" => "Show or hide the Routes Manager window.",
                _ => "",
            };
        }

        private void DidRebind()
        {
            Settings.Save();
            HashSet<InputAction> newConflicts = ModSettingsWindow.FindConflicts(RebindableActions);
            if (!newConflicts.SetEquals(_conflicts))
            {
                _customWindow?.Rebuild();
            }
            ModLocator.Loader.ModSettingsWindow?.RebuildIfVisible();
        }
    }
}
