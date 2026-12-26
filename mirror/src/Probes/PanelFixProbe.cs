#if X2COOP_PROBES
// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Artitas;
using Common.FSM.Events;
using Common.Input;
using Common.Input.DataStructures;
using Common.Scripts;
using Common.Systems;
using Common.UI.DataStructures;
using Common.UI.Elements;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using X2Coop.Mirror;
using X2Coop.Orders;
using X2Coop.Session;
using X2Coop.Social;
using X2Coop.UI;
using Xenonauts;
using Xenonauts.Common.UI.Systems;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.UI;
using States = Xenonauts.Strategy.Systems.StrategyUIStates;
using Triggers = Xenonauts.Strategy.Systems.StrategyUITriggers;
using Words = global::Strategy.UI.Elements.GenericModalElement.Parameters;

namespace X2Coop.Probes
{
    /// <summary>
    /// Two hidden games try the fixes to what the player reads and presses in the co-op panel. Probe builds only.
    /// -x2coop.panelfix=1 on both sides. A hidden game draws nothing, has no mouse and no keys: the drawing code
    /// is run by hand in the passes Unity would make (CoopPanel.ProbeByHand), and a press of Enter or a turn of
    /// the wheel is put in where the game reads it, so everything behind that is the real thing.
    ///
    /// Every check writes "panelfix-NAME: ok ..." or "panelfix-NAME: WRONG expected ... got ...", the last line of
    /// a side is "panelfix: end ok=N wrong=N". Everything right is ok=16 on the host and ok=15 on the guest: a part
    /// that cannot be played is a WRONG too, and the parts that do not need it go on.
    ///
    /// A fresh campaign opens with a story, and while that talks the game holds every window back although the map
    /// is in front; then the welcome window, a picture and the first finished project come one after the other.
    /// Sweep closes them as a player would, on both sides, before anything that needs the map or the clock.
    ///
    /// What to take out of the mod to see a check fail:
    ///   wheel-f6, wheel-pack      PanelInputGuard.WheelPrefix: return true
    ///   enter-box, enter-name     SocialInput.Poll: the line that sets _enterTaken (only if the game's Update runs first)
    ///   enter-box-closes          PopupLink.OkButton: return an empty DialogBoxCallbacks
    ///   f6-720                    CoopPanel.DrawSections: the height Mathf.Clamp(_screenHeight - 420f, 160f, 560f)
    ///   pack-720                  PanelLayout.PackList: Math.Min(lines * 27f + 12f, 620f)
    ///   answer-fits               TimeLink.DrawOverlay: a width of 520
    ///   order-*                   TimeLink.OverlayHeight: return 0
    ///   beside-*                  CoopPanel.MessageRect: near = false
    ///   long-hint                 GuestHintView: wordWrap = false
    ///   gone-text                 CoopPanelState, MapGone: the second sentence of the help
    /// </summary>
    internal static class PanelFixProbe
    {
        private static readonly bool On = DebugSettings.GetInt("panelfix", 0) != 0;
        private static readonly bool IsHost = Environment.GetCommandLineArgs().Contains("-x2coop-host");

        // Written by the drawing code.
        internal static Rect TimeAt, HintAt, NoticeAt;
        internal static Vector2 TimeText;

        /// <summary>Enter goes down in this frame.</summary>
        internal static int EnterFrame = -1;

        private static readonly Stack<IEnumerator> Running = new Stack<IEnumerator>();
        private static Runtime.Runner _runner;
        private static float _wakeAt, _wheel;
        private static int _ok, _wrong, _tickFrame = -1, _sentFrame = -1, _wheels;
        private static bool _began, _met, _gameFirst, _finishing;
        private static string _dir;

        private static float Now { get { return Time.realtimeSinceStartup; } }

        internal static void Tick(Runtime.Runner runner)
        {
            if (!On || runner == null || runner.Transport == null) { return; }
            _tickFrame = Time.frameCount;
            if (Now < _wakeAt) { return; }
            _runner = runner;
            try
            {
                if (!_began)
                {
                    if (XenonautsMain.Instance == null || XenonautsMain.Instance.ScreenManager == null || Log.FilePath == null) { return; }
                    _began = true;
                    _dir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Log.FilePath), Path.Combine("..", "..")));
                    // Left over from a run with the same name. The guest is told nothing before the host is ready.
                    if (IsHost) { foreach (string f in Directory.GetFiles(_dir, "panelfix-*")) { File.Delete(f); } }
                    Log.Info("panelfix: begin " + (IsHost ? "host" : "guest") + ", screen " + Screen.width + "x" + Screen.height + ", mouse " + Input.mousePosition);
                    Running.Push(IsHost ? Host() : Guest());
                }
                if (Running.Count == 0) { return; }
                IEnumerator top = Running.Peek();
                if (!top.MoveNext()) { Running.Pop(); return; }
                if (top.Current is IEnumerator) { Running.Push((IEnumerator)top.Current); }
                else if (top.Current is float) { _wakeAt = Now + (float)top.Current; }
            }
            catch (Exception ex)
            {
                Log.Exception("panelfix", ex);
                Wrong("script", "no exception", ex.GetType().Name + " " + ex.Message);
                _met = false;
                if (Running.Count > 0) { Running.Pop(); } // only the part it came from: the next one may not need it
                if (Running.Count == 0 && !_finishing) { Running.Push(Finish()); }
            }
        }

        // ------------------------------------------------------------------ the log and the other side

        private static void Wrong(string name, string expected, string got)
        {
            _wrong++;
            Log.Warn("panelfix-" + name + ": WRONG expected " + expected + " got " + got);
        }

        private static void Check(string name, bool good, string expected, string got)
        {
            if (!good) { Wrong(name, expected, got); return; }
            _ok++;
            Log.Info("panelfix-" + name + ": ok " + expected + ", " + got);
        }

        /// <summary>Waits for something. _met says whether it came; only a miss is logged.</summary>
        private static IEnumerator Need(Func<bool> what, float seconds, string name, string expected)
        {
            float from = Now;
            while (!(_met = what()) && Now - from < seconds) { yield return 0.1f; }
            if (!_met) { Wrong(name, expected, "nothing in " + seconds + " s, " + State()); }
        }

        /// <summary>A piece without waits of its own, so that an exception in it does not end the rest.</summary>
        private static IEnumerator Part(Action what) { what(); yield break; }

        private static string State()
        {
            var sm = XenonautsMain.Instance.ScreenManager;
            return "screen=" + sm.CurrentScreen + (sm.IsTransitioning ? " moving" : "") + " ui=" + Ui + " waiting=" + Waiting + " panel=" + CoopPanel.Phase + " mode=" + MirrorState.Mode
                + " session=" + SessionClient.Status + " guest=" + SessionHost.HasGuest;
        }

        private static void Tell(string what)
        {
            File.WriteAllText(Path.Combine(_dir, "panelfix-" + what), "");
            Log.Info("panelfix: tell " + what);
        }

        private static bool Told(string what) { return File.Exists(Path.Combine(_dir, "panelfix-" + what)); }

        /// <summary>Waits for the other side and keeps the map free meanwhile. That it has given up is not what was waited for.</summary>
        private static IEnumerator Hear(string what, float seconds)
        {
            string over = "done-" + (IsHost ? "guest" : "host");
            float from = Now;
            while (!Told(what) && !Told(over) && Now - from < seconds) { Sweep(); yield return 0.2f; }
            _met = Told(what);
            if (!_met) { Wrong("hear-" + what, "the other side to get to " + what, (Told(over) ? "its end" : "nothing") + " after " + (int)(Now - from) + " s, " + State()); }
        }

        private static IEnumerator Finish()
        {
            _finishing = true;
            Log.Info("panelfix: end ok=" + _ok + " wrong=" + _wrong);
            Tell("done-" + (IsHost ? "host" : "guest"));
            if (!IsHost) { yield break; } // the host's end closes the run
            for (float from = Now; !Told("done-guest") && Now - from < 140f;) { Sweep(); yield return 0.5f; }
            yield return 1f;
            Log.Info("panelfix: closing the game");
            Application.Quit();
        }

        // ------------------------------------------------------------------ both sides

        private static World Map { get { return ScreenGuard.StrategyWorld; } }

        /// <summary>The screen on the map, or null. A map that still loads has none and throws when asked.</summary>
        private static States? Ui
        {
            get
            {
                try
                {
                    StrategyUISystem ui = Map != null ? Map.GetSystem<StrategyUISystem>() : null;
                    return ui != null && ui.StateMachine != null ? ui.StateMachine.State : (States?)null;
                }
                catch (Exception) { return null; }
            }
        }

        /// <summary>Windows the game still holds back, -1 without a map.</summary>
        private static int Waiting
        {
            get
            {
                StrategyUISystem ui = Map != null ? Map.GetSystem<StrategyUISystem>() : null;
                var frames = ui != null ? GuestScreens.Frames(ui) : null;
                return frames != null ? frames.Sum(f => f.Count) : -1;
            }
        }

        private static float _hideAt, _stoodSince;
        private static bool _sweepFailed;

        /// <summary>
        /// Does the next thing a player would do to get back to the free map: ends the story that talks, closes the window
        /// that is open, on the host lets the clock go on. True when nothing is left to do.
        /// </summary>
        private static bool Sweep()
        {
            try
            {
                if (!ScreenGuard.IsOnStrategy || SafetyProbe.Geo() == default(DateTime) || Ui == null || (IsHost && MirrorState.HostJoinFreeze)) { return false; }
                if (IsHost && EndTalk()) { return false; }
                if (Ui != States.GeoscapeMain)
                {
                    if (Now < _hideAt) { return false; }
                    _hideAt = Now + 0.7f;
                    Log.Info("panelfix: close " + Ui + ", waiting=" + Waiting);
                    Map.QueueTrigger(Triggers.Hide);
                    return false;
                }
                if (Waiting != 0) { return false; }
                // The story stopped the clock and did not get to start it again. A pause of the players or of the check
                // of the two maps (hashOnReadyMs) is meant.
                if (!IsHost || Pause != null || !MapClock.Paused(MapClock.Of(Map))
                    || Traverse.Create(typeof(Replication.WorldHash)).Field("_hashPauseIssued").GetValue<bool>()) { _stoodSince = 0f; return true; }
                if (_stoodSince == 0f) { _stoodSince = Now; }
                if (Now - _stoodSince < 1f) { return false; }
                _stoodSince = 0f;
                Log.Info("panelfix: let the clock go on");
                Map.HandleEvent(TimeControlCommand.Resume(true));
                return false;
            }
            catch (Exception ex)
            {
                if (!_sweepFailed) { _sweepFailed = true; Log.Exception("panelfix sweep", ex); }
                return false;
            }
        }

        /// <summary>
        /// Ends a story that talks, and the window it talks in. The story's own last line closes that window; Talking cuts the
        /// story off before it, and the window would stay for the rest of the campaign. It lies over the map without changing its
        /// state and takes every key before a box of the map gets one. True while there was something to do.
        /// </summary>
        private static bool EndTalk()
        {
            if ((bool)Call(typeof(GroundTripProbe), "Talking", Map)) { return true; }
            if (!Map.GetSystem<CharacterDialogueSystem>().IsHandlingDialogue) { return false; }
            // One that is still opening is waited for: the end of its opening would show it again after it was closed.
            if (StoryWindows.Any(e => !e.IsVisible)) { return true; }
            Log.Info("panelfix: close the window of the story");
            Map.HandleEvent(new EndCharacterDialogueCommand());
            return true;
        }

        /// <summary>The window of a story that is open or opening. Only this one gets keys, whatever a closed one says about being visible.</summary>
        private static IEnumerable<CharacterDialogueElement> StoryWindows
        {
            get { return Map.GetSystem<CharacterDialogueSystem>().GetElements().OfType<CharacterDialogueElement>().Where(e => e.Active); }
        }

        /// <summary>What the game gives a key to before the windows of the map.</summary>
        private static string FirstToHear
        {
            get
            {
                if (XenonautsInputMappings.IsInBlockingMode()) { return "the tutorial"; }
                return StoryWindows.Any(e => e.IsVisible) ? "a story" : "nobody";
            }
        }

        /// <summary>Sweeps until the map has stayed free for a moment. _met says whether it did.</summary>
        private static IEnumerator Clear(string name, float seconds)
        {
            _met = false;
            for (float from = Now, free = Now; Now - from < seconds; )
            {
                if (!Sweep()) { free = Now; }
                else if (Now - free >= 1.5f) { _met = true; yield break; }
                yield return 0.1f;
            }
            Wrong(name, "the " + (IsHost ? "host" : "guest") + " on the free world map", "nothing in " + seconds + " s, " + State());
        }

        private static object Call(Type type, string method, params object[] args) { return AccessTools.Method(type, method).Invoke(null, args); }

        private static string Pause { get { return (string)Call(typeof(TimeLink), "PauseText"); } }

        private static string Show(Rect r) { return (int)r.x + ".." + (int)r.xMax + " x " + (int)r.y + ".." + (int)r.yMax; }

        /// <summary>The F6 window with everything open, on the smallest screen and on the one it is laid out for.</summary>
        private static void Window()
        {
            foreach (float high in new[] { 720f, 1080f })
            {
                float end = CoopPanel.ProbeBottom(high);
                // Title, help, buttons and Details alone are more than 100 high: less was never measured.
                Check("f6-" + high, end <= high && end > CoopPanel.ProbeWindowAt.y + 134f, "the F6 window to end on a screen " + high + " high",
                    "it ends at " + (int)end + " with " + CoopPanel.ProbeSections);
            }
        }

        // ------------------------------------------------------------------ the host

        private static IEnumerator Host()
        {
            yield return Need(() => SessionHost.HasGuest && !MirrorState.HostJoinFreeze && SocialLink.Peer >= 0 && ScreenGuard.IsOnStrategy, 150f, "guest", "the guest with its map");
            if (!_met) { yield return Finish(); yield break; }
            yield return 2f;
            yield return Part(Base);
            yield return 1f;
            yield return Part(Hooks);
            yield return Part(Wheel);
            yield return Clear("map", 40f);
            yield return Part(Slow);
            yield return EnterOnABox();
            yield return Clear("map-after-box", 30f);
            yield return EnterOnAName();
            yield return Clear("map-after-name", 30f);
            yield return Part(Window);
            yield return Part(Pack);
            yield return Part(Answer);
            yield return Part(Slow);
            Tell("host-ready");

            yield return Hear("guest-paused", 90f);
            yield return Part(() => Call(typeof(TimeLink), "HostPause", true));
            Tell("host-paused");
            yield return Hear("guest-drew", 60f);
            yield return Part(() =>
            {
                string before = Pause;
                Call(typeof(TimeLink), "HostPause", false);
                Check("host-goes-on", before != null && Pause == null, "no pause line once the host goes on", "\"" + before + "\", then \"" + Pause + "\"");
            });
            yield return Finish();
        }

        private static void Base()
        {
            if (UfoProbe.Bases(Map).Any()) { return; }
            var sys = Map.GetSystem<GeoBaseSystem>();
            Entity city = UfoProbe.Cities(Map).First(c => !sys.CanBuildGeoBaseHere(c.Position().value, true).Failed);
            Log.Info("panelfix: base " + UfoProbe.Show(sys.BuildGeoBase("Test Base", city.Position().value)));
        }

        /// <summary>Fewer events of the campaign in between.</summary>
        private static void Slow() { Map.HandleEvent(TimeControlCommand.SetSpeedTo(0)); }

        private static void Pack()
        {
            foreach (float high in new[] { 720f, 1080f })
            {
                float end = Battle.BattlePackView.ProbeEnd(40, high, draw => CoopPanel.ProbeByHand(draw, 3));
                // 40 things fill it. An end far above the edge would be a list that was not drawn.
                Check("pack-" + high, end <= high && end > high * 0.8f, "a full pack window to end on a screen " + high + " high", "it ends at " + (int)end);
            }
        }

        private static void Answer()
        {
            Call(typeof(TimeLink), "Say", "The guest paused just before your click. Click again to go on.");
            CoopPanel.ProbeMessages(1280f, false);
            Check("answer-fits", TimeText.x > 100f && TimeAt.width >= TimeText.x, "room for the whole line", "text " + (int)TimeText.x + " wide in " + (int)TimeAt.width);
        }

        // ---- the wheel and Enter, put in where the game reads them

        private static void Hooks()
        {
            var h = new Harmony("x2coop.panelfix");
            // The getter and the report first: patching the reader last builds it anew, with calls to both of them.
            h.Patch(AccessTools.PropertyGetter(typeof(Input), "mouseScrollDelta"), postfix: Mine(nameof(DeltaPostfix)));
            h.Patch(typeof(MouseScrollReport).GetConstructors()[0], postfix: Mine(nameof(ReportPostfix)));
            h.Patch(AccessTools.Method(typeof(InputSystem), "GenerateMouseScrollReport"), postfix: Mine(nameof(ReadPostfix)));
            h.Patch(AccessTools.Method(typeof(InputSystem), "GenerateKeyCodeEvents"), postfix: Mine(nameof(KeysPostfix)));
        }

        private static HarmonyMethod Mine(string name) { return new HarmonyMethod(AccessTools.Method(typeof(PanelFixProbe), name)); }

        private static void DeltaPostfix(ref Vector2 __result) { if (_wheel != 0f) { __result = new Vector2(0f, _wheel); } }
        private static void ReportPostfix() { _wheels++; }
        private static void ReadPostfix() { }

        /// <summary>Enter reaches the game's own key code in the frame in which the mod sees it too, whichever runs first.</summary>
        private static void KeysPostfix(InputSystem __instance, Modifiers __0)
        {
            if (EnterFrame != Time.frameCount || _sentFrame == EnterFrame) { return; }
            _sentFrame = EnterFrame;
            _gameFirst = _tickFrame != Time.frameCount;
            // Unity's event system runs before both and has taken the keyboard from a text box by now.
            var events = EventSystem.current;
            if (events != null) { events.SetSelectedGameObject(null); }
            AccessTools.Method(typeof(InputSystem), "GenerateKeyCodeEvent").Invoke(__instance, new object[] { KeyCode.Return, (KeyState)2, __0 });
        }

        /// <summary>One notch of the wheel. How many reports the game makes of it.</summary>
        private static int Notch()
        {
            int before = _wheels;
            _wheel = 1f;
            try { AccessTools.Method(typeof(InputSystem), "GenerateMouseScrollReport").Invoke(Map.GetSystem<InputSystem>(), new object[] { Modifiers.None }); }
            finally { _wheel = 0f; }
            return _wheels - before;
        }

        private static void Wheel()
        {
            CoopPanel.ProbeWindow(false, false);
            Check("wheel-free", Notch() == 1, "the game hears the wheel with no window open", "under the mouse " + CoopPanel.UnderMouse);
            CoopPanel.ProbeWindow(true, false);
            Check("wheel-beside", Notch() == 1, "the game hears the wheel beside the F6 window", "under the mouse " + CoopPanel.UnderMouse);
            CoopPanel.ProbeWindow(true, true);
            bool on = CoopPanel.UnderMouse;
            Check("wheel-f6", Notch() == 0 && on, "the game not to hear the wheel over the F6 window", "under the mouse " + on);
            CoopPanel.ProbeWindow(false, false);

            Traverse pack = Traverse.Create(typeof(Battle.BattlePackView));
            Rect was = pack.Field("_rect").GetValue<Rect>();
            Vector3 m = Input.mousePosition;
            pack.Field("_rect").SetValue(new Rect(m.x - 20f, Screen.height - m.y - 20f, 640f, 300f));
            pack.Field("_open").SetValue(true);
            on = Battle.BattlePackView.UnderMouse;
            int heard = Notch();
            pack.Field("_open").SetValue(false);
            pack.Field("_rect").SetValue(was);
            Check("wheel-pack", heard == 0 && on, "the game not to hear the wheel over the pack window", "under the mouse " + on);
        }

        private static IEnumerator EnterOnABox()
        {
            Map.QueueTrigger(Triggers.ShowModal, (IUIParameters)Words.Custom("Test", "A message of the test.", default(bool),
                (DialogBoxCallbacks)Call(typeof(PopupLink), "OkButton"), default(Artitas.Utils.Optional<global::Common.Commands.DialogTimeoutData>)),
                States.Generic, StrategyUISystem.ShowModalParameters.Default(0));
            // The campaign goes on, so a window of its own may come first.
            for (float from = Now; Ui != States.Generic && Now - from < 10f;) { Sweep(); yield return 0.1f; }
            yield return Enter("enter-box", () => Ui == States.Generic);
        }

        private static IEnumerator EnterOnAName()
        {
            Map.QueueTrigger(Triggers.MoveTo, (IUIParameters)null, States.MainBase);
            yield return Need(() => Ui == States.MainBase, 10f, "base", "the base screen");
            yield return 1.5f;
            // The button beside the name, pressed as the mouse does: it answers only while it can be clicked.
            global::Common.UI.Unity.GHIButton button = null;
            yield return Need(() =>
            {
                var screen = Resources.FindObjectsOfTypeAll<MainBaseElement>().FirstOrDefault(x => x.isActiveAndEnabled);
                button = screen != null ? screen.renameButton : null;
                return button != null && button.IsActive() && button.IsInteractable();
            }, 5f, "enter-name-button", "the button beside the name of the base");
            if (_met)
            {
                button.OnPointerClick(new PointerEventData(EventSystem.current));
                yield return Enter("enter-name", () => Map.GetSystem<DialogSystem>().Active);
            }
            Map.QueueTrigger(Triggers.MoveTo, (IUIParameters)null, States.GeoscapeMain);
            yield return 1f;
        }

        /// <summary>Enter closes what is open and leaves the chat shut; the next Enter opens it.</summary>
        private static IEnumerator Enter(string name, Func<bool> open)
        {
            yield return Need(open, 10f, name + "-opens", "it to open");
            if (!_met) { yield break; }
            yield return 0.7f;
            // The campaign goes on, so a story may have begun meanwhile. A key would be its, for the game's own boxes too.
            for (float from = Now; (EndTalk() || FirstToHear != "nobody") && Now - from < 8f;) { yield return 0.1f; }
            string first = FirstToHear;
            bool typing = (bool)Call(typeof(InputSystem), "IsFocusedOnUIInputField");
            EnterFrame = Time.frameCount + 1;
            yield return null;
            yield return null;
            bool sent = _sentFrame == EnterFrame;
            Check(name, sent && !SocialInput.Guard.Open, "the game to get the key and the chat to stay shut", "key sent=" + sent + ", chat open=" + SocialInput.Guard.Open
                + ", the game's update first=" + _gameFirst + ", a text box had the keyboard=" + typing);
            SocialInput.Guard.Stop();
            for (float from = Now; open() && Now - from < 3f;) { yield return 0.1f; } // it fades out
            yield return 0.3f;
            Check(name + "-closes", !open(), "Enter to close it", State() + ", heard before it by " + first);
            EnterFrame = Time.frameCount + 1;
            yield return null;
            yield return null;
            Check(name + "-again", SocialInput.Guard.Open, "the next Enter to open the chat", "open=" + SocialInput.Guard.Open);
            SocialInput.Guard.Stop();
            yield return 0.5f;
        }

        // ------------------------------------------------------------------ the guest

        private static IEnumerator Guest()
        {
            yield return Need(() => MirrorState.Active && CoopPanel.Phase == PanelPhase.Live, 150f, "live", "the guest's map live");
            if (!_met) { yield return Finish(); yield break; }
            yield return Hear("host-ready", 100f);
            yield return Clear("map", 30f);
            yield return OwnPause();
            Tell("guest-paused");
            yield return Hear("host-paused", 30f);
            yield return BothPauses();
            yield return Part(LongHint);
            yield return Part(Window);
            Tell("guest-drew");
            yield return 2f;
            yield return MenuAndBack();
            yield return Finish();
        }

        private static IEnumerator OwnPause()
        {
            // While a message is open on the host the clock is not the players' to stop, and one may open just before
            // the key arrives: then the player is told so and presses again.
            Traverse view = Traverse.Create(typeof(TimeLink)).Field("_view");
            for (float from = Now; Pause == null && Now - from < 45f;)
            {
                var clock = view.GetValue() as TimeStateMsg;
                if (clock == null || clock.Stopped) { yield return 0.2f; continue; }
                Call(typeof(TimeLink), "Press", 0, false); // Space
                for (float at = Now; Pause == null && Now - at < 2f;) { yield return 0.1f; }
            }
            Check("pause-line", Pause == "Paused by you. Space to go on.", "the guest's own pause", "\"" + Pause + "\", answer \"" + Call0("AnswerText") + "\"");
            yield return Pick();
            yield return 1.2f;
            Check("hint", GuestHintView.Line != null && GuestHintView.Line.StartsWith("Click a UFO", StringComparison.Ordinal), "what to click", "\"" + GuestHintView.Line + "\"");
            yield return Part(() => Order("order-two", 1280f, false, 2));
            SafetyProbe.Key(KeyCode.F5);
            Check("notice", GuestExit.Text == "This is the host's campaign. Saving and loading are off here.", "why F5 does nothing", "\"" + GuestExit.Text + "\"");
            Order("order-three", 1280f, false, 3);
        }

        /// <summary>What "Send to a place I click on the map" does. A window that opens meanwhile ends it, as it should.</summary>
        private static IEnumerator Pick()
        {
            GuestHintView.Ensure();
            if (MapPick.Active) { yield break; }
            yield return Clear("map-free", 20f);
            MapPick.Start((t, p) => { });
        }

        private static IEnumerator BothPauses()
        {
            yield return Need(() => Pause != null && Pause.StartsWith("Paused by both", StringComparison.Ordinal), 10f, "both", "both pauses");
            Check("both-line", Pause == "Paused by both players", "no key named that does nothing", "\"" + Pause + "\"");
            yield return Pick();
            Call(typeof(TimeLink), "Press", 1, true);
            yield return Need(() => Call0("AnswerText") != null, 5f, "answer", "the host's answer");
            Log.Info("panelfix: the answer is \"" + Call0("AnswerText") + "\"");
            SafetyProbe.Key(KeyCode.F5); // the notice from before may be over by now
            yield return Part(() => Order("order-all", 1280f, false, 3));
            yield return Part(() => Order("beside-1280", 1280f, true, 3));
            yield return Part(() => Order("order-1920", 1920f, true, 3));
        }

        private static void LongHint()
        {
            MapPick.Stop();
            GuestScreens.Tell("Not possible: You do not have enough hangar space at this base to do that. The aircraft has no crew assigned and cannot be "
                + "sent on a ground mission. Your next click was not sent.");
            HintAt = default(Rect);
            CoopPanel.ProbeMessages(1280f, false);
            Check("long-hint", HintAt.x >= 0f && HintAt.xMax <= 1280f && HintAt.height > 40f, "a long hint in two lines on the screen", Show(HintAt));
        }

        /// <summary>To the main menu without pressing Leave, and back.</summary>
        private static IEnumerator MenuAndBack()
        {
            Log.Info("panelfix: the guest quits to the main menu, accepted=" + XenonautsMain.Instance.ScreenManager.RequestMoveTo(GameScreens.MainMenu, null, true));
            yield return Need(() => CoopPanel.Phase == PanelPhase.MapGone && XenonautsMain.Instance.ScreenManager.CurrentScreen == GameScreens.MainMenu
                && !XenonautsMain.Instance.ScreenManager.IsTransitioning, 40f, "gone", "the panel to say that the map is gone");
            string help = CoopPanel.HelpNow ?? "";
            Check("gone-text", help.Contains("Press Reload map") && help.Contains("brought back when one starts") && help.Contains("Press Leave"),
                "both ways back and the way out", "\"" + help + "\"");
            GuestExit.NoteBlocked(); // what the menu's Load and Continue end in
            Check("menu-notice", (GuestExit.Text ?? "").Contains("Press F6, then Leave"), "how to get out of the session", "\"" + GuestExit.Text + "\"");
            Call(typeof(CoopPanel), "OnReloadClicked");
            // The map is live again only after it was gone: a guest that never left would pass at once.
            yield return Need(() => !MirrorState.Active, 5f, "left", "no map before the new one comes");
            if (!_met) { yield break; }
            yield return Need(() => MirrorState.Active && CoopPanel.Phase == PanelPhase.Live, 90f, "back", "the map again after Reload map");
            if (_met) { Check("back", true, "Reload map to bring the map back", State()); }
        }

        private static string Call0(string property) { return (string)AccessTools.Property(typeof(TimeLink), property).GetValue(null, null); }

        /// <summary>Draws the messages and looks whether each one starts below the one above it, on the screen and off the open window.</summary>
        private static void Order(string name, float screen, bool window, int messages)
        {
            TimeAt = HintAt = NoticeAt = default(Rect);
            CoopPanel.ProbeMessages(screen, window);
            var all = new List<Rect> { TimeAt, HintAt };
            if (messages > 2) { all.Add(NoticeAt); }
            bool good = TimeAt.width >= TimeText.x;
            for (int i = 0; i < all.Count; i++)
            {
                Rect r = all[i], w = CoopPanel.ProbeWindowAt;
                good &= r.width > 0f && r.x >= 0f && r.xMax <= screen && (i == 0 || r.y >= all[i - 1].yMax);
                if (window) { good &= r.x >= w.xMax || r.xMax <= w.x || r.y >= w.yMax; }
            }
            Check(name, good, messages + " messages below each other" + (window ? " and beside the F6 window" : ""),
                "pause " + Show(TimeAt) + ", hint " + Show(HintAt) + (messages > 2 ? ", notice " + Show(NoticeAt) : "") + " of " + screen);
        }
    }
}
#endif
