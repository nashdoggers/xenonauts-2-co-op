#if X2COOP_PROBES
using System;
using System.Reflection;
using Artitas;
using HarmonyLib;
using UnityEngine;
using X2Coop.Net;
using X2Coop.Runtime;
using X2Coop.Session;
using Xenonauts.Strategy.Systems;

namespace X2Coop.Social
{
    /// <summary>
    /// -x2coop.autoSocial=&lt;ms&gt; on both sides: that long after the session is up each side types, sends
    /// a line, pings a city, floods, and (host) stops the clock for 3 s. The two texts are fixed here so
    /// each side can check what arrived without writing it to the log.
    /// </summary>
    internal static class SocialProbe
    {
        private const string FromHost = "Look at <b>this</b> UFO \u00e9\u4e2d \U0001F6F8", FromGuest = "On it, sending two";
        private static float _next;
        private static int _step, _lines, _pings, _wrong;
        private static bool _drawn;

        private static string Expected { get { return SocialRules.Clean(SocialLink.IsHost ? FromGuest : FromHost); } }

        internal static void NoteDraw()
        {
            if (!_drawn) { _drawn = true; Log.Info("social-probe: first draw " + Screen.width + "x" + Screen.height); }
        }

        internal static void OnLine(string text)
        {
            _lines++;
            if (text != Expected && text != "flood") { _wrong++; }
            if (_lines == 1) { Log.Info("social-probe: first line arrived, matches=" + (text == Expected)); }
        }

        internal static void OnPing(SocialLink.Ping p)
        {
            bool mine = p.FromHost == SocialLink.IsHost;
            if (!mine) { _pings++; }
            if (_step > 4 || p.Battle || ScreenGuard.StrategyWorld == null) { return; }
            string s = "social-probe: ping " + (mine ? "sent" : "arrived") + " map=(" + p.X + "," + p.Y + ")" + Nearest(p);
            Camera c = SocialMap.Camera;
            if (c == null) { Log.Info(s + " camera=none"); return; }
            Vector2 screen = SocialMap.ToScreen(c, p.X, p.Y);
            object report = AccessTools.Method(typeof(GeoscapePickingSystem), "GeneratePickingReport", new[] { typeof(Vector2) })
                .Invoke(ScreenGuard.StrategyWorld.GetSystem<GeoscapePickingSystem>(), new object[] { screen });
            var pick = (Common.Picking.Picking2DReport)report;
            Log.Info(s + " screen=(" + screen.x.ToString("0.0") + "," + screen.y.ToString("0.0") + ") of " + Screen.width + "x" + Screen.height
                + " camera=" + c.pixelWidth + "x" + c.pixelHeight + " size=" + c.orthographicSize + " x=" + c.transform.position.x.ToString("0.0")
                + " | the game picks (" + pick.WorldPosition.x.ToString("0.00") + "," + pick.WorldPosition.y.ToString("0.00") + ") there");
        }

        private static string Nearest(SocialLink.Ping p)
        {
            Entity best = null;
            float d = float.MaxValue;
            foreach (Entity e in ScreenGuard.StrategyWorld.FindAllEntitiesMatching(
                Matcher.All<global::Strategy.Components.Geoscape.CityStateMachineComponent>()))
            {
                Vector3 v = e.Position().value;
                float r = Vector2.Distance(v, new Vector2(p.X, p.Y));
                if (r < d) { d = r; best = e; }
            }
            return best == null ? " no city" : " nearest city=" + (best.HasName() ? best.Name().value : "?") + " off by " + d.ToString("0.00");
        }

        private static string Gate()
        {
            object typing = null;
            try { typing = AccessTools.Method(typeof(Common.Input.InputSystem), "IsFocusedOnUIInputField").Invoke(null, null); }
            catch (TargetInvocationException ex) { typing = ex.InnerException.GetType().Name; }
            return "game told typing=" + typing;
        }

        internal static void Tick(Runner runner)
        {
            int ms = DebugSettings.GetInt("autoSocial", 0);
            if (ms <= 0 || SocialLink.Peer < 0 || SocialLink.Chat.Lines.Count == 0 || _step > 8) { return; }
            float now = Time.realtimeSinceStartup;
            if (_next == 0f) { _next = now + ms / 1000f; return; }
            if (now < _next) { return; }
            _next = now + 2f;
            bool host = SocialLink.IsHost;
            switch (++_step)
            {
                case 1:
                    string before = Gate();
                    SocialInput.Guard.Start();
                    string during = Gate();
                    SocialInput.Guard.Stop();
                    Log.Info("social-probe: before, " + before + "; line open, " + during + "; just closed, " + Gate());
                    break;
                case 2:
                    Log.Info("social-probe: later, " + Gate() + "; line sent=" + SocialLink.Say(host ? FromHost : FromGuest));
                    break;
                case 3:
                case 4:
                    int skip = (host ? 0 : 7) + _step;
                    foreach (Entity e in ScreenGuard.StrategyWorld.FindAllEntitiesMatching(
                        Matcher.All<global::Strategy.Components.Geoscape.CityStateMachineComponent>()))
                    {
                        if (skip-- > 0) { continue; }
                        Vector3 v = e.Position().value;
                        SocialLink.PlacePing(v.x, v.y);
                        break;
                    }
                    break;
                case 5:
                    int said = 0, pinged = 0;
                    for (int i = 0; i < 20; i++)
                    {
                        if (SocialLink.Say("flood")) { said++; }
                        if (SocialLink.PlacePing(100 + i, 500)) { pinged++; }
                    }
                    Log.Info("social-probe: 20 at once, let out lines=" + said + " pings=" + pinged);
                    break;
                case 6: // a hostile client: past our own limits
                    byte[] wire = MsgCodec.Encode(new ChatLineMsg { SessionId = runner.SessionId, Text = "flood" });
                    for (int i = 0; i < 30; i++)
                    {
                        runner.Transport.Send(SocialLink.Peer, MsgCodec.ChannelFor(MsgType.ChatLine), wire, 0, wire.Length, MsgCodec.DeliveryFor(MsgType.ChatLine));
                    }
                    break;
                case 7:
                    if (host) { ScreenGuard.StrategyWorld.HandleEvent(TimeControlCommand.Pause()); _next = now + 3f; }
                    break;
                case 8:
                    if (host) { ScreenGuard.StrategyWorld.HandleEvent(TimeControlCommand.Resume(forceResume: true)); }
                    _next = now + 4f;
                    break;
                default:
                    int notes = 0;
                    foreach (ChatEntry e in SocialLink.Chat.Lines) { if (e.Who == Speaker.Note) { notes++; Log.Info("social-probe: note \"" + e.Text + "\""); } }
                    Log.Info("social-probe: done. arrived lines=" + _lines + " wrong=" + _wrong + " pings=" + _pings
                        + " refused=" + SocialLink.Dropped + " kept=" + SocialLink.Chat.Lines.Count + " notes=" + notes);
                    break;
            }
        }
    }
}
#endif
