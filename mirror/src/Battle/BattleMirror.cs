using System;
using System.Reflection;
using Artitas;
using HarmonyLib;
using RSG;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Components;
using Xenonauts.GroundCombat.Events;
using Xenonauts.UI;
using X2Coop.Mirror;
using X2Coop.Session;

namespace X2Coop.Battle
{
    /// <summary>
    /// Guest side of the battle mirror. The loaded battle must never act by
    /// itself: the firewall already drops its writes, and these prefixes stop
    /// the calls that would start an action or end a turn, because a started
    /// action whose writes are dropped can hang. Gated on the bound mirror
    /// world being a battle, so nothing changes on the map or in local play.
    /// </summary>
    public static class BattleMirror
    {
        public static long Refused;

        /// <summary>True while the guest's active mirror is a battle.</summary>
        public static bool Watching
        {
            get { return MirrorState.Active && BattleWatch.IsBattle(SaveReceiver.MirrorWorld); }
        }

        public static void Apply(Harmony patcher)
        {
            Patch(patcher, typeof(ActionSystem), "ProduceAct", nameof(ProduceActPrefix));
            Patch(patcher, typeof(ActionSystem), "DeployActor", nameof(SystemPrefix));
            Patch(patcher, typeof(ActionSystem), "AbortAllActsOfActor", nameof(SystemPrefix));
            Patch(patcher, typeof(GroundCombatUIStateSystem), "PlayerPassDeployment", nameof(SystemPrefix));
            Patch(patcher, typeof(GroundCombatUIStateSystem), "CanEndTurn", nameof(CanEndTurnPrefix));
        }

        private static void Patch(Harmony patcher, Type type, string name, string prefix)
        {
            try
            {
                MethodInfo m = AccessTools.Method(type, name);
                if (m == null) { Log.Warn("battle-mirror: method not found " + type.Name + "." + name); return; }
                patcher.Patch(m, prefix: new HarmonyMethod(AccessTools.Method(typeof(BattleMirror), prefix)));
                Log.Info("battle-mirror: patch-applied " + type.Name + "." + name);
            }
            catch (Exception ex)
            {
                Log.Exception("battle-mirror patch " + name, ex);
            }
        }

        /// <summary>
        /// Loaded far enough to become the mirror: the game's own load steps are
        /// over and the logic is parked where it waits for a player.
        /// </summary>
        internal static bool Loaded(World w)
        {
            if (!w.Initialized || w.FindTagged<MissionTag>() == null) { return false; }
            var logic = w.GetSystem<GroundCombatLogicSystem>();
            return logic.GetStep() is Common.FSM.Systems.Steps.Main
                && (logic.IsInPhase(GCPhases.TURN_CONTROL) || logic.IsInPhase(GCPhases.DEPLOY_CONTROL));
        }

        /// <summary>
        /// The guest's copy of the host's battle, also while a fresh one is on its way. An action started then would
        /// still be running when the connection drops and this copy is held again.
        /// </summary>
        internal static bool Held(World w)
        {
            return BattleWatch.IsBattle(w) && ((MirrorState.Active && ReferenceEquals(w, SaveReceiver.MirrorWorld))
                || ReferenceEquals(w, SaveReceiver.OldCopy));
        }

        private static bool Refuse(World w, string what)
        {
            try
            {
                if (!Held(w)) { return false; }
                if (Refused++ < 20) { Log.Info("battle-mirror: refused " + what + " (only the host acts)"); }
                return true;
            }
            catch (Exception ex)
            {
                Log.Exception("battle-mirror refuse", ex);
                return false;
            }
        }

        private static bool ProduceActPrefix(ActionSystem __instance, EntityActCommand command)
        {
            if (Refuse(__instance.World, "act " + (command != null ? command.GetType().Name : "?"))) { BattleClicks.Act(command); }
            else if (command == null || command.Parameters == null || !BattleOrders.HostMayNot(command.Parameters.Actor, command.UserInitiated))
            {
                BattleOrders.HostOrdered(command);
                return true;
            }
            // Callers may wait on it.
            if (command != null && command.Promise == null)
            {
                command.Promise = new Promise();
                command.Promise.Resolve();
            }
            return false;
        }

        private static bool SystemPrefix(Artitas.Systems.EventSystem __instance, MethodBase __originalMethod, object[] __args)
        {
            if (!Refuse(__instance.World, __originalMethod.Name))
            {
                var stop = __args.Length > 0 ? __args[0] as AttemptAbortAllActsOfActorCommand : null;
                return stop == null || !BattleOrders.HostMayNot(stop.Actor, stop.UserInitiated, true);
            }
            BattleClicks.Refused(__originalMethod.Name, __args.Length > 0 ? __args[0] : null);
            return false;
        }

        private static bool CanEndTurnPrefix(GroundCombatUIStateSystem __instance, ref bool __result)
        {
            if (!Held(__instance.World)) { return true; }
            __result = BattleClicks.MayEndTurn && !BattleRequests.Squad.GuestReady; // already said yes: a second yes would take it back
            return false;
        }
    }
}
