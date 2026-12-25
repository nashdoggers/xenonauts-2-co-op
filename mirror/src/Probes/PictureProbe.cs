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
    /// With -x2coop.photo=1 the moments go by the clock of the PC and the names say when, so that two games taking
    /// pictures at once show the same moment; every eighth is without any text or buttons (-clean).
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
            if (PhotoProbe.On) { Photo(every); return; }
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

        // ---- two games at once ----

        private static long _slot;
        private static readonly System.Collections.Generic.List<Behaviour> Hidden = new System.Collections.Generic.List<Behaviour>();
        internal static bool Bare { get { return Hidden.Count > 0; } }

        private static void Photo(int every)
        {
            long now = System.DateTime.Now.Ticks / 10000, slot = now / every;
            if (Hidden.Count > 0)
            {
                if (_show) { return; }
                Shoot("pic-" + System.DateTime.Now.ToString("HHmmss_f") + "-clean.png");
                _show = true;
                return;
            }
            if (slot == _slot) { return; }
            _slot = slot;
            if (slot % 8 == 7)
            {
                // By name: the pack is not built against Unity's interface module.
                foreach (Object o in Object.FindObjectsOfType(AccessTools.TypeByName("UnityEngine.Canvas")))
                {
                    var c = (Behaviour)o;
                    Traverse t = Traverse.Create(c);
                    if (c.enabled && t.Property("isRootCanvas").GetValue<bool>() && t.Property("renderMode").GetValue().ToString() != "WorldSpace") { c.enabled = false; Hidden.Add(c); }
                }
                return; // the picture is of the next frame
            }
            Shoot("pic-" + new System.DateTime(slot * every * 10000).ToString("HHmmss_f") + ".png");
        }

        private static bool _show;

        private static void Shoot(string name)
        {
            if (Take != null) { Take.Invoke(null, new object[] { Path.Combine(Path.GetDirectoryName(Log.FilePath), name) }); }
        }

        private static bool _close;

        /// <summary>The picture is taken at the end of the frame that asked for it.</summary>
        internal static void AfterPicture()
        {
            if (_show)
            {
                foreach (Behaviour c in Hidden) { if (c != null) { c.enabled = true; } }
                Hidden.Clear();
                _show = false;
            }
            if (!_close) { return; }
            _close = _opened = false;
            CoopPanel.Toggle();
        }
    }
}
#endif
