// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Diagnostics;
using System.Security.Cryptography;
using FlyingWormConsole3.LiteNetLib;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Runtime;

namespace X2Coop.Session
{
    /// <summary>
    /// Guest: keeps trying after a join that found no host and after an unexpected loss. The panel
    /// shows the countdown and Stop cancels it. While it waits, the last map stays on screen,
    /// frozen and read-only (SaveReceiver.HoldForRejoin). <see cref="RejoinPlan"/> has the rules.
    /// </summary>
    internal static class Rejoin
    {
        private static readonly RejoinPlan _plan = new RejoinPlan();
        private static readonly Stopwatch _clock = Stopwatch.StartNew();
        private static readonly Guid _token = NewToken();
        private static string _lastWord; // why we stopped trying

        internal static bool Busy { get { return _plan.Busy; } }
        internal static bool Shown { get { return _plan.Shown; } }
        internal static int Tries { get { return _plan.Tries; } }

        /// <summary>Text for the banner and the strip, or null.</summary>
        internal static string Text
        {
            get
            {
                if (!_plan.Shown) { return _plan.Busy ? null : _lastWord; }
                return _plan.Why + (_plan.Waiting
                    ? ". Trying again in " + _plan.SecondsLeft(_clock.ElapsedMilliseconds) + " s ("
                        + (_plan.Tries + 1)
                    : ". Trying now (" + _plan.Tries) + " of " + RejoinPlan.MaxTries + ")";
            }
        }

        /// <summary>
        /// The link to the host is gone, or a dial failed. True = another try is planned and the
        /// mirror stays up for it; false = this is the end of the session.
        /// </summary>
        internal static bool OnLost(bool wasInSession, string reason)
        {
            if (!RejoinPlan.WorthRetrying(reason)
                && !(wasInSession && reason == "RemoteConnectionClose" && _plan.ClosedMidSession()))
            {
                _lastWord = reason == "ConnectionRejected"
                    ? "The host refused the connection. Check that both PCs have the same mod version"
                    : reason == "RemoteConnectionClose" ? "The host closed the connection" : null;
                return false;
            }
            if (wasInSession && _plan.Current != RejoinPlan.Goal.Return
                && MirrorState.Mode == MirrorMode.Detached && SaveReceiver.OldCopy == null)
            {
                return false; // the player had already left the host's map
            }
            return Plan(wasInSession ? RejoinPlan.Goal.Return : RejoinPlan.Goal.FindHost, RejoinPlan.Step.Dial,
                wasInSession || _plan.Current == RejoinPlan.Goal.Return
                    ? "Connection to the host lost" : "No answer from the host");
        }

        /// <summary>The host answered "no". True = ask again later.</summary>
        internal static bool OnRejected(HelloRejectReason reason)
        {
            if (reason == HelloRejectReason.VersionMismatch || reason == HelloRejectReason.PackMismatch)
            {
                Stop("the two games differ");
                return false;
            }
            if (reason == HelloRejectReason.NotOnStrategy) { _plan.HostIsAway(); }
            return Plan(RejoinPlan.Goal.FindHost, RejoinPlan.Step.Hello, reason == HelloRejectReason.SessionFull
                ? "The host already has a guest" : "The host is not on the world map");
        }

        /// <summary>Connected, but no answer to our Hello: the host is probably busy loading.</summary>
        internal static bool OnNoAnswer()
        {
            return Plan(RejoinPlan.Goal.FindHost, RejoinPlan.Step.Hello, "The host is not answering yet");
        }

        internal static void OnAccepted() { _lastWord = null; _plan.Accepted(); }

        internal static void OnMirrorActive()
        {
            if (!_plan.Busy) { return; }
            Log.Info("rejoin: in the host's game after " + _plan.Tries + " tries");
            _plan.Clear();
        }

        internal static void Stop(string why)
        {
            if (!_plan.Busy) { return; }
            Log.Info("rejoin: stopped after " + _plan.Tries + " tries (" + why + ")");
            _plan.Clear();
        }

        private static bool Plan(RejoinPlan.Goal goal, RejoinPlan.Step next, string why)
        {
            if (_plan.Fail(goal, next, why, _clock.ElapsedMilliseconds))
            {
                _lastWord = null;
                Log.Info("rejoin: " + Text);
                return true;
            }
            _lastWord = why + ". Press Join to try again";
            Log.Warn("rejoin: gave up after " + RejoinPlan.MaxTries + " tries");
            return false;
        }

        /// <summary>SessionClient.Tick. False = gave up, so the caller ends the session.</summary>
        internal static bool Tick(NetTransport t)
        {
            if (t == null || t.CurrentRole != NetTransport.Role.Guest || !t.IsRunning)
            {
                _lastWord = null;
                return true;
            }
            RejoinPlan.Step step = _plan.TakeDue(_clock.ElapsedMilliseconds);
            if (step == RejoinPlan.Step.None) { return true; }
            Log.Info("rejoin: try " + _plan.Tries + " of " + RejoinPlan.MaxTries + " (" + step + ")");
            if (step == RejoinPlan.Step.Hello && t.ServerPeerId >= 0 && t.IsConnected(t.ServerPeerId))
            {
                SessionClient.SendHello();
                return true;
            }
            // A dial by the Join button may be under way already; its result comes back here too.
            return t.ServerPeerId >= 0 || t.Redial() >= 0 || OnLost(false, "ConnectionFailed");
        }

        /// <summary>Goes out just before Hello on the same ordered channel.</summary>
        internal static void SendClaim(NetTransport t)
        {
            if (DebugSettings.GetInt("noSeatClaim", 0) != 0) { return; }
            byte[] wire = MsgCodec.Encode(new SeatClaimMsg { SessionId = Guid.Empty, Token = _token });
            if (wire != null)
            {
                t.Send(t.ServerPeerId, MsgCodec.ChannelFor(MsgType.SeatClaim), wire, 0, wire.Length,
                    DeliveryMethod.ReliableOrdered);
            }
        }

        private static Guid NewToken()
        {
            var b = new byte[16];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) { rng.GetBytes(b); }
            return new Guid(b);
        }
    }
}
