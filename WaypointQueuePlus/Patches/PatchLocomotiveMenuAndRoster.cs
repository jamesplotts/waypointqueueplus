using HarmonyLib;
using Model;
using RollingStock;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UI;
using UI.Common;
using UI.EngineRoster;
using UI.Tooltips;
using UnityEngine;
using UnityEngine.UI;
using WaypointQueue.UI;

namespace WaypointQueue.Patches
{
    /// <summary>
    /// Adds "Waypoint Queue" to every locomotive's right-click context menu and adds a quick-open
    /// button to every row in the Engine Roster.
    /// Pattern adapted from QbanRambo's Train Orders (OrdersMenu.cs / RosterButton.cs, MIT License).
    /// </summary>
    internal static class LocomotiveEntryPoints
    {
        internal static Car PendingContextMenuCar;
        private static Sprite _rosterIconSprite;

        internal static void OpenForLocomotive(BaseLocomotive locomotive)
        {
            if (locomotive == null)
                return;

            if (TrainController.Shared != null && TrainController.Shared.SelectedLocomotive != locomotive)
            {
                TrainController.Shared.SelectedCar = locomotive;
            }
            WaypointWindow.Shared?.Show();
        }

        internal static void ToggleForLocomotive(BaseLocomotive locomotive)
        {
            if (locomotive == null)
                return;

            var window = WaypointWindow.Shared;
            if (window == null)
                return;

            bool sameLoco = TrainController.Shared != null && TrainController.Shared.SelectedLocomotive == locomotive;
            if (window.IsVisible && sameLoco)
            {
                window.Hide();
                return;
            }

            if (!sameLoco && TrainController.Shared != null)
            {
                TrainController.Shared.SelectedCar = locomotive;
            }
            window.Show();
        }

        internal static IReadOnlyList<MenuItem> AddContextMenuItem(IReadOnlyList<MenuItem> items, BaseLocomotive locomotive)
        {
            List<MenuItem> list = [.. items];
            int selectIdx = list.FindIndex(item => item.Label == "Select" || item.Label == "Deselect");
            int insertAt = selectIdx < 0 ? list.Count : selectIdx + 1;
            list.Insert(insertAt, MenuItem.Action("Waypoint Queue", () => OpenForLocomotive(locomotive)));
            return list;
        }

        internal static Sprite GetRosterIcon()
        {
            if (_rosterIconSprite != null)
                return _rosterIconSprite;

            const int size = 32;
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.DontSave
            };

            Color32 clear = new Color32(0, 0, 0, 0);
            Color32 white = new Color32(255, 255, 255, 255);
            Color32[] pixels = new Color32[size * size];
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = clear;

            void FillRect(int x0, int y0, int x1, int y1)
            {
                for (int y = Math.Max(0, y0); y < Math.Min(size, y1); y++)
                    for (int x = Math.Max(0, x0); x < Math.Min(size, x1); x++)
                        pixels[y * size + x] = white;
            }

            // Three clean bulleted list rows representing a waypoint queue
            int[] rowYs = [22, 14, 6];
            foreach (int y in rowYs)
            {
                FillRect(4, y, 8, y + 4);
                FillRect(11, y + 1, 28, y + 3);
            }

            tex.SetPixels32(pixels);
            tex.Apply(false);
            _rosterIconSprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f);
            _rosterIconSprite.hideFlags = HideFlags.DontSave;
            return _rosterIconSprite;
        }
    }

    [HarmonyPatch(typeof(CarPickable), "HandleShowContextMenu")]
    internal static class PatchCarPickableContextMenu
    {
        static void Prefix(Car car)
        {
            LocomotiveEntryPoints.PendingContextMenuCar = car;
        }

        static Exception Finalizer(Exception __exception)
        {
            LocomotiveEntryPoints.PendingContextMenuCar = null;
            return __exception;
        }
    }

    [HarmonyPatch(typeof(PopupMenu), nameof(PopupMenu.PresentAt), [typeof(Canvas), typeof(Vector2), typeof(Vector2), typeof(IReadOnlyList<MenuItem>), typeof(string), typeof(Action)])]
    internal static class PatchPopupMenuWaypointQueue
    {
        private const string ContextMenuOwner = "Context Menu";

        static void Prefix(ref IReadOnlyList<MenuItem> items, string owner)
        {
            if (owner != ContextMenuOwner || LocomotiveEntryPoints.PendingContextMenuCar is not BaseLocomotive locomotive)
                return;

            try
            {
                items = LocomotiveEntryPoints.AddContextMenuItem(items, locomotive);
            }
            catch (Exception e)
            {
                ModLocator.Loader?.LogError(e, "Failed to add Waypoint Queue item to locomotive context menu");
            }
        }
    }

    internal sealed class WqpRosterButton : MonoBehaviour
    {
        private const string TemplateAction = "ActionInspect";
        private const float FallbackGap = 4f;

        private static readonly FieldInfo EngineField = AccessTools.Field(typeof(EngineRosterRow), "_engine");
        private static bool _warned;

        private EngineRosterRow _row;

        internal static void Ensure(EngineRosterRow row)
        {
            if (row == null || row.GetComponent<WqpRosterButton>() != null)
                return;

            Button[] buttons = row.GetComponentsInChildren<Button>(true);
            Button template = FindButton(buttons, TemplateAction)
                ?? buttons.OrderBy(b => b.transform.position.x).FirstOrDefault();

            if (template == null)
            {
                if (!_warned)
                {
                    _warned = true;
                    ModLocator.Loader?.Log("WQP: Engine Roster row button template not found; skipping roster button");
                }
                return;
            }

            WqpRosterButton marker = row.gameObject.AddComponent<WqpRosterButton>();
            marker._row = row;

            Transform parent = template.transform.parent;
            GameObject clone = Instantiate(template.gameObject, parent);
            clone.name = "WaypointQueueButton";

            if (parent.GetComponent<LayoutGroup>() != null)
            {
                clone.transform.SetSiblingIndex(template.transform.GetSiblingIndex());
            }
            else
            {
                float templateX = template.transform.localPosition.x;
                List<float> gaps = buttons
                    .Where(other => other != template && other.transform.parent == parent)
                    .Select(other => Mathf.Abs(other.transform.localPosition.x - templateX))
                    .Where(gap => gap > 1f)
                    .ToList();
                float step = gaps.Count > 0 ? gaps.Min() : ((RectTransform)template.transform).rect.width + FallbackGap;
                clone.transform.localPosition = template.transform.localPosition - new Vector3(step, 0f, 0f);
            }

            Button button = clone.GetComponent<Button>();
            button.onClick = new Button.ButtonClickedEvent();
            button.onClick.AddListener(marker.OnClick);

            Image glyph = FindGlyphImage(clone);
            if (glyph != null)
            {
                glyph.sprite = LocomotiveEntryPoints.GetRosterIcon();
                glyph.color = Color.white;
                glyph.preserveAspect = true;
            }

            UITooltipProvider tooltip = clone.GetComponent<UITooltipProvider>();
            if (tooltip != null)
            {
                tooltip.TooltipInfo = new TooltipInfo("Waypoint Queue Plus", "Toggle this locomotive's waypoint queue");
            }
        }

        private void OnClick()
        {
            try
            {
                if (EngineField?.GetValue(_row) is BaseLocomotive locomotive && locomotive != null)
                {
                    LocomotiveEntryPoints.ToggleForLocomotive(locomotive);
                }
            }
            catch (Exception e)
            {
                ModLocator.Loader?.LogError(e, "Failed to open Waypoint Queue from Engine Roster");
            }
        }

        private static Button FindButton(Button[] buttons, string methodName)
        {
            foreach (Button button in buttons)
            {
                for (int i = 0; i < button.onClick.GetPersistentEventCount(); i++)
                {
                    if (button.onClick.GetPersistentMethodName(i) == methodName)
                        return button;
                }
            }
            return null;
        }

        private static Image FindGlyphImage(GameObject root)
        {
            Graphic frame = root.GetComponent<RailroaderButton>()?.Content;
            return root.GetComponentsInChildren<Image>(true)
                .Where(img => img.gameObject != root && img != frame)
                .OrderBy(img => img.rectTransform.rect.width * img.rectTransform.rect.height)
                .FirstOrDefault();
        }
    }

    [HarmonyPatch(typeof(EngineRosterRow), nameof(EngineRosterRow.Configure), [typeof(BaseLocomotive), typeof(bool), typeof(bool), typeof(EngineRosterPanel)])]
    internal static class PatchEngineRosterRowWaypointQueue
    {
        private static bool _loggedError;

        static void Postfix(EngineRosterRow __instance)
        {
            try
            {
                WqpRosterButton.Ensure(__instance);
            }
            catch (Exception e)
            {
                if (!_loggedError)
                {
                    _loggedError = true;
                    ModLocator.Loader?.LogError(e, "Failed to attach Waypoint Queue button to Engine Roster row");
                }
            }
        }
    }
}
