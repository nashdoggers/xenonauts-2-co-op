// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace X2Coop.UI
{
    /// <summary>
    /// IMGUI does not stop the game from seeing the same click or key. This puts an invisible UI
    /// surface under the open panel, so a click on Join cannot also press a menu button or pick
    /// something on the map, and tells the game that a text field is in use while the player
    /// types in the panel, so digits in an address do not change the game speed. The wheel scrolls
    /// the panel's lists only: in a battle it would also change the floor shown behind them.
    /// </summary>
    internal static class PanelInputGuard
    {
        private static readonly RectTransform[] Covers = new RectTransform[2]; // the F6 panel, the pack window

        internal static void Apply(Harmony patcher)
        {
            MethodInfo wheel = AccessTools.Method("Common.Input.InputSystem:GenerateMouseScrollReport");
            if (wheel == null) { Log.Warn("ui: wheel guard - method not found, the wheel also reaches the game"); }
            else
            {
                patcher.Patch(wheel, prefix: new HarmonyMethod(AccessTools.Method(typeof(PanelInputGuard), nameof(WheelPrefix))));
                Log.Info("ui: wheel guard applied");
            }
            var original = AccessTools.Method("Common.Input.InputSystem:IsFocusedOnUIInputField");
            if (original == null) { Log.Warn("ui: typing guard - method not found, keys also reach the game"); return; }
            patcher.Patch(original, postfix: new HarmonyMethod(AccessTools.Method(typeof(PanelInputGuard), nameof(TypingPostfix))));
            Log.Info("ui: typing guard applied");
        }

        private static bool WheelPrefix() { return !CoopPanel.UnderMouse && !Battle.BattlePackView.UnderMouse; }

        private static void TypingPostfix(ref bool __result)
        {
            if (CoopPanel.Typing) { __result = true; }
        }

        /// <summary>Covers this rectangle (screen pixels, from the top left); on = false takes the cover away.</summary>
        internal static void Cover(Transform owner, bool on, Rect r, int which = 0)
        {
            RectTransform cover = Covers[which];
            if (cover == null)
            {
                if (!on || owner == null) { return; }
                var root = new GameObject("X2CoopPanelCover", typeof(Canvas), typeof(GraphicRaycaster));
                root.transform.SetParent(owner, false); // goes with the runner
                var canvas = root.GetComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = short.MaxValue;
                var box = new GameObject("Box", typeof(Image));
                box.transform.SetParent(root.transform, false);
                box.GetComponent<Image>().color = Color.clear;
                cover = Covers[which] = (RectTransform)box.transform;
                cover.anchorMin = cover.anchorMax = cover.pivot = new Vector2(0f, 1f);
            }
            GameObject go = cover.parent.gameObject;
            if (go.activeSelf != on) { go.SetActive(on); }
            if (!on) { return; }
            cover.anchoredPosition = new Vector2(r.x, -r.y);
            cover.sizeDelta = new Vector2(r.width, r.height);
        }
    }
}
