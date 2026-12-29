using Model;
using Model.Definition.Data;
using Model.Ops;
using System;
using System.Collections.Generic;
using System.Linq;

namespace WaypointQueue.Services
{
    internal sealed class QueueValidationReport
    {
        public Dictionary<string, List<string>> WarningsByWaypointId { get; } = [];
        public List<string> QueueWarnings { get; } = [];

        public int TotalWarnings => QueueWarnings.Count + WarningsByWaypointId.Values.Sum(v => v.Count);
    }

    /// <summary>
    /// Pre-flight queue validator: inspects queued waypoints + consist forecast + fuel levels
    /// to flag likely problems before the locomotive reaches them.
    /// </summary>
    internal static class QueueValidatorService
    {
        private const float LowFuelFraction = 0.25f;

        internal static QueueValidationReport Validate(BaseLocomotive locomotive, IList<ManagedWaypoint> waypoints, ForecastRun forecast)
        {
            var report = new QueueValidationReport();
            if (locomotive == null || waypoints == null || waypoints.Count == 0)
                return report;

            void AddWpWarn(string wpId, string msg)
            {
                if (!report.WarningsByWaypointId.TryGetValue(wpId, out var list))
                {
                    list = [];
                    report.WarningsByWaypointId[wpId] = list;
                }
                if (!list.Contains(msg)) list.Add(msg);
            }

            // Track projected car count through the queue for turntable / order checks
            int projectedCars = SmartSwitchingService.CountFreightAndPassengerCars(locomotive);
            bool hasRefuelStop = false;

            for (int i = 0; i < waypoints.Count; i++)
            {
                ManagedWaypoint wp = waypoints[i];
                if (wp == null) continue;
                if (wp.WillRefuel) hasRefuelStop = true;

                if (forecast != null && forecast.Results.TryGetValue(wp.Id, out ForecastResult fr))
                {
                    if (fr.Problem && !string.IsNullOrEmpty(fr.Note))
                    {
                        AddWpWarn(wp.Id, fr.Note);
                    }
                    projectedCars = fr.After.Count(c => c.IsCar);
                }

                if (wp.IsTurntableOrder && projectedCars > 0)
                {
                    AddWpWarn(wp.Id, $"Projected consist still has {projectedCars} car{(projectedCars == 1 ? "" : "s")} coupled — uncouple before turntable.");
                }

                if (wp.WillUncoupleByDestination && !wp.WillUncoupleByNoDestination && string.IsNullOrEmpty(wp.UncoupleDestinationId))
                {
                    AddWpWarn(wp.Id, "No destination selected for destination-based cut.");
                }

                if (wp.WillUncoupleBySpecificCar && wp.UncouplingSearchResultCar == null)
                {
                    AddWpWarn(wp.Id, "No target car selected for specific-car cut.");
                }

                if (wp.WillSeekSpecificCarCoupling && wp.CouplingSearchResultCar == null)
                {
                    AddWpWarn(wp.Id, "No target car selected for specific-car couple.");
                }

                if (wp.WillWait && wp.WaitMode == ManagedWaypoint.WaitType.LocoFinishesOrClears && string.IsNullOrEmpty(wp.WaitForSyncLocoId))
                {
                    AddWpWarn(wp.Id, "No locomotive selected for sync wait.");
                }
            }

            if (!hasRefuelStop && HasLowFuel(locomotive, out string lowFuelDesc))
            {
                report.QueueWarnings.Add($"Low {lowFuelDesc} (<25%) with no refuel stop queued.");
            }

            return report;
        }

        private static bool HasLowFuel(BaseLocomotive locomotive, out string fuelDesc)
        {
            fuelDesc = null;
            try
            {
                foreach (Car car in locomotive.EnumerateCoupled())
                {
                    if (car is not BaseLocomotive && !car.CarType.IsTender) continue;
                    var slots = car.Definition?.LoadSlots;
                    if (slots == null) continue;
                    for (int i = 0; i < slots.Count; i++)
                    {
                        LoadSlot slot = slots[i];
                        if (slot == null || slot.MaximumCapacity <= 0f) continue;
                        string req = slot.RequiredLoadIdentifier ?? "";
                        if (req != "coal" && req != "water" && req != "diesel-fuel") continue;

                        var info = car.GetLoadInfo(i);
                        float qty = info.HasValue ? info.Value.Quantity : 0f;
                        if (qty / slot.MaximumCapacity < LowFuelFraction)
                        {
                            fuelDesc = RefuelService.GetLabelForLoadId(req).ToLowerInvariant();
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }
    }
}
