// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System.Text;
using X2Coop.Net;

namespace X2Coop.Orders
{
    /// <summary>G-&gt;H: call this soldier so. The host checks both; the new name comes back with the mirror.</summary>
    public sealed class RenameOrderMsg : NetMessage
    {
        internal const int MostChars = 40, MostBytes = 160;

        public int Soldier; // the host's entity number
        public string Name = string.Empty;

        public override MsgType Type => MsgType.RenameOrder;

        internal override bool WriteBody(MsgWriter w)
        {
            if (Soldier < 0 || string.IsNullOrEmpty(Name) || Name.Length > MostChars) { return false; }
            w.Put(Soldier);
            return w.PutString(Name, MostBytes);
        }

        internal override void ReadBody(MsgReader r)
        {
            Soldier = r.GetInt();
            Name = r.GetString(MostBytes);
            if (Soldier < 0 || Name.Length == 0 || Name.Length > MostChars) { r.Fail(); }
        }

        /// <summary>What may stand in a name: letters and digits of any language, and the signs the game's own box takes. Empty when nothing is left.</summary>
        internal static string Clean(string raw)
        {
            var s = new StringBuilder();
            foreach (char c in raw ?? string.Empty)
            {
                bool gap = c == ' ' && s.Length > 0 && s[s.Length - 1] != ' ';
                if (s.Length < MostChars && (char.IsLetterOrDigit(c) || gap || c == '-' || c == '\'' || c == '.')) { s.Append(c); }
            }
            return s.ToString().TrimEnd();
        }
    }
}
