#if X2COOP_PROBES
using System;
using System.IO;
using System.Linq;
using Artitas;
using Code.Screens.Common.Systems;
using Common;
using Common.Content;
using Common.Content.DataStructures;
using Common.Content.Descriptors;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Session;
using Xenonauts;
using Xenonauts.Common.Events;
using Xenonauts.Strategy;

namespace X2Coop.Probes
{
    /// <summary>
    /// Scripted host that leaves the strategy map and comes back.
    ///   -x2coop.leavePlan=ready,wait3000,save,load,ready,menu,wait5000,load
    /// Steps run in order, one at a time:
    ///   ready    a guest finished loading a baseline sent since the last leave
    ///   stream   a baseline is on its way and the guest has not answered yet
    ///   back     the host is on the map again and no screen change is running
    ///   wait&lt;ms&gt; time passes
    ///   save     the game's own quick save
    ///   load     loads -x2coop.reloadFrom, or else the newest save (pause menu, Load)
    ///   menu     the pause menu's Quit: straight to the main menu
    ///   hash     world hash check
    /// </summary>
    internal static class LeaveProbe
    {
        private static string[] _plan;
        private static int _at;
        private static float _since = -1f;
        private static bool _sawFreeze;

        internal static void Poll(Runtime.Runner runner)
        {
            try
            {
                if (_plan == null)
                {
                    string p = DebugSettings.Get("leavePlan");
                    _plan = string.IsNullOrEmpty(p) ? new string[0] : p.Split(',');
                }
                if (_at >= _plan.Length || runner.Transport == null
                    || runner.Transport.CurrentRole != NetTransport.Role.Host) { return; }
                if (!ScreenGuard.IsOnStrategy) { _sawFreeze = false; }
                else if (MirrorState.HostJoinFreeze) { _sawFreeze = true; }
                if (_since < 0f) { _since = Time.realtimeSinceStartup; }
                string step = _plan[_at];
                if (!Run(runner, step)) { return; }
                Log.Info("leave-probe: step " + (_at + 1) + "/" + _plan.Length + " " + step + " done " + Memory());
                _at++;
                _since = -1f;
            }
            catch (Exception ex)
            {
                Log.Exception("leave-probe step " + (_at + 1), ex);
                _at = int.MaxValue;
            }
        }

        /// <summary>Does every round trip cost memory? Managed heap and the whole process.</summary>
        internal static string Memory()
        {
            using (var p = System.Diagnostics.Process.GetCurrentProcess())
            {
                return "heapMB=" + (GC.GetTotalMemory(false) >> 20) + " processMB=" + (p.PrivateMemorySize64 >> 20)
                    + " workingMB=" + (p.WorkingSet64 >> 20);
            }
        }

        private static bool Settled(GameScreens want)
        {
            var sm = XenonautsMain.Instance != null ? XenonautsMain.Instance.ScreenManager : null;
            return sm != null && !sm.IsTransitioning && sm.CurrentScreen == want;
        }

        internal static bool Run(Runtime.Runner runner, string step)
        {
            if (step.StartsWith("wait", StringComparison.Ordinal))
            {
                return Time.realtimeSinceStartup - _since >= int.Parse(step.Substring(4)) / 1000f;
            }
            switch (step)
            {
                case "ready":
                    return SessionHost.HasGuest && _sawFreeze && !MirrorState.HostJoinFreeze
                        && ScreenGuard.IsOnStrategy;
                case "stream":
                    return MirrorState.HostJoinFreeze && SaveStreamer.StreamCompleted;
                case "back":
                    return ScreenGuard.IsOnStrategy && Settled(GameScreens.Strategy);
                case "hash":
                    Replication.WorldHash.RequestNow(runner, "leave-probe");
                    return true;
                case "save":
                    if (!Settled(GameScreens.Strategy)) { return false; }
                    World w = ScreenGuard.StrategyWorld;
                    var res = w.GetSystem<SaveGameSystem>().ProcessSaveGameRequest(
                        new SaveGameRequest(StrategyConstants.SaveGameGroups.QUICK));
                    Log.Info("leave-probe: save failed=" + res.Failed + " newest=" + Newest());
                    return true;
                case "menu":
                    if (!Settled(GameScreens.Strategy)) { return false; }
                    _sawFreeze = false;
                    Log.Info("leave-probe: menu accepted="
                        + XenonautsMain.Instance.ScreenManager.RequestMoveTo(GameScreens.MainMenu, null, true));
                    return true;
                case "load":
                    if (!Settled(GameScreens.Strategy) && !Settled(GameScreens.MainMenu)) { return false; }
                    string path = DebugSettings.Get("reloadFrom");
                    if (string.IsNullOrEmpty(path)) { path = Newest(); }
                    _sawFreeze = false;
                    var fd = new FileDescriptor(path, typeof(SaveGame));
                    Log.Info("leave-probe: load onDisk=" + File.Exists(path)
                        + " gameFindsIt=" + AssetReference.ContentManager.Exists(fd) + " " + path);
                    SaveGameSystem.LoadGame(fd, false);
                    Log.Info("leave-probe: load accepted="
                        + XenonautsMain.Instance.ScreenManager.IsTransitioning);
                    return true;
                case "why": // explains a load the game ignores without a word
                    string old = DebugSettings.Get("whyFrom");
                    foreach (string p in new[] { old, old.Replace('\\', '/') })
                    {
                        var d = new FileDescriptor(p, typeof(SaveGame));
                        bool found = AssetReference.ContentManager.Exists(d);
                        Log.Info("leave-probe: why onDisk=" + File.Exists(p) + " gameFindsIt=" + found
                            + " screen=" + (found ? Target(d) : "-") + " " + p);
                    }
                    return true;
                default:
                    throw new ArgumentException("unknown step " + step);
            }
        }

        /// <summary>The screen a save asks for. LoadGame drops a save without one.</summary>
        private static string Target(FileDescriptor d)
        {
            AssetReference.ContentManager.Load(d, false, SaveGame.PARTIAL_LOAD_SCREENSHOT_PARAMETERS);
            if (!AssetReference.ContentManager.IsLoaded(d, false)) { return "did-not-load"; }
            var seg = AssetReference.ContentManager.Get(d).Get<SaveGame>().group
                .OfType<SaveGameGroup.GameScreensInformationSegment>().FirstOrDefault();
            AssetReference.ContentManager.Unload(d);
            return seg != null ? seg.Value.ToString() : "none";
        }

        private static string Newest()
        {
            var dir = new DirectoryInfo(Constants.Folders.Save());
            FileInfo f = dir.Exists
                ? dir.GetFiles("*.json", SearchOption.AllDirectories)
                    .OrderByDescending(x => x.LastWriteTimeUtc).FirstOrDefault()
                : null;
            return f != null ? f.FullName : null;
        }
    }
}
#endif
