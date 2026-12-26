#if X2COOP_PROBES
// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Reflection;
using UnityEngine;

namespace X2Coop.UI
{
    /// <summary>
    /// Test hooks for the panel, probe builds only.
    ///   -x2coop.panelDo=a|b|c     presses these one after the other, every panelStepMs (3000), once the
    ///                             main menu or the map is up: host, join, again, reload, stop, details,
    ///                             fold (opens every section), type:TEXT (fills the address field), wait,
    ///                             sections (adds a long one and one that throws), click (what a click
    ///                             in the middle of the window would hit), focus (puts the keyboard on the
    ///                             address field), typing (does the game think a field is in use?)
    ///   -x2coop.panelDraw=1       runs the real drawing code after each change of state, for three
    ///                             screen sizes. A hidden game gets no OnGUI calls, so this makes the
    ///                             same Layout and Repaint passes by hand and logs what was measured.
    /// </summary>
    public static partial class CoopPanel
    {
        private static string[] _steps;
        private static int _step;
        private static float _nextStep;
        private static string _drawn;

        private static void ProbeTick()
        {
            try
            {
                if (_steps == null)
                {
                    string s = DebugSettings.Get("panelDo");
                    _steps = string.IsNullOrEmpty(s) ? new string[0] : s.Split('|');
                }
                if (_step < _steps.Length && Time.realtimeSinceStartup >= _nextStep && ProbeSettled())
                {
                    _nextStep = Time.realtimeSinceStartup + DebugSettings.GetInt("panelStepMs", 3000) / 1000f;
                    ProbeStep(_steps[_step++]);
                }
                if (DebugSettings.GetInt("panelDraw", 0) != 0) { ProbeDraw(); }
            }
            catch (Exception ex) { Log.Exception("ui probe", ex); }
        }

        private static bool ProbeSettled()
        {
            var main = Xenonauts.XenonautsMain.Instance;
            var sm = main != null ? main.ScreenManager : null;
            return sm != null && !sm.IsTransitioning
                && (sm.CurrentScreen == Xenonauts.GameScreens.MainMenu || sm.CurrentScreen == Xenonauts.GameScreens.Strategy);
        }

        private static void ProbeStep(string step)
        {
            bool type = step.StartsWith("type:", StringComparison.Ordinal);
            Log.Info("ui probe: " + (type ? "type " + (step.Length - 5) + " characters" : step));
            if (type) { _ipText = step.Substring(5); }
            else if (step == "host") { OnHostClicked(); }
            else if (step == "join") { OnJoinClicked(); }
            else if (step == "again") { OnAskAgainClicked(); }
            else if (step == "reload") { OnReloadClicked(); }
            else if (step == "stop") { OnStopClicked(); }
            else if (step == "details") { _details = !_details; }
            else if (step == "fold") { Sections.ForEach(s => s.Open = true); }
            else if (step == "sections")
            {
                AddSection("Long test", null, () => { for (int i = 0; i < 40; i++) { GUILayout.Label("line " + i); } });
                AddSection("Broken test", null, () => { GUILayout.BeginHorizontal(); throw new InvalidOperationException("test"); });
            }
            else if (step == "focus") { _focusNext = true; }
            else if (step == "typing")
            {
                object game = HarmonyLib.AccessTools.Method("Common.Input.InputSystem:IsFocusedOnUIInputField").Invoke(null, null);
                Log.Info("ui probe: typing " + Typing + ", the game ignores keys " + game);
            }
            else if (step == "click")
            {
                var es = UnityEngine.EventSystems.EventSystem.current;
                var hits = new System.Collections.Generic.List<UnityEngine.EventSystems.RaycastResult>();
                Vector2 at = new Vector2(_winRect.center.x * _scale, Screen.height - _winRect.center.y * _scale);
                if (es != null) { es.RaycastAll(new UnityEngine.EventSystems.PointerEventData(es) { position = at }, hits); }
                Log.Info("ui probe: click at " + at + " of " + Screen.width + "x" + Screen.height + " hits " + hits.Count
                    + (hits.Count > 0 ? ", first " + hits[0].gameObject.name + " in " + hits[0].gameObject.transform.root.name : string.Empty)
                    + ", event system " + (es != null) + ", panel open " + _visible);
            }
            if (State.Note != null) { Log.Info("ui probe: note \"" + State.Note + "\""); }
        }

        private static void ProbeDraw()
        {
            string key = _view.Phase + "|" + State.Note + "|" + _details + "|" + (_view.Progress >= 0f)
                + "|" + Sections.Count + "|" + Sections.Exists(s => s.Open) + "|" + _focusNext + _dropFocus;
            if (key == _drawn) { return; }
            _drawn = key;
            foreach (int height in new[] { 1080, 1440, 2160 })
            {
                float scale = height / 1080f;
                for (int pass = 0; pass < 3; pass++) // heights settle one pass after they are measured
                {
                    ProbePass(EventType.Layout, height, scale);
                    ProbePass(EventType.Repaint, height, scale);
                }
                Log.Info("ui probe: drew " + _view.Phase + " for " + height + "p, window " + (int)(Width * scale)
                    + "x" + (int)((_contentHeight + 34f) * scale) + " px, body " + (int)_bodyHeight + ", label text "
                    + _skin.label.fontSize * scale + " px, title " + (int)_titleStyle.CalcHeight(new GUIContent(_view.Title), Width - 20f) + " high");
            }
        }

        private static object _guiState;
        private static bool _focusNext;

        private static void ProbePass(EventType type, int height, float scale)
        {
            InPass(type, () =>
            {
                bool shown = _visible;
                _visible = false; // the strip and banner; the window needs Unity's own window pass
                try { DrawAt(height * 16f / 9f / scale, height / scale, scale); }
                finally { _visible = shown; }
                DrawByHand(height / scale);
                if (_focusNext && type == EventType.Repaint) { _focusNext = false; GUI.FocusControl(IpControlName); _drawn = null; }
            });
        }

        /// <summary>The F6 window where it opens, on a screen this high.</summary>
        private static void DrawByHand(float screen)
        {
            GUISkin game = GUI.skin;
            GUI.skin = _skin;
            _screenHeight = screen;
            GUILayout.BeginArea(new Rect(8, 130, Width, Mathf.Max(200f, _contentHeight + 34f)), GUIContent.none, _skin.window);
            DrawBody();
            GUILayout.EndArea();
            GUI.skin = game;
        }

        // ---- for PanelFixProbe ----

        internal static string HelpNow { get { return _view.Help; } }

        /// <summary>A layout and a repaint pass, this many times: heights settle one pass after they are measured.</summary>
        internal static void ProbeByHand(Action draw, int times)
        {
            for (int i = 0; i < times; i++) { InPass(EventType.Layout, draw); InPass(EventType.Repaint, draw); }
        }

        /// <summary>Opens the window with the mouse on it or beside it, or puts it back where it was.</summary>
        internal static void ProbeWindow(bool open, bool atMouse)
        {
            Vector2 m = MouseInPanelUnits();
            _visible = open;
            _winRect = !open ? new Rect(8, 130, Width, 200) : new Rect(atMouse ? m.x - 20f : m.x + 300f, m.y - 20f, Width, 200);
        }

        /// <summary>The pause line, the hint and the notice on a screen this wide, with the window open where it opens or closed.</summary>
        internal static void ProbeMessages(float screen, bool window)
        {
            bool shown = _visible;
            Rect at = _winRect;
            _visible = window;
            _winRect = ProbeWindowAt;
            GuestHintView hint = _runner.GetComponent<GuestHintView>();
            try
            {
                ProbeByHand(() =>
                {
                    EnsureStyles();
                    Orders.TimeLink.DrawOverlay(screen, _bannerStyle);
                    if (hint != null && Event.current.type == EventType.Repaint) { hint.DrawAt(screen); }
                    string notice = Mirror.GuestExit.Text;
                    if (notice != null) { Mirror.GuestExit.DrawAt(notice, screen); }
                }, 2);
            }
            finally { _visible = shown; _winRect = at; }
        }

        internal static readonly Rect ProbeWindowAt = new Rect(8, 130, Width, 500);

        /// <summary>Where the window ends on a screen this high with every section and Details open.</summary>
        internal static float ProbeBottom(float screen)
        {
            bool[] open = Sections.ConvertAll(s => s.Open).ToArray();
            bool details = _details;
            float height = _screenHeight;
            Rect at = _winRect;
            Sections.ForEach(s => s.Open = true);
            _details = true;
            _winRect = ProbeWindowAt;
            try { ProbeByHand(() => { EnsureStyles(); DrawByHand(screen); }, 8); }
            finally
            {
                for (int i = 0; i < open.Length; i++) { Sections[i].Open = open[i]; }
                _details = details;
                _screenHeight = height;
                _winRect = at;
            }
            return ProbeWindowAt.y + _contentHeight + 34f;
        }

        internal static string ProbeSections { get { return string.Join(", ", Sections.FindAll(s => s.Shown).ConvertAll(s => s.Title).ToArray()); } }

        private static void InPass(EventType type, Action draw)
        {
            // What Unity does natively around OnGUI: a GUI state, then BeginGUI ... EndGUI.
            if (_guiState == null)
            {
                _guiState = Activator.CreateInstance(typeof(GUIUtility).Assembly.GetType("UnityEngine.ObjectGUIState"), true);
            }
            Call("BeginContainer", _guiState);
            Event old = Event.current;
            Event.current = new Event { type = type };
            try
            {
                Call("BeginGUI", 0, 726301, 1);
                try { draw(); }
                finally { Call("EndGUI", 1); }
            }
            finally
            {
                if (old != null) { Event.current = old; } // outside OnGUI there is none, and null is not accepted
                Call("Internal_EndContainer");
            }
        }

        private static void Call(string method, params object[] args)
        {
            const BindingFlags any = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            typeof(GUIUtility).GetMethod(method, any).Invoke(null, args);
        }
    }
}
#endif
