using Game.Events;
using Model;
using System;
using System.Collections.Generic;
using Track;
using UI;
using UI.Tags;
using UnityEngine;
using WaypointQueue.State;
using WaypointQueue.State.Events;

namespace WaypointQueue.UI
{
    /// <summary>
    /// Draws subtle track markers via SegmentIndicatorController for all queued waypoints of the
    /// currently selected locomotive so multi-step switching plans are visible on the map and track.
    /// </summary>
    internal class QueueOverlayController : MonoBehaviour
    {
        public static QueueOverlayController Shared { get; private set; }

        private readonly List<string> _tokens = [];

        private void Awake()
        {
            Shared = this;
        }

        private void OnDestroy()
        {
            ClearMarkers();
            if (Shared == this)
                Shared = null;
        }

        private void OnEnable()
        {
            EventBus.Subscribe<SelectedCarChanged>(this, _ => Refresh());
            EventBus.Subscribe<QueueDidUpdate>(this, _ => Refresh());
            EventBus.Subscribe<WaypointDidUpdate>(this, _ => Refresh());
            EventBus.Subscribe<WaypointWasAppended>(this, _ => Refresh());
            EventBus.Subscribe<TagVisibilityDidChange>(this, OnTagVisibilityChanged);
            EventBus.Subscribe<MapDidUnloadEvent>(this, _ => ClearMarkers());
        }

        private void OnDisable()
        {
            EventBus.Unsubscribe(this);
            ClearMarkers();
        }

        private void OnTagVisibilityChanged(TagVisibilityDidChange change)
        {
            if (change.IsVisible)
                Refresh();
            else
                ClearMarkers();
        }

        public void Refresh()
        {
            ClearMarkers();

            if (!ModLocator.Settings.ShowQueuedWaypointMarkers)
                return;

            var tagController = TagController.Shared;
            if (tagController == null || !tagController.TagsVisible)
                return;

            var indicator = SegmentIndicatorController.Shared;
            var loco = TrainController.Shared?.SelectedLocomotive;
            if (indicator == null || loco == null || ModStateManager.Shared == null)
                return;

            if (!ModStateManager.Shared.LocoWaypointStates.TryGetValue(loco.id, out var state)
                || state.Waypoints == null || state.Waypoints.Count <= 1)
            {
                return;
            }

            try
            {
                // Start at index 1 because vanilla already renders the active waypoint marker at index 0.
                for (int i = 1; i < state.Waypoints.Count; i++)
                {
                    var wp = state.Waypoints[i];
                    if (wp == null || !wp.TryResolveLocation(out Location loc))
                        continue;

                    Location start = Graph.Shared.LocationByMoving(loc, -4f, false, true);
                    Location end = Graph.Shared.LocationByMoving(loc, 4f, false, true);
                    string token = indicator.Add([], CarTagColor.NoDestination);
                    indicator.UpdatePath(token, [start, loc, end]);
                    indicator.SetDirectional(token, false);
                    Color markerColor = wp.HasAnyCouplingOrders
                        ? new Color(1f, 0.65f, 0.15f)
                        : (wp.HasAnyUncouplingOrders ? new Color(0.95f, 0.35f, 0.35f) : new Color(0.25f, 0.72f, 1f));
                    indicator.SetColor(token, markerColor);
                    _tokens.Add(token);
                }
            }
            catch (Exception ex)
            {
                ModLocator.Loader?.LogDebug($"QueueOverlayController refresh failed: {ex.Message}");
            }
        }

        public void ClearMarkers()
        {
            if (_tokens.Count == 0)
                return;

            var indicator = SegmentIndicatorController.Shared;
            if (indicator != null)
            {
                foreach (string token in _tokens)
                {
                    try { indicator.Remove(token); } catch { }
                }
            }
            _tokens.Clear();
        }
    }
}
