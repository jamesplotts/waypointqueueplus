using Model;
using Model.Ops;
using System;
using System.Collections.Generic;
using System.Linq;
using Track;
using WaypointQueue.Services;
using static WaypointQueue.ManagedWaypoint;

namespace WaypointQueue
{
    /// <summary>
    /// Builds a short description of what a waypoint does, such as
    /// "Couple with D&amp;RGW 251" or "Stop at Dillsboro Repair Track",
    /// for waypoints the player hasn't named.
    /// </summary>
    internal static class WaypointDescriber
    {
        // Place names by waypoint location, so the track search runs once per location.
        private static readonly Dictionary<string, string> PlaceByLocation = new();

        public static string Describe(ManagedWaypoint waypoint)
        {
            try
            {
                return DescribeUnsafe(waypoint);
            }
            catch (Exception e)
            {
                ModLocator.Loader.LogDebug($"Couldn't describe waypoint {waypoint?.Id}: {e.Message}");
                return string.Empty;
            }
        }

        private static string DescribeUnsafe(ManagedWaypoint waypoint)
        {
            if (waypoint.IsTurntableOrder)
            {
                TurntableSite site = TurntableService.Find(waypoint.TurntableId);
                string siteName = site?.Name ?? "turntable";
                if (!waypoint.TurntableExitIndex.HasValue)
                    return $"Turn around at {siteName}";
                string exitLabel = TurntableService.ExitLabel(site, waypoint.TurntableExitIndex);
                string facing = waypoint.TurntableTenderFirst ? $" ({TurntableService.BackFirstLabel(waypoint.Locomotive).ToLowerInvariant()})" : "";
                return $"Turntable: {exitLabel}{facing} at {siteName}";
            }

            var steps = new List<string>();

            string couple = DescribeCoupling(waypoint);
            if (couple != null)
                steps.Add(couple);

            string uncouple = DescribeUncoupling(waypoint);
            if (uncouple != null)
                steps.Add(uncouple);

            if (waypoint.RunAroundMode != RunAroundSide.None)
            {
                string sideStr = waypoint.RunAroundMode == RunAroundSide.Auto ? "" : $" ({waypoint.RunAroundMode.ToString().ToLowerInvariant()})";
                steps.Add($"run around cars{sideStr}");
            }

            if (waypoint.WillRefuel && !string.IsNullOrEmpty(waypoint.RefuelLoadId))
            {
                string below = waypoint.RefuelBelowPercent < 100 ? $" (<{waypoint.RefuelBelowPercent}%)" : "";
                steps.Add("refuel " + RefuelService.GetLabelForLoadId(waypoint.RefuelLoadId).ToLowerInvariant() + below);
            }

            if (waypoint.MowAction == MowWorkCarAction.Enable)
            {
                string cls = waypoint.MowMaintainToClass >= 1 && waypoint.MowMaintainToClass <= 5 ? $" (C{waypoint.MowMaintainToClass})" : "";
                steps.Add("enable MoW" + cls);
            }
            else if (waypoint.MowAction == MowWorkCarAction.Disable)
            {
                steps.Add("disable MoW");
            }

            string wait = DescribeWait(waypoint);
            if (wait != null)
                steps.Add(wait);

            if (waypoint.StartConductorOnComplete)
                steps.Add("start Conductor");

            if (steps.Count == 0)
                steps.Add(waypoint.ExecuteInPlace ? "action" : (waypoint.StopAtWaypoint ? "stop" : "pass"));

            if (waypoint.ExecuteInPlace)
            {
                steps[0] += " here";
            }
            else if (waypoint.IsStationOrder)
            {
                var stop = PassengerService.FindStop(waypoint.StationId);
                string stationName = stop?.DisplayName ?? PassengerService.GetStationName(waypoint.StationId);
                string trackSuffix = !string.IsNullOrEmpty(waypoint.StationTrackSpanId) && stop != null
                    ? $" ({PassengerService.GetTrackLabel(stop, waypoint.StationTrackSpanId)})"
                    : "";
                steps[0] += $" at {stationName}{trackSuffix}";
            }
            else
            {
                string place = Place(waypoint);
                if (!string.IsNullOrEmpty(place))
                    steps[0] += " at " + place;
            }

            string text = string.Join(", then ", steps);
            return char.ToUpperInvariant(text[0]) + text.Substring(1);
        }

        private static string DescribeCoupling(ManagedWaypoint waypoint)
        {
            if (waypoint.IsCoupling)
                return "couple with " + CarName(waypoint.CoupleToCar, waypoint.CoupleToCarId);
            if (waypoint.WillSeekSpecificCarCoupling)
                return "couple with " + CarName(waypoint.CouplingSearchResultCar, null) + DescribeTrainEndOnly(waypoint);
            if (waypoint.WillSeekNearestCoupling)
                return "couple with the nearest car" + DescribeTrainEndOnly(waypoint);
            if (waypoint.WillCoupleBack)
                return "couple back to last cut" + DescribeReconnectEnds(waypoint);
            if (waypoint.WillCoupleToWaypointCut)
            {
                if (!string.IsNullOrEmpty(waypoint.CoupleBackFromWaypointId) && !string.IsNullOrEmpty(waypoint.LocomotiveId) && State.ModStateManager.Shared != null)
                {
                    var st = State.ModStateManager.Shared.GetLocoWaypointState(waypoint.LocomotiveId);
                    int srcIdx = st?.Waypoints?.FindIndex(w => w.Id == waypoint.CoupleBackFromWaypointId) ?? -1;
                    if (srcIdx >= 0)
                        return $"couple to cut from #{srcIdx + 1}" + DescribeReconnectEnds(waypoint);
                }
                return "couple to earlier cut" + DescribeReconnectEnds(waypoint);
            }
            return null;
        }

        private static string DescribeTrainEndOnly(ManagedWaypoint waypoint)
        {
            return waypoint.CoupleBackTrainEnd switch
            {
                ReconnectTrainEnd.Front => " (front)",
                ReconnectTrainEnd.Rear => " (rear)",
                _ => ""
            };
        }

        private static string DescribeReconnectEnds(ManagedWaypoint waypoint)
        {
            List<string> parts = [];
            if (waypoint.CoupleBackCutEnd == ReconnectCutEnd.SameEnd)
                parts.Add("same end");
            else if (waypoint.CoupleBackCutEnd == ReconnectCutEnd.OppositeEnd)
                parts.Add("opposite end");

            if (waypoint.CoupleBackTrainEnd == ReconnectTrainEnd.Front)
                parts.Add("front");
            else if (waypoint.CoupleBackTrainEnd == ReconnectTrainEnd.Rear)
                parts.Add("rear");

            return parts.Count > 0 ? $" ({string.Join(", ", parts)})" : "";
        }

        private static string DescribeUncoupling(ManagedWaypoint waypoint)
        {
            switch (waypoint.UncouplingMode)
            {
                case UncoupleMode.ByCount:
                    int n = waypoint.NumberOfCarsToCut;
                    return $"cut {n} car{(n == 1 ? "" : "s")}";
                case UncoupleMode.KeepCount:
                    int k = Math.Max(0, waypoint.NumberOfCarsToCut);
                    return $"keep {k} car{(k == 1 ? "" : "s")}";
                case UncoupleMode.ByDestinationTrack:
                case UncoupleMode.ByDestinationIndustry:
                case UncoupleMode.ByDestinationArea:
                    return waypoint.WillUncoupleByNoDestination
                        ? "cut cars with no destination"
                        : "cut cars for " + DestinationName(waypoint);
                case UncoupleMode.BySpecificCar:
                    return "cut at " + CarName(waypoint.UncouplingSearchResultCar, null);
                case UncoupleMode.AllExceptLocomotives:
                    return "cut all cars";
                case UncoupleMode.AllFrontCars:
                    return "cut all front cars";
                case UncoupleMode.AllRearCars:
                    return "cut all rear cars";
                case UncoupleMode.ByOpsPositionStatus:
                    return waypoint.MatchOpsPositionStatus == OpsPositionStatus.NotSpotted
                        ? "cut unspotted cars"
                        : (waypoint.MatchOpsPositionStatus == OpsPositionStatus.None ? "cut unassigned cars" : "cut spotted cars");
                case UncoupleMode.ByLoadStatus:
                    return waypoint.MatchLoadStatus switch
                    {
                        LoadStatusFilter.Loaded => "cut loaded cars",
                        LoadStatusFilter.Empty => "cut empty cars",
                        LoadStatusFilter.WaybillCompleted => "cut completed waybills",
                        _ => "cut cars",
                    };
                default:
                    return null;
            }
        }

        private static string DescribeWait(ManagedWaypoint waypoint)
        {
            if (!waypoint.WillWait)
                return null;
            switch (waypoint.WaitMode)
            {
                case WaitType.Duration:
                    return $"wait {waypoint.WaitForDurationMinutes} min";
                case WaitType.SpecificTime:
                    return string.IsNullOrEmpty(waypoint.WaitUntilTimeString)
                        ? "wait"
                        : "wait until " + waypoint.WaitUntilTimeString;
                case WaitType.CarsNotSpotted:
                    return "wait for cars to be spotted";
                case WaitType.CarsLoaded:
                    return "wait until loaded";
                case WaitType.CarsUnloaded:
                    return "wait until unloaded";
                case WaitType.CarsRepaired:
                    return "wait until repaired";
                case WaitType.UntilMorning:
                    return "wait until morning";
                case WaitType.UntilTomorrow:
                    return "wait until tomorrow";
                case WaitType.MowWorkDone:
                    return "wait for MoW work";
                case WaitType.TrainPass:
                    if (!string.IsNullOrEmpty(waypoint.WaitForTrainLocoId) && TrainController.Shared != null
                        && TrainController.Shared.TryGetCarForId(waypoint.WaitForTrainLocoId, out Car trainCar))
                        return $"wait for {trainCar.Ident} to pass";
                    return "wait for train to pass";
                case WaitType.MinCarCount:
                    int n = Math.Max(1, waypoint.WaitMinCarCount);
                    return $"wait for {n} car{(n == 1 ? "" : "s")}";
                case WaitType.CoachesFull:
                    return string.IsNullOrEmpty(waypoint.WaitCoachesOrLeaveAtTime)
                        ? "wait until coaches full"
                        : $"wait until coaches full (or {waypoint.WaitCoachesOrLeaveAtTime})";
                case WaitType.LocoFinishesOrClears:
                    string syncName = "locomotive";
                    if (!string.IsNullOrEmpty(waypoint.WaitForSyncLocoId) && TrainController.Shared != null
                        && TrainController.Shared.TryGetCarForId(waypoint.WaitForSyncLocoId, out Car syncCar))
                        syncName = syncCar.Ident.ToString();
                    return waypoint.WaitForSyncClearArea
                        ? $"wait until {syncName} clears area"
                        : $"wait until {syncName} finishes queue";
                case WaitType.BrakePipeCharged:
                    return $"charge air to {waypoint.WaitBrakePipePsi} psi";
                case WaitType.ConductorTrainPass:
                    if (!string.IsNullOrEmpty(waypoint.WaitForConductorLocoId) && TrainController.Shared != null
                        && TrainController.Shared.TryGetCarForId(waypoint.WaitForConductorLocoId, out Car c))
                        return $"wait for {c.Ident} to pass";
                    return "wait for Conductor train";
                default:
                    return "wait";
            }
        }

        private static string CarName(Car car, string carId)
        {
            if (car == null && !string.IsNullOrEmpty(carId))
                TrainController.Shared?.TryGetCarForId(carId, out car);
            return car != null ? car.Ident.ToString() : "a car";
        }

        private static string DestinationName(ManagedWaypoint waypoint)
        {
            string id = waypoint.UncoupleDestinationId;
            if (string.IsNullOrEmpty(id))
                return "a destination";
            OpsController ops = OpsController.Shared;
            switch (waypoint.UncouplingMode)
            {
                case UncoupleMode.ByDestinationTrack:
                    return ops.AllIndustryComponents.FirstOrDefault(c => c.Identifier == id)?.DisplayName ?? id;
                case UncoupleMode.ByDestinationIndustry:
                    return ops.AllIndustries.FirstOrDefault(i => i.identifier == id)?.name ?? id;
                default:
                    return ops.Areas.FirstOrDefault(a => a.identifier == id)?.name ?? id;
            }
        }

        // The industry track the waypoint is on (with its town), else the town.
        private static string Place(ManagedWaypoint waypoint)
        {
            string key = waypoint.LocationString;
            if (string.IsNullOrEmpty(key))
                return string.Empty;
            if (PlaceByLocation.TryGetValue(key, out string cached))
                return cached;

            string area = waypoint.AreaName ?? string.Empty;
            string place = area;
            Location location = waypoint.Location;
            IndustryComponent onTrack = OpsController.Shared.AllIndustryComponents
                .FirstOrDefault(c => c.TrackSpans.Any(span => span.Contains(location)));
            if (onTrack != null && !string.IsNullOrEmpty(onTrack.DisplayName))
            {
                string track = onTrack.DisplayName;
                place = string.IsNullOrEmpty(area) || track.IndexOf(area, StringComparison.OrdinalIgnoreCase) >= 0
                    ? track
                    : $"{area} {track}";
            }
            PlaceByLocation[key] = place;
            return place;
        }
    }
}
