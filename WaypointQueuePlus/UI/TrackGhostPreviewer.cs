using Game.Events;
using Model;
using Model.AI;
using System;
using System.Collections.Generic;
using System.Linq;
using Track;
using UI;
using UnityEngine;
using UnityEngine.EventSystems;
using WaypointQueue.Services;

namespace WaypointQueue.UI
{
    /// <summary>
    /// Draws per-car track ghost highlights when hovering a waypoint card in the Waypoints window:
    /// shows every car of the projected train (loco, tender, and all cars) in cyan AND every
    /// cut left behind by earlier queued steps in warm amber.
    /// Adapted from QbanRambo's Train Orders (Ghosts.cs — MIT License).
    /// </summary>
    internal class TrackGhostPreviewer : MonoBehaviour
    {
        public static TrackGhostPreviewer Shared { get; private set; }

        private static readonly Color TrainGhostColor = new(0.25f, 0.85f, 1f);
        private static readonly Color LeftCutColor = new(1f, 0.72f, 0.25f);
        private static readonly Color ProblemGhostColor = new(1f, 0.35f, 0.3f);

        private readonly List<string> _tokens = [];
        private string _activeWpId;
        private string _activeSig;

        private void Awake()
        {
            Shared = this;
        }

        private void OnEnable()
        {
            EventBus.Subscribe<MapWillUnloadEvent>(this, _ => Clear());
            EventBus.Subscribe<SelectedCarChanged>(this, _ => Clear());
        }

        private void OnDisable()
        {
            EventBus.Unsubscribe(this);
            Clear();
        }

        private void OnDestroy()
        {
            Clear();
            if (Shared == this) Shared = null;
        }

        public void Show(ManagedWaypoint waypoint, GhostState ghost, ForecastResult forecast)
        {
            if (waypoint == null)
            {
                Clear();
                return;
            }

            string sig = ghost != null ? $"{waypoint.Id}:{ghost.Signature}" : waypoint.Id;
            if (_activeWpId == waypoint.Id && _activeSig == sig && _tokens.Count > 0)
                return;

            Clear();

            var indicator = SegmentIndicatorController.Shared;
            if (indicator == null) return;

            try
            {
                // Turntable orders highlight the bridge or target stall/lead segments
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
                            _tokens.Add(indicator.Add(segs));
                            _activeWpId = waypoint.Id;
                            _activeSig = sig;
                            return;
                        }
                    }
                }

                // Full per-car forecast ghost: all standing cuts left by earlier steps + every car in the projected train!
                if (ghost != null && ghost.Any)
                {
                    Color trainColor = forecast != null && forecast.Problem ? ProblemGhostColor : TrainGhostColor;
                    foreach (var (car, spot) in ghost.Left)
                    {
                        _tokens.Add(indicator.Add(spot.Path, LeftCutColor, ShowsChevrons(car)));
                    }
                    foreach (var (car, spot) in ghost.Train)
                    {
                        _tokens.Add(indicator.Add(spot.Reversed().Path, trainColor, ShowsChevrons(car)));
                    }
                    _activeWpId = waypoint.Id;
                    _activeSig = sig;
                    return;
                }

                // Fallback single-ribbon preview if walk spots weren't available
                var graph = Graph.Shared;
                if (graph == null || !waypoint.TryResolveLocation(out Location loc) || !loc.IsValid)
                    return;

                float length = EstimateLength(waypoint, forecast);
                float half = Mathf.Clamp(length * 0.5f, 6f, 250f);
                List<Location> path = [];
                const int steps = 8;
                for (int i = -steps; i <= steps; i++)
                {
                    try
                    {
                        Location pt = graph.LocationByMoving(loc, (half * i) / steps, false, true);
                        if (pt.IsValid) path.Add(pt);
                    }
                    catch { }
                }
                if (path.Count < 2)
                    path = [graph.LocationByMoving(loc, -4f, false, true), loc, graph.LocationByMoving(loc, 4f, false, true)];

                Color color = forecast != null && forecast.Problem ? ProblemGhostColor : TrainGhostColor;
                string token = indicator.Add([], color);
                indicator.UpdatePath(token, path);
                indicator.SetDirectional(token, false);
                indicator.SetColor(token, color);
                _tokens.Add(token);
                _activeWpId = waypoint.Id;
                _activeSig = sig;
            }
            catch (Exception ex)
            {
                ModLocator.Loader?.LogDebug($"TrackGhostPreviewer.Show failed: {ex.Message}");
                Clear();
            }
        }

        public void Clear(string onlyIfWpId = null)
        {
            if (!string.IsNullOrEmpty(onlyIfWpId) && _activeWpId != onlyIfWpId)
                return;

            var indicator = SegmentIndicatorController.Shared;
            if (indicator != null && _tokens.Count > 0)
            {
                foreach (string token in _tokens)
                {
                    try { indicator.Remove(token); } catch { }
                }
            }
            _tokens.Clear();
            _activeWpId = null;
            _activeSig = null;
        }

        private static bool ShowsChevrons(ForecastCar car) => car.Car != null && (car.Car.CarType.IsLocomotive || car.Car.CarType.IsTender);

        private static float EstimateLength(ManagedWaypoint waypoint, ForecastResult forecast)
        {
            if (forecast != null && forecast.After != null && forecast.After.Count > 0)
                return forecast.After.Sum(fc => fc.Car != null ? fc.Car.carLength : 14f);
            if (waypoint.Locomotive != null)
                return AutoEngineerPlanner.CalculateTotalLength(waypoint.Locomotive.EnumerateCoupled().ToList());
            return 30f;
        }
    }

    internal sealed class UIHoverHook : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        public Action OnEnter;
        public Action OnExit;

        public void OnPointerEnter(PointerEventData eventData) => OnEnter?.Invoke();
        public void OnPointerExit(PointerEventData eventData) => OnExit?.Invoke();
        private void OnDisable() => OnExit?.Invoke();
    }

    internal sealed class UIClickHook : MonoBehaviour, IPointerClickHandler
    {
        public Action OnClick;
        public void OnPointerClick(PointerEventData eventData)
        {
            if (eventData.button == PointerEventData.InputButton.Left)
                OnClick?.Invoke();
        }
    }
}
