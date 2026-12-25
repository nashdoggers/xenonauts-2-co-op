#if X2COOP_PROBES
// Chungus integration: Nash Doggers. Test builds only.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Artitas;
using Common.FSM.Events;
using HarmonyLib;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Orders;
using X2Coop.Replication;
using X2Coop.Runtime;
using X2Coop.Session;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Systems;

namespace X2Coop.Probes
{
    /// <summary>
    /// Months of play with nobody at the keyboard. -x2coop.haul=&lt;game days&gt; on both sides.
    /// Host: top speed, one random player action every haulActMs, a world comparison every haulHashDays,
    /// a quick save and a load of it every haulReloadDays. Guest: one random order every haulActMs, leaves
    /// and rejoins every haulLeaveMs, asks for a resync now and then. haulSeed picks the dice.
    /// Lines start with "haul:"; the last one of the host is "haul: DONE".
    /// </summary>
    internal static class HostHaul
    {
        private const string HostActs =
            "build,build,build-cancel,build-off,build-on,build-demolish,finish,hire-soldier,hire-scientist,hire-engineer,"
            + "fire-soldier,fire-scientist,fire-engineer,staff-off,staff-on,stock,sell,research-start,research-start,research-order,"
            + "research-cancel,make-start,make-start,make-more,make-less,make-order,make-cancel,make-out,equip,equip,unequip,loadout,"
            + "loadout-new,loadout-delete,rename-soldier,squad-out,squad-in,squad-rename,base,lift,build-out,build-out,rename-base,"
            + "move-soldier,move-scientist,move-engineer,back-soldier,back-scientist,back-engineer,move-items,craft-buy,craft-disarm,"
            + "craft-arm,craft-damage,craft-move,craft-sell,craft-rename,region,recruit,notes,screens,demolish-hangar";

        private enum Phase { Wait, Play, Stop, Verdict, Save, Load, Away, Done }

        private static Phase _phase = Phase.Wait;
        private static System.Random _dice;
        private static Dictionary<string, Func<World, string>> _acts;
        private static readonly SortedDictionary<string, int[]> Tally = new SortedDictionary<string, int[]>();
        private static DateTime _from, _lastDay, _nextHash, _nextReload;
        private static float _at, _next, _nextAct, _nextNote, _clockAt;
        private static DateTime _clock;
        private static string _second;
        private static int _days, _verdicts, _match, _differ, _none, _reloads, _stuck, _joins;
        private static bool _started, _ready, _saved;

        internal static void Tick(Runner r)
        {
            if (_phase == Phase.Done) { return; }
            if (_days == 0) { _days = DebugSettings.GetInt("haul", 0); if (_days == 0) { _phase = Phase.Done; return; } }
            if (r.Transport == null) { return; }
            float now = Time.realtimeSinceStartup;
            if (_dice == null) { _dice = new System.Random(DebugSettings.GetInt("haulSeed", 1)); _nextNote = now + 5f; }
            if (now >= _nextNote) { _nextNote = now + 15f; Note(r); if (++_notes % 4 == 0 && _started && Tally.Count > 0) { Log.Info("haul: so far " + Score()); } }
            try
            {
                if (r.Transport.CurrentRole == NetTransport.Role.Host) { Host(r, now); } else { Guest(r, now); }
            }
            catch (Exception ex) { Log.Exception("haul", ex); _at = _nextAct = now + 3f; }
        }

        private static void Note(Runner r)
        {
            World w = ScreenGuard.StrategyWorld;
            bool host = r.Transport.CurrentRole == NetTransport.Role.Host;
            int peer = host ? SessionHost.GuestPeerId : r.Transport.ServerPeerId;
            Log.Info("haul: " + (host ? "host " : "guest ") + LeaveProbe.Memory()
                + " entities=" + (w == null ? -1 : w.EntityManager.AliveEntitiesCount()) + " bytesQueued=" + (peer < 0 ? -1 : r.Transport.QueuedBytes(peer))
                + (host ? " phase=" + _phase + " date=" + (w == null || !_started || !HostScript.Ready(r) ? "-" : HostScriptSteps.Now(w).ToString("yyyy-MM-dd HH:mm"))
                    : " mode=" + MirrorState.Mode + " waiting=" + StateApplier.PendingMsgs));
        }

        // ---- host ------------------------------------------------------------

        private static void Host(Runner r, float now)
        {
            bool ready = HostScript.Ready(r);
            if (ready != _ready)
            {
                _ready = ready;
                if (ready) { _joins++; }
                Log.Info("haul: guest " + (ready ? "here" : "away") + " joins=" + _joins + " phase=" + _phase);
            }
            World w = ScreenGuard.StrategyWorld;
            switch (_phase)
            {
                case Phase.Wait:
                    if (!ready) { _at = 0f; return; }
                    if (!HostScript.Finished) { return; } // the steps come first
                    if (_at == 0f) { _at = now + 6f; return; }
                    if (now < _at || WorldHash.Busy) { return; }
                    if (!_started) { Start(w); }
                    _phase = Phase.Play;
                    break;
                case Phase.Play:
                    if (w == null || !ScreenGuard.IsOnStrategy || MirrorState.HostJoinFreeze) { return; }
                    Play(r, w, now, ready);
                    break;
                case Phase.Stop:
                    if (!ready) { _phase = Phase.Play; return; }
                    if (now < _at || WorldHash.Busy) { return; }
                    _verdicts = WorldHash.Verdicts;
                    WorldHash.RequestNow(r, "haul");
                    _phase = Phase.Verdict;
                    _at = now + 45f;
                    break;
                case Phase.Verdict:
                    if (WorldHash.Verdicts == _verdicts && now < _at && ready) { return; }
                    if (WorldHash.Verdicts == _verdicts) { _none++; Log.Warn("haul: no hash answer, guest here=" + ready); }
                    else
                    {
                        string diff;
                        bool ok = HostScript.Compare(out diff);
                        if (ok) { _match++; } else { _differ++; }
                        Log.Info("haul: hash " + (WorldHash.LastMatch ? "MATCH" : ok ? "harmless" : "MISMATCH") + " " + HostScriptSteps.Now(w).ToString("yyyy-MM-dd HH:mm") + " seq=" + WorldHash.LastSeq + diff);
                    }
                    if ((HostScriptSteps.Now(w) - _from).TotalDays >= _days) { End(); return; }
                    _phase = HostScriptSteps.Now(w) >= _nextReload ? Phase.Save : Phase.Play;
                    _saved = false;
                    break;
                case Phase.Save:
                    if (!LeaveProbe.Run(r, "save")) { return; }
                    _saved = true;
                    _nextReload = HostScriptSteps.Now(w).AddDays(DebugSettings.GetInt("haulReloadDays", 30));
                    _at = now + 12f; // play on: this part is lost again
                    _phase = Phase.Play;
                    break;
                case Phase.Load:
                    if (!LeaveProbe.Run(r, "load")) { return; }
                    _saved = false;
                    _reloads++;
                    _phase = Phase.Away;
                    _at = now + 5f;
                    break;
                case Phase.Away:
                    if (now < _at || w == null || !LeaveProbe.Run(r, "back")) { return; }
                    Log.Info("haul: host back on the map, " + HostScriptSteps.Now(w));
                    DateTime d = HostScriptSteps.Now(w);
                    _nextHash = d.AddDays(1);
                    _clock = d;
                    _at = 0f;
                    _phase = Phase.Wait;
                    break;
            }
        }

        private static void Start(World w)
        {
            _started = true;
            _acts = HostScriptSteps.All();
            _from = _lastDay = _clock = HostScriptSteps.Now(w);
            _nextHash = _from.AddDays(1);
            _nextReload = _from.AddDays(DebugSettings.GetInt("haulReloadDays", 30));
            WorldHash.PeerDumpDir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Log.FilePath), "../../guest/Logs"));
            HostScript.HoldGameOver();
            foreach (string s in HostScriptSteps.BaseCount(w) > 0 ? new[] { "cash", "stock" } : new[] { "cash", "base", "stock" }) { Act(w, s); }
            Research.ResearchLink.HostAllows = true;
            AccessTools.PropertySetter(typeof(EngineeringLink), "Allowed").Invoke(null, new object[] { true });
            BuildLink.HostAllowed = true;
            AircraftLink.Allow(true);
            Log.Info("haul: start " + _from + " for " + _days + " days");
        }

        private static void Play(Runner r, World w, float now, bool ready)
        {
            if (now >= _next)
            {
                _next = now + 0.25f;
                if (_second == null) { HostScriptSteps.KeepRunning(w); }
            }
            DateTime d = HostScriptSteps.Now(w);
            if (d != _clock) { _clock = d; _clockAt = now; }
            else if (now - _clockAt > 20f) { _stuck++; _clockAt = now; Log.Warn("haul: clock stands at " + d + " screen " + HostScriptSteps.UiState(w)); }
            if (now >= _nextAct)
            {
                _nextAct = now + DebugSettings.GetInt("haulActMs", 1500) / 1000f;
                string s = _second;
                if (s != null) { _nextAct = now + 0.4f; Finish(s, HostScriptSteps.Second, w); return; }
                string[] all = HostActs.Split(',');
                if (_acts != null && w.GetSystem<TimeTransitionSystem>() != null) { Act(w, all[_dice.Next(all.Length)]); }
            }
            if (_second != null) { return; }
            if (_saved && now >= _at) { _phase = Phase.Load; return; }
            if (!_saved && ready && d >= _nextHash)
            {
                _nextHash = d.AddDays(DebugSettings.GetInt("haulHashDays", 5));
                w.HandleEvent(TimeControlCommand.Pause());
                _phase = Phase.Stop;
                _at = now + 0.5f;
            }
        }

        private static void Act(World w, string name)
        {
            if (name != "cash" && HostScriptSteps.Cash(w) < 2e6f) { Finish("cash", _acts["cash"], w); }
            HostScriptSteps.Arg = null;
            Finish(name, _acts[name], w);
        }

        private static void Finish(string name, Func<World, string> act, World w)
        {
            string res;
            try { res = act(w); }
            catch (Exception ex) { res = "FAIL " + ex.GetType().Name + ": " + ex.Message; Log.Exception("haul act " + name, ex); }
            _second = res == null ? name : null;
            if (res == null) { return; }
            int[] n;
            if (!Tally.TryGetValue(name, out n)) { Tally[name] = n = new int[3]; }
            n[res.StartsWith("ok", StringComparison.Ordinal) ? 0 : res.StartsWith("skip", StringComparison.Ordinal) ? 1 : 2]++;
            if (!res.StartsWith("skip", StringComparison.Ordinal)) { Log.Info("haul: act " + name + " " + res); }
        }

        private static int _notes;

        private static string Score()
        {
            return "match=" + _match + " mismatch=" + _differ + " noAnswer=" + _none + " joins=" + _joins + " loads=" + _reloads + " clockStood=" + _stuck
                + " acts ok/skip/fail: " + string.Join(" ", Tally.Select(k => k.Key + "=" + k.Value[0] + "/" + k.Value[1] + "/" + k.Value[2]).ToArray());
        }

        private static void End()
        {
            Log.Info("haul: DONE " + Score());
            _phase = Phase.Done;
            if (DebugSettings.GetInt("haulQuit", 1) != 0) { Application.Quit(); }
        }

        // ---- guest -----------------------------------------------------------

        private static float _leaveAt, _resumeAt;
        private static bool _left;
        private static int _orders;

        private static void Guest(Runner r, float now)
        {
            int leave = DebugSettings.GetInt("haulLeaveMs", 100000);
            if (_left)
            {
                if (now < _leaveAt) { return; }
                _left = false;
                _leaveAt = now + leave / 1000f;
                Log.Info("haul: guest rejoins");
                r.Transport.Connect("127.0.0.1", DebugSettings.GetInt("port", Protocol.DefaultPort));
                return;
            }
            if (MirrorState.Mode != MirrorMode.Active) { _nextAct = now + 2f; return; }
            if (!_started && BuildLink.GuestView == null) { return; } // the host opens this when its steps are done
            _started = true;
            if (_leaveAt == 0f) { _leaveAt = now + leave / 1000f; }
            if (now >= _leaveAt && leave > 0)
            {
                Log.Info("haul: guest leaves");
                r.Transport.Stop();
                _left = true;
                _leaveAt = now + 5f;
                return;
            }
            if (_resumeAt > 0f && now >= _resumeAt) { _resumeAt = 0f; Time2(TimeAction.Resume); }
            if (now < _nextAct) { return; }
            _nextAct = now + DebugSettings.GetInt("haulActMs", 1500) / 1000f;
            string did = Order(r, now);
            if (did != null) { _orders++; Log.Info("haul: guest order " + _orders + " " + did); }
        }

        private static void Time2(TimeAction a) { AccessTools.Method(typeof(TimeLink), "Ask").Invoke(null, new object[] { a, 0 }); }

        private static T Any<T>(IList<T> l) { return l[_dice.Next(l.Count)]; }

        private static string Order(Runner r, float now)
        {
            BuildViewMsg b = BuildLink.GuestView;
            switch (_dice.Next(11))
            {
                case 0:
                case 1:
                    ResearchViewMsg v = Research.ResearchLink.GuestView;
                    if (v == null || Research.ResearchLink.Waiting) { return null; }
                    Research.ResearchLink.Order(Any(v.Keys));
                    return "research";
                case 2:
                case 3:
                    EngineeringViewMsg e = EngineeringLink.GuestView;
                    if (e == null || e.Bases.Length == 0 || EngineeringLink.Waiting) { return null; }
                    EngineeringBase at = Any(e.Bases);
                    if (at.Queue.Length > 1 && _dice.Next(3) == 0) { return EngineeringLink.Order(EngineeringAction.MoveUp, at, at.Queue[at.Queue.Length - 1].Key, 1) ? "workshop up" : null; }
                    int[] can = Enumerable.Range(0, e.Items.Length).Where(i => at.Can[i] != 0).ToArray();
                    return can.Length > 0 && EngineeringLink.Order(EngineeringAction.Add, at, e.Items[Any(can)].Key, 1 + _dice.Next(3)) ? "workshop add" : null;
                case 4:
                case 5:
                    if (b == null || b.Bases.Length == 0 || b.Types.Length == 0 || BuildLink.Waiting) { return null; }
                    if (BuildLink.GuestConfirm != null)
                    {
                        BuildOrderMsg o = BuildLink.GuestConfirm;
                        return BuildLink.Order(r, new BuildOrderMsg { Action = o.Action, BaseKey = o.BaseKey, Target = o.Target, X = o.X, Y = o.Y, Turned = o.Turned, Quantity = o.Quantity, Confirmed = true }) ? "build, sure" : null;
                    }
                    BuildCellsMsg c = BuildLink.GuestCells;
                    BuildBase site = c == null ? default(BuildBase) : b.Bases.FirstOrDefault(x => x.Key == c.BaseKey);
                    int[] free = c == null || site.Key != c.BaseKey ? new int[0] : Enumerable.Range(0, c.Cells.Length).Where(i => c.Cells[i] != 0).ToArray();
                    if (free.Length > 0 && _dice.Next(3) > 0)
                    {
                        int k = Any(free);
                        return BuildLink.Order(r, new BuildOrderMsg { Action = BuildAction.Construct, BaseKey = c.BaseKey, Target = c.TypeKey,
                            X = (byte)(k % site.Width), Y = (byte)(k / site.Width), Turned = (c.Cells[k] & 1) == 0 }) ? "build" : null;
                    }
                    BuildLink.AskCells(r, Any(b.Bases).Key, Any(b.Types).Key);
                    return null;
                case 6:
                    if (b == null || b.Bases.Length == 0 || BuildLink.Waiting) { return null; }
                    BuildHire[] who = b.Hires.Where(h => h.Action == BuildAction.HireSoldier).ToArray();
                    bool soldier = who.Length > 0 && _dice.Next(2) == 0;
                    return BuildLink.Order(r, soldier ? new BuildOrderMsg { Action = BuildAction.HireSoldier, BaseKey = Any(b.Bases).Key, Target = Any(who).Key, Quantity = 1 }
                        : new BuildOrderMsg { Action = BuildAction.HireStaff, BaseKey = Any(b.Bases).Key, Target = 1 + _dice.Next(2), Quantity = 1 }) ? "hire" : null;
                case 7:
                case 8: return Fly();
                case 9:
                    if (_resumeAt > 0f) { return null; }
                    Time2(TimeAction.Pause);
                    _resumeAt = now + 1.5f;
                    return "pause";
                default:
                    if (_dice.Next(12) == 0) { SessionClient.RequestResync(ResyncReason.ManualRequest, "haul"); return "resync"; }
                    Social.SocialLink.Say("line " + _orders);
                    Social.SocialLink.PlacePing(_dice.Next(2000), _dice.Next(1000));
                    return "chat and ping";
            }
        }

        private static string Fly()
        {
            AircraftViewMsg v = AircraftGuest.View;
            if (v == null || !v.Open || AircraftGuest.Waiting) { return null; }
            AircraftItem[] ready = v.Items.Where(i => i.Kind == AircraftKind.Aircraft && i.CanOrder).ToArray();
            AircraftItem[] goals = v.Items.Where(i => i.Kind == AircraftKind.Ufo || i.Kind == AircraftKind.Site).ToArray();
            AircraftItem[] up = v.Items.Where(i => i.Kind == AircraftKind.Squadron).ToArray();
            var p = new Vector2(_dice.Next(2000), _dice.Next(1000));
            if (up.Length > 0 && (ready.Length == 0 || _dice.Next(2) == 0))
            {
                bool home = _dice.Next(2) == 0;
                return AircraftGuest.Order(home ? AircraftAction.Return : AircraftAction.Redirect, new[] { Any(up).Key }, 0, p) ? (home ? "fly home" : "redirect") : null;
            }
            if (ready.Length == 0) { return null; }
            int goal = goals.Length > 0 && _dice.Next(4) > 0 ? Any(goals).Key : 0;
            return AircraftGuest.Order(AircraftAction.Launch, new[] { Any(ready).Key }, goal, p) ? (goal == 0 ? "launch" : "launch at a target") : null;
        }
    }
}
#endif
