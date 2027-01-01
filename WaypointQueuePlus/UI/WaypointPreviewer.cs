using Game.Events;
using Model;
using Model.AI.Waypoints;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Track;
using Track.Search;
using UI;
using UI.Tags;
using UI.Waypoints;
using UnityEngine;
using WaypointQueue.Services;
using WaypointQueue.State;

namespace WaypointQueue.UI
{
    internal class WaypointPreviewer : MonoBehaviour
    {
        private ManagedWaypoint _waypoint;
        private WaypointPoseOption _waypointPoseOption;
        private TrackSegment.End _nearSide;

        private readonly float _genericLocoLength = 13f;
        private readonly List<string> _footprintTokens = [];
        private readonly List<List<Location>> _carFootprints = [];

        private readonly float KeepAliveSeconds = 60f;
        private static readonly Color TrainPreviewColor = new(0.25f, 0.85f, 1f);
        private static readonly Color LeftCutPreviewColor = new(1f, 0.72f, 0.25f);

        private Coroutine _coroutine;

        private void OnEnable()
        {
            EventBus.Subscribe<MapDidUnloadEvent>(this, OnMapDidUnload);
        }

        private void OnDisable()
        {
            EventBus.Unsubscribe(this);
        }

        private void OnMapDidUnload(MapDidUnloadEvent @event)
        {
            EndPreview();
        }

        public bool IsDisplayingPreview(ManagedWaypoint waypoint)
        {
            if (_waypoint == null || waypoint == null) return false;
            return _waypoint.Id == waypoint.Id;
        }

        public void ShowWaypointPreview(ManagedWaypoint waypoint)
        {
            try
            {
                ClearFootprint();
                _waypoint = waypoint;

                // First try full per-car consist forecast ghost (full train + tender + all cars + earlier left cuts!)
                if (TryShowForecastFootprint(waypoint))
                {
                    RestartTimeout();
                    return;
                }

                // Fallback for route editor waypoints without an active locomotive
                if (waypoint.PoseIndex != -1)
                {
                    _waypointPoseOption = WaypointPoseCycle.Options[waypoint.PoseIndex];
                    _nearSide = TrackSegment.End.A;
                }
                else if (waypoint.Locomotive != null && waypoint.LocomotiveFrontEnd.HasValue)
                {
                    ConsistEnd? arrivingConsistEnd = PosedWaypoint.ToConsistEnd(waypoint.ArrivingEnd);
                    bool frontOnMark = arrivingConsistEnd.HasValue
                        ? arrivingConsistEnd.Value == waypoint.LocomotiveFrontEnd.Value
                        : true;
                    var bodySide = waypoint.BodyToward == BodyToward.SegmentEndA ? TrackSegment.End.A : TrackSegment.End.B;
                    _nearSide = WaypointPoseCycle.NearSideOf(Graph.Shared.Current, waypoint.Location, waypoint.Locomotive, out _);
                    bool bodyOnNearSide = _nearSide == bodySide;
                    _waypointPoseOption = new WaypointPoseOption(frontOnMark, bodyOnNearSide);
                }
                else
                {
                    return;
                }

                ShowSingleFootprint(waypoint.Location);
                RestartTimeout();
            }
            catch (System.Exception e)
            {
                ModLocator.Loader.LogError($"ShowWaypointPreview encountered an exception: {e}");
            }
        }

        private bool TryShowForecastFootprint(ManagedWaypoint waypoint)
        {
            SegmentIndicatorController shared = SegmentIndicatorController.Shared;
            if (shared == null || waypoint == null) return false;

            if (waypoint.IsTurntableOrder)
            {
                TurntableSite site = TurntableService.Find(waypoint.TurntableId);
                if (site != null)
                {
                    List<TrackSegment> segs = !waypoint.TurntableExitIndex.HasValue
                        ? (site.Bridge != null ? [site.Bridge] : [])
                        : site.Tracks.FirstOrDefault(t => t.Index == waypoint.TurntableExitIndex.Value)?.Segments.ToList() ?? [];
                    if (segs.Count > 0)
                    {
                        _footprintTokens.Add(shared.Add(segs));
                        return true;
                    }
                }
            }

            BaseLocomotive loco = waypoint.Locomotive;
            if (loco == null || ModStateManager.Shared == null) return false;

            LocoWaypointState state = ModStateManager.Shared.GetLocoWaypointState(loco.id);
            if (state == null || state.Waypoints == null || state.Waypoints.Count == 0) return false;

            ForecastRun run = ConsistForecastService.Run(loco, state.Waypoints);
            if (!run.Ghosts.TryGetValue(waypoint.Id, out GhostState ghost) || ghost == null || !ghost.Any)
                return false;

            foreach (var (car, spot) in ghost.Left)
            {
                bool chevrons = car.Car != null && (car.Car.CarType.IsLocomotive || car.Car.CarType.IsTender);
                _footprintTokens.Add(shared.Add(spot.Path, LeftCutPreviewColor, chevrons));
            }
            foreach (var (car, spot) in ghost.Train)
            {
                bool chevrons = car.Car != null && (car.Car.CarType.IsLocomotive || car.Car.CarType.IsTender);
                _footprintTokens.Add(shared.Add(spot.Reversed().Path, TrainPreviewColor, chevrons));
            }
            return _footprintTokens.Count > 0;
        }

        private void RestartTimeout()
        {
            if (_coroutine != null)
                StopCoroutine(_coroutine);
            _coroutine = StartCoroutine(FootprintTimeoutLoop());
        }

        public void EndPreview()
        {
            try
            {
                Cleanup();
            }
            catch (System.Exception e)
            {
                ModLocator.Loader.LogError($"Failed WaypointPreviewer cleanup: {e}");
            }
        }

        private void ShowSingleFootprint(Track.Location location)
        {
            SegmentIndicatorController shared = SegmentIndicatorController.Shared;
            if (shared == null) return;

            List<float> carLengths = _waypoint?.Locomotive != null
                ? _waypoint.Locomotive.EnumerateCoupled().Select(c => c.carLength).ToList()
                : [_genericLocoLength];
            if (carLengths.Count == 0) carLengths = [_genericLocoLength];
            float trainLength = carLengths.Sum();

            IReadOnlyList<JunctionTurn> readOnlyList = [];
            _carFootprints.Clear();
            _waypointPoseOption.DerivePlacement(Graph.Shared.Current, location, _nearSide, trainLength, null, null, carLengths, _carFootprints, readOnlyList);

            for (int i = 0; i < _carFootprints.Count; i++)
            {
                string tok = shared.Add([], TrainPreviewColor);
                shared.UpdatePath(tok, _carFootprints[i]);
                shared.SetDirectional(tok, i == 0);
                shared.SetColor(tok, TrainPreviewColor);
                _footprintTokens.Add(tok);
            }
        }

        private void ClearFootprint()
        {
            if (_footprintTokens.Count == 0)
                return;

            SegmentIndicatorController shared = SegmentIndicatorController.Shared;
            if (shared != null)
            {
                foreach (string footprintToken in _footprintTokens)
                {
                    try { shared.Remove(footprintToken); } catch { }
                }
            }

            _footprintTokens.Clear();

            if (_coroutine != null)
            {
                StopCoroutine(_coroutine);
                _coroutine = null;
            }
        }

        private void Cleanup()
        {
            _waypoint = null;
            ClearFootprint();
        }

        private IEnumerator FootprintTimeoutLoop()
        {
            yield return new WaitForSeconds(KeepAliveSeconds);
            ClearFootprint();
        }
    }
}
