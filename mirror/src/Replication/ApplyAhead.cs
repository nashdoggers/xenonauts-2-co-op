// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using Artitas;
using X2Coop.Net;

namespace X2Coop.Replication
{
    /// <summary>
    /// Reading a big host tick (parse, check, create the components) took the guest up to 350 ms in
    /// one frame. It is done here ahead of time, a few ms per frame. Nothing reaches the world until
    /// the whole tick is ready; then StateApplier applies it whole and in order, as before.
    ///
    /// A value that points at an entity this tick creates or deletes, or that the guest does not have
    /// yet, is left for StateApplier to read at its turn: read early it would name the wrong entity.
    ///
    /// x2coop.applyFrameMs: ms a frame (default 5, growing with the wait), 0 = read and apply in one frame.
    /// </summary>
    internal static class ApplyAhead
    {
        private const int DefaultFrameMs = 5;

        private static readonly List<StateDeltaMsg> _tick = new List<StateDeltaMsg>();
        private static readonly Dictionary<DeltaOp[], IComponent[]> _built = new Dictionary<DeltaOp[], IComponent[]>();
        private static readonly HashSet<int> _unsettled = new HashSet<int>();
        private static readonly Stopwatch _wait = new Stopwatch();
        private static int _msg, _op, _frames, _made, _late;

        /// <summary>When this frame's share of the work ends.</summary>
        internal static long StopAt(int queued)
        {
            int ms = DebugSettings.GetInt("applyFrameMs", DefaultFrameMs);
            if (ms <= 0) { return 0; }
            return Stopwatch.GetTimestamp() + (ms + (_wait.IsRunning ? _wait.ElapsedMilliseconds / 60 : 0) + queued / 4) * Stopwatch.Frequency / 1000;
        }

        /// <summary>
        /// Work on the first <paramref name="size"/> messages, one host tick. True when they can be applied.
        /// <paramref name="read"/> gets the entities that are not settled yet and returns null for a value that has to wait.
        /// </summary>
        internal static bool Ready(IEnumerable<StateDeltaMsg> pending, int size, long stopAt, Func<DeltaOp, HashSet<int>, IComponent> read)
        {
            if (stopAt == 0) { Clear(); return true; }
            if (!Same(pending, size)) { Begin(pending, size); }
            _frames++;
            for (; _msg < _tick.Count; _msg++, _op = 0)
            {
                DeltaOp[] ops = _tick[_msg].Ops;
                if (ops == null) { continue; }
                IComponent[] made;
                if (!_built.TryGetValue(ops, out made)) { _built[ops] = made = new IComponent[ops.Length]; }
                for (; _op < ops.Length; _op++)
                {
                    if (ops[_op].Kind != DeltaOpKind.SetComponent) { continue; }
                    if (Stopwatch.GetTimestamp() >= stopAt) { return false; }
                    made[_op] = read(ops[_op], _unsettled);
                    if (made[_op] != null) { _made++; } else { _late++; }
                }
            }
            if (_frames > 5)
            {
                Log.Info("apply: big tick seq=" + _tick[_tick.Count - 1].Seq + " read over " + _frames + " frames, "
                    + _wait.ElapsedMilliseconds + " ms, values=" + _made + " left for its turn=" + _late);
            }
            return true;
        }

        /// <summary>The component read ahead for this op, once; null when there is none.</summary>
        internal static IComponent Take(DeltaOp[] ops, int i)
        {
            IComponent[] made;
            if (ops == null || !_built.TryGetValue(ops, out made)) { return null; }
            IComponent c = made[i];
            made[i] = null;
            return c;
        }

        /// <summary>The tick is applied, or its world or the stream is gone.</summary>
        internal static void Clear()
        {
            _tick.Clear();
            _built.Clear();
            _unsettled.Clear();
            _wait.Reset();
            _msg = _op = _frames = _made = _late = 0;
        }

        private static bool Same(IEnumerable<StateDeltaMsg> pending, int size)
        {
            if (_tick.Count != size) { return false; }
            foreach (StateDeltaMsg m in pending) { return ReferenceEquals(m, _tick[0]); }
            return false;
        }

        private static void Begin(IEnumerable<StateDeltaMsg> pending, int size)
        {
            Clear();
            _wait.Start();
            foreach (StateDeltaMsg m in pending)
            {
                if (_tick.Count == size) { break; }
                _tick.Add(m);
                for (int i = 0; m.Ops != null && i < m.Ops.Length; i++)
                {
                    if (m.Ops[i].Kind == DeltaOpKind.CreateEntity || m.Ops[i].Kind == DeltaOpKind.DeleteEntity) { _unsettled.Add(m.Ops[i].EntityId); }
                }
            }
        }
    }
}
