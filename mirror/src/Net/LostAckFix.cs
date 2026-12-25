// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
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

        // A split message says itself how many parts it has, and the library makes room for all of them at the first.
        // 1 MB + 2 KB, the largest message there is, takes 1037 parts, and each of the four channels has one under way.
        private const int MaxParts = 1100, MaxOpen = 64;
        private static FieldInfo _raw, _open;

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
            try { LimitParts(patcher, lib); }
            catch (Exception ex) { Log.Exception("net part limit", ex); } // joining works without it
            return true;
        }

        private static void LimitParts(Harmony patcher, Assembly lib)
        {
            _raw = AccessTools.Field(lib.GetType("FlyingWormConsole3.LiteNetLib.NetPacket"), "RawData");
            _open = AccessTools.Field(typeof(NetPeer), "_holdedFragments");
            MethodInfo add = AccessTools.Method(typeof(NetPeer), "AddReliablePacket");
            if (_raw == null || _open == null || add == null)
            {
                Log.Warn("net part limit: the library changed, no limit");
                return;
            }
            patcher.Patch(add, prefix: new HarmonyMethod(typeof(LostAckFix), nameof(PartsPrefix)));
        }

        /// <summary>False drops the packet: it claims more parts than any message has, or opens yet another message.</summary>
        private static bool PartsPrefix(object __instance, object __1)
        {
            try
            {
                var b = (byte[])_raw.GetValue(__1);
                if ((b[0] & 0x80) == 0) { return true; } // not split
                return BitConverter.ToUInt16(b, 8) <= MaxParts && ((System.Collections.ICollection)_open.GetValue(__instance)).Count <= MaxOpen;
            }
            catch (Exception) { return true; } // never throw into the receive thread
        }

        private static void Postfix(object __instance, bool __result)
        {
            if (__result) { return; } // a new packet: the library queued the channel itself
            try { _queue.Invoke(__instance, null); }
            catch (Exception) { } // never throw into the receive thread
        }
    }
}
