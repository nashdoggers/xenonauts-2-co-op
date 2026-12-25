#if X2COOP_PROBES
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Artitas.Utils;
using Common;
using Common.Boards;
using Common.Boards.System;
using Common.Components;
using Common.DataStructures;
using Common.Content;
using Common.Content.Descriptors;
using Common.Mechanics.Factions;
using Common.Screens.DataStructures;
using Common.RPG;
using HarmonyLib;
using UnityEngine;
using X2Coop.Battle;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Session;
using Xenonauts;
using Xenonauts.Common;
using Xenonauts.Common.Systems;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Components;
using Xenonauts.GroundCombat.Abilities;
using Xenonauts.GroundCombat.Animation;
using Xenonauts.GroundCombat.Animation.Acts;
using Xenonauts.GroundCombat.Boards.Natures;
using Xenonauts.GroundCombat.Components.Groups;
using Xenonauts.GroundCombat.Events;
using Xenonauts.GroundCombat.Systems;
using Xenonauts.GroundCombat.Utils;
using Xenonauts.Strategy.Components.MainBase;
using Xenonauts.Strategy.Systems;
using Xenonauts.UI;

namespace X2Coop.Probes
{
    /// <summary>
    /// Probe builds only. Scripted host that puts a battle on screen fast, to test the battle mirror:
    ///   -x2coop.bwMs=ms         start this long after a guest is ready (0 = off)
    ///   -x2coop.bwParams=name   start parameters asset (default "default_rifles")
    ///   -x2coop.bwAlone=1       do not wait for a guest
    ///   -x2coop.bwTurnMs=ms     wait before each end of turn (default 20000)
    ///   -x2coop.bwTurns=n       player turns to end before the mission is aborted (default 1)
    ///   -x2coop.bwStay=1        do not abort
    ///   -x2coop.bwRush=1        do not hold the turn until the guest is in
    ///   -x2coop.bwRefuse=n      guest: refuse the first n battle copies
    ///   -x2coop.bwMute=1        guest: do not answer the first battle copy it accepts
    ///   -x2coop.bwUnits=0       do not log every change of every unit (both roles, "bwu:")
    /// Both roles accept the loading screen's Begin button.
    /// </summary>
    internal static class BattleWatchProbe
    {
        private static float _next, _readyAt, _turnAt, _seenAt;
        private static int _turns, _pump;
        private static IEnumerator<bool> _play;
        private static bool _started, _ended, _off, _dumped;
        private static string _seen = "";

        internal static void Poll(Runtime.Runner runner)
        {
            float now = Time.realtimeSinceStartup;
            int ms = DebugSettings.GetInt("bwMs", 0);
            if (now < _next || _off || runner.Transport == null) { return; }
            _next = now + 0.25f;
            bool host = runner.Transport.CurrentRole == NetTransport.Role.Host;
            bool trip = host && ms <= 0 && DebugSettings.GetInt("groundTripMs", 0) > 0;
            if (host ? ms <= 0 && !trip : DebugSettings.GetInt("bwGuest", 0) == 0) { return; }
            try
            {
                if (trip) { LogUnits(BattleWatch.Current, now); return; } // GroundTripProbe drives
                Note();
                Accept();
                Pump(BattleWatch.Current);
                LogUnits(BattleWatch.Current, now);
                if (host) { Host(now, ms); }
            }
            catch (Exception ex)
            {
                _off = true;
                Log.Exception("bw probe", ex);
            }
        }

        private static void Note()
        {
            var sm = XenonautsMain.Instance.ScreenManager;
            World w = BattleWatch.Current ?? ScreenGuard.StrategyWorld;
            string s = "screen=" + sm.CurrentScreen + " moving=" + sm.IsTransitioning + " phase=" + BattleWatch.Phase(w)
                + " ui=" + Ui(w);
            float now = Time.realtimeSinceStartup;
            if (s == _seen)
            {
                if (w != null && BattleWatch.IsBattle(w) && now - _seenAt > 12f && !_dumped) { _dumped = true; Stall(w); }
                return;
            }
            _seen = s;
            _seenAt = now;
            _dumped = false;
            Log.Info("bw: " + s);
        }

        private static string Ui(World w)
        {
            try { return BattleWatch.IsBattle(w) ? w.GetSystem<GroundCombatUIStateSystem>().StateAccessor().ToString() : "-"; }
            catch { return "?"; }
        }

        private static int _refused;
        private static bool _muted;

        internal static bool Refuse()
        {
            return SessionClient.HostBusy && _refused++ < DebugSettings.GetInt("bwRefuse", 0);
        }

        internal static bool Mute()
        {
            if (_muted || !BattleMirror.Watching || DebugSettings.GetInt("bwMute", 0) == 0) { return false; }
            Log.Info("bw: test, not answering this copy");
            return _muted = true;
        }

        /// <summary>The turn script for another driver: call it until it says true (done).</summary>
        internal static bool TurnScript(World w, Entity me)
        {
            if (_play == null) { Units(w); _play = Play(w, me).GetEnumerator(); }
            if (_play.MoveNext()) { return false; }
            _play = null;
            Log.Info("bw: turn script done");
            return true;
        }

        // The phase machine has not moved for 12 s: say what it waits for. If it waits for nothing
        // (its step ended without the flag that starts the next one), set the flag so the run goes on.
        private static void Stall(World w)
        {
            var logic = w.GetSystem<GroundCombatLogicSystem>();
            Type t = logic.GetType();
            while (t != null && !t.Name.StartsWith("PhasedFSMSystem")) { t = t.BaseType; }
            object promise = AccessTools.Field(t, "_stepPromise").GetValue(logic);
            object stepDone = AccessTools.Field(t, "_stepComplete").GetValue(logic);
            object phaseDone = AccessTools.Field(t, "_phaseComplete").GetValue(logic);
            string waits = "nothing";
            if (promise != null)
            {
                var p = Traverse.Create(promise);
                var left = p.Field("_promiseFactories").GetValue() as IEnumerable;
                var names = new List<string>();
                if (left != null) { foreach (Delegate d in left) { names.Add(d.Method.DeclaringType.FullName + "." + d.Method.Name); } }
                waits = p.Property("CurState").GetValue() + " handled=" + p.Field("_handled").GetValue() + "/" + p.Field("_total").GetValue()
                    + " handleNext=" + p.Field("_handleNext").GetValue() + " left=" + string.Join(",", names.ToArray());
            }
            Log.Info("bw: no phase change for 12 s phase=" + BattleWatch.Phase(w) + " waits=" + waits + " stepDone=" + stepDone
                + " phaseDone=" + phaseDone + " enabled=" + logic.Enabled + " busy=" + w.GetSystem<ActionSystem>().IsBusy);
            if (promise == null && !(bool)stepDone && !(bool)phaseDone && !MirrorState.Active)
            {
                Log.Info("bw: pushing the phase machine on");
                AccessTools.Field(t, "_stepComplete").SetValue(logic, true);
            }
            // Finished but not moving on: its per-frame handler is not being reached. Call it here,
            // which also shows the exception if it throws.
            else if (((bool)stepDone || (bool)phaseDone) && !MirrorState.Active) { _pump = 40; }
        }

        private static void Pump(World w)
        {
            if (_pump <= 0 || !BattleWatch.IsBattle(w)) { return; }
            _pump--;
            try { w.GetSystem<GroundCombatLogicSystem>().HandleDeltaTimeUpdate(null); }
            catch (Exception ex) { _pump = 0; Log.Exception("bw: phase handler", ex); }
        }

        private static void Host(float now, int ms)
        {
            var sm = XenonautsMain.Instance.ScreenManager;
            World w = BattleWatch.Current ?? ScreenGuard.StrategyWorld;
            if (!_started)
            {
                bool ready = ScreenGuard.IsOnStrategy && sm.CurrentScreen == GameScreens.Strategy && !sm.IsTransitioning
                    && (DebugSettings.GetInt("bwAlone", 0) != 0 || (SessionHost.GuestPeerId >= 0
                        && !MirrorState.HostJoinFreeze && Replication.DeltaSender.PosSent != 0));
                if (!ready) { _readyAt = 0f; return; }
                if (_readyAt == 0f) { _readyAt = now; }
                if (now - _readyAt < ms / 1000f) { return; }
                _started = true;
                Start(w);
                return;
            }
            if (sm.CurrentScreen != GameScreens.GroundCombat || !BattleWatch.IsBattle(w) || sm.IsTransitioning) { return; }
            var logic = w.GetSystem<GroundCombatLogicSystem>();
            var ui = w.GetSystem<GroundCombatUIStateSystem>();
            bool deploy = logic.IsInPhase(GCPhases.DEPLOY_CONTROL)
                && Traverse.Create(ui).Field("_deployPromise").GetValue() != null;
            Entity me = w.GetPlayer(XenonautsConstants.Players.XENONAUT);
            bool open = deploy || (logic.IsInPhase(GCPhases.TURN_CONTROL) && ui.CanEndTurn(w, me));
            // Hold the turn until the guest is in, so its first turn is watched whole.
            bool guestIn = !BattleWatch.GuestPending || DebugSettings.GetInt("bwRush", 0) != 0;
            if (_play != null)
            {
                if (_play.MoveNext()) { return; }
                _play = null;
                _turnAt = now;
                Log.Info("bw: turn script done");
                return;
            }
            if (!open || !guestIn) { if (!logic.IsInPhase(GCPhases.TURN_CONTROL)) { _turnAt = 0f; } return; }
            if (_turnAt == 0f)
            {
                _turnAt = now;
                Units(w);
                if (!deploy) { _play = Play(w, me).GetEnumerator(); }
                return;
            }
            if (now - _turnAt < (deploy ? 3f : DebugSettings.GetInt("bwTurnMs", 20000) / 1000f)) { return; }
            _turnAt = 0f;
            if (deploy) { Log.Info("bw: end deployment"); ui.PlayerPassDeployment(); return; }
            if (_turns >= DebugSettings.GetInt("bwTurns", 1))
            {
                if (_ended || DebugSettings.GetInt("bwStay", 0) != 0) { return; }
                _ended = true;
                Log.Info("bw: abort mission");
                w.QueueEvent(new Xenonauts.GroundCombat.Systems.Objectives.AbortMissionObjectiveCommand(me));
                return;
            }
            _turns++;
            Log.Info("bw: end turn n=" + _turns + " ok=" + ui.TryEndTurn(w, me));
        }

        private static void Start(World w)
        {
            string name = DebugSettings.Get("bwParams") ?? "default_rifles";
            AssetDescriptor d = AssetDescriptor.Construct<IScreenParameters>(name, GameScreens.GroundCombat);
            var cm = AssetReference.ContentManager;
            Log.Info("bw: start battle params=" + name + " exists=" + cm.Exists(d));
            cm.Load(d);
            var g = (GCParameters)cm.Get(d).Get<object>();
            // The game's own preparation for starting straight into a battle (as in BattleProbe, which got past the briefing).
            var p = (GCParameters)AccessTools.Method(typeof(XenonautsMain), "CustomizeGCParameters")
                .Invoke(XenonautsMain.Instance, new object[] { g.Clone() });
            Log.Info("bw: players=" + string.Join(", ", p.players.Select(x => x.name + ":" + x.type + "x" + x.actors.Count).ToArray()));
            XenonautsMain.Instance.ScreenManager.RequestMoveTo(GameScreens.GroundCombat, p, true);
        }

        private static void Units(World w)
        {
            var parts = new List<string>();
            foreach (Entity p in w.FindAllEntitiesMatching(Matcher.All<PlayersGroup>()))
            {
                IEnumerable all = p.Controlling();
                var units = all == null ? new List<Entity>() : all.Cast<Entity>().ToList();
                parts.Add(p.Name().value + ":" + units.Count(e => e.HasLifeStatus() && e.LifeStatus().IsConscious()) + "/" + units.Count);
            }
            Log.Info("bw: units " + string.Join(" ", parts.ToArray()) + " round=" + w.FindTagged<MissionTag>().Rounds().Value);
        }

        // ---- one player turn: walk, turn, crouch, shoot, one alien dead ----

        private static bool Busy(World w)
        {
            var act = w.GetSystem<ActionSystem>();
            return act.IsBusy || !act.IsEmpty;
        }

        private static IEnumerable<bool> Settle(World w, string what)
        {
            float from = Time.realtimeSinceStartup, calm = 0f;
            while (Time.realtimeSinceStartup - from < 20f)
            {
                yield return true;
                if (Busy(w)) { calm = 0f; continue; }
                if (calm == 0f) { calm = Time.realtimeSinceStartup; }
                if (Time.realtimeSinceStartup - calm > 0.6f) { break; }
            }
            Log.Info("bw: did " + what + " tookMs=" + (int)((Time.realtimeSinceStartup - from) * 1000f) + (Busy(w) ? " STILL BUSY" : string.Empty));
        }

        private static List<Entity> Men(Entity player)
        {
            IEnumerable all = player.Controlling();
            return all == null ? new List<Entity>() : all.Cast<Entity>()
                .Where(e => e.HasAddress() && e.HasLifeStatus() && e.LifeStatus().IsConscious()).ToList();
        }

        private static IEnumerable<bool> Play(World w, Entity me)
        {
            List<Entity> men = Men(me);
            int walked = 0;
            foreach (Entity e in men.Skip(_turns))
            {
                if (walked >= 3) { break; }
                if (!Walk(w, e)) { continue; }
                walked++;
                foreach (bool b in Settle(w, "walk " + e.ID)) { yield return b; }
            }
            Entity t = men[men.Count - 1];
            Address ta = t.Address().value;
            foreach (Address d in BattleOrders.Around)
            {
                var to = new Address(ta.floor, ta.i + d.i * 2, ta.j + d.j * 2, ta.boardParam);
                Address final;
                if (!to.isValid || !TurnAct.NeedsToTurnToFace(t, to) || !TurnAct.FindRotateTarget(t, w.GetSystem<GCBoardSystem>().Board, to, out final)) { continue; }
                w.HandleEvent(new TurnToActParameters(t, final).CreateActCommand(true));
                foreach (bool b in Settle(w, "turn " + t.ID)) { yield return b; }
                break;
            }
            Entity c = men[men.Count - 2];
            w.HandleEvent(new CrouchActParameters(c, !CrouchAct.IsCrouching(c)).CreateActCommand(true));
            foreach (bool b in Settle(w, "crouch " + c.ID)) { yield return b; }
            int shots = 0;
            foreach (Entity e in men)
            {
                if (shots >= 2) { break; }
                string what = Shoot(w, me, e);
                if (what == null) { continue; }
                shots++;
                foreach (bool b in Settle(w, "shot " + e.ID + " " + what)) { yield return b; }
            }
            if (shots == 0) { Log.Info("bw: nobody could shoot"); }
            Entity victim = Men(w.GetPlayer(XenonautsConstants.Players.ALIEN)).FirstOrDefault();
            if (victim != null)
            {
                victim.HitPointsToMinimum();
                foreach (bool b in Settle(w, "kill " + victim.ID)) { yield return b; }
            }
        }

        private static bool Walk(World w, Entity e)
        {
            Address a = e.Address().value;
            Board board = w.GetSystem<GCBoardSystem>().Board;
            foreach (int far in new[] { 6, 4, 2 })
            {
                foreach (Address d in BattleOrders.Around)
                {
                    var to = new Address(a.floor, a.i + d.i * far, a.j + d.j * far, a.boardParam);
                    if (!to.isValid || board.IsAnySet(to, Pathing.BlockingIfNotCrushable)) { continue; }
                    var path = w.GetSystem<PathingSystem>().PathPosition(e, a, to, adjacentTo: false, ignoreObstaclesInShroud: true,
                        addrToTUCost: default(Optional<Func<Address, float>>), limitToTimeUnits: false);
                    if (!path.IsSet || path.Value == null || path.Value.Count <= 1 || path.Value.Cost > e.AvailableTU() * 0.5f) { continue; }
                    Log.Info("bw: walk unit=" + e.ID + " from=" + a.ToShortString() + " to=" + to.ToShortString());
                    w.QueueEvent(new MoveToActParameters(e, to).CreateActCommand(true));
                    return true;
                }
            }
            return false;
        }

        /// <summary>At an enemy in sight, else at the ground ahead. Null = could not.</summary>
        private static string Shoot(World w, Entity me, Entity e)
        {
            Entity gun = BattleOrders.Items(e).FirstOrDefault(i => BattleOrders.Ammo(e, i) > 0 && i.HasLoadedAmmo());
            if (gun == null) { return null; }
            var targets = w.FindGroup<CombatantsGroup>().Where(x => !Equals(x.Controller()?.Value, me) && x.IsCombatantConsciousOnBoard()
                && SightSystem.IsCombatantVisibleFor(me, x)).ToList();
            Address a = e.Address().value;
            foreach (Address d in BattleOrders.Around)
            {
                var at = new Address(a.floor, a.i + d.i * 6, a.j + d.j * 6, a.boardParam);
                if (!at.isValid) { continue; }
                Entity floor = w.GetSystem<GCBoardSystem>().Board.GetEntitiesIn(at).FirstOrDefault(x => x.Layer()?.Has(Layer.Floor) ?? false);
                if (floor != null) { targets.Add(floor); }
            }
            foreach (Entity target in targets)
            {
                foreach (string mode in BattleOrders.Modes(gun))
                {
                    Ability ability = gun.Abilities().FindAbility(mode);
                    BaseConflict c = ability.CreateConflict(e, target, gun, mode);
                    if (c == null) { continue; }
                    c.TargetAddress = target.Address().value;
                    if (!c.IsProperlySetup()) { continue; }
                    c.Compute();
                    if (c.TimeUnits > e.AvailableTU() || (c.IsArc && !c.IsLegalArc)) { continue; }
                    bool unit = target.IsMemberOfCombatants();
                    if (unit && c.RoundedTrueChanceToHit <= 0f) { continue; }
                    if (new ReadyConflictCommand(c, !unit).Execute()) { return mode + (unit ? " at unit " + target.ID : " at ground " + target.ID); }
                }
            }
            return null;
        }

        // ---- every change of every unit, on both games: compare with bwcmp.js ----

        private static readonly Dictionary<int, string> _units = new Dictionary<int, string>();
        private static World _unitWorld;

        private static void LogUnits(World w, float now)
        {
            LogCues(now);
            if (w == null || !BattleWatch.IsBattle(w) || !w.Initialized || DebugSettings.GetInt("bwUnits", 1) == 0) { return; }
            if (!ReferenceEquals(w, _unitWorld)) { _unitWorld = w; _units.Clear(); }
            if (XenonautsMain.Instance.ScreenManager.CurrentScreen != GameScreens.GroundCombat || w.IsMutationDelayed()) { return; }
            if (MirrorState.Mode != MirrorMode.Off && !MirrorState.Active) { return; }
            foreach (Entity e in w.FindGroup<CombatantsGroup>().ToList())
            {
                string s;
                try { s = Unit(e); }
                catch (Exception ex) { s = "error " + ex.GetType().Name; }
                string was;
                if (_units.TryGetValue(e.ID, out was) && was == s) { continue; }
                _units[e.ID] = s;
                Log.Info("bwu: " + e.ID + " " + s);
            }
        }

        private static string Anim(GameObject go)
        {
            Animator a = go != null ? go.GetComponent<Animator>() : null;
            if (a == null || !a.isInitialized) { return " anim=none"; }
            return " anim=" + (a.GetBool(CombatantAnimatorParameters.IdleState) ? "idle" : "busy")
                + (a.GetBool(CombatantAnimatorReferenceHumanBasic.State.DEAD_STATE_HASH) ? "+dead" : "")
                + (a.GetBool(CombatantAnimatorParameters.Crouched) ? "+crouch" : "");
        }

        private static float _cuesAt;
        private static string _cues = "";

        private static void LogCues(float now)
        {
            if (now < _cuesAt) { return; }
            _cuesAt = now + 1f;
            string s = "sent=" + BattleCues.Sent + " played=" + BattleCues.Played + " failed=" + BattleCues.Failed + " walking=" + BattleCues.Walking
                + " refused=" + BattleMirror.Refused;
            if (s != _cues) { _cues = s; Log.Info("bw: cues " + s); }
        }

        private static string Unit(Entity e)
        {
            string at = e.HasAddress() ? e.Address().value.floor + "," + e.Address().value.i + "," + e.Address().value.j : "-";
            GameObject go = e.HasGameObject() ? e.GameObject().value : null;
            Vector3 p = go != null ? go.transform.position : Vector3.zero;
            return "at=" + at + " dir=" + BattleOrders.Facing(e) + " tu=" + (e.HasTimeUnits() ? (int)e.TimeUnits().Value : -1)
                + " hp=" + (e.HasHitPoints() ? (int)e.HitPoints().Value : -1) + " st=" + (e.HasLifeStatus() ? e.LifeStatus().value.ToString() : "-")
                + " cr=" + (CrouchAct.IsCrouching(e) ? 1 : 0) + " ammo=" + BattleOrders.Ammo(e, null)
                + " | pos=" + p.x.ToString("0.0") + "," + p.y.ToString("0.0") + "," + p.z.ToString("0.0")
                + " rot=" + (go != null ? (int)go.transform.eulerAngles.y : -1) + Anim(go)
                + " shown=" + (go != null && go.GetComponentsInChildren<Renderer>().Any(r => r.enabled) ? 1 : 0);
        }

        // The loading screen waits for a click when the battle has a briefing.
        private static void Accept()
        {
            var e = UnityEngine.Object.FindObjectOfType<Xenonauts.Screens.LoadingScreen.LoadingScreenBehavior>();
            if (e == null || Traverse.Create(e).Field("_promise").GetValue() == null
                || !(bool)AccessTools.Property(typeof(Common.UI.Unity.GHIButton), "interactable").GetValue(e.acceptButton, null)) { return; }
            Log.Info("bw: accept the loading screen");
            AccessTools.Method(e.GetType(), "OnAccept").Invoke(e, new object[] { null });
        }
    }
}
#endif
