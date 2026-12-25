// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Common.Components;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Session;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.UI;

namespace X2Coop.Battle
{
    /// <summary>
    /// A small tag on every soldier the other player commands, over the figure and on the portrait: "FRIEND" on the
    /// host's screen, "HOST" on the guest's. Drawn on top of the game's screen; the battle itself knows nothing of it.
    /// </summary>
    internal static class BattleMarks
    {
        private const float LookEvery = 0.25f;

        private static readonly List<Entity> Theirs = new List<Entity>();
        private static readonly List<Renderer[]> Bodies = new List<Renderer[]>();
        private static readonly List<RectTransform> Portraits = new List<RectTransform>();
        private static readonly Vector3[] Corners = new Vector3[4];
        private static Camera _camera;
        private static float _next;
        private static string _word;
        private static GUIStyle _style;
        private static bool _failed;

        internal static int Count { get { return Theirs.Count; } }
        internal static int PortraitCount { get { return Portraits.Count; } }

        internal static void Draw()
        {
            if (_failed || UnityEngine.Event.current.type != EventType.Repaint) { return; }
            try
            {
                float now = Time.realtimeSinceStartup;
                if (now >= _next) { _next = now + LookEvery; Look(); }
                if (Theirs.Count == 0) { return; }
                Style();
                if (_camera != null) { foreach (Renderer[] b in Bodies) { OverHead(b); } }
                foreach (RectTransform r in Portraits) { OnPortrait(r); }
            }
            catch (Exception ex)
            {
                _failed = true; // a tag is not worth an error every frame
                Log.Exception("battle-marks", ex);
            }
        }

        private static void Look()
        {
            Theirs.Clear();
            Bodies.Clear();
            Portraits.Clear();
            World w = null;
            if (BattleMirror.Watching)
            {
                w = SaveReceiver.MirrorWorld;
                BattleSquadMsg s = BattleRequests.Squad;
                if (s == null) { return; }
                _word = "HOST";
                Theirs.AddRange(s.Soldiers.Where(x => !x.Yours).Select(x => BattleClicks.Local(w, x.Id)));
            }
            else if (BattleOrders.Bound)
            {
                w = BattleOrders.BattleWorld();
                _word = "FRIEND";
                Theirs.AddRange(BattleOrders.OfGuest());
            }
            Theirs.RemoveAll(e => e == null || !e.IsAlive());
            if (w == null || Theirs.Count == 0) { return; }
            var talk = w.GetSystem<Xenonauts.Common.UI.Systems.CharacterDialogueSystem>();
            if (talk != null && talk.IsHandlingDialogue) { Theirs.Clear(); return; } // a conversation darkens the battle, the tags would shine through
            var cameras = w.GetSystem<GroundCombatCameraSystem>();
            _camera = cameras == null ? null : cameras.ActiveUnityCamera;
            foreach (Entity e in Theirs)
            {
                GameObject body = e.HasGameObject() ? e.GameObject().value : null;
                if (body != null) { Bodies.Add(body.GetComponentsInChildren<Renderer>()); }
            }
            foreach (GCControlledActorController p in UnityEngine.Object.FindObjectsOfType<GCControlledActorController>())
            {
                if (p.isActiveAndEnabled && p.Target != null && Theirs.Contains(p.Target)) { Portraits.Add(p.transform as RectTransform); }
            }
            Portraits.RemoveAll(r => r == null);
        }

        private static void OverHead(Renderer[] body)
        {
            Renderer shown = body.FirstOrDefault(r => r != null && r.enabled && r.isVisible);
            if (shown == null) { return; } // on a floor that is not shown, or off the screen
            Bounds b = shown.bounds;
            Vector3 at = _camera.WorldToScreenPoint(new Vector3(b.center.x, b.max.y, b.center.z));
            if (at.z > 0f) { Tag(at.x, Screen.height - at.y, false); }
        }

        private static void OnPortrait(RectTransform r)
        {
            if (r == null || !r.gameObject.activeInHierarchy) { return; }
            Canvas canvas = r.GetComponentInParent<Canvas>();
            Camera by = canvas == null || canvas.rootCanvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.rootCanvas.worldCamera;
            r.GetWorldCorners(Corners);
            Vector2 low = RectTransformUtility.WorldToScreenPoint(by, Corners[0]), high = RectTransformUtility.WorldToScreenPoint(by, Corners[2]);
            Tag((low.x + high.x) * 0.5f, Screen.height - high.y, true);
        }

        /// <summary>Its lower edge at the point, or, on a portrait, its upper edge.</summary>
        private static void Tag(float x, float y, bool below)
        {
            float scale = Mathf.Max(1f, Screen.height / 1080f);
            var text = new GUIContent(_word);
            Vector2 size = _style.CalcSize(text) * scale;
            var box = new Rect(x - size.x * 0.5f, below ? y : y - size.y, size.x, size.y);
            Matrix4x4 old = GUI.matrix;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f)) * old;
            _style.Draw(new Rect(box.x / scale, box.y / scale, box.width / scale, box.height / scale), text, false, false, false, false);
            GUI.matrix = old;
        }

        private static void Style()
        {
            if (_style != null && _style.normal.background != null) { return; }
            var back = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
            back.SetPixel(0, 0, new Color(0.05f, 0.35f, 0.65f, 0.9f));
            back.Apply();
            _style = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, wordWrap = false, padding = new RectOffset(6, 6, 1, 1),
            };
            _style.normal.background = back;
            _style.normal.textColor = Color.white;
        }
    }
}
