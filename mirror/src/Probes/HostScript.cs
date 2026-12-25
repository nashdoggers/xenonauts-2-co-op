#if X2COOP_PROBES
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Artitas;
using Artitas.Core.Utils;
using Artitas.Utils;
using Common.DataStructures;
using Common.FSM.Events;
using Common.Mechanics.Factions;
using HarmonyLib;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Replication;
using X2Coop.Runtime;
using X2Coop.Session;
using Xenonauts;
using Xenonauts.Common.Components;
using Xenonauts.Common.Components.Item;
using Xenonauts.Common.Systems;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Data;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.UI;

namespace X2Coop.Probes
{
    /// <summary>
    /// Regression run for the mirror (probe builds, host only). Each step does one normal player
    /// action through the game's own systems, then the guest is compared with the host.
    ///
    ///   -x2coop.script=all | step,step,...   steps run in the given order; run:N = N game days
    ///   -x2coop.scriptPeer=dir               the guest's Logs folder, when the guest runs on this PC
    ///                                        (default: ../../guest/Logs next to the host's own)
    /// Use with hashResumeSpeed=0, hashDumpLevel=2 (both sides) and a large hashEveryMs.
    /// Result lines start with "script:"; the last one is "script: DONE".
    /// </summary>
    internal static class HostScript
    {
        private enum Phase { Off, Wait, Baseline, Act, Second, Run, Settle, Hash, Verdict, Done }

        private const float ReadyTimeout = 120f, StepTimeout = 45f, RunTimeout = 300f;

        // Guest log lines that fail a step wherever they appear.
        private static readonly string[] Bad =
        {
            "[ERROR]", "stream broken", "resync", "guard: listener fault contained",
            " threw", "guest exception(s) correlated", "apply set",
        };
        // Lines that are only news the first time a kind of them is seen.
        private static readonly string[] Note = { "guard:", "firewall:", "cascade:", "[WARN]" };

        // Differences that are not the mirror's doing. The clock's timeline is polled, so it may lag
        // one poll. The group index is ordered by joining. A save leaves out components equal to
        // their template, and for these two the game compares list members by reference, so only
        // the host leaves them out.
        private static bool Harmless(string key, string diff)
        {
            return key.EndsWith("TimelineComponent", StringComparison.Ordinal)
                || key.EndsWith("GroupManagerComponent", StringComparison.Ordinal)
                || (diff.StartsWith("guest only", StringComparison.Ordinal)
                    && (key.EndsWith("ACAbilityDefinitionsComponent", StringComparison.Ordinal)
                        || key.EndsWith("AssignmentEffectsComponent", StringComparison.Ordinal)));
        }

        private static Phase _phase = Phase.Wait;
        private static List<string> _steps;
        private static int _n;
        private static float _at, _runEnd;
        private static DateTime _runTo;
        private static string _result, _peer, _guestLog;
        private static long _guestPos;
        private static int _verdicts, _ok, _skip, _fail;
        private static long _seq;
        private static readonly List<string> Silent = new List<string>();
        private static bool _wasReady;
        private static readonly HashSet<string> Kinds = new HashSet<string>();
        private static Dictionary<string, string> _diffs = new Dictionary<string, string>();
        private static readonly Dictionary<string, Func<World, string>> Acts = HostScriptSteps.All();

        internal static bool Finished { get { return _phase == Phase.Done || _phase == Phase.Off; } }

        internal static void Tick(Runner r)
        {
            if (_phase == Phase.Done && _at > 0f && Time.realtimeSinceStartup > _at)
            {
                // Free the test slot at once; scriptQuit=0 keeps the host up.
                _at = 0f;
                if (DebugSettings.GetInt("scriptQuit", DebugSettings.GetInt("haul", 0) > 0 ? 0 : 1) != 0) { Application.Quit(); }
            }
            if (_phase == Phase.Off || _phase == Phase.Done) { return; }
            try { Pump(r); }
            catch (Exception ex) { Log.Exception("script", ex); Summary(); }
        }

        // The test campaign leaves its story goals alone, so the game ends it on day 4 and stops the clock.
        internal static void HoldGameOver()
        {
            var pre = new HarmonyMethod(typeof(HostScript), nameof(NoGameOver));
            foreach (Type t in new[] { typeof(StrategyGameOverSystem), typeof(global::Xenonauts.Common.GameOvers.GameOverSystem) })
            {
                foreach (var m in AccessTools.GetDeclaredMethods(t).Where(x => x.Name == "TryStartGameOver"))
                {
                    new Harmony("x2coop.probe.script").Patch(m, pre);
                }
            }
        }

        private static bool NoGameOver()
        {
            Log.Info("script:   game over held back");
            return false;
        }

        internal static bool Ready(Runner r)
        {
            return r.Transport != null && r.Transport.CurrentRole == NetTransport.Role.Host
                && SessionHost.GuestPeerId >= 0 && !MirrorState.HostJoinFreeze
                && DeltaSender.PosSent != 0 && ScreenGuard.StrategyWorld != null;
        }

        private static void Pump(Runner r)
        {
            float now = Time.realtimeSinceStartup;
            if (_steps == null)
            {
                string s = DebugSettings.Get("script");
                if (string.IsNullOrEmpty(s) && DebugSettings.GetInt("haul", 0) > 0) { s = DebugSettings.Get("haulScript"); if (string.IsNullOrEmpty(s)) { s = "more"; } }
                if (string.IsNullOrEmpty(s)) { _phase = Phase.Off; return; }
                _steps = (s == "all" ? HostScriptSteps.Default : s == "more" ? HostScriptSteps.MoreList : s).Split(',').ToList();
                _peer = DebugSettings.Get("scriptPeer");
                if (string.IsNullOrEmpty(_peer))
                {
                    _peer = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Log.FilePath), "../../guest/Logs"));
                }
                WorldHash.PeerDumpDir = _peer;
                HoldGameOver();
                _at = now;
            }
            bool ready = Ready(r);
            if (!ready)
            {
                if (_wasReady && _phase != Phase.Wait)
                {
                    _wasReady = false;
                    _result = (_result ?? "ok") + " | GUEST LOST OR RELOADED";
                    Finish(r, false);
                    if (_phase != Phase.Done) { _phase = Phase.Wait; _at = now; }
                    return;
                }
                if (_phase == Phase.Wait && _n > 0 && now - _at > ReadyTimeout)
                {
                    Log.Warn("script: guest did not come back");
                    Summary();
                }
                return;
            }
            _wasReady = true;
            World w = ScreenGuard.StrategyWorld;
            switch (_phase)
            {
                case Phase.Wait:
                    // The first verdict (hashOnReadyMs) is the baseline every step is compared with.
                    if (WorldHash.Verdicts > _verdicts || (_at > 0 && now - _at > 20f && !WorldHash.Busy))
                    {
                        ReadGuestLog(true);
                        _phase = Phase.Baseline;
                        _verdicts = WorldHash.Verdicts;
                        WorldHash.RequestNow(r, "script baseline");
                        _at = now;
                    }
                    break;
                case Phase.Baseline:
                    if (WorldHash.Verdicts == _verdicts && now - _at < StepTimeout) { break; }
                    _verdicts = WorldHash.Verdicts;
                    _seq = WorldHash.LastSeq;
                    string b0;
                    Compare(out b0);
                    ReadGuestLog(true);
                    Log.Info("script: baseline " + (WorldHash.LastMatch ? "MATCH" : "MISMATCH")
                        + " seq=" + WorldHash.LastSeq + b0);
                    _phase = Phase.Act;
                    break;
                case Phase.Act:
                    Begin(w, now);
                    break;
                case Phase.Second:
                    if (now - _at < 0.4f) { break; }
                    Do(HostScriptSteps.Second, w);
                    _at = now;
                    if (_result == null) { break; } // a third part follows
                    _phase = Phase.Settle;
                    break;
                case Phase.Run:
                    if (HostScriptSteps.Now(w) >= _runTo || now > _runEnd)
                    {
                        if (HostScriptSteps.Now(w) < _runTo) { _result = "FAIL clock stuck at " + HostScriptSteps.Now(w); }
                        w.HandleEvent(TimeControlCommand.Pause());
                        _phase = Phase.Settle;
                        _at = now;
                        break;
                    }
                    if (now >= _at) { _at = now + 0.25f; HostScriptSteps.KeepRunning(w); }
                    break;
                case Phase.Settle:
                    if (now - _at < 0.4f || WorldHash.Busy) { break; }
                    _verdicts = WorldHash.Verdicts;
                    WorldHash.RequestNow(r, "script " + _steps[_n]);
                    _phase = Phase.Verdict;
                    _at = now;
                    break;
                case Phase.Verdict:
                    if (WorldHash.Verdicts == _verdicts && now - _at < StepTimeout) { break; }
                    if (WorldHash.Verdicts != _verdicts && now - _at < 0.2f) { break; }
                    if (WorldHash.Verdicts == _verdicts) { _result += " | NO HASH ANSWER"; }
                    Finish(r, WorldHash.Verdicts != _verdicts);
                    break;
            }
        }

        private static void Begin(World w, float now)
        {
            string s = _steps[_n];
            Log.Info("script: begin [" + (_n + 1) + "/" + _steps.Count + "] " + s);
            _phase = Phase.Settle;
            _at = now;
            int c = s.IndexOf(':');
            string name = c < 0 ? s : s.Substring(0, c), arg = c < 0 ? null : s.Substring(c + 1);
            if (name == "run" || name == "month")
            {
                DateTime t = HostScriptSteps.Now(w);
                _runTo = name == "month" ? new DateTime(t.Year, t.Month, 1).AddMonths(1).AddHours(6)
                    : t.AddDays(double.Parse(arg ?? "1", System.Globalization.CultureInfo.InvariantCulture));
                _runEnd = now + RunTimeout;
                _result = "ok to " + _runTo.ToString("yyyy-MM-dd HH:mm");
                _phase = Phase.Run;
                return;
            }
            Func<World, string> act;
            if (!Acts.TryGetValue(name, out act)) { _result = "FAIL unknown step"; return; }
            HostScriptSteps.Arg = arg;
            Do(act, w);
            if (_result == null) { _phase = Phase.Second; }
        }

        private static void Do(Func<World, string> act, World w)
        {
            try { _result = act(w); }
            catch (Exception ex)
            {
                _result = "FAIL " + ex.GetType().Name + ": " + ex.Message;
                Log.Exception("script step " + _steps[_n], ex);
            }
        }

        private static void Finish(Runner r, bool hashed)
        {
            string diff = string.Empty;
            bool clean = !hashed || Compare(out diff);
            string log = ReadGuestLog(false);
            bool skip = _result.StartsWith("skip", StringComparison.Ordinal);
            bool ok = clean && hashed && log.IndexOf("BAD", StringComparison.Ordinal) < 0
                && !_result.StartsWith("FAIL", StringComparison.Ordinal);
            if (!ok) { _fail++; } else if (skip) { _skip++; } else { _ok++; }
            // Proves little: the step changed nothing that is sent. True for the clock buttons and an open window.
            bool silent = ok && !skip && hashed && WorldHash.LastSeq == _seq;
            if (silent) { Silent.Add(_steps[_n]); }
            if (hashed) { _seq = WorldHash.LastSeq; }
            Log.Info("script: [" + (_n + 1) + "/" + _steps.Count + "] " + _steps[_n] + " "
                + (ok ? (skip ? "SKIP" : "PASS") : "FAIL") + " | " + _result
                + (hashed ? " | hash " + (WorldHash.LastMatch ? "MATCH" : "MISMATCH") + " seq=" + WorldHash.LastSeq : "")
                + (silent ? " | nothing was sent" : "") + diff + log);
            _result = null;
            _n++;
            _phase = Phase.Act;
            if (_n >= _steps.Count) { Summary(); }
        }

        private static void Summary()
        {
            Log.Info("script: DONE pass=" + _ok + " skip=" + _skip + " fail=" + _fail
                + " of " + _steps.Count + " | still different: " + Group(_diffs.Keys)
                + (Silent.Count > 0 ? " | sent nothing: " + string.Join(",", Silent.ToArray()) : ""));
            _phase = Phase.Done;
            _at = Time.realtimeSinceStartup + 2f;
        }

        // ---- comparing -------------------------------------------------------

        private static string Group(IEnumerable<string> keys)
        {
            string s = string.Join(", ", keys.GroupBy(k => k.Substring(k.IndexOf('\t') + 1))
                .OrderByDescending(g => g.Count()).Take(12)
                .Select(g => g.Key.Substring(g.Key.LastIndexOf('.') + 1) + " x" + g.Count()).ToArray());
            return s.Length == 0 ? "nothing" : s;
        }

        /// <summary>True when nothing new differs. Differences seen before are only counted.</summary>
        internal static bool Compare(out string text)
        {
            text = string.Empty;
            string g = WorldHash.DumpPathFor("guest", WorldHash.LastSeq);
            string h = WorldHash.DumpPathFor("host", WorldHash.LastSeq);
            if (WorldHash.LastMatch)
            {
                if (_diffs.Count > 0) { text = " | healed " + Group(_diffs.Keys); }
                _diffs.Clear();
                Drop(g);
                Drop(h);
                return true;
            }
            Dictionary<string, string> hd = Load(h), gd = Load(g);
            if (hd == null || gd == null) { text = " | no dump to compare"; return false; }
            var diffs = new Dictionary<string, string>();
            foreach (var kv in hd)
            {
                string o;
                if (!gd.TryGetValue(kv.Key, out o)) { diffs[kv.Key] = "host only " + Cut(kv.Value, 160); }
                else if (o != kv.Value) { diffs[kv.Key] = Cut(CanonicalJson.Diff(kv.Value, o), 400); }
            }
            foreach (var kv in gd)
            {
                if (!hd.ContainsKey(kv.Key)) { diffs[kv.Key] = "guest only " + Cut(kv.Value, 160); }
            }
            List<string> fresh = diffs.Keys.Where(k => !_diffs.ContainsKey(k)).ToList();
            List<string> healed = _diffs.Keys.Where(k => !diffs.ContainsKey(k)).ToList();
            _diffs = diffs;
            List<string> real = fresh.Where(k => !Harmless(k, diffs[k])).ToList();
            if (fresh.Count > 0) { text += " | NEW " + Group(fresh); }
            if (healed.Count > 0) { text += " | healed " + Group(healed); }
            foreach (string k in real.Take(14)) { Log.Info("script:   diff " + k.Replace('\t', ' ') + " " + diffs[k]); }
            if (real.Count == 0) { Drop(g); Drop(h); }
            return real.Count == 0;
        }

        private static string Cut(string s, int n)
        {
            return s == null ? "?" : s.Length <= n ? s : s.Substring(0, n) + "...";
        }

        private static void Drop(string path)
        {
            try { if (path != null) { File.Delete(path); } } catch { }
        }

        private static Dictionary<string, string> Load(string path)
        {
            if (path == null || !File.Exists(path)) { return null; }
            var d = new Dictionary<string, string>();
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sr = new StreamReader(f))
            {
                string l;
                while ((l = sr.ReadLine()) != null)
                {
                    if (l.Length == 0 || l[0] == '#') { continue; }
                    string[] p = l.Split(new[] { '\t' }, 4);
                    if (p.Length >= 3) { d[p[0] + "\t" + p[1]] = p.Length > 3 ? p[3] : p[2]; }
                }
            }
            return d;
        }

        private static string ReadGuestLog(bool learn)
        {
            if (!Directory.Exists(_peer)) { return " | guest log not readable"; }
            var bad = new List<string>();
            var note = new List<string>();
            try
            {
                if (_guestLog == null)
                {
                    _guestLog = Directory.GetFiles(_peer, "x2coop-*.log").OrderByDescending(File.GetLastWriteTime).FirstOrDefault();
                    if (_guestLog == null) { return " | guest log not found"; }
                }
                using (var f = new FileStream(_guestLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    f.Seek(_guestPos, SeekOrigin.Begin);
                    var buf = new byte[f.Length - _guestPos];
                    int n = f.Read(buf, 0, buf.Length);
                    int end = Array.LastIndexOf(buf, (byte)'\n', Math.Max(0, n - 1)) + 1;
                    _guestPos += end;
                    foreach (string l in Encoding.UTF8.GetString(buf, 0, end).Split('\n'))
                    {
                        int at = l.IndexOf("[X2Coop]", StringComparison.Ordinal);
                        if (at < 0) { continue; }
                        string m = l.Substring(at + 9).Trim();
                        string kind = new string(m.Select(c => char.IsDigit(c) ? '#' : c).ToArray()).Replace("#", "");
                        kind = Cut(kind, 110);
                        bool isBad = Bad.Any(p => m.IndexOf(p, StringComparison.Ordinal) >= 0);
                        if (!isBad && !Note.Any(p => m.IndexOf(p, StringComparison.Ordinal) >= 0)) { continue; }
                        bool isNew = Kinds.Add(kind);
                        if (learn) { continue; }
                        if (isBad) { bad.Add(m); } else if (isNew) { note.Add(m); }
                    }
                }
            }
            catch (Exception ex) { return " | guest log: " + ex.GetType().Name; }
            foreach (string l in bad.Take(6)) { Log.Info("script:   guest BAD " + Cut(l, 300)); }
            foreach (string l in note.Take(8)) { Log.Info("script:   guest new " + Cut(l, 220)); }
            return (bad.Count > 0 ? " | guest BAD lines " + bad.Count : "") + (note.Count > 0 ? " | guest new lines " + note.Count : "");
        }
    }
}
#endif
