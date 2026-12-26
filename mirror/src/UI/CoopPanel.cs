using System;
using UnityEngine;
using X2Coop.Net;
using X2Coop.Runtime;
using X2Coop.Session;

namespace X2Coop.UI
{
    /// <summary>
    /// The co-op panel (IMGUI): a status line in the corner, a banner when the player should know
    /// something, and a window on F6. What to say is decided once per frame in
    /// <see cref="PollInput"/> (Runner.Update) by <see cref="CoopPanelState.Describe"/>; OnGUI only
    /// draws it, so all passes of one frame show the same thing. Other features add their part
    /// through AddSection (CoopPanelSections.cs).
    ///
    /// Everything is laid out in 1080p units and scaled to the screen.
    ///
    /// Hotkey F6:
    /// the game binds F1-F5 (screens + quick_save), F7 (FPSTest), F8
    /// (CommonDebugSystem), F9 (quick_load), F10 (DebugCheatPanel), F11
    /// (BugReporter). F6/F12-F15 appear only in KeyBinding.GET_CODE_STRING_
    /// OVERRIDE (a display-name map for the rebind UI, not real bindings).
    /// F12 is the de-facto screenshot key (Steam overlay etc.) - avoided.
    /// Existing mod probes use H/J/K/B (+ F7/F8 probe hotkeys).
    ///
    /// IP privacy (never in screenshots, never in logs):
    ///   - the text field exists ONLY inside the window, and only while not connected;
    ///   - it shows the typed address ONLY while focused; otherwise it renders a fixed mask that
    ///     hides the length too;
    ///   - it is NEVER logged: Join logs the port and the address LENGTH only, and the messages of
    ///     CoopPanelText never repeat what was typed;
    ///   - the status line, banner and Details contain no address by construction.
    /// </summary>
    public static partial class CoopPanel
    {
        /// <summary>Panel toggle hotkey (see class doc for the binding survey).</summary>
        public const KeyCode ToggleKey = KeyCode.F6;

        /// <summary>IMGUI window id - high arbitrary value, clear of game ids.</summary>
        private const int WindowId = 726300;
        private const string IpControlName = "x2coop-ip";
        private const float Width = 460f;
        private const float AskAgainSeconds = 5f;

        private static Runner _runner;
        private static readonly CoopPanelState State = new CoopPanelState();
        private static PanelView _view;
        private static bool _haveView;
        private static float _phaseSince;
        private static float _lastHeard;
        private static float _nextAsk;
        private static bool _hadGuest;
        private static float _scale = 1f;
        private static bool _dropFocus;

        private static bool _visible;
        private static bool _details;
        private static string _ipText = string.Empty;
        private static Rect _winRect = new Rect(8, 130, Width, 200);
        private static float _contentHeight = 160f;
        private static float _loggedScale;
        private static GUISkin _skin;
        private static GUIStyle _titleStyle, _hintStyle, _bannerStyle, _stripStyle;

        /// <summary>True while the control panel window is open (F6).</summary>
        public static bool Visible => _visible;

        /// <summary>A text field of the panel (or of a section) has the keyboard.</summary>
        public static bool Typing { get; private set; }

        /// <summary>What the panel says right now.</summary>
        public static PanelPhase Phase => _view.Phase;

        /// <summary>Subscribe to the runner's decoded/event streams (idempotent).</summary>
        public static void Attach(Runner runner)
        {
            if (runner == null || ReferenceEquals(_runner, runner)) { return; }
            Detach();
            _runner = runner;
            _runner.MessageDecoded += OnMessage;
            _runner.NetEventReceived += OnNetEvent;
            AddSection("Research", () => Research.ResearchPanel.Visible(IsHost, SessionClient.Status == "in-session"),
                () => Research.ResearchPanel.Draw(IsHost, SessionClient.Status == "in-session", _hintStyle));
            AddSection("Time", Orders.TimeLink.PanelVisible, () => Orders.TimeLink.DrawPanel(_hintStyle));
            string pv = DebugSettings.Get("panel");
            _visible = pv != null && (pv.Equals("open", StringComparison.OrdinalIgnoreCase)
                || pv.Equals("true", StringComparison.OrdinalIgnoreCase) || pv == "1");
            Log.Info("ui: panel attached - F6 toggles" + (_visible ? " (starts open)" : string.Empty));
        }

        /// <summary>
        /// Unsubscribe + wipe all panel statics (T2.6 teardown), the typed address included.
        /// Kept: the window position, and the sections, which their features register only once.
        /// </summary>
        public static void Detach()
        {
            Runner r = _runner;
            if (r != null)
            {
                try { r.MessageDecoded -= OnMessage; } catch { }
                try { r.NetEventReceived -= OnNetEvent; } catch { }
            }
            _runner = null;
            _visible = false;
            _details = false;
            Typing = false;
            _ipText = string.Empty;
            _haveView = false;
            _hadGuest = false;
            if (_skin != null) { UnityEngine.Object.Destroy(_skin); }
            _skin = null; // and the styles made from it: EnsureStyles builds them again
            State.Reset();
            Log.Info("ui: panel detached");
        }

        /// <summary>Runner.Update hook: read the hotkey and decide what the panel says this frame.</summary>
        public static void PollInput()
        {
            if (Input.GetKeyDown(ToggleKey))
            {
                Toggle();
            }
            Refresh();
            // Unity keeps the keyboard on a text field when the click lands outside the window.
            // Letting go also puts the mask back on the address.
            if (Typing && Input.GetMouseButtonDown(0) && !_winRect.Contains(MouseInPanelUnits())) { _dropFocus = true; }
            PanelInputGuard.Cover(_runner != null ? _runner.transform : null, _visible,
                new Rect(_winRect.x * _scale, _winRect.y * _scale, _winRect.width * _scale, _winRect.height * _scale));
#if X2COOP_PROBES
            ProbeTick();
#endif
        }

        private static Vector2 MouseInPanelUnits()
        {
            Vector3 m = Input.mousePosition;
            return new Vector2(m.x, Screen.height - m.y) / _scale;
        }

        /// <summary>The panel is open and the mouse is on it.</summary>
        internal static bool UnderMouse { get { return _visible && _winRect.Contains(MouseInPanelUnits()); } }

        /// <summary>What the button that ends the session is called now.</summary>
        internal static string StopLabel { get { return _view.StopLabel ?? "Leave"; } }

        /// <summary>
        /// Place for a message below the banner that wants this width, all in 1080p units: in the middle, or
        /// beside the open window, which is drawn over everything. The caller sets the height.
        /// </summary>
        internal static Rect MessageRect(float want, float screen, float top)
        {
            bool near = _visible && _winRect.y < top + 60f && _winRect.yMax > top;
            float x, width;
            PanelLayout.Across(want, screen, near ? _winRect.x : 0f, near ? _winRect.xMax : 0f, out x, out width);
            return new Rect(x, top, width, 0f);
        }

        /// <summary>Toggle the control panel (status line and banner are unaffected).</summary>
        public static void Toggle()
        {
            _visible = !_visible;
            Log.Info("ui: panel " + (_visible ? "shown" : "hidden") + " (" + ToggleKey + ")");
        }

        // ---- seams for the session layer ----

        /// <summary>The guest sent a ResyncReq.</summary>
        public static void NoteResyncSent() { State.NoteResyncReqSent(); }

        /// <summary>The host left the map before it answered the ResyncReq. For Details; the text follows from the facts.</summary>
        internal static void NoteResyncDropped() { State.NoteResyncDropped(); }

        /// <summary>The guest's map is live.</summary>
        public static void NoteSaveLoaded() { State.NoteSaveLoaded(); }

        /// <summary>The guest's live map closed on its own side.</summary>
        public static void NoteMirrorLost() { State.NoteMirrorLost(); }

#if X2COOP_PROBES
        internal static string TitleNow { get { return _view.Title; } }
#endif

        /// <summary>The campaign is won or lost and the guest leaves it.</summary>
        internal static void NoteCampaignOver(bool won) { State.NoteCampaignOver(won); }

        /// <summary>Guest: the host opened or is loading another screen.</summary>
        internal static void NoteHostPlace(HostPlace place)
        {
            State.NoteHostPlace(place);
            Log.Info("ui: the host is at " + place);
        }

        /// <summary>Guest: the battle still on screen is over for the host, so nobody's turn is worth a line.</summary>
        internal static bool HostLeavesBattle { get { return State.HostLeavesBattle; } }

        /// <summary>The host turned a player away.</summary>
        public static void NoteGuestRefused(HelloRejectReason reason) { State.NoteGuestRefused(reason); }

        // ------------------------------------------------------------------
        // what is going on
        // ------------------------------------------------------------------

        private static PanelFacts ReadFacts()
        {
            NetTransport t = _runner != null ? _runner.Transport : null;
            var f = new PanelFacts { NoTransport = t == null, Download = -1f };
            f.ModMismatch = Mirror.MirrorFirewall.PatchFailures > 0;
            if (t == null) { return f; }
            f.Role = (PanelRole)(byte)t.CurrentRole;
            f.Port = t.LocalPort;
            f.SilentSeconds = (int)(Time.realtimeSinceStartup - _lastHeard);
            if (f.Role == PanelRole.Host)
            {
                f.OnMap = ScreenGuard.IsOnStrategy;
                f.HasGuest = SessionHost.HasGuest;
                f.HostSending = Mirror.MirrorState.HostJoinFreeze;
                f.InBattle = Battle.BattleWatch.Streaming;
                f.BattleAlone = Battle.BattleWatch.Blind;
                f.Commands = Battle.BattleSwitches.Command;
                f.BattleOpen = !f.OnMap && Battle.BattleWatch.Current != null;
                f.BattleJoin = f.BattleOpen && Battle.BattleWatch.Joinable;
                f.BattleAgain = f.BattleJoin && Battle.BattleWatch.Open;
                f.BattleWaits = f.HostSending && f.BattleOpen && Battle.BattleOrders.EndTurnWaits;
            }
            else if (f.Role == PanelRole.Guest)
            {
                int host = t.ServerPeerId;
                f.Linked = host >= 0 && t.IsConnected(host);
                f.Dialling = host >= 0 && !f.Linked;
                f.GuestStatus = SessionClient.Status;
                f.Map = (GuestMap)(byte)Mirror.MirrorState.Mode;
                f.Download = f.Map == GuestMap.Receiving ? SaveReceiver.Progress : -1f;
                f.ReloadAsked = SessionClient.ResyncRequestInFlight;
                f.SaveRefused = SessionClient.SaveRefused;
                f.Retry = Rejoin.Shown ? Rejoin.Text : null;
                f.InBattle = Battle.BattleMirror.Watching && !Replication.StateApplier.HostLeft; // not a picture that stands still
                f.Commands = Battle.BattleClicks.Commanding;
                f.AirCombat = AirWatch.AirCombatLink.GuestText(_runner);
            }
            return f;
        }

        private static void Refresh()
        {
            PanelFacts f = ReadFacts();
            if (f.Role != PanelRole.Host) { _hadGuest = false; } // Stop hosting can end without the guest's own goodbye
            if (f.HasGuest && !_hadGuest)
            {
                _hadGuest = true;
                State.NoteGuestJoined();
            }
            PanelPhase before = _view.Phase;
            bool couldJoin = (_view.Actions & PanelActions.Join) != 0;
            _view = State.Describe(f);
            // The address field is about to go: a field that is not drawn would keep the keyboard.
            if (couldJoin && (_view.Actions & PanelActions.Join) == 0) { _dropFocus = true; }
            float now = Time.realtimeSinceStartup;
            if (!_haveView || before != _view.Phase)
            {
                _haveView = true;
                _phaseSince = now;
                _nextAsk = now + AskAgainSeconds;
                Log.Info("ui: says " + _view.Phase + " \"" + _view.Title + "\"");
            }
            // Waiting for the host to open a campaign solves itself, so ask again now and then.
            if (_view.Phase == PanelPhase.WaitingForMap && f.Retry == null && now >= _nextAsk && DebugSettings.GetInt("joinRetryMs", 0) <= 0)
            {
                _nextAsk = now + AskAgainSeconds;
                SessionClient.SendHello();
            }
        }

        // ------------------------------------------------------------------
        // drawing
        // ------------------------------------------------------------------

        /// <summary>Runner.OnGUI hook: status line + banner + (toggled) window.</summary>
        public static void Draw(Runner runner)
        {
            if (runner == null || !_haveView) { return; }
            // IMGUI draws in raw pixels, which is unreadable at 1440p and 4K. Lay out for 1080p.
            _scale = Mathf.Max(1f, Screen.height / 1080f);
            if (_scale != _loggedScale)
            {
                _loggedScale = _scale;
                Log.Info("ui: drawing at " + Screen.width + "x" + Screen.height + ", scale " + _scale.ToString("0.00"));
            }
            DrawAt(Screen.width / _scale, Screen.height / _scale, _scale);
        }

        /// <summary>w and h are the screen in 1080p units.</summary>
        private static void DrawAt(float w, float h, float scale)
        {
            Matrix4x4 oldMatrix = GUI.matrix;
            GUISkin oldSkin = GUI.skin;
            Color oldColor = GUI.color;
            bool oldEnabled = GUI.enabled;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f)) * oldMatrix;
            try
            {
                EnsureStyles();
                GUI.skin = _skin;
                DrawStrip();
                DrawBanner(w);
                if (_view.Phase == PanelPhase.Live) { AirWatch.AirCombatView.Draw(_runner, w, h); }
                Orders.TimeLink.DrawOverlay(w, _bannerStyle);
                if (_visible) { DrawWindowFrame(w, h); }
                else if (Typing) { GUIUtility.keyboardControl = 0; Typing = false; }
            }
            finally
            {
                GUI.matrix = oldMatrix;
                GUI.skin = oldSkin;
                GUI.color = oldColor;
                GUI.enabled = oldEnabled;
            }
        }

        // A copy of the game's skin with larger text, so that sections get it without doing anything.
        private static void EnsureStyles()
        {
            if (_skin != null) { return; }
            _skin = UnityEngine.Object.Instantiate(GUI.skin);
            _skin.hideFlags = HideFlags.HideAndDontSave;
            _skin.label.fontSize = 15;
            _skin.label.wordWrap = true;
            _skin.button.fontSize = 15;
            _skin.button.wordWrap = true;
            _skin.button.padding = new RectOffset(10, 10, 6, 6);
            _skin.textField.fontSize = 16;
            _skin.textField.padding = new RectOffset(6, 6, 6, 6);
            _skin.toggle.fontSize = 14;
            _skin.toggle.wordWrap = true; // the row of a squadron can be longer than the window is wide
            _skin.window.fontSize = 14;
            _titleStyle = new GUIStyle(_skin.label) { fontSize = 18, fontStyle = FontStyle.Bold };
            _hintStyle = new GUIStyle(_skin.label) { fontSize = 13 };
            _stripStyle = new GUIStyle(_skin.label) { fontSize = 14, wordWrap = false };
            _bannerStyle = new GUIStyle(_skin.label)
            {
                fontSize = 18,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                wordWrap = false,
            };
        }

        private static Color ToneColor(PanelTone tone)
        {
            switch (tone)
            {
                case PanelTone.Good: return new Color(0.6f, 0.95f, 0.6f);
                case PanelTone.Busy: return new Color(1f, 0.86f, 0.45f);
                case PanelTone.Bad: return new Color(1f, 0.62f, 0.52f);
                default: return Color.white;
            }
        }

        private static void Fill(Rect r, Color c)
        {
            Color old = GUI.color;
            GUI.color = c;
            GUI.DrawTexture(r, Texture2D.whiteTexture);
            GUI.color = old;
        }

        private static readonly Color Back = new Color(0.07f, 0.08f, 0.1f, 0.93f);

        private static void Bar(Rect r, float part)
        {
            Fill(r, new Color(1f, 1f, 1f, 0.18f));
            r.width *= Mathf.Clamp01(part);
            Fill(r, new Color(0.45f, 0.75f, 1f));
        }

        private static void DrawStrip()
        {
            // Only as wide as its text and above the game's own top bar.
            var text = new GUIContent("Co-op: " + _view.Title + "   [F6]");
            float w = _stripStyle.CalcSize(text).x;
            Fill(new Rect(0, 0, w + 12, 22), Back);
            _stripStyle.normal.textColor = ToneColor(_view.Tone);
            GUI.Label(new Rect(6, 0, w, 22), text, _stripStyle);
        }

        private static void DrawBanner(float screenWidth)
        {
            float show = _view.BannerSeconds;
            if (show == 0f || (show > 0f && Time.realtimeSinceStartup - _phaseSince > show)) { return; }
            var text = new GUIContent(_view.Title);
            float w = Mathf.Min(screenWidth - 20f, Mathf.Max(300f, _bannerStyle.CalcSize(text).x + 40f));
            var r = new Rect((screenWidth - w) * 0.5f, PanelLayout.Top - 34f, w, 34); // others put their messages below it
            Fill(r, Back);
            _bannerStyle.normal.textColor = ToneColor(_view.Tone);
            bool bar = _view.Progress >= 0f;
            GUI.Label(new Rect(r.x, r.y, w, bar ? 28 : 34), text, _bannerStyle);
            if (bar) { Bar(new Rect(r.x + 12, r.y + 27, w - 24, 4), _view.Progress); }
        }

        private static void DrawWindowFrame(float w, float h)
        {
            _winRect.width = Width;
            _winRect.height = _contentHeight + 34f; // measured on the last repaint
            // A smaller screen or a careless drag must not leave the window out of reach.
            _winRect.x = Mathf.Clamp(_winRect.x, 40f - Width, w - 40f);
            _winRect.y = Mathf.Clamp(_winRect.y, 0f, h - 30f);
            _screenHeight = h;
            _winRect = GUI.Window(WindowId, _winRect, DrawWindow, string.Empty);
        }

        private static float _screenHeight = 1080f;

        private static void DrawWindow(int id)
        {
            DrawBody();
            // Only the title strip drags - a whole-window DragWindow would
            // swallow clicks meant for the text field/buttons.
            GUI.DragWindow(new Rect(0, 0, _winRect.width, 22));
        }

        private static void DrawBody()
        {
            Fill(new Rect(1, 1, _winRect.width - 2, _winRect.height - 2), Back);
            Fill(new Rect(1, 1, _winRect.width - 2, 20), new Color(0.2f, 0.26f, 0.34f));
            GUI.Label(new Rect(8, 0, Width - 16, 22), "Co-op  (F6 hides this)", _stripStyle);

            GUILayout.BeginVertical();
            GUILayout.Space(4f);
            _titleStyle.normal.textColor = ToneColor(_view.Tone);
            GUILayout.Label(_view.Title ?? string.Empty, _titleStyle);
            if (_view.Progress >= 0f) { Bar(GUILayoutUtility.GetRect(10f, 14f, GUILayout.ExpandWidth(true)), _view.Progress); }
            if (!string.IsNullOrEmpty(_view.Help)) { GUILayout.Label(_view.Help); }
            if (State.Note != null)
            {
                Color old = GUI.color;
                GUI.color = ToneColor(State.NoteIsProblem ? PanelTone.Bad : PanelTone.Busy);
                GUILayout.Label(State.Note);
                GUI.color = old;
            }
            DrawActions(_view.Actions);
            Reports.ReportLink.DrawSwitch(IsHost, _hintStyle);
            if (IsHost) { Permissions.Draw(_hintStyle); }
            DrawSections();
            if (GUILayout.Button(_details ? "-  Details" : "+  Details", _hintStyle)) { _details = !_details; }
            if (_details) { GUILayout.Label(DetailText(), _hintStyle); }
            GUILayout.EndVertical();
            if (Event.current.type == EventType.Repaint) { _contentHeight = GUILayoutUtility.GetLastRect().height; }
            if (_dropFocus) { _dropFocus = false; GUIUtility.keyboardControl = 0; }
            Typing = GUIUtility.keyboardControl != 0;

        }

        private static void DrawActions(PanelActions a)
        {
            if ((a & PanelActions.Host) != 0 && GUILayout.Button("Host a game")) { OnHostClicked(); }
            if ((a & PanelActions.Join) != 0)
            {
                GUILayout.Label("Your friend's Radmin VPN address:");
                GUILayout.BeginHorizontal();
                bool enter = Event.current.type == EventType.KeyDown
                    && (Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.KeypadEnter)
                    && GUI.GetNameOfFocusedControl() == IpControlName;
                DrawIpField();
                if (GUILayout.Button("Join", GUILayout.Width(100)) || enter) { OnJoinClicked(); }
                GUILayout.EndHorizontal();
                GUILayout.Label("The address is hidden while you do not type, and is never saved."
                    + (ScreenGuard.IsOnStrategy ? " You have a campaign open: save it and go to the main menu before you join." : string.Empty), _hintStyle);
            }
            if ((a & (PanelActions.AskAgain | PanelActions.Reload | PanelActions.Stop)) == 0) { return; }
            GUILayout.BeginHorizontal();
            if ((a & PanelActions.AskAgain) != 0 && GUILayout.Button("Try again")) { OnAskAgainClicked(); }
            if ((a & PanelActions.Reload) != 0 && GUILayout.Button("Reload map")) { OnReloadClicked(); }
            if ((a & PanelActions.Stop) != 0 && GUILayout.Button(_view.StopLabel)) { OnStopClicked(); }
            GUILayout.EndHorizontal();
        }

        /// <summary>
        /// IP field: editable while focused; a fixed mask otherwise (length is
        /// hidden too - screenshots of an idle panel leak nothing).
        /// </summary>
        private static void DrawIpField()
        {
            GUI.SetNextControlName(IpControlName);
            bool editing = GUI.GetNameOfFocusedControl() == IpControlName;
            if (editing)
            {
                _ipText = GUILayout.TextField(_ipText ?? string.Empty, 64, GUILayout.ExpandWidth(true));
            }
            else
            {
                string masked = string.IsNullOrEmpty(_ipText) ? string.Empty : "********";
                GUILayout.TextField(masked, 64, GUILayout.ExpandWidth(true)); // return value discarded
            }
        }

        private static bool IsHost => _runner.Transport != null && _runner.Transport.CurrentRole == NetTransport.Role.Host;

        /// <summary>The developer's view, for bug reports. No address and no names.</summary>
        private static string DetailText()
        {
            NetTransport t = _runner != null ? _runner.Transport : null;
            string s = "state " + _view.Phase + ", mod " + SessionHello.ModVersionText;
            if (t != null)
            {
                s += "\nrole " + t.CurrentRole + ", port " + t.LocalPort + ", peers " + t.PeerCount
                    + ", ping " + (_runner.LastRttMs >= 0 ? _runner.LastRttMs + " ms" : "-");
                if (_runner.SessionId != Guid.Empty) { s += ", session " + MsgCodec.ShortId(_runner.SessionId); }
                if (t.CurrentRole == NetTransport.Role.Guest)
                {
                    s += "\nguest " + SessionClient.Status + ", map " + Mirror.MirrorState.Mode;
                }
                else if (t.CurrentRole == NetTransport.Role.Host)
                {
                    s += "\nguest peer " + SessionHost.GuestPeerId + ", clock held " + Mirror.MirrorState.HostJoinFreeze;
                }
            }
            if (Mirror.MirrorFirewall.PatchFailures > 0) { s += "\npatches that did not fit: " + Mirror.MirrorFirewall.PatchFailures; }
            if (!string.IsNullOrEmpty(State.LastNotice)) { s += "\nlast event: " + State.LastNotice; }
            if (!string.IsNullOrEmpty(State.LastReject)) { s += "\nhost said: " + State.LastReject; }
            return s;
        }

        // ------------------------------------------------------------------
        // button handlers - never log the IP field's content
        // ------------------------------------------------------------------

        private static void OnHostClicked()
        {
            NetTransport t = _runner != null ? _runner.Transport : null;
            if (t == null || t.CurrentRole == NetTransport.Role.Host) { return; }
            Log.Info("ui: host -> :" + Protocol.DefaultPort);
            State.NoteStarting();
            if (t.CurrentRole == NetTransport.Role.Guest) { t.Stop(); } // left over from a failed join
            if (!t.StartHost(Protocol.DefaultPort)) { State.NoteHostFailed(Protocol.DefaultPort); }
        }

        private static void OnJoinClicked()
        {
            NetTransport t = _runner != null ? _runner.Transport : null;
            if (t == null || t.CurrentRole == NetTransport.Role.Host) { return; }
            if (Mirror.MirrorFirewall.PatchFailures > 0)
            {
                Log.Error("ui: join refused - " + Mirror.MirrorFirewall.PatchFailures
                    + " firewall patch(es) did not apply");
                return;
            }
            if (!Mirror.GuestExit.MayJoin()) // shows its own box as well, for a while
            {
                State.Say(CoopPanelText.OwnCampaignOpen, true);
                return;
            }
            string host, problem;
            int port;
            if (!CoopPanelText.TryReadAddress(_ipText, Protocol.DefaultPort, out host, out port, out problem))
            {
                Log.Info("ui: join - the address is not usable, addrlen=" + (_ipText ?? string.Empty).Trim().Length);
                State.Say(problem, true);
                return;
            }
            Log.Info("ui: join -> port=" + port + " addrlen=" + host.Length);
            State.NoteStarting();
            if (t.Connect(host, port) < 0 && t.CurrentRole != NetTransport.Role.Guest)
            {
                State.Say("Could not open a network connection. Restart the game and try again.", true);
            }
        }

        /// <summary>Refused or unanswered, but still connected: ask again instead of dialling again.</summary>
        private static void OnAskAgainClicked()
        {
            Log.Info("ui: retry hello");
            State.NoteHelloSent();
            SessionClient.SendHello();
        }

        private static void OnStopClicked()
        {
            NetTransport t = _runner != null ? _runner.Transport : null;
            if (t == null) { return; }
            Log.Info("ui: stop");
            if (t.CurrentRole == NetTransport.Role.Host)
            {
                // T2.5: HostEnded to the guest FIRST, socket down ~300 ms later
                // (SessionHost.Tick) - a same-frame Stop() would drop the notice.
                State.NoteStopped();
                State.NoteHostEnding();
                SessionHost.RequestStop();
                return;
            }
            t.Stop();
            State.NoteStopped(); // Stop() drops queued events silently
        }

        /// <summary>T3.6: SessionClient owns the send (gated on in-session, one at a time).</summary>
        private static void OnReloadClicked()
        {
            Log.Info("ui: resync clicked");
            SessionClient.RequestResyncByPlayer();
            // While the host is off the map only a battle can come at once, and that waits for a quiet moment.
            State.Say(!State.HostBusy ? null : SessionClient.ResyncRequestInFlight ? "You asked for it. It comes as soon as your friend's game can send it."
                : "The map reloads when your friend is back on the world map.", false);
        }

        // ------------------------------------------------------------------
        // runner event feeds -> state
        // ------------------------------------------------------------------

        private static void OnMessage(int peerId, NetMessage msg)
        {
            try
            {
                _lastHeard = Time.realtimeSinceStartup;
                HelloAckMsg ack = msg as HelloAckMsg;
                if (ack != null)
                {
                    State.NoteHelloAck(ack.Accepted, ack.RejectReason, ack.Detail);
                    return;
                }
                SessionNoticeMsg notice = msg as SessionNoticeMsg;
                if (notice != null)
                {
                    State.NoteSessionNotice(notice.Notice);
                    return;
                }
                if (msg is SaveOfferMsg)
                {
                    // H->G only; covers both first sync and resync restreams.
                    State.NoteSaveOfferReceived();
                    return;
                }
                if (peerId != SessionHost.GuestPeerId) { return; }
                GuestReadyMsg ready = msg as GuestReadyMsg;
                if (ready != null) { State.NoteGuestMap(ready.Status == GuestReadyStatus.Ready); }
                else if (msg is ResyncReqMsg) { State.NoteGuestMap(false); }
            }
            catch (Exception ex)
            {
                Log.Exception("ui msg", ex);
            }
        }

        private static void OnNetEvent(NetTransport.NetEvent evt)
        {
            try
            {
                bool host = _runner != null && _runner.Transport != null
                    && _runner.Transport.CurrentRole == NetTransport.Role.Host;
                if (evt.Kind == NetTransport.NetEventKind.Connected)
                {
                    _lastHeard = Time.realtimeSinceStartup;
                    if (!host) { State.NoteConnected(); }
                }
                else if (evt.Kind == NetTransport.NetEventKind.Disconnected)
                {
                    if (!host) { State.NoteDisconnected(evt.Reason); }
                    else if (SessionHost.HasGuest) { } // someone else, who was turned away before
                    else if (_hadGuest) { _hadGuest = false; State.NoteGuestGone(evt.Reason); }
                    else { State.Say(null, false); }   // a refused player gave up
                }
            }
            catch (Exception ex)
            {
                Log.Exception("ui net-event", ex);
            }
        }
    }
}
