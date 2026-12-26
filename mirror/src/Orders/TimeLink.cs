using System;
using System.Reflection;
using Artitas;
using HarmonyLib;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Runtime;
using X2Coop.Session;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.UI;

namespace X2Coop.Orders
{
    /// <summary>
    /// Shared pause and time speed on the world map. The guest's speed buttons, speed keys and
    /// Space become requests. The host checks them and drives the game's own TimeControlCommand,
    /// and the time itself still reaches the guest only through the mirror.
    ///
    /// The game's pause is a counter: every screen and popup adds one and takes one back. A co-op
    /// pause owns exactly one count, however many players asked for it, so it can never undo a
    /// screen's pause. It also drops the speed to the slowest, as the game's own alerts do, which
    /// keeps every speed button clickable and safe if the count is ever lost.
    ///
    /// Host setting: -x2coop.guestTime=0 (host only), 1 (guest may pause and slow down, default),
    /// 2 (either player). The F6 panel changes it during play.
    /// </summary>
    internal static class TimeLink
    {
        private static Runner _runner;
        private static AccessTools.FieldRef<TimeTransitionSystem, int> _pauseCount;
        private static bool _refresh; // put the lit speed button back to the real speed
        private static string _text;
        private static float _textUntil;

        /// <summary>Called from X2CoopLifecycle.Create.</summary>
        internal static void Apply(Harmony patcher)
        {
            _pauseCount = AccessTools.FieldRefAccess<TimeTransitionSystem, int>("_pauseCounter");
            MethodInfo press = AccessTools.Method(typeof(GeoscapeMainElement), "SetSpeedTo", new[] { typeof(int), typeof(bool) });
            MethodInfo light = AccessTools.Method(typeof(GeoscapeMainElement), "UpdateHighlightOfTimeButtonsWhenSpeedChange");
            if (press == null || light == null) { Log.Warn("time: speed buttons not found, only the F6 panel works"); return; }
            patcher.Patch(light, prefix: new HarmonyMethod(AccessTools.Method(typeof(TimeLink), nameof(LightPrefix))),
                finalizer: new HarmonyMethod(AccessTools.Method(typeof(TimeLink), nameof(LightFinalizer))));
            patcher.Patch(press, prefix: new HarmonyMethod(AccessTools.Method(typeof(TimeLink), nameof(PressPrefix))));
            Log.Info("time: patch-applied " + typeof(GeoscapeMainElement).FullName + ".SetSpeedTo");
        }

        /// <summary>Runner.Update, both players.</summary>
        internal static void Tick(Runner runner)
        {
            if (!ReferenceEquals(_runner, runner))
            {
                if (_runner != null) { _runner.MessageDecoded -= OnMessage; }
                _runner = runner;
                _runner.MessageDecoded += OnMessage;
            }
            if (_pauseCount == null || runner.Transport == null) { return; }
            if (runner.Transport.CurrentRole == NetTransport.Role.Host) { HostTick(Time.realtimeSinceStartup); }
            else { GuestTick(); }
#if X2COOP_PROBES
            Probe(Time.realtimeSinceStartup);
#endif
        }

        private static void OnMessage(int peer, NetMessage msg)
        {
            if (_pauseCount == null || _runner.Transport == null) { return; }
            NetTransport.Role role = _runner.Transport.CurrentRole;
            if (role == NetTransport.Role.Host && peer == SessionHost.GuestPeerId)
            {
                if (msg is TimeRequestMsg ask) { OnRequest(peer, ask); }
            }
            else if (role == NetTransport.Role.Guest)
            {
                if (msg is TimeStateMsg state) { _view = state; _refresh = true; }
                else if (msg is TimeReceiptMsg receipt) { OnReceipt(receipt); }
            }
        }

        // Lighting a faster button switches the old one back on for a moment, and the game answers
        // that with a press of its own. Those are not the player's.
        private static bool _lighting;
        private static void LightPrefix() { _lighting = true; }
        private static void LightFinalizer() { _lighting = false; }

        /// <summary>
        /// GeoscapeMainElement.SetSpeedTo(speed, keep) is what the four buttons, their keys and
        /// Space all call. Only Space passes keep = false.
        /// </summary>
        private static bool PressPrefix(int __0, bool __1)
        {
            try
            {
                if (MirrorState.Mode != MirrorMode.Off)
                {
                    if (_lighting) { return false; }
                    _refresh = true;
                    if (__1) { Ask(TimeAction.Speed, __0); } else { PauseKey(); }
                    return false;
                }
                return _lighting || _holds == PausedBy.None || HostPress(__0);
            }
            catch (Exception ex)
            {
                Log.Exception("time press", ex);
                return MirrorState.Mode == MirrorMode.Off;
            }
        }

        private static int SpeedOf(TimeTransitionSystem time)
        {
            for (int i = 0; i <= TimeRules.TopSpeed; i++)
            {
                if (StrategyConstants.ADVANCE_TIME_RATE_PER_TICK_SPEEDS[i].X == time.GameTimeAdvancePerUpdate) { return i; }
            }
            return 0;
        }

        private static bool Send(int peer, NetMessage msg)
        {
            msg.SessionId = _runner.SessionId;
            byte[] wire = MsgCodec.Encode(msg);
            return wire != null && _runner.Transport.Send(peer, MsgCodec.ChannelFor(msg.Type), wire, 0, wire.Length, MsgCodec.DeliveryFor(msg.Type));
        }

        private static void Say(string text)
        {
            _text = text;
            _textUntil = Time.realtimeSinceStartup + 4f;
        }

        private static string AnswerText { get { return _text != null && Time.realtimeSinceStartup < _textUntil ? _text : null; } }

        // ---- host ----
        private const float SameMoment = 1f;
        private static TimeRule _rule = (TimeRule)Mathf.Clamp(DebugSettings.GetInt("guestTime", 1 + UI.Permissions.Start), 0, 2);
        private static World _world;
        private static TimeTransitionSystem _time;
        private static PausedBy _holds;
        private static int _after; // the speed when the pause ends
        private static float _guestPausedAt, _nextSend, _nextScold;
        private static RequestLimit _limit = new RequestLimit();
        private static int _dropped, _droppedLogged;
        private static TimeStateMsg _sent;

        /// <summary>The live map's clock, or null when the host is elsewhere. A pause dies with its world.</summary>
        private static TimeTransitionSystem HostClock()
        {
            World w = ScreenGuard.StrategyWorld;
            if (!ReferenceEquals(w, _world))
            {
                if (_holds != PausedBy.None) { Log.Info("time: the pause ended with the host's map"); }
                _world = w;
                _time = null;
                _holds = PausedBy.None;
            }
            if (_time == null && w != null) { _time = w.GetSystem<TimeTransitionSystem>(); }
            return _time;
        }

        /// <summary>True when the clock is held by something other than a co-op pause.</summary>
        private static bool StoppedByGame(TimeTransitionSystem time)
        {
            return _holds != PausedBy.None ? _pauseCount(time) > 1 : MapClock.Paused(time);
        }

        private static void Change(PausedBy holds, int speed, string who)
        {
            bool was = _holds != PausedBy.None, now = holds != PausedBy.None;
            if (now)
            {
                _after = speed;
                if (!was)
                {
                    _world.HandleEvent(TimeControlCommand.SetSpeedTo(0));
                    _world.HandleEvent(TimeControlCommand.Pause());
                }
            }
            else
            {
                if (SpeedOf(_time) != speed) { _world.HandleEvent(TimeControlCommand.SetSpeedTo(speed)); }
                if (was) { _world.HandleEvent(TimeControlCommand.Resume(false)); }
            }
            _holds = holds;
            Log.Info("time: " + who + " -> paused by " + holds + ", speed " + (now ? "0, then " : string.Empty) + speed
                + ", pause count " + _pauseCount(_time));
        }

        private static void HostTick(float now)
        {
            TimeTransitionSystem time = HostClock();
            int peer = SessionHost.GuestPeerId;
            if (peer < 0) { return; }
            if (MirrorState.HostJoinFreeze) { _sent = null; return; } // tell the guest again once it is back in step
            bool stopped = time == null || StoppedByGame(time); // null: in a battle or a menu
            if (time != null && _holds != PausedBy.None)
            {
                // After a screen or popup the game itself goes on at the slowest speed.
                if (stopped) { _after = 0; }
                if (_pauseCount(time) == 0)
                {
                    Log.Warn("time: the pause was lifted from outside, pausing again");
                    _world.HandleEvent(TimeControlCommand.Pause());
                }
            }
            if (_refresh && time != null)
            {
                _refresh = false;
                _world.HandleEvent(TimeControlCommand.SetSpeedTo(SpeedOf(time)));
            }
            if (_dropped != _droppedLogged && now >= _nextScold)
            {
                _droppedLogged = _dropped;
                Log.Warn("time: guest asks too fast, dropped " + _dropped + " so far");
            }
            var s = new TimeStateMsg { Speed = (byte)(time != null ? SpeedOf(time) : 0), Holds = _holds, Rule = _rule, Stopped = stopped };
            if (now < _nextSend || (_sent != null && _sent.Speed == s.Speed && _sent.Holds == s.Holds
                && _sent.Rule == s.Rule && _sent.Stopped == s.Stopped)) { return; }
            _nextSend = now + 0.1f;
            if (Send(peer, s)) { _sent = s; }
        }

        private static void OnRequest(int peer, TimeRequestMsg ask)
        {
            float now = Time.realtimeSinceStartup;
            TimeAnswer answer;
            if (!_limit.Take(now, ask.Action == TimeAction.Pause))
            {
                _dropped++;
                if (now < _nextScold) { return; } // one answer a second is enough for a flood
                _nextScold = now + 1f;
                answer = TimeAnswer.TooFast;
            }
            else
            {
                try { answer = Perform(ask, now); }
                catch (Exception ex) { Log.Exception("time request", ex); answer = TimeAnswer.Failed; }
                Log.Info("time: guest asked " + ask.Action + (ask.Action == TimeAction.Speed ? " " + ask.Speed : string.Empty)
                    + " seq=" + ask.Seq + " -> " + answer);
            }
            Send(peer, new TimeReceiptMsg { Seq = ask.Seq, Answer = answer });
        }

        private static TimeAnswer Perform(TimeRequestMsg ask, float now)
        {
            TimeTransitionSystem time = HostClock();
            if (time == null) { return TimeAnswer.Away; }
            if (MirrorState.HostJoinFreeze) { return TimeAnswer.Syncing; }
            if (StoppedByGame(time)) { return TimeAnswer.Stopped; }
            int speed = _holds != PausedBy.None ? _after : SpeedOf(time);
            TimePlan plan = TimeRules.Judge(_rule, _holds, speed, ask.Action, ask.Speed);
            if (plan.Answer != TimeAnswer.Done || (plan.Holds == _holds && plan.Speed == speed)) { return plan.Answer; }
            if (ask.Action == TimeAction.Pause) { _guestPausedAt = now; }
            else { Say(ask.Action == TimeAction.Speed ? "The guest changed the speed." : "The guest let time go on."); }
            if ((plan.Holds == PausedBy.None) != (_holds == PausedBy.None)) { Social.SocialLink.NoteGuestClockOrder(); }
            Change(plan.Holds, plan.Speed, "guest");
            return plan.Holds == PausedBy.None || MapClock.Paused(time) ? TimeAnswer.Done : TimeAnswer.Failed;
        }

        /// <summary>The host pressed a speed button or Space during a pause: that ends it, whoever paused.</summary>
        private static bool HostPress(int speed)
        {
            if (HostClock() == null || _holds == PausedBy.None) { return true; }
            if ((_holds & PausedBy.Guest) != 0 && Time.realtimeSinceStartup - _guestPausedAt < SameMoment)
            {
                // Both pressed at once. The host had not seen the pause yet, so the pause wins and
                // the click becomes the speed it goes back to.
                _after = speed;
                _refresh = true;
                Say("The guest paused just before your click. Click again to go on.");
                Log.Info("time: host click for speed " + speed + " kept for after the guest's pause");
                return false;
            }
            Change(PausedBy.None, 0, "host");
            return true; // the game now sets the speed the host picked
        }

        private static void HostPause(bool pause)
        {
            if (HostClock() == null) { return; }
            if (pause) { Change(_holds | PausedBy.Host, _holds != PausedBy.None ? _after : SpeedOf(_time), "host"); }
            else { Change(PausedBy.None, _after, "host"); }
        }

        internal static bool GuestMayAll { get { return _rule == TimeRule.Either; } }

        internal static void AllowAll() { if (!GuestMayAll) { SetRule(TimeRule.Either); } }

        private static void SetRule(TimeRule rule)
        {
            _rule = rule;
            Log.Info("time: guest setting is now " + rule);
            if (rule == TimeRule.HostOnly && (_holds & PausedBy.Guest) != 0 && HostClock() != null) { Change(_holds & ~PausedBy.Guest, _after, "host"); }
        }

        /// <summary>
        /// SessionHost.ClearGuest: the guest is gone, so its pause must not outlive it. The host's own
        /// pause stays while hosting goes on: a speed button or Space ends it, and the overlay says so.
        /// </summary>
        internal static void GuestGone()
        {
            try
            {
                bool map = HostClock() != null; // drops a pause that went with its map
                PausedBy left = TimeRules.WithoutGuest(_holds, IsHost);
                if (map && _holds != left)
                {
                    Change(left, left == PausedBy.None ? 0 : _after, "guest left");
                    if (left == PausedBy.None) { Say("The guest left. Time goes on at the slowest speed."); }
                }
            }
            catch (Exception ex) { Log.Exception("time guest-gone", ex); _holds = PausedBy.None; }
            _sent = null;
            _limit = new RequestLimit();
            _dropped = _droppedLogged = 0;
        }

        // ---- guest ----
        private static TimeStateMsg _view;
        private static World _shown;
        private static TimeTransitionSystem _shownTime;
        private static int _seq;
        private static float _askedAt = -1f;

        private static void GuestTick()
        {
            if (_view != null && _view.SessionId != _runner.SessionId) { _view = null; }
            World mirror = MirrorState.Active ? SaveReceiver.MirrorWorld : null;
            if (!ReferenceEquals(mirror, _shown))
            {
                // This speed only lights the right button: ClockFreeze keeps the mirror's clock still.
                // A map that stops being a mirror must not start running at the host's speed.
                if (_shown != null && !_shown.Disposed) { _shown.HandleEvent(TimeControlCommand.SetSpeedTo(0)); }
                _shown = mirror;
                _shownTime = mirror != null ? mirror.GetSystem<TimeTransitionSystem>() : null;
                _refresh = true;
            }
            if (_shownTime == null || _view == null || (!_refresh && SpeedOf(_shownTime) == _view.Speed)) { return; }
            _refresh = false;
            mirror.HandleEvent(TimeControlCommand.SetSpeedTo(_view.Speed));
        }

        /// <summary>Space: pause, or take back a pause the guest may lift.</summary>
        private static void PauseKey()
        {
            Ask(_view != null && CanLift(_view) ? TimeAction.Resume : TimeAction.Pause, 0);
        }

        private static bool CanLift(TimeStateMsg v)
        {
            return v.Rule == TimeRule.Either ? v.Holds != PausedBy.None : (v.Holds & PausedBy.Guest) != 0;
        }

        private static void Ask(TimeAction action, int speed)
        {
            if (_view == null || !MirrorState.Active) { Say("Not in step with the host yet."); return; }
            float now = Time.realtimeSinceStartup;
            if (action != TimeAction.Pause && now - _askedAt < 0.25f) { return; }
            _askedAt = now;
            if (!Send(_runner.Transport.ServerPeerId, new TimeRequestMsg { Seq = ++_seq, Action = action, Speed = (byte)speed })) { return; }
            Log.Info("time: asked the host for " + action + (action == TimeAction.Speed ? " " + speed : string.Empty) + " seq=" + _seq);
        }

        private static void OnReceipt(TimeReceiptMsg r)
        {
            Log.Info("time: host answered " + r.Answer + " seq=" + r.Seq);
            _refresh = true;
            switch (r.Answer)
            {
                case TimeAnswer.Done: _text = null; break;
                case TimeAnswer.NotAllowed:
                    Say(_view != null && _view.Rule == TimeRule.HostOnly ? "The host controls time in this game."
                        : _view != null && (_view.Holds & PausedBy.Host) != 0 ? "The host paused. Only the host can go on."
                        : "Only the host can speed time up.");
                    break;
                case TimeAnswer.Stopped: Say("Time is already stopped: the host has a screen or message open."); break;
                case TimeAnswer.Syncing: Say("Still syncing. Try again in a moment."); break;
                case TimeAnswer.Away: Say("The host is not on the world map."); break;
                case TimeAnswer.TooFast: Say("Too many requests. Wait a second."); break;
                default: Say("The host's game could not do that."); break;
            }
        }

        // ---- both screens ----
        private static bool IsHost { get { return _runner != null && _runner.Transport != null && _runner.Transport.CurrentRole == NetTransport.Role.Host; } }

        private static string PauseText()
        {
            bool host = IsHost;
            if (!host && (_view == null || !MirrorState.Active)) { return null; }
            return TimeRules.PauseText(host, host ? _holds : _view.Holds, host ? _rule : _view.Rule);
        }

        /// <summary>The height the overlay takes now, so that other messages start below it.</summary>
        internal static float OverlayHeight
        {
            get { return UI.PanelLayout.Room(UI.PanelLayout.TimeHeight(PauseText() != null, AnswerText != null)); }
        }

        /// <summary>CoopPanel overlay: who paused, and the last answer.</summary>
        internal static void DrawOverlay(float screen, GUIStyle box)
        {
            string pause = PauseText(), text = AnswerText;
            if (pause == null && text == null) { return; }
            box.normal.textColor = pause != null ? new Color(1f, 0.82f, 0.3f) : Color.white;
            var content = new GUIContent(pause != null && text != null ? pause + "\n" + text : pause ?? text);
            Rect r = UI.CoopPanel.MessageRect(box.CalcSize(content).x + 20f, screen, UI.PanelLayout.Top);
            r.height = UI.PanelLayout.TimeHeight(pause != null, text != null);
#if X2COOP_PROBES
            Probes.PanelFixProbe.TimeAt = r;
            Probes.PanelFixProbe.TimeText = box.CalcSize(content);
#endif
            GUI.Box(r, content, box);
        }

        /// <summary>The host has a clock to stop, and somebody to stop it for. What the guest may do can be set before that.</summary>
        private static bool HostMayPause { get { return (SessionHost.HasGuest || _holds != PausedBy.None) && HostClock() != null; } }

        /// <summary>There is something to press in the F6 window.</summary>
        internal static bool PanelVisible()
        {
            if (_pauseCount == null) { return false; }
            return IsHost || (_view != null && MirrorState.Active);
        }

        /// <summary>F6 window rows. Returns the height they need.</summary>
        internal static float DrawPanel(GUIStyle hint)
        {
            if (!PanelVisible()) { return 0f; }
            bool host = IsHost;
            bool paused = host ? _holds != PausedBy.None : CanLift(_view);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Time", GUILayout.Width(40));
            if ((!host || HostMayPause) && GUILayout.Button(paused ? "Go on" : "Pause", GUILayout.Width(90)))
            {
                if (host) { HostPause(!paused); } else { Ask(paused ? TimeAction.Resume : TimeAction.Pause, 0); }
            }
            if (!host)
            {
                for (int i = 0; i <= TimeRules.TopSpeed; i++)
                {
                    if (GUILayout.Button(i == _view.Speed ? "[" + (i + 1) + "]" : (i + 1).ToString(), GUILayout.Width(40))) { Ask(TimeAction.Speed, i); }
                }
                GUILayout.Label("the host's game decides", hint);
            }
            else if (GUILayout.Button(_rule == TimeRule.HostOnly ? "Guest may: only watch the clock"
                : _rule == TimeRule.Either ? "Guest may: pause and speed up" : "Guest may: pause and slow down"))
            {
                SetRule((TimeRule)(((int)_rule + 1) % 3));
            }
            GUILayout.EndHorizontal();
            return 26f;
        }

#if X2COOP_PROBES
        // -x2coop.autoTime=1 (default guest setting), 2 (either player) or 3 (the host quits to the
        // menu during a pause), given to both games:
        // logs the clock once a second and plays the scripts below through the real buttons.
        private static float _nextSample, _step0;
        private static int _step;
        private static bool _poked;

        private static void Probe(float now)
        {
            int script = DebugSettings.GetInt("autoTime", 0);
            if (script == 0) { return; }
            bool host = IsHost;
            World w = host ? _world : _shown;
            if (now >= _nextSample && w != null && !w.Disposed)
            {
                _nextSample = now + 1f;
                TimeTransitionSystem time = host ? _time : _shownTime;
                Entity clock = w.FindTagged<Xenonauts.Strategy.Components.MainBase.GeoscapeClockTag>();
                Log.Info("timeprobe " + (host ? "host" : "guest") + " clock=" + (clock != null ? clock.GeoscapeDateTime().value.ToString("dd HH:mm:ss") : "?")
                    + " speed=" + SpeedOf(time) + " lit=" + Lit(w) + " count=" + _pauseCount(time)
                    + " holds=" + (host ? _holds : _view != null ? _view.Holds : PausedBy.None)
                    + " stopped=" + (host ? StoppedByGame(time) : _view != null && _view.Stopped) + " text=" + (PauseText() ?? "-") + " / " + (_text ?? "-"));
            }
            if (host) { HostScript(script, now); } else { GuestScript(script, now); }
        }

        private static bool Next(int step, float after, float now)
        {
            if (_step != step || now < _step0 + after) { return false; }
            _step++;
            return true;
        }

        private static void GuestScript(int script, float now)
        {
            if (_view == null || !MirrorState.Active)
            {
                if (_poked && MirrorState.Mode == MirrorMode.Receiving)
                {
                    _poked = false;
                    Log.Info("timeprobe guest asks in the middle of a resync");
                    Send(_runner.Transport.ServerPeerId, new TimeRequestMsg { Seq = ++_seq, Action = TimeAction.Pause });
                }
                return;
            }
            if (_step == 0)
            {
                if (_view.Speed != 3 || _view.Stopped || _view.Holds != PausedBy.None) { return; }
                _step = 1;
                _step0 = now;
            }
            if (script == 3)
            {
                if (Next(1, 2f, now)) { Press(0, false); }
                else if (Next(2, 12f, now)) { Press(0, false); }   // the host left at 5
                return;
            }
            if (script == 2)
            {
                if (Next(1, 2f, now)) { Click(0); }
                else if (Next(2, 5f, now)) { Click(3); }
                else if (Next(3, 11f, now)) { Press(0, false); }   // the host paused at 8
                else if (_step == 4 && _view.Stopped) { _step++; _step0 = now; }
                else if (Next(5, 1f, now)) { Press(0, false); }    // a popup is open on the host
                return;
            }
            if (Next(1, 3f, now)) { Press(0, false); }
            else if (Next(2, 7f, now)) { Press(0, false); }
            else if (Next(3, 10f, now)) { Click(1); }
            else if (Next(4, 13f, now)) { Click(3); }
            else if (Next(5, 16f, now)) { Press(0, false); }       // host clicks at 16.3 and 17.6
            else if (Next(6, 22f, now)) { Press(0, false); }       // host paused at 20
            else if (Next(7, 24f, now)) { Press(0, false); }
            else if (Next(8, 26f, now)) { Click(1); }              // host lets go at 28
            else if (Next(9, 31f, now))
            {
                Log.Info("timeprobe guest floods 40 requests");
                for (int i = 0; i < 40; i++)
                {
                    Send(_runner.Transport.ServerPeerId, new TimeRequestMsg { Seq = ++_seq, Action = i % 2 == 0 ? TimeAction.Pause : TimeAction.Resume });
                }
            }
            else if (Next(10, 36f, now)) { if ((_view.Holds & PausedBy.Guest) != 0) { Press(0, false); } }
            else if (Next(11, 39f, now)) { _poked = true; SessionClient.RequestResync(ResyncReason.ManualRequest, "time probe"); }
            else if (_step == 12 && !_poked) { _step++; _step0 = now; }
            else if (Next(13, 8f, now)) { Press(0, false); }
            else if (Next(14, 12f, now)) { Log.Info("timeprobe guest leaves while it holds the pause"); _runner.Transport.Stop(); }
        }

        private static int _guestPauses;
        private static float _seenPause;

        private static void HostScript(int script, float now)
        {
            if (_guestPausedAt != _seenPause) { _seenPause = _guestPausedAt; _guestPauses++; }
            if (_step == 0)
            {
                if (script == 3 ? _guestPauses < 1 : script == 1 ? _guestPauses < 2 : _sent == null || _sent.Speed != 0 || _sent.Stopped) { return; }
                _step = 1;
                _step0 = now;
            }
            if (script == 2) { if (Next(1, 6f, now)) { HostPause(true); } return; }
            if (script == 3)
            {
                if (Next(1, 3f, now))
                {
                    Log.Info("timeprobe host quits to the menu, accepted="
                        + Xenonauts.XenonautsMain.Instance.ScreenManager.RequestMoveTo(Xenonauts.GameScreens.MainMenu, null, true));
                }
                return;
            }
            if (Next(1, 0.3f, now)) { Press(2, true); }
            else if (Next(2, 1.6f, now)) { Click(2); }
            else if (Next(3, 4f, now)) { HostPause(true); }
            else if (Next(4, 12f, now)) { HostPause(false); }
        }

        private static GeoscapeMainElement Map(World w)
        {
            foreach (GeoscapeMainElement e in Resources.FindObjectsOfTypeAll<GeoscapeMainElement>())
            {
                if (ReferenceEquals(Traverse.Create(e).Property("World").GetValue<World>(), w)) { return e; }
            }
            return null;
        }

        private static System.Collections.IDictionary Buttons(World w)
        {
            GeoscapeMainElement map = Map(w);
            return map != null ? Traverse.Create(map).Field("speedButtons").GetValue() as System.Collections.IDictionary : null;
        }

        private static string Lit(World w)
        {
            System.Collections.IDictionary all = Buttons(w);
            if (all == null) { return "none"; }
            string s = string.Empty;
            foreach (System.Collections.DictionaryEntry b in all) { if (Traverse.Create(b.Value).Property("isOn").GetValue<bool>()) { s += b.Key; } }
            return s;
        }

        private static void Press(int speed, bool keep)
        {
            GeoscapeMainElement map = Map(IsHost ? _world : _shown);
            Log.Info("timeprobe press " + speed + " keep=" + keep + " found=" + (map != null));
            if (map != null) { AccessTools.Method(typeof(GeoscapeMainElement), "SetSpeedTo").Invoke(map, new object[] { speed, keep }); }
        }

        private static void Click(int speed)
        {
            System.Collections.IDictionary all = Buttons(IsHost ? _world : _shown);
            Log.Info("timeprobe click " + speed + " found=" + (all != null));
            if (all != null) { Traverse.Create(all[speed]).Property("isOn").SetValue(true); }
        }
#endif
    }
}
