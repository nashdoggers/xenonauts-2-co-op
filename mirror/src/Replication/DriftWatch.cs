using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Artitas;
using Artitas.Components;
using Artitas.Systems;
using Artitas.Utils;
using Common;
using Common.Content.Descriptors;
using FullSerializer;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Runtime;
using X2Coop.Session;
using Xenonauts.Strategy.Systems;

namespace X2Coop.Replication
{
    /// <summary>
    /// Finds and repairs guest values that drifted from the host. Ships in release.
    ///
    /// Twice a second the host hashes a few entities (SliceMs of work), the guest hashes the same
    /// ones at the same delta seq and names what differs. A whole pass takes a few minutes and
    /// the next one starts driftCheckMs later. A difference has to show twice, RecheckMs apart, because
    /// some components change in place and are only polled every 5 s. Then the host sends its
    /// value again (at most MaxTries times). What still differs is left alone, or with
    /// x2coop.driftResyncs above 0 waits for a full resync, which only starts while the host is
    /// paused on the plain geoscape, at most every ResyncGapMs and that many times a session.
    /// Off by default: that reload has never been seen in a game run.
    ///
    /// Wire: DriftCheck.Data = [entity, n, n x (type key, hash)]*. n = -1: do not compare this
    /// entity now. n = -2: the host has no such entity. hash 0: the component exists, its value is not compared
    /// now (still queued, moving, or too slow to hash while the clock runs).
    ///
    /// x2coop.driftCheckMs: pause between passes (default 120000, 0 = off).
    /// </summary>
    internal static class DriftWatch
    {
        private const int DefaultGapMs = 120000;
        private const int SliceGapMs = 500;
        private const double SliceMs = 3.0;
        private const double CalmSliceMs = 8.0; // while the clock is paused
        private const double SlowMs = 6.0;      // a type slower than this waits for a paused clock, the campaign's timeline from the start
        private const int RecheckMs = 6500;     // longer than the 5 s in-place poll
        private const int ConfirmMs = 2500;     // after a resend
        private const int ReplyMs = 20000;
        private const int CalmMs = 3000;
        private const int MaxTries = 3;
        private const int MaxOpen = 400;        // more than this is not drift but a broken mirror
        private const int ResyncGapMs = 10 * 60 * 1000;
        private static int MaxResyncs { get { return DebugSettings.GetInt("driftResyncs", 0); } }

        private const int Skip = -1, Gone = -2;
        private const int KindValue = 1, KindMissing = 2, KindExtra = 3, KindNoEntity = 4, KindExtraEntity = 5;

        private sealed class Suspect
        {
            internal int Entity, TypeKey, Kind, Tries, Skips, HostHash;
            internal long DueAt;
            internal bool Stuck, Confirmed, Moved;
        }

        private static readonly Stopwatch Mono = Stopwatch.StartNew();
        private static readonly StringBuilder Sb = new StringBuilder(1024);
        private static readonly Dictionary<Type, int> Keys = new Dictionary<Type, int>();
        private static readonly Dictionary<int, double> Slow = new Dictionary<int, double>();
        private static readonly HashSet<string> Faults = new HashSet<string>(StringComparer.Ordinal);

        // ---- host ----
        private static readonly Dictionary<long, Suspect> _suspects = new Dictionary<long, Suspect>();
        private static readonly HashSet<long> _afterResync = new HashSet<long>(); // a resync was already spent on these
        private static readonly HashSet<long> _left = new HashSet<long>();
        private static readonly HashSet<long> _pendComps = new HashSet<long>();
        private static readonly HashSet<int> _pendEnts = new HashSet<int>();
        private static readonly List<int> _out = new List<int>();
        private static readonly Dictionary<long, int> _sent = new Dictionary<long, int>();
        private static readonly HashSet<int> _sentEnts = new HashSet<int>();
        private static bool _ready, _flying;
        private static long _flySeq, _flyAt, _nextAt, _passAt, _calmSince = -1, _resyncAt = -1;
        private static int _cursor, _flyFrom, _retries, _resyncs;
        private static int _sweeps, _fixed;
        private static double _passMs, _worstMs;
        private static int _passItems;
        private static string _statusSent;

        // ---- guest ----
        private static Runner _guest;
        private static DriftCheckMsg _asked;
        private static long _askedAt;
        private static DriftStatusMsg _status;

        private static int GapMs() { return DebugSettings.GetInt("driftCheckMs", DefaultGapMs); }

        private static int Open()
        {
            int n = 0;
            foreach (Suspect s in _suspects.Values) { if (s.Tries > 0 || s.Stuck) { n++; } }
            return n;
        }

        /// <summary>One line for the panel, or null while nothing has been compared.</summary>
        internal static string Note(bool host)
        {
            int sweeps, fixd, open, left, stuck = 0;
            if (host)
            {
                if (!_ready || GapMs() <= 0) { return null; }
                sweeps = _sweeps; fixd = _fixed; open = Open(); left = _left.Count;
                foreach (Suspect s in _suspects.Values) { if (s.Stuck) { stuck++; } }
            }
            else
            {
                DriftStatusMsg s = _status;
                if (s == null) { return null; }
                sweeps = s.Sweeps; fixd = s.Fixed; open = s.Open; left = s.Left;
            }
            string t = "World check: ";
            if (stuck > 0) { t += stuck + " values differ, the guest reloads when you next pause"; }
            else if (open > 0) { t += open + " values differ, " + (host ? "sending them again" : "the host is on it"); }
            else if (left > 0) { t += left + " values still differ"; }
            else if (sweeps == 0) { t += "first pass running"; }
            else { t += "no differences in the last pass"; }
            return fixd > 0 ? t + " (" + fixd + " corrected)" : t;
        }

        // ==================================================================
        // shared: hash one entity
        // ==================================================================

        private static int KeyOf(Type t)
        {
            int k;
            if (!Keys.TryGetValue(t, out k))
            {
                k = Fold(CanonicalJson.Fnv1a64(t.FullName ?? t.Name));
                Keys[t] = k;
            }
            return k;
        }

        private static int Fold(ulong h)
        {
            int v = unchecked((int)(uint)(h ^ (h >> 32)));
            return v == 0 ? 1 : v;
        }

        private static long Id(int entity, int key) { return ((long)entity << 32) | (uint)key; }

        /// <summary>
        /// Append (type key, hash) for every component a save would hold, by the save's own rules
        /// (see WorldHash.Compute). <paramref name="only"/>: type keys whose value matters, null = all.
        /// </summary>
        private static int HashEntity(World w, Entity e, fsSerializer ser, bool host, bool calm, Dictionary<int, int> only, List<int> to)
        {
            int n = 0, id = e.ID;
            Bag<Bag<IComponent>> all = w.ComponentManager.Components;
            for (int cid = 0; cid < all.Count; cid++)
            {
                Bag<IComponent> bag = all[cid];
                IComponent c = bag != null && id < bag.Count ? bag[id] : null;
                if (c == null) { continue; }
                Type type = w.ComponentManager.FindComponentType(cid) ?? c.GetType();
                if (MirrorFirewall.IsTypeExcluded(type) || Whitelist.Contains(type) || MirrorFirewall.ScreenTask(c)
                    || WorldHash.OwnView(w, type)) { continue; }
                var opt = c as IOptionalSerialization;
                if (opt != null && !opt.IsSerializable) { continue; }
                int key = KeyOf(type), hash = 0, asked = 0;
                double slow;
                bool wanted = only == null || (only.TryGetValue(key, out asked) && asked != 0);
                if (wanted && host)
                {
                    wanted = !_pendComps.Contains(((long)id << 32) | (uint)cid)
                        && (calm || !(DeltaSender.IsPosType(type) || type == typeof(Xenonauts.Strategy.Components.TimelineComponent)
                            || (Slow.TryGetValue(key, out slow) && slow > SlowMs)));
                }
                if (wanted && !LinksExcluded(w, c)) { hash = HashOf(w, e, type, key, c, ser); }
                to.Add(key);
                to.Add(hash);
                n++;
            }
            return n;
        }

        private static int HashOf(World w, Entity e, Type type, int key, IComponent c, fsSerializer ser)
        {
            long t0 = Mono.ElapsedTicks;
            IComponent t = type == typeof(TemplateReferenceComponent) ? null : WorldHash.TemplateValue(w, e, type);
            bool same = false;
            try { same = t != null && c.Equals(t); } catch { }
            if (!same)
            {
                if (!WorldHash.Canon(type, c, ser, Sb)) { return 0; }
                string canon = Sb.ToString();
                same = WorldHash.SameAsTemplate(w, e, type, c, canon, ser);
                if (!same)
                {
                    double ms = (Mono.ElapsedTicks - t0) * 1000.0 / Stopwatch.Frequency;
                    if (ms > SlowMs) { Slow[key] = ms; }
                    return Fold(CanonicalJson.Fnv1a64(canon));
                }
            }
            return Fold(CanonicalJson.Fnv1a64(WorldHash.TemplateCanon));
        }

        // A save removes links to entities it leaves out; the wire does not.
        private static bool LinksExcluded(World w, IComponent c)
        {
            var one = c as IOneLink;
            if (one != null) { return one.Value != null && MirrorFirewall.EntityExcluded(w, one.Value.ID); }
            var many = c as IManyLink;
            if (many == null || many.Values == null) { return false; }
            foreach (Entity x in many.Values)
            {
                if (x != null && MirrorFirewall.EntityExcluded(w, x.ID)) { return true; }
            }
            return false;
        }

        // ==================================================================
        // host
        // ==================================================================

        internal static void NoteGuestReady()
        {
            // The guest just loaded the host's save: old findings are void.
            _suspects.Clear();
            _left.Clear();
            _flying = false;
            _cursor = _retries = 0;
            _passAt = 0;
            _passMs = _worstMs = 0;
            _passItems = 0;
            _ready = true;
            _nextAt = Mono.ElapsedMilliseconds + 5000;
            _statusSent = null;
        }

        internal static void Tick(Runner r)
        {
            try
            {
                if (r.Transport.CurrentRole == NetTransport.Role.Guest)
                {
                    _guest = r;
                    if (_asked != null && Mono.ElapsedMilliseconds - _askedAt > ReplyMs) { _asked = null; }
                    if (_asked != null) { GuestWatermark(StateApplier.LastAppliedSeq); }
                }
            }
            catch (Exception ex) { Fault("tick", ex); }
        }

        /// <summary>End of FlushReplication: everything changed this frame is already in the send queue.</summary>
        internal static void LateUpdate(Runner r)
        {
            try
            {
                if (!_ready || r == null || r.Transport == null || r.Transport.CurrentRole != NetTransport.Role.Host) { return; }
                if (!SessionHost.HasGuest || MirrorState.HostJoinFreeze || GapMs() <= 0) { return; }
                World w = ScreenGuard.StrategyWorld;
                if (w == null || w.Disposed) { _flying = false; _calmSince = -1; return; }
                long now = Mono.ElapsedMilliseconds;
                bool plain = Calm(w, now);
                if (_flying)
                {
                    if (now - _flyAt > ReplyMs) { _flying = false; _nextAt = now + ReplyMs; Again(); }
                    return;
                }
                if (now < _nextAt || DeltaSender.EmitFrame != UnityEngine.Time.frameCount) { return; }
                if (plain && MaybeResync(r, now)) { return; }
                long perf = Perf.Now;
                Check(r, w, now, plain && ResyncAllowed(now));
                Perf.Add(Perf.Part.Drift, perf);
            }
            catch (Exception ex) { Fault("host", ex); _nextAt = Mono.ElapsedMilliseconds + ReplyMs; }
        }

        /// <summary>Tracks how long the clock has stood still. True on the plain geoscape with no popup.</summary>
        private static bool Calm(World w, long now)
        {
            TimeTransitionSystem time = MapClock.Of(w);
            if (time == null || !time.IsPaused()) { _calmSince = -1; return false; }
            if (_calmSince < 0) { _calmSince = now; }
            if (now - _calmSince < CalmMs) { return false; }
            var ui = w.GetSystem<StrategyUISystem>();
            return ui != null && ui.StateMachine != null && ui.StateMachine.State == StrategyUIStates.GeoscapeMain;
        }

        // The last slice was not compared. Do it again, but do not get stuck on it.
        private static void Again()
        {
            if (_flyFrom >= 0 && ++_retries <= 3) { _cursor = _flyFrom; }
        }

        /// <param name="confirm">Look once more at what only a resync can fix, before asking for one.</param>
        private static void Check(Runner r, World w, long now, bool confirm)
        {
            fsSerializer ser = w.GetSystem<ArtitasSerializationSystem>()?.Serializer;
            if (ser == null) { return; }
            bool calm = _calmSince >= 0 && now - _calmSince >= CalmMs;
            DeltaSender.CopyPending(_pendComps, _pendEnts);
            _out.Clear();
            _flyFrom = -1;
            int from = 1, to = 0;
            double limit = (calm ? CalmSliceMs : SliceMs) * Stopwatch.Frequency / 1000.0;
            long t0 = Mono.ElapsedTicks;
            using (AssetDescriptor.EnterSaveSerialization())
            {
                List<int> due = null;
                List<long> icons = null;
                foreach (KeyValuePair<long, Suspect> kv in _suspects)
                {
                    Suspect s = kv.Value;
                    if (s.DueAt > now || (s.Stuck && !confirm)) { continue; }
                    // The thing is gone and its number is a map icon's now, which is never compared: asking for it would go on for ever.
                    if (MirrorFirewall.EntityExcluded(w, s.Entity)) { (icons ?? (icons = new List<long>())).Add(kv.Key); continue; }
                    if (due == null) { due = new List<int>(); }
                    if (!due.Contains(s.Entity)) { due.Add(s.Entity); }
                }
                if (icons != null) { foreach (long k in icons) { _suspects.Remove(k); } }
                if (due != null)
                {
                    foreach (int id in due)
                    {
                        Add(w, id, ser, calm, true);
                        if (Mono.ElapsedTicks - t0 > limit || _out.Count > WireLimits.MaxDriftInts / 2) { break; }
                    }
                }
                else
                {
                    if (_cursor == 0 && now < _passAt) { return; }
                    from = _flyFrom = _cursor;
                    int end = w.EntityManager.AllocatedEntitiesCount();
                    while (_cursor < end && Mono.ElapsedTicks - t0 < limit && _out.Count < WireLimits.MaxDriftInts / 2)
                    {
                        Add(w, _cursor, ser, calm, false);
                        _cursor++;
                    }
                    to = _cursor >= end ? int.MaxValue : _cursor - 1;
                }
            }
            double ms = (Mono.ElapsedTicks - t0) * 1000.0 / Stopwatch.Frequency;
            _passMs += ms;
            if (ms > _worstMs) { _worstMs = ms; }
            Remember();
            var msg = new DriftCheckMsg
            {
                SessionId = r.SessionId, Seq = MirrorState.LastDeltaSeq, From = from, To = to, Data = _out.ToArray(),
            };
            _nextAt = now + SliceGapMs;
            if (!Send(r, SessionHost.GuestPeerId, msg)) { return; }
            _flying = true;
            _flySeq = msg.Seq;
            _flyAt = now;
        }

        private static void Add(World w, int id, fsSerializer ser, bool calm, bool named)
        {
            Entity e = w.EntityManager.IsAlive(id) ? w.EntityManager.GetEntity(id) : null;
            if (_pendEnts.Contains(id)) { _out.Add(id); _out.Add(Skip); return; }
            if (e == null) { if (named) { _out.Add(id); _out.Add(Gone); } return; }
            if (MirrorFirewall.EntityExcluded(w, id)) { _out.Add(id); _out.Add(Skip); return; }
            _out.Add(id);
            int at = _out.Count;
            _out.Add(0);
            _out[at] = HashEntity(w, e, ser, true, calm, null, _out);
        }

        private static void Remember()
        {
            _sent.Clear();
            _sentEnts.Clear();
            for (int i = 0; i + 1 < _out.Count;)
            {
                int e = _out[i++], n = _out[i++];
                if (n != Skip) { _sentEnts.Add(e); }
                for (; n > 0; n--) { _sent[Id(e, _out[i])] = _out[i + 1]; i += 2; }
            }
        }

        internal static void OnReport(int peerId, DriftReportMsg m)
        {
            try
            {
                if (!_flying || peerId != SessionHost.GuestPeerId || m.Seq != _flySeq) { return; }
                _flying = false;
                World w = ScreenGuard.StrategyWorld;
                if (w == null || w.Disposed) { return; }
                if (m.Items < 0) { Again(); return; } // the guest was already past that seq
                _retries = 0;
                _passItems += m.Items;
                long now = Mono.ElapsedMilliseconds;
                var differs = new HashSet<long>();
                for (int i = 0; i + 2 < m.Data.Length; i += 3)
                {
                    int e = m.Data[i], key = m.Data[i + 1], kind = m.Data[i + 2];
                    differs.Add(Id(e, key));
                    Differs(w, e, key, kind, now);
                }
                List<long> gone = null;
                foreach (KeyValuePair<long, Suspect> kv in _suspects)
                {
                    int hash;
                    if (differs.Contains(kv.Key) || !_sentEnts.Contains(kv.Value.Entity)) { continue; }
                    if (_sent.TryGetValue(kv.Key, out hash) && hash == 0 && ++kv.Value.Skips < 10) { kv.Value.DueAt = now + RecheckMs; continue; } // not compared
                    if (hash == 0 && kv.Value.Skips >= 10) { (gone ?? (gone = new List<long>())).Add(kv.Key); continue; } // the next pass finds it again
                    if (kv.Value.Tries > 0) { _fixed++; Log.Info("drift: corrected " + Name(kv.Value)); }
                    (gone ?? (gone = new List<long>())).Add(kv.Key);
                }
                if (gone != null) { foreach (long k in gone) { _suspects.Remove(k); } }
                int settled = _left.RemoveWhere(id => Settled(id, differs));
                if (settled > 0) { Log.Info("drift: settled by themselves, of the values left alone: " + settled); }
                EndOfPass(w, now);
                SendStatus();
            }
            catch (Exception ex) { Fault("report", ex); }
        }

        /// <summary>
        /// A value given up on is equal again, or what it belonged to is gone: the players must not go on reading that
        /// it differs, and the next difference there counts anew. Only for a report on the slice in flight.
        /// </summary>
        private static bool Settled(long id, HashSet<long> differs)
        {
            if (differs.Contains(id)) { return false; }
            int e = (int)(id >> 32), hash;
            if (_sentEnts.Contains(e)) { return !_sent.TryGetValue(id, out hash) || hash != 0; } // 0: not compared this time
            return _flyFrom >= 0 && e >= _flyFrom && e < _cursor && !_pendEnts.Contains(e); // the host has nothing to compare under that number
        }

        private static void Differs(World w, int e, int key, int kind, long now)
        {
            long id = Id(e, key);
            int hash;
            _sent.TryGetValue(id, out hash);
            if (_left.Contains(id)) { return; }
            Suspect s;
            if (!_suspects.TryGetValue(id, out s))
            {
                if (_suspects.Count >= MaxOpen) { return; }
                _suspects[id] = new Suspect { Entity = e, TypeKey = key, Kind = kind, HostHash = hash, DueAt = now + RecheckMs };
                return;
            }
            if (s.Stuck) { s.Confirmed = true; s.DueAt = now + 15000; return; }
            if (s.HostHash != hash) { s.Moved = true; }
            s.HostHash = hash;
            s.Kind = kind;
            if (s.Tries >= MaxTries)
            {
                // A value the host itself keeps changing without a mutation: sent again every pass, never "stuck".
                if (s.Moved) { _suspects.Remove(id); return; }
                if (_afterResync.Contains(id) || _resyncs >= MaxResyncs) { _suspects.Remove(id); _left.Add(id); }
                else { s.Stuck = true; }
                Log.Warn("drift: resending did not help: " + Name(s) + (s.Stuck ? " - waiting for a pause to resync" : " - left alone"));
                return;
            }
            s.Tries++;
            s.DueAt = now + ConfirmMs;
            Log.Info("drift: resend " + s.Tries + " " + Name(s));
            if (kind == KindNoEntity || kind == KindExtraEntity) { ReplicationSource.RequeueEntity(w, e); return; }
            foreach (KeyValuePair<Type, int> kv in w.ComponentManager.Lookup.TypeToId)
            {
                if (KeyOf(kv.Key) == key) { ReplicationSource.Requeue(w, e, kv.Value); return; }
            }
        }

        private static void EndOfPass(World w, long now)
        {
            if (_cursor < w.EntityManager.AllocatedEntitiesCount()) { return; }
            _sweeps++;
            _cursor = 0;
            Log.Info("drift: pass " + _sweeps + " compared=" + _passItems + " hostMs=" + _passMs.ToString("0")
                + " worstMs=" + _worstMs.ToString("0.0") + " suspects=" + _suspects.Count + " open=" + Open()
                + " corrected=" + _fixed + " left=" + _left.Count);
            _passItems = 0;
            _passMs = _worstMs = 0;
            _passAt = now + GapMs();
        }

        private static bool ResyncAllowed(long now)
        {
            if (_suspects.Count == 0 || _resyncs >= MaxResyncs) { return false; }
            foreach (Suspect s in _suspects.Values) { if (!s.Stuck) { return false; } } // still working on these
            return _resyncAt < 0 || now - _resyncAt >= DebugSettings.GetInt("driftResyncGapMs", ResyncGapMs);
        }

        private static bool MaybeResync(Runner r, long now)
        {
            if (!ResyncAllowed(now)) { return false; }
            foreach (Suspect s in _suspects.Values) { if (!s.Confirmed || s.DueAt < now) { return false; } }
            int stuck = _suspects.Count;
            _resyncs++;
            _resyncAt = now;
            foreach (long id in _suspects.Keys) { _afterResync.Add(id); }
            Log.Info("drift: " + stuck + " values cannot be corrected one by one - resync " + _resyncs + " of " + MaxResyncs + " while the host is paused");
            _suspects.Clear();
            SaveStreamer.QueueOnAccept(r, SessionHost.GuestPeerId, r.SessionId);
            return true;
        }

        private static void SendStatus()
        {
            var m = new DriftStatusMsg { Sweeps = _sweeps, Fixed = _fixed, Open = Open(), Left = _left.Count };
            string key = m.Sweeps + "/" + m.Fixed + "/" + m.Open + "/" + m.Left;
            Runner r = Runner.Instance;
            if (key == _statusSent || r == null) { return; }
            m.SessionId = r.SessionId;
            if (Send(r, SessionHost.GuestPeerId, m)) { _statusSent = key; }
        }

        private static string Name(Suspect s)
        {
            string type = s.TypeKey == 0 ? "entity" : "type#" + s.TypeKey.ToString("x8");
            foreach (KeyValuePair<Type, int> kv in Keys) { if (kv.Value == s.TypeKey) { type = kv.Key.Name; } }
            string kind = s.Kind == KindValue ? "value" : s.Kind == KindMissing ? "missing on guest" : s.Kind == KindExtra ? "extra on guest"
                : s.Kind == KindNoEntity ? "entity missing on guest" : "extra entity on guest";
            return s.Entity + " " + type + " (" + kind + ")";
        }

        // ==================================================================
        // guest
        // ==================================================================

        internal static void OnStatus(DriftStatusMsg m) { _status = m; }

        internal static void OnCheck(Runner r, DriftCheckMsg m)
        {
            _guest = r;
            if (MirrorState.Mode != MirrorMode.Active) { return; }
            _asked = m;
            _askedAt = Mono.ElapsedMilliseconds;
            GuestWatermark(StateApplier.LastAppliedSeq);
        }

        /// <summary>Runs between two delta messages, so both PCs hash the world as it was after the same one.</summary>
        internal static void GuestWatermark(long applied)
        {
            DriftCheckMsg m = _asked;
            if (m == null || applied < m.Seq) { return; }
            _asked = null;
            try
            {
                var diffs = new List<int>();
                long perf = Perf.Now;
                int items = applied == m.Seq ? Compare(m, diffs) : -1;
                Perf.Add(Perf.Part.Drift, perf);
                if (diffs.Count > WireLimits.MaxDriftInts) { diffs.RemoveRange(WireLimits.MaxDriftInts, diffs.Count - WireLimits.MaxDriftInts); }
                Send(_guest, _guest.Transport.ServerPeerId, new DriftReportMsg
                {
                    SessionId = _guest.SessionId, Seq = m.Seq, Items = items, Data = diffs.ToArray(),
                });
            }
            catch (Exception ex) { Fault("guest", ex); }
        }

        private static int Compare(DriftCheckMsg m, List<int> diffs)
        {
            World w = SaveReceiver.MirrorWorld;
            EntityIdMap map = StateApplier.Map;
            fsSerializer ser = map != null ? WorldHash.GuestSerializer(map) : null;
            if (w == null || w.Disposed || ser == null) { return -1; }
#if X2COOP_PROBES
            Probes.DriftProbe.BeforeCompare(w, map, m);
#endif
            int items = 0;
            var named = new HashSet<int>();
            var want = new Dictionary<int, int>();
            var mine = new List<int>();
            using (AssetDescriptor.EnterSaveSerialization())
            {
                int[] d = m.Data;
                for (int i = 0; i + 1 < d.Length;)
                {
                    int host = d[i++], n = d[i++];
                    named.Add(host);
                    if (n == Skip) { continue; }
                    int gid = map.GuestIdLive(host);
                    if (n == Gone)
                    {
                        if (gid >= 0) { Add(diffs, host, 0, KindExtraEntity); }
                        continue;
                    }
                    want.Clear();
                    for (; n > 0 && i + 1 < d.Length; n--) { want[d[i]] = d[i + 1]; i += 2; }
                    items += want.Count;
                    if (gid < 0) { Add(diffs, host, 0, KindNoEntity); continue; }
                    mine.Clear();
                    HashEntity(w, w.EntityManager.GetEntity(gid), ser, false, true, want, mine);
                    for (int k = 0; k + 1 < mine.Count; k += 2)
                    {
                        int hash;
                        if (!want.TryGetValue(mine[k], out hash)) { Add(diffs, host, mine[k], KindExtra); continue; }
                        want.Remove(mine[k]);
                        if (hash != 0 && mine[k + 1] != 0 && hash != mine[k + 1]) { Add(diffs, host, mine[k], KindValue); }
                    }
                    foreach (KeyValuePair<int, int> kv in want) { if (kv.Value != 0) { Add(diffs, host, kv.Key, KindMissing); } }
                }
                if (m.From <= m.To)
                {
                    foreach (Entity e in w.EntityManager.FindAliveEntities())
                    {
                        int host = map.HostIdLive(e.ID);
                        if (host >= m.From && host <= m.To && !named.Contains(host) && !MirrorFirewall.EntityExcluded(w, e.ID))
                        {
                            Add(diffs, host, 0, KindExtraEntity);
                        }
                    }
                }
            }
#if X2COOP_PROBES
            Probes.DriftProbe.AfterCompare(m, diffs);
#endif
            return items;
        }

        private static void Add(List<int> diffs, int entity, int key, int kind)
        {
            diffs.Add(entity);
            diffs.Add(key);
            diffs.Add(kind);
        }

        // ==================================================================

        private static bool Send(Runner r, int peer, NetMessage m)
        {
            if (r == null || r.Transport == null || peer < 0) { return false; }
            byte[] wire = MsgCodec.Encode(m);
            return wire != null && r.Transport.Send(peer, MsgCodec.ChannelFor(m.Type), wire, 0, wire.Length, MsgCodec.DeliveryFor(m.Type));
        }

        internal static void Reset()
        {
            _ready = _flying = false;
            _suspects.Clear();
            _afterResync.Clear();
            _left.Clear();
            _pendComps.Clear();
            _pendEnts.Clear();
            _sent.Clear();
            _sentEnts.Clear();
            _out.Clear();
            _calmSince = _resyncAt = -1;
            _passAt = 0;
            _cursor = _retries = _resyncs = _sweeps = _fixed = _passItems = 0;
            _passMs = _worstMs = 0;
            _statusSent = null;
            _asked = null;
            _status = null;
            _guest = null;
            Slow.Clear();
            Faults.Clear();
        }

        private static void Fault(string tag, Exception ex)
        {
            if (Faults.Add(tag)) { Log.Exception("drift " + tag, ex); }
        }
    }
}
