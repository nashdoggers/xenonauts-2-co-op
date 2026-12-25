using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace X2Coop.Runtime
{
    /// <summary>
    /// What the mod costs, once a minute in the log (x2coop.perfMs, 0 = off): for each part
    /// the total ms and the most it took in one frame. Main thread only, no allocation
    /// between lines. Hash is a test feature and is left out of "mod".
    /// </summary>
    internal static class Perf
    {
        internal enum Part { Mod, Capture, Scan, Serialise, Codec, Apply, Parse, Build, Panel, Hash, Net, Session, Orders, Save, Check, Drift, Gate, Seed, Put, Hook, Trace }

        private static readonly string[] Names = Enum.GetNames(typeof(Part));
        private static readonly long[] Frame = new long[Names.Length];
        private static readonly long[] Total = new long[Names.Length];
        private static readonly long[] Worst = new long[Names.Length];
        private static readonly Stopwatch Window = new Stopwatch();
        private static long _frameAt, _frameWorst;
        private static int _frames, _slow, _gc, _gcFrame, _slowLines;
        private static long _lines, _chars, _logTicks;

        internal static long Now { get { return Stopwatch.GetTimestamp(); } }

        internal static void Add(Part part, long since) { Frame[(int)part] += Stopwatch.GetTimestamp() - since; }

        /// <summary>Ticks this part has used so far in the current frame.</summary>
        internal static long Used(Part part) { return Frame[(int)part]; }

        /// <summary>Close the frame. Called once, last thing in Runner.LateUpdate.</summary>
        internal static void EndFrame(Net.NetTransport.Role role)
        {
            long now = Stopwatch.GetTimestamp();
            Frame[(int)Part.Mod] -= Frame[(int)Part.Hash];
            for (int i = 0; i < Frame.Length; i++)
            {
                Total[i] += Frame[i];
                if (Frame[i] > Worst[i]) { Worst[i] = Frame[i]; }
            }
            if (_frameAt != 0)
            {
                long took = now - _frameAt;
                if (took > _frameWorst) { _frameWorst = took; }
                if (took > Stopwatch.Frequency / 20) { _slow++; }
                _frames++;
                int slowMs = DebugSettings.GetInt("perfSlowMs", SlowDefault);
                if (slowMs > 0 && Ms(took) >= slowMs && _slowLines++ < SlowLines) { WriteSlow(role, took); }
            }
            Array.Clear(Frame, 0, Frame.Length);
            Types.Clear();
            _gcFrame = GC.CollectionCount(0);
            _frameAt = now;
            int ms = DebugSettings.GetInt("perfMs", 60000);
            if ((role == Net.NetTransport.Role.None && !Always) || ms <= 0) { if (Window.IsRunning) { Clear(); } return; }
            if (!Window.IsRunning) { Clear(); Window.Start(); return; }
            if (Window.ElapsedMilliseconds >= ms) { Write(role); Clear(); Window.Start(); }
        }

        // One line for each frame a player could notice: what the mod did in it. "rest" is the game's.
#if X2COOP_PROBES
        private const int SlowDefault = 50, SlowLines = 200;
        private static readonly bool Always = DebugSettings.GetInt("perfAlways", 0) != 0; // time the game without a session too
#else
        private const int SlowDefault = 200, SlowLines = 5;
        private static readonly bool Always = false;
#endif
        private static readonly Dictionary<string, long> Types = new Dictionary<string, long>();

        /// <summary>Probe builds: time per component type, shown only for a slow frame.</summary>
        [Conditional("X2COOP_PROBES")]
        internal static void AddType(string name, long since)
        {
            long n;
            Types.TryGetValue(name, out n);
            Types[name] = n + Stopwatch.GetTimestamp() - since;
        }

        private static void WriteSlow(Net.NetTransport.Role role, long took)
        {
            if (role == Net.NetTransport.Role.None && !Always) { return; }
            var sb = new StringBuilder(300);
            sb.Append("slow frame ").Append(role).Append(" ms=").Append(F(Ms(took)))
                .Append(" rest=").Append(F(Ms(took - Frame[(int)Part.Mod] - Frame[(int)Part.Hash] - Frame[(int)Part.Hook])))
                .Append(" gc=").Append(GC.CollectionCount(0) - _gcFrame);
            for (int i = 0; i < Names.Length; i++)
            {
                if (Ms(Frame[i]) >= 1) { sb.Append(' ').Append(Names[i].ToLowerInvariant()).Append('=').Append(F(Ms(Frame[i]))); }
            }
            if (Types.Count > 0)
            {
                var top = new List<KeyValuePair<string, long>>(Types);
                top.Sort((a, b) => b.Value.CompareTo(a.Value));
                sb.Append(" |");
                for (int i = 0; i < top.Count && i < 12 && Ms(top[i].Value) >= 1; i++)
                {
                    sb.Append(' ').Append(top[i].Key.Substring(top[i].Key.LastIndexOf('.') + 1)).Append('=').Append(F(Ms(top[i].Value)));
                }
            }
            Log.Info(sb.ToString());
        }

        private static void Write(Net.NetTransport.Role role)
        {
            double secs = Window.Elapsed.TotalSeconds;
            var sb = new StringBuilder(400);
            sb.Append("perf ").Append(role).Append(" secs=").Append(F(secs))
                .Append(" frames=").Append(_frames)
                .Append(" avgFrame=").Append(F(secs * 1000 / Math.Max(1, _frames)))
                .Append(" maxFrame=").Append(F(Ms(_frameWorst)))
                .Append(" over50ms=").Append(_slow)
                .Append(" gc=").Append(GC.CollectionCount(0) - _gc)
                .Append(" logLines=").Append(Log.Lines - _lines)
                .Append(" logKB=").Append((Log.Chars - _chars) / 1024)
                .Append(" logMs=").Append(F(Ms(Log.Ticks - _logTicks)))
                .Append(" | total/worst frame ms:");
            for (int i = 0; i < Names.Length; i++)
            {
                if (Total[i] == 0) { continue; }
                sb.Append(' ').Append(Names[i].ToLowerInvariant()).Append('=')
                    .Append(F(Ms(Total[i]))).Append('/').Append(F(Ms(Worst[i])));
            }
            Log.Info(sb.ToString());
        }

        private static void Clear()
        {
            _slowLines = 0;
            Window.Reset();
            Array.Clear(Total, 0, Total.Length);
            Array.Clear(Worst, 0, Worst.Length);
            _frameWorst = 0;
            _frames = _slow = 0;
            _gc = GC.CollectionCount(0);
            _lines = Log.Lines;
            _chars = Log.Chars;
            _logTicks = Log.Ticks;
        }

        private static double Ms(long ticks) { return ticks * 1000.0 / Stopwatch.Frequency; }

        private static string F(double v) { return v.ToString("0.0", CultureInfo.InvariantCulture); }
    }
}
