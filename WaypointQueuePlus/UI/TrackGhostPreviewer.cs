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
    /// Draws a translucent native track highlight ribbon when hovering a waypoint card in the
    /// Waypoints window, previewing the projected train length along the track at that stop.
    /// </summary>
    internal class TrackGhostPreviewer : MonoBehaviour
    {
        public static TrackGhostPreviewer Shared { get; private set; }

        private string _ghostToken;
        private string _activeWpId;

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

        public void Show(ManagedWaypoint waypoint, ForecastResult forecast)
        {
            if (waypoint == null || !waypoint.TryResolveLocation(out Location loc) || !loc.IsValid)
            {
                Clear();
                return;
            }

            if (_activeWpId == waypoint.Id && !string.IsNullOrEmpty(_ghostToken))
                return;

            Clear();

            var indicator = SegmentIndicatorController.Shared;
            var graph = Graph.Shared;
            if (indicator == null || graph == null) return;

            try
            {
                float length = EstimateLength(waypoint, forecast);
                float half = Mathf.Clamp(length * 0.5f, 6f, 250f);

                List<Location> path = [];
                const int steps = 8;
                for (int i = -steps; i <= steps; i++)
                {
                    float offset = (half * i) / steps;
                    try
                    {
                        Location pt = graph.LocationByMoving(loc, offset, false, true);
                        if (pt.IsValid) path.Add(pt);
                    }
                    catch { }
                }

                if (path.Count < 2)
                {
                    path = [graph.LocationByMoving(loc, -4f, false, true), loc, graph.LocationByMoving(loc, 4f, false, true)];
                }

                Color color = forecast != null && forecast.Problem
                    ? new Color(1f, 0.35f, 0.3f, 0.85f)
                    : (waypoint.IsStationOrder
                        ? new Color(0.4f, 0.85f, 1f, 0.85f)
                        : (waypoint.HasAnyCouplingOrders
                            ? new Color(1f, 0.72f, 0.25f, 0.85f)
                            : new Color(0.45f, 0.92f, 0.55f, 0.85f)));

                _ghostToken = indicator.Add([], color);
                indicator.UpdatePath(_ghostToken, path);
                indicator.SetDirectional(_ghostToken, false);
                indicator.SetColor(_ghostToken, color);
                _activeWpId = waypoint.Id;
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

            if (!string.IsNullOrEmpty(_ghostToken))
            {
                try { SegmentIndicatorController.Shared?.Remove(_ghostToken); } catch { }
                _ghostToken = null;
            }
            _activeWpId = null;
        }

        private static float EstimateLength(ManagedWaypoint waypoint, ForecastResult forecast)
        {
            if (forecast != null && forecast.After != null && forecast.After.Count > 0)
            {
                float sum = 0f;
                foreach (var fc in forecast.After)
                {
                    sum += fc.Car != null ? fc.Car.carLength : 14f;
                }
                return sum;
            }
            if (waypoint.Locomotive != null)
            {
                var cars = waypoint.Locomotive.EnumerateCoupled().ToList();
                return AutoEngineerPlanner.CalculateTotalLength(cars);
            }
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
