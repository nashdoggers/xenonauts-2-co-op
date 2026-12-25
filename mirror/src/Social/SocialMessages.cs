using X2Coop.Net;

namespace X2Coop.Social
{
    // The sender is known from the connection, so no message says who it is from.

    /// <summary>Both ways: "look here". Tenths of a map unit.</summary>
    public sealed class MapPingMsg : NetMessage
    {
        public int StepX;
        public int StepY;

        public override MsgType Type => MsgType.MapPing;

        internal override bool WriteBody(MsgWriter w)
        {
            if (StepX < 0 || StepX > SocialRules.MaxStepX || StepY < 0 || StepY > SocialRules.MaxStepY) { return false; }
            w.Put((ushort)StepX);
            w.Put((ushort)StepY);
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            StepX = r.GetUShort();
            StepY = r.GetUShort();
            if (StepX > SocialRules.MaxStepX || StepY > SocialRules.MaxStepY) { r.Fail(); }
        }
    }

    /// <summary>Both ways: "look here" in a battle. A place on the battle's board; the receiver checks that it exists.</summary>
    public sealed class BattlePingMsg : NetMessage
    {
        internal const int MostFloors = 32, MostSlots = 4096;

        public int Floor, I, J;

        public override MsgType Type => MsgType.BattlePing;

        private bool Fits { get { return Floor >= 0 && Floor < MostFloors && I >= 0 && I < MostSlots && J >= 0 && J < MostSlots; } }

        internal override bool WriteBody(MsgWriter w)
        {
            if (!Fits) { return false; }
            w.Put((ushort)Floor);
            w.Put((ushort)I);
            w.Put((ushort)J);
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Floor = r.GetUShort();
            I = r.GetUShort();
            J = r.GetUShort();
            if (!Fits) { r.Fail(); }
        }
    }

    /// <summary>Both ways: one chat line. The text is never logged.</summary>
    public sealed class ChatLineMsg : NetMessage
    {
        public string Text = string.Empty;

        public override MsgType Type => MsgType.ChatLine;

        internal override bool WriteBody(MsgWriter w)
        {
            return !string.IsNullOrEmpty(Text) && Text.Length <= SocialRules.MaxChatChars
                && w.PutString(Text, SocialRules.MaxChatBytes);
        }

        internal override void ReadBody(MsgReader r)
        {
            Text = r.GetString(SocialRules.MaxChatBytes);
            if (Text.Length == 0 || Text.Length > SocialRules.MaxChatChars) { r.Fail(); }
        }
    }

    /// <summary>H->G: the clock was paused or started.</summary>
    public sealed class ClockNoticeMsg : NetMessage
    {
        public bool Paused;
        public bool ByGuest;

        public override MsgType Type => MsgType.ClockNotice;

        internal override bool WriteBody(MsgWriter w) { w.Put(Paused); w.Put(ByGuest); return true; }
        internal override void ReadBody(MsgReader r) { Paused = r.GetBool(); ByGuest = r.GetBool(); }
    }
}
