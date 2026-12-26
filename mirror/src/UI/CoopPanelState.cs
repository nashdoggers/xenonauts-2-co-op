using System;
using X2Coop.Net;

namespace X2Coop.UI
{
    /// <summary>What is going on, from the player's side. Each value has its own sentence in <see cref="CoopPanelState.Describe"/>.</summary>
    public enum PanelPhase : byte
    {
        NotConnected = 0, Unavailable, CannotJoin,
        HostNoMap, HostWaiting, HostSending, HostLive, HostAway, HostGuestNoMap, HostEnding, HostFailed,
        Connecting, Asking, NoReply, WaitingForMap, Refused,
        Preparing, Downloading, Loading, CatchingUp, Live, HostBusy, NoAnswer, MapGone, LoadFailed, SaveRefused,
        Retrying, DialFailed, Lost, Ended,
    }

    public enum PanelRole : byte { None = 0, Host = 1, Guest = 2 }

    /// <summary>Same values as Mirror.MirrorMode, which the unit tests cannot link.</summary>
    public enum GuestMap : byte { Off = 0, Receiving = 1, Loading = 2, Live = 3, Gone = 4 }

    [Flags]
    public enum PanelActions : byte { None = 0, Host = 1, Join = 2, Stop = 4, AskAgain = 8, Reload = 16 }

    public enum PanelTone : byte { Plain = 0, Good, Busy, Bad }

    /// <summary>The live facts the panel reads each frame. Anything that is not here is a latch in <see cref="CoopPanelState"/>.</summary>
    public struct PanelFacts
    {
        public bool NoTransport;     // the network layer did not start
        public bool ModMismatch;     // some patches did not fit this game version
        public PanelRole Role;
        public int Port;
        public bool OnMap;           // host: a campaign is open on the world map
        public bool HasGuest;
        public bool HostSending;     // host: clock held until the guest has loaded
        public bool Dialling;        // guest: no connection yet, still trying
        public bool Linked;          // guest: connected to the host
        public string GuestStatus;   // SessionClient.Status
        public GuestMap Map;
        public float Download;       // 0..1, or below 0 when nothing is being received
        public bool ReloadAsked;     // guest: asked for a fresh copy, not answered yet
        public bool SaveRefused;     // guest: the last save failed the safety check, and nothing asks for it again
        public int SilentSeconds;    // since anything arrived from the other side
        public string Retry;         // guest: a sentence while the mod tries again by itself, else null
        public bool InBattle;        // both see the same battle
        public bool BattleAlone;     // host: the friend is connected but does not see this battle
        public bool Commands;        // host: the guest may command soldiers; guest: it is commanding some, or may be given one
        public bool BattleOpen;      // host: a ground battle is open
        public bool BattleJoin;      // host: a friend who connects now, or is here without it, gets into it
        public bool BattleAgain;     // host: the friend sees this battle already and waits for a fresh copy of it
        public bool BattleWaits;     // host: soldiers and the end of the turn wait for the friend who is loading
        public string AirCombat;     // guest: a sentence about the host's air combat, else null
    }

    public struct PanelView
    {
        public PanelPhase Phase;
        public string Title;         // one short sentence, also used on the strip and the banner
        public string Help;          // what it means or what to do
        public float Progress;       // 0..1, or below 0 for no bar
        public PanelTone Tone;
        public PanelActions Actions;
        public string StopLabel;
        public float BannerSeconds;  // how long the banner stays: 0 never, below 0 as long as the phase lasts
    }

    /// <summary>
    /// State of <see cref="CoopPanel"/>, free of UnityEngine and Runner so the test host can link
    /// it. The panel feeds it events (Note...) and the live facts, and draws what
    /// <see cref="Describe"/> returns. Everything that can be read live is a fact and not a latch,
    /// so a session that dies silently can never leave an old sentence on screen.
    /// LastNotice and LastReject are developer text for the Details part. They never contain an
    /// address or a player name.
    /// </summary>
    public sealed class CoopPanelState
    {
        /// <summary>No answer for this long is worth telling. The other side pings every 2 s.</summary>
        public const int SilentLimit = 6;

        private HelloRejectReason _refusal;
        private bool _joined;        // the host let this guest in
        private bool _hadMap;        // this session's map was live at least once
        private bool _leftMap;       // the live map closed on the guest's own side
        private bool _guestHasMap;   // host: the guest reported a loaded map
        private PanelPhase _outcome; // how the last attempt ended; NotConnected = nothing to tell
        private string _outcomeTitle, _outcomeHelp;

        /// <summary>HostLeftStrategy received, HostReturned not yet seen.</summary>
        public bool HostBusy { get; private set; }

        private HostPlace _place;    // guest: the screen the host was last on

        private bool HostLoading { get { return _place == HostPlace.LoadingMission || _place == HostPlace.LoadingMap; } }

        /// <summary>Guest: the host is past the battle this guest may still be looking at.</summary>
        internal bool HostLeavesBattle
        {
            get { return _place != HostPlace.Unknown && _place != HostPlace.Battle; }
        }

        /// <summary>Last refusal in the host's own words (null when none). Details only.</summary>
        public string LastReject { get; private set; }

        /// <summary>Last session or transport event, for Details.</summary>
        public string LastNotice { get; private set; }

        /// <summary>A line about something the player just did or that just happened, or null.</summary>
        public string Note { get; private set; }

        /// <summary>The player has to do something about Note.</summary>
        public bool NoteIsProblem { get; private set; }

        public void Say(string text, bool problem)
        {
            Note = text;
            NoteIsProblem = problem && text != null;
        }

        // ---- guest events ----

        /// <summary>The player pressed Join or Host: whatever ended before is history.</summary>
        public void NoteStarting()
        {
            ClearSession();
            ClearOutcome();
            Say(null, false);
            LastNotice = "starting";
        }

        public void NoteConnected()
        {
            ClearSession();
            LastNotice = "connected";
        }

        public void NoteHelloSent()
        {
            LastReject = null;
            _refusal = HelloRejectReason.None;
            LastNotice = "joining";
        }

        public void NoteHelloAck(bool accepted, HelloRejectReason reason, string detail)
        {
            if (accepted)
            {
                LastReject = null;
                _refusal = HelloRejectReason.None;
                _joined = true;
                ClearOutcome();
                LastNotice = "join accepted";
                return;
            }
            _refusal = reason;
            LastReject = !string.IsNullOrEmpty(detail) ? detail : reason.ToString();
            LastNotice = "join rejected: " + reason;
        }

        /// <summary>
        /// Guest: the connection is gone or never came. A HostEnded notice lands just before it and
        /// keeps its own text, and so does a lost session when dialling again fails too.
        /// </summary>
        public void NoteDisconnected(string reason)
        {
            LastNotice = "disconnected: " + (reason ?? "?");
            if (_joined && _outcome != PanelPhase.Ended)
            {
                _outcome = PanelPhase.Lost;
                CoopPanelText.SessionLost(reason, out _outcomeTitle, out _outcomeHelp);
            }
            else if (_outcome != PanelPhase.Ended && _outcome != PanelPhase.Lost)
            {
                _outcome = PanelPhase.DialFailed;
                CoopPanelText.DialFailed(reason, out _outcomeTitle, out _outcomeHelp);
            }
            ClearSession();
        }

        /// <summary>The player pressed Stop, Cancel or Leave.</summary>
        public void NoteStopped()
        {
            ClearSession();
            ClearOutcome();
            Say(null, false);
            LastNotice = "stopped";
        }

        public void NoteResyncReqSent() { LastNotice = "resync requested"; }

        public void NoteResyncDropped() { LastNotice = "resync dropped, host left the map"; }

        public void NoteSaveOfferReceived()
        {
            _leftMap = false;
            Say(null, false); // "the map reloads when..." has come true
            LastNotice = "receiving save";
        }

        public void NoteSaveLoaded()
        {
            _hadMap = true;
            LastNotice = "mirror loaded";
        }

        /// <summary>The guest has seen the end of the campaign and leaves. Like HostEnded, this keeps its own text.</summary>
        public void NoteCampaignOver(bool won)
        {
            _outcome = PanelPhase.Ended;
            _outcomeTitle = won ? "The campaign is won." : "The campaign is lost.";
            _outcomeHelp = "You have left the session. Press Join when your friend hosts another campaign.";
            LastNotice = "campaign over";
        }

        public void NoteMirrorLost()
        {
            _leftMap = true;
            LastNotice = "mirror lost";
        }

        // ---- host events ----

        public void NoteHostFailed(int port)
        {
            _outcome = PanelPhase.HostFailed;
            _outcomeTitle = "Could not open port " + port + ".";
            _outcomeHelp = "Another program, or a second copy of the game, is probably using it. Close it and press Host again.";
            LastNotice = "host start failed";
        }

        public void NoteHostEnding()
        {
            _outcome = PanelPhase.HostEnding;
            LastNotice = "host ended session";
        }

        /// <summary>Host: someone was turned away. The host sees it too, because both may have to act.</summary>
        public void NoteGuestRefused(HelloRejectReason reason)
        {
            LastNotice = "guest refused: " + reason;
            switch (reason)
            {
                case HelloRejectReason.NotOnStrategy: Say("Your friend wants to join. They get in once you are on the world map.", true); break;
                case HelloRejectReason.SessionFull: Say("Another player tried to join, but only one friend can.", false); break;
                case HelloRejectReason.PackMismatch: Say("Your friend could not join: you do not use the same mods.", true); break;
                default: Say("Your friend could not join: your game or mod versions differ.", true); break;
            }
        }

        public void NoteGuestJoined()
        {
            _guestHasMap = false;
            Say(null, false);
            LastNotice = "guest joined";
        }

        public void NoteGuestGone(string reason)
        {
            _guestHasMap = false;
            LastNotice = "guest gone: " + (reason ?? "?");
            Say(reason == "Timeout" ? "The connection to your friend was lost. They can join again."
                : reason == "DisconnectPeerCalled" ? "Your friend took too long to load, so your clock runs again. They can join again."
                : "Your friend left.", false);
        }

        /// <summary>Host: the guest reported how loading went, or asked for a new copy (ready = false).</summary>
        public void NoteGuestMap(bool ready)
        {
            _guestHasMap = ready;
            LastNotice = ready ? "guest ready" : "guest has no map";
        }

        // ---- both ----

        public void NoteSessionNotice(SessionNoticeKind kind)
        {
            LastNotice = "notice " + kind;
            switch (kind)
            {
                case SessionNoticeKind.HostLeftStrategy:
                    HostBusy = true;
                    if (_place == HostPlace.Map) { _place = HostPlace.Unknown; } // that was before it left
                    break;
                case SessionNoticeKind.HostReturned: HostBusy = false; break;
                case SessionNoticeKind.GuestMirrorLost: _guestHasMap = false; break;
                case SessionNoticeKind.HostEnded:
                    _outcome = PanelPhase.Ended;
                    CoopPanelText.SessionEnded(_hadMap, out _outcomeTitle, out _outcomeHelp);
                    break;
            }
        }

        /// <summary>Guest: the host told which screen it is on.</summary>
        internal void NoteHostPlace(HostPlace place)
        {
            _place = place;
            LastNotice = "host at " + place;
        }

        /// <summary>Pack teardown: a panel that is switched on again starts clean.</summary>
        public void Reset()
        {
            ClearSession();
            ClearOutcome();
            _guestHasMap = false;
            Say(null, false);
            LastNotice = null;
        }

        private void ClearSession()
        {
            HostBusy = false;
            _place = HostPlace.Unknown;
            LastReject = null;
            _refusal = HelloRejectReason.None;
            _joined = false;
            _hadMap = false;
            _leftMap = false;
        }

        private void ClearOutcome()
        {
            _outcome = PanelPhase.NotConnected;
            _outcomeTitle = _outcomeHelp = null;
        }

        // ---- text ----

        public PanelView Describe(PanelFacts f)
        {
            PanelPhase p = PhaseOf(f);
            var v = new PanelView { Phase = p, Progress = -1f, StopLabel = "Leave" };
            const PanelActions start = PanelActions.Host | PanelActions.Join;
            switch (p)
            {
                case PanelPhase.Unavailable:
                    Set(ref v, PanelTone.Bad, PanelActions.None, "Co-op could not start.",
                        "Restart the game. If it happens again, install the co-op mod again.");
                    break;
                case PanelPhase.CannotJoin:
                    Set(ref v, PanelTone.Bad, PanelActions.Host, "You cannot join a game.",
                        "This co-op mod was made for another version of Xenonauts 2. Update the game and the mod.");
                    break;
                case PanelPhase.NotConnected:
                    Set(ref v, PanelTone.Plain, start, "Not connected.",
                        "Press Host to share your campaign, or type your friend's address and press Join.");
                    break;

                case PanelPhase.HostNoMap:
                    if (f.BattleOpen)
                    {
                        Set(ref v, PanelTone.Busy, PanelActions.Stop, "Hosting on port " + f.Port + ". You are in a battle.",
                            f.BattleJoin ? "Keep playing. Your friend can join this battle, and gets back in by themselves after a lost connection."
                                : "Keep playing. Your friend gets in once you are back on the world map.");
                        break;
                    }
                    Set(ref v, PanelTone.Busy, PanelActions.Stop, "Hosting on port " + f.Port + ". Now open your campaign.",
                        "Your friend can join when you are on the world map.");
                    break;
                case PanelPhase.HostWaiting:
                    Set(ref v, PanelTone.Busy, PanelActions.Stop, "Waiting for a friend on port " + f.Port + ".",
                        "Your friend presses F6, types your Radmin VPN address and presses Join.");
                    break;
                case PanelPhase.HostSending:
                    if (f.BattleOpen) // only the world map's clock is held, nothing in a battle is
                    {
                        Set(ref v, PanelTone.Busy, PanelActions.Stop, "Your friend is loading this battle.",
                            "You can play on." + (f.BattleWaits ? " Their soldiers wait until they are in, and so does the end of the turn." : string.Empty));
                        v.BannerSeconds = 8f;
                        break;
                    }
                    Set(ref v, PanelTone.Busy, PanelActions.Stop, "Your friend is loading. Your clock is paused.",
                        "It starts again when they are ready. This can take a minute or two.");
                    v.BannerSeconds = -1f;
                    break;
                case PanelPhase.HostLive:
                    Set(ref v, PanelTone.Good, PanelActions.Stop, "Your friend is connected.",
                        "Play as usual. They see your world map live.");
                    v.BannerSeconds = 5f;
                    break;
                case PanelPhase.HostAway:
                    if (f.InBattle)
                    {
                        Set(ref v, PanelTone.Good, PanelActions.Stop, "In the battle with your friend.",
                            f.Commands ? "Open Battle below to choose which soldiers they command."
                                : "They only watch. To let them command soldiers, open Battle below.");
                        break;
                    }
                    if (f.BattleAlone)
                    {
                        Set(ref v, PanelTone.Busy, PanelActions.Stop, "Your friend is not in this battle.",
                            "Nobody waits for them. You command all soldiers for now.");
                        break;
                    }
                    if (f.BattleAgain)
                    {
                        Set(ref v, PanelTone.Busy, PanelActions.Stop, "Your friend gets a fresh copy of this battle.",
                            "It is sent at the next quiet moment of your turn. Keep playing.");
                        break;
                    }
                    if (f.BattleJoin)
                    {
                        Set(ref v, PanelTone.Busy, PanelActions.Stop, "Your friend is about to join this battle.",
                            "They get in at the next quiet moment of your turn. Keep playing.");
                        break;
                    }
                    Set(ref v, PanelTone.Busy, PanelActions.Stop, "Your friend is waiting for you.",
                        "Their map moves on when you are back on the world map.");
                    break;
                case PanelPhase.HostGuestNoMap:
                    Set(ref v, PanelTone.Busy, PanelActions.Stop, "Your friend is connected but has no map.",
                        "They can press Reload map to get it.");
                    break;
                case PanelPhase.HostEnding:
                    Set(ref v, PanelTone.Plain, PanelActions.None, "Ending the session...", null);
                    break;

                case PanelPhase.Connecting:
                    Set(ref v, PanelTone.Busy, PanelActions.Stop, "Connecting to your friend...",
                        "This takes up to 5 seconds. Your friend must have pressed Host.");
                    v.StopLabel = "Cancel";
                    break;
                case PanelPhase.Asking:
                    Set(ref v, PanelTone.Busy, PanelActions.Stop, "Connected. Asking to join...", null);
                    v.StopLabel = "Cancel";
                    break;
                case PanelPhase.NoReply:
                    Set(ref v, PanelTone.Bad, PanelActions.AskAgain | PanelActions.Stop, "Your friend's game does not answer.",
                        "Press Try again. If that does not help, your friend should stop and host again.");
                    break;
                case PanelPhase.WaitingForMap:
                case PanelPhase.Refused:
                    string title, help;
                    CoopPanelText.Refusal(_refusal, LastReject, out title, out help);
                    bool wait = p == PanelPhase.WaitingForMap;
                    Set(ref v, wait ? PanelTone.Busy : PanelTone.Bad,
                        wait ? PanelActions.Stop : PanelActions.AskAgain | PanelActions.Stop, title, help);
                    break;

                case PanelPhase.Preparing:
                    Set(ref v, PanelTone.Busy, PanelActions.Stop, "You are in. Waiting for the campaign...",
                        "Your friend's game is getting it ready.");
                    v.BannerSeconds = -1f;
                    break;
                case PanelPhase.Downloading:
                    Set(ref v, PanelTone.Busy, PanelActions.Stop, "Downloading the campaign" + Percent(f.Download),
                        "Please do not load or start another game now.");
                    v.Progress = f.Download;
                    v.BannerSeconds = -1f;
                    break;
                case PanelPhase.Loading:
                    Set(ref v, PanelTone.Busy, PanelActions.Stop, "Loading the campaign...",
                        "This can take a minute or two. The game may stand still for a while.");
                    v.BannerSeconds = -1f;
                    break;
                case PanelPhase.CatchingUp:
                    Set(ref v, PanelTone.Busy, PanelActions.Stop, "Catching up with your friend" + Percent(f.Download),
                        "You get a fresh copy of the campaign. This takes about as long as loading a save.");
                    v.Progress = f.Download;
                    v.BannerSeconds = -1f;
                    break;
                case PanelPhase.Live:
                    Set(ref v, PanelTone.Good, PanelActions.Stop | PanelActions.Reload, "Watching live.",
                        "This is your friend's campaign as it happens. Does something look wrong? Press Reload map.");
                    v.BannerSeconds = 5f;
                    if (f.AirCombat != null)
                    {
                        v.Tone = PanelTone.Busy;
                        v.Title = f.AirCombat;
                        v.Help = "The map stands still until your friend is back on it.";
                        v.BannerSeconds = -1f;
                    }
                    break;
                case PanelPhase.HostBusy:
                    if (f.InBattle && (_place == HostPlace.Unknown || _place == HostPlace.Battle))
                    {
                        Set(ref v, PanelTone.Good, PanelActions.Stop, "In the battle with your friend.",
                            f.Commands ? "The line at the top says whose turn it is and which soldiers are yours."
                                : "You see it as it happens. If your friend lets you command soldiers, a line at the top says when it is your turn.");
                        break;
                    }
                    string hostTitle, hostHelp;
                    CoopPanelText.HostAt(_place, out hostTitle, out hostHelp);
                    Set(ref v, PanelTone.Busy, PanelActions.Stop, hostTitle, hostHelp);
                    v.BannerSeconds = -1f;
                    break;
                case PanelPhase.NoAnswer:
                    Set(ref v, PanelTone.Bad, PanelActions.Stop | (f.Role == PanelRole.Guest ? PanelActions.Reload : PanelActions.None),
                        "No answer from your friend for " + f.SilentSeconds + " seconds.",
                        "Their game may be busy, or the connection is bad. Wait a moment.");
                    v.BannerSeconds = -1f;
                    break;
                case PanelPhase.MapGone:
                    Set(ref v, PanelTone.Bad, PanelActions.Stop | PanelActions.Reload, "You left the shared map.",
                        "Press Reload map to get it back. If your friend lets you watch battles, you are also brought back when one starts. "
                        + "Press Leave if you do not want that.");
                    v.BannerSeconds = -1f;
                    break;
                case PanelPhase.LoadFailed:
                    Set(ref v, PanelTone.Bad, PanelActions.Stop | PanelActions.Reload, "The campaign could not be loaded.",
                        HostBusy ? "Press Reload map to try again. If it does not work, the map comes back when your friend is on it."
                            : "Press Reload map to try again. If it keeps failing, restart the game on both PCs.");
                    v.BannerSeconds = -1f;
                    break;

                case PanelPhase.SaveRefused:
                    Set(ref v, PanelTone.Bad, PanelActions.Stop | PanelActions.Reload, "Your friend's campaign was not opened.",
                        "It failed the safety check, so it was not loaded. The mod will not ask for it again by itself. "
                        + "Press Reload map to try again, or ask your friend to load an earlier save.");
                    v.BannerSeconds = -1f;
                    break;

                case PanelPhase.Retrying:
                    Set(ref v, PanelTone.Bad, PanelActions.Stop, f.Retry, "You do not have to do anything. Press Cancel to give up.");
                    v.StopLabel = "Cancel";
                    v.BannerSeconds = -1f;
                    break;
                default: // DialFailed, Lost, Ended, HostFailed
                    Set(ref v, PanelTone.Bad, f.ModMismatch ? PanelActions.Host : start, _outcomeTitle, _outcomeHelp);
                    v.BannerSeconds = 20f;
                    break;
            }
            if (f.Role == PanelRole.Host) { v.StopLabel = "Stop hosting"; }
            return v;
        }

        private PanelPhase PhaseOf(PanelFacts f)
        {
            if (f.NoTransport) { return PanelPhase.Unavailable; }
            if (f.Role == PanelRole.None && _outcome == PanelPhase.HostEnding) { ClearOutcome(); } // the stop is done
            if (f.Role == PanelRole.Host)
            {
                if (_outcome == PanelPhase.HostEnding) { return PanelPhase.HostEnding; }
                if (!f.HasGuest) { return f.OnMap ? PanelPhase.HostWaiting : PanelPhase.HostNoMap; }
                if (f.HostSending) { return PanelPhase.HostSending; }
                if (!f.OnMap && !(f.InBattle && f.SilentSeconds >= SilentLimit)) { return PanelPhase.HostAway; }
                if (f.SilentSeconds >= SilentLimit) { return PanelPhase.NoAnswer; }
                return _guestHasMap ? PanelPhase.HostLive : PanelPhase.HostGuestNoMap;
            }
            if (f.Role == PanelRole.Guest)
            {
                if (f.Linked && f.GuestStatus == "in-session") { return InSession(f); }
                if (f.Linked && _refusal == HelloRejectReason.NotOnStrategy) { return PanelPhase.WaitingForMap; }
                if (f.Retry != null) { return PanelPhase.Retrying; }
                if (f.Linked && _refusal != HelloRejectReason.None) { return PanelPhase.Refused; }
                if (f.Linked) { return f.GuestStatus == "joining" ? PanelPhase.Asking : PanelPhase.NoReply; }
                if (f.Dialling) { return PanelPhase.Connecting; }
            }
            if (_outcome != PanelPhase.NotConnected) { return _outcome; }
            return f.ModMismatch ? PanelPhase.CannotJoin : PanelPhase.NotConnected;
        }

        private PanelPhase InSession(PanelFacts f)
        {
            if (f.Map == GuestMap.Receiving) { return _hadMap ? PanelPhase.CatchingUp : PanelPhase.Downloading; }
            if (f.Map == GuestMap.Loading) { return _hadMap ? PanelPhase.CatchingUp : PanelPhase.Loading; }
            if (f.ReloadAsked && !HostBusy) { return _hadMap ? PanelPhase.CatchingUp : PanelPhase.Preparing; }
            if (f.Map == GuestMap.Gone)
            {
                return f.SaveRefused ? PanelPhase.SaveRefused : _leftMap ? PanelPhase.MapGone : PanelPhase.LoadFailed;
            }
            // A game that loads says nothing for a while, and that is no fault.
            if (HostLoading || (HostBusy && !(f.InBattle && f.SilentSeconds >= SilentLimit))) { return PanelPhase.HostBusy; }
            if (f.Map == GuestMap.Off) { return PanelPhase.Preparing; }
            return f.SilentSeconds >= SilentLimit ? PanelPhase.NoAnswer : PanelPhase.Live;
        }

        private static void Set(ref PanelView v, PanelTone tone, PanelActions actions, string title, string help)
        {
            v.Tone = tone;
            v.Actions = actions;
            v.Title = title;
            v.Help = help;
        }

        private static string Percent(float part)
        {
            return part < 0f ? "..." : ": " + (int)(Math.Min(1f, part) * 100f) + "%";
        }
    }
}
