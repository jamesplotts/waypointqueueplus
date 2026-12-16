using Game.Events;
using Helpers;
using Model;
using System;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using Track;
using UI.Common;
using UI.Map;
using UnityEngine;
using UnityEngine.UI;
using WaypointQueue.Services;
using WaypointQueue.State;
using WaypointQueue.State.Events;

namespace WaypointQueue.UI
{
    /// <summary>
    /// Renders numbered, color-coded waypoint markers (1, 2, 3...) and a connecting order line
    /// on Railroader's Map window for the currently selected locomotive's waypoint queue.
    /// </summary>
    internal class MapWaypointIndicators : MonoBehaviour
    {
        public static MapWaypointIndicators Shared { get; private set; }

        private const float PinHeightOffset = 2300f;
        private const float LineHeightOffset = 2250f;
        private const float LocoPosUpdateInterval = 0.25f;

        private GameObject _rootGO;
        private readonly List<GameObject> _markerObjects = [];
        private LineRenderer _orderLine;
        private Material _lineMaterial;
        private Sprite _circleSprite;

        private string _activeLocoId;
        private readonly List<Vector3> _waypointGamePositions = [];
        private float _nextLiveUpdate;

        private void Awake()
        {
            Shared = this;
        }

        private void OnDestroy()
        {
            ClearMarkers();
            DestroyRoot();
            if (_circleSprite != null)
            {
                if (_circleSprite.texture != null)
                    Destroy(_circleSprite.texture);
                Destroy(_circleSprite);
                _circleSprite = null;
            }
            if (_lineMaterial != null)
            {
                Destroy(_lineMaterial);
                _lineMaterial = null;
            }
            if (Shared == this)
                Shared = null;
        }

        private void OnEnable()
        {
            EventBus.Subscribe<SelectedCarChanged>(this, _ => Refresh());
            EventBus.Subscribe<QueueDidUpdate>(this, _ => Refresh());
            EventBus.Subscribe<WaypointDidUpdate>(this, _ => Refresh());
            EventBus.Subscribe<WaypointWasAppended>(this, _ => Refresh());
            EventBus.Subscribe<MapDidLoadEvent>(this, _ => Refresh());
            EventBus.Subscribe<MapDidUnloadEvent>(this, _ =>
            {
                ClearMarkers();
                DestroyRoot();
            });
        }

        private void OnDisable()
        {
            EventBus.Unsubscribe(this);
            ClearMarkers();
        }

        private void Update()
        {
            if (_orderLine == null || !_orderLine.enabled || string.IsNullOrEmpty(_activeLocoId))
                return;

            if (Time.unscaledTime < _nextLiveUpdate)
                return;
            _nextLiveUpdate = Time.unscaledTime + LocoPosUpdateInterval;

            UpdateLiveLineAndWidth();
        }

        public void Refresh()
        {
            ClearMarkers();

            if (!ModLocator.Settings.ShowMapWaypointIndicators)
                return;

            var tc = TrainController.Shared;
            if (tc == null || tc.locomotiveMapIconPrefab == null || ModStateManager.Shared == null || Graph.Shared == null)
                return;

            BaseLocomotive loco = tc.SelectedLocomotive;
            if (loco == null || loco.IsInBardo)
                return;

            if (!ModStateManager.Shared.LocoWaypointStates.TryGetValue(loco.id, out var state)
                || state.Waypoints == null || state.Waypoints.Count == 0)
            {
                return;
            }

            EnsureRoot(tc.locomotiveMapIconPrefab.gameObject.layer);
            if (_rootGO == null)
                return;

            _activeLocoId = loco.id;
            _waypointGamePositions.Clear();

            var meetSvc = ModLocator.ServiceProvider?.GetService<ConductorMeetService>();
            bool yielding = meetSvc != null && meetSvc.IsYielding(loco.id);

            try
            {
                for (int i = 0; i < state.Waypoints.Count; i++)
                {
                    ManagedWaypoint wp = state.Waypoints[i];
                    if (wp == null || !wp.TryResolveLocation(out Location loc))
                        continue;

                    Vector3 gamePos = Graph.Shared.GetPosition(loc);
                    _waypointGamePositions.Add(gamePos);

                    CreatePinMarker(tc.locomotiveMapIconPrefab, loco, state, wp, i, gamePos, yielding);
                }

                if (ModLocator.Settings.ShowMapOrderLine)
                {
                    BuildOrderLine(loco, tc.locomotiveMapIconPrefab.gameObject.layer);
                }
            }
            catch (Exception ex)
            {
                ModLocator.Loader?.LogDebug($"MapWaypointIndicators refresh failed: {ex.Message}");
            }
        }

        private void CreatePinMarker(
            MapIcon prefab,
            BaseLocomotive loco,
            LocoWaypointState state,
            ManagedWaypoint wp,
            int index,
            Vector3 gamePos,
            bool yielding)
        {
            MapIcon icon = Instantiate(prefab, _rootGO.transform);
            icon.name = $"WQP_MapPin_{index + 1}";
            icon.transform.localPosition = gamePos + Vector3.up * PinHeightOffset;
            icon.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);

            Color pinColor = ChoosePinColor(state, wp, index, yielding);

            const float pinDiameter = 82f;

            if (icon.transform is RectTransform canvasRt)
            {
                canvasRt.sizeDelta = new Vector2(pinDiameter, pinDiameter);
            }

            Image[] images = icon.GetComponentsInChildren<Image>(true);
            for (int k = 0; k < images.Length; k++)
            {
                Image img = images[k];
                if (k == 0)
                {
                    img.sprite = GetOrCreateCircleSprite();
                    img.overrideSprite = null;
                    img.color = pinColor;
                    img.preserveAspect = true;
                    img.enabled = true;
                    var rt = img.rectTransform;
                    rt.anchorMin = new Vector2(0.5f, 0.5f);
                    rt.anchorMax = new Vector2(0.5f, 0.5f);
                    rt.pivot = new Vector2(0.5f, 0.5f);
                    rt.anchoredPosition = Vector2.zero;
                    rt.sizeDelta = new Vector2(pinDiameter, pinDiameter);
                }
                else
                {
                    // Disable extra sub-images from the locomotive prefab (e.g. direction arrows)
                    img.enabled = false;
                }
            }

            icon.SetText((index + 1).ToString());
            TMP_Text tmp = icon.GetComponentInChildren<TMP_Text>(true);
            if (tmp != null)
            {
                tmp.color = new Color(0.08f, 0.08f, 0.08f, 1f);
                tmp.fontStyle = FontStyles.Bold;
                tmp.fontSize = index >= 9 ? 24f : 30f;
                tmp.alignment = TextAlignmentOptions.Center;
                tmp.rectTransform.anchorMin = new Vector2(0.5f, 0.5f);
                tmp.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
                tmp.rectTransform.pivot = new Vector2(0.5f, 0.5f);
                tmp.rectTransform.sizeDelta = new Vector2(pinDiameter, pinDiameter);
                tmp.rectTransform.anchoredPosition = Vector2.zero;
                tmp.rectTransform.localRotation = Quaternion.identity;
            }

            // Capture for click handler
            string wpId = wp.Id;
            int wpNum = index + 1;
            string wpSummary = !string.IsNullOrEmpty(wp.Name) ? wp.Name : WaypointDescriber.Describe(wp);
            if (string.IsNullOrEmpty(wpSummary)) wpSummary = wp.AreaName ?? "Waypoint";
            Location targetLoc = wp.Location;
            string locoLabel = loco.DisplayName;

            icon.OnClick = () =>
            {
                if (global::UI.GameInput.IsShiftDown)
                {
                    WaypointWindow.Shared?.ExpandAndShowWaypoint(wpId);
                }
                else
                {
                    CameraSelector.shared?.JumpToPoint(targetLoc.GetPosition(), targetLoc.GetRotation(), CameraSelector.CameraIdentifier.Strategy);
                    Toast.Present($"{locoLabel} — Waypoint {wpNum}: {wpSummary}");
                }
            };

            _markerObjects.Add(icon.gameObject);
        }

        private static Color ChoosePinColor(LocoWaypointState state, ManagedWaypoint wp, int index, bool yielding)
        {
            if (wp.Errors != null && wp.Errors.Count > 0)
                return new Color(1.00f, 0.34f, 0.34f, 0.96f); // Red: error

            if (index == 0)
            {
                if (state.IsPaused || yielding)
                    return new Color(0.95f, 0.65f, 0.22f, 0.96f); // Amber: paused / yielding
                return new Color(1.00f, 0.84f, 0.30f, 0.98f); // Bright gold: active #1
            }

            if (wp.HasAnyCouplingOrders)
                return new Color(1.00f, 0.58f, 0.22f, 0.94f); // Orange: couple

            if (wp.HasAnyUncouplingOrders)
                return new Color(0.94f, 0.42f, 0.42f, 0.94f); // Coral: uncouple

            return new Color(0.36f, 0.75f, 1.00f, 0.94f); // Sky blue: stop/pass/wait/refuel
        }

        private void BuildOrderLine(BaseLocomotive loco, int mapLayer)
        {
            if (_waypointGamePositions.Count == 0 || _rootGO == null)
                return;

            var lineGO = new GameObject("WQP_MapOrderLine");
            lineGO.layer = mapLayer;
            lineGO.transform.SetParent(_rootGO.transform, false);
            lineGO.transform.localPosition = Vector3.zero;

            var lr = lineGO.AddComponent<LineRenderer>();
            lr.useWorldSpace = false;
            lr.numCapVertices = 2;
            lr.numCornerVertices = 2;
            lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            lr.receiveShadows = false;
            lr.material = GetOrCreateLineMaterial();
            lr.startColor = new Color(1.00f, 0.84f, 0.30f, 0.70f);
            lr.endColor = new Color(0.36f, 0.75f, 1.00f, 0.55f);

            int totalPts = _waypointGamePositions.Count + 1;
            lr.positionCount = totalPts;

            Vector3 locoPos = Graph.Shared.GetPosition(loco.LocationF);
            lr.SetPosition(0, locoPos + Vector3.up * LineHeightOffset);
            for (int i = 0; i < _waypointGamePositions.Count; i++)
            {
                lr.SetPosition(i + 1, _waypointGamePositions[i] + Vector3.up * LineHeightOffset);
            }

            _orderLine = lr;
            _markerObjects.Add(lineGO);
            UpdateLiveLineAndWidth();
        }

        private void UpdateLiveLineAndWidth()
        {
            if (_orderLine == null)
                return;

            if (!string.IsNullOrEmpty(_activeLocoId)
                && TrainController.Shared != null
                && TrainController.Shared.TryGetCarForId(_activeLocoId, out Car c)
                && c != null && !c.IsInBardo && Graph.Shared != null
                && _orderLine.positionCount > 0)
            {
                Vector3 locoPos = Graph.Shared.GetPosition(c.LocationF);
                _orderLine.SetPosition(0, locoPos + Vector3.up * LineHeightOffset);
            }

            float width = 10f;
            var mb = MapBuilder.Shared;
            if (mb != null && mb.mapCamera != null)
            {
                width = Mathf.Clamp(mb.mapCamera.orthographicSize * 0.008f, 3f, 60f);
            }
            _orderLine.startWidth = width;
            _orderLine.endWidth = width * 0.85f;
        }

        private void EnsureRoot(int mapLayer)
        {
            if (_rootGO != null)
                return;

            _rootGO = new GameObject("WQP_MapWaypointRoot");
            _rootGO.layer = mapLayer;
            _rootGO.transform.position = Vector3.zero;
            if (WorldTransformer.TryGetShared(out WorldTransformer wt) && wt != null)
            {
                wt.AddObjectToMove(_rootGO.transform);
            }
            else
            {
                _rootGO.transform.position = WorldTransformer.GameToWorld(Vector3.zero);
            }
        }

        private void DestroyRoot()
        {
            if (_rootGO == null)
                return;

            if (WorldTransformer.TryGetShared(out WorldTransformer wt) && wt != null)
            {
                try { wt.RemoveObjectToMove(_rootGO.transform); } catch { }
            }
            Destroy(_rootGO);
            _rootGO = null;
        }

        public void ClearMarkers()
        {
            foreach (GameObject go in _markerObjects)
            {
                if (go != null)
                    Destroy(go);
            }
            _markerObjects.Clear();
            _orderLine = null;
            _activeLocoId = null;
            _waypointGamePositions.Clear();
        }

        private Material GetOrCreateLineMaterial()
        {
            if (_lineMaterial != null)
                return _lineMaterial;

            Shader shader = Shader.Find("Sprites/Default") ?? Shader.Find("Unlit/Color");
            _lineMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            return _lineMaterial;
        }

        private Sprite GetOrCreateCircleSprite()
        {
            if (_circleSprite != null)
                return _circleSprite;

            const int N = 64;
            var tex = new Texture2D(N, N, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave,
            };

            var px = new Color32[N * N];
            const float center = N * 0.5f;
            const float outerR = 29f;
            const float borderR = 25.5f;

            for (int y = 0; y < N; y++)
            {
                for (int x = 0; x < N; x++)
                {
                    float dx = (x + 0.5f) - center;
                    float dy = (y + 0.5f) - center;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);

                    float outerAlpha = Mathf.Clamp01(outerR - r + 0.5f);
                    if (outerAlpha <= 0f)
                    {
                        px[y * N + x] = new Color32(0, 0, 0, 0);
                        continue;
                    }

                    // Crisp dark border ring around a bright white interior (tinted by Image.color)
                    float fillFactor = Mathf.Clamp01(borderR - r + 0.5f);
                    byte rgb = (byte)Mathf.RoundToInt(Mathf.Lerp(28f, 255f, fillFactor));
                    byte a = (byte)Mathf.RoundToInt(outerAlpha * 255f);
                    px[y * N + x] = new Color32(rgb, rgb, rgb, a);
                }
            }

            tex.SetPixels32(px);
            tex.Apply(false, true);
            _circleSprite = Sprite.Create(tex, new Rect(0, 0, N, N), new Vector2(0.5f, 0.5f), 100f);
            _circleSprite.hideFlags = HideFlags.HideAndDontSave;
            return _circleSprite;
        }
    }
}
