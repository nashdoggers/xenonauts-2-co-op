// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using Artitas;
using HarmonyLib;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Runtime;
using X2Coop.Session;
using X2Coop.Social;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.UI;

namespace X2Coop.Orders
{
    /// <summary>
    /// The guest renames a soldier in the game's own box. The box opens as always; what it would write is
    /// asked of the host instead. A name costs nothing and harms nothing, so there is no switch for it.
    /// </summary>
    internal static class RenameLink
    {
        private static Runner _runner;
        private static readonly RateGate In = new RateGate(5, 1f);

        internal static void Apply(Harmony patcher)
        {
            var write = AccessTools.Method(typeof(SoldierInfoPanelController), "<OnCreate>b__38_15");
            if (write == null) { Log.Warn("rename: the game's box not found, only the host can rename"); return; }
            patcher.Patch(write, prefix: new HarmonyMethod(typeof(RenameLink), nameof(WritePrefix)));
        }

        internal static void Attach(Runner runner)
        {
            if (ReferenceEquals(_runner, runner)) { return; }
            _runner = runner;
            In.Reset();
            runner.MessageDecoded += OnMessage;
        }

        private const string Lost = "The host did not get the new name. Try again.";

        private static bool WritePrefix(SoldierInfoPanelController __instance, string __0)
        {
            if (MirrorState.Mode == MirrorMode.Off) { return true; }
            try
            {
                string name = RenameOrderMsg.Clean(__0);
                Entity soldier = __instance.Target == null ? null : __instance.Target.X;
                if (name.Length == 0) { GuestScreens.Hint("That name is empty"); return false; }
                Replication.EntityIdMap map = Replication.StateApplier.Map; // none while a new copy of the map arrives
                if (soldier == null || !soldier.IsAlive() || map == null || !Ask(map.HostIdLive(soldier.ID), name)) { GuestScreens.Hint(Lost); }
            }
            catch (Exception ex) { Log.Exception("rename ask", ex); GuestScreens.Hint(Lost); }
            return false;
        }

        private static bool Ask(int soldier, string name)
        {
            if (_runner == null || _runner.Transport == null || soldier < 0 || SessionClient.Status != "in-session" || SessionClient.HostBusy) { return false; }
            var msg = new RenameOrderMsg { SessionId = _runner.SessionId, Soldier = soldier, Name = name };
            byte[] wire = MsgCodec.Encode(msg);
            return wire != null && _runner.Transport.Send(_runner.Transport.ServerPeerId, MsgCodec.ChannelFor(msg.Type), wire, 0, wire.Length, MsgCodec.DeliveryFor(msg.Type));
        }

        private static void OnMessage(int peer, NetMessage msg)
        {
            var order = msg as RenameOrderMsg;
            if (order == null || _runner.Transport.CurrentRole != NetTransport.Role.Host || peer != SessionHost.GuestPeerId) { return; }
            try
            {
                string why = In.Take(Time.realtimeSinceStartup) ? Carry(order) : "too many";
                Log.Info("rename: soldier " + order.Soldier + " by the guest -> " + (why ?? "done"));
            }
            catch (Exception ex) { Log.Exception("rename", ex); }
        }

        /// <summary>Null when the soldier has the new name, else why not.</summary>
        private static string Carry(RenameOrderMsg order)
        {
            World w = ScreenGuard.StrategyWorld;
            if (w == null || MirrorState.HostJoinFreeze) { return "not on the map"; }
            string name = RenameOrderMsg.Clean(order.Name); // never trust the sender's cleaning
            Entity e = w.EntityManager.GetEntity(order.Soldier);
            if (name.Length == 0 || e == null || !e.IsAlive() || !e.HasName()
                || !e.HasDivisionType() || e.DivisionType().value != DivisionTypeComponent.Type.Soldier) { return "not a soldier"; }
            e.AddName(name);
            return null;
        }
    }
}
