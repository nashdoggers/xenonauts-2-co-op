using System;
using Artitas;
using Artitas.Utils;
using Code.Screens.Common.Systems;
using Common.Components;
using Common.Content.DataStructures;
using Common.Content.Lifecycle;
using Common.FSM.Systems;
using Common.Mechanics.Factions;
using Xenonauts;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Components;
using Xenonauts.GroundCombat.Systems;
using Xenonauts.Strategy.Components.MainBase;
using Xenonauts.UI;
using X2Coop.Mirror;
using X2Coop.Runtime;
using X2Coop.Session;

namespace X2Coop.Battle
{
    /// <summary>
    /// Host side of "the guest watches the ground battle" (on from the
    /// start; -x2coop.battleWatch=0 on the host starts with it off).
    ///
    /// A battle is a second Artitas world on its own screen. This class tracks
    /// that world, decides when a save of it is safe to take, and answers which
    /// world the save streamer, the change capture, the sender and the hash
    /// check should look at. Off, or with no battle, every answer is the
    /// strategy world, so the map mirror is untouched.
    /// </summary>
    public static class BattleWatch
    {
        internal const string WorldName = "GroundCombatWorld";

        private static WeakReference<World> _battle;
        // A stream was asked for in this battle (cleared to ask again).
        private static bool _asked;
        // The battle was serialized: its changes now belong on the wire. Before
        // that, capture would turn the whole loading map into deltas.
        private static bool _open;
        // A copy of this battle went out at least once.
        private static bool _offered;
        private static int _failed;   // times the guest could not show this battle
        private static int _failRound; // the round it last failed in: try again in a later one
        private const int MaxFails = 3;
        private static string _held;

        public static bool Enabled { get { return BattleSwitches.Watch; } }

        /// <summary>The host's live battle world, or null (also null while the map is up).</summary>
        public static World Live
        {
            get
            {
                try
                {
                    if (!Enabled || ScreenGuard.IsOnStrategy) { return null; }
                    return Current;
                }
                catch { return null; }
            }
        }

        /// <summary>This game's battle world on either role, whatever the setting says, or null.</summary>
        internal static World Current
        {
            get
            {
                World w = Resolve(_battle);
                return w != null && !w.Disposed ? w : null;
            }
        }

        /// <summary>World the save streamer serializes.</summary>
        public static World StreamWorld { get { return Live ?? ScreenGuard.StrategyWorld; } }

        /// <summary>World whose changes are captured, sent and hashed.</summary>
        public static World SourceWorld { get { return _open ? StreamWorld : ScreenGuard.StrategyWorld; } }

        /// <summary>The guest has, or is getting, a copy: what changes from here on is sent.</summary>
        internal static bool Open { get { return _open; } }

        /// <summary>A copy of this battle was offered to the guest.</summary>
        internal static bool Asked { get { return _asked; } }

        internal static bool IsBattle(World w)
        {
            return w != null && w.Name == WorldName;
        }

        public static void OnWorldCreate(IContentPackLifecycle.Section section, WeakReference<World> world)
        {
            if (section != IContentPackLifecycle.Section.GroundCombat) { return; }
            World w = Resolve(world);
            if (!IsBattle(w)) { return; }
            Reset();
            _battle = world;
            if (Enabled) { Log.Info("battle-watch: battle world bound world=" + w.GetHashCode()); }
        }

        public static void OnWorldDispose(IContentPackLifecycle.Section section, WeakReference<World> world)
        {
            if (section != IContentPackLifecycle.Section.GroundCombat || _battle == null) { return; }
            World w = Resolve(world), cur = Resolve(_battle);
            if (w != null && cur != null && !ReferenceEquals(w, cur)) { return; }
            bool was = _offered;
            Reset();
            if (!was || !Enabled) { return; }
            Log.Info("battle-watch: battle world gone");
            // Same release as leaving the map: the queued stream, the deltas and
            // the join freeze all belong to the dead world. If the new map is
            // already up its HostReturned was sent, and must stay the last word.
            if (!ScreenGuard.IsOnStrategy) { SessionHost.NotifyStrategyPresence(false); }
        }

        public static void Reset()
        {
            _battle = null;
            _asked = false;
            _open = false;
            _offered = false;
            _failed = 0;
            _failRound = -1;
            _held = null;
        }

        /// <summary>Host per-frame: offer the battle to the guest at the first moment it can be saved.</summary>
        public static void Tick(Runner runner)
        {
            BattleCues.Flush(runner);
            BattleBlasts.Flush(runner);
            BattleTalk.Flush(runner);
            World w = Live;
            if (w == null || _asked || !SessionHost.HasGuest || runner == null) { return; }
            if (_failed >= MaxFails || !Ready(w) || (_failed > 0 && Round(w) == _failRound)) { return; }
            _asked = true;
            _offered = true;
            Log.Info("battle-watch: streaming the battle to the guest phase=" + Phase(w));
            SaveStreamer.QueueOnAccept(runner, SessionHost.GuestPeerId, runner.SessionId);
        }

        /// <summary>
        /// The guest asked for a fresh copy. In a battle that waits for the next
        /// safe moment (<see cref="Tick"/>) instead of timing out mid-turn.
        /// True = taken care of here.
        /// </summary>
        public static bool TakeResync()
        {
            if (Live == null) { return false; }
            _asked = false;
            Log.Info("battle-watch: fresh copy wanted, sent at the next safe moment");
            return true;
        }

        /// <summary>
        /// A guest joined while the host is in a battle. It hears that the host is off the map, as a guest who was
        /// there from the start did, and <see cref="Tick"/> sends it the battle at the next safe moment.
        /// </summary>
        internal static void GuestJoined()
        {
            CloseStream(); // still open if the last guest was lost in this battle
            _offered = false;
            _failed = 0;
            _failRound = -1;
            SessionHost.NotifyStrategyPresence(false);
            Log.Info("battle-watch: a guest joined during the battle");
        }

        /// <summary>The guest is here but could not load this battle, and no copy is on its way: nobody waits for it.</summary>
        internal static bool Blind { get { return _failed > 0 && !_asked && !_open && Live != null; } }

        /// <summary>
        /// The guest could not show this battle, or never answered. The battle goes on, the guest stays in the
        /// session and waits for the map. It gets another copy in a later round, three times at most.
        /// </summary>
        internal static void NoteFailed(string why)
        {
            World w = Live;
            if (w == null || !_offered) { return; }
            _failed++;
            _failRound = Round(w);
            CloseStream();
            Log.Warn("battle-watch: the guest can not see this battle (" + why + ") n=" + _failed
                + (_failed < MaxFails ? ", trying again in a later round" : ", not trying again"));
        }

        // Nothing of this battle may reach the guest until it has a new copy.
        private static void CloseStream()
        {
            _open = false;
            _asked = false;
            try { Replication.DeltaSender.OnHostLeft(); }
            catch (Exception ex) { Log.Exception("battle-watch stop", ex); }
        }

        /// <summary>
        /// The host turns watching off. The guest gets nothing more of this battle and is told the host is
        /// away, as it would be without watching; turning it on again sends a new copy.
        /// </summary>
        internal static void StopSending(string why)
        {
            if (Live == null || !_offered) { return; }
            CloseStream();
            _offered = false;
            SessionHost.NotifyStrategyPresence(false);
            Log.Info("battle-watch: stopped sending this battle (" + why + ")");
        }

        /// <summary>The copy on its way is of a battle (its watchdog must not cost the guest its seat).</summary>
        internal static bool Streaming { get { return _asked && Live != null; } }

        /// <summary>The guest is ready, but only after we gave up waiting: what it shows is out of date.</summary>
        internal static bool TooLate { get { return _offered && !_open && Live != null; } }

#if X2COOP_PROBES
        /// <summary>Scripted tests hold the turn while this is true, so the guest sees all of it.</summary>
        internal static bool GuestPending
        {
            get
            {
                World w = Live;
                if (w == null || !SessionHost.HasGuest) { return false; }
                return _asked ? MirrorState.HostJoinFreeze : _failed == 0 || (_failed < MaxFails && Round(w) != _failRound);
            }
        }
#endif

        private static int Round(World w)
        {
            try { return (int)w.FindTagged<MissionTag>().Rounds().Value; }
            catch { return -1; }
        }

        /// <summary>SaveStreamer calls this right before it serializes <paramref name="w"/>.</summary>
        internal static void NoteSerializing(World w)
        {
            if (IsBattle(w)) { _open = true; BattleCues.NewCopy(); BattleBlasts.NewCopy(); BattleTalk.NewCopy(w); }
        }

        /// <summary>
        /// The game's own rule for a manual save (GroundCombatSaveGameSystem.
        /// CanQueueSaveGameRequest): a local player is in control and no action
        /// is running. The deployment screen counts too.
        /// </summary>
        internal static bool Ready(World w)
        {
            try
            {
                string why = NotReady(w);
                if (why != _held)
                {
                    _held = why;
                    Log.Info("battle-watch: " + (why == null ? "ready to save" : "not ready to save: " + why)
                        + " phase=" + Phase(w));
                }
                return why == null;
            }
            catch (Exception ex)
            {
                Log.Exception("battle-watch ready", ex);
                return false;
            }
        }

        private static string NotReady(World w)
        {
            if (w == null || !w.Initialized || w.FindTagged<MissionTag>() == null) { return "loading"; }
            if (XenonautsMain.Instance.ScreenManager.IsTransitioning) { return "changing screen"; }
            if (w.FindTagged(GroundCombatConstants.MISSION_CONCLUDING_TAG) != null) { return "mission over"; }
            var logic = w.GetSystem<GroundCombatLogicSystem>();
            if (!(logic.GetStep() is Steps.Main)) { return "between steps"; }
            var act = w.GetSystem<ActionSystem>();
            if (act.IsBusy || !act.IsEmpty) { return "action running"; }
            if (logic.IsInPhase(GCPhases.DEPLOY_CONTROL)) { return null; }
            if (!logic.IsInPhase(GCPhases.TURN_CONTROL)) { return "between turns"; }
            Entity owner = w.FindTagged<TurnOwnerPlayerTag>();
            if (owner == null || !owner.IsMemberOfLocalPlayers()) { return "not a player turn"; }
            return w.GetSystem<GroundCombatUIStateSystem>().CanEndTurn(w, owner) ? null : "turn not open";
        }

        internal static string Phase(World w)
        {
            try
            {
                var logic = w != null ? w.GetSystem<GroundCombatLogicSystem>() : null;
                return logic == null ? "-" : logic.GetPhase().GetType().Name + "/" + logic.GetStep().GetType().Name;
            }
            catch { return "?"; }
        }

        /// <summary>Campaign date of a battle world (same source as the game's battle saves).</summary>
        internal static DateTime Geodate(World w)
        {
            try
            {
                Entity m = w.FindTagged<MissionTag>();
                return m != null && m.HasGeoscapeDateTime() ? m.GeoscapeDateTime().value : default(DateTime);
            }
            catch { return default(DateTime); }
        }

        /// <summary>
        /// Battle saves carry two things a map save does not: the map and the
        /// parameters the battle was started with (GroundCombatScreen.OnSetup
        /// reads both on load).
        /// </summary>
        internal static void FillSave(World w, SaveGame save)
        {
            if (!IsBattle(w)) { return; }
            save.map = w.FindTagged<MissionTag>().CurrentMap().value.AsOptional();
            var screen = (GroundCombatScreen)XenonautsMain.Instance.ScreenManager.GetScreen(GameScreens.GroundCombat);
            save.gcParameters = screen.gcStartParameters.AsReference().AsOptional();
        }

        private static World Resolve(WeakReference<World> wr)
        {
            World w = null;
            try { if (wr != null) { wr.TryGetTarget(out w); } }
            catch { }
            return w;
        }
    }
}
