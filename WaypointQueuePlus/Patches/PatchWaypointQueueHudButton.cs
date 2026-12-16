using HarmonyLib;
using Model;
using System;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using UI.EngineControls;
using UI.Tooltips;
using UnityEngine;
using UnityEngine.UI;
using WaypointQueue.Services;
using WaypointQueue.State;

namespace WaypointQueue.Patches
{
    /// <summary>
    /// Adds a native-styled Waypoint Queue button directly to the right of the Stop/Clear Waypoint
    /// button in Railroader's bottom-left AE Waypoint HUD panel, with a live queue count badge.
    /// </summary>
    [HarmonyPatch(typeof(AutoEngineerWaypointControls))]
    internal static class PatchWaypointQueueHudButton
    {
        private const string ButtonObjectName = "WQP_OpenQueueButton";

        private static readonly AccessTools.FieldRef<AutoEngineerWaypointControls, Button> SetButtonField =
            AccessTools.FieldRefAccess<AutoEngineerWaypointControls, Button>("setWaypointButton");

        private static readonly AccessTools.FieldRef<AutoEngineerWaypointControls, Button> ClearButtonField =
            AccessTools.FieldRefAccess<AutoEngineerWaypointControls, Button>("clearWaypointButton");

        private static readonly AccessTools.FieldRef<AutoEngineerWaypointControls, global::UI.CarControlSlider> MaxSpeedSliderField =
            AccessTools.FieldRefAccess<AutoEngineerWaypointControls, global::UI.CarControlSlider>("maxSpeedSlider");

        private static readonly AccessTools.FieldRef<AutoEngineerWaypointControls, TMP_Text> MaxSpeedLabelField =
            AccessTools.FieldRefAccess<AutoEngineerWaypointControls, TMP_Text>("maxSpeedLabel");

        private static Sprite _queueIconSprite;
        private static readonly Dictionary<AutoEngineerWaypointControls, HudButtonHandle> Handles = [];

        private sealed class HudButtonHandle
        {
            public GameObject ButtonGO;
            public Button Button;
            public Image IconImage;
            public TMP_Text BadgeText;
            public bool OverlapChecked;
        }

        public static void Cleanup()
        {
            foreach (var h in Handles.Values)
            {
                if (h?.ButtonGO != null)
                    UnityEngine.Object.Destroy(h.ButtonGO);
            }
            Handles.Clear();
            if (_queueIconSprite != null)
            {
                if (_queueIconSprite.texture != null)
                    UnityEngine.Object.Destroy(_queueIconSprite.texture);
                UnityEngine.Object.Destroy(_queueIconSprite);
                _queueIconSprite = null;
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch("Awake")]
        private static void AwakePostfix(AutoEngineerWaypointControls __instance)
        {
            try
            {
                EnsureButton(__instance);
            }
            catch (Exception ex)
            {
                ModLocator.Loader?.LogError(ex, "WQP HUD button: failed in AwakePostfix");
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch("UpdateControls")]
        private static void UpdateControlsPostfix(AutoEngineerWaypointControls __instance)
        {
            try
            {
                HudButtonHandle handle = EnsureButton(__instance);
                if (handle == null)
                    return;

                if (!handle.OverlapChecked && handle.ButtonGO.activeInHierarchy)
                {
                    handle.OverlapChecked = true;
                    EnsureNoSliderOverlap(__instance, handle.ButtonGO.transform as RectTransform);
                }

                UpdateBadge(handle);
            }
            catch (Exception ex)
            {
                ModLocator.Loader?.LogDebug($"WQP HUD button update error: {ex.Message}");
            }
        }

        private static HudButtonHandle EnsureButton(AutoEngineerWaypointControls controls)
        {
            if (controls == null)
                return null;

            if (Handles.TryGetValue(controls, out var existing) && existing?.ButtonGO != null)
                return existing;

            Button clearBtn = ClearButtonField(controls);
            Button setBtn = SetButtonField(controls);
            if (clearBtn == null)
                return null;

            Transform parent = clearBtn.transform.parent;
            if (parent == null)
                return null;

            // Avoid duplicating if already present in hierarchy.
            Transform existingTf = parent.Find(ButtonObjectName);
            if (existingTf != null)
                UnityEngine.Object.DestroyImmediate(existingTf.gameObject);

            GameObject go = UnityEngine.Object.Instantiate(clearBtn.gameObject, parent, false);
            go.name = ButtonObjectName;
            go.transform.SetSiblingIndex(clearBtn.transform.GetSiblingIndex() + 1);
            go.SetActive(true);

            Button button = go.GetComponent<Button>();
            button.onClick = new Button.ButtonClickedEvent();
            button.onClick.AddListener(() => ModLocator.Loader?.WaypointWindow?.Toggle());
            button.interactable = true;

            foreach (UITooltipProvider tp in go.GetComponentsInChildren<UITooltipProvider>(true))
                UnityEngine.Object.Destroy(tp);

            UITooltipProvider tooltip = go.AddComponent<UITooltipProvider>();
            tooltip.DynamicTooltipInfo = BuildTooltipInfo;

            // Replace the inner icon sprite while preserving the native button frame and color tint.
            Image[] images = go.GetComponentsInChildren<Image>(true);
            Image iconImg = images.Length > 1 ? images[images.Length - 1] : images.FirstOrDefault();
            if (iconImg != null)
            {
                iconImg.sprite = GetOrCreateQueueIcon();
                iconImg.overrideSprite = null;
                iconImg.preserveAspect = true;
            }

            // Create a small corner badge for the active queue count.
            TMP_Text badge = CreateBadge(go.transform as RectTransform, MaxSpeedLabelField(controls));

            PositionButton(parent, setBtn?.transform as RectTransform, clearBtn.transform as RectTransform, go.transform as RectTransform);

            var handle = new HudButtonHandle
            {
                ButtonGO = go,
                Button = button,
                IconImage = iconImg,
                BadgeText = badge,
                OverlapChecked = false,
            };
            Handles[controls] = handle;

            UpdateBadge(handle);
            ModLocator.Loader?.Log($"WQP: added Waypoint Queue button to AE Waypoint HUD (parent={parent.name}, hasHLG={parent.GetComponent<HorizontalLayoutGroup>() != null}).");
            return handle;
        }

        private static void PositionButton(Transform parent, RectTransform setRt, RectTransform clearRt, RectTransform queueRt)
        {
            if (clearRt == null || queueRt == null)
                return;

            var hlg = parent.GetComponent<HorizontalLayoutGroup>();
            if (hlg != null)
            {
                float btnW = clearRt.rect.width > 1f ? clearRt.rect.width : (clearRt.sizeDelta.x > 1f ? clearRt.sizeDelta.x : 34f);
                var le = parent.GetComponent<LayoutElement>();
                if (le != null)
                {
                    if (le.preferredWidth > 0f) le.preferredWidth += btnW + hlg.spacing;
                    if (le.minWidth > 0f) le.minWidth += btnW + hlg.spacing;
                }
                LayoutRebuilder.ForceRebuildLayoutImmediate(parent as RectTransform);
                if (parent.parent is RectTransform grandParent)
                    LayoutRebuilder.ForceRebuildLayoutImmediate(grandParent);
                return;
            }

            // Manual RectTransform placement immediately to the right of clearWaypointButton.
            float width = clearRt.rect.width > 1f ? clearRt.rect.width : (clearRt.sizeDelta.x > 1f ? clearRt.sizeDelta.x : 34f);
            float gap = 4f;
            if (setRt != null && setRt.parent == clearRt.parent)
            {
                float measured = (clearRt.anchoredPosition.x - setRt.anchoredPosition.x) - width;
                if (measured >= 0f && measured <= 16f)
                    gap = measured;
            }

            queueRt.anchorMin = clearRt.anchorMin;
            queueRt.anchorMax = clearRt.anchorMax;
            queueRt.pivot = clearRt.pivot;
            queueRt.sizeDelta = clearRt.sizeDelta;
            queueRt.anchoredPosition = new Vector2(clearRt.anchoredPosition.x + width + gap, clearRt.anchoredPosition.y);
        }

        private static void EnsureNoSliderOverlap(AutoEngineerWaypointControls controls, RectTransform queueRt)
        {
            global::UI.CarControlSlider slider = MaxSpeedSliderField(controls);
            if (slider == null || queueRt == null)
                return;

            RectTransform sliderRt = slider.transform as RectTransform;
            if (sliderRt == null)
                return;

            // Rebuild layout first so world corners reflect final positions.
            if (controls.transform is RectTransform rootRt)
                LayoutRebuilder.ForceRebuildLayoutImmediate(rootRt);

            var qCorners = new Vector3[4];
            var sCorners = new Vector3[4];
            queueRt.GetWorldCorners(qCorners);
            sliderRt.GetWorldCorners(sCorners);

            float qRight = qCorners[2].x;
            float sLeft = sCorners[0].x;
            float scale = sliderRt.lossyScale.x > 0.001f ? sliderRt.lossyScale.x : 1f;
            float desiredGapWorld = 8f * scale;

            float overlapWorld = (qRight + desiredGapWorld) - sLeft;
            if (overlapWorld <= 0.5f)
                return;

            float dxLocal = overlapWorld / scale;

            // If slider sits inside its own column container (e.g. slider + "MAX SPEED MPH" label),
            // nudge that column container's left edge; otherwise adjust the slider RectTransform directly.
            RectTransform target = sliderRt;
            if (sliderRt.parent is RectTransform sliderParent && sliderParent != queueRt.parent && sliderParent != controls.transform)
            {
                // Make sure the parent doesn't also contain the waypoint buttons!
                if (!queueRt.IsChildOf(sliderParent))
                    target = sliderParent;
            }

            // Shrink from the left edge while keeping the right edge anchored in place.
            bool stretchedX = Mathf.Abs(target.anchorMax.x - target.anchorMin.x) > 0.01f;
            if (stretchedX)
            {
                target.offsetMin = new Vector2(target.offsetMin.x + dxLocal, target.offsetMin.y);
            }
            else
            {
                float newW = Mathf.Max(60f, target.sizeDelta.x - dxLocal);
                float actualShrink = target.sizeDelta.x - newW;
                target.sizeDelta = new Vector2(newW, target.sizeDelta.y);
                target.anchoredPosition = new Vector2(target.anchoredPosition.x + actualShrink * (1f - target.pivot.x), target.anchoredPosition.y);
            }

            // Also nudge any sibling "MAX SPEED MPH" label directly under the slider if we moved sliderRt directly.
            if (target == sliderRt && sliderRt.parent != null)
            {
                foreach (TMP_Text txt in sliderRt.parent.GetComponentsInChildren<TMP_Text>(true))
                {
                    if (txt.transform.IsChildOf(sliderRt)) continue;
                    if (txt.text != null && txt.text.IndexOf("SPEED", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        var lrt = txt.rectTransform;
                        var lCorners = new Vector3[4];
                        lrt.GetWorldCorners(lCorners);
                        if (Mathf.Abs(lCorners[0].x - sLeft) < 16f * scale)
                        {
                            lrt.anchoredPosition = new Vector2(lrt.anchoredPosition.x + dxLocal, lrt.anchoredPosition.y);
                        }
                    }
                }
            }

            ModLocator.Loader?.Log($"WQP HUD button: shifted {target.name} right by {dxLocal:0.0}px to clear queue button.");
        }

        private static TMP_Text CreateBadge(RectTransform parent, TMP_Text templateText)
        {
            var go = new GameObject("WQP_Badge", typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = new Vector2(0.45f, 0f);
            rt.anchorMax = new Vector2(1f, 0.55f);
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = new Vector2(-2f, 2f);

            var tmp = go.AddComponent<TextMeshProUGUI>();
            if (templateText != null && templateText.font != null)
                tmp.font = templateText.font;
            tmp.fontSize = 11f;
            tmp.fontStyle = FontStyles.Bold;
            tmp.alignment = TextAlignmentOptions.BottomRight;
            tmp.raycastTarget = false;
            tmp.textWrappingMode = TextWrappingModes.NoWrap;
            tmp.overflowMode = TextOverflowModes.Overflow;
            tmp.text = "";
            return tmp;
        }

        private static void UpdateBadge(HudButtonHandle handle)
        {
            if (handle?.BadgeText == null)
                return;

            BaseLocomotive loco = TrainController.Shared?.SelectedLocomotive;
            if (loco == null || ModStateManager.Shared == null)
            {
                handle.BadgeText.text = "";
                return;
            }

            if (ConductorBridge.IsActivelyConducted(loco))
            {
                handle.BadgeText.text = "C";
                handle.BadgeText.color = new Color(0.49f, 0.77f, 1f, 1f);
                return;
            }

            if (ModStateManager.Shared.LocoWaypointStates.TryGetValue(loco.id, out var state) && state.Waypoints.Count > 0)
            {
                int count = state.Waypoints.Count;
                bool hasError = state.Waypoints.Any(w => w.Errors.Any());
                var meetSvc = ModLocator.ServiceProvider?.GetService<ConductorMeetService>();
                bool yielding = meetSvc != null && meetSvc.IsYielding(loco.id);

                handle.BadgeText.text = count.ToString();
                if (hasError)
                    handle.BadgeText.color = new Color(1f, 0.42f, 0.42f, 1f);
                else if (state.IsPaused || yielding)
                    handle.BadgeText.color = new Color(0.95f, 0.70f, 0.25f, 1f);
                else
                    handle.BadgeText.color = new Color(0.92f, 0.87f, 0.72f, 1f);
            }
            else
            {
                handle.BadgeText.text = "";
            }
        }

        private static TooltipInfo BuildTooltipInfo()
        {
            BaseLocomotive loco = TrainController.Shared?.SelectedLocomotive;
            if (loco == null)
                return new TooltipInfo("Waypoint Queue Plus", "Click to open Waypoint Queue window");

            if (ConductorBridge.IsActivelyConducted(loco))
                return new TooltipInfo("Waypoint Queue Plus", $"Managed by Conductor ({ConductorBridge.GetConductorStatus(loco)}). Click to inspect or pause & queue orders.");

            if (ModStateManager.Shared != null && ModStateManager.Shared.LocoWaypointStates.TryGetValue(loco.id, out var state) && state.Waypoints.Count > 0)
            {
                string extra = state.IsPaused ? " (Paused)" : (state.Waypoints.Any(w => w.Errors.Any()) ? " (Error)" : "");
                return new TooltipInfo("Waypoint Queue Plus", $"{loco.DisplayName}: {state.Waypoints.Count} queued waypoint{(state.Waypoints.Count == 1 ? "" : "s")}{extra}. Click to open.");
            }

            return new TooltipInfo("Waypoint Queue Plus", $"Click to open Waypoint Queue for {loco.DisplayName}");
        }

        private static Sprite GetOrCreateQueueIcon()
        {
            if (_queueIconSprite != null)
                return _queueIconSprite;

            const int N = 64;
            var tex = new Texture2D(N, N, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave,
            };

            var px = new Color32[N * N];
            float[] rowsY = { 46f, 32f, 18f };
            const float dotX = 16f;
            const float dotR = 3.8f;
            const float barX0 = 25f;
            const float barX1 = 50f;
            const float barHalfH = 2.8f;

            for (int y = 0; y < N; y++)
            {
                for (int x = 0; x < N; x++)
                {
                    float fx = x + 0.5f;
                    float fy = y + 0.5f;
                    float alpha = 0f;

                    for (int r = 0; r < rowsY.Length; r++)
                    {
                        float ry = rowsY[r];

                        // Bullet dot (antialiased circle)
                        float dDot = Mathf.Sqrt((fx - dotX) * (fx - dotX) + (fy - ry) * (fy - ry)) - dotR;
                        float aDot = Mathf.Clamp01(0.5f - dDot);
                        if (aDot > alpha) alpha = aDot;

                        // Rounded horizontal bar (capsule SDF)
                        float cx = Mathf.Clamp(fx, barX0, barX1);
                        float dBar = Mathf.Sqrt((fx - cx) * (fx - cx) + (fy - ry) * (fy - ry)) - barHalfH;
                        float aBar = Mathf.Clamp01(0.5f - dBar);
                        if (aBar > alpha) alpha = aBar;
                    }

                    byte a = (byte)Mathf.RoundToInt(alpha * 255f);
                    px[y * N + x] = new Color32(255, 255, 255, a);
                }
            }

            tex.SetPixels32(px);
            tex.Apply(false, true);
            _queueIconSprite = Sprite.Create(tex, new Rect(0, 0, N, N), new Vector2(0.5f, 0.5f), 100f);
            _queueIconSprite.hideFlags = HideFlags.HideAndDontSave;
            return _queueIconSprite;
        }
    }
}
