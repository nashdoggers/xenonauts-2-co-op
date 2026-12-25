// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Reflection;
using Artitas;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using X2Coop.Mirror;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.UI;
using Xenonauts.Strategy.UI.Elements;

namespace X2Coop.Orders
{
    /// <summary>
    /// The guest points at a target or a place on the world map. The game's own way to do that crashed on a
    /// guest (UIPickGate), so this only watches the mouse and changes no state of the game. A line on screen
    /// says that a click counts; a right click, Esc or another screen ends it.
    /// </summary>
    internal static class MapPick
    {
        private const string Ask = "Click a UFO, a site or a place on the map. Right click cancels.";

        private static readonly MethodInfo Report = AccessTools.Method(typeof(GeoscapePickingSystem), "GeneratePickingReport", new[] { typeof(Vector2) });
        private static readonly MapClick Click = new MapClick();
        private static readonly List<RaycastResult> Under = new List<RaycastResult>();
        private static Action<Entity, Vector2> _done;
        private static float _since;
        private static int _endFrame = -1;

        internal static bool Active { get { return _done != null; } }

        /// <summary>What a click means now, for the hint line.</summary>
        internal static string Line { get { return _done != null ? Ask : null; } }

        /// <summary>The click on an icon is the answer and must not open the icon's window too, whichever of the two hears of it first.</summary>
        internal static bool TakesClick { get { return _done != null || _endFrame == Time.frameCount; } }

        /// <summary>done gets the target, or null and the place.</summary>
        internal static void Start(Action<Entity, Vector2> done)
        {
            _done = done;
            _since = Time.realtimeSinceStartup;
            Click.Forget();
        }

        internal static void Stop() { _done = null; }

        /// <summary>Guest, every frame.</summary>
        internal static void Tick(float now)
        {
            if (_done == null) { return; }
            try
            {
                World w = Session.SaveReceiver.MirrorWorld;
                bool map = MirrorState.Active && w != null && GuestScreens.Current(w.GetSystem<StrategyUISystem>()) == StrategyUIStates.GeoscapeMain;
                // The window whose button asked is still closing at first.
                if (Input.GetKeyDown(KeyCode.Escape) || Input.GetMouseButtonDown(1) || (!map && now - _since > 1f)) { Stop(); return; }
                Vector2 at = Input.mousePosition;
                if (Input.GetMouseButtonDown(0)) { Click.Down(at.x, at.y, !map || !OverMap(at)); }
                if (!Input.GetMouseButtonUp(0) || !Click.Up(at.x, at.y, !map || !OverMap(at))) { return; }
                GeoscapePickingReport seen = Look(at);
                if (seen == null) { Stop(); return; }
                List<Entity> targets = seen.Hits.FindAll(e => AircraftGuest.TargetKey(e) != 0);
                if (targets.Count > 1) { GuestScreens.Tell("Several targets here. Zoom in, or choose one in F6."); return; }
                Entity target = targets.Count == 1 ? targets[0] : null;
                if (target == null && seen.Hits.Count > 0) { GuestScreens.Tell("Aircraft cannot be sent there"); return; }
                Action<Entity, Vector2> done = _done;
                Stop();
                _endFrame = Time.frameCount;
                done(target, seen.WorldPosition);
            }
            catch (Exception ex) { Stop(); Log.Exception("aircraft map click", ex); }
        }

        /// <summary>The game's own answer to what lies under a point of the screen, or null.</summary>
        internal static GeoscapePickingReport Look(Vector2 screen)
        {
            World w = Session.ScreenGuard.StrategyWorld;
            GeoscapePickingSystem picking = w != null ? w.GetSystem<GeoscapePickingSystem>() : null;
            var seen = picking != null && Report != null ? Report.Invoke(picking, new object[] { screen }) as GeoscapePickingReport : null;
            return seen != null && seen.Success ? seen : null;
        }

        /// <summary>
        /// Nothing of the game or of ours lies over the map here. Regions and sea take clicks themselves
        /// (GeoscapeElement.SetupGeoscapeView), so the game's "pointer over an object" is true all over the map.
        /// </summary>
        private static bool OverMap(Vector2 screen)
        {
            if (UI.CoopPanel.UnderMouse || GUIUtility.hotControl != 0 || Social.SocialInput.Blocking) { return false; }
            EventSystem events = EventSystem.current;
            if (events == null) { return true; }
            Under.Clear();
            events.RaycastAll(new PointerEventData(events) { position = screen }, Under);
            GameObject top = Under.Count > 0 ? Under[0].gameObject : null;
            return top == null || top.GetComponentInParent<GeoscapeBackgroundElement>() != null
                || top.GetComponentInParent<ActivityIconController>() != null || top.GetComponentInParent<RegionInfo>() != null;
        }
    }
}
