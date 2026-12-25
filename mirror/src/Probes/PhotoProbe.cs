#if X2COOP_PROBES
// Xenonauts 2 Co-op: Nash Doggers. Test builds only.
using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Common.Boards;
using Common.Boards.System;
using Common.Components;
using Common.RPG;
using Common.FSM.Events;
using Common.Mechanics.Factions;
using Common.UI.Elements;
using HarmonyLib;
using UnityEngine;
using X2Coop.Battle;
using X2Coop.Net;
using X2Coop.Session;
using X2Coop.Social;
using Xenonauts;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Abilities;
using Xenonauts.GroundCombat.Animation.Acts;
using Xenonauts.GroundCombat.Components;
using Xenonauts.GroundCombat.Components.Groups;
using Xenonauts.GroundCombat.Events;
using Xenonauts.GroundCombat.Systems;
using Xenonauts.GroundCombat.Utils;
using Xenonauts.GroundCombat.Boards.Natures;
using Xenonauts.Common;
using Xenonauts.Common.UI.Systems;
using Xenonauts.Strategy.Systems;
using Xenonauts.UI;

namespace X2Coop.Probes
{
    /// <summary>
    /// -x2coop.photo=1 on both PCs, for pictures of a real mission (with groundTripMs on the host and picEveryMs): both
    /// players' soldiers walk towards the aliens in sight and fight, each side by its own orders, and both cameras look
    /// at the same place. The game's hint boxes stay away. Time units and the aliens' hit points are topped up.
    ///   -x2coop.photoSecs=n    how long the fight goes on (default 60)
    ///   -x2coop.photoZooms=a,b one zoom level after the other, 10 s each by the clock of the PC, so both show the same
    ///   -x2coop.photoHold=n    nobody moves for the first n seconds
    ///   -x2coop.photoSave=1    the host saves the battle at the end, to open it again from the other side
    ///   -x2coop.photoTalk=1    chat lines and pings, on the map and in the battle
    /// </summary>
    internal static class PhotoProbe
    {
        internal static bool On { get { return DebugSettings.GetInt("photo", 0) != 0; } }

        private static World _quiet;
        private static float _next, _nextLook;
        private static IEnumerator<bool> _guest;

        internal static void Poll()
        {
            float now = Time.realtimeSinceStartup;
            if (!On || now < _next) { return; }
            _next = now + 0.25f;
            try
            {
                World map = ScreenGuard.StrategyWorld, battle = SocialBattle.Camera == null ? null : Battlefield;
                Quiet(battle ?? map);
                Talk(battle);
                if (!SocialLink.IsHost && battle == null) { ClickAway(map, now); }
                if (battle == null) { _guest = null; return; }
                if (now >= _nextLook) { _nextLook = now + 1f; Look(battle); }
                if (_guest == null)
                {
                    // On a mission GroundTripProbe calls HostScene. From a saved battle (no groundTripMs) nobody does.
                    if (SocialLink.IsHost && (DebugSettings.GetInt("groundTripMs", 0) > 0 || BattleWatch.GuestPending || SocialLink.Peer < 0)) { return; }
                    if (SocialLink.IsHost && !BattleOrders.PlayersTurn(battle)) { return; }
                    _guest = (SocialLink.IsHost ? HostScene(battle, BattleOrders.Player(battle)) : GuestScene()).GetEnumerator();
                }
                _guest.MoveNext();
            }
            catch (Exception ex) { _next = now + 5f; Log.Exception("photo", ex); }
        }

        private static World Battlefield { get { return BattleMirror.Watching ? SaveReceiver.MirrorWorld : BattleWatch.Live; } }

        private static float _windowFrom = -1f;

        /// <summary>The guest closes a window of the map after three seconds, as a player would.</summary>
        private static void ClickAway(World map, float now)
        {
            bool window = map != null && !GuestTour.Screens.Contains(map.GetSystem<StrategyUISystem>().StateMachine.State);
            if (!window) { _windowFrom = -1f; return; }
            if (_windowFrom < 0f) { _windowFrom = now; }
            if (now - _windowFrom < 3f) { return; }
            _windowFrom = now;
            map.QueueTrigger(StrategyUITriggers.Hide);
        }

        private static float _talkFrom = -1f;

        /// <summary>The host clicks on to the next line of a conversation, slowly enough to be in the picture. True while one is open.</summary>
        internal static bool ReadOn(World w)
        {
            float now = Time.realtimeSinceStartup;
            var talk = w.GetSystem<CharacterDialogueSystem>();
            if (talk == null || !talk.IsHandlingDialogue) { _talkFrom = -1f; return false; }
            if (_talkFrom < 0f) { _talkFrom = now; }
            if (now - _talkFrom < 4f) { return true; }
            _talkFrom = now;
            CharacterDialogueElement screen = talk.GetElements().OfType<CharacterDialogueElement>().FirstOrDefault(e => e.IsVisible);
            if (screen != null) { AccessTools.Method(typeof(CharacterDialogueElement), "NextCharacterDialogue").Invoke(screen, null); }
            Log.Info("photo: read on " + (screen != null));
            return true;
        }

        private static void Quiet(World w)
        {
            if (w == null || !w.Initialized || ReferenceEquals(w, _quiet)) { return; }
            var tips = w.GetSystem<Xenonauts.Common.Tutorials.TutorialNotificationSystem>();
            if (tips == null) { return; }
            tips.DisableTutorialNotifications(); // throws until the campaign is there; tried again later
            _quiet = w;
            Log.Info("photo: hint boxes off");
        }

        // ---- the camera ----

        private static Address _at;
        private static int _zoom = -1;

        private static List<Entity> Fighters(World w)
        {
            Entity me = BattleOrders.Player(w);
            var all = w.FindGroup<CombatantsGroup>().Where(e => e.HasAddress() && e.IsCombatantConsciousOnBoard()).ToList();
            var men = all.Where(e => Equals(e.Controller()?.Value, me)).ToList();
            if (men.Count == 0) { return men; }
            var seen = all.Where(e => Hostile(w, e) && SightSystem.IsCombatantVisibleFor(me, e)).ToList();
            men.AddRange(seen.OrderBy(e => men.Min(m => Far(m, e))).Take(3));
            return men;
        }

        private static float Far(Entity a, Entity b) { return Vector3.Distance(a.Address().value.position, b.Address().value.position); }

        private static void Look(World w)
        {
            List<Entity> all = Fighters(w);
            if (all.Count == 0) { return; }
            // The one in the middle of them, so the picture is of somebody and not of the grass between them.
            Entity middle = all.OrderBy(a => all.Sum(b => Mathf.Min(Far(a, b), 30f))).First();
            Address to = middle.Address().value;
            if (!_at.isValid || Mathf.Abs(_at.i - to.i) + Mathf.Abs(_at.j - to.j) > 3)
            {
                _at = to;
                GroundCombatCameraCutoffSystem.MoveCameraToCenterOn(w, to, 0.4f);
            }
            string[] zooms = (DebugSettings.Get("photoZooms") ?? "").Split(',').Where(z => z.Length > 0).ToArray();
            var cameras = w.GetSystem<GroundCombatCameraSystem>();
            int now = (int)Traverse.Create(cameras).Field("_currentZoomLevelIndex").GetValue();
            if (now != _zoom) { _zoom = now; Log.Info("photo: zoom level " + now + " of " + GroundCombatConstants.CAMERA_ZOOM_LEVELS.Count); }
            if (zooms.Length == 0) { return; }
            int want = int.Parse(zooms[(int)(DateTime.Now.TimeOfDay.TotalSeconds / 10) % zooms.Length]);
            if (want != now) { w.HandleEvent(new ChangeCameraZoomLevelCommand(want - now)); }
        }

        // ---- the fight ----

        private static void TopUp(World w, Func<Entity, bool> which)
        {
            Entity me = BattleOrders.Player(w);
            foreach (Entity e in w.FindGroup<CombatantsGroup>().Where(e => e.IsCombatantConsciousOnBoard()).ToList())
            {
                if (!Equals(e.Controller()?.Value, me)) { if (e.HitPoints().Value < e.HitPoints().Maximum * 0.5f) { e.AddHitPoints(0f, e.HitPoints().Maximum, e.HitPoints().Maximum); } }
                else if (which(e) && e.IsAnimationIdle() && e.TimeUnits().Value < 28f) { e.DeltaTimeUnits(100f); }
            }
        }

        /// <summary>The host's own soldiers. True as long as it goes on.</summary>
        internal static IEnumerable<bool> HostScene(World w, Entity me)
        {
            foreach (bool b in Wait(DebugSettings.GetInt("photoHold", 0))) { yield return b; }
            float from = Time.realtimeSinceStartup;
            int secs = DebugSettings.GetInt("photoSecs", 60), n = 0;
            var busy = new Dictionary<int, float>();
            while (Time.realtimeSinceStartup - from < secs)
            {
                TopUp(w, e => true);
                List<Entity> men = Men(w, me).Where(e => !BattleOrders.GuestCommands(e)).ToList();
                ActionSystem acts = w.GetSystem<ActionSystem>();
                if (men.Count == 0 || acts.IsBusy || !acts.IsEmpty) { yield return true; continue; }
                Entity e1 = men[n++ % men.Count];
                Address to;
                me.LinkToSelectedCombatant(e1);
                Entity foe = Foe(w, me, e1);
                if (Step(w, e1, foe, Shot(e1, foe) != null, out to)) { w.QueueEvent(new MoveToActParameters(e1, to).CreateActCommand(true)); }
                else if (foe != null) { Fire(w, e1, foe); }
                foreach (bool b in Wait(0.7f)) { yield return b; }
            }
            if (DebugSettings.GetInt("photoSave", 0) != 0)
            {
                foreach (bool b in Wait(4f)) { yield return b; } // the guest's last order
                var saver = w.GetSystem<Code.Screens.Common.Systems.SaveGameSystem>();
                saver.RequestAutoSave(GroundCombatConstants.SaveGameGroups.AUTO_TURN_START, false, true);
                Log.Info("photo: saved here");
                foreach (bool b in Wait(4f)) { yield return b; }
            }
            Log.Info("photo: the host's scene is over");
        }

        private static List<Entity> Men(World w, Entity me)
        {
            return w.FindGroup<CombatantsGroup>().Where(e => e.HasAddress() && e.IsCombatantConsciousOnBoard() && Equals(e.Controller()?.Value, me)).OrderBy(e => e.ID).ToList();
        }

        /// <summary>An enemy, not one of the people who live there.</summary>
        private static bool Hostile(World w, Entity e) { return e != null && e.Controller()?.Value != null && Equals(e.Controller().Value, w.GetPlayer(XenonautsConstants.Players.ALIEN)); }

        private static Entity Foe(World w, Entity me, Entity from)
        {
            var foes = w.FindGroup<CombatantsGroup>().Where(e => e.HasAddress() && e.IsCombatantConsciousOnBoard() && Hostile(w, e)).ToList();
            var seen = foes.Where(e => SightSystem.IsCombatantVisibleFor(me, e)).ToList();
            return (seen.Count > 0 ? seen : foes).OrderBy(e => Far(e, from)).FirstOrDefault();
        }

        private static readonly Dictionary<int, int> Steps = new Dictionary<int, int>();

        /// <summary>A tile some way towards the enemy, free and with nobody next to it. As near as a good shot needs, and photoSteps walks at most.</summary>
        private static bool Step(World w, Entity e, Entity foe, bool canHit, out Address to)
        {
            to = Address.EMPTY;
            int done;
            Steps.TryGetValue(e.ID, out done);
            Address a = e.Address().value;
            if (foe == null || done >= DebugSettings.GetInt("photoSteps", 3)) { return false; }
            Address f = foe.Address().value;
            Vector2 way = new Vector2(f.i - a.i, f.j - a.j);
            if (way.magnitude < (canHit ? 14f : 4f)) { return false; }
            Steps[e.ID] = done + 1;
            Board board = w.GetSystem<GCBoardSystem>().Board;
            var others = Men(w, BattleOrders.Player(w)).Where(x => !Equals(x, e)).Select(x => x.Address().value).ToList();
            var tries = new List<Address>();
            for (int i = -14; i <= 14; i += 2)
            {
                for (int j = -14; j <= 14; j += 2)
                {
                    var step = new Vector2(i, j);
                    if (step.magnitude < 5f || step.magnitude > 14f || Vector2.Angle(step, way) > 40f) { continue; }
                    if (!Address.ComputeValidity(a.floor, a.i + i, a.j + j, a.boardParam)) { continue; }
                    var t = new Address(a.floor, a.i + i, a.j + j, a.boardParam);
                    if (others.Any(o => Mathf.Abs(o.i - t.i) < 5 && Mathf.Abs(o.j - t.j) < 5) || board.IsAnySet(t, Pathing.BlockingIfNotCrushable)) { continue; }
                    tries.Add(t);
                }
            }
            foreach (Address t in tries.OrderByDescending(t => new Vector2(t.i - a.i, t.j - a.j).magnitude).Take(12))
            {
                var path = w.GetSystem<PathingSystem>().PathPosition(e, a, t, adjacentTo: false, ignoreObstaclesInShroud: true,
                    addrToTUCost: default(Artitas.Utils.Optional<Func<Address, float>>), limitToTimeUnits: false);
                if (!path.IsSet || path.Value == null || path.Value.Count <= 1 || path.Value.Cost > e.AvailableTU()) { continue; }
                to = t;
                return true;
            }
            return false;
        }

        private static void Fire(World w, Entity e, Entity foe)
        {
            BaseConflict best = Shot(e, foe);
            if (best != null) { new ReadyConflictCommand(best, false).Execute(); }
        }

        /// <summary>The most to see that can hit, or null.</summary>
        private static BaseConflict Shot(Entity e, Entity foe)
        {
            Entity gun = foe == null ? null : BattleOrders.Items(e).FirstOrDefault(i => BattleOrders.Ammo(e, i) > 0 && i.HasLoadedAmmo());
            if (gun == null) { return null; }
            BaseConflict best = null;
            foreach (string mode in BattleOrders.Modes(gun))
            {
                BaseConflict c = gun.Abilities().FindAbility(mode).CreateConflict(e, foe, gun, mode);
                if (c == null) { continue; }
                c.TargetAddress = foe.Address().value;
                if (!c.IsProperlySetup()) { continue; }
                c.Compute();
                if (c.TimeUnits > e.AvailableTU() || (c.IsArc && !c.IsLegalArc) || c.RoundedTrueChanceToHit <= 0f) { continue; }
                if (best == null || mode.Contains("Burst")) { best = c; } // more to see
            }
            return best;
        }

        /// <summary>The same for the guest's soldiers, by the orders his clicks become.</summary>
        private static IEnumerable<bool> GuestScene()
        {
            foreach (bool b in Wait(DebugSettings.GetInt("photoHold", 0))) { yield return b; }
            int n = 0;
            while (true)
            {
                BattleSquadMsg s = BattleRequests.Squad;
                World w = Battlefield;
                if (!BattleClicks.Commanding || s == null || !s.PlayersTurn || BattleRequests.Waiting || BattleClicks.Queued > 0 || w == null) { yield return true; continue; }
                BattleSoldier[] mine = s.Soldiers.Where(x => x.Yours && x.Able).ToArray();
                if (mine.Length == 0) { yield return true; continue; }
                BattleSoldier x1 = mine[n++ % mine.Length];
                Entity e = BattleClicks.Local(w, x1.Id), me = BattleOrders.Player(w);
                if (e == null || !e.HasAddress()) { yield return true; continue; }
                me.LinkToSelectedCombatant(e);
                foreach (bool b in Wait(0.5f)) { yield return b; }
                Address to;
                Entity foe = Foe(w, me, e);
                if (Step(w, e, foe, Shot(e, foe) != null, out to)) { BattleClicks.Give(new BattleOrder { Soldier = x1.Key, Action = BattleAction.Move, Floor = to.floor, I = to.i, J = to.j }); }
                else
                {
                    foreach (BattleTarget t in s.Targets.Where(t => Hostile(w, BattleClicks.Local(w, t.Id))).OrderBy(t => Mathf.Abs(t.I - x1.I) + Mathf.Abs(t.J - x1.J)))
                    {
                        BaseConflict shot = Shot(e, BattleClicks.Local(w, t.Id));
                        BattleItem gun = shot == null ? default(BattleItem) : x1.Items.FirstOrDefault(i => Equals(BattleClicks.Local(w, i.Id), shot.AbilitySource));
                        if (gun.Key == 0) { continue; }
                        BattleClicks.Give(new BattleOrder { Soldier = x1.Key, Action = BattleAction.Attack, Item = gun.Key, Mode = shot.AbilityKey, Target = t.Key });
                        break;
                    }
                }
                foreach (bool b in Wait(1f)) { yield return b; }
            }
        }

        private static IEnumerable<bool> Wait(float seconds)
        {
            float to = Time.realtimeSinceStartup + seconds;
            while (Time.realtimeSinceStartup < to) { yield return true; }
        }

        // ---- talk ----

        private static readonly string[] OnMap = { "UFO heading for Europe, you take it?", "On it. Launching two from my base", "Nice. I start the next research", "My lab is on it already" };
        private static readonly string[] InBattle = { "Contact! Right there", "I see it. My squad goes left", "Cover me, moving up", "Covered. Go go go" };
        private static readonly int[] Said = { 0, 0 };
        private static float _nextTalk;

        private static void Talk(World battle)
        {
            if (DebugSettings.GetInt("photoTalk", 0) == 0 || SocialLink.Peer < 0) { return; }
            float now = Time.realtimeSinceStartup;
            int where = battle == null ? 0 : 1;
            string[] lines = where == 0 ? OnMap : InBattle;
            World map = ScreenGuard.StrategyWorld;
            if (battle == null && (SocialMap.Camera == null || map == null || map.GetSystem<StrategyUISystem>().StateAccessor().ToString() != "GeoscapeMain")) { _nextTalk = now + 3f; return; }
            if (battle != null && !BattleOrders.PlayersTurn(battle)) { _nextTalk = now + 3f; return; }
            Entity ufo = battle != null ? null : UfoProbe.Ufos(map).LastOrDefault();
            if (battle == null && ufo == null && DebugSettings.GetInt("ufo", 0) > 0) { _nextTalk = now + 1f; return; } // first something to talk about
            // By the PC's clock, so that the answers come after the questions: the host in even slots, the guest in odd ones.
            int slot = (int)(DateTime.Now.TimeOfDay.TotalSeconds / 4);
            if (slot % 2 != (SocialLink.IsHost ? 0 : 1) || now < _nextTalk) { return; }
            _nextTalk = now + 4.5f;
            int line = Said[where]++ * 2 + (SocialLink.IsHost ? 0 : 1);
            if (line < lines.Length) { SocialLink.Say(lines[line]); }
            if (where == 1)
            {
                Entity me = BattleOrders.Player(battle);
                var foes = Men(battle, me).Select(e => Foe(battle, me, e)).Where(e => e != null).Distinct().ToList();
                Entity foe = SocialLink.IsHost ? foes.FirstOrDefault() : foes.LastOrDefault(); // not both the same one
                if (foe != null && (SocialLink.IsHost || foes.Count > 1)) { SocialLink.PlaceBattlePing(SocialBattle.Camera.WorldToScreenPoint(foe.Address().value.position)); }
                return;
            }
            Entity at = SocialLink.IsHost ? ufo : ufo == null ? null : UfoProbe.Bases(map).LastOrDefault();
            if (at != null && at.HasPosition()) { SocialLink.PlacePing(at.Position().value.x, at.Position().value.y); return; }
            var cities = ScreenGuard.StrategyWorld.FindAllEntitiesMatching(Matcher.All<global::Strategy.Components.Geoscape.CityStateMachineComponent>()).ToList();
            Entity city = cities.FirstOrDefault(e => e.HasName() && e.Name().value == (SocialLink.IsHost ? "Berlin" : "Cairo")) ?? cities.Skip(SocialLink.IsHost ? 3 : 9).FirstOrDefault();
            if (city != null) { SocialLink.PlacePing(city.Position().value.x, city.Position().value.y); }
        }
    }
}
#endif
