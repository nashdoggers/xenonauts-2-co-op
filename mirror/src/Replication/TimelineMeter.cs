// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
#if X2COOP_PROBES
using System;
using System.Collections.Generic;
using System.Globalization;
using X2Coop.Net;
using X2Coop.Runtime;

namespace X2Coop.Replication
{
    /// <summary>
    /// Probe builds: one log line each time the campaign's timeline is sent (host) or taken over (guest), with its size,
    /// the time it took in this frame and the sums so far. "timeline: host whole ..." or "timeline: guest flags ...".
    /// </summary>
    internal static class TimelineMeter
    {
        private static readonly string TypeName = typeof(Xenonauts.Strategy.Components.TimelineComponent).FullName;
        private static readonly long[] Count = new long[2], Bytes = new long[2], Ticks = new long[2], Worst = new long[2];
        private static long _work;

        /// <summary>Time spent on this value before it is counted: copying, packing, reading.</summary>
        internal static void Work(Type t, long since)
        {
            if (t == typeof(Xenonauts.Strategy.Components.TimelineComponent)) { _work += Perf.Now - since; }
        }

        /// <summary>Host: a tick went out. <paramref name="send"/>: when its packing into messages began.</summary>
        internal static void Sent(List<DeltaOp> ops, long send)
        {
            bool first = true;
            foreach (DeltaOp op in ops)
            {
                if (op.ComponentType != TypeName || op.Kind == DeltaOpKind.RemoveComponent) { continue; }
                if (first) { _work += Perf.Now - send; } // more than one in a tick: the first line has the time of all
                first = false;
                Line("host", op);
            }
        }

        /// <summary>Guest: the value is in its world.</summary>
        internal static void Taken(DeltaOp op) { if (op.ComponentType == TypeName) { Line("guest", op); } }

        private static void Line(string side, DeltaOp op)
        {
            int way = op.Kind == DeltaOpKind.TimelineFlags ? 1 : 0, size = op.Payload != null ? op.Payload.Length : 0;
            long took = _work;
            _work = 0;
            Count[way]++;
            Bytes[way] += size;
            Ticks[way] += took;
            if (took > Worst[way]) { Worst[way] = took; }
            Log.Info("timeline: " + side + (way == 1 ? " flags" : " whole") + " entity=" + op.EntityId + " bytes=" + size + " ms=" + Ms(took)
                + " | so far" + Sum(" whole", 0) + Sum(", flags", 1));
        }

        private static string Sum(string name, int way)
        {
            return name + " n=" + Count[way] + " bytes=" + Bytes[way] + " ms=" + Ms(Ticks[way]) + " worst=" + Ms(Worst[way]);
        }

        private static string Ms(long ticks)
        {
            return (ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("0.0", CultureInfo.InvariantCulture);
        }
    }
}
#endif
