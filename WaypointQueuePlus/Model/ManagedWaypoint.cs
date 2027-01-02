using Game;
using KeyValue.Runtime;
using Model;
using Model.AI;
using Model.AI.Waypoints;
using Model.Ops;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using Track;
using Track.Search;
using UnityEngine;
using WaypointQueue.Model;
using static Model.Ops.OpsController;

namespace WaypointQueue
{
    public class ManagedWaypoint : IStorableProperty
    {
        // Used for JSON deserialization
        public ManagedWaypoint() { }

        [JsonProperty]
        public int? Version { get; set; }

        public ManagedWaypoint(BaseLocomotive locomotive, OrderWaypoint orderWaypoint)
        {
            Version = 2;
            LocomotiveId = locomotive?.id ?? null;
            LocationString = orderWaypoint.LocationString;
            CoupleToCarId = orderWaypoint.CoupleToCarId;
            CoupleToCarEnd = orderWaypoint.CoupleToCarEnd;
            ArrivingEnd = orderWaypoint.ArrivingEnd;

            if (ArrivingEnd != WaypointEnd.Nearest && !string.IsNullOrEmpty(LocomotiveId))
            {
                LocomotiveFrontEnd = PosedWaypoint.FrontEnd(locomotive);
            }

            BodyToward = orderWaypoint.BodyToward;
            RequiredTurns = orderWaypoint.RequiredTurns;

            ConnectAirOnCouple = ModLocator.Settings.ConnectAirByDefault;
            ReleaseHandbrakesOnCouple = ModLocator.Settings.ReleaseHandbrakesByDefault;
            ApplyHandbrakesOnUncouple = ModLocator.Settings.ApplyHandbrakesByDefault;
            BleedAirOnUncouple = ModLocator.Settings.BleedAirByDefault;
            BottleAirOnUncouple = !ModLocator.Settings.DoNotBottleAir;

            WillLimitPassingSpeed = !ModLocator.Settings.DoNotLimitPassingSpeedDefault;

            if (ModLocator.Settings.Input.coupleToNearestShortcut.IsPressed() && String.IsNullOrEmpty(orderWaypoint.CoupleToCarId))
            {
                CouplingSearchMode = (ManagedWaypoint.CoupleSearchMode)ModLocator.Settings.DefaultCouplingSearchMode;
            }
            else if (ModLocator.Settings.Input.uncoupleShortcut.IsPressed())
            {
                UncouplingMode = (UncoupleMode)ModLocator.Settings.DefaultUncouplingMode;
            }
            else if (ModLocator.Settings.Input.kickingShortcut.IsPressed())
            {
                UncouplingMode = (UncoupleMode)ModLocator.Settings.DefaultUncouplingMode;
                ConfigureForKicking();
            }

            //if (ModLocator.Settings.AdvancedSettings.EnableThenUncoupleByDefault)
            //{
            //    UncouplingMode = (UncoupleMode) ModLocator.Settings.DefaultUncouplingMode;
            //}

            //if (ModLocator.Settings.AdvancedSettings.ShowPostCouplingCutByDefault && !String.IsNullOrEmpty(coupleToCarId))
            //{
            //    SetDefaultPostCouplingCut();
            //}
        }

        public enum WaitType
        {
            Duration,
            SpecificTime,
            CarsNotSpotted,
            BrakePipeCharged,
            ConductorTrainPass,
            CarsLoaded,
            CarsUnloaded,
            CarsRepaired,
            UntilMorning,
            UntilTomorrow,
            MowWorkDone,
            TrainPass,
            MinCarCount,
            CoachesFull,
            LocoFinishesOrClears
        }

        public enum RunAroundSide
        {
            None,
            Auto,
            Front,
            Rear
        }

        public enum MowWorkCarAction
        {
            None,
            Enable,
            Disable
        }
        public enum PostCoupleCutType
        {
            Pickup,
            Dropoff,
            None
        }
        public enum TodayOrTomorrow
        {
            Today,
            Tomorrow
        }

        public enum CoupleSearchMode
        {
            None,
            Nearest,
            SpecificCar,
            CoupleBack,
            CoupleToWaypointCut
        }

        public enum UncoupleMode
        {
            None,
            ByCount,
            ByDestinationArea,
            ByDestinationIndustry,
            ByDestinationTrack,
            BySpecificCar,
            AllExceptLocomotives,
            ByOpsPositionStatus,
            ByLoadStatus,
            AllFrontCars,
            AllRearCars,
            KeepCount
        }

        public enum ReconnectCutEnd
        {
            Auto = 0,
            SameEnd = 1,
            OppositeEnd = 2
        }

        public enum ReconnectTrainEnd
        {
            Auto = 0,
            Front = 1,
            Rear = 2
        }

        public enum CoupleCarEndPreference
        {
            Auto = 0,
            Opposite = 1,
            FrontEnd = 2,
            RearEnd = 3
        }

        public enum LoadStatusFilter
        {
            Loaded,
            Empty,
            WaybillCompleted
        }

        public enum OpsPositionStatus
        {
            Spotted,
            NotSpotted,
            None
        }

        [JsonProperty]
        public string Id { get; private set; } = Guid.NewGuid().ToString();

        [JsonProperty]
        public string LocomotiveId { get; private set; }

        [JsonIgnore]
        public virtual BaseLocomotive Locomotive
        {
            get
            {
                TrainController.Shared.TryGetCarForId(LocomotiveId, out Car carLoco);
                if (carLoco is BaseLocomotive loco)
                {
                    return loco;
                }
                ModLocator.Loader.LogError($"Failed to resolve locomotive {LocomotiveId} for waypoint");
                return null;
            }
        }

        [JsonProperty]
        public string LocationString { get; private set; }

        private Location _location;

        [JsonIgnore]
        public virtual Location Location
        {
            get
            {
                if (_location != Location.Invalid)
                {
                    return _location;
                }
                try
                {
                    Location loc = Graph.Shared.ResolveLocationString(LocationString);
                    _location = loc.Clamped();
                    return _location;
                }
                catch (Exception e)
                {
                    ModLocator.Loader.LogError($"Failed to resolve location string {LocationString}: {e}");
                    _location = Location.Invalid;
                    return _location;
                }
            }
        }

        [JsonProperty]
        public string CoupleToCarId { get; internal set; }

        [JsonIgnore]
        public Car CoupleToCar { get; internal set; }

        [JsonIgnore]
        public bool IsCoupling
        {
            get
            {
                return !string.IsNullOrEmpty(CoupleToCarId);
            }
        }

        public Car.End? CoupleToCarEnd { get; set; }
        public WaypointEnd ArrivingEnd { get; set; }
        public int PoseIndex { get; set; } = -1;
        public ConsistEnd? LocomotiveFrontEnd { get; set; }
        public BodyToward BodyToward { get; set; }
        public JunctionTurn[] RequiredTurns { get; set; }
        // The mark where the waypoint was originally placed/pivot point,
        // but not necessarily the same location AE will use for waypoint
        public string MarkLocationString { get; set; }

        public bool ConnectAirOnCouple { get; set; }
        public bool ReleaseHandbrakesOnCouple { get; set; }
        public bool HasResolvedBrakeSystemOnCouple { get; set; }
        public bool ApplyHandbrakesOnUncouple { get; set; }
        public bool BleedAirOnUncouple { get; set; }
        public bool BottleAirOnUncouple { get; set; }
        public virtual int NumberOfCarsToCut { get; set; }
        public virtual bool CountUncoupledFromNearestToWaypoint { get; set; } = true;

        [JsonProperty("TakeOrLeaveCut")]
        private PostCoupleCutType _postCouplingCutMode = PostCoupleCutType.None;

        [JsonIgnore]
        public virtual PostCoupleCutType PostCouplingCutMode
        {
            get { return _postCouplingCutMode; }
            set
            {
                _postCouplingCutMode = value;

                if (value == PostCoupleCutType.None)
                {
                    UncouplingMode = UncoupleMode.None;
                }
            }
        }

        public bool TakeUncoupledCarsAsActiveCut { get; set; }

        [JsonIgnore]
        public bool CanRefuelNearby
        {
            get { return RefuelPoint != null && RefuelLoadId != null && RefuelLoadId.Length > 0; }
        }

        [JsonIgnore]
        public Vector3 RefuelPoint
        {
            get
            {
                return SerializableRefuelPoint.ToVector3();
            }
        }

        [JsonProperty]
        public SerializableVector3 SerializableRefuelPoint { get; set; }

        public string RefuelIndustryId { get; set; }
        public string RefuelLoadId { get; set; }
        public float RefuelMaxCapacity { get; set; }
        public bool WillRefuel { get; set; }
        public int RefuelBelowPercent { get; set; } = 100;
        public bool CurrentlyRefueling { get; set; }
        public bool HasCompletedRefueling { get; set; }
        public int RefuelingSpeedLimit { get; set; } = 5;
        public int MaxSpeedAfterRefueling { get; set; }
        public bool RefuelLoaderAnimated { get; set; }
        public List<string> RefuelLocoIdsQueue { get; set; } = [];
        public bool EnableMultipleRefueling { get; set; } = true;
        public string RefuelLoaderRegisteredId { get; set; }
        public bool RepositioningToRetryRefuel { get; set; }

        [JsonIgnore]
        private string _areaName = string.Empty;
        [JsonIgnore]
        public string AreaName
        {
            get
            {
                if (_areaName != string.Empty)
                {
                    return _areaName;
                }
                _areaName = OpsController.Shared.ClosestAreaForGamePosition(Location.GetPosition()).name;
                return _areaName;
            }
        }
        public string TimetableSymbol { get; set; }

        public bool WillWait { get; set; }
        public bool CurrentlyWaiting { get; set; }
        public bool WaitingWasSkipped { get; set; } = false;
        public WaitType WaitMode { get; set; } = WaitType.Duration;
        public string WaitUntilTimeString { get; set; }
        public TodayOrTomorrow WaitUntilDay { get; set; } = TodayOrTomorrow.Today;
        public int WaitForDurationMinutes { get; set; }
        public double WaitUntilGameTotalSeconds { get; set; }
        public OpsPositionStatus WaitUntilWaybillStatus { get; set; } = OpsPositionStatus.NotSpotted;
        public bool StopAtWaypoint { get; set; } = true;
        public bool WillLimitPassingSpeed { get; set; } = true;
        public int WaypointTargetSpeed { get; set; } = 0;
        public bool WillChangeMaxSpeed { get; set; } = false;
        public int MaxSpeedForChange { get; set; }
        public bool UseTrackSpeedLimitForMaxSpeed { get; set; } = false;


        [JsonProperty("CouplingSearchMode")]
        private CoupleSearchMode _couplingSearchMode = CoupleSearchMode.None;

        [JsonIgnore]
        public virtual CoupleSearchMode CouplingSearchMode
        {
            get { return _couplingSearchMode; }
            set
            {
                _couplingSearchMode = value;
                CoupleToCar = null;
                CoupleToCarId = null;
                CouplingSearchText = "";

                //if (value != CoupleSearchMode.None && PostCouplingCutMode == PostCoupleCutType.None &&  ModLocator.Settings.AdvancedSettings.ShowPostCouplingCutByDefault)
                //{
                //    SetDefaultPostCouplingCut();
                //}
            }
        }

        public void RemovePostCouplingCut()
        {
            PostCouplingCutMode = PostCoupleCutType.None;
            UncouplingMode = UncoupleMode.None;
        }

        [JsonProperty("UncouplingMode")]
        private UncoupleMode _uncouplingMode = UncoupleMode.None;

        [JsonIgnore]
        public virtual UncoupleMode UncouplingMode
        {
            get { return _uncouplingMode; }
            set
            {
                _uncouplingMode = value;
            }
        }

        [JsonIgnore]
        public bool WillUncoupleByCount { get { return UncouplingMode == UncoupleMode.ByCount; } }
        [JsonIgnore]
        public bool WillUncoupleKeepCount { get { return UncouplingMode == UncoupleMode.KeepCount; } }
        [JsonIgnore]
        public bool WillUncoupleByDestination { get { return WillUncoupleByDestinationTrack || WillUncoupleByDestinationIndustry || WillUncoupleByDestinationArea; } }
        [JsonIgnore]
        public virtual bool WillUncoupleByNoDestination => UncoupleDestinationId == WaypointResolver.NoDestinationString;
        [JsonIgnore]
        public virtual bool WillUncoupleByDestinationTrack { get { return UncouplingMode == UncoupleMode.ByDestinationTrack; } }
        [JsonIgnore]
        public virtual bool WillUncoupleByDestinationIndustry { get { return UncouplingMode == UncoupleMode.ByDestinationIndustry; } }
        [JsonIgnore]
        public virtual bool WillUncoupleByDestinationArea { get { return UncouplingMode == UncoupleMode.ByDestinationArea; } }
        [JsonIgnore]
        public bool WillUncoupleBySpecificCar { get { return UncouplingMode == UncoupleMode.BySpecificCar; } }
        public bool WillUncoupleByOpsPositionStatus { get { return UncouplingMode == UncoupleMode.ByOpsPositionStatus; } }
        [JsonIgnore]
        public bool WillUncoupleByLoadStatus { get { return UncouplingMode == UncoupleMode.ByLoadStatus; } }
        [JsonIgnore]
        public bool WillUncoupleAllExceptLocomotives { get { return UncouplingMode == UncoupleMode.AllExceptLocomotives; } }
        [JsonIgnore]
        public bool WillUncoupleAllFrontCars { get { return UncouplingMode == UncoupleMode.AllFrontCars; } }
        [JsonIgnore]
        public bool WillUncoupleAllRearCars { get { return UncouplingMode == UncoupleMode.AllRearCars; } }

        [JsonIgnore]
        public bool WillSeekNearestCoupling { get { return CouplingSearchMode == CoupleSearchMode.Nearest; } }
        [JsonIgnore]
        public bool WillSeekSpecificCarCoupling { get { return CouplingSearchMode == CoupleSearchMode.SpecificCar; } }
        [JsonIgnore]
        public bool WillCoupleBack { get { return CouplingSearchMode == CoupleSearchMode.CoupleBack; } }
        [JsonIgnore]
        public bool WillCoupleToWaypointCut { get { return CouplingSearchMode == CoupleSearchMode.CoupleToWaypointCut; } }

        [JsonIgnore]
        public bool WillPostCoupleCutPickup => HasAnyCouplingOrders && PostCouplingCutMode == PostCoupleCutType.Pickup;
        [JsonIgnore]
        public bool WillPostCoupleCutDropoff => HasAnyCouplingOrders && PostCouplingCutMode == PostCoupleCutType.Dropoff;

        public bool CurrentlyCouplingNearby { get; set; }
        public bool CurrentlyCouplingSpecificCar { get; set; }
        public bool CurrentlyCouplingBack { get; set; }
        public string CoupleBackFromWaypointId { get; set; } = string.Empty;
        public ReconnectCutEnd CoupleBackCutEnd { get; set; } = ReconnectCutEnd.Auto;
        public ReconnectTrainEnd CoupleBackTrainEnd { get; set; } = ReconnectTrainEnd.Auto;
        public CoupleCarEndPreference SpecificCarEnd { get; set; } = CoupleCarEndPreference.Auto;
        public string DeliveryTrackPositionId { get; set; } = string.Empty;

        [JsonIgnore]
        public bool HasAnyCouplingOrders { get { return IsCoupling || WillSeekNearestCoupling || WillSeekSpecificCarCoupling || WillCoupleBack || WillCoupleToWaypointCut; } }
        [JsonIgnore]
        public bool HasAnyUncouplingOrders { get { return UncouplingMode != UncoupleMode.None; } }
        [JsonIgnore]
        public bool HasAnyCutOrders => HasAnyUncouplingOrders || (HasAnyCouplingOrders && HasAnyPostCouplingCutOrders);
        [JsonIgnore]
        public bool HasAnyPostCouplingCutOrders => HasAnyCouplingOrders && PostCouplingCutMode != PostCoupleCutType.None;

        [Obsolete("Use CouplingSearchMode instead")]
        [JsonProperty]
        private bool SeekNearbyCoupling { get; set; } = false;
        public bool OnlySeekNearbyOnTrackAhead { get; set; } = true;

        public string CouplingSearchText { get; set; } = "";

        public string CouplingSearchResultCarId { get; set; } = "";

        [JsonIgnore]
        public Car CouplingSearchResultCar
        {
            get
            {
                // O(1) lookup by id
                if (!String.IsNullOrEmpty(CouplingSearchResultCarId) && TrainController.Shared.TryGetCarForId(CouplingSearchResultCarId, out Car car))
                {
                    return car;
                }

                if (!String.IsNullOrEmpty(CouplingSearchText))
                {
                    // O(n) worst case for searching all cars by Ident text
                    car = TrainController.Shared.CarForString(CouplingSearchText);
                    CouplingSearchResultCarId = car?.id ?? "";
                    return car;
                }
                return null;
            }
        }

        public string UncouplingSearchText { get; set; } = "";
        public string UncouplingSearchResultCarId { get; set; } = "";

        [JsonIgnore]
        public Car UncouplingSearchResultCar
        {
            get
            {
                // O(1) lookup by id
                if (!String.IsNullOrEmpty(UncouplingSearchResultCarId) && TrainController.Shared.TryGetCarForId(UncouplingSearchResultCarId, out Car car))
                {
                    return car;
                }

                if (!String.IsNullOrEmpty(UncouplingSearchText))
                {
                    // O(n) worst case for searching all cars by Ident text
                    car = TrainController.Shared.CarForString(UncouplingSearchText);
                    UncouplingSearchResultCarId = car?.id ?? "";
                    return car;
                }
                return null;
            }
        }
        public string DestinationSearchText { get; set; } = "";
        public virtual string UncoupleDestinationId { get; set; } = "";
        public virtual bool ExcludeMatchingCarsFromCut { get; set; }
        public OpsPositionStatus MatchOpsPositionStatus { get; set; } = OpsPositionStatus.Spotted;
        public LoadStatusFilter MatchLoadStatus { get; set; } = LoadStatusFilter.Loaded;
        public int WaitBrakePipePsi { get; set; } = 65;
        public string WaitForConductorLocoId { get; set; } = string.Empty;
        public string WaitForTrainLocoId { get; set; } = string.Empty;
        public int WaitMinCarCount { get; set; } = 1;
        public string WaitCoachesOrLeaveAtTime { get; set; } = string.Empty;
        public string WaitForSyncLocoId { get; set; } = string.Empty;
        public bool WaitForSyncClearArea { get; set; }
        public bool StartConductorOnComplete { get; set; }
        public MowWorkCarAction MowAction { get; set; } = MowWorkCarAction.None;
        public int MowMaintainToClass { get; set; } = 0;
        public bool MowContinueIfOutOfMaterials { get; set; } = false;
        public bool HasAppliedMowAction { get; set; }

        // Smart switching & Turntable orders
        public bool SmartDeadEndEntrance { get; set; }
        public RunAroundSide RunAroundMode { get; set; } = RunAroundSide.None;
        public bool CurrentlyRunningAround { get; set; }
        public bool HasCompletedRunAround { get; set; }
        public string RunAroundFarCarId { get; set; } = string.Empty;
        public Car.End? RunAroundFarCarEnd { get; set; }
        public RunAroundSide RunAroundResolvedSide { get; set; } = RunAroundSide.None;

        public string TurntableId { get; set; } = string.Empty;
        public int? TurntableExitIndex { get; set; }
        public bool TurntableTenderFirst { get; set; }
        public string TurntableRunState { get; set; } = string.Empty;
        public bool HasCompletedTurntable { get; set; }
        [JsonIgnore]
        public bool IsTurntableOrder => !string.IsNullOrEmpty(TurntableId);

        // Execute orders at the train's current position without sending a movement waypoint to AE
        public bool ExecuteInPlace { get; set; }

        // Passenger station order
        public string StationId { get; set; } = string.Empty;
        public string StationTrackSpanId { get; set; } = string.Empty;
        [JsonIgnore]
        public bool IsStationOrder => !string.IsNullOrEmpty(StationId);

        public bool MoveTrainPastWaypoint { get; set; }
        public bool HasMovedPastWaypoint { get; set; }
        public bool CurrentlyWaitingBeforeCutting { get; set; }

        public string StatusLabel { get; set; } = "Inactive";
        public string Name { get; set; } = string.Empty;
        public string Notes { get; set; } = string.Empty;

        public List<WaypointError> Errors { get; set; } = [];

        private void SetDefaultPostCouplingCut()
        {
            PostCouplingCutMode = (PostCoupleCutType)ModLocator.Settings.DefaultPostCouplingCutMode;
            UncouplingMode = (UncoupleMode)ModLocator.Settings.DefaultPostCouplingCutUncouplingMode;
        }

        public bool IsValidForRoute()
        {
            bool validLocation = TryResolveLocation(out Location loc);
            bool validCoupleToCar = String.IsNullOrEmpty(CoupleToCarId) || TryResolveCoupleToCar(out Car coupleToCar);

            return validLocation && validCoupleToCar;
        }

        public bool IsValidForQueue()
        {
            return IsValidForRoute() && Locomotive != null;
        }

        internal void HandleMigration()
        {
            if (!Version.HasValue)
            {
                MigrateFromVersion0To1();
            }
        }

        private void MigrateFromVersion0To1()
        {
            ModLocator.Loader.LogDebug($"Migrating waypoint {Id} from version 0 to version 1");
            Version = 1;
#pragma warning disable 0618
            // below is the only area where this obsolete field should be used
            if (SeekNearbyCoupling)
            {
                ModLocator.Loader.LogDebug($"Setting waypoint id {Id} CouplingSearchMode to Nearest as migration from SeekNearbyCoupling");
                CouplingSearchMode = CoupleSearchMode.Nearest;
                SeekNearbyCoupling = false; // set to false so it doesn't get saved as true in the future
            }
#pragma warning restore 0618

            if (HasAnyCouplingOrders && NumberOfCarsToCut == 0 && (PostCouplingCutMode == PostCoupleCutType.Pickup || PostCouplingCutMode == PostCoupleCutType.Dropoff))
            {
                ModLocator.Loader.LogDebug($"Setting waypoint id {Id} PostCouplingCutMode to none since there are coupling orders with zero cars to cut for a pickup or dropoff");
                PostCouplingCutMode = PostCoupleCutType.None;
            }

            if (!HasAnyCouplingOrders && UncouplingMode == UncoupleMode.None && NumberOfCarsToCut > 0)
            {
                ModLocator.Loader.LogDebug($"Setting waypoint id {Id} UncouplingMode to ByCount since there are {NumberOfCarsToCut} cars to cut");
                UncouplingMode = UncoupleMode.ByCount;
            }
        }

        public bool TryResolveLocomotive(out Car loco)
        {
            // loco is null if false
            if (TrainController.Shared.TryGetCarForId(LocomotiveId, out loco))
            {
                ModLocator.Loader.LogDebug($"Loaded locomotive {loco.Ident} for ManagedWaypoint");
            }
            else
            {
                ModLocator.Loader.LogError($"Failed to resolve locomotive {LocomotiveId} for waypoint {Id}");
            }
            return loco != null;
        }

        public bool TryResolveLocation(out Location loc)
        {
            try
            {
                loc = Graph.Shared.ResolveLocationString(LocationString);
                ModLocator.Loader.LogDebug($"Loaded clamped location {Location} with area {AreaName} for waypoint {Id}");
                return true;
            }
            catch (Exception e)
            {
                ModLocator.Loader.LogError($"Failed to resolve location string {LocationString}: {e}");
                loc = default;
                return false;
            }
        }

        public bool TryResolveCoupleToCar(out Car car)
        {
            if (String.IsNullOrEmpty(CoupleToCarId))
            {
                car = null;
                return false;
            }

            try
            {
                TrainController.Shared.TryGetCarForId(CoupleToCarId, out car);
                CoupleToCar = car;
                return true;
            }
            catch (Exception e)
            {
                ModLocator.Loader.LogError($"Failed to resolve car id {CoupleToCarId}: {e}");
            }
            car = null;
            return false;
        }

        public bool CheckValidUncoupleDestinationId()
        {
            if (string.IsNullOrEmpty(UncoupleDestinationId))
            {
                return true;
            }

            if (WillUncoupleByDestinationTrack)
            {
                return HasValidTrackDestinationId();
            }

            if (WillUncoupleByDestinationIndustry)
            {
                return HasValidIndustryDestinationId();
            }

            if (WillUncoupleByDestinationArea)
            {
                return HasValidAreaDestinationId();
            }
            return true;
        }

        public bool HasValidTrackDestinationId()
        {
            try
            {
                OpsCarPosition destinationMatch = OpsController.Shared.ResolveOpsCarPosition(UncoupleDestinationId);
                return true;
            }
            catch (InvalidOpsCarPositionException)
            {
                ModLocator.Loader.LogError($"Failed to resolve track destination by id {UncoupleDestinationId}  for waypoint id {Id}");
                return false;
            }
        }

        public bool HasValidIndustryDestinationId()
        {
            Industry industryMatch = OpsController.Shared.AllIndustries.Where(i => i.identifier == UncoupleDestinationId).FirstOrDefault();
            if (industryMatch == null)
            {
                ModLocator.Loader.LogError($"Failed to resolve industry by id {UncoupleDestinationId} for waypoint id {Id}");
                return false;
            }
            return true;
        }

        public bool HasValidAreaDestinationId()
        {
            Area areaMatch = OpsController.Shared.Areas.Where(i => i.identifier == UncoupleDestinationId).FirstOrDefault();
            if (areaMatch == null)
            {
                ModLocator.Loader.LogError($"Failed to resolve area by id {UncoupleDestinationId} for waypoint id {Id}");
                return false;
            }
            return true;
        }

        public void SetWaitUntilByMinutes(int inputMinutesAfterMidnight, out GameDateTime waitUntilTime)
        {
            GameDateTime currentTime = TimeWeather.Now;
            int day = WaitUntilDay == TodayOrTomorrow.Today ? currentTime.Day : currentTime.Day + 1;
            waitUntilTime = new GameDateTime(day, 0).AddingMinutes(inputMinutesAfterMidnight);
            WaitUntilGameTotalSeconds = waitUntilTime.TotalSeconds;
        }

        public void ConfigureForKicking()
        {
            StopAtWaypoint = false;
            WillLimitPassingSpeed = true;
            WaypointTargetSpeed = ModLocator.Settings.PassingSpeedForKickingCars;
            if (ModLocator.Settings.UncheckAirAndBrakesForKick)
            {
                ApplyHandbrakesOnUncouple = false;
                BleedAirOnUncouple = false;
            }
        }

        public void ClearWaiting()
        {
            if (CurrentlyWaiting)
            {
                WaitingWasSkipped = true;
            }
            ModLocator.Loader.LogDebug($"Clear waiting for {Locomotive?.Ident} at {LocationString}");
            WillWait = false;
            CurrentlyWaiting = false;
            WaitMode = WaitType.Duration;
            WaitUntilTimeString = "";
            WaitUntilDay = TodayOrTomorrow.Today;
            WaitForDurationMinutes = 0;
            WaitUntilGameTotalSeconds = 0;
            WaitForConductorLocoId = "";
            WaitForTrainLocoId = "";
            WaitCoachesOrLeaveAtTime = "";
            WaitForSyncLocoId = "";
            WaitForSyncClearArea = false;
        }

        /// <summary>
        /// Ends an active wait without wiping the configured wait settings, so repeating queues
        /// run the same wait again on the next lap.
        /// </summary>
        public void FinishWaiting()
        {
            CurrentlyWaiting = false;
            WaitUntilGameTotalSeconds = 0;
        }

        /// <summary>
        /// Skips the current active wait immediately while preserving the wait configuration for future laps.
        /// </summary>
        public void SkipCurrentWait()
        {
            if (CurrentlyWaiting)
            {
                WaitingWasSkipped = true;
            }
            CurrentlyWaiting = false;
            WaitUntilGameTotalSeconds = 0;
        }

        /// <summary>
        /// Resets transient runtime execution flags while keeping all user-configured waypoint orders intact,
        /// allowing the waypoint to run cleanly on the next lap of a repeating queue.
        /// </summary>
        public void ResetForNextLap()
        {
            StatusLabel = "Inactive";
            CurrentlyWaiting = false;
            WaitingWasSkipped = false;
            WaitUntilGameTotalSeconds = 0;
            CurrentlyRefueling = false;
            HasCompletedRefueling = false;
            RefuelLoaderAnimated = false;
            RepositioningToRetryRefuel = false;
            RefuelLocoIdsQueue = [];
            CurrentlyCouplingNearby = false;
            CurrentlyCouplingSpecificCar = false;
            CurrentlyCouplingBack = false;
            CurrentlyWaitingBeforeCutting = false;
            HasResolvedBrakeSystemOnCouple = false;
            HasMovedPastWaypoint = false;
            HasAppliedMowAction = false;
            CurrentlyRunningAround = false;
            HasCompletedRunAround = false;
            RunAroundFarCarId = "";
            RunAroundFarCarEnd = null;
            RunAroundResolvedSide = RunAroundSide.None;
            TurntableRunState = "";
            HasCompletedTurntable = false;
            if (_couplingSearchMode != CoupleSearchMode.None)
            {
                CoupleToCarId = null;
                CoupleToCar = null;
            }
            Errors = [];

            if (!string.IsNullOrEmpty(MarkLocationString))
            {
                try
                {
                    Location original = Graph.Shared.ResolveLocationString(MarkLocationString);
                    OverwriteLocation(original);
                }
                catch { }
            }
        }

        public ManagedWaypoint DuplicateForSameLoco()
        {
            var copy = FromPropertyValue(ToPropertyValue());
            copy.Id = Guid.NewGuid().ToString();
            copy.ResetForNextLap();
            return copy;
        }

        public void ClearRefueling()
        {
            WillRefuel = false;
            RefuelLoadId = null;
            RefuelIndustryId = null;
        }

        public void ClearCoupling()
        {
            CoupleToCarId = null;
            CoupleToCar = null;
            CouplingSearchMode = CoupleSearchMode.None;
            CouplingSearchText = String.Empty;
            PostCouplingCutMode = PostCoupleCutType.None;
        }

        public void OverwriteLocation(Location loc)
        {
            Location clampedLocation = loc.Clamped();
            _location = clampedLocation;
            LocationString = Graph.LocationToString(clampedLocation);
        }

        public bool TryCopyForRoute(out ManagedWaypoint copy, BaseLocomotive loco = null)
        {
            if (IsValidForRoute())
            {
                copy = ManagedWaypoint.FromPropertyValue(this.ToPropertyValue());
                copy.Id = Guid.NewGuid().ToString();
                copy.LocomotiveId = loco?.id ?? null;
                copy.ResetForNextLap();
                return true;
            }
            else
            {
                copy = null;
                return false;
            }
        }

        public override string ToString()
        {
            return JsonConvert.SerializeObject(this, Formatting.Indented);
        }

        public override bool Equals(object obj)
        {
            if (obj == null || GetType() != obj.GetType())
            {
                return false;
            }

            var other = (ManagedWaypoint)obj;

            return Id == other.Id &&
                   LocomotiveId == other.LocomotiveId &&
                   LocationString == other.LocationString &&
                   CoupleToCarId == other.CoupleToCarId &&
                   ArrivingEnd == other.ArrivingEnd &&
                   LocomotiveFrontEnd == other.LocomotiveFrontEnd &&
                   BodyToward == other.BodyToward &&
                   CoupleToCarEnd == other.CoupleToCarEnd &&
                   PoseIndex == other.PoseIndex &&
                   TurnsEqual(RequiredTurns, other.RequiredTurns) &&
                   ConnectAirOnCouple == other.ConnectAirOnCouple &&
                   ReleaseHandbrakesOnCouple == other.ReleaseHandbrakesOnCouple &&
                   HasResolvedBrakeSystemOnCouple == other.HasResolvedBrakeSystemOnCouple &&
                   ApplyHandbrakesOnUncouple == other.ApplyHandbrakesOnUncouple &&
                   BleedAirOnUncouple == other.BleedAirOnUncouple &&
                   BottleAirOnUncouple == other.BottleAirOnUncouple &&
                   NumberOfCarsToCut == other.NumberOfCarsToCut &&
                   CountUncoupledFromNearestToWaypoint == other.CountUncoupledFromNearestToWaypoint &&
                   PostCouplingCutMode == other.PostCouplingCutMode &&
                   TakeUncoupledCarsAsActiveCut == other.TakeUncoupledCarsAsActiveCut &&
                   SerializableRefuelPoint.Equals(other.SerializableRefuelPoint) &&
                   RefuelIndustryId == other.RefuelIndustryId &&
                   RefuelLoadId == other.RefuelLoadId &&
                   RefuelMaxCapacity.Equals(other.RefuelMaxCapacity) &&
                   WillRefuel == other.WillRefuel &&
                   RefuelBelowPercent == other.RefuelBelowPercent &&
                   CurrentlyRefueling == other.CurrentlyRefueling &&
                   HasCompletedRefueling == other.HasCompletedRefueling &&
                   RepositioningToRetryRefuel == other.RepositioningToRetryRefuel &&
                   RefuelingSpeedLimit == other.RefuelingSpeedLimit &&
                   MaxSpeedAfterRefueling == other.MaxSpeedAfterRefueling &&
                   RefuelLoaderAnimated == other.RefuelLoaderAnimated &&
                   RefuelLocoIdsQueue.SequenceEqual(other.RefuelLocoIdsQueue) &&
                   RefuelLoaderRegisteredId == other.RefuelLoaderRegisteredId &&
                   EnableMultipleRefueling == other.EnableMultipleRefueling &&
                   TimetableSymbol == other.TimetableSymbol &&
                   WillWait == other.WillWait &&
                   CurrentlyWaiting == other.CurrentlyWaiting &&
                   WaitingWasSkipped == other.WaitingWasSkipped &&
                   WaitMode == other.WaitMode &&
                   WaitUntilTimeString == other.WaitUntilTimeString &&
                   WaitUntilDay == other.WaitUntilDay &&
                   WaitForDurationMinutes == other.WaitForDurationMinutes &&
                   WaitUntilGameTotalSeconds == other.WaitUntilGameTotalSeconds &&
                   WaitUntilWaybillStatus == other.WaitUntilWaybillStatus &&
                   StopAtWaypoint == other.StopAtWaypoint &&
                   WillLimitPassingSpeed == other.WillLimitPassingSpeed &&
                   WaypointTargetSpeed == other.WaypointTargetSpeed &&
                   WillChangeMaxSpeed == other.WillChangeMaxSpeed &&
                   MaxSpeedForChange == other.MaxSpeedForChange &&
                   UseTrackSpeedLimitForMaxSpeed == other.UseTrackSpeedLimitForMaxSpeed &&
                   CouplingSearchMode == other.CouplingSearchMode &&
                   UncouplingMode == other.UncouplingMode &&
                   CurrentlyCouplingNearby == other.CurrentlyCouplingNearby &&
                   CurrentlyCouplingSpecificCar == other.CurrentlyCouplingSpecificCar &&
                   CurrentlyCouplingBack == other.CurrentlyCouplingBack &&
                   (CoupleBackFromWaypointId ?? "") == (other.CoupleBackFromWaypointId ?? "") &&
                   CoupleBackCutEnd == other.CoupleBackCutEnd &&
                   CoupleBackTrainEnd == other.CoupleBackTrainEnd &&
                   SpecificCarEnd == other.SpecificCarEnd &&
                   (DeliveryTrackPositionId ?? "") == (other.DeliveryTrackPositionId ?? "") &&
                   OnlySeekNearbyOnTrackAhead == other.OnlySeekNearbyOnTrackAhead &&
                   CouplingSearchText == other.CouplingSearchText &&
                   UncouplingSearchText == other.UncouplingSearchText &&
                   DestinationSearchText == other.DestinationSearchText &&
                   UncoupleDestinationId == other.UncoupleDestinationId &&
                   ExcludeMatchingCarsFromCut == other.ExcludeMatchingCarsFromCut &&
                   MatchOpsPositionStatus == other.MatchOpsPositionStatus &&
                   MatchLoadStatus == other.MatchLoadStatus &&
                   WaitBrakePipePsi == other.WaitBrakePipePsi &&
                   WaitForConductorLocoId == other.WaitForConductorLocoId &&
                   (WaitForTrainLocoId ?? "") == (other.WaitForTrainLocoId ?? "") &&
                   WaitMinCarCount == other.WaitMinCarCount &&
                   (WaitCoachesOrLeaveAtTime ?? "") == (other.WaitCoachesOrLeaveAtTime ?? "") &&
                   (WaitForSyncLocoId ?? "") == (other.WaitForSyncLocoId ?? "") &&
                   WaitForSyncClearArea == other.WaitForSyncClearArea &&
                   StartConductorOnComplete == other.StartConductorOnComplete &&
                   MowAction == other.MowAction &&
                   MowMaintainToClass == other.MowMaintainToClass &&
                   MowContinueIfOutOfMaterials == other.MowContinueIfOutOfMaterials &&
                   HasAppliedMowAction == other.HasAppliedMowAction &&
                   SmartDeadEndEntrance == other.SmartDeadEndEntrance &&
                   RunAroundMode == other.RunAroundMode &&
                   CurrentlyRunningAround == other.CurrentlyRunningAround &&
                   HasCompletedRunAround == other.HasCompletedRunAround &&
                   (RunAroundFarCarId ?? "") == (other.RunAroundFarCarId ?? "") &&
                   RunAroundFarCarEnd == other.RunAroundFarCarEnd &&
                   RunAroundResolvedSide == other.RunAroundResolvedSide &&
                   (TurntableId ?? "") == (other.TurntableId ?? "") &&
                   TurntableExitIndex == other.TurntableExitIndex &&
                   TurntableTenderFirst == other.TurntableTenderFirst &&
                   (TurntableRunState ?? "") == (other.TurntableRunState ?? "") &&
                   HasCompletedTurntable == other.HasCompletedTurntable &&
                   ExecuteInPlace == other.ExecuteInPlace &&
                   (StationId ?? "") == (other.StationId ?? "") &&
                   (StationTrackSpanId ?? "") == (other.StationTrackSpanId ?? "") &&
                   MoveTrainPastWaypoint == other.MoveTrainPastWaypoint &&
                   HasMovedPastWaypoint == other.HasMovedPastWaypoint &&
                   CurrentlyWaitingBeforeCutting == other.CurrentlyWaitingBeforeCutting &&
                   StatusLabel == other.StatusLabel &&
                   Name == other.Name &&
                   Notes == other.Notes &&
                   Errors.SequenceEqual(other.Errors);
        }

        private static bool TurnsEqual(JunctionTurn[] a, JunctionTurn[] b)
        {
            if (a == b)
            {
                return true;
            }

            if (a == null || b == null || a.Length != b.Length)
            {
                return false;
            }

            for (int i = 0; i < a.Length; i++)
            {
                if (!a[i].Equals(b[i]))
                {
                    return false;
                }
            }

            return true;
        }

        public override int GetHashCode()
        {
            return Id.GetHashCode();
        }

        public Value ToPropertyValue()
        {
            var encodedTurnsArray = OrderWaypoint.EncodeTurns(RequiredTurns);

            var dictionary = new Dictionary<string, Value>
            {
                [ValueKeys.Id] = Value.String(Id),
                [ValueKeys.Name] = Value.String(Name),
                [ValueKeys.Version] = Value.Int(Version ?? 0),
                [ValueKeys.LocomotiveId] = Value.String(LocomotiveId),
                [ValueKeys.LocationString] = Value.String(LocationString),
                [ValueKeys.CoupleToCarId] = Value.String(CoupleToCarId),
                [ValueKeys.ArrivingEnd] = Value.Int((int)ArrivingEnd),
                [ValueKeys.BodyToward] = Value.Int((int)BodyToward),
                [ValueKeys.PoseIndex] = Value.Int(PoseIndex),
                [ValueKeys.ConnectAirOnCouple] = Value.Bool(ConnectAirOnCouple),
                [ValueKeys.ReleaseHandbrakesOnCouple] = Value.Bool(ReleaseHandbrakesOnCouple),
                [ValueKeys.HasResolvedBrakeSystemOnCouple] = Value.Bool(HasResolvedBrakeSystemOnCouple),
                [ValueKeys.ApplyHandbrakesOnUncouple] = Value.Bool(ApplyHandbrakesOnUncouple),
                [ValueKeys.BleedAirOnUncouple] = Value.Bool(BleedAirOnUncouple),
                [ValueKeys.BottleAirOnUncouple] = Value.Bool(BottleAirOnUncouple),
                [ValueKeys.NumberOfCarsToCut] = Value.Int(NumberOfCarsToCut),
                [ValueKeys.CountUncoupledFromNearestToWaypoint] = Value.Bool(CountUncoupledFromNearestToWaypoint),
                [ValueKeys.PostCouplingCutMode] = Value.Int((int)_postCouplingCutMode),
                [ValueKeys.TakeUncoupledCarsAsActiveCut] = Value.Bool(TakeUncoupledCarsAsActiveCut),
                [ValueKeys.SerializableRefuelPoint] = SerializableRefuelPoint.ToPropertyValue(),
                [ValueKeys.RefuelIndustryId] = Value.String(RefuelIndustryId),
                [ValueKeys.RefuelLoadName] = Value.String(RefuelLoadId),
                [ValueKeys.RefuelMaxCapacity] = Value.Float(RefuelMaxCapacity),
                [ValueKeys.WillRefuel] = Value.Bool(WillRefuel),
                [ValueKeys.RefuelBelowPercent] = Value.Int(RefuelBelowPercent),
                [ValueKeys.CurrentlyRefueling] = Value.Bool(CurrentlyRefueling),
                [ValueKeys.HasCompletedRefueling] = Value.Bool(HasCompletedRefueling),
                [ValueKeys.RepositioningToRetryRefuel] = Value.Bool(RepositioningToRetryRefuel),
                [ValueKeys.RefuelingSpeedLimit] = Value.Int(RefuelingSpeedLimit),
                [ValueKeys.MaxSpeedAfterRefueling] = Value.Int(MaxSpeedAfterRefueling),
                [ValueKeys.RefuelLoaderAnimated] = Value.Bool(RefuelLoaderAnimated),
                [ValueKeys.RefuelLocoIdsQueue] = Value.Array(RefuelLocoIdsQueue.Select(x => Value.String(x)).ToList()),
                [ValueKeys.EnableMultipleRefueling] = Value.Bool(EnableMultipleRefueling),
                [ValueKeys.RefuelLoaderRegisteredId] = Value.String(RefuelLoaderRegisteredId),
                [ValueKeys.TimetableSymbol] = Value.String(TimetableSymbol),
                [ValueKeys.WillWait] = Value.Bool(WillWait),
                [ValueKeys.CurrentlyWaiting] = Value.Bool(CurrentlyWaiting),
                [ValueKeys.WaitingWasSkipped] = Value.Bool(WaitingWasSkipped),
                [ValueKeys.WaitMode] = Value.Int((int)WaitMode),
                [ValueKeys.WaitUntilTimeString] = Value.String(WaitUntilTimeString),
                [ValueKeys.WaitUntilDay] = Value.Int((int)WaitUntilDay),
                [ValueKeys.WaitForDurationMinutes] = Value.Int(WaitForDurationMinutes),
                [ValueKeys.WaitUntilGameTotalSeconds] = Value.String(WaitUntilGameTotalSeconds.ToString()),
                [ValueKeys.WaitUntilWaybillStatus] = Value.Int((int)WaitUntilWaybillStatus),
                [ValueKeys.StopAtWaypoint] = Value.Bool(StopAtWaypoint),
                [ValueKeys.WillLimitPassingSpeed] = Value.Bool(WillLimitPassingSpeed),
                [ValueKeys.WaypointTargetSpeed] = Value.Int(WaypointTargetSpeed),
                [ValueKeys.WillChangeMaxSpeed] = Value.Bool(WillChangeMaxSpeed),
                [ValueKeys.MaxSpeedForChange] = Value.Int(MaxSpeedForChange),
                [ValueKeys.UseTrackSpeedLimitForMaxSpeed] = Value.Bool(UseTrackSpeedLimitForMaxSpeed),
                [ValueKeys.CouplingSearchMode] = Value.Int((int)_couplingSearchMode),
                [ValueKeys.UncouplingMode] = Value.Int((int)_uncouplingMode),
                [ValueKeys.CurrentlyCouplingNearby] = Value.Bool(CurrentlyCouplingNearby),
                [ValueKeys.CurrentlyCouplingSpecificCar] = Value.Bool(CurrentlyCouplingSpecificCar),
                [ValueKeys.CurrentlyCouplingBack] = Value.Bool(CurrentlyCouplingBack),
                [ValueKeys.CoupleBackFromWaypointId] = Value.String(CoupleBackFromWaypointId ?? ""),
                [ValueKeys.CoupleBackCutEnd] = Value.Int((int)CoupleBackCutEnd),
                [ValueKeys.CoupleBackTrainEnd] = Value.Int((int)CoupleBackTrainEnd),
                [ValueKeys.SpecificCarEnd] = Value.Int((int)SpecificCarEnd),
                [ValueKeys.DeliveryTrackPositionId] = Value.String(DeliveryTrackPositionId ?? ""),
                [ValueKeys.OnlySeekNearbyOnTrackAhead] = Value.Bool(OnlySeekNearbyOnTrackAhead),
                [ValueKeys.CouplingSearchText] = Value.String(CouplingSearchText),
                [ValueKeys.CouplingSearchResultCarId] = Value.String(CouplingSearchResultCarId),
                [ValueKeys.UncouplingSearchText] = Value.String(UncouplingSearchText),
                [ValueKeys.UncouplingSearchResultCarId] = Value.String(UncouplingSearchResultCarId),
                [ValueKeys.DestinationSearchText] = Value.String(DestinationSearchText),
                [ValueKeys.UncoupleDestinationId] = Value.String(UncoupleDestinationId),
                [ValueKeys.OpsPositionStatus] = Value.Int((int)MatchOpsPositionStatus),
                [ValueKeys.MatchLoadStatus] = Value.Int((int)MatchLoadStatus),
                [ValueKeys.WaitBrakePipePsi] = Value.Int(WaitBrakePipePsi),
                [ValueKeys.WaitForConductorLocoId] = Value.String(WaitForConductorLocoId ?? ""),
                [ValueKeys.WaitForTrainLocoId] = Value.String(WaitForTrainLocoId ?? ""),
                [ValueKeys.WaitMinCarCount] = Value.Int(WaitMinCarCount),
                [ValueKeys.WaitCoachesOrLeaveAtTime] = Value.String(WaitCoachesOrLeaveAtTime ?? ""),
                [ValueKeys.WaitForSyncLocoId] = Value.String(WaitForSyncLocoId ?? ""),
                [ValueKeys.WaitForSyncClearArea] = Value.Bool(WaitForSyncClearArea),
                [ValueKeys.StartConductorOnComplete] = Value.Bool(StartConductorOnComplete),
                [ValueKeys.MowAction] = Value.Int((int)MowAction),
                [ValueKeys.MowMaintainToClass] = Value.Int(MowMaintainToClass),
                [ValueKeys.MowContinueIfOutOfMaterials] = Value.Bool(MowContinueIfOutOfMaterials),
                [ValueKeys.HasAppliedMowAction] = Value.Bool(HasAppliedMowAction),
                [ValueKeys.SmartDeadEndEntrance] = Value.Bool(SmartDeadEndEntrance),
                [ValueKeys.RunAroundMode] = Value.Int((int)RunAroundMode),
                [ValueKeys.CurrentlyRunningAround] = Value.Bool(CurrentlyRunningAround),
                [ValueKeys.HasCompletedRunAround] = Value.Bool(HasCompletedRunAround),
                [ValueKeys.RunAroundFarCarId] = Value.String(RunAroundFarCarId ?? ""),
                [ValueKeys.RunAroundResolvedSide] = Value.Int((int)RunAroundResolvedSide),
                [ValueKeys.TurntableId] = Value.String(TurntableId ?? ""),
                [ValueKeys.TurntableTenderFirst] = Value.Bool(TurntableTenderFirst),
                [ValueKeys.TurntableRunState] = Value.String(TurntableRunState ?? ""),
                [ValueKeys.HasCompletedTurntable] = Value.Bool(HasCompletedTurntable),
                [ValueKeys.ExecuteInPlace] = Value.Bool(ExecuteInPlace),
                [ValueKeys.StationId] = Value.String(StationId ?? ""),
                [ValueKeys.StationTrackSpanId] = Value.String(StationTrackSpanId ?? ""),
                [ValueKeys.ExcludeMatchingCarsFromCut] = Value.Bool(ExcludeMatchingCarsFromCut),
                [ValueKeys.MoveTrainPastWaypoint] = Value.Bool(MoveTrainPastWaypoint),
                [ValueKeys.HasMovedPastWaypoint] = Value.Bool(HasMovedPastWaypoint),
                [ValueKeys.CurrentlyWaitingBeforeCutting] = Value.Bool(CurrentlyWaitingBeforeCutting),
                [ValueKeys.StatusLabel] = Value.String(StatusLabel),
                [ValueKeys.Errors] = Value.Array(Errors.Select(e => e.ToPropertyValue()).ToList()),
            };

            if (encodedTurnsArray != null)
            {
                dictionary.Add(ValueKeys.RequiredTurns, Value.Array(encodedTurnsArray.Select((Func<string, Value>)((string id) => id)).ToList()));
            }

            if (CoupleToCarEnd.HasValue)
            {
                dictionary.Add(ValueKeys.CoupleToCarEnd, Value.Int((int)CoupleToCarEnd.Value));
            }

            if (LocomotiveFrontEnd.HasValue)
            {
                dictionary.Add(ValueKeys.LocomotiveFrontEnd, Value.Int((int)LocomotiveFrontEnd.Value));
            }

            if (RunAroundFarCarEnd.HasValue)
            {
                dictionary.Add(ValueKeys.RunAroundFarCarEnd, Value.Int((int)RunAroundFarCarEnd.Value));
            }

            if (TurntableExitIndex.HasValue)
            {
                dictionary.Add(ValueKeys.TurntableExitIndex, Value.Int(TurntableExitIndex.Value));
            }

            return Value.Dictionary(dictionary.ToDictionary(k => k.Key, v => v.Value));
        }

        public static ManagedWaypoint FromPropertyValue(Value value)
        {
            if (value.IsNull || value.Type != KeyValue.Runtime.ValueType.Dictionary) return null;

            var dict = value.DictionaryValue;

            ManagedWaypoint waypoint = new ManagedWaypoint();

            waypoint.Id = dict[ValueKeys.Id].StringValue;
            waypoint.Name = dict[ValueKeys.Name].StringValue;
            waypoint.Version = dict[ValueKeys.Version].IntValue;
            waypoint.LocomotiveId = dict[ValueKeys.LocomotiveId].StringValue;
            waypoint.LocationString = dict[ValueKeys.LocationString].StringValue;
            waypoint.CoupleToCarId = dict[ValueKeys.CoupleToCarId].StringValue;
            waypoint.ConnectAirOnCouple = dict[ValueKeys.ConnectAirOnCouple].BoolValue;
            waypoint.ReleaseHandbrakesOnCouple = dict[ValueKeys.ReleaseHandbrakesOnCouple].BoolValue;
            waypoint.HasResolvedBrakeSystemOnCouple = dict[ValueKeys.HasResolvedBrakeSystemOnCouple].BoolValue;
            waypoint.ApplyHandbrakesOnUncouple = dict[ValueKeys.ApplyHandbrakesOnUncouple].BoolValue;
            waypoint.BleedAirOnUncouple = dict[ValueKeys.BleedAirOnUncouple].BoolValue;
            waypoint.NumberOfCarsToCut = dict[ValueKeys.NumberOfCarsToCut].IntValue;
            waypoint.CountUncoupledFromNearestToWaypoint = dict[ValueKeys.CountUncoupledFromNearestToWaypoint].BoolValue;
            waypoint._postCouplingCutMode = (PostCoupleCutType)dict[ValueKeys.PostCouplingCutMode].IntValue;
            waypoint.TakeUncoupledCarsAsActiveCut = dict[ValueKeys.TakeUncoupledCarsAsActiveCut].BoolValue;
            waypoint.SerializableRefuelPoint = SerializableVector3.FromPropertyValue(dict[ValueKeys.SerializableRefuelPoint]);
            waypoint.RefuelIndustryId = dict[ValueKeys.RefuelIndustryId].StringValue;
            waypoint.RefuelLoadId = dict[ValueKeys.RefuelLoadName].StringValue;
            waypoint.RefuelMaxCapacity = dict[ValueKeys.RefuelMaxCapacity].FloatValue;
            waypoint.WillRefuel = dict[ValueKeys.WillRefuel].BoolValue;
            waypoint.CurrentlyRefueling = dict[ValueKeys.CurrentlyRefueling].BoolValue;
            waypoint.RefuelingSpeedLimit = dict[ValueKeys.RefuelingSpeedLimit].IntValue;
            waypoint.MaxSpeedAfterRefueling = dict[ValueKeys.MaxSpeedAfterRefueling].IntValue;
            waypoint.RefuelLoaderAnimated = dict[ValueKeys.RefuelLoaderAnimated].BoolValue;
            waypoint.TimetableSymbol = dict[ValueKeys.TimetableSymbol].StringValue;
            waypoint.WillWait = dict[ValueKeys.WillWait].BoolValue;
            waypoint.CurrentlyWaiting = dict[ValueKeys.CurrentlyWaiting].BoolValue;
            waypoint.WaitingWasSkipped = dict[ValueKeys.WaitingWasSkipped].BoolValue;
            waypoint.WaitMode = (WaitType)dict[ValueKeys.WaitMode].IntValue;
            waypoint.WaitUntilTimeString = dict[ValueKeys.WaitUntilTimeString].StringValue;
            waypoint.WaitUntilDay = (TodayOrTomorrow)dict[ValueKeys.WaitUntilDay].IntValue;
            waypoint.WaitForDurationMinutes = dict[ValueKeys.WaitForDurationMinutes].IntValue;
            waypoint.WaitUntilGameTotalSeconds = Convert.ToDouble(dict[ValueKeys.WaitUntilGameTotalSeconds].StringValue);
            waypoint.StopAtWaypoint = dict[ValueKeys.StopAtWaypoint].BoolValue;
            waypoint.WillLimitPassingSpeed = dict[ValueKeys.WillLimitPassingSpeed].BoolValue;
            waypoint.WaypointTargetSpeed = dict[ValueKeys.WaypointTargetSpeed].IntValue;
            waypoint.WillChangeMaxSpeed = dict[ValueKeys.WillChangeMaxSpeed].BoolValue;
            waypoint.MaxSpeedForChange = dict[ValueKeys.MaxSpeedForChange].IntValue;
            waypoint._couplingSearchMode = (CoupleSearchMode)dict[ValueKeys.CouplingSearchMode].IntValue;
            waypoint._uncouplingMode = (UncoupleMode)dict[ValueKeys.UncouplingMode].IntValue;
            waypoint.CurrentlyCouplingNearby = dict[ValueKeys.CurrentlyCouplingNearby].BoolValue;
            waypoint.CurrentlyCouplingSpecificCar = dict[ValueKeys.CurrentlyCouplingSpecificCar].BoolValue;
            waypoint.OnlySeekNearbyOnTrackAhead = dict[ValueKeys.OnlySeekNearbyOnTrackAhead].BoolValue;
            waypoint.CouplingSearchText = dict[ValueKeys.CouplingSearchText].StringValue;
            waypoint.CouplingSearchResultCarId = dict[ValueKeys.CouplingSearchResultCarId].StringValue;
            waypoint.UncouplingSearchText = dict[ValueKeys.UncouplingSearchText].StringValue;
            waypoint.UncouplingSearchResultCarId = dict[ValueKeys.UncouplingSearchResultCarId].StringValue;
            waypoint.DestinationSearchText = dict[ValueKeys.DestinationSearchText].StringValue;
            waypoint.UncoupleDestinationId = dict[ValueKeys.UncoupleDestinationId].StringValue;
            waypoint.ExcludeMatchingCarsFromCut = dict[ValueKeys.ExcludeMatchingCarsFromCut].BoolValue;
            waypoint.MoveTrainPastWaypoint = dict[ValueKeys.MoveTrainPastWaypoint].BoolValue;
            waypoint.CurrentlyWaitingBeforeCutting = dict[ValueKeys.CurrentlyWaitingBeforeCutting].BoolValue;
            waypoint.StatusLabel = dict[ValueKeys.StatusLabel].StringValue;
            waypoint.Errors = [.. dict[ValueKeys.Errors].ArrayValue.ToList().Select(e => WaypointError.FromPropertyValue(e))];

            if (dict.ContainsKey(ValueKeys.EnableMultipleRefueling))
            {
                waypoint.EnableMultipleRefueling = dict[ValueKeys.EnableMultipleRefueling].BoolValue;
            }

            if (dict.ContainsKey(ValueKeys.RefuelLocoIdsQueue))
            {
                waypoint.RefuelLocoIdsQueue = [.. dict[ValueKeys.RefuelLocoIdsQueue].ArrayValue.ToList().Select(v => v.StringValue)];
            }

            if (dict.ContainsKey(ValueKeys.BottleAirOnUncouple))
            {
                waypoint.BottleAirOnUncouple = dict[ValueKeys.BottleAirOnUncouple].BoolValue;
            }
            else
            {
                waypoint.BottleAirOnUncouple = !ModLocator.Settings.DoNotBottleAir;
            }

            if (dict.ContainsKey(ValueKeys.RefuelLoaderRegisteredId))
            {
                waypoint.RefuelLoaderRegisteredId = dict[ValueKeys.RefuelLoaderRegisteredId].StringValue;
            }

            if (dict.ContainsKey(ValueKeys.RepositioningToRetryRefuel))
            {
                waypoint.RepositioningToRetryRefuel = dict[ValueKeys.RepositioningToRetryRefuel].BoolValue;
            }

            if (dict.ContainsKey(ValueKeys.CoupleToCarEnd))
            {
                waypoint.CoupleToCarEnd = (Car.End?)dict[ValueKeys.CoupleToCarEnd].IntValue;
            }

            if (dict.ContainsKey(ValueKeys.LocomotiveFrontEnd))
            {
                waypoint.LocomotiveFrontEnd = (ConsistEnd?)dict[ValueKeys.LocomotiveFrontEnd].IntValue;
            }

            if (dict.ContainsKey(ValueKeys.ArrivingEnd))
            {
                waypoint.ArrivingEnd = (WaypointEnd)dict[ValueKeys.ArrivingEnd].IntValue;
            }

            if (dict.ContainsKey(ValueKeys.BodyToward))
            {
                waypoint.BodyToward = (BodyToward)dict[ValueKeys.BodyToward].IntValue;
            }

            if (dict.ContainsKey(ValueKeys.RequiredTurns))
            {
                var encodedTurns = dict[ValueKeys.RequiredTurns].ArrayValue.Select((Value entry) => entry.StringValue).ToList();
                var decodedTurns = OrderWaypoint.DecodeTurns(encodedTurns);
                waypoint.RequiredTurns = decodedTurns;
            }

            if (dict.ContainsKey(ValueKeys.PoseIndex))
            {
                waypoint.PoseIndex = dict[ValueKeys.PoseIndex].IntValue;
            }

            if (dict.ContainsKey(ValueKeys.OpsPositionStatus))
            {
                waypoint.MatchOpsPositionStatus = (OpsPositionStatus)dict[ValueKeys.OpsPositionStatus].IntValue;
            }

            if (dict.ContainsKey(ValueKeys.WaitUntilWaybillStatus))
            {
                waypoint.WaitUntilWaybillStatus = (OpsPositionStatus)dict[ValueKeys.WaitUntilWaybillStatus].IntValue;
            }

            if (dict.TryGetValue(ValueKeys.MatchLoadStatus, out Value loadVal) && !loadVal.IsNull)
            {
                waypoint.MatchLoadStatus = (LoadStatusFilter)loadVal.IntValue;
            }

            if (dict.TryGetValue(ValueKeys.WaitBrakePipePsi, out Value psiVal) && !psiVal.IsNull)
            {
                waypoint.WaitBrakePipePsi = psiVal.IntValue;
            }
            else
            {
                waypoint.WaitBrakePipePsi = ModLocator.Settings?.DefaultTargetBrakePipePsi ?? 65;
            }

            if (dict.TryGetValue(ValueKeys.WaitForConductorLocoId, out Value condLocoVal) && !condLocoVal.IsNull)
            {
                waypoint.WaitForConductorLocoId = condLocoVal.StringValue ?? "";
            }

            if (dict.TryGetValue(ValueKeys.WaitForTrainLocoId, out Value trainLocoVal) && !trainLocoVal.IsNull)
            {
                waypoint.WaitForTrainLocoId = trainLocoVal.StringValue ?? "";
            }

            if (dict.TryGetValue(ValueKeys.StartConductorOnComplete, out Value startCondVal) && !startCondVal.IsNull)
            {
                waypoint.StartConductorOnComplete = startCondVal.BoolValue;
            }

            if (dict.TryGetValue(ValueKeys.RefuelBelowPercent, out Value refuelBelowVal) && !refuelBelowVal.IsNull)
            {
                waypoint.RefuelBelowPercent = refuelBelowVal.IntValue;
            }

            if (dict.TryGetValue(ValueKeys.HasCompletedRefueling, out Value hasRefueledVal) && !hasRefueledVal.IsNull)
            {
                waypoint.HasCompletedRefueling = hasRefueledVal.BoolValue;
            }

            if (dict.TryGetValue(ValueKeys.UseTrackSpeedLimitForMaxSpeed, out Value useMaxSpdVal) && !useMaxSpdVal.IsNull)
            {
                waypoint.UseTrackSpeedLimitForMaxSpeed = useMaxSpdVal.BoolValue;
            }

            if (dict.TryGetValue(ValueKeys.MowAction, out Value mowActionVal) && !mowActionVal.IsNull)
            {
                waypoint.MowAction = (MowWorkCarAction)mowActionVal.IntValue;
            }

            if (dict.TryGetValue(ValueKeys.MowMaintainToClass, out Value mowClassVal) && !mowClassVal.IsNull)
            {
                waypoint.MowMaintainToClass = mowClassVal.IntValue;
            }

            if (dict.TryGetValue(ValueKeys.MowContinueIfOutOfMaterials, out Value mowContVal) && !mowContVal.IsNull)
            {
                waypoint.MowContinueIfOutOfMaterials = mowContVal.BoolValue;
            }

            if (dict.TryGetValue(ValueKeys.HasAppliedMowAction, out Value hasMowVal) && !hasMowVal.IsNull)
            {
                waypoint.HasAppliedMowAction = hasMowVal.BoolValue;
            }

            if (dict.TryGetValue(ValueKeys.HasMovedPastWaypoint, out Value hasMovedPastVal) && !hasMovedPastVal.IsNull)
            {
                waypoint.HasMovedPastWaypoint = hasMovedPastVal.BoolValue;
            }

            if (dict.TryGetValue(ValueKeys.CurrentlyCouplingBack, out Value currCplBackVal) && !currCplBackVal.IsNull)
                waypoint.CurrentlyCouplingBack = currCplBackVal.BoolValue;
            if (dict.TryGetValue(ValueKeys.CoupleBackFromWaypointId, out Value cplBackFromVal) && !cplBackFromVal.IsNull)
                waypoint.CoupleBackFromWaypointId = cplBackFromVal.StringValue ?? "";
            if (dict.TryGetValue(ValueKeys.CoupleBackCutEnd, out Value cplBackCutEndVal) && !cplBackCutEndVal.IsNull)
                waypoint.CoupleBackCutEnd = (ReconnectCutEnd)cplBackCutEndVal.IntValue;
            if (dict.TryGetValue(ValueKeys.CoupleBackTrainEnd, out Value cplBackTrainEndVal) && !cplBackTrainEndVal.IsNull)
                waypoint.CoupleBackTrainEnd = (ReconnectTrainEnd)cplBackTrainEndVal.IntValue;
            if (dict.TryGetValue(ValueKeys.SpecificCarEnd, out Value specCarEndVal) && !specCarEndVal.IsNull)
                waypoint.SpecificCarEnd = (CoupleCarEndPreference)specCarEndVal.IntValue;
            if (dict.TryGetValue(ValueKeys.DeliveryTrackPositionId, out Value delivPosVal) && !delivPosVal.IsNull)
                waypoint.DeliveryTrackPositionId = delivPosVal.StringValue ?? "";
            if (dict.TryGetValue(ValueKeys.WaitMinCarCount, out Value minCarVal) && !minCarVal.IsNull)
                waypoint.WaitMinCarCount = Math.Max(1, minCarVal.IntValue);
            if (dict.TryGetValue(ValueKeys.SmartDeadEndEntrance, out Value smartDeadVal) && !smartDeadVal.IsNull)
                waypoint.SmartDeadEndEntrance = smartDeadVal.BoolValue;
            if (dict.TryGetValue(ValueKeys.RunAroundMode, out Value raModeVal) && !raModeVal.IsNull)
                waypoint.RunAroundMode = (RunAroundSide)raModeVal.IntValue;
            if (dict.TryGetValue(ValueKeys.CurrentlyRunningAround, out Value currRaVal) && !currRaVal.IsNull)
                waypoint.CurrentlyRunningAround = currRaVal.BoolValue;
            if (dict.TryGetValue(ValueKeys.HasCompletedRunAround, out Value doneRaVal) && !doneRaVal.IsNull)
                waypoint.HasCompletedRunAround = doneRaVal.BoolValue;
            if (dict.TryGetValue(ValueKeys.RunAroundFarCarId, out Value raFarIdVal) && !raFarIdVal.IsNull)
                waypoint.RunAroundFarCarId = raFarIdVal.StringValue ?? "";
            if (dict.TryGetValue(ValueKeys.RunAroundFarCarEnd, out Value raFarEndVal) && !raFarEndVal.IsNull)
                waypoint.RunAroundFarCarEnd = (Car.End?)raFarEndVal.IntValue;
            if (dict.TryGetValue(ValueKeys.RunAroundResolvedSide, out Value raSideVal) && !raSideVal.IsNull)
                waypoint.RunAroundResolvedSide = (RunAroundSide)raSideVal.IntValue;
            if (dict.TryGetValue(ValueKeys.TurntableId, out Value ttIdVal) && !ttIdVal.IsNull)
                waypoint.TurntableId = ttIdVal.StringValue ?? "";
            if (dict.TryGetValue(ValueKeys.TurntableExitIndex, out Value ttExitVal) && !ttExitVal.IsNull)
                waypoint.TurntableExitIndex = ttExitVal.IntValue;
            if (dict.TryGetValue(ValueKeys.TurntableTenderFirst, out Value ttTenderVal) && !ttTenderVal.IsNull)
                waypoint.TurntableTenderFirst = ttTenderVal.BoolValue;
            if (dict.TryGetValue(ValueKeys.ExecuteInPlace, out Value inPlaceVal) && !inPlaceVal.IsNull)
                waypoint.ExecuteInPlace = inPlaceVal.BoolValue;
            if (dict.TryGetValue(ValueKeys.TurntableRunState, out Value ttStateVal) && !ttStateVal.IsNull)
                waypoint.TurntableRunState = ttStateVal.StringValue ?? "";
            if (dict.TryGetValue(ValueKeys.HasCompletedTurntable, out Value ttDoneVal) && !ttDoneVal.IsNull)
                waypoint.HasCompletedTurntable = ttDoneVal.BoolValue;
            if (dict.TryGetValue(ValueKeys.WaitCoachesOrLeaveAtTime, out Value coachTimeVal) && !coachTimeVal.IsNull)
                waypoint.WaitCoachesOrLeaveAtTime = coachTimeVal.StringValue ?? "";
            if (dict.TryGetValue(ValueKeys.StationId, out Value stationIdVal) && !stationIdVal.IsNull)
                waypoint.StationId = stationIdVal.StringValue ?? "";
            if (dict.TryGetValue(ValueKeys.StationTrackSpanId, out Value stationSpanVal) && !stationSpanVal.IsNull)
                waypoint.StationTrackSpanId = stationSpanVal.StringValue ?? "";
            if (dict.TryGetValue(ValueKeys.WaitForSyncLocoId, out Value syncLocoVal) && !syncLocoVal.IsNull)
                waypoint.WaitForSyncLocoId = syncLocoVal.StringValue ?? "";
            if (dict.TryGetValue(ValueKeys.WaitForSyncClearArea, out Value syncClearVal) && !syncClearVal.IsNull)
                waypoint.WaitForSyncClearArea = syncClearVal.BoolValue;

            return waypoint;
        }

        private static class ValueKeys
        {
            internal static string Id = "id";
            internal static string Name = "name";
            internal static string Version = "version";
            internal static string LocomotiveId = "locomotive_id";
            internal static string LocationString = "location_string";
            internal static string CoupleToCarId = "couple_to_car_id";
            internal static string CoupleToCarEnd = "couple_to_car_end";
            internal static string ArrivingEnd = "arriving_end";
            internal static string LocomotiveFrontEnd = "locomotive_front_end";
            internal static string BodyToward = "body_toward";
            internal static string PoseIndex = "pose_index";
            internal static string RequiredTurns = "required_turns";
            internal static string BodyLength = "body_length";
            internal static string ConnectAirOnCouple = "connect_air_on_couple";
            internal static string ReleaseHandbrakesOnCouple = "release_handbrakes_on_couple";
            internal static string HasResolvedBrakeSystemOnCouple = "has_resolved_brake_system_on_couple";
            internal static string ApplyHandbrakesOnUncouple = "apply_handbrakes_on_uncouple";
            internal static string BleedAirOnUncouple = "bleed_air_on_uncouple";
            internal static string BottleAirOnUncouple = "bottle_air_on_uncouple";
            internal static string NumberOfCarsToCut = "number_of_cars_to_cut";
            internal static string CountUncoupledFromNearestToWaypoint = "count_uncoupled_from_nearest_to_waypoint";
            internal static string PostCouplingCutMode = "post_coupling_cut_mode";
            internal static string TakeUncoupledCarsAsActiveCut = "take_uncoupled_cars_as_active_cut";
            internal static string SerializableRefuelPoint = "serializable_refuel_point";
            internal static string RefuelIndustryId = "refuel_industry_id";
            internal static string RefuelLoadName = "refuel_load_name";
            internal static string RefuelMaxCapacity = "refuel_max_capacity";
            internal static string WillRefuel = "will_refuel";
            internal static string RefuelBelowPercent = "wqp_refuel_below_percent";
            internal static string CurrentlyRefueling = "currently_refueling";
            internal static string HasCompletedRefueling = "wqp_has_completed_refueling";
            internal static string RepositioningToRetryRefuel = "repositioning_to_retry_refuel";
            internal static string RefuelingSpeedLimit = "refueling_speed_limit";
            internal static string MaxSpeedAfterRefueling = "max_speed_after_refueling";
            internal static string RefuelLoaderAnimated = "refuel_loader_animated";
            internal static string RefuelLocoIdsQueue = "refuel_loco_ids_queue";
            internal static string EnableMultipleRefueling = "enable_multiple_refueling";
            internal static string RefuelLoaderRegisteredId = "refuel_loader_registered_id";
            internal static string TimetableSymbol = "timetable_symbol";
            internal static string WillWait = "will_wait";
            internal static string CurrentlyWaiting = "currently_waiting";
            internal static string WaitingWasSkipped = "waiting_was_skipped";
            // Key for WaitMode needs to use the legacy duration_or_specific time for compatibility
            internal static string WaitMode = "duration_or_specific_time";
            internal static string WaitUntilTimeString = "wait_until_time_string";
            internal static string WaitUntilDay = "wait_until_day";
            internal static string WaitForDurationMinutes = "wait_for_duration_minutes";
            internal static string WaitUntilGameTotalSeconds = "wait_until_game_total_seconds";
            internal static string WaitUntilWaybillStatus = "wait_until_waybill_status";
            internal static string StopAtWaypoint = "stop_at_waypoint";
            internal static string WillLimitPassingSpeed = "will_limit_passing_speed";
            internal static string WaypointTargetSpeed = "waypoint_target_speed";
            internal static string WillChangeMaxSpeed = "will_change_max_speed";
            internal static string MaxSpeedForChange = "max_speed_for_change";
            internal static string UseTrackSpeedLimitForMaxSpeed = "wqp_use_track_speed_limit";
            internal static string CouplingSearchMode = "coupling_search_mode";
            internal static string UncouplingMode = "uncoupling_mode";
            internal static string CurrentlyCouplingNearby = "currently_coupling_nearby";
            internal static string CurrentlyCouplingSpecificCar = "currently_coupling_specific_car";
            internal static string CurrentlyCouplingBack = "wqp_currently_coupling_back";
            internal static string CoupleBackFromWaypointId = "wqp_couple_back_from_wp_id";
            internal static string CoupleBackCutEnd = "wqp_couple_back_cut_end";
            internal static string CoupleBackTrainEnd = "wqp_couple_back_train_end";
            internal static string SpecificCarEnd = "wqp_specific_car_end";
            internal static string DeliveryTrackPositionId = "wqp_delivery_track_pos_id";
            internal static string OnlySeekNearbyOnTrackAhead = "only_seek_nearby_on_track_ahead";
            internal static string CouplingSearchText = "coupling_search_text";
            internal static string CouplingSearchResultCarId = "coupling_search_result_car_id";
            internal static string UncouplingSearchText = "uncoupling_search_text";
            internal static string UncouplingSearchResultCarId = "uncoupling_search_result_car_id";
            internal static string DestinationSearchText = "destination_search_text";
            internal static string UncoupleDestinationId = "uncouple_destination_id";
            internal static string ExcludeMatchingCarsFromCut = "exclude_matching_cars_from_cut";
            // Key for OpsPositionStatus should remain as match_waybill_status for compatibility
            internal static string OpsPositionStatus = "match_waybill_status";
            internal static string MatchLoadStatus = "wqp_match_load_status";
            internal static string WaitBrakePipePsi = "wqp_wait_brake_pipe_psi";
            internal static string WaitForConductorLocoId = "wqp_wait_conductor_loco_id";
            internal static string WaitForTrainLocoId = "wqp_wait_train_loco_id";
            internal static string WaitMinCarCount = "wqp_wait_min_car_count";
            internal static string WaitCoachesOrLeaveAtTime = "wqp_wait_coaches_leave_at";
            internal static string WaitForSyncLocoId = "wqp_wait_sync_loco_id";
            internal static string WaitForSyncClearArea = "wqp_wait_sync_clear_area";
            internal static string StartConductorOnComplete = "wqp_start_conductor_on_complete";
            internal static string MowAction = "wqp_mow_action";
            internal static string MowMaintainToClass = "wqp_mow_maintain_to_class";
            internal static string MowContinueIfOutOfMaterials = "wqp_mow_continue_if_out_of_materials";
            internal static string HasAppliedMowAction = "wqp_has_applied_mow_action";
            internal static string SmartDeadEndEntrance = "wqp_smart_dead_end_entrance";
            internal static string RunAroundMode = "wqp_run_around_mode";
            internal static string CurrentlyRunningAround = "wqp_currently_running_around";
            internal static string HasCompletedRunAround = "wqp_has_completed_run_around";
            internal static string RunAroundFarCarId = "wqp_run_around_far_car_id";
            internal static string RunAroundFarCarEnd = "wqp_run_around_far_car_end";
            internal static string RunAroundResolvedSide = "wqp_run_around_resolved_side";
            internal static string TurntableId = "wqp_turntable_id";
            internal static string TurntableExitIndex = "wqp_turntable_exit_index";
            internal static string TurntableTenderFirst = "wqp_turntable_tender_first";
            internal static string TurntableRunState = "wqp_turntable_run_state";
            internal static string HasCompletedTurntable = "wqp_has_completed_turntable";
            internal static string ExecuteInPlace = "wqp_execute_in_place";
            internal static string StationId = "wqp_station_id";
            internal static string StationTrackSpanId = "wqp_station_track_span_id";
            internal static string MoveTrainPastWaypoint = "move_train_past_waypoint";
            internal static string HasMovedPastWaypoint = "wqp_has_moved_past_waypoint";
            internal static string CurrentlyWaitingBeforeCutting = "currently_waiting_before_cutting";
            internal static string StatusLabel = "status_label";
            internal static string Errors = "errors";
        }
    }

    [Serializable]
    public struct SerializableVector3 : IStorableProperty
    {
        public SerializableVector3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }

        public Vector3 ToVector3()
        {
            return new Vector3(X, Y, Z);
        }

        public Value ToPropertyValue()
        {
            var dictionary = new Dictionary<string, Value>
            {
                { "x", Value.Float(X) },
                { "y", Value.Float(Y) },
                { "z", Value.Float(Z) },
            };

            return Value.Dictionary(dictionary.ToDictionary(k => k.Key, v => v.Value));
        }

        public static SerializableVector3 FromPropertyValue(Value value)
        {
            var dict = value.DictionaryValue;

            return new SerializableVector3(dict["x"], dict["y"], dict["z"]);
        }
    }
}
