// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Text;

namespace X2Coop.Net
{
    public enum BattleTextKind : byte
    {
        Goals = 1,  // the whole goals panel, line by line
        Note = 2,   // one notice in the middle of the screen
    }

    /// <summary>One line. State is the picture in front of a goal, as the game counts them: open, reached, failed.</summary>
    public struct BattleLine
    {
        public const byte MaxState = 2;

        public byte State;
        public string Text;
    }

    /// <summary>
    /// H->G, ordered: words on the host's battle screen that no change of the battle itself carries. They are in the
    /// host's language. Text comes out of the decoder without rich text, so a host cannot dress it up as something else.
    /// </summary>
    public sealed class BattleGoalsMsg : NetMessage
    {
        public const int MaxLines = 32;
        public const int MaxTextBytes = 512;

        public BattleTextKind Kind;
        public byte Tenths;                           // Note: how long it stays, in tenths of a second
        public BattleLine[] Lines = new BattleLine[0];

        public override MsgType Type => MsgType.BattleGoals;

        internal override bool WriteBody(MsgWriter w)
        {
            if (Lines == null || !Fits(Kind, Lines.Length)) { return false; }
            w.Put((byte)Kind);
            w.Put(Tenths);
            w.Put((byte)Lines.Length);
            foreach (BattleLine l in Lines)
            {
                if (l.State > BattleLine.MaxState) { return false; }
                w.Put(l.State);
                if (!w.PutString(l.Text, MaxTextBytes)) { return false; }
            }
            return true;
        }

        internal override void ReadBody(MsgReader r)
        {
            Kind = (BattleTextKind)r.GetByte();
            Tenths = r.GetByte();
            int n = r.GetByte();
            if (r.Failed || !Fits(Kind, n)) { r.Fail(); return; }
            var lines = new BattleLine[n];
            for (int i = 0; i < n && !r.Failed; i++)
            {
                lines[i].State = r.GetByte();
                lines[i].Text = Plain(r.GetString(MaxTextBytes));
                if (lines[i].State > BattleLine.MaxState) { r.Fail(); }
            }
            Lines = lines;
        }

        private static bool Fits(BattleTextKind k, int lines) { return k == BattleTextKind.Goals ? lines <= MaxLines : k == BattleTextKind.Note && lines == 1; }

        /// <summary>
        /// The words without rich text. A tag goes as a whole. The game's text drawing also turns a written-out
        /// character code (backslash, u, four digits) into that character before it looks for tags, so no backslash
        /// stays. The game's own goals and notices have neither.
        /// </summary>
        internal static string Plain(string text)
        {
            if (string.IsNullOrEmpty(text)) { return string.Empty; }
            var plain = new StringBuilder(text.Length);
            int tag = -1, breaks = 0;
            foreach (char c in text)
            {
                if (c == '<') { tag = plain.Length; }
                else if (c == '>' && tag >= 0) { plain.Length = tag; tag = -1; }
                else if (c == '\\') { plain.Append('/'); }
                else if (c == '\n' && breaks < 3) { breaks++; plain.Append(c); }
                else { plain.Append(char.IsControl(c) ? ' ' : c); }
            }
            return plain.ToString();
        }

        internal static BattleGoalsMsg Sample(Guid id)
        {
            return new BattleGoalsMsg
            {
                SessionId = id, Kind = BattleTextKind.Goals,
                Lines = new[] { new BattleLine { State = 1, Text = "Caf\u00e9 \U0001F6F8 (2/3)" }, new BattleLine { State = 2, Text = "4 turns left" }, new BattleLine { Text = string.Empty } },
            };
        }
    }
}
