// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Reflection;
using FlyingWormConsole3.LiteNetLib;
using HarmonyLib;

namespace X2Coop.Net
{
    /// <summary>
    /// Bug in the game's LiteNetLib: a reliable channel that receives a packet it already has marks
    /// "must acknowledge" but does not queue itself for sending, so on a channel that only receives
    /// (the guest's save channel) nothing goes out. If the acknowledgement of the last packets in a
    /// window is lost, the sender repeats them for ever and the transfer stops: the guest sits on
    /// the menu and the host's clock stays held. Queue the channel in that case as well.
    /// Runs on LiteNetLib's receive thread.
    /// </summary>
    internal static class LostAckFix
    {
        private static MethodInfo _queue;

        /// <summary>False when the library changed; joining is refused then.</summary>
        internal static bool Apply(Harmony patcher)
        {
            Assembly lib = typeof(NetManager).Assembly;
            _queue = AccessTools.Method(lib.GetType("FlyingWormConsole3.LiteNetLib.BaseChannel"),
                "AddToPeerChannelSendQueue");
            MethodInfo target = AccessTools.Method(lib.GetType("FlyingWormConsole3.LiteNetLib.ReliableChannel"),
                "ProcessPacket");
            if (_queue == null || target == null) { return false; }
            patcher.Patch(target, postfix: new HarmonyMethod(typeof(LostAckFix), nameof(Postfix)));
            return true;
        }

        private static void Postfix(object __instance, bool __result)
        {
            if (__result) { return; } // a new packet: the library queued the channel itself
            try { _queue.Invoke(__instance, null); }
            catch (Exception) { } // never throw into the receive thread
        }
    }
}
