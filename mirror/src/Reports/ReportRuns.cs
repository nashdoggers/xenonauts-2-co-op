// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace X2Coop.Reports
{
    /// <summary>
    /// What earlier runs of the guest's game left behind. Each run keeps a small x2coop-&lt;pid&gt;.run
    /// next to its log. A run that closes properly deletes it, or leaves its unsent lines in it. When
    /// it is found still open and that process is gone, the run crashed or was killed: the next join
    /// sends the end of its log. The file is deleted once the host has everything, so once per crash.
    /// Worker thread only. No game or Unity types.
    /// </summary>
    internal static class ReportRuns
    {
        internal const int MaxRuns = 3;                 // of each kind; older ones are deleted unsent
        internal const int MaxLogLines = 80, MaxLogBytes = 16 * 1024, MaxLineBytes = 700;
        internal const int MaxGameLines = 40, MaxUnsent = 60;
        private const int TailBytes = 96 * 1024, GameTailBytes = 512 * 1024;

        private static readonly Regex MarkerName = new Regex(@"^x2coop-(\d{1,10})\.run$", RegexOptions.CultureInvariant);
        private static readonly Regex LogName = new Regex(@"^x2coop-\d{1,10}\.log$", RegexOptions.CultureInvariant);
        private static readonly Regex LogLine = new Regex(@"^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}) \[X2Coop\] \[(INFO|WARN|ERROR)\] (.*)$", RegexOptions.CultureInvariant);
        // One line per message or per second: they would push out the lines that matter.
        private static readonly string[] Chatter = { "net rx ", "net rtt ", "net pong ", "apply seq=", "apply-pos ", "apply-stats ", "delta-rx ",
            "save receiver: chunk ", "mirror-freeze geodate", "perf ", "probe-", "r10 ", "cascade ops=", "mirror-muts ", "slow frame " };

        internal sealed class Found
        {
            public string Marker;
            public List<ReportLine> Lines;
        }

        internal static string MarkerPath(string dir, int pid) { return Path.Combine(dir, "x2coop-" + pid + ".run"); }

        /// <summary>From here on this run counts as crashed until it is closed. Not written while the reports are off.</summary>
        internal static void Open(string marker, DateTime started, string logName)
        {
            File.WriteAllText(marker, "started=" + started.Ticks.ToString(CultureInfo.InvariantCulture) + "\nlog=" + logName + "\n");
        }

        /// <summary>The run ends properly.</summary>
        internal static void Close(string marker, List<ReportLine> unsent)
        {
            if (unsent == null || unsent.Count == 0) { File.Delete(marker); return; }
            var sb = new StringBuilder("closed=1\n");
            foreach (ReportLine l in unsent)
            {
                sb.Append(l.Ticks.ToString(CultureInfo.InvariantCulture)).Append('\t').Append((byte)l.Level).Append('\t')
                    .Append(l.Repeat.ToString(CultureInfo.InvariantCulture)).Append('\t').Append(l.Text).Append('\n');
            }
            File.WriteAllText(marker, sb.ToString());
        }

        /// <summary>
        /// Reads and cleans what earlier runs left in this folder, oldest first. running(pid, started):
        /// is that game still open? gameLogs(from, to): the game's own logs that may cover that time.
        /// </summary>
        internal static List<Found> Collect(string dir, int ownPid, Func<int, DateTime, bool> running,
            Func<DateTime, DateTime, IEnumerable<string>> gameLogs, Func<string, string> scrub)
        {
            var found = new List<Found>();
            int crashes = 0, closed = 0;
            foreach (string marker in Directory.GetFiles(dir, "x2coop-*.run").OrderByDescending(f => File.GetLastWriteTimeUtc(f)))
            {
                Match m = MarkerName.Match(Path.GetFileName(marker));
                int pid;
                if (!m.Success || !int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out pid)) { continue; }
                List<ReportLine> lines = null;
                try
                {
                    string[] text = Tail(marker, TailBytes);
                    if (text.Length > 0 && text[0] == "closed=1")
                    {
                        if (closed++ < MaxRuns) { lines = ReadUnsent(text, scrub); }
                    }
                    else
                    {
                        DateTime started = new DateTime(Number(Value(text, "started")), DateTimeKind.Local);
                        if (pid != ownPid && running(pid, started)) { continue; } // another copy of the game, still open
                        if (crashes++ < MaxRuns) { lines = ReadCrash(dir, Value(text, "log"), started, gameLogs, scrub); }
                    }
                }
                catch (Exception) { } // unreadable: it goes, or it would fail at every start
                if (lines != null && lines.Count > 0) { found.Add(new Found { Marker = marker, Lines = lines }); }
                else { Delete(marker); }
            }
            found.Reverse();
            return found;
        }

        private static string OffPath(string dir) { return Path.Combine(dir, "problem-reports-off.txt"); }

        /// <summary>The player switched the reports off, now or in an earlier run. When we cannot tell, they are off.</summary>
        internal static bool IsOff(string dir)
        {
            try { return File.Exists(OffPath(dir)); }
            catch (Exception) { return true; }
        }

        /// <summary>Keeps the choice for the next start. False when it could not be stored.</summary>
        internal static bool Remember(string dir, bool on)
        {
            try
            {
                if (on) { File.Delete(OffPath(dir)); }
                else { File.WriteAllText(OffPath(dir), "The co-op mod sends no problem reports while this file is here. The box in the F6 window removes it."); }
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static void Delete(string marker)
        {
            try { if (MarkerName.IsMatch(Path.GetFileName(marker))) { File.Delete(marker); } }
            catch (Exception) { }
        }

        private static string Value(string[] text, string key)
        {
            string line = text.FirstOrDefault(l => l.StartsWith(key + "=", StringComparison.Ordinal));
            return line != null ? line.Substring(key.Length + 1).Trim() : string.Empty;
        }

        private static long Number(string s)
        {
            long n;
            return long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out n) && n <= DateTime.MaxValue.Ticks ? n : 0;
        }

        private static List<ReportLine> ReadUnsent(string[] text, Func<string, string> scrub)
        {
            var lines = new List<ReportLine>();
            for (int i = 1; i < text.Length && lines.Count < MaxUnsent; i++)
            {
                string[] p = text[i].Split(new[] { '\t' }, 4);
                if (p.Length < 4) { continue; }
                long level = Number(p[1]);
                if (level < (long)ReportLevel.Info || level > (long)ReportLevel.Error) { continue; }
                Add(lines, (ReportLevel)level, ReportSource.Earlier, Number(p[0]), (int)Math.Min(Number(p[2]), ReportLinesMsg.MaxRepeat), p[3],
                    ReportLinesMsg.MaxTextBytes, scrub);
            }
            return lines;
        }

        private static List<ReportLine> ReadCrash(string dir, string logName, DateTime started,
            Func<DateTime, DateTime, IEnumerable<string>> gameLogs, Func<string, string> scrub)
        {
            var lines = new List<ReportLine>();
            string log = Path.Combine(dir, LogName.IsMatch(logName) ? logName : "none");
            bool have = File.Exists(log);
            DateTime ended = have ? File.GetLastWriteTime(log) : started;
            Add(lines, ReportLevel.Error, ReportSource.Crash, ended.Ticks, 1, "The game before this one did not close properly: started "
                + Clock(started) + ", last sign of life " + Clock(ended) + ". The end of its co-op log follows.", MaxLineBytes, scrub);
            if (have) { lines.AddRange(EndOfLog(Tail(log, TailBytes), scrub)); }

            var crash = new List<ReportLine>();
            foreach (string path in gameLogs(started, ended.AddMinutes(10)))
            {
                try { crash = CrashLines(Tail(path, GameTailBytes), ended.Ticks, scrub); }
                catch (Exception) { }
                if (crash.Count > 0) { break; }
            }
            if (crash.Count == 0)
            {
                Add(crash, ReportLevel.Info, ReportSource.GameLog, ended.Ticks, 1,
                    "No crash lines in the game's own log: it was closed from outside, it hung, or the PC went off.", MaxLineBytes, scrub);
            }
            lines.AddRange(crash);
            return lines;
        }

        private static string Clock(DateTime t) { return t.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture); }

        private static List<ReportLine> EndOfLog(string[] text, Func<string, string> scrub)
        {
            var lines = new List<ReportLine>();
            int bytes = 0;
            var tail = new List<string>(); // what follows a log line without a time of its own, such as a stack trace
            for (int i = text.Length - 1; i >= 0 && lines.Count < MaxLogLines && bytes < MaxLogBytes; i--)
            {
                Match m = LogLine.Match(text[i]);
                if (!m.Success)
                {
                    if (tail.Count < 40) { tail.Add(text[i]); } else { tail.RemoveAt(0); tail.Add(text[i]); }
                    continue;
                }
                tail.Reverse();
                string body = m.Groups[3].Value;
                string whole = tail.Count > 0 ? body + "\n" + string.Join("\n", tail) : body;
                tail.Clear();
                if (m.Groups[2].Value == "INFO" && Chatter.Any(c => body.StartsWith(c, StringComparison.Ordinal))) { continue; }
                DateTime at;
                DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out at);
                ReportLevel level = m.Groups[2].Value == "ERROR" ? ReportLevel.Error : m.Groups[2].Value == "WARN" ? ReportLevel.Warn : ReportLevel.Info;
                int before = lines.Count;
                Add(lines, level, ReportSource.Crash, at.Ticks, 1, whole, level == ReportLevel.Error ? ReportLinesMsg.MaxTextBytes : MaxLineBytes, scrub);
                if (lines.Count > before) { bytes += lines[before].Text.Length; }
            }
            lines.Reverse();
            return lines;
        }

        // ---- the game's own log --------------------------------------------------

        private static readonly string[] CrashStarts = { "Crash!!!", "Got a SIG", "Native Crash Reporting", "Fatal error", "Fatal Error", "Could not allocate memory", "DynamicHeapAllocator out of memory",
            "Received a SIG", "Unhandled Exception", "Unhandled exception" };
        // Only what a stack trace is made of. The list of loaded files and the line with the user name stay where they are.
        private static readonly Regex CrashLine = new Regex(
            @"^\s*(?:0x[0-9a-fA-F]{8,16} \(|at |\(wrapper |#\d+ |Crash|Got a |Received a |Native |Managed |Fatal |Unhandled |Obtained \d+ |Could not allocate|DynamicHeapAllocator|[\w.]+(?:Exception|Error)\b)",
            RegexOptions.CultureInvariant);

        /// <summary>The lines from the last crash report in a Unity player log; empty when there is none.</summary>
        internal static List<ReportLine> CrashLines(string[] text, long ticks, Func<string, string> scrub)
        {
            var lines = new List<ReportLine>();
            int start = -1, last = -1;
            for (int i = 0; i < text.Length; i++)
            {
                string line = text[i].TrimStart();
                if (!CrashStarts.Any(s => line.StartsWith(s, StringComparison.Ordinal))) { continue; }
                if (start < 0 || i - last > 300) { start = i; } // one crash report names itself more than once
                last = i;
            }
            if (start < 0) { return lines; }
            for (int i = start; i < text.Length && lines.Count < MaxGameLines; i++)
            {
                if (CrashLine.IsMatch(text[i])) { Add(lines, ReportLevel.Error, ReportSource.GameLog, ticks, 1, text[i], 300, scrub); }
            }
            return lines;
        }

        private static void Add(List<ReportLine> lines, ReportLevel level, ReportSource source, long ticks, int repeat, string raw, int maxBytes,
            Func<string, string> scrub)
        {
            string text = scrub(raw);
            if (string.IsNullOrEmpty(text)) { return; }
            lines.Add(new ReportLine { Level = level, Source = source, Ticks = ticks, Repeat = Math.Max(1, repeat), Text = ReportScrub.Cut(text, maxBytes) });
        }

        /// <summary>The last lines of a file that another program may still have open.</summary>
        private static string[] Tail(string path, int maxBytes)
        {
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                bool cut = f.Length > maxBytes;
                if (cut) { f.Seek(-maxBytes, SeekOrigin.End); }
                var buf = new byte[(int)Math.Min(f.Length, maxBytes)];
                int at = 0, n;
                while (at < buf.Length && (n = f.Read(buf, at, buf.Length - at)) > 0) { at += n; }
                string[] lines = Encoding.UTF8.GetString(buf, 0, at).Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                return cut && lines.Length > 0 ? lines.Skip(1).ToArray() : lines; // the first one is half a line
            }
        }
    }
}
