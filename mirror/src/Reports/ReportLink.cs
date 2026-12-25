// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using HarmonyLib;
using UnityEngine;
using X2Coop.Net;
using X2Coop.Runtime;
using X2Coop.Session;

namespace X2Coop.Reports
{
    /// <summary>
    /// Problem reports: while connected, the guest's mod tells the host's PC what goes wrong on its
    /// side, so nobody has to send log files. On the guest every line of our log passes Tap; warnings,
    /// errors and the main state lines are kept (<see cref="ReportOutbox"/>), cleaned of names and
    /// addresses (<see cref="ReportScrub"/>) on a worker thread, and sent about once a second when no
    /// game traffic is waiting. The host writes them to x2coop-friend-&lt;pid&gt;.log (<see cref="ReportInbox"/>).
    /// What an earlier run could not send, or the end of its log when it crashed, goes first
    /// (<see cref="ReportRuns"/>). Nothing goes anywhere but to the host of the accepted session.
    /// The guest can switch it off in the F6 window, and it stays off after a restart (a small file next to
    /// the log says so).
    ///
    /// Nothing in here may report about itself: whatever is logged while _quiet is set is not taken.
    /// </summary>
    internal static class ReportLink
    {
        private const string SwitchText = " Send problem reports to the host";
        private const string OnText = "What is sent: the co-op mod's own error and status lines, and after a crash the crash lines of "
            + "the game's log, only to the host you join and without your Windows name, PC name, e-mail or network addresses.";
        private const string OffText = "Off: nothing is collected or sent.";
        private const string OffOnceText = "Off until you close the game: nothing is collected or sent. The choice could not be saved.";
        private const float SettleSeconds = 2f; // the join itself comes first
        private const int MaxFaults = 5;

        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly Lazy<ReportScrub> Scrub = new Lazy<ReportScrub>(ReportScrub.ForThisPc); // first used on the worker
        private static readonly ReportOutbox Box = new ReportOutbox(s => Scrub.Value.Clean(s), NewRun());
        private static readonly ReportWorker Worker = new ReportWorker();
        private static readonly OrderBudget Incoming = new OrderBudget();

        [ThreadStatic] private static bool _quiet;
        private static volatile bool _dead;
        private static int _faults;
        private static float _next, _from;
        private static long _digested;
        private static bool _hosting, _open, _drawn, _unsaved;
        private static Guid _session;
        private static string _marker, _logName;
        private static DateTime _started;
        private static ReportInbox _inbox;
        private static Exception _fatal;
        private static bool _fatalLogged;

        /// <summary>Every line of our log, from any thread, before it is written. Never throws, never logs.</summary>
        internal static void Tap(string level, string message)
        {
            if (_quiet || _dead) { return; }
            Box.Note(level == "ERROR" ? ReportLevel.Error : level == "WARN" ? ReportLevel.Warn : ReportLevel.Info, message, DateTime.Now);
        }

        // ---- this run and the ones before it -------------------------------------

        /// <summary>The pack was loaded. Main thread; the files are read on the worker.</summary>
        internal static void OpenRun(Harmony patcher)
        {
            Guarded(() =>
            {
                string log = Log.FilePath;
                if (log == null) { return; }
#if X2COOP_PROBES
                Probes.ReportProbe.Plant(Path.GetDirectoryName(log));
#endif
                string dir = Path.GetDirectoryName(log);
                int pid;
                _logName = Path.GetFileName(log);
                if (!int.TryParse(Path.GetFileNameWithoutExtension(log).Replace("x2coop-", string.Empty), NumberStyles.None, CultureInfo.InvariantCulture, out pid)) { return; }
                _marker = ReportRuns.MarkerPath(dir, pid);
                _started = DateTime.Now;
                _open = true;
                if (DebugSettings.GetInt("reports", 1) == 0 || ReportRuns.IsOff(dir)) { Box.SetOn(false); }
                // Unity answers these on the main thread only.
                string playerLog = Application.consoleLogPath, crashes = Path.Combine(Path.GetTempPath(), Application.companyName, Application.productName, "Crashes");
                Worker.Post(() =>
                {
                    Func<string, string> clean = s => Box.On ? Scrub.Value.Clean(s) : null; // off: the old files only go
                    foreach (ReportRuns.Found f in ReportRuns.Collect(dir, pid, StillRunning, (a, b) => GameLogs(playerLog, crashes, a, b), clean))
                    {
                        Box.AddOld(f.Lines, f.Marker == _marker ? null : f.Marker);
                    }
                });
                MarkRun();
            });
            Guarded(() =>
            {
                // An error the game cannot handle ends it in an orderly way, which would look like a normal exit.
                patcher.Patch(AccessTools.Method(typeof(Xenonauts.XenonautsMain), "ExitGame", new[] { typeof(Exception) }),
                    prefix: new HarmonyMethod(typeof(ReportLink), nameof(BeforeFatalExit)));
            });
        }

        // Runs inside the game's own error handling, so it only takes a note; Tick or CloseRun logs it.
        private static void BeforeFatalExit(Exception __0)
        {
            if (_fatal == null) { _fatal = __0; }
        }

        private static void LogFatal()
        {
            if (_fatal == null || _fatalLogged) { return; }
            _fatalLogged = true;
            Log.Exception("the game closes itself because of an error", _fatal);
        }

        /// <summary>The marker file exists exactly while a crash of this run would be reported.</summary>
        private static void MarkRun()
        {
            string marker = _marker, log = _logName;
            DateTime started = _started;
            if (!_open || marker == null) { return; }
            bool want = Box.On && !_hosting;
            Worker.Post(() => { if (want) { ReportRuns.Open(marker, started, log); } else { ReportRuns.Delete(marker); } });
        }

        /// <summary>The game or the pack closes properly: what could not be sent waits for the next run.</summary>
        internal static void CloseRun()
        {
            Guarded(() =>
            {
                if (!_open) { return; }
                _open = false;
                LogFatal();
                bool crashed = _fatal != null, keep = Box.On && !_hosting;
                string marker = _marker;
                Worker.Post(() =>
                {
                    Box.Digest(Clock.ElapsedMilliseconds);
                    if (!crashed) { ReportRuns.Close(marker, keep ? Box.Unsent(ReportRuns.MaxUnsent) : null); }
                    // The pack can be switched on again in the same process; the files have it all now.
                    bool on = Box.On;
                    Box.SetOn(false);
                    Box.SetOn(on);
                });
                Worker.Finish(500);
            });
        }

        private static bool StillRunning(int pid, DateTime started)
        {
            try
            {
                using (Process p = Process.GetProcessById(pid))
                using (Process me = Process.GetCurrentProcess())
                {
                    return !p.HasExited && p.ProcessName == me.ProcessName && p.StartTime <= started; // else the number was given out again
                }
            }
            catch (Exception) { return false; } // the usual case: no such process
        }

        /// <summary>Unity's log of the run before this one, and the copy its crash handler makes. Only files written in that time.</summary>
        private static IEnumerable<string> GameLogs(string playerLog, string crashes, DateTime from, DateTime to)
        {
            var all = new List<string>();
            if (!string.IsNullOrEmpty(playerLog))
            {
                all.Add(Path.Combine(Path.GetDirectoryName(playerLog) ?? string.Empty, Path.GetFileNameWithoutExtension(playerLog) + "-prev" + Path.GetExtension(playerLog)));
            }
            if (Directory.Exists(crashes))
            {
                foreach (string d in Directory.GetDirectories(crashes, "Crash_*").OrderByDescending(d => Directory.GetLastWriteTime(d)).Take(2))
                {
                    all.Add(Path.Combine(d, "Player.log"));
                    all.Add(Path.Combine(d, "error.log"));
                }
            }
            return all.Where(f => File.Exists(f) && File.GetLastWriteTime(f) >= from && File.GetLastWriteTime(f) <= to);
        }

        // ---- the guest -----------------------------------------------------------

        /// <summary>Every frame, on both sides (SessionClient.Tick).</summary>
        internal static void Tick(Runner r)
        {
#if X2COOP_PROBES
            Probes.ReportProbe.Tick();
#endif
            float now = Time.realtimeSinceStartup;
            if (_dead || now < _next) { return; }
            _next = now + 0.25f;
            Guarded(() => Step(r, now));
        }

        private static void Step(Runner r, float now)
        {
            LogFatal();
            NetTransport t = r != null ? r.Transport : null;
            bool hosting = t != null && t.CurrentRole == NetTransport.Role.Host;
            if (hosting != _hosting)
            {
                _hosting = hosting;
                Box.SetHosting(hosting);
                MarkRun();
            }
            if (Worker.Faults > MaxFaults) { Stop("the worker keeps failing"); return; }
            long ms = Clock.ElapsedMilliseconds;
            if (Box.Waiting && ms - _digested >= 500 && Worker.Idle)
            {
                _digested = ms;
                Worker.Post(() => Box.Digest(Clock.ElapsedMilliseconds));
            }
            if (!Box.On || t == null || t.CurrentRole != NetTransport.Role.Guest || SessionClient.Status != "in-session") { return; }
            int host = t.ServerPeerId;
            if (host < 0 || !t.IsConnected(host) || r.SessionId == Guid.Empty) { return; }
            if (r.SessionId != _session)
            {
                _session = r.SessionId;
                _from = now + SettleSeconds;
                Box.NewSession();
            }
            if (now < _from || t.QueuedBytes(host) > 0) { return; } // the game's own messages first
            ReportLinesMsg msg = Box.Next(ms);
            if (msg == null) { return; }
            msg.SessionId = r.SessionId;
            byte[] wire = MsgCodec.Encode(msg);
            if (wire == null) { Box.DropBatch(); return; }
            t.Send(host, MsgCodec.ChannelFor(msg.Type), wire, 0, wire.Length, MsgCodec.DeliveryFor(msg.Type)); // lost: it goes again
        }

        internal static void OnReceipt(ReportReceiptMsg m)
        {
            Guarded(() =>
            {
                List<string> done = Box.Answered(m.Run, m.Batch, m.Stop);
                if (done != null && done.Count > 0) { Worker.Post(() => done.ForEach(ReportRuns.Delete)); }
            });
        }

        /// <summary>The box in the F6 window, for everybody who is not hosting.</summary>
        internal static void DrawSwitch(bool hosting, GUIStyle hint)
        {
            if (Event.current.type == EventType.Layout) { _drawn = !hosting && !_dead; } // may only change on a layout pass
            if (!_drawn) { return; }
            bool was = Box.On, on = GUILayout.Toggle(was, SwitchText);
            GUILayout.Label(on ? OnText : _unsaved ? OffOnceText : OffText, hint);
            if (on != was) { Switch(on); }
        }

        private static void Switch(bool on)
        {
            Guarded(() =>
            {
                List<string> gone = Box.SetOn(on);
                _unsaved = Log.FilePath == null || !ReportRuns.Remember(Path.GetDirectoryName(Log.FilePath), on);
                Log.Info("reports: switched " + (on ? "on" : "off"));
                Worker.Post(() => gone.ForEach(ReportRuns.Delete));
                MarkRun();
            });
        }

        // ---- the host ------------------------------------------------------------

        /// <summary>From the accepted guest only (MsgRules). Plain text from another PC: it is written down, never acted on.</summary>
        internal static void OnLines(Runner r, int peer, ReportLinesMsg m)
        {
            if (_dead || !Incoming.Take(Time.realtimeSinceStartup)) { return; } // unread and unanswered
            Guarded(() =>
            {
                if (_inbox == null)
                {
                    string log = Log.FilePath;
                    if (log == null) { return; }
                    _inbox = new ReportInbox(Path.Combine(Path.GetDirectoryName(log), Path.GetFileName(log).Replace("x2coop-", "x2coop-friend-")));
                    Log.Info("reports: what goes wrong on the friend's PC is written to " + Path.GetFileName(_inbox.FilePath));
                }
                ReportInbox inbox = _inbox;
                ReportInbox.Verdict v = inbox.Judge(r.SessionId, m);
                if (v == ReportInbox.Verdict.Keep)
                {
                    DateTime now = DateTime.Now;
                    Worker.Post(() => inbox.Append(m, now));
                }
                byte[] wire = MsgCodec.Encode(new ReportReceiptMsg { SessionId = r.SessionId, Run = m.Run, Batch = m.Batch, Stop = v == ReportInbox.Verdict.Full });
                if (wire != null) { r.Transport.Send(peer, MsgCodec.ChannelFor(MsgType.ReportReceipt), wire, 0, wire.Length, MsgCodec.DeliveryFor(MsgType.ReportReceipt)); }
            });
        }

        // ---- ends here, whatever happens -----------------------------------------

        private static void Guarded(Action a)
        {
            bool was = _quiet;
            _quiet = true;
            try { a(); }
            catch (Exception ex)
            {
                Log.Info("reports: failed in " + a.Method.Name + ": " + ex.GetType().Name + " " + ex.Message);
                if (++_faults > MaxFaults) { Stop("too many failures"); }
            }
            finally { _quiet = was; }
        }

        private static void Stop(string why)
        {
            _dead = true;
            Box.SetOn(false);
            Log.Info("reports: off for this run, " + why);
        }

        private static long NewRun()
        {
            var b = new byte[8];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) { rng.GetBytes(b); }
            return BitConverter.ToInt64(b, 0);
        }
    }
}
