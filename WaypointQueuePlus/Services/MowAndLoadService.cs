using Game.Mow;
using Helpers;
using KeyValue.Runtime;
using Model;
using Model.Ops;
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace WaypointQueue.Services
{
    /// <summary>
    /// Measures freight/MoW car loading, repair-track progress, and Railroader 0.6.3 MoW work-car state/control.
    /// Load and repair progress helpers are adapted from QbanRambo's Train Orders (MIT License).
    /// </summary>
    internal static class MowAndLoadService
    {
        private const float FullShare = 0.99f;
        private const float EmptyShare = 0.01f;
        private const float RepairTolerance = 0.005f;

        private const string MowPropertyRoot = "mow";
        private const string MowEnabledKey = "enabled";
        private const string MowStatusKey = "status";
        private const string MowMaintainToClassKey = "maintainToClass";

        internal readonly struct LoadProgress
        {
            public LoadProgress(int full, int empty, int filled, int emptied, int total, float totalFill, int activeWaybillAtDest)
            {
                Full = full;
                Empty = empty;
                Filled = filled;
                Emptied = emptied;
                Total = total;
                TotalFill = totalFill;
                ActiveWaybillAtDest = activeWaybillAtDest;
            }

            public int Full { get; }
            public int Empty { get; }
            public int Filled { get; }
            public int Emptied { get; }
            public int Total { get; }
            public float TotalFill { get; }
            public int ActiveWaybillAtDest { get; }

            public bool AllFull => Full >= Total;
            public bool AllEmpty => Empty >= Total;
            public bool AllFilled => Filled >= Total;
            public bool AllEmptied => Emptied >= Total;
        }

        internal readonly struct RepairProgress
        {
            public RepairProgress(int repaired, int total, float conditionSum)
            {
                Repaired = repaired;
                Total = total;
                ConditionSum = conditionSum;
            }

            public int Repaired { get; }
            public int Total { get; }
            public float ConditionSum { get; }

            public bool AllRepaired => Repaired >= Total;
        }

        internal enum MowWorkStatusKind
        {
            NoWorkCars,
            Disabled,
            Settling,
            Working,
            Done,
            MissingMaterials,
            Failed
        }

        internal readonly struct MowWorkEvaluation
        {
            public MowWorkEvaluation(MowWorkStatusKind kind, string statusText, int workCarCount)
            {
                Kind = kind;
                StatusText = statusText;
                WorkCarCount = workCarCount;
            }

            public MowWorkStatusKind Kind { get; }
            public string StatusText { get; }
            public int WorkCarCount { get; }
        }

        internal static LoadProgress MeasureLoads(BaseLocomotive locomotive)
        {
            if (locomotive == null)
                return default;

            int full = 0;
            int empty = 0;
            int filled = 0;
            int emptied = 0;
            int total = 0;
            int activeWaybillAtDest = 0;
            float totalFill = 0f;

            foreach (Car car in locomotive.EnumerateCoupled())
            {
                if (car == null || car is BaseLocomotive || car.CarType.IsTender)
                    continue;

                bool atDest = IsAtDestination(car);
                bool hasActiveWaybill = car.Waybill.HasValue && !car.Waybill.Value.Completed;

                if (IsLoadableCar(car))
                {
                    float share = GetCarFillShare(car);
                    total++;
                    totalFill += share;
                    if (share >= FullShare) filled++;
                    if (share <= EmptyShare) emptied++;
                    if (share >= FullShare && !atDest) full++;
                    if (share <= EmptyShare && !atDest) empty++;
                    if (atDest && hasActiveWaybill) activeWaybillAtDest++;
                }
                else if (car.CarType.IsFreight && atDest)
                {
                    // Boxcars / non-LoadSlots freight cars spotted at an industry still load/unload via OpsController
                    total++;
                    if (hasActiveWaybill) activeWaybillAtDest++;
                }
            }

            return new LoadProgress(full, empty, filled, emptied, total, totalFill, activeWaybillAtDest);
        }

        internal static string FormatLoadProgress(BaseLocomotive locomotive, bool unloading)
        {
            LoadProgress state = MeasureLoads(locomotive);
            if (state.Total == 0)
                return "no loadable cars";

            int ready = unloading ? state.Empty : state.Full;
            int physical = unloading ? state.Emptied : state.Filled;
            string verb = unloading ? "empty" : "full";

            if (physical >= state.Total && ready < state.Total)
            {
                int pending = state.Total - ready;
                return $"{physical}/{state.Total} {verb} ({pending} waiting for waybill)";
            }

            return $"{ready}/{state.Total} {verb}";
        }

        internal static RepairProgress MeasureRepairs(BaseLocomotive locomotive)
        {
            if (locomotive == null)
                return default;

            List<Car> cars = GetCarsForRepair(locomotive);
            int repaired = cars.Count(IsCarRepaired);
            float sum = cars.Sum(c => c.Condition);
            return new RepairProgress(repaired, cars.Count, sum);
        }

        internal static string FormatRepairProgress(BaseLocomotive locomotive)
        {
            RepairProgress progress = MeasureRepairs(locomotive);
            return $"{progress.Repaired}/{progress.Total} repaired";
        }

        internal static bool IsOnRepairTrack(BaseLocomotive locomotive)
        {
            OpsController ops = OpsController.Shared;
            TrainController controller = TrainController.Shared;
            if (locomotive == null || ops == null || controller == null)
                return false;

            HashSet<Car> consist = [.. locomotive.EnumerateCoupled()];
            List<Car> buffer = [];
            foreach (RepairTrack track in ops.Areas
                .SelectMany(a => a.Industries)
                .SelectMany(i => i.Components)
                .OfType<RepairTrack>())
            {
                foreach (var span in track.TrackSpans)
                {
                    if (span == null) continue;
                    buffer.Clear();
                    controller.GetCarsOnSpan(span, buffer);
                    if (buffer.Any(consist.Contains))
                        return true;
                }
            }
            return false;
        }

        internal static List<Car> GetCoupledWorkCars(BaseLocomotive locomotive)
        {
            if (locomotive == null)
                return [];

            return [.. locomotive.EnumerateCoupled().Where(c => c != null && WorkCar.IsWorkCar(c))];
        }

        internal static bool HasWorkCars(BaseLocomotive locomotive)
        {
            if (locomotive == null)
                return false;

            return locomotive.EnumerateCoupled().Any(c => c != null && WorkCar.IsWorkCar(c));
        }

        internal static int ApplyWorkCarOrder(BaseLocomotive locomotive, ManagedWaypoint.MowWorkCarAction action, int maintainToClass)
        {
            if (locomotive == null || action == ManagedWaypoint.MowWorkCarAction.None)
                return 0;

            List<Car> workCars = GetCoupledWorkCars(locomotive);
            if (workCars.Count == 0)
                return 0;

            bool wantEnabled = action == ManagedWaypoint.MowWorkCarAction.Enable;
            int updated = 0;
            foreach (Car car in workCars)
            {
                try
                {
                    var props = new KeyValueProperties(car.KeyValueObject, MowPropertyRoot);
                    if (!props.AuthorizedToWrite)
                        continue;

                    props[MowEnabledKey] = Value.Bool(wantEnabled);
                    if (wantEnabled && maintainToClass >= 1 && maintainToClass <= 5)
                    {
                        props[MowMaintainToClassKey] = Value.Int(maintainToClass);
                    }
                    updated++;
                }
                catch (Exception e)
                {
                    ModLocator.Loader.LogError($"Failed to update MoW properties on {car.Ident}: {e.Message}");
                }
            }

            if (updated > 0)
            {
                string classNote = wantEnabled && maintainToClass >= 1 && maintainToClass <= 5 ? $" (Class {maintainToClass})" : "";
                ModLocator.Loader.Log($"MoW: {(wantEnabled ? "enabled" : "disabled")} {updated} work car(s) on {locomotive.Ident}{classNote}");
            }
            return updated;
        }

        internal static MowWorkEvaluation EvaluateWorkCars(BaseLocomotive locomotive)
        {
            List<Car> workCars = GetCoupledWorkCars(locomotive);
            if (workCars.Count == 0)
            {
                return new MowWorkEvaluation(MowWorkStatusKind.NoWorkCars, "No MoW work cars coupled", 0);
            }

            bool anyEnabled = false;
            bool anySettling = false;
            bool anyWorking = false;
            string workingStatus = null;
            string missingStatus = null;
            string failedStatus = null;
            int doneCount = 0;

            foreach (Car car in workCars)
            {
                var props = new KeyValueProperties(car.KeyValueObject, MowPropertyRoot);
                bool enabled = props[MowEnabledKey].BoolValueOrDefault(false);
                if (!enabled)
                    continue;

                anyEnabled = true;
                string status = (props[MowStatusKey].StringValueOrDefault("") ?? "").Trim();

                if (string.IsNullOrEmpty(status)
                    || string.Equals(status, "In motion", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(status, "Disabled", StringComparison.OrdinalIgnoreCase))
                {
                    anySettling = true;
                }
                else if (string.Equals(status, "No work in range", StringComparison.OrdinalIgnoreCase))
                {
                    doneCount++;
                }
                else if (string.Equals(status, "Work failed", StringComparison.OrdinalIgnoreCase))
                {
                    failedStatus ??= status;
                }
                else if (status.IndexOf("Missing materials", StringComparison.OrdinalIgnoreCase) >= 0
                    || status.IndexOf("; missing ", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // Note: WorkStatus.Resolve may append "; missing X" while another segment is still making progress;
                    // if it starts with "Missing materials", work is completely blocked on materials.
                    if (status.StartsWith("Missing materials", StringComparison.OrdinalIgnoreCase))
                    {
                        missingStatus ??= status;
                    }
                    else
                    {
                        anyWorking = true;
                        workingStatus ??= status;
                    }
                }
                else
                {
                    anyWorking = true;
                    workingStatus ??= status;
                }
            }

            if (!anyEnabled)
                return new MowWorkEvaluation(MowWorkStatusKind.Disabled, "MoW work cars disabled", workCars.Count);

            if (anyWorking)
                return new MowWorkEvaluation(MowWorkStatusKind.Working, workingStatus ?? "Working", workCars.Count);

            if (anySettling)
                return new MowWorkEvaluation(MowWorkStatusKind.Settling, "Starting MoW work...", workCars.Count);

            if (failedStatus != null)
                return new MowWorkEvaluation(MowWorkStatusKind.Failed, failedStatus, workCars.Count);

            if (missingStatus != null)
                return new MowWorkEvaluation(MowWorkStatusKind.MissingMaterials, missingStatus, workCars.Count);

            if (doneCount > 0)
                return new MowWorkEvaluation(MowWorkStatusKind.Done, "No work in range", workCars.Count);

            return new MowWorkEvaluation(MowWorkStatusKind.Settling, "Checking MoW work...", workCars.Count);
        }

        private static List<Car> GetCarsForRepair(BaseLocomotive locomotive)
        {
            List<Car> consist = [.. locomotive.EnumerateCoupled().Where(c => c != null)];
            List<Car> nonLocos = [.. consist.Where(c => c is not BaseLocomotive && !c.CarType.IsTender)];
            return nonLocos.Count > 0 ? nonLocos : consist;
        }

        private static bool IsCarRepaired(Car car) => car.Condition >= car.RepairCap - RepairTolerance;

        private static bool IsAtDestination(Car car)
        {
            OpsController ops = OpsController.Shared;
            return ops != null && ops.TryGetDestinationInfo(car, out _, out bool atDestination, out _, out _) && atDestination;
        }

        private static bool IsLoadableCar(Car car)
        {
            if (car == null || car is BaseLocomotive || car.CarType.IsTender)
                return false;
            if (car.Definition?.LoadSlots == null || car.Definition.LoadSlots.Count == 0)
                return false;
            return car.CarType.IsFreight || car.CarType.IsMaintenanceOfWay;
        }

        private static float GetCarFillShare(Car car)
        {
            var slots = car.Definition.LoadSlots;
            float best = 0f;
            for (int i = 0; i < slots.Count; i++)
            {
                var info = car.GetLoadInfo(i);
                if (!info.HasValue || string.IsNullOrEmpty(info.Value.LoadId) || info.Value.Quantity <= 0f)
                    continue;
                float capacity = slots[i].CalculateMaximumCapacity(info.Value.LoadId, car);
                if (capacity > 0f)
                {
                    best = Mathf.Max(best, Mathf.Clamp01(info.Value.Quantity / capacity));
                }
            }
            return best;
        }
    }
}
