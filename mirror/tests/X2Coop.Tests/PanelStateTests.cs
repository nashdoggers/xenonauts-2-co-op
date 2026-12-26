using System;
using Xunit;
using X2Coop.Net;
using X2Coop.UI;

namespace X2Coop.Tests
{
    /// <summary>
    /// What the co-op panel tells the player in every state, which buttons it offers, and the check
    /// of the typed address. CoopPanelState and CoopPanelText are game-free, so they run here.
    /// </summary>
    public class PanelStateTests
    {
        private const PanelActions Start = PanelActions.Host | PanelActions.Join;

        private static PanelFacts Idle() { return new PanelFacts { Download = -1f }; }

        private static PanelFacts Hosting(bool guest = false, bool onMap = true, bool sending = false, int silent = 0)
        {
            return new PanelFacts
            {
                Role = PanelRole.Host, Port = 27960, OnMap = onMap, HasGuest = guest,
                HostSending = sending, SilentSeconds = silent, Download = -1f,
            };
        }

        private static PanelFacts Guest(string status, GuestMap map = GuestMap.Off, float download = -1f, int silent = 0, bool asked = false)
        {
            return new PanelFacts
            {
                Role = PanelRole.Guest, Linked = true, GuestStatus = status, Map = map,
                Download = download, SilentSeconds = silent, ReloadAsked = asked,
            };
        }

        private static CoopPanelState Joined(bool live = true)
        {
            var s = new CoopPanelState();
            s.NoteStarting();
            s.NoteConnected();
            s.NoteHelloAck(true, HelloRejectReason.None, string.Empty);
            if (live) { s.NoteSaveOfferReceived(); s.NoteSaveLoaded(); }
            return s;
        }

        private static void Check(PanelView v, PanelPhase phase, string title, PanelActions actions)
        {
            Assert.Equal(phase, v.Phase);
            Assert.Equal(title, v.Title);
            Assert.Equal(actions, v.Actions);
        }

        // ---- not connected ----

        [Fact]
        public void Fresh_SaysNotConnected_AndOffersHostAndJoin()
        {
            PanelView v = new CoopPanelState().Describe(Idle());
            Check(v, PanelPhase.NotConnected, "Not connected.", Start);
            Assert.True(v.Progress < 0f);
            Assert.True(v.BannerSeconds == 0f);
        }

        [Fact]
        public void NoNetwork_OffersNothing()
        {
            var f = Idle();
            f.NoTransport = true;
            Check(new CoopPanelState().Describe(f), PanelPhase.Unavailable, "Co-op could not start.", PanelActions.None);
        }

        [Fact]
        public void ModMismatch_CanOnlyHost()
        {
            var f = Idle();
            f.ModMismatch = true;
            Check(new CoopPanelState().Describe(f), PanelPhase.CannotJoin, "You cannot join a game.", PanelActions.Host);
        }

        // ---- host ----

        [Fact]
        public void Host_Waiting_NamesThePort()
        {
            var s = new CoopPanelState();
            Check(s.Describe(Hosting()), PanelPhase.HostWaiting, "Waiting for a friend on port 27960.", PanelActions.Stop);
            Check(s.Describe(Hosting(onMap: false)), PanelPhase.HostNoMap,
                "Hosting on port 27960. Now open your campaign.", PanelActions.Stop);
            Assert.Equal("Stop hosting", s.Describe(Hosting()).StopLabel);
        }

        [Fact]
        public void Host_AloneInABattle_IsNotSentToOpenACampaign()
        {
            PanelFacts f = Hosting(onMap: false);
            f.BattleOpen = f.BattleJoin = true;
            PanelView v = new CoopPanelState().Describe(f);
            Check(v, PanelPhase.HostNoMap, "Hosting on port 27960. You are in a battle.", PanelActions.Stop);
            Assert.Contains("can join this battle", v.Help);
            f.BattleJoin = false;
            Assert.Contains("back on the world map", new CoopPanelState().Describe(f).Help);
        }

        [Fact]
        public void Host_ThroughAWholeSession()
        {
            var s = new CoopPanelState();
            s.NoteGuestJoined();
            PanelView v = s.Describe(Hosting(guest: true, sending: true));
            Check(v, PanelPhase.HostSending, "Your friend is loading. Your clock is paused.", PanelActions.Stop);
            Assert.True(v.BannerSeconds < 0f); // the host must be able to see why the clock stands still
            s.NoteGuestMap(true);
            Check(s.Describe(Hosting(guest: true)), PanelPhase.HostLive, "Your friend is connected.", PanelActions.Stop);
            Check(s.Describe(Hosting(guest: true, onMap: false)), PanelPhase.HostAway, "Your friend is waiting for you.", PanelActions.Stop);
            Check(s.Describe(Hosting(guest: true, silent: 9)), PanelPhase.NoAnswer,
                "No answer from your friend for 9 seconds.", PanelActions.Stop);
            s.NoteSessionNotice(SessionNoticeKind.GuestMirrorLost);
            Check(s.Describe(Hosting(guest: true)), PanelPhase.HostGuestNoMap,
                "Your friend is connected but has no map.", PanelActions.Stop);
        }

        [Fact]
        public void Host_TellsWhyTheGuestIsGone()
        {
            var s = new CoopPanelState();
            s.NoteGuestGone("RemoteConnectionClose");
            Assert.Equal("Your friend left.", s.Note);
            s.NoteGuestGone("Timeout");
            Assert.Equal("The connection to your friend was lost. They can join again.", s.Note);
            s.NoteGuestGone("DisconnectPeerCalled"); // the host dropped a guest that never finished loading
            Assert.Contains("took too long to load", s.Note);
            Assert.Equal(PanelPhase.HostWaiting, s.Describe(Hosting()).Phase);
            s.NoteGuestJoined();
            Assert.Null(s.Note);
        }

        [Fact]
        public void Host_SeesThatSomeoneWasRefused()
        {
            var s = new CoopPanelState();
            s.NoteGuestRefused(HelloRejectReason.NotOnStrategy);
            Assert.Equal("Your friend wants to join. They get in once you are on the world map.", s.Note);
            Assert.True(s.NoteIsProblem);
            s.NoteGuestRefused(HelloRejectReason.PackMismatch);
            Assert.Contains("same mods", s.Note);
            s.NoteGuestRefused(HelloRejectReason.VersionMismatch);
            Assert.Contains("versions differ", s.Note);
        }

        [Fact]
        public void Host_PortTaken_SaysSo_UntilTheNextTry()
        {
            var s = new CoopPanelState();
            s.NoteStarting();
            s.NoteHostFailed(27960);
            PanelView v = s.Describe(Idle());
            Check(v, PanelPhase.HostFailed, "Could not open port 27960.", Start);
            Assert.Contains("press Host again", v.Help);
            s.NoteStarting();
            Assert.Equal(PanelPhase.HostWaiting, s.Describe(Hosting()).Phase);
        }

        [Fact]
        public void Host_Ending_ThenBackToNotConnected()
        {
            var s = new CoopPanelState();
            s.NoteStopped();
            s.NoteHostEnding();
            Check(s.Describe(Hosting(guest: true)), PanelPhase.HostEnding, "Ending the session...", PanelActions.None);
            Assert.Equal(PanelPhase.NotConnected, s.Describe(Idle()).Phase);
            Assert.Equal(PanelPhase.HostWaiting, s.Describe(Hosting()).Phase); // hosting again is not "ending"
        }

        // ---- joining ----

        [Fact]
        public void Dialling_IsNeverIdle()
        {
            var s = new CoopPanelState();
            s.NoteStarting();
            var f = new PanelFacts { Role = PanelRole.Guest, Dialling = true, GuestStatus = "idle", Download = -1f };
            PanelView v = s.Describe(f);
            Check(v, PanelPhase.Connecting, "Connecting to your friend...", PanelActions.Stop);
            Assert.Equal("Cancel", v.StopLabel);
        }

        [Fact]
        public void DialFailed_SaysWhatToCheck_EvenThoughTheSocketIsStillOpen()
        {
            var s = new CoopPanelState();
            s.NoteStarting();
            s.NoteDisconnected("ConnectionFailed");
            var f = new PanelFacts { Role = PanelRole.Guest, GuestStatus = "idle", Download = -1f };
            PanelView v = s.Describe(f);
            Check(v, PanelPhase.DialFailed, "Could not reach your friend.", Start);
            Assert.Contains("pressed Host", v.Help);
        }

        [Fact]
        public void DialFailed_HasItsOwnTextPerReason()
        {
            string[] reasons = { "ConnectionRejected", "UnknownHost", "NetworkUnreachable", "RemoteConnectionClose", "DisconnectPeerCalled", "ConnectionFailed" };
            for (int i = 0; i < reasons.Length; i++)
            {
                for (int j = i + 1; j < reasons.Length; j++) { Assert.NotEqual(DialText(reasons[i]), DialText(reasons[j])); }
            }
            Assert.Equal(DialText("HostUnreachable"), DialText("NetworkUnreachable"));
            Assert.Equal(DialText("ConnectionFailed"), DialText(null));
        }

        private static string DialText(string reason)
        {
            var s = new CoopPanelState();
            s.NoteDisconnected(reason);
            return s.Describe(Idle()).Title;
        }

        [Fact]
        public void Asking_ThenNoReply_OffersTryAgain()
        {
            var s = new CoopPanelState();
            s.NoteConnected();
            Check(s.Describe(Guest("joining")), PanelPhase.Asking, "Connected. Asking to join...", PanelActions.Stop);
            Check(s.Describe(Guest("idle")), PanelPhase.NoReply, "Your friend's game does not answer.",
                PanelActions.AskAgain | PanelActions.Stop);
        }

        [Fact]
        public void HostNotOnMap_WaitsInsteadOfFailing()
        {
            var s = new CoopPanelState();
            s.NoteConnected();
            s.NoteHelloAck(false, HelloRejectReason.NotOnStrategy, "host is not on the Strategy screen");
            Check(s.Describe(Guest("rejected")), PanelPhase.WaitingForMap, "Your friend is not on the world map yet.", PanelActions.Stop);
            // The panel asks again by itself; the text must not flicker while it does.
            Assert.Equal(PanelPhase.WaitingForMap, s.Describe(Guest("joining")).Phase);
            s.NoteHelloAck(true, HelloRejectReason.None, null);
            Assert.Equal(PanelPhase.Preparing, s.Describe(Guest("in-session")).Phase);
            Assert.Null(s.LastReject);
        }

        private static PanelView Refused(HelloRejectReason reason, string detail)
        {
            var s = new CoopPanelState();
            s.NoteConnected();
            s.NoteHelloAck(false, reason, detail);
            Assert.Equal(string.IsNullOrEmpty(detail) ? reason.ToString() : detail, s.LastReject);
            PanelView v = s.Describe(Guest("rejected"));
            Assert.Equal(PanelPhase.Refused, v.Phase);
            Assert.Equal(PanelActions.AskAgain | PanelActions.Stop, v.Actions);
            return v;
        }

        [Fact]
        public void Refused_Versions_NamesBoth_FromTheRealComparer()
        {
            var host = new HelloMsg { ProtocolVersion = 1, ModVersion = "0.3", GameVersion = "7.29.0" };
            var guest = new HelloMsg { ProtocolVersion = 1, ModVersion = "0.2", GameVersion = "7.29.0" };
            string detail;
            HelloRejectReason why = Session.SessionParity.Compare(host, guest, out detail);
            PanelView v = Refused(why, detail);
            Assert.Equal("You have different versions of the co-op mod.", v.Title);
            Assert.Equal("You have 0.2, your friend has 0.3. Install the same version on both PCs.", v.Help);

            guest.ModVersion = "0.3";
            guest.GameVersion = "7.28.0";
            why = Session.SessionParity.Compare(host, guest, out detail);
            v = Refused(why, detail);
            Assert.Equal("You have different versions of Xenonauts 2.", v.Title);
            Assert.Equal("You have 7.28.0, your friend has 7.29.0. Update both games.", v.Help);

            v = Refused(HelloRejectReason.VersionMismatch, "commit client abc != def");
            Assert.Equal("Your game or mod does not match your friend's.", v.Title);
        }

        [Fact]
        public void Refused_Mods_SaysWhoHasMore_FromTheRealComparer()
        {
            var a = new PackStamp { Uid = "a", Version = "1" };
            var b = new PackStamp { Uid = "b", Version = "1" };
            string both = Session.SessionParity.ComparePacks(new[] { a }, new[] { b });
            string hostMore = Session.SessionParity.ComparePacks(new[] { a, b }, new[] { a });
            string guestMore = Session.SessionParity.ComparePacks(new[] { a }, new[] { a, b });
            Assert.True(Refused(HelloRejectReason.PackMismatch, both).Help.StartsWith("Switch on the same mods"));
            Assert.True(Refused(HelloRejectReason.PackMismatch, hostMore).Help.StartsWith("Your friend has a mod"));
            Assert.True(Refused(HelloRejectReason.PackMismatch, guestMore).Help.StartsWith("You have a mod"));
        }

        [Fact]
        public void Refused_Full_ExplainsTheWaitAfterALostConnection()
        {
            PanelView v = Refused(HelloRejectReason.SessionFull, "");
            Assert.Equal("Another player is already in this game.", v.Title);
            Assert.Contains("30 seconds", v.Help);
        }

        // ---- in a session ----

        [Fact]
        public void FirstJoin_GoesThroughDownloadLoadLive()
        {
            CoopPanelState s = Joined(live: false);
            Check(s.Describe(Guest("in-session")), PanelPhase.Preparing, "You are in. Waiting for the campaign...", PanelActions.Stop);
            s.NoteSaveOfferReceived();
            PanelView v = s.Describe(Guest("in-session", GuestMap.Receiving, 0.426f));
            Check(v, PanelPhase.Downloading, "Downloading the campaign: 42%", PanelActions.Stop);
            Assert.Equal(0.426f, v.Progress);
            // Everything is here, but the game cannot load yet.
            v = s.Describe(Guest("in-session", GuestMap.Receiving));
            Assert.Equal("Downloading the campaign...", v.Title);
            Assert.True(v.Progress < 0f);
            Check(s.Describe(Guest("in-session", GuestMap.Loading)), PanelPhase.Loading, "Loading the campaign...", PanelActions.Stop);
            s.NoteSaveLoaded();
            v = s.Describe(Guest("in-session", GuestMap.Live));
            Check(v, PanelPhase.Live, "Watching live.", PanelActions.Stop | PanelActions.Reload);
            Assert.True(v.BannerSeconds > 0f); // short, not over the map for the whole evening
        }

        [Fact]
        public void HostAway_ShowsBusy_ThenCatchingUp_ThenLive()
        {
            CoopPanelState s = Joined();
            s.NoteSessionNotice(SessionNoticeKind.HostLeftStrategy);
            Check(s.Describe(Guest("in-session", GuestMap.Live, silent: 20)), PanelPhase.HostBusy,
                "Your friend is in a battle or a menu.", PanelActions.Stop);
            s.NoteSessionNotice(SessionNoticeKind.HostReturned);
            Check(s.Describe(Guest("in-session", GuestMap.Live, asked: true)), PanelPhase.CatchingUp,
                "Catching up with your friend...", PanelActions.Stop);
            s.NoteSaveOfferReceived();
            Assert.Equal("Catching up with your friend: 50%", s.Describe(Guest("in-session", GuestMap.Receiving, 0.5f)).Title);
            Assert.Equal(PanelPhase.CatchingUp, s.Describe(Guest("in-session", GuestMap.Loading)).Phase);
            s.NoteSaveLoaded();
            Assert.Equal(PanelPhase.Live, s.Describe(Guest("in-session", GuestMap.Live)).Phase);
        }

        [Fact]
        public void HostsAirCombat_IsToldWhileItLasts_AndHowItEnded()
        {
            CoopPanelState s = Joined();
            s.NoteSaveLoaded();
            PanelFacts f = Guest("in-session", GuestMap.Live);
            f.AirCombat = "Host is in air combat";
            PanelView v = s.Describe(f);
            Check(v, PanelPhase.Live, "Host is in air combat", PanelActions.Stop | PanelActions.Reload);
            Assert.True(v.BannerSeconds < 0f); // stays up as long as the map stands still
            f.AirCombat = "Air combat over: UFO destroyed";
            Assert.Equal("Air combat over: UFO destroyed", s.Describe(f).Title);
            f.SilentSeconds = 60;
            Assert.Equal(PanelPhase.NoAnswer, s.Describe(f).Phase);
            Assert.Equal("Watching live.", s.Describe(Guest("in-session", GuestMap.Live)).Title);
        }

        [Fact]
        public void InTheSameBattle_SaysSo_AndNoticesSilence()
        {
            CoopPanelState s = Joined();
            s.NoteSessionNotice(SessionNoticeKind.HostLeftStrategy);
            PanelFacts f = Guest("in-session", GuestMap.Live);
            f.InBattle = true;
            Check(s.Describe(f), PanelPhase.HostBusy, "In the battle with your friend.", PanelActions.Stop);
            f.SilentSeconds = 60;
            Assert.Equal(PanelPhase.NoAnswer, s.Describe(f).Phase);
        }

        [Fact]
        public void HostStopsSharingTheBattle_TheGuestIsNotToldThatItIsLive()
        {
            CoopPanelState s = Joined();
            s.NoteSessionNotice(SessionNoticeKind.HostLeftStrategy);
            s.NoteHostPlace(HostPlace.Battle);
            PanelFacts f = Guest("in-session", GuestMap.Live); // InBattle is off once nothing of the battle comes any more
            f.SilentSeconds = 60;
            PanelView v = s.Describe(f);
            Check(v, PanelPhase.HostBusy, "Your friend is in the mission.", PanelActions.Stop);
            Assert.False(v.Help.Contains("as it happens"));
        }

        [Fact]
        public void InTheSameBattle_TheHelpNamesOnlyWhatIsThere()
        {
            CoopPanelState guest = Joined(), host = new CoopPanelState();
            guest.NoteSessionNotice(SessionNoticeKind.HostLeftStrategy);
            PanelFacts g = Guest("in-session", GuestMap.Live), h = Hosting(guest: true, onMap: false);
            g.InBattle = h.InBattle = true;
            Assert.False(guest.Describe(g).Help.Contains("which soldiers are yours")); // a guest who only watches has no such line
            Assert.False(host.Describe(h).Help.Contains("choose which soldiers"));     // nor the host such a list
            g.Commands = h.Commands = true;
            Assert.Contains("which soldiers are yours", guest.Describe(g).Help);
            Assert.Contains("choose which soldiers", host.Describe(h).Help);
        }

        [Fact]
        public void HostGoesToAMissionAndBack_TheGuestReadsWhereTheyAre()
        {
            CoopPanelState s = Joined();
            PanelFacts map = Guest("in-session", GuestMap.Live), battle = map;
            battle.InBattle = true;
            s.NoteHostPlace(HostPlace.Map);
            Assert.Equal(PanelPhase.Live, s.Describe(map).Phase);

            s.NoteHostPlace(HostPlace.LoadingMission); // told before the map closes
            Check(s.Describe(map), PanelPhase.HostBusy, "Your friend is loading a mission.", PanelActions.Stop);
            s.NoteSessionNotice(SessionNoticeKind.HostLeftStrategy);
            PanelView v = s.Describe(map);
            Check(v, PanelPhase.HostBusy, "Your friend is loading a mission.", PanelActions.Stop);
            Assert.True(v.BannerSeconds < 0f); // as long as it lasts

            s.NoteHostPlace(HostPlace.Battle);
            Check(s.Describe(battle), PanelPhase.HostBusy, "In the battle with your friend.", PanelActions.Stop);
            Assert.False(s.HostLeavesBattle);

            s.NoteHostPlace(HostPlace.MissionOver);
            v = s.Describe(battle);
            Check(v, PanelPhase.HostBusy, "The mission is over. Your friend is on the mission complete screen.", PanelActions.Stop);
            Assert.True(v.BannerSeconds < 0f && s.HostLeavesBattle);
            battle.SilentSeconds = 60;
            Assert.Equal(PanelPhase.NoAnswer, s.Describe(battle).Phase);

            s.NoteHostPlace(HostPlace.LoadingMap); // a loading game is silent, and that is no fault
            Check(s.Describe(battle), PanelPhase.HostBusy, "Your friend is loading the world map.", PanelActions.Stop);
            battle.SilentSeconds = 0;
            s.NoteHostPlace(HostPlace.Map);
            Check(s.Describe(battle), PanelPhase.HostBusy, "Your friend is back on the world map. You are next.", PanelActions.Stop);
            s.NoteSessionNotice(SessionNoticeKind.HostReturned);
            Assert.Equal(PanelPhase.CatchingUp, s.Describe(Guest("in-session", GuestMap.Live, asked: true)).Phase);
        }

        [Fact]
        public void LeavingTheMap_ForgetsThatTheHostWasOnIt()
        {
            CoopPanelState s = Joined();
            s.NoteHostPlace(HostPlace.Map);
            s.NoteSessionNotice(SessionNoticeKind.HostLeftStrategy);
            Assert.Equal("Your friend is in a battle or a menu.", s.Describe(Guest("in-session", GuestMap.Live)).Title);
        }

        [Fact]
        public void HostInTheSameBattle_SaysSo_AndNoticesSilence()
        {
            var s = new CoopPanelState();
            PanelFacts f = Hosting(guest: true, onMap: false);
            f.InBattle = true;
            Check(s.Describe(f), PanelPhase.HostAway, "In the battle with your friend.", PanelActions.Stop);
            f.SilentSeconds = 60;
            Assert.Equal(PanelPhase.NoAnswer, s.Describe(f).Phase);
        }

        [Fact]
        public void HostInABattleTheFriendDoesNotSee_IsTold()
        {
            var s = new CoopPanelState();
            s.NoteGuestMap(true);
            s.NoteSessionNotice(SessionNoticeKind.GuestMirrorLost); // the friend quit to the menu from inside the battle
            PanelFacts f = Hosting(guest: true, onMap: false);
            f.BattleAlone = true;
            PanelView v = s.Describe(f);
            Check(v, PanelPhase.HostAway, "Your friend is not in this battle.", PanelActions.Stop);
            Assert.Contains("all soldiers", v.Help);
            f.BattleAlone = false; // a new copy is on its way
            f.HostSending = true;
            Assert.Equal(PanelPhase.HostSending, s.Describe(f).Phase);
            f.HostSending = false;
            f.InBattle = true;
            Assert.Equal("In the battle with your friend.", s.Describe(f).Title);
        }

        [Fact]
        public void HostInABattle_WhileTheFriendLoadsIt_IsNotToldToWait()
        {
            var s = new CoopPanelState();
            PanelFacts f = Hosting(guest: true, onMap: false, sending: true);
            f.BattleOpen = f.BattleJoin = f.InBattle = true;
            PanelView v = s.Describe(f);
            Check(v, PanelPhase.HostSending, "Your friend is loading this battle.", PanelActions.Stop);
            Assert.False((v.Title + v.Help).Contains("paused")); // nothing in a battle is
            Assert.Equal("You can play on.", v.Help);
            Assert.True(v.BannerSeconds > 0f); // not over the battle until they are in
            f.Commands = true;
            Assert.Equal("You can play on.", s.Describe(f).Help); // allowed to command, but nobody left who could act
            f.BattleWaits = true;
            Assert.Contains("Their soldiers wait", s.Describe(f).Help);
        }

        [Fact]
        public void HostInABattleTheFriendGetsInto_IsNotSentToTheMap()
        {
            var s = new CoopPanelState();
            s.NoteGuestJoined();
            PanelFacts f = Hosting(guest: true, onMap: false);
            f.BattleOpen = f.BattleJoin = true;
            Check(s.Describe(f), PanelPhase.HostAway, "Your friend is about to join this battle.", PanelActions.Stop);
            f.BattleAgain = true; // asked for the battle again while it is on their screen
            Check(s.Describe(f), PanelPhase.HostAway, "Your friend gets a fresh copy of this battle.", PanelActions.Stop);
            f.BattleJoin = f.BattleAgain = false; // the mission is over, or the friend may not watch
            Check(s.Describe(f), PanelPhase.HostAway, "Your friend is waiting for you.", PanelActions.Stop);
            f.BattleJoin = f.BattleAlone = true;
            Assert.Equal("Your friend is not in this battle.", s.Describe(f).Title);
        }

        [Fact]
        public void BattleThatFailedToLoad_IsNoReasonToRestartTheGames()
        {
            CoopPanelState s = Joined();
            s.NoteSessionNotice(SessionNoticeKind.HostLeftStrategy);
            PanelView v = s.Describe(Guest("in-session", GuestMap.Gone));
            Check(v, PanelPhase.LoadFailed, "The campaign could not be loaded.", PanelActions.Stop | PanelActions.Reload);
            Assert.Contains("the map comes back when your friend is on it", v.Help);
            s.NoteSessionNotice(SessionNoticeKind.HostReturned);
            Assert.Contains("restart the game", s.Describe(Guest("in-session", GuestMap.Gone)).Help);
        }

        [Fact]
        public void HostLeavesBeforeAnsweringAReload_ShowsBusy()
        {
            CoopPanelState s = Joined();
            s.NoteResyncReqSent();
            Assert.Equal(PanelPhase.CatchingUp, s.Describe(Guest("in-session", GuestMap.Live, asked: true)).Phase);
            s.NoteSessionNotice(SessionNoticeKind.HostLeftStrategy);
            s.NoteResyncDropped();
            Assert.Equal(PanelPhase.HostBusy, s.Describe(Guest("in-session", GuestMap.Live, asked: true)).Phase);
        }

        [Fact]
        public void Silence_IsReportedOnlyAfterAWhile()
        {
            CoopPanelState s = Joined();
            Assert.Equal(PanelPhase.Live, s.Describe(Guest("in-session", GuestMap.Live, silent: CoopPanelState.SilentLimit - 1)).Phase);
            Check(s.Describe(Guest("in-session", GuestMap.Live, silent: 8)), PanelPhase.NoAnswer,
                "No answer from your friend for 8 seconds.", PanelActions.Stop | PanelActions.Reload);
        }

        [Fact]
        public void MapGone_TellsLeavingFromAFailedLoad_AndOffersReload()
        {
            CoopPanelState s = Joined();
            s.NoteMirrorLost();
            Check(s.Describe(Guest("in-session", GuestMap.Gone)), PanelPhase.MapGone, "You left the shared map.",
                PanelActions.Stop | PanelActions.Reload);
            Assert.Contains("brought back when one starts", s.Describe(Guest("in-session", GuestMap.Gone)).Help); // the host's next battle does that
            s.NoteResyncReqSent();
            Assert.Equal(PanelPhase.CatchingUp, s.Describe(Guest("in-session", GuestMap.Gone, asked: true)).Phase);
            s.NoteSaveOfferReceived();
            Check(s.Describe(Guest("in-session", GuestMap.Gone)), PanelPhase.LoadFailed, "The campaign could not be loaded.",
                PanelActions.Stop | PanelActions.Reload);
        }

        [Fact]
        public void RefusedSave_SaysSo_AndOnlyThePlayerAsksAgain()
        {
            CoopPanelState s = Joined(live: false);
            PanelFacts f = Guest("in-session", GuestMap.Gone);
            f.SaveRefused = true;
            Check(s.Describe(f), PanelPhase.SaveRefused, "Your friend's campaign was not opened.",
                PanelActions.Stop | PanelActions.Reload);
            Assert.Contains("will not ask for it again by itself", s.Describe(f).Help);
            f.ReloadAsked = true; // the player pressed Reload map
            Assert.Equal(PanelPhase.Preparing, s.Describe(f).Phase);
        }

        [Fact]
        public void CampaignOver_KeepsItsText_WhenTheConnectionCloses()
        {
            CoopPanelState s = Joined();
            s.NoteCampaignOver(false);
            s.NoteDisconnected("DisconnectPeerCalled");
            PanelView v = s.Describe(new PanelFacts());
            Assert.Equal(PanelPhase.Ended, v.Phase);
            Assert.Equal("The campaign is lost.", v.Title);
            s.NoteStarting();
            Assert.Equal(PanelPhase.NotConnected, s.Describe(new PanelFacts()).Phase);
        }

        // ---- endings ----

        [Fact]
        public void HostEnded_SurvivesTheDisconnectBehindIt_UntilTheNextTry()
        {
            CoopPanelState s = Joined();
            s.NoteSessionNotice(SessionNoticeKind.HostEnded);
            s.NoteDisconnected("DisconnectPeerCalled");
            PanelView v = s.Describe(new PanelFacts { Role = PanelRole.Guest, GuestStatus = "idle", Download = -1f });
            Check(v, PanelPhase.Ended, "Your friend's game ended the session.", Start);
            Assert.Contains("hosting again", v.Help);
            Assert.True(v.BannerSeconds > 0f);
            s.NoteStarting();
            Assert.Equal(PanelPhase.NotConnected, s.Describe(Idle()).Phase);
        }

        [Fact]
        public void HostEnded_BeforeTheMap_MentionsSlowLoading()
        {
            CoopPanelState s = Joined(live: false);
            s.NoteSessionNotice(SessionNoticeKind.HostEnded);
            s.NoteDisconnected("RemoteConnectionClose");
            Assert.Contains("took too long", s.Describe(Idle()).Help);
        }

        [Fact]
        public void Lost_ThenRetrying_ThenGivenUp()
        {
            CoopPanelState s = Joined();
            s.NoteDisconnected("Timeout");
            Check(s.Describe(Idle()), PanelPhase.Lost, "Connection lost.", Start);
            var f = new PanelFacts { Role = PanelRole.Guest, Dialling = true, Download = -1f, Retry = "Connection lost. Trying now (1 of 12)" };
            PanelView v = s.Describe(f);
            Check(v, PanelPhase.Retrying, "Connection lost. Trying now (1 of 12)", PanelActions.Stop);
            Assert.Equal("Cancel", v.StopLabel);
            s.NoteDisconnected("ConnectionFailed"); // a failed retry is not a new problem
            f.Dialling = false;
            Assert.Equal(PanelPhase.Retrying, s.Describe(f).Phase);
            f.Retry = null;
            Check(s.Describe(f), PanelPhase.Lost, "Connection lost.", Start);
        }

        [Fact]
        public void Retry_ThatWorks_IsForgotten()
        {
            CoopPanelState s = Joined();
            s.NoteDisconnected("Timeout");
            s.NoteConnected();
            var f = Guest("joining");
            f.Retry = "Connection lost. Trying now (3 of 12)";
            Assert.Equal(PanelPhase.Retrying, s.Describe(f).Phase);
            s.NoteHelloAck(true, HelloRejectReason.None, null);
            f.GuestStatus = "in-session"; // the live session wins over a retry text that is a frame late
            Assert.Equal(PanelPhase.Preparing, s.Describe(f).Phase);
            s.NoteDisconnected("RemoteConnectionClose");
            Assert.Equal("Your friend's game closed the connection.", s.Describe(Idle()).Title);
        }

        [Fact]
        public void Retry_WhileRefused_KeepsTheAdviceThatFits()
        {
            var s = new CoopPanelState();
            s.NoteConnected();
            s.NoteHelloAck(false, HelloRejectReason.NotOnStrategy, null);
            var f = Guest("rejected");
            f.Retry = "The host is not on the world map. Trying again in 3 s (1 of 60)";
            Assert.Equal(PanelPhase.WaitingForMap, s.Describe(f).Phase);
            s.NoteHelloAck(false, HelloRejectReason.SessionFull, null);
            Assert.Equal(PanelPhase.Retrying, s.Describe(f).Phase);
            f.Retry = null;
            Assert.Equal(PanelPhase.Refused, s.Describe(f).Phase);
        }

        [Fact]
        public void Stop_LeavesNothingBehind()
        {
            CoopPanelState s = Joined();
            s.NoteSessionNotice(SessionNoticeKind.HostLeftStrategy);
            s.Say("something", true);
            s.NoteStopped();
            Assert.False(s.HostBusy);
            Assert.Null(s.Note);
            Assert.Equal(PanelPhase.NotConnected, s.Describe(Idle()).Phase);
        }

        [Fact]
        public void Reset_WipesEverything_IncludingHowTheLastSessionEnded()
        {
            CoopPanelState s = Joined();
            s.NoteSessionNotice(SessionNoticeKind.HostEnded);
            s.Reset();
            Assert.Null(s.LastNotice);
            Assert.Null(s.LastReject);
            Assert.Null(s.Note);
            Assert.Equal(PanelPhase.NotConnected, s.Describe(Idle()).Phase);
        }

        // ---- every sentence ----

        [Fact]
        public void EveryState_IsAShortPlainSentence()
        {
            string[] jargon = { "mirror", "sid", "rtt", "freeze", "resync", "peer", "hello", "null", "strategy", "stream", "idle", "session id" };
            foreach (PanelView v in AllViews())
            {
                string all = " " + (v.Title + " " + v.Help).ToLowerInvariant().Replace('.', ' ').Replace(',', ' ') + " ";
                foreach (string word in jargon) { Assert.False(all.Contains(" " + word + " "), v.Phase + " says " + word); }
                Assert.True(v.Title.Length > 0 && v.Title.Length <= 60, v.Phase + " title length " + v.Title.Length);
                Assert.True((v.Help ?? "").Length <= 170, v.Phase + " help length " + (v.Help ?? "").Length);
            }
        }

        [Fact]
        public void AButtonThatATextNames_IsThere()
        {
            foreach (PanelView v in AllViews())
            {
                string all = v.Title + " " + v.Help;
                Named(v, all, "Host", PanelActions.Host);
                Named(v, all, "Join", PanelActions.Join);
                Named(v, all, "Reload map", PanelActions.Reload);
                Named(v, all, "Try again", PanelActions.AskAgain);
                foreach (string stop in new[] { "Leave", "Cancel", "Stop hosting" })
                {
                    Named(v, all, stop, PanelActions.Stop);
                    if (all.Contains("Press " + stop)) { Assert.Equal(stop, v.StopLabel); }
                }
            }
        }

        private static void Named(PanelView v, string text, string button, PanelActions action)
        {
            if (text.Contains("Press " + button)) { Assert.True((v.Actions & action) != 0, v.Phase + " has no " + button); }
        }

        private static PanelView[] AllViews()
        {
            CoopPanelState live = Joined(), first = Joined(live: false), busy = Joined(), left = Joined(), fresh = new CoopPanelState();
            busy.NoteSessionNotice(SessionNoticeKind.HostLeftStrategy);
            left.NoteMirrorLost();
            PanelFacts watch = Guest("in-session", GuestMap.Live), host = Hosting(true, false), refused = Guest("in-session", GuestMap.Gone), retry = Guest("idle");
            watch.InBattle = host.InBattle = refused.SaveRefused = true;
            PanelFacts command = watch, share = host;
            command.Commands = share.Commands = true;
            retry.Retry = "Connection to the host lost. Trying again in 5 s (2 of 60)";
            PanelFacts loads = Hosting(true, false, true), joins = Hosting(true, false), alone = joins, afresh = joins;
            loads.BattleOpen = loads.BattleWaits = joins.BattleJoin = afresh.BattleAgain = alone.BattleAlone = true;
            return new[]
            {
                fresh.Describe(loads), fresh.Describe(joins), fresh.Describe(afresh), fresh.Describe(alone), busy.Describe(Guest("in-session", GuestMap.Gone)),
                busy.Describe(watch), busy.Describe(command), fresh.Describe(host), fresh.Describe(share),
                live.Describe(refused), live.Describe(retry),
                fresh.Describe(Idle()), fresh.Describe(Hosting()), fresh.Describe(Hosting(onMap: false)),
                fresh.Describe(Hosting(true, true, true)), fresh.Describe(Hosting(true)), fresh.Describe(Hosting(true, false)),
                fresh.Describe(Guest("joining")), fresh.Describe(Guest("idle")), first.Describe(Guest("in-session")),
                first.Describe(Guest("in-session", GuestMap.Receiving, 0f)), first.Describe(Guest("in-session", GuestMap.Loading)),
                live.Describe(Guest("in-session", GuestMap.Live)), live.Describe(Guest("in-session", GuestMap.Receiving, 1f)),
                live.Describe(Guest("in-session", GuestMap.Live, silent: 9)), busy.Describe(Guest("in-session", GuestMap.Live)),
                left.Describe(Guest("in-session", GuestMap.Gone)), first.Describe(Guest("in-session", GuestMap.Gone)),
                Refused(HelloRejectReason.SessionFull, ""), Refused(HelloRejectReason.PackMismatch, "packs differ: host-only=[x@1] guest-only=[]"),
                Refused(HelloRejectReason.VersionMismatch, "protocol version 1 != 2"),
            };
        }

        // ---- the typed address ----

        private static string Problem(string typed)
        {
            string host, problem;
            int port;
            Assert.False(CoopPanelText.TryReadAddress(typed, 27960, out host, out port, out problem), typed);
            Assert.Null(host);
            Assert.True(!string.IsNullOrEmpty(problem));
            return problem;
        }

        private static string Good(string typed)
        {
            string host, problem;
            int port;
            Assert.True(CoopPanelText.TryReadAddress(typed, 27960, out host, out port, out problem), typed + ": " + problem);
            Assert.Null(problem);
            return host + ":" + port;
        }

        [Fact]
        public void Address_Usable()
        {
            Assert.Equal("26.1.2.3:27960", Good(" 26.1.2.3 "));
            Assert.Equal("26.1.2.3:28000", Good("26.1.2.3:28000"));
            Assert.Equal("192.168.1.20:27960", Good("192.168.001.020")); // not octal
            Assert.Equal("127.0.0.1:27960", Good("127.0.0.1"));
            Assert.Equal("localhost:27960", Good("localhost"));
            Assert.Equal("my-pc:27960", Good("my-pc"));
        }

        [Fact]
        public void Address_Empty_DoesNotDialThisPc()
        {
            Assert.Contains("Type your friend's", Problem(""));
            Assert.Contains("Type your friend's", Problem(null));
            Assert.Contains("Type your friend's", Problem("   "));
        }

        [Fact]
        public void Address_Incomplete_OrOutOfRange()
        {
            foreach (string bad in new[] { "26", "26.1", "26.1.2", "26.1.2.", "26.1.2.3.4", "26.1.2.256", "26..2.3", ".", ":27960" })
            {
                Assert.Contains("not complete", Problem(bad));
            }
        }

        [Fact]
        public void Address_WrongKind()
        {
            Assert.Contains("26.", Problem("8.8.8.8"));
            Assert.Contains("home network", Problem("8.8.8.8"));
            Assert.Contains("does not belong", Problem("26.1.2.3 28000"));
            Assert.Contains("does not belong", Problem("http//26.1.2.3"));
            Assert.Contains("four numbers", Problem("fe80::1"));
        }

        [Fact]
        public void Address_BadPort()
        {
            foreach (string bad in new[] { "26.1.2.3:", "26.1.2.3:0", "26.1.2.3:65536", "26.1.2.3:abc", "26.1.2.3:-1" })
            {
                Assert.Contains("port number", Problem(bad));
            }
        }

        [Fact]
        public void Address_IsNeverRepeatedInTheMessage()
        {
            foreach (string bad in new[] { "77.66.55.44", "26.99.88", "26.99.88.77:x", "26.99.88.77 x" })
            {
                string p = Problem(bad);
                Assert.False(p.Contains("99") || p.Contains("88") || p.Contains("77"), p);
            }
        }
    }
}
