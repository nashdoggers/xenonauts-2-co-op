// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System.Text;

namespace X2Coop.Net
{
    /// <summary>The popups the host announces. The guest builds them itself; it gets words, never actions.</summary>
    public enum PopupKind : byte
    {
        Text = 1,     // a title, a text and OK
        Picture = 2,  // the same with a portrait and headings
        Intro = 3,    // the start of the campaign
        Mission = 4,  // a mission was found; Entity is its activity on the host
    }

    /// <summary>H->G, ordered: the host's game opened this popup.</summary>
    public sealed class ShowPopupMsg : NetMessage
    {
        public const int MaxTitleBytes = 512;
        public const int MaxTextBytes = 8192;
        public const int MaxPathBytes = 256;

        public int Number;       // counts up on the host, so the guest never shows one twice
        public PopupKind Kind;
        public int Entity = -1;
        public bool Interrupt;   // the popup stops the clock
        public string Title = string.Empty, Heading = string.Empty, SubHeading = string.Empty, Text = string.Empty;
        public string Portrait = string.Empty; // a picture inside the game's own files, or empty
        public byte Screen;      // which part of the game the picture belongs to + 1, 0 = none

        public override MsgType Type => MsgType.ShowPopup;

        internal override bool WriteBody(MsgWriter w)
        {
            if ((byte)Kind < 1 || (byte)Kind > 4) { return false; }
            w.Put(Number);
            w.Put((byte)Kind);
            w.Put(Entity);
            w.Put(Interrupt);
            w.Put(Screen);
            return w.PutString(Title, MaxTitleBytes) && w.PutString(Heading, MaxTitleBytes)
                && w.PutString(SubHeading, MaxTitleBytes) && w.PutString(Text, MaxTextBytes)
                && w.PutString(Portrait, MaxPathBytes);
        }

        internal override void ReadBody(MsgReader r)
        {
            Number = r.GetInt();
            Kind = (PopupKind)r.GetByte();
            Entity = r.GetInt();
            Interrupt = r.GetBool();
            Screen = r.GetByte();
            Title = r.GetString(MaxTitleBytes);
            Heading = r.GetString(MaxTitleBytes);
            SubHeading = r.GetString(MaxTitleBytes);
            Text = r.GetString(MaxTextBytes);
            Portrait = r.GetString(MaxPathBytes);
            if ((byte)Kind < 1 || (byte)Kind > 4) { r.Fail(); }
        }

        /// <summary>As much of the text as fits, never half a character.</summary>
        internal static string Cut(string text, int maxBytes)
        {
            if (string.IsNullOrEmpty(text)) { return string.Empty; }
            if (Encoding.UTF8.GetByteCount(text) <= maxBytes) { return text; }
            int n = 0, bytes = 0;
            while (n < text.Length)
            {
                int step = char.IsHighSurrogate(text[n]) && n + 1 < text.Length ? 2 : 1;
                bytes += Encoding.UTF8.GetByteCount(text.Substring(n, step));
                if (bytes > maxBytes) { break; }
                n += step;
            }
            return text.Substring(0, n);
        }

        /// <summary>A plain path below the game's content folder. Anything that could lead elsewhere is no.</summary>
        internal static bool SafePath(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length > MaxPathBytes || path[0] == '/' || path.Contains("..")) { return false; }
            foreach (char c in path)
            {
                if (!char.IsLetterOrDigit(c) && " _-./()&'+,".IndexOf(c) < 0) { return false; }
            }
            return true;
        }
    }

    /// <summary>H->G, ordered: the campaign is over.</summary>
    public sealed class CampaignEndMsg : NetMessage
    {
        public int Number;
        public bool Won;
        public string Name = string.Empty;    // which ending, as the campaign calls it
        public string Outcome = string.Empty; // "Victory", "Defeat", in the host's language
        public string Why = string.Empty;

        public override MsgType Type => MsgType.CampaignEnd;

        internal override bool WriteBody(MsgWriter w)
        {
            w.Put(Number);
            w.Put(Won);
            return w.PutString(Name, ShowPopupMsg.MaxTitleBytes) && w.PutString(Outcome, ShowPopupMsg.MaxTitleBytes)
                && w.PutString(Why, ShowPopupMsg.MaxTextBytes);
        }

        internal override void ReadBody(MsgReader r)
        {
            Number = r.GetInt();
            Won = r.GetBool();
            Name = r.GetString(ShowPopupMsg.MaxTitleBytes);
            Outcome = r.GetString(ShowPopupMsg.MaxTitleBytes);
            Why = r.GetString(ShowPopupMsg.MaxTextBytes);
        }
    }
}
