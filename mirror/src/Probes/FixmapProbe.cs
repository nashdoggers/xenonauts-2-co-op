#if X2COOP_PROBES
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Artitas;
using Artitas.Utils;
using Common.Boards;
using HarmonyLib;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Replication;
using X2Coop.Session;
using Xenonauts;
using Xenonauts.Common.Components;
using Xenonauts.Common.Components.Item;
using Xenonauts.Common.Systems;
using Xenonauts.Strategy.Data;
using Xenonauts.Strategy.Systems;

namespace X2Coop.Probes
{
    /// <summary>
    /// Two hidden games play the fixes for the guest's copy of the map. Probe builds only.
    /// -x2coop.fixmap=parts, the same on both sides, in the order they are played:
    ///   cells  the host moves an item between the belts of two soldiers; the guest must never see it in the wrong cell
    ///   drift  the world check gives up on a value, which is then equal again; and a number it doubts goes to a map icon
    ///   drop   the line is lost during a download, twice; the guest keeps the old map, held
    ///   disk   the host is away and the copy that came cannot be written; the guest keeps the old map, held
    /// The host starts a new campaign on the map, the guest joins by itself. A part that goes wrong ends early on both
    /// sides, and the next one is played all the same, from a live map.
    ///
    /// Every check writes "fixmap-NAME: ok ..." or "fixmap-NAME: WRONG expected ... got ...", the last line of a side is
    /// "fixmap: end ok=N wrong=N". The host closes itself after the guest's end.
    ///
    /// What to take out of the mod to see a check fail:
    ///   cells-whole               DeltaSender.FoldMutation: "&amp;&amp; !Carried(w, op.EntityId)"
    ///   drift-settled             DriftWatch.OnReport: the _left.RemoveWhere line
    ///   drift-icon                DriftWatch.Check: the EntityExcluded line in the loop over the suspects
    ///   drop-clock                ClockFreeze.UpdateTimeOnBasePrefix: the block for SaveReceiver.OldCopy
    ///   disk-clock                the same block, and what disk-map names
    ///   drop-map-1, drop-map-2    SaveReceiver.HoldForRejoin: "&amp;&amp; !BackToOldCopy()"
    ///   disk-map                  SaveReceiver.FailLoad: KeepMapDuringBattle() (SessionClient.RetryOnReturn() instead)
    /// </summary>
    internal static class FixmapProbe
    {
        private static readonly string[] Parts = (DebugSettings.Get("fixmap") ?? string.Empty)
            .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
        private static readonly bool IsHost = Environment.GetCommandLineArgs().Contains("-x2coop-host");
        private const int Moves = 8;

        private static readonly Stack<IEnumerator> Running = new Stack<IEnumerator>();
        private static Runtime.Runner _runner;
        private static float _wakeAt;
        private static int _ok, _wrong, _chunks;
        private static int _floor; // while a part is played: how much of Running stays when it throws
        private static bool _began, _met, _abort, _finishing, _swallow, _ate, _failWrite, _through;
        private static string _dir;
        private static string _part; // null between two parts
        private static int _lieEntity = -1, _lieKey, _lies;

        private static float Now { get { return Time.realtimeSinceStartup; } }

        internal static void Tick(Runtime.Runner runner)
        {
            if (Parts.Length == 0 || runner == null || runner.Transport == null || Now < _wakeAt) { return; }
            _runner = runner;
            try
            {
                if (!_began)
                {
                    if (XenonautsMain.Instance == null || Log.FilePath == null) { return; }
                    _began = true;
                    _dir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Log.FilePath), Path.Combine("..", "..")));
                    Log.Info("fixmap: begin " + (IsHost ? "host" : "guest") + " parts=" + string.Join(",", Parts));
                    Running.Push(IsHost ? Host() : Guest());
                }
                if (Running.Count == 0) { return; }
                IEnumerator top = Running.Peek();
                if (!top.MoveNext()) { Running.Pop(); return; }
                if (top.Current is IEnumerator) { Running.Push((IEnumerator)top.Current); }
                else if (top.Current is float) { _wakeAt = Now + (float)top.Current; }
            }
            catch (Exception ex)
            {
                Log.Exception("fixmap", ex);
                Wrong(_part ?? "script", "no exception", ex.GetType().Name + " " + ex.Message);
                if (_floor > 0 && Running.Count > _floor)
                {
                    while (Running.Count > _floor) { Running.Pop(); } // only this part is over
                    return;
                }
                Running.Clear();
                if (_finishing) { return; }
                _abort = true;
                Running.Push(Finish());
            }
        }

        // ------------------------------------------------------------------ what the mod asks

        /// <summary>SaveReceiver.OnSaveChunk: the download has begun, and nothing more of it arrives.</summary>
        internal static bool Swallow() { _chunks++; _ate |= _swallow; return _swallow; }

        /// <summary>SaveReceiver.FinishStream: the host goes into a battle, and the disk is full.</summary>
        internal static void MaybeFailWrite(string path)
        {
            if (!_failWrite) { return; }
            _failWrite = false;
            Notice(SessionNoticeKind.HostLeftStrategy);
            File.WriteAllText(path, "{ half a file");
            Log.Info("fixmap: failing the write");
            throw new IOException("There is not enough space on the disk (probe)");
        }

        /// <summary>DriftWatch.Compare on the guest: one value is reported as different although it is not.</summary>
        internal static void AfterCompare(DriftCheckMsg m, List<int> diffs)
        {
            if (_lieEntity < 0) { return; }
            for (int i = 0; i + 1 < m.Data.Length;)
            {
                int host = m.Data[i++], n = m.Data[i++];
                for (int k = 0; k < n; k++, i += 2)
                {
                    if (host == _lieEntity && m.Data[i] == _lieKey) { _lies++; diffs.Add(host); diffs.Add(_lieKey); diffs.Add(1); }
                }
            }
        }

        // ------------------------------------------------------------------ the log and the other side

        private static bool Check(string name, bool good, string expected, string got)
        {
            if (good) { _ok++; Log.Info("fixmap-" + name + ": ok " + got); } else { Wrong(name, expected, got); }
            return good;
        }

        private static void Wrong(string name, string expected, string got)
        {
            _wrong++;
            Log.Warn("fixmap-" + name + ": WRONG expected " + expected + " got " + got);
        }

        /// <summary>Waits for something. _met says whether it came. A miss is a WRONG, the rest only with <paramref name="check"/>.</summary>
        private static IEnumerator Until(Func<bool> what, float seconds, string name, string expected, bool check = false)
        {
            float from = Now;
            bool gone = false;
            while (!(_met = what()) && Now - from < seconds && !(gone = Gone)) { yield return null; }
            string took = " after " + (Now - from).ToString("0.0") + " s";
            if (!_met) { Wrong(name, expected, (gone ? "the other side gave up, " : "nothing") + took + ", " + State()); }
            else if (check) { Check(name, true, expected, expected + took); }
            else { Log.Info("fixmap: " + name + " there" + took); }
        }

        /// <summary>The other side has ended its script, or its half of the part that is played now.</summary>
        private static bool Gone { get { return Told(IsHost ? "stop-guest" : "stop-host") || (_part != null && Told((IsHost ? "did-" : "off-") + _part)); } }

        private static string State()
        {
            return "role=" + _runner.Transport.CurrentRole + (IsHost ? " guest=" + SessionHost.HasGuest + " freeze=" + MirrorState.HostJoinFreeze
                : " session=" + SessionClient.Status + " mode=" + MirrorState.Mode + " chunks=" + _chunks + " rejoin=" + (Rejoin.Text ?? "-"));
        }

        private static void Tell(string what, string text = "")
        {
            string path = Path.Combine(_dir, "fixmap-" + what);
            File.WriteAllText(path + ".part", text);
            File.Delete(path);
            File.Move(path + ".part", path);
            Log.Info("fixmap: tell " + what + (text.Length > 0 && text.Length < 100 ? "=" + text : ""));
        }

        private static bool Told(string what) { return File.Exists(Path.Combine(_dir, "fixmap-" + what)); }

        private static string Read(string what) { return File.ReadAllText(Path.Combine(_dir, "fixmap-" + what)); }

        private static IEnumerator Hear(string what, float seconds) { return Until(() => Told(what), seconds, "hear-" + what, "the other side to get to " + what); }

        private static IEnumerator Finish()
        {
            _finishing = true;
            string me = IsHost ? "host" : "guest", other = IsHost ? "guest" : "host";
            if (_abort) { Tell("stop-" + me); }
            Log.Info("fixmap: end ok=" + _ok + " wrong=" + _wrong);
            Tell("done-" + me);
            if (!IsHost) { yield break; } // the host's end closes the run
            for (float from = Now; !Told("done-" + other) && Now - from < 30f;) { yield return 0.5f; }
            yield return 1f;
            Log.Info("fixmap: closing the game");
            Application.Quit();
        }

        // ------------------------------------------------------------------ the host

        private static bool GuestReady { get { return SessionHost.HasGuest && !MirrorState.HostJoinFreeze && DeltaSender.PosSent > 0; } }

        private static IEnumerator Host()
        {
            WorldHash.PeerDumpDir = Path.Combine(_dir, Path.Combine("guest", "Logs"));
            HostScript.HoldGameOver();
            yield return Until(() => HostScript.Ready(_runner), 200f, "guest-ready", "a guest on the map");
            _abort = !_met;
            World w = ScreenGuard.StrategyWorld;
            if (_met && !UfoProbe.Bases(w).Any())
            {
                var sys = w.GetSystem<GeoBaseSystem>();
                Entity city = UfoProbe.Cities(w).First(c => !sys.CanBuildGeoBaseHere(c.Position().value, true).Failed);
                Log.Info("fixmap: base " + UfoProbe.Show(sys.BuildGeoBase("Test Base", city.Position().value)));
                yield return 4f;
            }
            foreach (string part in Parts)
            {
                if (_abort) { Wrong(part, "to be played", "no guest on the map, " + State()); continue; }
                Log.Info("fixmap: part " + part);
                _part = part;
                _through = part != "cells" && part != "drift"; // the others are the guest's alone
                _floor = Running.Count;
                Tell("go-" + part);
                if (part == "cells") { yield return HostCells(); }
                else if (part == "drift") { yield return HostDrift(); }
                _floor = 0;
                _part = null;
                if (!_through) { Tell("off-" + part); } // the guest must not wait for the rest of it
                yield return Hear("did-" + part, 260f);
                yield return Until(() => GuestReady, 60f, part + "-ready", "a guest on the map");
                _abort = !_met;
                if (_met) { yield return Same(part + "-same"); }
            }
            yield return Finish();
        }

        /// <summary>
        /// Both worlds must be the same. A first difference may still be on its way, so there is a second look. A question
        /// that gets no answer is none: one that was asked while the guest was away stays open for a while.
        /// </summary>
        private static IEnumerator Same(string name)
        {
            string text = "no answer";
            bool same = false;
            for (int look = 0, asked = 0; look < 2 && asked < 4 && !same; asked++)
            {
                if (asked > 0) { yield return 4f; }
                for (float from = Now; (WorldHash.Busy || !GuestReady) && Now - from < 12f;) { yield return 0.2f; }
                int before = WorldHash.Verdicts;
                WorldHash.RequestNow(_runner, "fixmap");
                for (float from = Now; WorldHash.Verdicts == before && Now - from < 20f;) { yield return 0.2f; }
                if (WorldHash.Verdicts == before) { continue; }
                text = "a difference, seq=" + WorldHash.LastSeq;
                same = WorldHash.LastMatch || (look > 0 && HostScript.Compare(out text));
                if (same) { text = "seq=" + WorldHash.LastSeq + (WorldHash.LastMatch ? " equal" : " only known differences" + text); }
                look++;
            }
            Check(name, same, "the same world on both sides", text);
        }

        // ------------------------------------------------------------------ cells

        private static string Cell(Entity item)
        {
            Vector3 p = item.HasPosition() ? item.Position().value : new Vector3(-1f, -1f, -1f);
            return string.Format(CultureInfo.InvariantCulture, "{0:0.##},{1:0.##},{2:0.##}", p.x, p.y, p.z);
        }

        /// <summary>What really lies in a belt. An item that is only asked for has a cell too.</summary>
        private static List<Entity> Things(Entity belt)
        {
            return belt.HasInventory() ? belt.Inventory().Values.Where(x => x.HasPosition() && !XenonautsArchetypes.ItemRequest.Accepts(x)).ToList() : new List<Entity>();
        }

        private static bool Put(World w, Entity b, Entity item, Entity to, Address cell, out string why)
        {
            // As the armoury does it when an item is dropped on a cell. Without an item to swap with, only a free cell takes it.
            var at = new PositionData { Address = cell, Direction = Direction.Construct(Quaternion.identity) };
            var r = w.GetSystem<StrategyInventorySystem>().TryAddOrSwap(to, Optional<Entity>.None, item.Carrier().Value, item, true,
                HostScriptSteps.Params(b), new Optional<PositionData>(at), Prerequisite.Types.All, true);
            why = string.Join("; ", r.RawMessages.Take(2).ToArray());
            return r.Succeeded && ReferenceEquals(item.Carrier().Value, to);
        }

        /// <summary>
        /// Moves an item to another soldier's belt and says where it was and is. The belt is the only thing with cells a
        /// soldier carries: the pack's board is 0 by 0 (template slot_backpack). Soldiers who are not in the ship have
        /// requests in their belts, not items.
        /// </summary>
        private static Entity Find(World w, Entity b, out Entity from, out Entity to, out Address cellFrom, out Address cellTo, out string seen)
        {
            from = to = null;
            cellFrom = cellTo = default(Address);
            List<Entity> soldiers = HostScriptSteps.Soldiers(w).Where(s => s.HasInventorySlots()).ToList();
            List<Entity> belts = soldiers.SelectMany(s => s.InventorySlots().Values)
                .Where(x => x.HasBoard() && x.Board().value.Slots.Any()).OrderByDescending(x => Things(x).Any()).ThenBy(x => x.ID).ToList();
            int things = 0, tried = 0;
            string why = "-";
            foreach (Entity a in belts)
            {
                foreach (Entity i in Things(a))
                {
                    things++;
                    Vector3 old = i.Position().value;
                    List<Address> home = a.Board().value.Slots.Select(x => x.address).Where(x => x.position == old).ToList();
                    if (home.Count == 0) { why = "no cell at " + Cell(i); continue; }
                    foreach (Entity c in belts.Where(x => x != a))
                    {
                        foreach (Address cell in c.Board().value.Slots.Select(x => x.address).Reverse())
                        {
                            if (cell.position == old || tried >= 500) { continue; }
                            tried++;
                            if (!Put(w, b, i, c, cell, out why)) { continue; }
                            from = a; to = c; cellFrom = home[0]; cellTo = cell;
                            seen = "after " + tried + " tries";
                            return i;
                        }
                    }
                }
            }
            seen = "none in " + tried + " tries, " + soldiers.Count + " soldiers, " + belts.Count + " belts, " + things + " items in them, last answer: " + why;
            return null;
        }

        private static IEnumerator HostCells()
        {
            World w = ScreenGuard.StrategyWorld;
            Entity b = UfoProbe.Bases(w).First(), item, from, to;
            Address cellFrom, cellTo;
            string text;
            for (float t = Now; (item = Find(w, b, out from, out to, out cellFrom, out cellTo, out text)) == null && Now - t < 20f;) { yield return 1f; }
            if (item == null) { Wrong("cells", "an item that fits in another soldier's belt", text); yield break; }
            Log.Info("fixmap: item " + UfoProbe.Show(item) + " from " + from.ID + " to " + to.ID + " " + text);
            Tell("item", item.ID.ToString(CultureInfo.InvariantCulture));
            yield return Hear("item-seen", 15f);
            if (!_met) { yield break; }
            yield return 1f;
            var moves = new List<string>();
            for (int n = 0; n < Moves; n++)
            {
                bool back = n % 2 == 0;
                long at = DateTime.UtcNow.Ticks;
                if (!Put(w, b, item, back ? from : to, back ? cellFrom : cellTo, out text)) { Wrong("cells", "move " + n + " to work", "refused: " + text); yield break; }
                moves.Add(at + "|" + item.Carrier().Value.ID + "|" + Cell(item));
                yield return 0.75f + 0.06f * n; // at another moment of the slow lane's half second each time
            }
            Log.Info("fixmap: moved " + UfoProbe.Show(item) + " " + string.Join(" ; ", moves.ToArray()));
            Tell("moves", string.Join("\n", moves.ToArray()));
            _through = true;
        }

        private static IEnumerator GuestCells()
        {
            yield return Hear("item", 30f);
            if (!_met) { yield break; }
            int host = int.Parse(Read("item"));
            var seen = new List<KeyValuePair<long, string>>();
            Tell("item-seen");
            for (float from = Now; !Told("moves") && !Gone && Now - from < 40f;)
            {
                EntityIdMap map = StateApplier.Map;
                World w = SaveReceiver.MirrorWorld;
                int id = map == null || w == null ? -1 : map.GuestIdLive(host);
                Entity e = id < 0 ? null : w.EntityManager.GetEntity(id);
                string now = e == null ? "nothing" : !e.HasCarrier() ? "-|" + Cell(e) : map.HostIdLive(e.Carrier().Value.ID) + "|" + Cell(e);
                if (seen.Count == 0 || seen[seen.Count - 1].Value != now) { seen.Add(new KeyValuePair<long, string>(DateTime.UtcNow.Ticks, now)); }
                yield return null; // every frame
            }
            if (!Told("moves")) { Wrong("cells", "the host's list of moves", "none"); yield break; }
            Func<long, double> ms = t => t / (double)TimeSpan.TicksPerMillisecond;
            double worst = 0, slowest = 0;
            int whole = 0, came = 0;
            string[] moves = Read("moves").Split('\n');
            foreach (string move in moves)
            {
                int cut = move.IndexOf('|');
                long at = long.Parse(move.Substring(0, cut));
                string want = move.Substring(cut + 1), slot = want.Substring(0, want.IndexOf('|') + 1);
                List<KeyValuePair<long, string>> after = seen.Where(s => s.Key >= at).ToList();
                int there = after.FindIndex(s => s.Value == want), first = after.FindIndex(s => s.Value.StartsWith(slot, StringComparison.Ordinal));
                if (there < 0) { continue; }
                came++;
                double gap = ms(after[there].Key - after[first].Key);
                worst = Math.Max(worst, gap);
                slowest = Math.Max(slowest, ms(after[there].Key - at));
                if (gap < 100) { whole++; }
            }
            Log.Info("fixmap: saw " + string.Join(" ; ", seen.Select(s => s.Key + "|" + s.Value).ToArray()));
            Check("cells-whole", moves.Length == Moves && whole == Moves, Moves + " moves, each with its cell at once",
                came + " of " + moves.Length + " came, " + whole + " with the cell, longest in a wrong cell " + worst.ToString("0") + " ms, slowest " + slowest.ToString("0") + " ms");
        }

        // ------------------------------------------------------------------ drift

        private static object Watch(string field) { return AccessTools.Field(typeof(DriftWatch), field).GetValue(null); }

        private static void Watch(string field, object value) { AccessTools.Field(typeof(DriftWatch), field).SetValue(null, value); }

        /// <summary>The world check without its waits: what it doubts is due now, and with nothing in doubt it looks at one entity.</summary>
        private static void Hurry(int entity)
        {
            var doubts = (IDictionary)Watch("_suspects");
            Watch("_nextAt", 0L);
            foreach (object s in doubts.Values) { AccessTools.Field(s.GetType(), "DueAt").SetValue(s, 0L); }
            if (entity >= 0 && doubts.Count == 0 && !(bool)Watch("_flying")) { Watch("_passAt", 0L); Watch("_cursor", entity); }
        }

        private static IEnumerator HostDrift()
        {
            World w = ScreenGuard.StrategyWorld;
            var doubts = (IDictionary)Watch("_suspects");
            var left = (HashSet<long>)Watch("_left");
            int key = (int)AccessTools.Method(typeof(DriftWatch), "KeyOf").Invoke(null, new object[] { typeof(global::Common.Components.NameComponent) });
            Func<int, long> id = e => ((long)e << 32) | (uint)key;
            yield return Until(() => (bool)Watch("_ready"), 20f, "drift-ready", "the world check to run");
            if (!_met) { yield break; }

            // A value that resending does not help, and that is right again later.
            Entity a = w.CreateEntity(), b = w.CreateEntity();
            a.AddName("fixmap value");
            b.AddName("fixmap icon");
            yield return 1f;
            Tell("lie", a.ID + " " + key);
            yield return Hear("lie-told", 15f);
            if (!_met) { yield break; }
            yield return Until(() => { Hurry(a.ID); return left.Contains(id(a.ID)); }, 40f, "drift-left", "the check to give up on a value", true);
            bool gaveUp = _met;
            Log.Info("fixmap: note \"" + DriftWatch.Note(true) + "\"");
            Tell("truth");
            yield return Hear("truth-told", 15f);
            if (!_met) { yield break; }
            if (gaveUp)
            {
                yield return Until(() => { Hurry(a.ID); return !left.Contains(id(a.ID)); }, 15f, "drift-settled", "the value off the list once it is equal", true);
                Log.Info("fixmap: note \"" + DriftWatch.Note(true) + "\"");
            }

            // The number of something that differed goes to a map icon.
            Tell("lie-2", b.ID + " " + key);
            yield return Hear("lie-2-told", 15f);
            if (!_met) { yield break; }
            yield return Until(() => { Hurry(b.ID); return doubts.Contains(id(b.ID)); }, 20f, "drift-doubt", "a difference at the second entity");
            if (!_met) { yield break; }
            b.AddExcludeFromSerialization();
            int cursor = (int)Watch("_cursor"), sweeps = (int)Watch("_sweeps");
            yield return Until(() => { Hurry(-1); Watch("_passAt", 0L); return !doubts.Contains(id(b.ID)) && ((int)Watch("_cursor") != cursor || (int)Watch("_sweeps") != sweeps); },
                15f, "drift-icon", "the check to go on past a map icon", true);
            b.RemoveExcludeFromSerialization();
            a.Delete();
            b.Delete();
            Tell("drift-over");
            _through = true;
        }

        private static IEnumerator GuestDrift()
        {
            foreach (string lie in new[] { "lie", "lie-2" })
            {
                yield return Hear(lie, 90f);
                if (!_met) { yield break; }
                string[] about = Read(lie).Split(' ');
                _lies = 0;
                _lieKey = int.Parse(about[1]);
                _lieEntity = int.Parse(about[0]);
                Tell(lie + "-told");
                yield return Hear(lie == "lie" ? "truth" : "drift-over", 60f);
                _lieEntity = -1;
                Log.Info("fixmap: told " + _lies + " lies");
                if (!_met) { yield break; }
                if (lie == "lie") { Tell("truth-told"); }
            }
        }

        // ------------------------------------------------------------------ the guest

        private static IEnumerator Guest()
        {
            yield return Until(() => Live, 200f, "map", "the host's map");
            _abort = !_met;
            foreach (string part in Parts)
            {
                if (_abort) { Wrong(part, "to be played", "no live map, or no host, " + State()); continue; }
                yield return Hear("go-" + part, 300f);
                _abort = !_met;
                if (_abort) { continue; }
                Log.Info("fixmap: part " + part);
                _part = part;
                _floor = Running.Count;
                yield return part == "cells" ? GuestCells() : part == "drift" ? GuestDrift() : part == "drop" ? GuestDrop() : GuestDisk();
                _floor = 0;
                _part = null;
                yield return Settle(part);
                _abort = !_met;
                Tell("did-" + part);
            }
            yield return Finish();
        }

        /// <summary>The host's present map is on screen, and no other copy is asked for or on its way.</summary>
        private static bool Live
        {
            get
            {
                return MirrorState.Mode == MirrorMode.Active && SaveReceiver.MirrorWorld != null && SessionClient.Status == "in-session"
                    && !SessionClient.HostBusy && !SessionClient.ResyncRequestInFlight && !Rejoin.Busy;
            }
        }

        /// <summary>However a part ended, nothing is held back or made up any more, and the next one finds a live map.</summary>
        private static IEnumerator Settle(string part)
        {
            _swallow = _failWrite = false;
            _lieEntity = -1;
            if (SessionClient.HostBusy) { Notice(SessionNoticeKind.HostReturned); }
            if (_ate) { Vanish(); } // a download with a hole in it never ends
            yield return Until(() => Live, 90f, part + "-over", "a live map after the part");
        }

        private static void Vanish()
        {
            _ate = false;
            _chunks = 0;
            _runner.Transport.DevVanish();
        }

        private static string Shown(World old)
        {
            return "mode=" + MirrorState.Mode + ", the held copy is " + (SaveReceiver.MirrorWorld == null ? "none" : ReferenceEquals(SaveReceiver.MirrorWorld, old) ? "the old map" : "another");
        }

        private static bool Fresh(World old)
        {
            World w = SaveReceiver.MirrorWorld;
            return MirrorState.Mode == MirrorMode.Active && w != null && !ReferenceEquals(w, old);
        }

        private static void Notice(SessionNoticeKind kind)
        {
            Log.Info("fixmap: notice " + kind);
            AccessTools.Method(typeof(SessionClient), "OnMessage").Invoke(null, new object[] { _runner.Transport.ServerPeerId, new SessionNoticeMsg { Notice = kind } });
        }

        /// <summary>The panel's own button. It may still say no for a moment after the last copy.</summary>
        private static IEnumerator Reload()
        {
            int chunks = _chunks;
            for (float from = Now, pressed = -9f; _chunks == chunks && Now - from < 40f;)
            {
                if (Now - pressed > 3f && MirrorState.Mode == MirrorMode.Active)
                {
                    pressed = Now;
                    Log.Info("fixmap: Reload map");
                    AccessTools.Method(typeof(UI.CoopPanel), "OnReloadClicked").Invoke(null, null);
                }
                yield return null;
            }
            _met = _chunks != chunks;
            if (!_met) { Wrong("reload", "a download of the map", "nothing, " + State()); }
        }

        /// <summary>The old map's clock is set going the way the speed buttons do it, and must stand all the same.</summary>
        private static IEnumerator Stands(string name, World old)
        {
            old.HandleEvent(TimeControlCommand.Resume(forceResume: true));
            old.HandleEvent(TimeControlCommand.SetSpeedTo(3));
            DateTime was = HostScriptSteps.Now(old);
            bool paused = old.GetSystem<TimeTransitionSystem>().IsPaused();
            yield return 1.5f;
            DateTime now = HostScriptSteps.Now(old);
            // A clock the game itself has paused would stand anyway and prove nothing.
            Check(name, now == was && !paused, "the old map's clock to stand although the game lets it run",
                was.ToString("s") + " -> " + now.ToString("s") + " paused=" + paused + ", " + Shown(old));
        }

        private static IEnumerator GuestDrop()
        {
            World old = SaveReceiver.MirrorWorld;
            _swallow = true;
            yield return Reload();
            if (!_met) { yield break; }
            yield return Stands("drop-clock", old);
            for (int n = 1; n <= 2; n++)
            {
                if (n == 2)
                {
                    yield return Until(() => _chunks > 0, 40f, "drop-again", "a download after the reconnect");
                    if (!_met) { yield break; }
                }
                Log.Info("fixmap: the line is lost during the download, " + Shown(old));
                Vanish();
                yield return Until(() => SessionClient.Status != "in-session", 10f, "drop-noticed", "the lost line to be noticed");
                Check("drop-map-" + n, MirrorState.Mode == MirrorMode.Active && ReferenceEquals(SaveReceiver.MirrorWorld, old), "the old map as the held copy", Shown(old));
            }
            _swallow = false;
            yield return Until(() => Fresh(old), 90f, "drop-back", "a fresh copy after the reconnect", true);
        }

        private static IEnumerator GuestDisk()
        {
            World old = SaveReceiver.MirrorWorld;
            _failWrite = true;
            yield return Reload();
            if (!_met) { yield break; }
            yield return Until(() => !_failWrite, 40f, "disk-full", "the write to fail");
            if (!_met) { yield break; }
            yield return 0.3f;
            Check("disk-map", MirrorState.Mode == MirrorMode.Active && ReferenceEquals(SaveReceiver.MirrorWorld, old) && SessionClient.HostBusy, "the old map as the held copy",
                Shown(old) + ", host away=" + SessionClient.HostBusy);
            yield return Stands("disk-clock", old);
            yield return 4f; // the mod asks again no sooner than this after the last time
            Notice(SessionNoticeKind.HostReturned);
            yield return Until(() => Fresh(old), 90f, "disk-back", "a fresh copy when the host is back", true);
        }
    }
}
#endif
