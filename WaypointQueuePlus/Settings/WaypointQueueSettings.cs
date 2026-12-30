using Game.HomeDirectory;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine.InputSystem;

namespace WaypointQueue.Settings
{
    [Serializable]
    public class WaypointQueueSettings
    {
        public int Version = 3;

        [NonSerialized]
        private static readonly string ModPreferencesDirectory = Path.Combine(UserPaths.RailroaderDirectory, "ModSettings");
        [NonSerialized]
        private static readonly string BindingsPath = Path.Combine(ModPreferencesDirectory, "jamesplotts-waypointqueueplus-inputbindings.json");
        [NonSerialized]
        private static readonly string SettingsPath = Path.Combine(ModPreferencesDirectory, "jamesplotts-waypointqueueplus-settings.json");

        [NonSerialized]
        private static readonly string LegacyWpqBindingsPath = Path.Combine(ModPreferencesDirectory, "princeofpluto-waypointqueue-inputbindings.json");
        [NonSerialized]
        private static readonly string LegacyWpqSettingsPath = Path.Combine(ModPreferencesDirectory, "princeofpluto-waypointqueue-settings.json");

        [NonSerialized]
        private static readonly string OldBindingsPath = Path.Combine(ModLocator.ModDirectory, "inputbindings.json");
        [NonSerialized]
        private static readonly string OldSettingsPath = Path.Combine(ModLocator.ModDirectory, "settings.json");

        [Serializable]
        internal struct InputBindingOverrideData
        {
            public string ActionName;
            public int BindingIndex;
            public string OverridePath;
        }

        [NonSerialized]
        public ModInputActions Input;

        public enum CoupleSearchModeDefaultOptions
        {
            Nearest = 1,
            BySpecificCar = 2,
        }

        public enum UncoupleModeDefaultOptions
        {
            ByCount = 1,
            ByDestinationArea = 2,
            ByDestinationIndustry = 3,
            ByDestinationTrack = 4,
            BySpecificCar = 5,
            AllExceptLocomotives = 6,
        }

        public enum PostCoupleCutModeDefaultOptions
        {
            Pickup = 0,
            Dropoff = 1,
        }

        // Show time info in dropdown for timetable train symbol
        public bool ShowTimeInTrainSymbolDropdown = true;

        // Describe unnamed waypoints in their header, e.g. "Couple with D&RGW 251"
        public bool DescribeUnnamedWaypoints = true;

        // Collapse queued waypoints into compact one-line summary cards by default
        public bool CompactWaypointCards = true;

        // Show all waypoint fields on expanded cards instead of clean progressive-disclosure action chips
        public bool ShowAllWaypointFields = false;

        // Start a new queue paused when adding the first waypoint while the Waypoints window is open
        public bool StartPausedWhenWindowOpen = false;

        // Highlight queued waypoint locations on the track for the selected locomotive
        public bool ShowQueuedWaypointMarkers = true;

        // Show numbered waypoint pins on the Map window for the selected locomotive
        public bool ShowMapWaypointIndicators = true;

        // Draw a straight connecting line between map waypoint pins (off by default)
        public bool ShowMapOrderLine = false;

        // Automatically reroute when an active route with reversals has a cleaner/direct path open up
        public bool SmartDetourReroute = true;

        // Clicking vanilla Stop pauses the queue instead of deleting waypoint #1
        public bool StopButtonPausesQueue = false;

        // Allow WQP freights to take a passing siding for oncoming Conductor passenger trains by default
        public bool YieldToConductorByDefault = true;

        // Automatically pass red ABS interlocking signals when the way ahead is clear of active trains (never in CTC mode)
        public bool SmartSignalsByDefault = false;

        // Show visual before -> after consist silhouette strips on coupling/cutting waypoint cards
        public bool ShowConsistForecastStrip = true;

        // Preview projected future consist length in the AE waypoint picker while the Waypoints window is open
        public bool EnablePickerLengthForecast = true;

        // Automatically yield lower-priority WQP trains into passing sidings for oncoming higher-priority WQP trains
        public bool EnableWqpPriorityMeets = true;

        // Flag active WQP trains that remain at 0 mph for too long while not intentionally waiting
        public bool EnableStuckTrainWatchdog = true;

        // Game minutes an active non-waiting WQP train may stand at 0 mph before flagging [STUCK]
        public int StuckTrainMinutes = 8;

        // Dim/extinguish locomotive headlights during extended waits and restore when moving
        public bool AutoDimHeadlightsWhenWaiting = false;

        // Default target brake-pipe pressure (psi) for "Wait until brake pipe charged"
        public int DefaultTargetBrakePipePsi = 65;

        // Game hours without progress before "Wait until loaded/unloaded/repaired" pauses with a stall error (0 = wait indefinitely)
        public int LoadWaitStallTimeoutHours = 0;

        // Game minutes to wait after cars with NO active waybill (e.g. MoW supply cars) physically reach full/empty (0 = wait indefinitely)
        public int NoWaybillGraceMinutes = 30;

        // Connect air by default when coupling
        public bool ConnectAirByDefault = true;

        // Release handbrakes by default when coupling
        public bool ReleaseHandbrakesByDefault = true;

        // Nearby coupling search distance in car lengths
        // DrawType.Slider, Precision = 0, Min = 1, Max = 100
        // Distance to search for nearby coupling. Measured in car lengths of about 40 ft each
        public float NearbyCouplingSearchDistanceInCarLengths = 10;

        public CoupleSearchModeDefaultOptions DefaultCouplingSearchMode = CoupleSearchModeDefaultOptions.Nearest;

        // Bleed air cylinders by default when uncoupling
        public bool BleedAirByDefault = true;

        // Leave anglecock open by default after cutting cars (do not bottle air)
        public bool DoNotBottleAir = false;

        //Apply handbrakes by default when uncoupling
        public bool ApplyHandbrakesByDefault = true;

        // Max seconds to wait for train to fully stop before uncoupling
        // DrawType.Slider, Precision = 0, Min = 5, Max = 120
        // Trains will wait to uncouple until the consist is considered at fully rest or until this many seconds have passed, whichever happens sooner
        // If you are encountering trains unexpectedly re-coupling after being uncoupled, it is recommended to increase this timeout value
        public float WaitBeforeCuttingTimeout = 15f;

        // Handbrake percentage
        // DrawType.Slider, Precision = 2, Min = 0, Max = 1
        // Handbrakes will be set on this percentage of uncoupled cars
        public float HandbrakePercentOnUncouple = 0.1f;

        // Handbrake minimum
        // At least this amount of handbrakes will always be set on uncoupled cars regardless of cut length
        public int MinimumHandbrakesOnUncouple = 2;

        public UncoupleModeDefaultOptions DefaultUncouplingMode = UncoupleModeDefaultOptions.ByCount;

        public PostCoupleCutModeDefaultOptions DefaultPostCouplingCutMode = PostCoupleCutModeDefaultOptions.Pickup;

        public UncoupleModeDefaultOptions DefaultPostCouplingCutUncouplingMode = UncoupleModeDefaultOptions.ByCount;

        public int PassingSpeedForKickingCars = 7;

        // Kick button unchecks bleeding air and applying handbrakes on uncouple
        public bool UncheckAirAndBrakesForKick = true;

        // Do not automatically set passing speed limit when not stopping at waypoint
        public bool DoNotLimitPassingSpeedDefault = true;

        // Prevent tenders being uncoupled from locomotive
        public bool PreventTenderUncoupling = true;

        public bool UseLegacyHotkeyOptions = false;

        public bool EnableWaypointOrientationFeature = true;

        public bool EnableVerboseLogging = false;

        public static WaypointQueueSettings Load()
        {
            WaypointQueueSettings settings = null;

            ModLocator.Loader.Log("Checking for WPQ settings");

            Directory.CreateDirectory(ModPreferencesDirectory);

            string settingsFileToLoad = File.Exists(SettingsPath)
                ? SettingsPath
                : (File.Exists(LegacyWpqSettingsPath) ? LegacyWpqSettingsPath : (File.Exists(OldSettingsPath) ? OldSettingsPath : null));

            if (settingsFileToLoad != null)
            {
                try
                {
                    string json = File.ReadAllText(settingsFileToLoad);
                    settings = JsonConvert.DeserializeObject<WaypointQueueSettings>(json);
                    ModLocator.Loader.Log($"Successfully loaded settings from {Path.GetFileName(settingsFileToLoad)}");
                }
                catch (System.Exception e)
                {
                    ModLocator.Loader.LogError(e, $"Failed to load settings file {settingsFileToLoad}");
                }
            }

            if (settings == null)
            {
                ModLocator.Loader.Log("Unable to find WPQ settings file, generating new settings");
                settings = new WaypointQueueSettings();
            }

            settings.InitializeInputs();

            if (settings.Version == 2)
            {
                settings.MigrateSettings2to3();
            }

            return settings;
        }

        private void MigrateSettings2to3()
        {
            Version = 3;
            EnableWaypointOrientationFeature = true;
        }

        public void InitializeInputs()
        {
            if (Input != null)
            {
                Input.Dispose();
            }

            var actions = InputActionAssetFactory.CreateAsset();
            Input = new ModInputActions(actions);

            try
            {
                LoadInputBindings();
            }
            catch (Exception e)
            {
                ModLocator.Loader.LogError(e, "Failed to load input bindings");
            }
            Input.Enable();
        }

        private void LoadInputBindings()
        {
            bool loaded = false;
            ModLocator.Loader.Log("Checking for WPQ input bindings file");
            string bindingsFile = File.Exists(BindingsPath)
                ? BindingsPath
                : (File.Exists(LegacyWpqBindingsPath) ? LegacyWpqBindingsPath : (File.Exists(OldBindingsPath) ? OldBindingsPath : null));

            if (bindingsFile != null)
            {
                string overridesJson = File.ReadAllText(bindingsFile);
                if (!string.IsNullOrWhiteSpace(overridesJson))
                {
                    var overrideData = JsonConvert.DeserializeObject<List<InputBindingOverrideData>>(overridesJson);
                    foreach (var entry in overrideData)
                    {
                        var action = Input.map.FindAction(entry.ActionName, true);
                        if (action != null && action.bindings.Count > entry.BindingIndex)
                        {
                            action.ApplyBindingOverride(entry.BindingIndex, entry.OverridePath);
                        }
                    }
                    ModLocator.Loader.Log($"Loaded input bindings from {Path.GetFileName(bindingsFile)}");
                    loaded = true;
                }
                else
                {
                    ModLocator.Loader.Log("Found empty input bindings file");
                }
            }

            if (UseLegacyHotkeyOptions)
            {
                ModLocator.Loader.Log("UseLegacyHotkeyOptions was enabled, attempting to validate bindings");
                ValidateLegacyHotkeyBindings();
            }
            else
            {
                ModLocator.Loader.Log("UseLegacyHotkeyOptions was disabled, attempting to validate bindings");
                ValidateShortcutHotkeyBindings();
            }

            if (!loaded)
            {
                ModLocator.Loader.Log("Cannot find any existing WPQ input bindings file on disk");
            }
        }

        private void ValidateLegacyHotkeyBindings()
        {
            if (!HasBindingPath(Input.appendWaypointMode) || !HasBindingPath(Input.replaceWaypointMode) || !HasBindingPath(Input.insertNextWaypointMode))
            {
                ModLocator.Loader.Log("UseLegacyHotkeyOptions was enabled, but one or more legacy actions are unbounded. Enabling default legacy hotkeys");
                Input.EnableLegacyHotkeys();
            }
            else
            {
                ModLocator.Loader.Log("Validated legacy hotkey bindings");
            }
        }

        private void ValidateShortcutHotkeyBindings()
        {
            if (!HasBindingPath(Input.coupleToNearestShortcut) || !HasBindingPath(Input.uncoupleShortcut) || !HasBindingPath(Input.kickingShortcut))
            {
                ModLocator.Loader.Log("UseLegacyHotkeyOptions was disabled, but one or more shortcut actions are unbounded. Enabling default shortcut hotkeys");
                Input.EnableShortcutHotkeys();
            }
            else
            {
                ModLocator.Loader.Log("Validated shortcut hotkey bindings");
            }
        }

        private bool HasBindingPath(InputAction action)
        {
            if (action == null) return false;
            foreach (var binding in action.bindings)
            {
                if (!string.IsNullOrEmpty(binding.effectivePath) && binding.effectivePath != "disabled")
                {
                    ModLocator.Loader.Log($"Binding path found for action {action.name} - {binding.effectivePath}");
                    return true;
                }
            }
            ModLocator.Loader.Log($"No binding path found for action {action.name}");
            return false;
        }

        private void SaveInputBindings()
        {
            if (Input != null && Input.actions != null)
            {
                ModLocator.Loader.Log("Saving WPQ input bindings to disk");
                var dataList = new List<InputBindingOverrideData>();
                foreach (var action in Input.map.actions)
                {
                    //ModLocator.Loader.Log($"Checking action {action.name} for save with {action.bindings.Count} bindings");
                    for (int i = 0; i < action.bindings.Count; i++)
                    {
                        var path = action.bindings[i].overridePath;
                        if (!string.IsNullOrEmpty(path))
                        {
                            //ModLocator.Loader.Log($"Adding binding data for action {action.name} with binding index {i} and override path {path}");
                            dataList.Add(new InputBindingOverrideData
                            {
                                ActionName = action.name,
                                BindingIndex = i,
                                OverridePath = path
                            });
                        }
                    }
                }
                ModLocator.Loader.Log($"Saving {dataList.Count} bindings to json");
                string overridesJson = JsonConvert.SerializeObject(dataList, Formatting.Indented);
                File.WriteAllText(BindingsPath, overridesJson);
            }
        }

        public void Save()
        {
            ModLocator.Loader.Log("Saving WPQ settings to disk");
            string json = JsonConvert.SerializeObject(this, Formatting.Indented);
            File.WriteAllText(SettingsPath, json);

            SaveInputBindings();
        }

        public void ResetInputBindingsToDefaults()
        {
            if (Input?.map == null)
                return;

            foreach (var action in Input.map.actions)
            {
                action.RemoveAllBindingOverrides();
            }

            if (UseLegacyHotkeyOptions)
            {
                Input.EnableLegacyHotkeys();
            }

            Save();
        }

        public void ResetToDefaults()
        {
            Input.Dispose();
            var newSettings = CleanSettingsReset();
            newSettings.Save();
            ModLocator.Settings = newSettings;
        }

        private static WaypointQueueSettings CleanSettingsReset()
        {
            if (File.Exists(SettingsPath))
                File.Delete(SettingsPath);
            if (File.Exists(BindingsPath))
                File.Delete(BindingsPath);

            var newSettings = new WaypointQueueSettings();
            newSettings.InitializeInputs();
            return newSettings;
        }
    }
}
