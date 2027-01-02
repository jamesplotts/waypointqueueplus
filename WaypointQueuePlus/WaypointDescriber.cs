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
                return "couple with " + CarName(waypoint.CouplingSearchResultCar, null) + DescribeSpecificCarEnds(waypoint);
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

        private static string DescribeSpecificCarEnds(ManagedWaypoint waypoint)
        {
            List<string> parts = [];
            if (waypoint.SpecificCarEnd == CoupleCarEndPreference.Opposite)
                parts.Add("opposite end");
            else if (waypoint.SpecificCarEnd == CoupleCarEndPreference.FrontEnd)
                parts.Add("F end");
            else if (waypoint.SpecificCarEnd == CoupleCarEndPreference.RearEnd)
                parts.Add("R end");

            if (waypoint.CoupleBackTrainEnd == ReconnectTrainEnd.Front)
                parts.Add("front");
            else if (waypoint.CoupleBackTrainEnd == ReconnectTrainEnd.Rear)
                parts.Add("rear");

            return parts.Count > 0 ? $" ({string.Join(", ", parts)})" : "";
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
            string verb = waypoint.WillPostCoupleCutDropoff
                ? "drop off"
                : (waypoint.WillPostCoupleCutPickup ? "pick up" : "cut");

            switch (waypoint.UncouplingMode)
            {
                case UncoupleMode.ByCount:
                    int n = waypoint.NumberOfCarsToCut;
                    return $"{verb} {n} car{(n == 1 ? "" : "s")}";
                case UncoupleMode.KeepCount:
                    int k = Math.Max(0, waypoint.NumberOfCarsToCut);
                    return $"keep {k} car{(k == 1 ? "" : "s")}";
                case UncoupleMode.ByDestinationTrack:
                case UncoupleMode.ByDestinationIndustry:
                case UncoupleMode.ByDestinationArea:
                    return waypoint.WillUncoupleByNoDestination
                        ? $"{verb} cars with no destination"
                        : $"{verb} cars for " + DestinationName(waypoint);
                case UncoupleMode.BySpecificCar:
                    return waypoint.WillPostCoupleCutDropoff || waypoint.WillPostCoupleCutPickup
                        ? $"{verb} through " + CarName(waypoint.UncouplingSearchResultCar, null)
                        : "cut at " + CarName(waypoint.UncouplingSearchResultCar, null);
                case UncoupleMode.AllExceptLocomotives:
                    return $"{verb} all cars";
                case UncoupleMode.AllFrontCars:
                    return $"{verb} all front cars";
                case UncoupleMode.AllRearCars:
                    return $"{verb} all rear cars";
                case UncoupleMode.ByOpsPositionStatus:
                    return waypoint.MatchOpsPositionStatus == OpsPositionStatus.NotSpotted
                        ? $"{verb} unspotted cars"
                        : (waypoint.MatchOpsPositionStatus == OpsPositionStatus.None ? $"{verb} unassigned cars" : $"{verb} spotted cars");
                case UncoupleMode.ByLoadStatus:
                    return waypoint.MatchLoadStatus switch
                    {
                        LoadStatusFilter.Loaded => $"{verb} loaded cars",
                        LoadStatusFilter.Empty => $"{verb} empty cars",
                        LoadStatusFilter.WaybillCompleted => $"{verb} completed waybills",
                        _ => $"{verb} cars",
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

        private static string CleanIndustryTrackName(List<IndustryComponent> components)
        {
            if (components == null || components.Count == 0)
                return null;

            // Interchanges host multiple InterchangedIndustryLoader contract components ("<Interchange> to <Customer>")
            // on the same TrackSpans. Prefer the clean Interchange / Industry display name.
            Interchange interchange = components.OfType<Interchange>().FirstOrDefault();
            if (interchange != null)
            {
                return !string.IsNullOrEmpty(interchange.Industry?.DisplayName)
                    ? interchange.Industry.DisplayName
                    : interchange.DisplayName;
            }

            IndustryComponent interchangeLoader = components.FirstOrDefault(c =>
                c?.Industry != null && c.Industry.GetComponentInChildren<Interchange>() != null);
            if (interchangeLoader != null && !string.IsNullOrEmpty(interchangeLoader.Industry.DisplayName))
            {
                return interchangeLoader.Industry.DisplayName;
            }

            var distinctNames = components
                .Select(c => c?.DisplayName)
                .Where(n => !string.IsNullOrEmpty(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (distinctNames.Count > 1)
            {
                string indName = components[0]?.Industry?.DisplayName;
                if (!string.IsNullOrEmpty(indName))
                    return indName;
            }

            return distinctNames.FirstOrDefault();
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
                    IndustryComponent comp = ops.AllIndustryComponents.FirstOrDefault(c => c != null && c.Identifier == id);
                    if (comp != null)
                    {
                        if ((comp is Interchange || comp.Industry?.GetComponentInChildren<Interchange>() != null)
                            && !string.IsNullOrEmpty(comp.Industry?.DisplayName))
                        {
                            return comp.Industry.DisplayName;
                        }
                        if (!string.IsNullOrEmpty(comp.DisplayName))
                            return comp.DisplayName;
                    }
                    return id;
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
            List<IndustryComponent> onTrackAll = OpsController.Shared.AllIndustryComponents
                .Where(c => c != null && c.TrackSpans != null && c.TrackSpans.Any(span => span != null && span.Contains(location)))
                .ToList();
            string track = CleanIndustryTrackName(onTrackAll);
            if (!string.IsNullOrEmpty(track))
            {
                place = string.IsNullOrEmpty(area) || track.IndexOf(area, StringComparison.OrdinalIgnoreCase) >= 0
                    ? track
                    : $"{area} {track}";
            }
            PlaceByLocation[key] = place;
            return place;
        }
    }
}
