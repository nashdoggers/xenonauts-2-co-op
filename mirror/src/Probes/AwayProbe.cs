// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
#if X2COOP_PROBES
using System;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Orders;
using X2Coop.Research;
using X2Coop.Session;
using X2Coop.Social;

namespace X2Coop.Probes
{
    /// <summary>
    /// -x2coop.awayTest=1 on both sides: what a guest can do while the host fights. Each time the host
    /// is away for 6 s both sides say a chat line and the guest tries one order of each kind; 6 s after
    /// the map is live again it tries them once more. Allow the orders on the host
    /// (guestResearch, guestEngineering, guestBuild).
    ///   -x2coop.awayPlan=stay,vanish,leave   guest, one word per battle, 9 s into it: lose the connection
    ///                                        without a goodbye, or press Stop and join anew 5 s later
    /// </summary>
    internal static class AwayProbe
    {
        private static bool _away, _done = true;
        private static float _since, _nextNote;
        private static int _lines, _battle;
        private static float _planAt, _joinAt;
        private static string _seen = "";

        internal static void Tick(Runtime.Runner runner)
        {
            if (DebugSettings.GetInt("awayTest", 0) == 0) { return; }
            float now = Time.realtimeSinceStartup;
            Plan(runner, now);
            if (SocialLink.Peer < 0) { return; }
            try
            {
                Hear();
                bool host = SocialLink.IsHost;
                bool away = host ? !ScreenGuard.IsOnStrategy : SessionClient.HostBusy;
                bool settled = away || (host ? !MirrorState.HostJoinFreeze : MirrorState.Mode == MirrorMode.Active);
                if (!host && now >= _nextNote)
                {
                    string s = "phase=" + UI.CoopPanel.Phase + " mode=" + MirrorState.Mode + " busy=" + SessionClient.HostBusy;
                    if (s != _seen) { _seen = s; Log.Info("away: guest " + s); }
                    _nextNote = now + 0.2f;
                }
                if (away != _away || !settled) { _away = away; _done = false; _since = now; return; }
                if (_done || now - _since < 6f) { return; }
                _done = true;
                Log.Info("away: " + (away ? "host is fighting" : "map is live") + ", line sent="
                    + SocialLink.Say((host ? "host " : "guest ") + (away ? "away " : "back ") + _lines));
                if (!host) { Orders(runner); }
            }
            catch (Exception ex) { _done = true; Log.Exception("away", ex); }
        }

        // Nobody else lifts the guest's pause in a scripted run, and then no ship flies any more.
        private static float _liftAt;

        private static void Plan(Runtime.Runner runner, float now)
        {
            if (_liftAt > 0f && now >= _liftAt)
            {
                _liftAt = 0f;
                // The key is a switch: when the host refused the pause, a second press would make one.
                var view = AccessTools.Field(typeof(TimeLink), "_view").GetValue(null) as TimeStateMsg;
                bool held = view != null && view.Holds == PausedBy.Guest;
                if (held) { AccessTools.Method(typeof(TimeLink), "PauseKey").Invoke(null, null); }
                Log.Info("away: pause " + (held ? "lifted" : "was not there"));
            }
            string plan = DebugSettings.Get("awayPlan");
            if (string.IsNullOrEmpty(plan) || runner.Transport == null) { return; }
            if (_joinAt > 0f && now >= _joinAt)
            {
                _joinAt = 0f;
                Log.Info("away: join again");
                runner.Transport.Connect("127.0.0.1", DebugSettings.GetInt("port", Protocol.DefaultPort));
            }
            if (!SessionClient.HostBusy) { _planAt = 0f; return; }
            if (_planAt == 0f) { _planAt = now + 9f; }
            if (_planAt < 0f || now < _planAt) { return; }
            _planAt = -1f;
            string[] words = plan.Split(',');
            string word = _battle < words.Length ? words[_battle] : "stay";
            _battle++;
            Log.Info("away: battle " + _battle + " plan=" + word);
            if (word == "vanish") { runner.Transport.DevVanish(); }
            else if (word == "leave")
            {
                AccessTools.Method(typeof(UI.CoopPanel), "OnStopClicked").Invoke(null, null);
                _joinAt = now + 5f;
            }
        }

        private static void Orders(Runtime.Runner runner)
        {
            var research = ResearchLink.GuestView;
            int key = research == null ? 0 : research.Keys.FirstOrDefault(k => k != research.Active);
            if (key != 0) { ResearchLink.Order(key); }
            Log.Info("away: research key=" + key + " waiting=" + ResearchLink.Waiting + " text=" + ResearchLink.GuestText);
            var shop = EngineeringLink.GuestView;
            bool sent = shop != null && shop.Bases.Length > 0 && EngineeringLink.Order(EngineeringAction.Add, shop.Bases[0],
                shop.Items.Length > 0 ? shop.Items[0].Key : 0, 1);
            Log.Info("away: workshop list=" + (shop != null) + " sent=" + sent + " text="
                + Traverse.Create(typeof(EngineeringLink)).Field("_text").GetValue());
            var build = BuildLink.GuestView;
            sent = BuildLink.Order(runner, new BuildOrderMsg
            {
                Action = BuildAction.HireStaff, Target = BuildLink.Scientist, Quantity = 1,
                BaseKey = build != null && build.Bases.Length > 0 ? build.Bases[0].Key : 0,
            });
            Log.Info("away: hire list=" + (build != null) + " sent=" + sent + " text=" + BuildLink.GuestText);
            AccessTools.Method(typeof(TimeLink), "PauseKey").Invoke(null, null);
            Log.Info("away: pause asked");
            _liftAt = Time.realtimeSinceStartup + 4f;
        }

        // Texts are the test's own, never a player's.
        private static void Hear()
        {
            Speaker other = SocialLink.IsHost ? Speaker.Guest : Speaker.Host;
            int n = SocialLink.Chat.Lines.Count(l => l.Who == other);
            if (n == _lines) { return; }
            _lines = n;
            Log.Info("away: chat arrived \"" + SocialLink.Chat.Lines.Last(l => l.Who == other).Text + "\"");
        }
    }
}
#endif
