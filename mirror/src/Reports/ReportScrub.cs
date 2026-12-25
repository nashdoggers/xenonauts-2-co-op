// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace X2Coop.Reports
{
    /// <summary>
    /// Takes out of a log line what says who and where the guest is: Windows user name, every path up
    /// to and including the user folder, PC name, IPv4 and IPv6 addresses, e-mail addresses. Runs on
    /// the guest before a line is kept, so nothing else ever sees the original. When in doubt it takes
    /// out too much. A line that cannot be checked is not sent at all (null).
    /// No game or Unity types: the unit tests run it. Not for the main thread.
    /// </summary>
    internal sealed class ReportScrub
    {
        internal const string FolderText = "<user-folder>", UserText = "<user>", PcText = "<pc>",
            AddressText = "<address>", MailText = "<e-mail>";
        internal const int MaxRaw = 6000;

        // Stand-ins while the rules run, so that no rule reads what another one wrote.
        private const char Folder = '\uE000', User = '\uE001', Pc = '\uE002', Address = '\uE003', Mail = '\uE004';

        private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(250);

        // Mono's "[0x0001a] in <0123abcd>:0" after every stack frame says nothing and takes the room of three frames.
        private static readonly Regex Offsets = new Regex(@"\s*\[0x[0-9a-f]{1,8}\] in <[^>\s]{0,80}>:0\b", Opt, Limit);
        // The name may hold spaces, so it runs to the next separator, or to the end of the text.
        private static readonly Regex UserPath = new Regex(
            @"(?:\\\\[^\\/\s:]{1,64}(?=[\\/]))?(?:(?<!\w)[a-z]:)?(?:[\\/]{0,8}(?<!\w)(?:users|documents and settings)|[\\/]{1,8}home)[\\/]{1,8}[^\\/:*?""<>|]{1,80}", Opt, Limit);
        private static readonly Regex Email = new Regex(
            @"[\w.+\-']{1,64}(?:@|%40)(?:[\w\-]{1,63}\.){1,8}[a-z]{2,24}(?![\w\-])", Opt, Limit);
        private static readonly Regex V6 = new Regex(
            @"(?<!\w)\[?(?:[0-9a-f]{0,4}:){2,8}(?:\d{1,3}(?:\.\d{1,3}){3}|[0-9a-f]{0,4})(?:%\w{1,20})?(?:\](?::\d{1,5})?)?(?![\w:])", Opt, Limit);
        private static readonly Regex V4 = new Regex(@"(?<!\d)\d{1,3}(?:\.\d{1,3}){3}(?!\d)(?::\d{1,5}(?!\d))?", Opt, Limit);

        // Account names that are also words of our own log lines: taken out as a word, not inside longer words.
        private static readonly string[] Common = { "admin", "administrator", "default", "game", "gamer", "guest",
            "home", "host", "owner", "player", "test", "user", "users", "windows" };

        private readonly Regex _folders, _pcs, _users, _anywhere, _inside;

        internal ReportScrub(IEnumerable<string> users, IEnumerable<string> pcs, IEnumerable<string> folders)
        {
            string[] u = Known(users), p = Known(pcs);
            _folders = Any(Known(folders).Where(f => f.Length > 3)
                .Select(f => string.Join(@"[\\/]+", f.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries).Select(Loose))), string.Empty, @"(?!\w)");
            _pcs = Any(p.Select(Loose), NotInWord, NotBeforeWord);
            // "Zoe Quill" is also scrubbed as "Zoe" and "Quill".
            IEnumerable<string> parts = u.Concat(u.SelectMany(n => n.Split(' ', '.', '_', '-'))
                .Where(n => n.Length >= 3 && !n.Equals("the", StringComparison.OrdinalIgnoreCase) && !n.Equals("and", StringComparison.OrdinalIgnoreCase)));
            _users = Any(Known(parts).Select(Loose), NotInWord, NotBeforeWord);
            // And inside a longer word ("QuillsPC", "zoe2"): then the whole word goes, or the rest of it would give the name away.
            string[] rare = u.Concat(p).Where(n => n.Length >= 4 && !Common.Contains(n.ToLowerInvariant())).Select(Loose).ToArray();
            _anywhere = Any(rare, string.Empty, string.Empty); // quick to say no
            _inside = Any(rare, @"[\p{L}\p{N}]{0,40}", @"[\p{L}\p{N}]{0,40}");
        }

        private const string NotInWord = @"(?<![\p{L}\p{N}])", NotBeforeWord = @"(?![\p{L}\p{N}])";

        /// <summary>The names and folders of the PC this runs on.</summary>
        internal static ReportScrub ForThisPc()
        {
            var users = new List<string>();
            var pcs = new List<string>();
            var folders = new List<string>();
            Try(() => users.Add(Environment.UserName));
            Try(() => pcs.Add(Environment.MachineName));
            Try(() => pcs.Add(Environment.GetEnvironmentVariable("COMPUTERNAME")));
            Try(() => pcs.Add(Dns.GetHostName())); // reads the local name, asks nobody
            Try(() => pcs.Add(Environment.UserDomainName));
            Try(() => folders.Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
            Try(() => folders.Add(Environment.GetEnvironmentVariable("USERPROFILE")));
            foreach (string f in folders.ToArray()) { Try(() => users.Add(System.IO.Path.GetFileName(f.TrimEnd('\\', '/')))); }
            Try(() => folders.Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))); // may be on another drive
            return new ReportScrub(users, pcs, folders);
        }

        private static void Try(Action a) { try { a(); } catch (Exception) { } }

        private static string[] Known(IEnumerable<string> names)
        {
            return (names ?? new string[0]).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim())
                .Where(n => !n.Equals("WORKGROUP", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(n => n.Length).ToArray();
        }

        /// <summary>"Zoe Quill" also matches Zoe%20Quill, Zoe_Quill and ZoeQuill.</summary>
        private static string Loose(string name)
        {
            return string.Join(@"(?:[\s_.\-+]|%20){0,3}", name.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape));
        }

        private static Regex Any(IEnumerable<string> patterns, string before, string after)
        {
            string[] all = patterns.Where(p => p.Length > 0).ToArray();
            return all.Length == 0 ? null : new Regex(before + "(?:" + string.Join("|", all) + ")" + after, Opt, Limit);
        }

        /// <summary>One plain line without names and addresses, or null when it could not be checked.</summary>
        internal string Clean(string raw)
        {
            try
            {
                string s = OneLine(raw, MaxRaw);
                s = Offsets.Replace(s, string.Empty);
                s = Put(_folders, s, Folder);
                s = Put(UserPath, s, Folder);
                if (s.IndexOf('@') >= 0 || s.IndexOf("%40", StringComparison.Ordinal) >= 0) { s = Put(Email, s, Mail); }
                s = V6.Replace(s, m => IsV6(m.Value) ? Address.ToString() : m.Value);
                s = Put(V4, s, Address);
                s = Put(_pcs, s, Pc);
                s = Put(_users, s, User);
                if (_anywhere != null && _anywhere.IsMatch(s)) { s = Put(_inside, s, User); }
                // A longer text was cut off here, maybe in the middle of a name: that end goes.
                if (raw != null && raw.Length >= MaxRaw) { s = s.Substring(0, Math.Max(0, s.Length - 100)); }
                return s.Replace(Folder.ToString(), FolderText).Replace(User.ToString(), UserText).Replace(Pc.ToString(), PcText)
                    .Replace(Address.ToString(), AddressText).Replace(Mail.ToString(), MailText);
            }
            catch (Exception) { return null; } // a rule ran out of time
        }

        private static string Put(Regex what, string s, char mark)
        {
            return what == null ? s : what.Replace(s, mark.ToString());
        }

        /// <summary>Clock times ("12:34:56") look like the start of an address and stay.</summary>
        private static bool IsV6(string s)
        {
            int colons = s.Count(c => c == ':');
            return s.Contains("::") || colons >= 5 || (colons >= 3 && s.Any(c => c >= 'A'));
        }

        /// <summary>
        /// Line breaks become " | "; control, invisible and direction-changing characters and broken
        /// surrogates go. Also what the host does with every text it receives.
        /// </summary>
        internal static string OneLine(string raw, int maxChars)
        {
            if (string.IsNullOrEmpty(raw)) { return string.Empty; }
            var sb = new StringBuilder(Math.Min(raw.Length, maxChars) + 8);
            for (int i = 0; i < raw.Length && sb.Length < maxChars; i++)
            {
                char c = raw[i];
                if (c == '\n' || c == '\r')
                {
                    if (sb.Length > 0 && !EndsWithBreak(sb)) { while (sb.Length > 0 && sb[sb.Length - 1] == ' ') { sb.Length--; } sb.Append(" | "); }
                    continue;
                }
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 >= raw.Length || !char.IsLowSurrogate(raw[i + 1])) { continue; }
                    if (sb.Length + 2 > maxChars) { break; }
                    if (!Hidden(CharUnicodeInfo.GetUnicodeCategory(raw, i))) { sb.Append(c).Append(raw[i + 1]); }
                    i++;
                    continue;
                }
                if (char.IsWhiteSpace(c))
                {
                    if (sb.Length > 0 && sb[sb.Length - 1] != ' ') { sb.Append(' '); }
                    continue;
                }
                if (!Hidden(CharUnicodeInfo.GetUnicodeCategory(c))) { sb.Append(c); }
            }
            string s = sb.ToString().TrimEnd();
            return s.EndsWith(" |", StringComparison.Ordinal) ? s.Substring(0, s.Length - 2).TrimEnd() : s;
        }

        private static bool EndsWithBreak(StringBuilder sb)
        {
            return sb.Length >= 3 && sb[sb.Length - 1] == ' ' && sb[sb.Length - 2] == '|' && sb[sb.Length - 3] == ' ';
        }

        private static bool Hidden(UnicodeCategory k)
        {
            return k == UnicodeCategory.Control || k == UnicodeCategory.Format || k == UnicodeCategory.Surrogate
                || k == UnicodeCategory.PrivateUse || k == UnicodeCategory.LineSeparator || k == UnicodeCategory.ParagraphSeparator;
        }

        /// <summary>At most this many UTF-8 bytes, never half a character.</summary>
        internal static string Cut(string s, int maxBytes)
        {
            if (s.Length * 3 <= maxBytes || Encoding.UTF8.GetByteCount(s) <= maxBytes) { return s; }
            int bytes = 3, n = 0; // room for the dots
            while (n < s.Length)
            {
                int step = char.IsHighSurrogate(s[n]) && n + 1 < s.Length ? 2 : 1;
                bytes += Encoding.UTF8.GetByteCount(s.Substring(n, step));
                if (bytes > maxBytes) { break; }
                n += step;
            }
            return s.Substring(0, n) + "...";
        }
    }
}
