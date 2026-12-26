using System;
using X2Coop.Net;

namespace X2Coop.Orders
{
    internal enum TimeAction : byte { Pause = 1, Resume = 2, Speed = 3 }

    /// <summary>The host's setting: what the guest may do to the shared clock.</summary>
    internal enum TimeRule : byte { HostOnly = 0, GuestPauses = 1, Either = 2 }

    [Flags]
    internal enum PausedBy : byte { None = 0, Host = 1, Guest = 2 }

    internal enum TimeAnswer : byte
    {
        Done = 1,
        NotAllowed = 2, // the host's setting keeps this for the host
        Stopped = 3,    // a host screen, popup or air battle already holds the clock
        Syncing = 4,    // the guest is being sent the campaign
        Away = 5,       // the host is not on the world map
        TooFast = 6,
        Failed = 7,
    }

    /// <summary>G->H: one press of pause, go on, or a speed button.</summary>
    internal sealed class TimeRequestMsg : NetMessage
    {
        public int Seq;
        public TimeAction Action;
        public byte Speed; // 0-3, used by Speed only

        public override MsgType Type => MsgType.TimeRequest;

        internal override bool WriteBody(MsgWriter w)
        {
            w.Put(Seq);
            w.Put((byte)Action);
            w.Put(Speed);
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Seq = r.GetInt();
            Action = (TimeAction)r.GetByte();
            Speed = r.GetByte();
            if (Action < TimeAction.Pause || Action > TimeAction.Speed || Speed > TimeRules.TopSpeed) { r.Fail(); }
        }
    }

    /// <summary>H->G: the answer to one request.</summary>
    internal sealed class TimeReceiptMsg : NetMessage
    {
        public int Seq;
        public TimeAnswer Answer;

        public override MsgType Type => MsgType.TimeReceipt;

        internal override bool WriteBody(MsgWriter w)
        {
            w.Put(Seq);
            w.Put((byte)Answer);
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Seq = r.GetInt();
            Answer = (TimeAnswer)r.GetByte();
            if (Answer < TimeAnswer.Done || Answer > TimeAnswer.Failed) { r.Fail(); }
        }
    }

    /// <summary>H->G: how the host's clock is set, sent when it changes. The time itself still comes from the mirror.</summary>
    internal sealed class TimeStateMsg : NetMessage
    {
        public byte Speed;
        public PausedBy Holds;
        public TimeRule Rule;
        public bool Stopped; // by a host screen or popup

        public override MsgType Type => MsgType.TimeState;

        internal override bool WriteBody(MsgWriter w)
        {
            w.Put(Speed);
            w.Put((byte)Holds);
            w.Put((byte)Rule);
            w.Put(Stopped);
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Speed = r.GetByte();
            Holds = (PausedBy)r.GetByte();
            Rule = (TimeRule)r.GetByte();
            Stopped = r.GetBool();
            if (Speed > TimeRules.TopSpeed || Holds > (PausedBy.Host | PausedBy.Guest) || Rule > TimeRule.Either) { r.Fail(); }
        }
    }

    /// <summary>What the clock should do after a request.</summary>
    internal struct TimePlan
    {
        public TimeAnswer Answer;
        public PausedBy Holds;
        public int Speed;
    }

    /// <summary>Who may do what to the clock. No game types, so the offline tests run it.</summary>
    internal static class TimeRules
    {
        public const int TopSpeed = 3;

        /// <summary><paramref name="speed"/> is what the clock runs at, or goes back to when the pause ends.</summary>
        public static TimePlan Judge(TimeRule rule, PausedBy holds, int speed, TimeAction action, int asked)
        {
            var p = new TimePlan { Answer = TimeAnswer.NotAllowed, Holds = holds, Speed = speed };
            if (rule == TimeRule.HostOnly) { return p; }
            bool hostHolds = (holds & PausedBy.Host) != 0;
            if (action == TimeAction.Pause)
            {
                p.Holds |= PausedBy.Guest;
            }
            else if (rule == TimeRule.Either)
            {
                p.Holds = PausedBy.None;
                if (action == TimeAction.Speed) { p.Speed = asked; }
            }
            else if (action == TimeAction.Resume)
            {
                if (holds == PausedBy.Host) { return p; }
                p.Holds &= ~PausedBy.Guest;
            }
            else
            {
                // Slower is always fine. Faster, or lifting the host's own pause, is the host's call.
                if (hostHolds || asked > speed) { return p; }
                p.Holds = PausedBy.None;
                p.Speed = asked;
            }
            p.Answer = TimeAnswer.Done;
            return p;
        }

        /// <summary>The line on top of the map while the clock is held, or null. It names a key only where that key lets time go on.</summary>
        public static string PauseText(bool host, PausedBy by, TimeRule rule)
        {
            if (by == PausedBy.None) { return null; }
            string who = by == (PausedBy.Host | PausedBy.Guest) ? "Paused by both players"
                : (by == PausedBy.Host) == host ? "Paused by you" : host ? "Paused by the guest" : "Paused by the host";
            return host ? who + ". Pick a speed to go on."
                : rule == TimeRule.Either || (rule == TimeRule.GuestPauses && by == PausedBy.Guest) ? who + ". Space to go on." : who;
        }

        /// <summary>What is left of a pause when the guest is gone. When hosting ends, nothing is.</summary>
        public static PausedBy WithoutGuest(PausedBy holds, bool hosting)
        {
            return hosting ? holds & ~PausedBy.Guest : PausedBy.None;
        }
    }

    /// <summary>Limits one guest's requests: a short burst, then a steady trickle.</summary>
    internal sealed class RequestLimit
    {
        private const float Burst = 5f, PerSecond = 1.5f;
        private float _left = Burst;
        private float _at;

        public bool Take(float now, bool pause)
        {
            _left = Math.Min(Burst, _left + Math.Max(0f, now - _at) * PerSecond);
            _at = now;
            // The last one is kept for a pause: speed clicks can never use up the brake.
            if (_left < (pause ? 1f : 2f)) { return false; }
            _left -= 1f;
            return true;
        }
    }
}
