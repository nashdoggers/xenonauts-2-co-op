// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using X2Coop.Social;

namespace X2Coop.Reports
{
    /// <summary>
    /// The guest's side of the problem reports: what is kept, collapsed, dropped and sent. Every size
    /// here is bounded, whatever happens around it.
    ///   Note     any thread, a few instructions: takes a line as it is
    ///   Digest   worker thread: takes names out, joins repeats, applies the limits
    ///   Next     main thread: the batch to send now, or null
    ///   Answered main thread: the host has it
    /// A batch stays here until the host answers, so what was on its way when a connection dropped
    /// goes out again after the next join. No game or Unity types; times are milliseconds from any
    /// steady clock. Never logs: a line about this class would come back into it.
    /// </summary>
    internal sealed class ReportOutbox
    {
        internal const int MaxWaiting = 400, MaxWaitingChars = 400000; // not looked at yet
        internal const int MaxKept = 300, MaxKeptChars = 120000;      // ready to send
        internal const int MaxBatchBytes = 12 * 1024, BatchEveryMs = 1000;
        internal const int MaxSessionBytes = 512 * 1024;
        internal const int AgainMs = 60000;                           // the same line at most once a minute, with a count
        internal const int AnswerMs = 60000, MaxTries = 3;            // the host may stand still while it loads
        private const int MaxRemembered = 100;

        // INFO lines that say where the guest stands. Everything else at INFO is detail and stays here.
        private static readonly string[] StateLines =
        {
            "ui: says ", "ui: join", "ui: stop", "ui: retry", "ui: resync", "session guest: ", "net connecting", "net connected",
            "net disconnected", "net session ", "net join rejected", "net notice ", "rejoin: ", "guest exit: ", "mirror active: ",
            "save receiver: ", "drift: ", "apply: ", "reports: ",
        };
        private static readonly string[] Chatter = { "save receiver: chunk ", "apply: big tick", "apply: large host tick" };

        private sealed class Raw { public ReportLevel Level; public long Ticks; public int Repeat; public string Text; }
        private sealed class Again { public long Until; public int Count; public long Ticks; public ReportLevel Level; }
        private struct Old { public ReportLine Line; public string Done; }

        private readonly object _gate = new object();
        private readonly Func<string, string> _scrub;
        private readonly long _run;

        private List<Raw> _waiting = new List<Raw>();
        private int _waitingChars;
        private readonly List<ReportLine> _kept = new List<ReportLine>();
        private int _keptChars;
        private readonly Queue<Old> _old = new Queue<Old>();
        private readonly Dictionary<string, Again> _again = new Dictionary<string, Again>(StringComparer.Ordinal);
        private readonly RateGate _lines = new RateGate(60, 4f), _errors = new RateGate(40, 2f);
        private readonly RateGate _cleaned = new RateGate(120, 10f); // taking names out is the only real work here
        private int _leftOut, _generation;
        private volatile bool _on = true, _hosting;

        private ReportLinesMsg _flight;
        private readonly List<string> _flightDone = new List<string>();
        private long _flightAt, _lastSent = long.MinValue / 2;
        private int _tries, _batch, _sessionBytes;
        private bool _stopped;

        internal ReportOutbox(Func<string, string> scrub, long run) { _scrub = scrub; _run = run; }

        internal bool On { get { return _on; } }
        internal bool Waiting { get { return _waiting.Count > 0 || _again.Count > 0; } } // a stale answer only costs a tick

        /// <summary>Off drops everything at once. Returns the files that must not be sent any more.</summary>
        internal List<string> SetOn(bool on)
        {
            var gone = new List<string>();
            lock (_gate)
            {
                _on = on;
                if (on) { return gone; }
                Forget();
                foreach (Old o in _old) { if (o.Done != null) { gone.Add(o.Done); } }
                gone.AddRange(_flightDone);
                _old.Clear();
                _flight = null;
                _flightDone.Clear();
            }
            return gone;
        }

        /// <summary>While this PC hosts there is nobody to tell: nothing is collected.</summary>
        internal void SetHosting(bool hosting)
        {
            if (_hosting == hosting) { return; }
            lock (_gate)
            {
                _hosting = hosting;
                if (hosting) { Forget(); }
            }
        }

        private void Forget()
        {
            _generation++;
            _waiting = new List<Raw>();
            _waitingChars = 0;
            _kept.Clear();
            _keptChars = 0;
            _again.Clear();
            _leftOut = 0;
        }

        internal static bool Wanted(ReportLevel level, string text)
        {
            if (level != ReportLevel.Info) { return true; }
            return StartsWithAny(text, StateLines) && !StartsWithAny(text, Chatter);
        }

        private static bool StartsWithAny(string text, string[] starts)
        {
            for (int i = 0; i < starts.Length; i++)
            {
                if (text.StartsWith(starts[i], StringComparison.Ordinal)) { return true; }
            }
            return false;
        }

        /// <summary>Any thread. Nothing is worked out here.</summary>
        internal void Note(ReportLevel level, string text, DateTime now)
        {
            if (!_on || _hosting || string.IsNullOrEmpty(text) || !Wanted(level, text)) { return; }
            lock (_gate)
            {
                if (!_on || _hosting) { return; }
                Raw last = _waiting.Count > 0 ? _waiting[_waiting.Count - 1] : null;
                if (last != null && last.Level == level && last.Text.Length == Math.Min(text.Length, ReportScrub.MaxRaw)
                    && string.CompareOrdinal(last.Text, 0, text, 0, last.Text.Length) == 0) { last.Repeat++; return; }
                if (_waiting.Count >= MaxWaiting || _waitingChars > MaxWaitingChars) { _leftOut++; return; }
                if (text.Length > ReportScrub.MaxRaw) { text = text.Substring(0, ReportScrub.MaxRaw); }
                _waiting.Add(new Raw { Level = level, Ticks = now.Ticks, Repeat = 1, Text = text });
                _waitingChars += text.Length;
            }
        }

        /// <summary>
        /// Lines of an earlier run, names already taken out. <paramref name="done"/> is handed back by
        /// <see cref="Answered"/> once the host has all of them.
        /// </summary>
        internal void AddOld(List<ReportLine> lines, string done)
        {
            lock (_gate)
            {
                if (!_on) { return; }
                for (int i = 0; i < lines.Count; i++)
                {
                    _old.Enqueue(new Old { Line = lines[i], Done = i == lines.Count - 1 ? done : null });
                }
            }
        }

        /// <summary>Worker thread, one at a time. A flood costs no more than ten lines a second.</summary>
        internal void Digest(long nowMs)
        {
            List<Raw> work;
            int generation;
            lock (_gate)
            {
                work = _waiting;
                generation = _generation;
                _waiting = new List<Raw>();
                _waitingChars = 0;
                ReleaseRepeats(nowMs);
            }
            foreach (Raw r in Distinct(work))
            {
                if (!_cleaned.Take(nowMs / 1000f))
                {
                    lock (_gate) { if (generation == _generation) { _leftOut = Sum(_leftOut, r.Repeat); } }
                    continue;
                }
                string text = _scrub(r.Text) ?? "(a line could not be checked for names, so it was left out)";
                text = ReportScrub.Cut(text, ReportLinesMsg.MaxTextBytes);
                if (text.Length == 0) { continue; }
                lock (_gate)
                {
                    if (generation != _generation) { return; } // switched off meanwhile
                    Add(r.Level, text, r.Ticks, r.Repeat, nowMs);
                }
            }
        }

        private static List<Raw> Distinct(List<Raw> work)
        {
            var seen = new Dictionary<string, Raw>(StringComparer.Ordinal);
            var once = new List<Raw>(work.Count);
            foreach (Raw r in work)
            {
                Raw same;
                if (seen.TryGetValue(r.Text, out same) && same.Level == r.Level) { same.Repeat = Sum(same.Repeat, r.Repeat); continue; }
                seen[r.Text] = r;
                once.Add(r);
            }
            return once;
        }

        private void Add(ReportLevel level, string text, long ticks, int repeat, long nowMs)
        {
            for (int i = _kept.Count - 1; i >= 0; i--)
            {
                if (_kept[i].Level != level || _kept[i].Text != text) { continue; }
                ReportLine same = _kept[i];
                same.Repeat = Sum(same.Repeat, repeat);
                _kept[i] = same;
                return;
            }
            Again a;
            if (_again.TryGetValue(text, out a) && nowMs < a.Until)
            {
                if (a.Count == 0) { a.Ticks = ticks; }
                a.Count = Sum(a.Count, repeat);
                a.Level = level;
                return;
            }
            if (!(level == ReportLevel.Error ? _errors : _lines).Take(nowMs / 1000f)) { _leftOut = Sum(_leftOut, repeat); return; }
            Keep(new ReportLine { Level = level, Source = ReportSource.Now, Text = text, Ticks = ticks, Repeat = repeat });
        }

        private static int Sum(int a, int b) { return (int)Math.Min(ReportLinesMsg.MaxRepeat, (long)a + b); }

        private void Keep(ReportLine line)
        {
            _kept.Add(line);
            _keptChars += line.Text.Length;
            while (_kept.Count > MaxKept || _keptChars > MaxKeptChars)
            {
                // The oldest status line goes first, then the oldest warning; errors last.
                int drop = _kept.FindIndex(l => l.Level == ReportLevel.Info);
                if (drop < 0) { drop = _kept.FindIndex(l => l.Level == ReportLevel.Warn); }
                if (drop < 0) { drop = 0; }
                _keptChars -= _kept[drop].Text.Length;
                _leftOut = Sum(_leftOut, _kept[drop].Repeat);
                _kept.RemoveAt(drop);
            }
        }

        /// <summary>A minute has passed: the repeats go out as one line with their number.</summary>
        private void ReleaseRepeats(long nowMs)
        {
            if (_again.Count == 0) { return; }
            foreach (string text in new List<string>(_again.Keys))
            {
                Again a = _again[text];
                if (nowMs < a.Until) { continue; }
                _again.Remove(text);
                if (a.Count > 0) { Keep(new ReportLine { Level = a.Level, Source = ReportSource.Now, Text = text, Ticks = a.Ticks, Repeat = a.Count }); }
            }
        }

        /// <summary>A join was accepted: the limits per session start again.</summary>
        internal void NewSession()
        {
            lock (_gate)
            {
                _stopped = false;
                _sessionBytes = 0;
                _tries = 0;
                _flightAt = long.MinValue / 2; // what the lost connection swallowed goes first
            }
        }

        /// <summary>The batch to send now, or null.</summary>
        internal ReportLinesMsg Next(long nowMs)
        {
            lock (_gate)
            {
                if (!_on || _hosting || _stopped) { return null; }
                if (_flight != null)
                {
                    if (nowMs - _flightAt < AnswerMs) { return null; }
                    if (_tries++ >= MaxTries) { _stopped = true; return null; } // the host does not want them
                    _flightAt = nowMs;
                    return _flight;
                }
                if (nowMs - _lastSent < BatchEveryMs || (_kept.Count == 0 && _old.Count == 0)) { return null; }
                if (_sessionBytes >= MaxSessionBytes) { _stopped = true; return null; }

                var lines = new List<ReportLine>();
                int bytes = 0;
                while (_old.Count > 0 && Fits(_old.Peek().Line, lines.Count, ref bytes))
                {
                    Old o = _old.Dequeue();
                    lines.Add(o.Line);
                    if (o.Done != null) { _flightDone.Add(o.Done); }
                }
                int taken = 0;
                while (_old.Count == 0 && taken < _kept.Count && Fits(_kept[taken], lines.Count, ref bytes))
                {
                    ReportLine l = _kept[taken++];
                    lines.Add(l);
                    _keptChars -= l.Text.Length;
                    if (_again.Count < MaxRemembered || _again.ContainsKey(l.Text)) { _again[l.Text] = new Again { Until = nowMs + AgainMs }; }
                }
                _kept.RemoveRange(0, taken);
                _flight = new ReportLinesMsg { Run = _run, Batch = ++_batch, LeftOut = _leftOut, Lines = lines.ToArray() };
                _leftOut = 0;
                _sessionBytes += bytes;
                _tries = 1;
                _flightAt = _lastSent = nowMs;
                return _flight;
            }
        }

        private static bool Fits(ReportLine l, int count, ref int bytes)
        {
            int more = System.Text.Encoding.UTF8.GetByteCount(l.Text) + 18; // what one line takes on the wire
            if (count >= ReportLinesMsg.MaxLines || (count > 0 && bytes + more > MaxBatchBytes)) { return false; }
            bytes += more;
            return true;
        }

        /// <summary>Returns the files whose lines the host now has, or null for an answer to something else.</summary>
        internal List<string> Answered(long run, int batch, bool stop)
        {
            lock (_gate)
            {
                if (run != _run || _flight == null || batch != _flight.Batch) { return null; }
                var done = new List<string>(_flightDone);
                _flight = null;
                _flightDone.Clear();
                if (stop) { _stopped = true; }
                return done;
            }
        }

        /// <summary>The batch could not be written: give it up, or it would block everything after it.</summary>
        internal void DropBatch()
        {
            lock (_gate)
            {
                if (_flight == null) { return; }
                _leftOut = Sum(_leftOut, _flight.Lines.Length);
                _flight = null;
                _flightDone.Clear();
            }
        }

        /// <summary>What this run has not got rid of, newest last, for the next run to send.</summary>
        internal List<ReportLine> Unsent(int maxLines)
        {
            var all = new List<ReportLine>();
            lock (_gate)
            {
                if (_flight != null) { foreach (ReportLine l in _flight.Lines) { if (l.Source == ReportSource.Now) { all.Add(l); } } }
                all.AddRange(_kept);
                foreach (KeyValuePair<string, Again> kv in _again)
                {
                    if (kv.Value.Count > 0) { all.Add(new ReportLine { Level = kv.Value.Level, Source = ReportSource.Now, Text = kv.Key, Ticks = kv.Value.Ticks, Repeat = kv.Value.Count }); }
                }
            }
            all.Sort((a, b) => a.Ticks.CompareTo(b.Ticks));
            if (all.Count > maxLines) { all.RemoveRange(0, all.Count - maxLines); }
            return all;
        }
    }
}
