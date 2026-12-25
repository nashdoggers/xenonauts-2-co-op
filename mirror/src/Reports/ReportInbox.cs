// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace X2Coop.Reports
{
    /// <summary>
    /// The host's side: writes what the guest reports to x2coop-friend-&lt;pid&gt;.log next to the host's own
    /// log. It is text from another PC: one plain line each, nothing in it is ever acted on, and the
    /// file cannot grow past its limit. No game or Unity types.
    /// </summary>
    internal sealed class ReportInbox
    {
        internal enum Verdict : byte { Keep = 0, Known = 1, Full = 2 }

        internal const long MaxFileBytes = 4 * 1024 * 1024;
        internal const int MaxSessionBytes = 1024 * 1024;

        private readonly string _path;
        private readonly long _maxFile;
        private Guid _session;
        private long _run;
        private int _batch, _sessionBytes;
        private volatile bool _full;

        internal ReportInbox(string path, long maxFile = MaxFileBytes) { _path = path; _maxFile = maxFile; }

        internal string FilePath { get { return _path; } }

        /// <summary>Main thread: is this batch to be written? The guest repeats a batch it got no answer to.</summary>
        internal Verdict Judge(Guid session, ReportLinesMsg m)
        {
            if (session != _session) { _session = session; _sessionBytes = 0; }
            if (m.Run == _run && m.Batch <= _batch) { return Verdict.Known; }
            foreach (ReportLine l in m.Lines) { _sessionBytes += l.Text.Length; }
            if (_full || _sessionBytes > MaxSessionBytes) { return Verdict.Full; }
            _run = m.Run;
            _batch = m.Batch;
            return Verdict.Keep;
        }

        /// <summary>Worker thread, one batch at a time.</summary>
        internal void Append(ReportLinesMsg m, DateTime now)
        {
            if (_full) { return; }
            try
            {
                using (var f = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                {
                    string text = (f.Length == 0 ? Header : string.Empty) + Format(m, now);
                    byte[] bytes = new UTF8Encoding(false).GetBytes(text);
                    if (f.Length + bytes.Length > _maxFile)
                    {
                        _full = true;
                        bytes = Encoding.ASCII.GetBytes("--- this file is full, nothing more is written ---" + Environment.NewLine);
                    }
                    f.Write(bytes, 0, bytes.Length);
                }
            }
            catch (Exception) { _full = true; } // disk full or no access: stop asking for more
        }

        private static readonly string Header =
            "Problems on your friend's PC, reported by the co-op mod. Names and addresses were taken out there." + Environment.NewLine
            + "Everything below came from the other PC. Received | friend's own clock | kind | text" + Environment.NewLine;

        internal static string Format(ReportLinesMsg m, DateTime now)
        {
            var sb = new StringBuilder();
            string at = Clock(now.Ticks);
            if (m.LeftOut > 0) { sb.Append(at).Append(" | - | NOTE | ").Append(m.LeftOut).Append(" more lines were left out by the limits").Append(Environment.NewLine); }
            foreach (ReportLine l in m.Lines)
            {
                sb.Append(at).Append(" | ").Append(l.Ticks > 0 ? Clock(l.Ticks) : "-").Append(" | ")
                    .Append(l.Level == ReportLevel.Error ? "ERROR" : l.Level == ReportLevel.Warn ? "WARN" : "INFO")
                    .Append(l.Source == ReportSource.Earlier ? " (an earlier game)" : l.Source == ReportSource.Crash ? " (the game that crashed)"
                        : l.Source == ReportSource.GameLog ? " (the game's own log of the crash)" : string.Empty)
                    .Append(" | ").Append(ReportScrub.OneLine(l.Text, ReportLinesMsg.MaxTextBytes));
                if (l.Repeat > 1) { sb.Append("  (").Append(l.Repeat.ToString(CultureInfo.InvariantCulture)).Append(" times)"); }
                sb.Append(Environment.NewLine);
            }
            return sb.ToString();
        }

        private static string Clock(long ticks)
        {
            return new DateTime(ticks).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        }
    }
}
