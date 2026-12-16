using HarmonyLib;
using KeyValue.Runtime;
using Model;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace WaypointQueue.Services
{
    /// <summary>
    /// Optional, reflection-only cooperation bridge with the Conductor mod.
    /// Reads Conductor's per-engine KeyValueObject ("conductor") directly so there is no
    /// compile-time dependency on Conductor.dll.
    /// </summary>
    internal static class ConductorBridge
    {
        private const string ConductorKey = "conductor";

        private static bool _resolved;
        private static Type _runnerType;
        private static Type _windowType;
        private static MethodInfo _beginMethod;
        private static MethodInfo _endMethod;
        private static MethodInfo _showWindowMethod;

        private static void EnsureResolved()
        {
            if (_resolved)
                return;
            _resolved = true;
            try
            {
                _runnerType = AccessTools.TypeByName("Conductor.Runner");
                _windowType = AccessTools.TypeByName("Conductor.ConductorWindow");
                if (_runnerType != null)
                {
                    _beginMethod = AccessTools.Method(_runnerType, "Begin", new[] { typeof(BaseLocomotive) });
                    _endMethod = AccessTools.Method(_runnerType, "End", new[] { typeof(BaseLocomotive), typeof(string) });
                }
                if (_windowType != null)
                {
                    _showWindowMethod = AccessTools.Method(_windowType, "Show", new[] { typeof(BaseLocomotive) });
                }
            }
            catch (Exception ex)
            {
                ModLocator.Loader?.LogDebug($"ConductorBridge resolve failed: {ex.Message}");
            }
        }

        public static void ResetCache()
        {
            _resolved = false;
            _runnerType = null;
            _windowType = null;
            _beginMethod = null;
            _endMethod = null;
            _showWindowMethod = null;
        }

        public static bool IsConductorLoaded
        {
            get
            {
                EnsureResolved();
                return _runnerType != null && _beginMethod != null;
            }
        }

        private static Dictionary<string, Value> ReadDict(BaseLocomotive loco)
        {
            if (loco == null || loco.KeyValueObject == null)
                return null;
            Value v = loco.KeyValueObject[ConductorKey];
            if (v.IsNull || v.Type != KeyValue.Runtime.ValueType.Dictionary)
                return null;
            return v.DictionaryValue.ToDictionary(kv => kv.Key, kv => kv.Value);
        }

        private static bool GetBool(Dictionary<string, Value> d, string key, bool fallback = false)
        {
            if (d != null && d.TryGetValue(key, out Value v) && !v.IsNull)
                return v.BoolValue;
            return fallback;
        }

        private static string GetString(Dictionary<string, Value> d, string key)
        {
            if (d != null && d.TryGetValue(key, out Value v) && !v.IsNull)
                return v.StringValue ?? "";
            return "";
        }

        private static int GetInt(Dictionary<string, Value> d, string key, int fallback = 0)
        {
            if (d != null && d.TryGetValue(key, out Value v) && !v.IsNull)
                return v.IntValue;
            return fallback;
        }

        public static bool IsConductorRunning(BaseLocomotive loco)
        {
            var d = ReadDict(loco);
            return GetBool(d, "running");
        }

        public static bool IsConductorEnabled(BaseLocomotive loco)
        {
            var d = ReadDict(loco);
            if (d == null)
                return false;
            if (!d.TryGetValue("enabled", out Value v) || v.IsNull)
                return GetBool(d, "running") || !string.IsNullOrEmpty(GetString(d, "stops"));
            return v.BoolValue;
        }

        /// <summary>
        /// True when Conductor is both running and enabled (actively driving this engine).
        /// </summary>
        public static bool IsActivelyConducted(BaseLocomotive loco)
        {
            return IsConductorLoaded && IsConductorRunning(loco) && IsConductorEnabled(loco);
        }

        /// <summary>
        /// True when Conductor has an active run that is currently paused (Enabled == false).
        /// </summary>
        public static bool IsConductorPaused(BaseLocomotive loco)
        {
            return IsConductorLoaded && IsConductorRunning(loco) && !IsConductorEnabled(loco);
        }

        public static string GetConductorStatus(BaseLocomotive loco)
        {
            var d = ReadDict(loco);
            string status = GetString(d, "status");
            if (!string.IsNullOrEmpty(status))
                return status;
            int phase = GetInt(d, "phase");
            return phase switch
            {
                1 => "Heading to station",
                2 => "At station",
                3 => "Heading to fuel",
                4 => "Fueling",
                5 => "Turning on wye",
                6 => "Meeting train",
                7 => "Laid up",
                _ => "Idle",
            };
        }

        public static int GetConductorPhase(BaseLocomotive loco)
        {
            return GetInt(ReadDict(loco), "phase");
        }

        public static bool IsConductorInMeetingPhase(BaseLocomotive loco)
        {
            return GetConductorPhase(loco) == 6;
        }

        public static string GetConductorMeetWith(BaseLocomotive loco)
        {
            return GetString(ReadDict(loco), "meetWith");
        }

        public static HashSet<string> GetConductorReservedMeetSegments(BaseLocomotive loco)
        {
            string raw = GetString(ReadDict(loco), "meetSiding");
            if (string.IsNullOrEmpty(raw))
                return [];
            return new HashSet<string>(raw.Split(',').Where(s => !string.IsNullOrEmpty(s)));
        }

        public static bool OpenConductorWindow(BaseLocomotive loco)
        {
            EnsureResolved();
            if (_showWindowMethod == null || loco == null)
                return false;
            try
            {
                _showWindowMethod.Invoke(null, new object[] { loco });
                return true;
            }
            catch (Exception ex)
            {
                ModLocator.Loader?.LogError(ex, $"ConductorBridge: failed to open Conductor window for {loco.Ident}");
                return false;
            }
        }

        public static bool PauseConductor(BaseLocomotive loco)
        {
            if (loco == null || !IsConductorLoaded)
                return false;
            try
            {
                var p = new Helpers.KeyValueProperties(loco.KeyValueObject, ConductorKey);
                if (!p.AuthorizedToWrite)
                    return false;
                p["enabled"] = Value.Bool(false);
                ModLocator.Loader?.Log($"ConductorBridge: paused Conductor for {loco.Ident}");
                return true;
            }
            catch (Exception ex)
            {
                ModLocator.Loader?.LogError(ex, $"ConductorBridge: failed to pause Conductor for {loco.Ident}");
                return false;
            }
        }

        public static bool ResumeConductor(BaseLocomotive loco)
        {
            if (loco == null || !IsConductorLoaded)
                return false;
            try
            {
                var p = new Helpers.KeyValueProperties(loco.KeyValueObject, ConductorKey);
                if (!p.AuthorizedToWrite)
                    return false;
                p["enabled"] = Value.Bool(true);
                ModLocator.Loader?.Log($"ConductorBridge: resumed Conductor for {loco.Ident}");
                return true;
            }
            catch (Exception ex)
            {
                ModLocator.Loader?.LogError(ex, $"ConductorBridge: failed to resume Conductor for {loco.Ident}");
                return false;
            }
        }

        public static string StartConductor(BaseLocomotive loco)
        {
            EnsureResolved();
            if (_beginMethod == null || loco == null)
                return "Conductor mod is not loaded.";
            try
            {
                string problem = _beginMethod.Invoke(null, new object[] { loco }) as string;
                if (string.IsNullOrEmpty(problem))
                {
                    ModLocator.Loader?.Log($"ConductorBridge: started Conductor for {loco.Ident}");
                }
                else
                {
                    ModLocator.Loader?.Log($"ConductorBridge: Conductor refused start for {loco.Ident}: {problem}");
                }
                return problem;
            }
            catch (Exception ex)
            {
                ModLocator.Loader?.LogError(ex, $"ConductorBridge: failed to start Conductor for {loco.Ident}");
                return ex.Message;
            }
        }

        public static List<BaseLocomotive> GetAllConductedLocomotives()
        {
            var result = new List<BaseLocomotive>();
            if (!IsConductorLoaded || TrainController.Shared == null)
                return result;
            foreach (var loco in TrainController.Shared.Cars.OfType<BaseLocomotive>())
            {
                if (!loco.IsInBardo && IsConductorRunning(loco))
                {
                    result.Add(loco);
                }
            }
            return result.OrderBy(l => l.Ident.ToString(), StringComparer.OrdinalIgnoreCase).ToList();
        }
    }
}
