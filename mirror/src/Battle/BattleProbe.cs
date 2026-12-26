#if X2COOP_PROBES
using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Common.Content;
using Common.Content.DataStructures;
using Common.Content.Descriptors;
using Common.Screens.DataStructures;
using HarmonyLib;
using UnityEngine;
using X2Coop.Net;
using Xenonauts;
using Xenonauts.GroundCombat;
using Xenonauts.UI;

namespace X2Coop.Battle
{
    /// <summary>
    /// Probe builds only. -x2coop.battleProbe=name starts one of the game's own ready-made battles
    /// (default, default_rifles, ...) straight from the map, stands in for the guest, and plays a
    /// script of good and bad orders. Every message goes through the real encoder and decoder.
    ///   -x2coop.battleProbeStart=0   use the battle that is already running
    ///   -x2coop.battleProbeNet=1     on both PCs: a real guest gives the orders over the connection
    ///   -x2coop.battleProbeQuit=0    keep the game open afterwards
    ///   -x2coop.battleClicks=1       on both PCs, with battleProbeNet: the guest plays through the battle screen (BattleClickScript); 2 = the scenes in BattleClickScenes, 3 = grenades, 4 and 5 = BattleFixScenes, 6 and 7 = BattleAloneScenes, 21 = BattleBoxScene, 22 = BattleLoadScene
    ///   -x2coop.battleProbeAlone=1   on the host: start the battle before a guest is there, for one who joins during it
    ///   -x2coop.battleTalk=4         on both PCs, with battleProbeNet: conversations instead of orders, each line this many seconds (BattleTalkProbe)
    ///   -x2coop.battleGoals=1        on both PCs, with battleProbeNet: mission goals and notices instead of orders; 2 = the guest joins during the battle (BattleGoalsScene)
    /// </summary>
    internal static class BattleProbe
    {
        internal const int FakePeer = 7001;
        internal static readonly Guid FakeSession = new Guid("5b0a3a54-6c1f-4b56-9c0b-0f5f0c0d0e0f");
        internal static bool Fake;

        private static string _step = "wait";
        private static float _next, _since;
        private static string _seen;
        private static bool _off;
        private static IEnumerator<bool> _script;
        private static BattleResultMsg _raw;
        private static int _passed, _failed;

        internal static void Poll()
        {
            string name = DebugSettings.Get("battleProbe");
            float now = Time.realtimeSinceStartup;
            if (_off || string.IsNullOrEmpty(name) || now < _next) { return; }
            _next = now + 0.1f;
            try { if (Net && Runtime.Runner.Instance.Transport.CurrentRole == NetTransport.Role.Guest) { GuestStep(); } else { Step(name, now); } }
            catch (Exception ex) { _off = true; Log.Exception("bprobe " + _step, ex); Finish(); }
        }

        private static bool Net { get { return DebugSettings.GetInt("battleProbeNet", 0) != 0; } }

        private static bool Alone { get { return DebugSettings.GetInt("battleProbeAlone", 0) != 0; } }

        private static bool Clicks { get { return DebugSettings.GetInt("battleClicks", 0) != 0; } }

        private static void GuestStep()
        {
            if (_script == null) { _script = (BattleClickScript.GoalScene ? BattleClickScript.RunGuestGoals() : BattleTalkProbe.On ? BattleTalkProbe.RunGuest() : Clicks ? BattleClickScript.RunGuest() : BattleScript.RunGuest()).GetEnumerator(); }
            if (!_script.MoveNext()) { _off = true; Log.Info("bprobe: guest finished ok=" + _passed + " wrong=" + _failed); }
        }

        private static void Go(string step)
        {
            Log.Info("bprobe: " + _step + " -> " + step);
            _step = step;
            _since = Time.realtimeSinceStartup;
        }

        private static void Step(string name, float now)
        {
            var sm = XenonautsMain.Instance == null ? null : XenonautsMain.Instance.ScreenManager;
            if (sm == null) { return; }
            World w = BattleOrders.BattleWorld();
            string s = sm.CurrentScreen + (sm.IsTransitioning ? " moving" : "")
                + (w == null ? "" : " " + Probes.GroundTripProbe.Phase(w)); // safe while a loaded battle is still being built
            if (s != _seen) { _seen = s; Log.Info("bprobe: " + s); }
            switch (_step)
            {
                case "wait":
                    if (DebugSettings.GetInt("battleProbeStart", 1) == 0) { if (w != null) { Go("deploy"); } return; }
                    if (sm.CurrentScreen != GameScreens.Strategy || sm.IsTransitioning || !X2Coop.Session.ScreenGuard.IsOnStrategy || now < 5f) { return; }
                    if (Net && !Alone && (X2Coop.Session.SessionHost.GuestPeerId < 0 || Mirror.MirrorState.HostJoinFreeze || Replication.DeltaSender.PosSent == 0)) { _since = now; return; }
                    // The map is still loading its own content when it first appears; run r2 started then and the battle failed to load.
                    if (_since == 0f) { _since = now; }
                    if (now - _since < (Net && !Alone ? 5f : 25f)) { return; }
                    StartBattle(name);
                    Go("loading");
                    return;
                case "loading":
                    Accept();
                    if (w != null) { Go("deploy"); }
                    else if (now - _since > 120f) { throw new Exception("the battle did not load"); }
                    return;
                case "deploy":
                    Accept();
                    if (w == null || BattleWatch.GuestPending) { return; } // the guest's copy is on its way
                    var logic = w.GetSystem<GroundCombatLogicSystem>();
                    var ui = w.GetSystem<GroundCombatUIStateSystem>();
                    if (logic.IsInPhase(GCPhases.DEPLOY_CONTROL) && AccessTools.Field(typeof(GroundCombatUIStateSystem), "_deployPromise").GetValue(ui) != null)
                    {
                        ui.PlayerPassDeployment();
                        return;
                    }
                    if (BattleOrders.PlayersTurn(w))
                    {
                        Fake = !Net;
                        _script = (BattleClickScript.GoalScene ? BattleClickScript.RunHostGoals() : BattleTalkProbe.On ? BattleTalkProbe.RunHost() : Net && Clicks ? (BattleClickScript.Scenes ? BattleClickScript.RunHostScenes() : BattleClickScript.RunHost()) : Net ? BattleScript.RunHost() : BattleScript.Run()).GetEnumerator();
                        Go("script");
                    }
                    else if (now - _since > 300f) { throw new Exception("no player turn"); }
                    return;
                case "script":
                    if (!_script.MoveNext()) { _off = true; Finish(); }
                    return;
            }
        }

        private static void Finish()
        {
            Fake = false;
            Log.Info("bprobe: finished ok=" + _passed + " wrong=" + _failed);
            if (DebugSettings.GetInt("battleProbeQuit", 1) != 0) { Application.Quit(); }
        }

        /// <summary>Tries the names in turn (comma separated) and takes the first battle with players in it.</summary>
        private static void StartBattle(string names)
        {
            if (DebugSettings.GetInt("battleNight", 0) == 1)
            {
                new Harmony("x2coop.probe.night").Patch(AccessTools.PropertyGetter(typeof(GCStateConfiguration), "ResolvedMapMetaProperties"),
                    postfix: new HarmonyMethod(typeof(BattleProbe), nameof(NightPostfix)));
            }
            foreach (string name in names.Split(','))
            {
                GCParameters p;
                try
                {
                    AssetDescriptor d = AssetDescriptor.Construct<IScreenParameters>(name, GameScreens.GroundCombat);
                    if (!AssetReference.ContentManager.Exists(d)) { Log.Info("bprobe: no battle called " + name); continue; }
                    AssetReference.ContentManager.Load(d);
                    var g = AssetReference.ContentManager.Get(d).Get<object>() as GCParameters;
                    Log.Info("bprobe: " + name + " players=" + (g == null ? "none" : string.Join(", ", g.players.Select(x => x.name + ":" + x.type + "x" + x.actors.Count))));
                    if (g == null || g.players.Count == 0) { continue; }
                    // The game's own preparation for starting straight into a battle: picks the map, campaign and difficulty.
                    p = (GCParameters)AccessTools.Method(typeof(XenonautsMain), "CustomizeGCParameters")
                        .Invoke(XenonautsMain.Instance, new object[] { g.Clone() });
                    Log.Info("bprobe: starting " + p);
                }
                catch (Exception ex) { Log.Exception("bprobe battle " + name, ex); continue; }
                XenonautsMain.Instance.ScreenManager.RequestMoveTo(GameScreens.GroundCombat, p, true);
                return;
            }
            throw new Exception("no usable battle in " + names);
        }

        /// <summary>-x2coop.battleNight=1: the ready-made battle is played at night, whatever its map says.</summary>
        private static void NightPostfix(Template __result)
        {
            if (__result != null && !Equals(__result.Get<Xenonauts.Common.Components.TimeOfDay>(), Xenonauts.Common.Components.TimeOfDay.Night()))
            {
                __result.AddTimeOfDay(Xenonauts.Common.Components.TimeOfDay.Night());
            }
        }

        /// <summary>The loading screen waits for a click when there is a briefing.</summary>
        internal static void Accept()
        {
            foreach (var l in UnityEngine.Object.FindObjectsOfType<Xenonauts.Screens.LoadingScreen.LoadingScreenBehavior>())
            {
                var p = AccessTools.Field(l.GetType(), "_promise").GetValue(l);
                var b = AccessTools.Field(l.GetType(), "acceptButton").GetValue(l);
                if (p == null || b == null) { continue; }
                Log.Info("bprobe: accepting the briefing");
                object click = Traverse.Create(b).Property("onClick").GetValue() ?? Traverse.Create(b).Field("onLeftClick").GetValue();
                var ev = click as UnityEngine.Events.UnityEvent;
                if (ev != null) { ev.Invoke(); }
            }
        }

        // ---- standing in for the network ----

        /// <summary>Host to guest.</summary>
        internal static void Receive(byte[] wire)
        {
            NetMessage m;
            if (!MsgCodec.TryDecode(wire, FakeSession, out m)) { throw new Exception("host message did not decode"); }
            if (m is BattleSquadMsg) { BattleRequests.OnSquad((BattleSquadMsg)m); }
            else if (m is BattleResultMsg) { _raw = (BattleResultMsg)m; BattleRequests.OnResult(_raw); }
        }

        /// <summary>Guest to host.</summary>
        internal static bool Ask(NetMessage msg)
        {
            NetMessage m;
            byte[] wire = MsgCodec.Encode(msg);
            if (wire == null || !MsgCodec.TryDecode(wire, FakeSession, out m)) { throw new Exception("guest message did not decode"); }
            if (m is BattleOrderMsg) { BattleOrders.OnOrder(FakePeer, (BattleOrderMsg)m); }
            else if (m is BattleReadyMsg) { BattleOrders.OnReady(FakePeer, (BattleReadyMsg)m); }
            return true;
        }

        /// <summary>A hostile guest: sends exactly this order, past every check on the guest's side.</summary>
        internal static BattleCode Raw(BattleOrder o)
        {
            _raw = null;
            Ask(new BattleOrderMsg { SessionId = FakeSession, Order = o });
            return _raw == null ? BattleCode.None : _raw.Code;
        }

        /// <summary>For a script that words its own lines.</summary>
        internal static void Count(bool ok) { if (ok) { _passed++; } else { _failed++; } }

        internal static void Check(string what, bool ok, string saw)
        {
            Count(ok);
            Log.Info("bprobe: " + (ok ? "ok    " : "WRONG ") + what + " (" + saw + ")");
        }
    }
}
#endif
