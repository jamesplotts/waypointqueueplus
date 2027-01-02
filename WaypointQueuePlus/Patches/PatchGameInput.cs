using HarmonyLib;
using System;
using System.Collections.Generic;
using TMPro;
using UI;
using UI.Common;
using UI.Windows;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace WaypointQueue.Patches
{
    /// <summary>
    /// Railroader's StrategyCameraController and FlyCameraController check only
    /// GameInput.IsMouseOverGameWindow() (which tests WindowManager window rects) before
    /// applying scroll-wheel zoom. When a gear popup menu (DropdownMenu) or long dropdown
    /// list (TMP_Dropdown) extends outside its parent Window rect, scrolling the menu also
    /// zooms the game camera. Block game-window scroll hits whenever the pointer is over an
    /// open dropdown popup or ScrollRect.
    /// </summary>
    [HarmonyPatch(typeof(GameInput))]
    internal class PatchGameInput
    {
        private static readonly List<RaycastResult> RaycastHits = [];

        [HarmonyPostfix]
        [HarmonyPatch(nameof(GameInput.IsMouseOverGameWindow))]
        private static void IsMouseOverGameWindowPostfix(Window window, ref bool __result)
        {
            if (window != null || !__result)
                return;

            // Only run raycast check when mouse scroll wheel is actually moving
            if (Math.Abs(Input.mouseScrollDelta.y) <= 0.001f)
                return;

            try
            {
                EventSystem current = EventSystem.current;
                if (current == null || !current.IsPointerOverGameObject())
                    return;

                PointerEventData eventData = new(current) { position = Input.mousePosition };
                RaycastHits.Clear();
                current.RaycastAll(eventData, RaycastHits);

                foreach (RaycastResult hit in RaycastHits)
                {
                    GameObject go = hit.gameObject;
                    if (go == null || go.TryGetComponent<PopupBlocker>(out _))
                        continue;

                    if (go.GetComponentInParent<DropdownPickerBase>() != null
                        || go.GetComponentInParent<TMP_Dropdown>() != null
                        || go.GetComponentInParent<ScrollRect>() != null)
                    {
                        __result = false;
                        return;
                    }
                }
            }
            catch { }
        }
    }
}
