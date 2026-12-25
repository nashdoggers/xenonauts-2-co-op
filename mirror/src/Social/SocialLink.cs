using System;
using System.Collections.Generic;
using Artitas;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Runtime;
using X2Coop.Session;
using Xenonauts.Strategy.Systems;

namespace X2Coop.Social
{
    /// <summary>
    /// Map pings, chat and "who joined, left, paused" between the two players. Nothing here touches
    /// the game world: pings and lines live in this class and are drawn by SocialView, so saves and
    /// hashes cannot change. Off with -x2coop.social=0.
    /// </summary>
    internal static class SocialLink
    {
        internal const float PingSeconds = 7f;
        private const int PingsPerPlayer = 3;
        private const float PauseSettleSeconds = 1f; // popups stop the clock for a moment all the time

        internal struct Ping
        {
            public bool FromHost;
            public float X, Y, At;
            public bool Battle;           // on the battle's board, at Place; else on the map, at X and Y
            public UnityEngine.Vector3 Place;
        }

        internal static readonly List<Ping> Pings = new List<Ping>();
        internal static readonly ChatLog Chat = new ChatLog();

        // Ours are stricter than what we accept, so an honest peer is never cut off by jitter.
        private static readonly RateGate ChatOut = new RateGate(4, 1f), ChatIn = new RateGate(8, 2f);
        private static readonly RateGate PingOut = new RateGate(3, 1.5f), PingIn = new RateGate(6, 3f);
        private static readonly RateGate ClockIn = new RateGate(4, 1f);

        private static Runner _runner;
        private static bool _present, _asHost, _hostEnded;
        private static bool _pauseKnown, _pauseSeen, _pauseSaid, _inBattle;
        private static float _pauseAt, _guestClockAt = float.NegativeInfinity;

        /// <summary>Lines and pings refused from the other side by the rate limit.</summary>
        internal static int Dropped { get; private set; }

        internal static bool Enabled { get { return DebugSettings.GetInt("social", 1) != 0; } }

        internal static bool IsHost
        {
            get { return _runner != null && _runner.Transport != null && _runner.Transport.CurrentRole == NetTransport.Role.Host; }
        }

        private static float Now { get { return UnityEngine.Time.realtimeSinceStartup; } }

        internal static void Attach(Runner runner)
        {
            if (runner == null || ReferenceEquals(_runner, runner) || !Enabled) { return; }
            Detach();
            _runner = runner;
            _runner.MessageDecoded += OnMessage;
            Log.Info("social: attached");
        }

        internal static void Detach()
        {
            if (_runner != null) { _runner.MessageDecoded -= OnMessage; }
            _runner = null;
            _present = _hostEnded = _pauseKnown = false;
            Pings.Clear();
            Chat.Lines.Clear();
            SocialInput.Guard.Stop();
            SocialView.Release();
        }

        /// <summary>Peer id of the other player, -1 while there is no session.</summary>
        internal static int Peer
        {
            get
            {
                NetTransport t = _runner != null ? _runner.Transport : null;
                if (t == null) { return -1; }
                if (t.CurrentRole == NetTransport.Role.Host) { return SessionHost.GuestPeerId; }
                return t.CurrentRole == NetTransport.Role.Guest && SessionClient.Status == "in-session" ? t.ServerPeerId : -1;
            }
        }

        /// <summary>Main thread, every frame.</summary>
        internal static void Tick()
        {
            if (_runner == null) { return; }
            float now = Now;
            int peer = Peer;
            if (!_present && peer >= 0 && (IsHost ? !MirrorState.HostJoinFreeze : MirrorState.Mode == MirrorMode.Active))
            {
                _present = true;
                _asHost = IsHost; // after Stop hosting this PC is neither
                _hostEnded = _pauseKnown = false;
                foreach (RateGate g in new[] { ChatOut, ChatIn, PingOut, PingIn, ClockIn }) { g.Reset(); }
                Note(IsHost ? "The guest joined." : "You joined the host.");
                Note("Enter to chat. Hold " + SocialInput.PingKey + " and click the map to ping.");
            }
            else if (_present && peer < 0)
            {
                _present = false;
                Pings.Clear();
                SocialInput.Guard.Stop();
                Note(_asHost ? "The guest left." : _hostEnded ? "The host ended the session." : "Disconnected from the host.");
            }
            bool battle = _present && SocialBattle.Camera != null;
            if (battle && !_inBattle) { Note("In a battle: T to chat. Hold " + SocialInput.PingKey + " and click to ping."); }
            _inBattle = battle;
            Pings.RemoveAll(p => now - p.At > PingSeconds || (p.Battle && !battle));
            if (_present && IsHost) { WatchClock(now); }
        }

        /// <summary>For the code that applies a guest's pause or speed order: the next change is put down to the guest.</summary>
        internal static void NoteGuestClockOrder() { _guestClockAt = Now; }

        private static void WatchClock(float now)
        {
            World w = ScreenGuard.StrategyWorld;
            TimeTransitionSystem clock = !MirrorState.HostJoinFreeze ? MapClock.Of(w) : null;
            if (clock == null) { _pauseKnown = false; return; }
            bool paused = clock.IsPaused();
            if (!_pauseKnown)
            {
                _pauseKnown = true;
                _pauseSeen = _pauseSaid = paused;
                return;
            }
            if (paused != _pauseSeen) { _pauseSeen = paused; _pauseAt = now; }
            if (_pauseSeen == _pauseSaid || now - _pauseAt < PauseSettleSeconds) { return; }
            _pauseSaid = _pauseSeen;
            bool byGuest = Math.Abs(_pauseAt - _guestClockAt) < 1f;
            Send(new ClockNoticeMsg { Paused = _pauseSaid, ByGuest = byGuest });
            Log.Info("social: told both that " + (byGuest ? "the guest" : "the host") + (_pauseSaid ? " stopped" : " started") + " the clock");
            NoteClock(_pauseSaid, byGuest);
        }

        private static void NoteClock(bool paused, bool byGuest)
        {
            string who = byGuest == !IsHost ? "You" : byGuest ? "The guest" : "The host";
            Note(who + (paused ? " paused the clock." : " started the clock."));
        }

        private static void Note(string text) { Chat.Add(Speaker.Note, text, Now); }

        /// <summary>Send one line. False when it is empty, too fast or there is nobody to read it.</summary>
        internal static bool Say(string raw)
        {
            string text = SocialRules.Clean(raw);
            if (text.Length == 0 || Peer < 0) { return false; }
            if (!ChatOut.Take(Now)) { Note("Not sent: too many messages. Wait a moment."); return false; }
            if (!Send(new ChatLineMsg { Text = text })) { Note("Not sent."); return false; }
            Chat.Add(IsHost ? Speaker.Host : Speaker.Guest, text, Now);
            return true;
        }

        /// <summary>Mark this map position for both players.</summary>
        internal static bool PlacePing(float x, float y)
        {
            int sx, sy;
            if (Peer < 0 || !SocialRules.ToSteps(x, y, out sx, out sy) || !PingOut.Take(Now)) { return false; }
            if (!Send(new MapPingMsg { StepX = sx, StepY = sy })) { return false; }
            Show(IsHost, sx, sy); // the same rounded numbers the other player gets
            return true;
        }

        /// <summary>Mark the place of the battle under this point of the screen for both players.</summary>
        internal static bool PlaceBattlePing(UnityEngine.Vector3 screen)
        {
            Common.Boards.Address at;
            if (Peer < 0 || !SocialBattle.Under(screen, out at) || !PingOut.Take(Now)) { return false; }
            if (!Send(new BattlePingMsg { Floor = at.floor, I = at.i, J = at.j })) { return false; }
            ShowInBattle(IsHost, at.floor, at.i, at.j);
            return true;
        }

        private static void ShowInBattle(bool fromHost, int floor, int i, int j)
        {
            UnityEngine.Vector3 place;
            if (!SocialBattle.Place(floor, i, j, out place))
            {
                if (fromHost != IsHost) { Note((fromHost ? "The host" : "The guest") + " pinged the battle."); } // still loading it
                return;
            }
            Add(new Ping { FromHost = fromHost, At = Now, Battle = true, Place = place });
            Log.Info("social: battle ping from the " + (fromHost ? "host" : "guest") + " at " + floor + "," + i + "," + j);
        }

        private static void Add(Ping ping)
        {
            int same = Pings.FindAll(p => p.FromHost == ping.FromHost).Count;
            if (same >= PingsPerPlayer) { Pings.RemoveAt(Pings.FindIndex(p => p.FromHost == ping.FromHost)); }
            Pings.Add(ping);
            SocialMap.PlaySound(ping.Battle);
#if X2COOP_PROBES
            SocialProbe.OnPing(ping);
#endif
        }

        private static void Show(bool fromHost, int stepX, int stepY)
        {
            Add(new Ping
            {
                FromHost = fromHost, At = Now,
                X = stepX / (float)SocialRules.StepsPerUnit, Y = stepY / (float)SocialRules.StepsPerUnit,
            });
            if (fromHost != IsHost && SocialMap.Camera == null) { Note((fromHost ? "The host" : "The guest") + " pinged the map."); }
        }

        private static bool Send(NetMessage msg)
        {
            int peer = Peer;
            if (peer < 0) { return false; }
            msg.SessionId = _runner.SessionId;
            byte[] wire = MsgCodec.Encode(msg);
            return wire != null && _runner.Transport.Send(peer, MsgCodec.ChannelFor(msg.Type), wire, 0, wire.Length, MsgCodec.DeliveryFor(msg.Type));
        }

        private static void OnMessage(int peerId, NetMessage msg)
        {
            try
            {
                SessionNoticeMsg notice = msg as SessionNoticeMsg;
                if (notice != null)
                {
                    if (IsHost) { return; }
                    if (notice.Notice == SessionNoticeKind.HostEnded) { _hostEnded = true; }
                    else if (notice.Notice == SessionNoticeKind.HostReturned) { Note("The host is back on the map."); }
                    return;
                }
                if (!(msg is MapPingMsg) && !(msg is BattlePingMsg) && !(msg is ChatLineMsg) && !(msg is ClockNoticeMsg) && !(msg is HostPlaceMsg)) { return; }
                if (peerId != Peer) { return; }
                float now = Now;
                if (msg is MapPingMsg ping)
                {
                    if (PingIn.Take(now)) { Show(!IsHost, ping.StepX, ping.StepY); } else { Drop(); }
                }
                else if (msg is BattlePingMsg tile)
                {
                    if (PingIn.Take(now)) { ShowInBattle(!IsHost, tile.Floor, tile.I, tile.J); } else { Drop(); }
                }
                else if (msg is ChatLineMsg line)
                {
                    string text = SocialRules.Clean(line.Text); // never trust the sender's cleaning
                    if (!ChatIn.Take(now)) { Drop(); }
                    else if (text.Length > 0)
                    {
                        Chat.Add(IsHost ? Speaker.Guest : Speaker.Host, text, now);
#if X2COOP_PROBES
                        SocialProbe.OnLine(text);
#endif
                    }
                }
                else if (msg is HostPlaceMsg where && !IsHost)
                {
                    UI.CoopPanel.NoteHostPlace(where.Place);
                }
                else if (msg is ClockNoticeMsg clock && !IsHost)
                {
                    if (ClockIn.Take(now)) { NoteClock(clock.Paused, clock.ByGuest); } else { Drop(); }
                }
            }
            catch (Exception ex) { Log.Exception("social msg " + msg.Type, ex); }
        }

        private static void Drop()
        {
            if (Dropped++ == 0) { Log.Warn("social: the other player sends too fast, dropping the excess"); }
        }
    }
}
