// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;

namespace X2Coop.Net
{
    /// <summary>What happens to the conversation on the host's battle screen.</summary>
    public enum TalkKind : byte
    {
        Open = 1,
        Line = 2,   // Name says Text
        Close = 3,  // read to the end or skipped
    }

    /// <summary>H->G, ordered: a conversation in the watched battle, line by line. Words only: the guest runs no story.</summary>
    public sealed class BattleTalkMsg : NetMessage
    {
        public const int MaxNameBytes = 128;
        public const int MaxTextBytes = 4096;

        public TalkKind Kind;
        public string Name = string.Empty; // as the story has it; the guest finds portrait and translation by it
        public string Text = string.Empty;

        public override MsgType Type => MsgType.BattleTalk;

        internal override bool WriteBody(MsgWriter w)
        {
            if (!Known(Kind)) { return false; }
            w.Put((byte)Kind);
            return w.PutString(Name, MaxNameBytes) && w.PutString(Text, MaxTextBytes);
        }

        internal override void ReadBody(MsgReader r)
        {
            Kind = (TalkKind)r.GetByte();
            Name = r.GetString(MaxNameBytes);
            Text = r.GetString(MaxTextBytes);
            if (!Known(Kind)) { r.Fail(); }
        }

        private static bool Known(TalkKind k) { return k >= TalkKind.Open && k <= TalkKind.Close; }

        internal static BattleTalkMsg Sample(Guid id)
        {
            return new BattleTalkMsg { SessionId = id, Kind = TalkKind.Line, Name = "GENERAL", Text = "Caf\u00e9 \U0001F6F8" };
        }
    }
}
