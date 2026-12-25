// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using Artitas;
using UnityEngine;
using X2Coop.Battle;
using X2Coop.Net;
using X2Coop.Runtime;
using Xenonauts;

namespace X2Coop.Session
{
    /// <summary>
    /// Host: tells the guest which screen the host is on. Looked at on every frame while a screen changes,
    /// because the game stops drawing frames soon after a load begins and the word must be out by then.
    /// </summary>
    internal static class HostStage
    {
        private static int _peer = -1;
        private static HostPlace _said;
        private static float _next;
        private static bool _failed;

        /// <summary>Main thread, every frame.</summary>
        internal static void Tick(Runner runner)
        {
            NetTransport t = runner == null ? null : runner.Transport;
            int peer = t != null && t.CurrentRole == NetTransport.Role.Host ? SessionHost.GuestPeerId : -1;
            if (peer != _peer) { _peer = peer; _said = HostPlace.Unknown; _next = 0f; }
            if (peer < 0) { return; }
            try
            {
                HostPlace now = Look();
                if (now == _said || now == HostPlace.Unknown) { return; }
                var msg = new HostPlaceMsg { SessionId = runner.SessionId, Place = now };
                byte[] wire = MsgCodec.Encode(msg);
                if (wire == null || !t.Send(peer, MsgCodec.ChannelFor(msg.Type), wire, 0, wire.Length, MsgCodec.DeliveryFor(msg.Type))) { return; }
                _said = now;
                Log.Info("host-stage: told the guest " + now);
            }
            catch (Exception ex)
            {
                if (_failed) { return; }
                _failed = true;
                Log.Exception("host-stage", ex);
            }
        }

        private static HostPlace Look()
        {
            var screens = XenonautsMain.Instance == null ? null : XenonautsMain.Instance.ScreenManager;
            if (screens == null) { return HostPlace.Unknown; }
            if (screens.IsTransitioning)
            {
                if (To(GameScreens.GroundCombat)) { return HostPlace.LoadingMission; }
                if (To(GameScreens.Strategy)) { return HostPlace.LoadingMap; }
                if (To(GameScreens.MainMenu)) { return HostPlace.Menu; }
                return _said; // the last fade of a change that was already told
            }
            if (Time.realtimeSinceStartup < _next) { return _said; }
            _next = Time.realtimeSinceStartup + 0.2f;
            switch (screens.CurrentScreen)
            {
                case GameScreens.MainMenu: return HostPlace.Menu;
                case GameScreens.Strategy: return ScreenGuard.IsOnStrategy ? HostPlace.Map : HostPlace.LoadingMap;
                case GameScreens.GroundCombat:
                    World battle = BattleWatch.Current;
                    if (battle == null || !battle.Initialized) { return HostPlace.LoadingMission; }
                    return BattleOrders.MissionOver(battle) ? HostPlace.MissionOver : HostPlace.Battle;
                default: return _said;
            }
        }

        private static bool To(GameScreens screen)
        {
            var screens = XenonautsMain.Instance.ScreenManager;
            return screens.IsQueuedForMoveTo(screen) || screens.IsLoading(screen);
        }
    }
}
