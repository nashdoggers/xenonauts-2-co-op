// Chungus integration: Nash Doggers. Not part of the upstream mod.
#if X2COOP_PROBES
using System.Diagnostics;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Session;

namespace X2Coop.Probes
{
    /// <summary>
    /// Scripted crashes and drops for reconnect tests. Probe builds only.
    ///   guest  -x2coop.dieAt=chunk|load|world|active   kill this process at that point of a join
    ///          -x2coop.hangAt=(same) -x2coop.hangForMs=n   block the main thread there once
    ///          -x2coop.vanishMs=n     n ms after the mirror is active, lose the socket without a goodbye
    ///          -x2coop.vanishNth=n    ... counting from the nth activation (default 1)
    ///          -x2coop.stopOnTry=n    press Stop during reconnect try n
    ///   host   -x2coop.quitAfterMs=n  quit to desktop n ms after a guest is ready
    /// </summary>
    internal static class DropProbe
    {
        private static MirrorMode _last;
        private static bool _world, _hung, _vanished, _stopped;
        private static float _activeAt, _readyAt;
        private static int _activations;

        internal static void At(string stage)
        {
            if (DebugSettings.Get("dieAt") == stage)
            {
                Log.Info("dev: this process dies now (" + stage + ")");
                Process.GetCurrentProcess().Kill();
            }
            if (!_hung && DebugSettings.Get("hangAt") == stage)
            {
                _hung = true;
                int ms = DebugSettings.GetInt("hangForMs", 45000);
                Log.Info("dev: main thread hangs for " + ms + "ms (" + stage + ")");
                System.Threading.Thread.Sleep(ms);
                Log.Info("dev: main thread is back");
            }
        }

        internal static void Poll(Runtime.Runner runner)
        {
            NetTransport t = runner.Transport;
            if (t == null) { return; }
            float now = Time.realtimeSinceStartup;
            if (t.CurrentRole == NetTransport.Role.Host)
            {
                int quit = DebugSettings.GetInt("quitAfterMs", 0);
                if (quit <= 0 || !SessionHost.HasGuest || MirrorState.HostJoinFreeze
                    || Replication.DeltaSender.PosSent == 0) { return; }
                if (_readyAt == 0f) { _readyAt = now; }
                if (now - _readyAt < quit / 1000f) { return; }
                Log.Info("dev: host quits to desktop");
                _readyAt = float.MaxValue;
                Application.Quit();
                return;
            }
            MirrorMode mode = MirrorState.Mode;
            bool world = mode == MirrorMode.PendingActivate && SaveReceiver.MirrorWorld != null;
            if (world && !_world) { At("world"); }
            _world = world;
            if (mode != _last)
            {
                _last = mode;
                if (mode == MirrorMode.PendingActivate) { At("load"); }
                if (mode == MirrorMode.Active) { _activeAt = now; _activations++; At("active"); }
            }
            int vanish = DebugSettings.GetInt("vanishMs", 0);
            if (vanish > 0 && !_vanished && mode == MirrorMode.Active
                && _activations >= DebugSettings.GetInt("vanishNth", 1) && now - _activeAt >= vanish / 1000f)
            {
                _vanished = true;
                Log.Info("dev: socket lost without a goodbye");
                t.DevVanish();
            }
            int stop = DebugSettings.GetInt("stopOnTry", 0);
            if (stop > 0 && !_stopped && Rejoin.Shown && Rejoin.Tries >= stop)
            {
                _stopped = true;
                Log.Info("dev: Stop pressed, panel text was \"" + Rejoin.Text + "\"");
                t.Stop();
            }
        }
    }
}
#endif
