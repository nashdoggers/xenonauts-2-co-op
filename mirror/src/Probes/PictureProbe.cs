#if X2COOP_PROBES
using System.IO;
using HarmonyLib;
using UnityEngine;
using X2Coop.UI;

namespace X2Coop.Probes
{
    /// <summary>
    /// -x2coop.picEveryMs=N, for a run that draws: a picture of the game every N ms, next to the log. Every fifth one
    /// has the co-op panel open, just for the picture, so that it is never in the way of a scripted click for long.
    /// </summary>
    internal static class PictureProbe
    {
        /// <summary>By name: the pack is not built against Unity's picture module.</summary>
        private static readonly System.Reflection.MethodInfo Take = AccessTools.Method(AccessTools.TypeByName("UnityEngine.ScreenCapture"), "CaptureScreenshot", new[] { typeof(string) });

        private static int _n;
        private static float _next;
        private static bool _opened;

        internal static void Poll()
        {
            int every = DebugSettings.GetInt("picEveryMs", 0);
            if (every <= 0 || Time.realtimeSinceStartup < _next || Log.FilePath == null) { return; }
            if (_n % 5 == 4 && !_opened && !CoopPanel.Visible)
            {
                CoopPanel.Toggle();
                _opened = true;
                _next = Time.realtimeSinceStartup + 0.25f;
                return;
            }
            _next = Time.realtimeSinceStartup + every / 1000f;
            string name = "pic-" + (++_n).ToString("000") + (CoopPanel.Visible ? "-panel" : string.Empty) + ".png";
            if (Take != null) { Take.Invoke(null, new object[] { Path.Combine(Path.GetDirectoryName(Log.FilePath), name) }); }
            Log.Info("picture " + name);
            if (_opened) { _close = true; }
        }

        private static bool _close;

        /// <summary>The picture is taken at the end of the frame that asked for it.</summary>
        internal static void AfterPicture()
        {
            if (!_close) { return; }
            _close = _opened = false;
            CoopPanel.Toggle();
        }
    }
}
#endif
