using HarmonyLib;
using Helpers;
using Model;
using Model.AI;
using Model.AI.Waypoints;
using System;
using System.Collections;
using System.Collections.Generic;
using Track;
using Track.Search;
using UI;
using UI.Common;
using UI.Tags;
using UI.Waypoints;
using UnityEngine;
using UnityEngine.Pool;
using WaypointQueue.Services;

namespace WaypointQueue.UI
{
    internal class WaypointPicker : MonoBehaviour
    {
        private struct Hit(Location location, (Car car, Car.End end)? carInfo)
        {
            public Location Location = location;

            public (Car car, Car.End end)? CarInfo = carInfo;
        }

        private readonly struct RoutePlacement
        {
            public readonly Location Mark;

            public readonly int Pose;

            public readonly IReadOnlyList<JunctionTurn> Turns;

            public RoutePlacement(Location mark, int pose, IReadOnlyList<JunctionTurn> turns)
            {
                Mark = mark;
                Pose = pose;
                Turns = turns;
            }
        }

        private static WaypointPicker _shared;

        private RefuelService _refuelService;
        private AutoEngineerService _aeService;
        private ICarService _carService;
        private RouteOverlayController _routeOverlayController;
        private IGraphView _graph;

        private Transform _waypointMarker;

        private ManagedWaypoint _waypoint;
        private Action<ManagedWaypoint> _onWaypointChange;

        private Action<ManagedWaypoint> _onWaypointSelected;
        private Action<ManagedWaypoint, string> _onWaypointInsert;
        private string _routeId;
        private bool _forRoute;

        private string _cancelMessage = String.Empty;

        private BaseLocomotive _locomotive;
        private HashSet<Car> _dontSnapToCars = [];
        private float _trainLength;
        private (Car car, Car.End end)? _currentCarInfo;

        private string _routeSummary;
        private bool _isPicking;
        private bool _isPendingStart;
        private bool _isCancelling;
        private Coroutine _pendingStartCoroutine;

        private int _poseIndex;
        private WaypointPoseOption _naturalPose;

        private Vector3 _answerPosition;
        private bool _answerValid;
        private bool _answerNamedPose;

        private bool _routeRefused;
        private RoutePlacement? _routePlacement;

        // Junction turns the train's body crosses at the committed waypoint. Saved with a posed
        // waypoint as its RequiredTurns, as the game's own destination picker does; without them the
        // planner can't place a train that stands across a switch ("The track has changed since that
        // waypoint was set." / "The track splits where the train would stand...").
        private readonly List<JunctionTurn> _recordedTurns = new List<JunctionTurn>();

        private readonly List<float> _carLengths = new List<float>();
        private readonly List<bool> _carChevrons = new List<bool>();
        private readonly List<List<Location>> _carFootprints = new List<List<Location>>();
        private readonly List<string> _footprintTokens = new List<string>();

        private bool _poseFits = true;
        private bool _poseChosen;
        private bool _poseKnown;
        private PlacementOutcome _poseOutcome;

        private int _footprintBuiltForPose = -1;
        private TrackSegment.End _footprintBuiltForNearSide;
        private float _footprintBuiltForTrainLen = -1f;
        private PlacementOutcome _footprintBuiltForOutcome;
        private Location _footprintBuiltFor;

        private bool _nearSideResolved;
        private TrackSegment.End _nearSide;
        private Location _nearSideMark;
        private Vector3 _nearSideMarkPosition;
        private Vector3 _nearDirection;
        private TrackSegment.End? _coupleBodySide;

        private Location _routePreviewTarget;
        private float _routePreviewTargetMovedAt;
        private string _routePreviewCoupleToCarId;
        private Location _routePreviewDisplayed;
        private float _routePreviewLastCost;
        private float _routePreviewLastRebuildEndedAt;

        private Location? _hoverLocation;

        private Vector2 _cursorPosition;
        private float _cursorMovedAt;

        public static WaypointPicker Shared
        {
            get
            {
                if (_shared == null)
                {
                    _shared = FindAnyObjectByType<WaypointPicker>();
                }

                return _shared;
            }
        }

        private WaypointPoseOption CurrentPose => WaypointPoseCycle.Options[_poseIndex];

        private void Awake()
        {
            _refuelService = ModLocator.ServiceProvider.GetService<RefuelService>();
            _aeService = ModLocator.ServiceProvider.GetService<AutoEngineerService>();
            _carService = ModLocator.ServiceProvider.GetService<ICarService>();
        }

        private void OnDisable()
        {
            if (_pendingStartCoroutine != null)
            {
                StopCoroutine(_pendingStartCoroutine);
                _pendingStartCoroutine = null;
            }
            _isPendingStart = false;
            DestroyPreviewOverlay();
            ClearFootprint();
        }

        private void InitWaypointMarker()
        {
            ModLocator.Loader.LogDebug($"Waypoint adjuster InitWaypointMarker");
            Transform destinationMarker = Traverse.Create(AutoEngineerDestinationPicker.Shared).Field<Transform>("destinationMarker").Value;
            _waypointMarker = destinationMarker;
        }

        private bool PreviewIsCurrent
        {
            get
            {
                if (_routeSummary != null)
                {
                    return _routePreviewTarget.Equals(_routePreviewDisplayed);
                }

                return false;
            }
        }


        public void StartAdjustingWaypoint(ManagedWaypoint waypoint, Action<ManagedWaypoint> onWaypointChange, bool forRoute = false)
        {
            if (_isPicking || _isPendingStart)
            {
                Cancel();
            }

            _waypoint = waypoint;
            _onWaypointChange = onWaypointChange;
            _onWaypointSelected = AdjustWaypoint;
            _forRoute = forRoute;
            _cancelMessage = "Cancelled waypoint adjustment";

            _locomotive = null;
            _dontSnapToCars = [];
            if (!forRoute && waypoint != null)
            {
                _locomotive = waypoint.Locomotive;
                if (_locomotive != null)
                {
                    _dontSnapToCars = [.. _carService.EnumerateCoupled(_locomotive)];
                }
            }

            StartGenericPicking();
        }

        public void StartInsertingWaypoint(ManagedWaypoint beforeWaypoint, Action<ManagedWaypoint, string> onWaypointInsert, bool forRoute = false)
        {
            if (_isPicking || _isPendingStart)
            {
                Cancel();
            }

            _waypoint = beforeWaypoint;
            _onWaypointSelected = HandleInsertNewWaypoint;
            _onWaypointInsert = onWaypointInsert;
            _forRoute = forRoute;
            _cancelMessage = "Cancelled inserting waypoint";

            _locomotive = null;
            _dontSnapToCars = [];
            if (!forRoute && beforeWaypoint != null)
            {
                _locomotive = beforeWaypoint.Locomotive;
                if (_locomotive != null)
                {
                    _dontSnapToCars = [.. _carService.EnumerateCoupled(_locomotive)];
                }
            }

            StartGenericPicking();
        }

        public void StartPickingWaypointForRoute(Action<ManagedWaypoint, string> onWaypointInsert, string routeId)
        {
            if (_isPicking || _isPendingStart)
            {
                Cancel();
            }

            _waypoint = null;
            _locomotive = null;
            _forRoute = true;
            _onWaypointSelected = HandleAddWaypointToRoute;
            _onWaypointInsert = onWaypointInsert;
            _routeId = routeId;
            _cancelMessage = "Cancelled adding waypoint";

            StartGenericPicking();
        }

        private void StartGenericPicking()
        {
            GameInput.Shared?.ClaimPrimaryPress();
            AutoEngineerDestinationPicker.Shared?.Cancel();

            if (_pendingStartCoroutine != null)
            {
                StopCoroutine(_pendingStartCoroutine);
                _pendingStartCoroutine = null;
            }

            _isPendingStart = true;
            _pendingStartCoroutine = StartCoroutine(BeginPickingAfterClickRelease());
        }

        private IEnumerator BeginPickingAfterClickRelease()
        {
            // Wait until the dropdown menu click (MouseUp / PrimaryPressEndedThisFrame) has completely
            // finished so TrackLocationPicker never commits on the same click that chose Adjust/Insert.
            yield return null;
            while (Input.GetMouseButton(0)
                || (UnityEngine.InputSystem.Mouse.current != null && UnityEngine.InputSystem.Mouse.current.leftButton.isPressed)
                || (GameInput.Shared != null && GameInput.Shared.PrimaryPressEndedThisFrame))
            {
                yield return null;
            }
            yield return null;

            _pendingStartCoroutine = null;
            _isPendingStart = false;
            BeginPickingNow();
        }

        private void BeginPickingNow()
        {
            if (_waypointMarker == null)
            {
                InitWaypointMarker();
            }

            _graph = Graph.Shared.Current;

            _dontSnapToCars = [];
            if (_locomotive != null)
            {
                _dontSnapToCars = [.. _carService.EnumerateCoupled(_locomotive)];
            }
            _currentCarInfo = null;
            _poseIndex = 0;
            _poseChosen = _locomotive == null;
            _poseKnown = true;
            _routePreviewLastCost = 0f;
            _routePreviewTarget = Location.Invalid;
            _routePreviewDisplayed = Location.Invalid;
            _answerValid = false;
            _answerNamedPose = false;
            _hoverLocation = null;
            _coupleBodySide = null;
            _nearSideResolved = false;
            _routeSummary = null;
            _routeRefused = false;
            _poseFits = true;
            _poseOutcome = PlacementOutcome.Complete;

            TrackLocationPickRequest request = new TrackLocationPickRequest
            {
                Prompt = PromptText(),
                CanSelect = CanSelectLocation,
                OnLocationSelected = OnLocationSelected,
                OnCancelled = OnCancelled,
                OnHoverLocationChanged = OnHoverLocationChanged,
                OnCycleRequested = CyclePose,
                LocationProcessor = ProcessLocation
            };
            if (!TrackLocationPicker.Shared.StartPicking(request))
            {
                ShowMessage("Cannot start waypoint selection");
                Cleanup();
                return;
            }

            _isPicking = true;
        }

        private string PromptText()
        {
            return "<sprite name=\"MouseLeft\"> Track to Set Waypoint  ·  [Space] Change Orientation";
        }

        private bool CanSelectLocation(Location _)
        {
            return true;
        }

        private void OnLocationSelected(Location location)
        {
            ModLocator.Loader.Log($"Location selected with current car {_currentCarInfo?.car.id} with end {_currentCarInfo?.end}");
            TryDerivePlacementForCommit(location, out var placement, out var refusal);

            ManagedWaypoint waypoint;
            if (_locomotive != null)
            {
                var (waypointEnd, bodyToward) = CurrentPose.ToOrderFields(_locomotive, NearSideFor(location));
                var orderWaypoint = PosedWaypoint.FromPlacement(location, waypointEnd, bodyToward, placement, _recordedTurns, _currentCarInfo?.car.id, _currentCarInfo?.end);
                waypoint = new ManagedWaypoint(_locomotive, orderWaypoint);
            }
            else
            {
                var orderWaypoint = PosedWaypoint.FromPlacement(location, WaypointEnd.Nearest, BodyToward.Unspecified, placement, [], _currentCarInfo?.car.id, _currentCarInfo?.end);
                waypoint = new ManagedWaypoint(_locomotive, orderWaypoint);
                waypoint.PoseIndex = _poseIndex;
            }

            try
            {
                _onWaypointSelected(waypoint);
            }
            catch (Exception e)
            {
                ModLocator.Loader.LogError($"OnWaypointSelected failed with exception: {e}");
            }
            finally
            {
                Cleanup();
            }
        }

        private bool CursorHeldStill(float now)
        {
            if (!Input.mousePresent)
            {
                return true;
            }

            Vector2 vector = Input.mousePosition;
            if ((vector - _cursorPosition).sqrMagnitude > 4f)
            {
                _cursorPosition = vector;
                _cursorMovedAt = now;
            }

            return now - _cursorMovedAt >= 0.15f;
        }

        private void Update()
        {
            float realtimeSinceStartup = Time.realtimeSinceStartup;
            bool flag = CursorHeldStill(realtimeSinceStartup);
            if (!_routePreviewTarget.IsValid || PreviewIsCurrent)
            {
                return;
            }

            bool flag2 = realtimeSinceStartup - _routePreviewTargetMovedAt >= 0.15f;
            if (!flag && !flag2)
            {
                return;
            }

            float num = Mathf.Clamp(_routePreviewLastCost * 10f, 0.1f, 2f);
            if (!(realtimeSinceStartup - _routePreviewLastRebuildEndedAt < num))
            {
                Location routePreviewTarget = _routePreviewTarget;
                float realtimeSinceStartup2 = Time.realtimeSinceStartup;
                try
                {
                    RebuildRoutePreview(routePreviewTarget, _routePreviewCoupleToCarId);
                }
                catch (Exception ex)
                {
                    ModLocator.Loader.LogError(ex, $"Waypoint route preview failed for {routePreviewTarget}");
                    RefuseRoutePreview();
                }

                _routePreviewLastRebuildEndedAt = Time.realtimeSinceStartup;
                _routePreviewLastCost = _routePreviewLastRebuildEndedAt - realtimeSinceStartup2;
                _routePreviewDisplayed = routePreviewTarget;
            }
        }


        private bool TryDerivePlacementForCommit(Location location, out PlacementResult placement, out string refusal)
        {
            placement = default(PlacementResult);
            _recordedTurns.Clear();
            if (_poseKnown)
            {
                TrackSegment.End nearSide = NearSideFor(location);
                DetermineTrainLength(nearSide);
                // Record the turns the body crosses, following the previewed route's turns when it
                // matches this mark and pose, otherwise the switches as currently lined (null).
                // An empty list here would mean "no turns allowed", so every switch under the
                // train would fail.
                placement = CurrentPose.DerivePlacement(_graph, location, nearSide, _trainLength, null, _recordedTurns, null, null, RoutePlacementFor(location));
            }

            bool routeRefused = _routeRefused && _routePreviewDisplayed.Equals(location, 1f);
            return WaypointPoseCycle.CanCommit(_poseKnown, placement.Outcome, routeRefused, _routeSummary, out refusal);
        }

        private IReadOnlyList<JunctionTurn> RoutePlacementFor(Location location)
        {
            if (_routePlacement is RoutePlacement routePlacement
                && routePlacement.Pose == _poseIndex
                && routePlacement.Mark.Equals(location, 1f))
            {
                return routePlacement.Turns;
            }
            return null;
        }


        private void OnHoverLocationChanged(Location? location)
        {
            _hoverLocation = location;
            if (location.HasValue)
            {
                Graph.PositionRotation positionRotation = _graph.GetPositionRotation(location.Value);
                _waypointMarker.position = WorldTransformer.GameToWorld(positionRotation.Position);
                _waypointMarker.rotation = positionRotation.Rotation;
                _waypointMarker.gameObject.SetActive(value: true);
                UpdatePoseForMark(location.Value);
                if (_poseKnown)
                {
                    UpdateFootprint(location.Value);
                }
                else
                {
                    ClearFootprint();
                }

                UpdatePrompt();
                PreviewRoute(location.Value, _currentCarInfo?.car.id);
            }
            else
            {
                _waypointMarker.gameObject.SetActive(value: false);
                ClearFootprint();
                StopPreview();
                UpdatePrompt();
            }
        }

        private void PreviewRoute(Location targetLocation, string coupleToCarId)
        {
            if (!_routePreviewTarget.Equals(targetLocation, 1f) || !(_routePreviewCoupleToCarId == coupleToCarId))
            {
                _routePreviewTarget = targetLocation;
                _routePreviewCoupleToCarId = coupleToCarId;
                _routePreviewTargetMovedAt = Time.realtimeSinceStartup;
            }
        }

        private void RefuseRoutePreview()
        {
            _routeSummary = "No route.";
            _routeRefused = true;
            _routePlacement = null;
            DestroyPreviewOverlay();
            ApplyFootprintColor();
            UpdatePrompt();
        }

        private void RebuildRoutePreview(Location targetLocation, string coupleToCarId)
        {
            TrackSegment.End nearSide = NearSideFor(targetLocation);
            List<JunctionTurn> list = new List<JunctionTurn>();
            RecordAnswer(targetLocation, DeriveNaturalPose(targetLocation, coupleToCarId, nearSide, list));
            _poseKnown = true;
            bool isPlanned = false;

            if (_locomotive != null)
            {
                (WaypointEnd end, BodyToward side) tuple = CurrentPose.ToOrderFields(_locomotive, nearSide);
                WaypointEnd item = tuple.end;
                BodyToward item2 = tuple.side;

                PlacementPlan placementPlan = PosedWaypoint.Plan(_locomotive, _graph, targetLocation, coupleToCarId, item, item2, list);
                isPlanned = placementPlan.IsPlanned;
                bool adjacentCoupleOverride = !isPlanned
                    && _currentCarInfo.HasValue
                    && _currentCarInfo.Value.car != null
                    && !string.IsNullOrEmpty(placementPlan.Message)
                    && placementPlan.Message.IndexOf("Already positioned at waypoint", StringComparison.OrdinalIgnoreCase) >= 0
                    && !System.Linq.Enumerable.Contains(_locomotive.EnumerateCoupled(), _currentCarInfo.Value.car);
                if (adjacentCoupleOverride)
                {
                    isPlanned = true;
                }
                _routePlacement = ((isPlanned && placementPlan.FollowsRoute && placementPlan.Waypoint.HasValue) ? new RoutePlacement?(new RoutePlacement(targetLocation, _poseIndex, placementPlan.Waypoint.Value.RequiredTurns ?? Array.Empty<JunctionTurn>())) : null);
                _routeSummary = adjacentCoupleOverride ? "Will back off and couple" : (isPlanned ? null : (string.IsNullOrEmpty(placementPlan.Message) ? "No route." : placementPlan.Message));
            }
            else
            {
                _routePlacement = new RoutePlacement(targetLocation, _poseIndex, []);
                isPlanned = true;
                _routeSummary = null;
            }

            if (_poseKnown)
            {
                UpdateFootprint(targetLocation);
            }
            else
            {
                ClearFootprint();
            }

            _routeRefused = !isPlanned;
            ApplyFootprintColor();
            UpdatePrompt();
            if (isPlanned)
            {
                CreatePreviewOverlayIfNeeded();
                //_routeOverlayController.SetRoute(placementPlan.Route.Select((RouteSearch.Step step) => step.Location).ToList());
            }
            else
            {
                DestroyPreviewOverlay();
            }
        }

        private bool DeriveNaturalPose(Location targetLocation, string coupleToCarId, TrackSegment.End nearSide, List<JunctionTurn> arrivalTurnsOut)
        {
            if (_locomotive == null || !PosedWaypoint.PlanNaturalArrival((BaseLocomotive)_locomotive, _graph, targetLocation, coupleToCarId, arrivalTurnsOut, out var arrivingEnd, out var bodyToward) || bodyToward == BodyToward.Unspecified)
            {
                return false;
            }

            if (_locomotive != null)
            {
                SetNaturalPose(WaypointPoseCycle.OptionFor(_locomotive, nearSide, arrivingEnd, bodyToward), nearSide);
                return true;
            }

            return false;
        }

        private void SetNaturalPose(WaypointPoseOption natural, TrackSegment.End nearSide)
        {
            _naturalPose = natural;
            if (_poseChosen)
            {
                return;
            }

            int num = WaypointPoseCycle.IndexOf(natural);
            if (!PoseIsAllowed(WaypointPoseCycle.Options[num], nearSide))
            {
                num = WaypointPoseCycle.Next(num, (WaypointPoseOption option) => PoseIsAllowed(option, nearSide));
            }

            _poseIndex = num;
        }

        private void CreatePreviewOverlayIfNeeded()
        {
            Traverse.Create(AutoEngineerDestinationPicker.Shared).Method("CreatePreviewOverlayIfNeeded").GetValue();
            _routeOverlayController = (RouteOverlayController)Traverse.Create(AutoEngineerDestinationPicker.Shared).Field("_routeOverlayController").GetValue();
        }

        private void DestroyPreviewOverlay()
        {
            if (!(_routeOverlayController == null))
            {
                UnityEngine.Object.Destroy(_routeOverlayController.gameObject);
                _routeOverlayController = null;
            }
        }

        private void StopPreview()
        {
            _routePreviewTarget = Location.Invalid;
            DestroyPreviewOverlay();
        }

        private void UpdatePrompt()
        {
            ModalInteractionManager.Shared.UpdatePrompt(PromptText());
        }

        private void UpdatePoseForMark(Location location)
        {
            bool flag = AnswerApplies(location);
            if (!flag)
            {
                DropRouteAnswer();
            }

            _coupleBodySide = (_currentCarInfo.HasValue ? new TrackSegment.End?(PosedWaypoint.CouplerBodySide(location)) : null);
            TrackSegment.End nearSide = NearSideFor(location);
            _poseKnown = true;
            if (!PoseIsAllowed(CurrentPose, nearSide))
            {
                _poseIndex = WaypointPoseCycle.Next(_poseIndex, (WaypointPoseOption option) => PoseIsAllowed(option, nearSide));
            }
        }

        private void RecordAnswer(Location mark, bool namedPose)
        {
            _answerValid = true;
            _answerNamedPose = namedPose;
            _answerPosition = _graph.GetPosition(mark);
        }

        private bool AnswerApplies(Location location)
        {
            if (!_answerValid)
            {
                return false;
            }

            return (_graph.GetPosition(location) - _answerPosition).sqrMagnitude <= 400f;
        }


        private void DropRouteAnswer()
        {
            _routeSummary = null;
            _routeRefused = false;
            _routePlacement = null;
            DestroyPreviewOverlay();
        }

        private Location? GetCurrentOrdersGotoLocation()
        {
            if (_locomotive != null)
            {
                (Location location, string _) = _aeService.GetCurrentOrderWaypoint((BaseLocomotive)_locomotive);
                if (location.IsValid)
                {
                    return location;
                }
            }

            return null;
        }

        private Location? ProcessLocation(Location rawLocation)
        {
            _currentCarInfo = null;
            //RefreshConsist();
            if (_locomotive != null && GetCurrentOrdersGotoLocation().Equals(rawLocation))
            {
                return null;
            }

            TrainController shared = TrainController.Shared;
            Vector3 position = _graph.GetPosition(rawLocation);
            float num = 2f;
            Location? result = null;
            HashSet<Car> value;
            using (CollectionPool<HashSet<Car>, Car>.Get(out value))
            {
                shared.CheckForCarsAtPoint(position, 2f, value, rawLocation);
                foreach (Car item in value)
                {
                    if (_dontSnapToCars.Contains(item))
                    {
                        continue;
                    }

                    if (!item[item.EndToLogical(Car.End.F)].IsCoupled)
                    {
                        Location location = PosedWaypoint.CouplerMark(_graph, item, Car.End.F);
                        float distanceBetweenClose = _graph.GetDistanceBetweenClose(rawLocation, location);
                        if (distanceBetweenClose < num)
                        {
                            num = distanceBetweenClose;
                            result = location;
                            _currentCarInfo = (item, Car.End.F);
                        }
                    }

                    if (!item[item.EndToLogical(Car.End.R)].IsCoupled)
                    {
                        Location location2 = PosedWaypoint.CouplerMark(_graph, item, Car.End.R);
                        float distanceBetweenClose2 = _graph.GetDistanceBetweenClose(rawLocation, location2);
                        if (distanceBetweenClose2 < num)
                        {
                            num = distanceBetweenClose2;
                            result = location2;
                            _currentCarInfo = (item, Car.End.R);
                        }
                    }
                }

                if (value.Count > 0 && result.HasValue)
                {
                    return result;
                }
            }

            return rawLocation;
        }



        private void ShowMessage(string message)
        {
            Toast.Present(message, ToastPosition.Bottom);
        }

        private void AdjustWaypoint(ManagedWaypoint waypoint)
        {
            var newCoupleToCarId = waypoint.CoupleToCarId;
            if (!String.IsNullOrEmpty(newCoupleToCarId))
            {
                _waypoint.ClearCoupling();
            }

            _waypoint.OverwriteLocation(waypoint.Location);
            _waypoint.CoupleToCarId = newCoupleToCarId;
            _waypoint.CoupleToCarEnd = waypoint.CoupleToCarEnd;
            _waypoint.ArrivingEnd = waypoint.ArrivingEnd;
            _waypoint.LocomotiveFrontEnd = waypoint.LocomotiveFrontEnd;
            _waypoint.PoseIndex = waypoint.PoseIndex;
            _waypoint.BodyToward = waypoint.BodyToward;
            _waypoint.MarkLocationString = waypoint.MarkLocationString;
            _waypoint.RequiredTurns = waypoint.RequiredTurns;
            _waypoint.Errors.Clear();

            _waypoint.ClearRefueling();

            _refuelService.CheckNearbyFuelLoaders(_waypoint);

            _onWaypointChange(_waypoint);
            if (!_forRoute)
            {
                WaypointQueueController.Shared.OnWaypointLocationAdjusted(_waypoint);
            }
        }

        private void HandleInsertNewWaypoint(ManagedWaypoint insertedWaypoint)
        {
            _onWaypointInsert(insertedWaypoint, _waypoint.Id);
        }

        private void HandleAddWaypointToRoute(ManagedWaypoint addedWaypoint)
        {
            _refuelService.CheckNearbyFuelLoaders(addedWaypoint);
            _onWaypointInsert(addedWaypoint, _routeId);
        }

        public void Cancel()
        {
            if (_isCancelling)
                return;

            if (_pendingStartCoroutine != null)
            {
                StopCoroutine(_pendingStartCoroutine);
                _pendingStartCoroutine = null;
            }
            if (_isPendingStart && !_isPicking)
            {
                _isPendingStart = false;
                Cleanup();
                return;
            }

            if (!_isPicking)
                return;

            _isCancelling = true;
            try
            {
                TrackLocationPicker.Shared.Cancel();
            }
            finally
            {
                if (_isPicking)
                {
                    ShowMessage(_cancelMessage);
                    Cleanup();
                }
                _isCancelling = false;
            }
        }

        private void OnCancelled()
        {
            ShowMessage(_cancelMessage);
            Cleanup();
        }

        private void Cleanup()
        {
            if (_pendingStartCoroutine != null)
            {
                StopCoroutine(_pendingStartCoroutine);
                _pendingStartCoroutine = null;
            }
            _isPendingStart = false;
            _waypoint = null;
            _locomotive = null;
            _forRoute = false;
            _routeId = String.Empty;
            _onWaypointChange = null;
            _onWaypointSelected = null;
            _onWaypointInsert = null;
            _isPicking = false;
            ClearFootprint();
            StopPreview();
            _currentCarInfo = null;
            _hoverLocation = null;
            _nearSideResolved = false;
            if (_waypointMarker != null)
            {
                _waypointMarker.gameObject.SetActive(value: false);
            }
            _dontSnapToCars = [];
        }

        private void DetermineTrainLength(TrackSegment.End nearSide)
        {
            _carLengths.Clear();
            _carChevrons.Clear();

            if (_locomotive == null)
            {
                _trainLength = 13f;
                _carLengths.Add(13f);
                _carChevrons.Add(true);
                return;
            }

            List<Car> consistA = null;
            if (ModLocator.Settings == null || ModLocator.Settings.EnablePickerLengthForecast)
            {
                consistA = ConsistForecastService.GetProjectedConsistBefore(_locomotive, _waypoint?.Id);
            }
            if (consistA == null || consistA.Count == 0)
            {
                consistA = [.. _locomotive.EnumerateCoupled(Car.LogicalEnd.A)];
            }
            if (consistA.Count == 0)
            {
                consistA.Add(_locomotive);
            }

            // Match AutoEngineerDestinationPicker.OrderConsistFromMark: order from the arriving end
            // (WaypointEnd.A = LogicalEnd.A first, WaypointEnd.B = LogicalEnd.B first).
            var (arrivingEnd, _) = CurrentPose.ToOrderFields(_locomotive, nearSide);
            List<Car> orderedFromMark = arrivingEnd == WaypointEnd.B
                ? [.. System.Linq.Enumerable.Reverse(consistA)]
                : consistA;

            foreach (Car car in orderedFromMark)
            {
                _carLengths.Add(car.carLength);
                _carChevrons.Add(car.CarType.IsLocomotive || car.CarType.IsTender);
            }

            _trainLength = AutoEngineerPlanner.CalculateTotalLength(orderedFromMark);
        }


        private void CyclePose()
        {
            Location? hoverLocation = _hoverLocation;
            if (hoverLocation.HasValue)
            {
                Location valueOrDefault = hoverLocation.GetValueOrDefault();
                TrackSegment.End nearSide = NearSideFor(valueOrDefault);
                _poseIndex = WaypointPoseCycle.Next(_poseIndex, (WaypointPoseOption option) => PoseIsAllowed(option, nearSide));
                _poseChosen = true;
                _poseKnown = true;
                _poseFits = true;
                UpdateFootprint(valueOrDefault);
            }
        }

        private bool PoseIsAllowed(WaypointPoseOption option, TrackSegment.End nearSide)
        {
            TrackSegment.End? coupleBodySide = _coupleBodySide;
            if (coupleBodySide.HasValue)
            {
                TrackSegment.End valueOrDefault = coupleBodySide.GetValueOrDefault();
                return option.BodySide(nearSide) == valueOrDefault;
            }

            return true;
        }

        private void UpdateFootprint(Location location)
        {
            SegmentIndicatorController shared = SegmentIndicatorController.Shared;
            if (shared == null)
            {
                return;
            }

            TrackSegment.End nearSide = NearSideFor(location);
            DetermineTrainLength(nearSide);
            PlacementResult placementResult = CurrentPose.DerivePlacement(
                Graph.Shared.Current,
                location,
                nearSide,
                _trainLength,
                null,
                null,
                _carLengths,
                _carFootprints,
                RoutePlacementFor(location));
            _poseFits = placementResult.IsComplete;
            _poseOutcome = placementResult.Outcome;

            if (_footprintTokens.Count != _carLengths.Count
                || _footprintBuiltForPose != _poseIndex
                || _footprintBuiltForNearSide != nearSide
                || Math.Abs(_footprintBuiltForTrainLen - _trainLength) > 0.1f
                || _footprintBuiltForOutcome != placementResult.Outcome
                || _graph.GetDistanceBetweenClose(_footprintBuiltFor, location) >= 0.5f)
            {
                _footprintBuiltFor = location;
                _footprintBuiltForPose = _poseIndex;
                _footprintBuiltForNearSide = nearSide;
                _footprintBuiltForTrainLen = _trainLength;
                _footprintBuiltForOutcome = placementResult.Outcome;
                SyncFootprintTokens(shared);
                for (int i = 0; i < _footprintTokens.Count; i++)
                {
                    // CurrentPose.DerivePlacement already runs WaypointPoseCycle.FaceTowardTheFront
                    // on each car footprint (matching AutoEngineerDestinationPicker.UpdateFootprint).
                    List<Location> path = i < _carFootprints.Count ? _carFootprints[i] : null;
                    shared.UpdatePath(_footprintTokens[i], path ?? new List<Location>());
                    shared.SetDirectional(_footprintTokens[i], i < _carChevrons.Count && _carChevrons[i]);
                }
            }

            for (int i = 0; i < _footprintTokens.Count; i++)
            {
                shared.SetColor(_footprintTokens[i], CarTagColor.NoDestination);
            }
        }

        private void ApplyFootprintColor()
        {
            SegmentIndicatorController shared = SegmentIndicatorController.Shared;
            if (shared == null)
            {
                return;
            }
            for (int i = 0; i < _footprintTokens.Count; i++)
            {
                shared.SetColor(_footprintTokens[i], CarTagColor.NoDestination);
            }
        }

        private void ClearFootprint()
        {
            if (_footprintTokens.Count == 0)
            {
                return;
            }

            SegmentIndicatorController shared = SegmentIndicatorController.Shared;
            if (shared != null)
            {
                foreach (string footprintToken in _footprintTokens)
                {
                    shared.Remove(footprintToken);
                }
            }

            _footprintTokens.Clear();
            _carLengths.Clear();
            _carChevrons.Clear();
            _footprintBuiltForPose = -1;
            _footprintBuiltForTrainLen = -1f;
        }

        private void SyncFootprintTokens(SegmentIndicatorController indicators)
        {
            while (_footprintTokens.Count > _carLengths.Count)
            {
                List<string> footprintTokens = _footprintTokens;
                indicators.Remove(footprintTokens[footprintTokens.Count - 1]);
                _footprintTokens.RemoveAt(_footprintTokens.Count - 1);
            }

            while (_footprintTokens.Count < _carLengths.Count)
            {
                _footprintTokens.Add(indicators.Add(Array.Empty<Location>(), CarTagColor.NoDestination));
            }
        }

        private TrackSegment.End NearSideFor(Location location)
        {
            if (_nearSideResolved && _nearSideMark.Equals(location))
            {
                return _nearSide;
            }

            Vector3 position = _graph.GetPosition(location);
            if (_locomotive != null)
            {
                bool flag = _nearSideResolved && (position - _nearSideMarkPosition).sqrMagnitude < 625f;
                _nearSide = (flag ? WaypointPoseCycle.CarryNearSide(_graph, location, _nearDirection, out _nearDirection) : WaypointPoseCycle.NearSideOf(_graph, location, _locomotive, out _nearDirection));
            }
            else
            {
                _nearSide = TrackSegment.End.A;
            }
            _nearSideMark = location;
            _nearSideMarkPosition = position;
            _nearSideResolved = true;
            return _nearSide;
        }


    }
}
