// Chungus integration: Nash Doggers. Not part of the upstream mod.
#if X2COOP_PROBES
using System;
using System.IO;
using System.Text;
using UnityEngine;
using X2Coop.Session;

namespace X2Coop.Probes
{
    /// <summary>
    /// Made-up problems on the guest, to see them arrive in the host's x2coop-friend-*.log. Probe builds only.
    ///   guest  -x2coop.reportProbe=1
    ///     at start          leaves the files of a crashed run behind, and a player log with crash lines
    ///     before the join   one warning
    ///     map live for 8 s  one error with this PC's real names and made-up addresses in it
    ///     then              the same warning in every frame for 5 s, and 500 different ones in one frame
    ///     link down         one warning (add -x2coop.vanishMs=30000 to lose the link)
    /// Every made-up line has "report-probe" in it.
    /// </summary>
    internal static class ReportProbe
    {
        private const int DeadPid = 2000000001; // Windows never gives this one out
        private static bool _early, _error, _flood, _down;
        private static float _live;

        private static bool On { get { return DebugSettings.GetInt("reportProbe", 0) != 0; } }

        private static string Personal
        {
            get
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return "\"" + home + "\\Documents\\My Games\\save.json\" and " + home.Replace('\\', '/') + "/file, user " + Environment.UserName
                    + " on " + Environment.MachineName + ", 26.12.34.56:27960, [fe80::1234:5678:9abc:def0%12]:27960, someone@example.com";
            }
        }

        /// <summary>Before ReportLink looks for earlier runs.</summary>
        internal static void Plant(string dir)
        {
            if (!On) { return; }
            DateTime end = DateTime.Now.AddMinutes(-2);
            var log = new StringBuilder();
            for (int i = 200; i > 0; i--)
            {
                log.Append(end.AddSeconds(-i).ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(" [X2Coop] [INFO] report-probe: crashed run, line ").Append(201 - i).Append("\r\n");
            }
            log.Append(end.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(" [X2Coop] [ERROR] report-probe: last error of the crashed run in ").Append(Personal)
                .Append("\r\n  at Made.Up.Frame () [0x00012] in <0123456789abcdef>:0 \r\n");
            string file = Path.Combine(dir, "x2coop-" + DeadPid + ".log");
            File.WriteAllText(file, log.ToString());
            File.SetLastWriteTime(file, end);
            Reports.ReportRuns.Open(Reports.ReportRuns.MarkerPath(dir, DeadPid), end.AddMinutes(-10), Path.GetFileName(file));

            string player = Application.consoleLogPath;
            if (string.IsNullOrEmpty(player)) { Log.Info("report-probe: no player log path"); return; }
            string prev = Path.Combine(Path.GetDirectoryName(player), Path.GetFileNameWithoutExtension(player) + "-prev" + Path.GetExtension(player));
            // Only inside the folder of a test run, never beside the player's own logs.
            if (File.Exists(prev) || Path.GetDirectoryName(Path.GetFullPath(player)) != Path.GetDirectoryName(Path.GetFullPath(dir)))
            {
                Log.Info("report-probe: planted a crashed run, no player log");
                return;
            }
            File.WriteAllText(prev, "ordinary line\r\nCrash!!!\r\nSymInit: Symbol-SearchPath: '.', symOptions: 534, UserName: '" + Environment.UserName
                + "'\r\nC:\\Windows\\a.dll:a.dll (00007FF8), size: 1\r\n0x00007FF812345678 (UnityPlayer) report-probe: made-up native frame\r\n");
            File.SetLastWriteTime(prev, end);
            Log.Info("report-probe: planted a crashed run");
        }

        /// <summary>Every frame.</summary>
        internal static void Tick()
        {
            if (!On) { return; }
            if (!_early) { _early = true; Log.Warn("report-probe: before the join, " + Personal); }
            float now = Time.realtimeSinceStartup;
            if (_live == 0f && Mirror.MirrorState.Mode == Mirror.MirrorMode.Active) { _live = now; }
            if (_live == 0f) { return; }
            float since = now - _live;
            if (since > 8f && !_error)
            {
                _error = true;
                try { throw new InvalidOperationException("made up, " + Personal); }
                catch (Exception ex) { Log.Exception("report-probe: error after the join", ex); }
            }
            if (since > 10f && since < 15f) { Log.Warn("report-probe: the same in every frame"); }
            if (since > 16f && !_flood)
            {
                _flood = true;
                for (int i = 0; i < 500; i++) { Log.Warn("report-probe: flood " + i); }
            }
            if (Rejoin.Shown && !_down) { _down = true; Log.Warn("report-probe: while the link was down"); }
        }
    }
}
#endif
