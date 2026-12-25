// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Reflection;
using Artitas;
using Common.Boards.System;
using Common.Components;
using HarmonyLib;
using FlyingWormConsole3.LiteNetLib;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using Xenonauts;
using Xenonauts.Common;
using Xenonauts.Common.Components;
using Common.Util;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Abilities;
using Xenonauts.GroundCombat.Abilities.Shoot;
using Xenonauts.GroundCombat.Components;
using Xenonauts.GroundCombat.Events;
using Xenonauts.GroundCombat.Scripts;
using Xenonauts.GroundCombat.Systems.Animation;
using Xenonauts.UI;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Runtime;
using X2Coop.Session;

namespace X2Coop.Battle
{
    /// <summary>
    /// What the deltas do not carry of a watched battle: walking, aiming, falling, tracers and shot sounds.
    /// The game plays these from inside a running action, and the guest runs none. The host sends a short
    /// list of them, the guest plays them on its own copy. Cosmetic only: nothing here writes to the world,
    /// a lost or failed cue costs one animation. x2coop.battleCues=0 on the host turns it off.
    /// </summary>
    public static class BattleCues
    {
        private const byte Active = 1, Sticky = 2, Immediate = 4, ForceOn = 8, Skip = 16;
        private const byte Silent = 1, Curved = 2;

        internal static int Sent, Played, Failed;

        public static void Apply(Harmony patcher)
        {
            Patch(patcher, AccessTools.Method(typeof(AnimatorSystem), "QueueAnimatorCommand"), nameof(AnimatePrefix), true);
            Patch(patcher, AccessTools.Method(typeof(MoveAnimationAct), "OnStarted"), nameof(WalkPostfix), false);
            Patch(patcher, AccessTools.Method(typeof(MoveAnimationAct), "CleanupAnimationResources"), nameof(StandPostfix), false);
            Patch(patcher, AccessTools.Constructor(typeof(ProjectileShotEvent), new[] { typeof(Projectile), typeof(int), typeof(int) }), nameof(ShotPostfix), false);
            Patch(patcher, AccessTools.Method(typeof(GroundCombatUIStateSystem), "HandleHiddenMovement"), nameof(HiddenPostfix), false);
        }

        private static void Patch(Harmony patcher, MethodBase m, string name, bool prefix)
        {
            try
            {
                if (m == null) { Log.Warn("battle-cues: method not found for " + name); return; }
                var h = new HarmonyMethod(AccessTools.Method(typeof(BattleCues), name));
                patcher.Patch(m, prefix ? h : null, prefix ? null : h);
                Log.Info("battle-cues: patch-applied " + m.DeclaringType.Name + "." + m.Name);
            }
            catch (Exception ex) { Log.Exception("battle-cues patch " + name, ex); }
        }

        // ---- host: collect -------------------------------------------------------------

        private static readonly List<BattleCue> _out = new List<BattleCue>();

        internal static bool Wanted(World w)
        {
            return w != null && SessionHost.HasGuest && BattleWatch.Open && ReferenceEquals(w, BattleWatch.Live)
                && DebugSettings.GetInt("battleCues", 1) != 0;
        }

        private static void Add(BattleCue c)
        {
            if (MirrorState.HostJoinFreeze)
            {
                // The guest is still loading. Keep only what lasts: how someone stands, not a shot long gone.
                if (c.Kind != BattleCueKind.Animate || (c.Flags & Sticky) == 0) { return; }
                _out.RemoveAll(o => o.Entity == c.Entity && o.Trigger == c.Trigger);
            }
            if (_out.Count < 2000) { _out.Add(c); }
        }

        private static bool AnimatePrefix(AnimatorSystem __instance, IAnimatorCommand command)
        {
            try
            {
                World w = __instance.World;
                if (BattleMirror.Watching && ReferenceEquals(w, SaveReceiver.MirrorWorld))
                {
                    return _playing || !_live; // the host's cues drive every figure from the first one on
                }
                var t = command as AnimatorTriggerCommand;
                if (t == null || t.Actor == null || !Wanted(w)) { return true; }
                Add(new BattleCue
                {
                    Kind = BattleCueKind.Animate, Entity = t.Actor.ID, Trigger = t.Trigger, Speed = Milli(t.AnimationSpeed),
                    Flags = (byte)((t.Active ? Active : 0) | (t.Sticky ? Sticky : 0) | (t.Immediate ? Immediate : 0)
                        | (t.ForceEnableAnimator ? ForceOn : 0) | (t.SkipAnimation ? Skip : 0)),
                });
            }
            catch (Exception ex) { Note("animate", ex); }
            return true;
        }

        private static void WalkPostfix(MoveAnimationAct __instance) { Walker(__instance, BattleCueKind.Walk); }

        private static void StandPostfix(MoveAnimationAct __instance) { Walker(__instance, BattleCueKind.Stand); }

        private static void Walker(MoveAnimationAct act, BattleCueKind kind)
        {
            try { if (Wanted(act.World)) { Add(new BattleCue { Kind = kind, Entity = act.Actor.ID }); } }
            catch (Exception ex) { Note("walk", ex); }
        }

        private static void ShotPostfix(Projectile projectile, int number)
        {
            try
            {
                var c = projectile != null ? projectile.Conflict as FirearmConflict : null;
                if (c == null || !Wanted(c.World)) { return; }
                var straight = projectile as StraightProjectile;
                float time = Math.Min(GroundCombatConstants.PROJECTILE_MAX_ANIMATION_TIME,
                    projectile.DistanceVector.magnitude * (straight != null ? straight.TimePerTile : 1f));
                Entity ammo = c.Ammo.GetOrDefault();
                bool one = number > 1 && c.Firearm.HasFireSounds() && c.Firearm.FireSounds().HasBurstShot(); // one sound for the whole burst
                Add(new BattleCue
                {
                    Kind = BattleCueKind.Shot, Entity = c.Firearm.ID, Other = c.Attacker.ID, Third = ammo != null ? ammo.ID : -1,
                    Flags = (byte)((one ? Silent : 0) | (straight == null ? Curved : 0)), Speed = Milli(time),
                    FromX = Milli(projectile.Start.x), FromY = Milli(projectile.Start.y), FromZ = Milli(projectile.Start.z),
                    ToX = Milli(projectile.End.x), ToY = Milli(projectile.End.y), ToZ = Milli(projectile.End.z),
                });
            }
            catch (Exception ex) { Note("shot", ex); }
        }

        private static void HiddenPostfix(GroundCombatUIStateSystem __instance, TrackingHiddenActionEvent e)
        {
            try
            {
                if (Wanted(__instance.World))
                {
                    Add(new BattleCue { Kind = BattleCueKind.Hidden, Flags = (byte)(e.Target == TrackingHiddenActionEvent.Type.Started ? 1 : 0) });
                }
            }
            catch (Exception ex) { Note("hidden", ex); }
        }

        /// <summary>Host, every frame.</summary>
        internal static void Flush(Runner r)
        {
            if (_out.Count == 0) { return; }
            if (!BattleWatch.Open || !SessionHost.HasGuest) { _out.Clear(); return; }
            if (MirrorState.HostJoinFreeze) { return; }
            for (int at = 0; at < _out.Count; at += BattleCuesMsg.MaxCues)
            {
                int n = Math.Min(BattleCuesMsg.MaxCues, _out.Count - at);
                byte[] data = MsgCodec.Encode(new BattleCuesMsg { SessionId = r.SessionId, Cues = _out.GetRange(at, n).ToArray() });
                if (data == null) { break; }
                r.Transport.Send(SessionHost.GuestPeerId, MsgCodec.ChannelFor(MsgType.BattleCues), data, 0, data.Length, DeliveryMethod.ReliableOrdered);
                Sent += n;
            }
            _out.Clear();
        }

        /// <summary>A copy of the battle is being cut: it holds everything up to now.</summary>
        internal static void NewCopy() { _out.Clear(); }

        // ---- guest: play ---------------------------------------------------------------

        private sealed class Walk
        {
            public Entity Who;
            public PlayableGraph Graph;
            public AnimationPlayableOutput Output;
            public readonly List<AnimationClipPlayable> Steps = new List<AnimationClipPlayable>();
            public int Step;
            public Vector3 Last;
            public float Moved;
        }

        private sealed class Tracer
        {
            public GameObject Body;
            public Vector3 From, To;
            public float Born, Time;
            public bool Fixed, Curved;
        }

        private static readonly Dictionary<int, Walk> _walks = new Dictionary<int, Walk>();
        private static readonly List<Tracer> _tracers = new List<Tracer>();
        private static World _shown;
        private static bool _live, _playing;
        private static string _screen;

        internal static int Walking { get { return _walks.Count; } }

        internal static void OnCues(BattleCuesMsg m)
        {
            if (!BattleMirror.Watching || Replication.StateApplier.Map == null) { return; }
            World w = SaveReceiver.MirrorWorld;
            Bind(w);
            _live = true;
            foreach (BattleCue c in m.Cues)
            {
                try { Play(w, c); Played++; }
                catch (Exception ex) { Note(c.Kind.ToString(), ex); }
            }
        }

        private static void Bind(World w)
        {
            if (ReferenceEquals(w, _shown)) { return; }
            Clear();
            _shown = w;
        }

        internal static void Clear()
        {
            foreach (Walk k in _walks.Values) { End(k); }
            _walks.Clear();
            foreach (Tracer t in _tracers) { if (t.Body != null) { UnityEngine.Object.Destroy(t.Body); } }
            _tracers.Clear();
            _shown = null;
            _live = false;
            _screen = null;
        }

        internal static Entity Find(World w, int id)
        {
            int gid;
            if (id < 0 || Replication.StateApplier.Map.Resolve(id, false, out gid) == Replication.EntityIdMap.Result.Missing || gid < 0) { return null; }
            Entity e = w.EntityManager.GetEntity(gid);
            return e != null && e.IsAlive() ? e : null;
        }

        internal static GameObject Body(Entity e)
        {
            return e != null && e.HasGameObject() ? e.GameObject().value : null;
        }

        private static void Play(World w, BattleCue c)
        {
            if (c.Kind == BattleCueKind.Hidden)
            {
                w.HandleEvent(c.Flags != 0 ? TrackingHiddenActionEvent.Started : TrackingHiddenActionEvent.Finished);
                return;
            }
            Entity e = Find(w, c.Entity);
            if (e == null) { return; }
            switch (c.Kind)
            {
                case BattleCueKind.Animate:
                    if (Body(e) == null) { return; }
                    _playing = true;
                    try
                    {
                        w.HandleEvent(new AnimatorTriggerCommand(e, c.Trigger, (c.Flags & Active) != 0, (c.Flags & Sticky) != 0, (c.Flags & Immediate) != 0,
                            default(Artitas.Utils.Optional<string>), (c.Flags & ForceOn) != 0, (c.Flags & Skip) != 0, c.Speed / 1000f));
                    }
                    finally { _playing = false; }
                    return;
                case BattleCueKind.Walk:
                    Stop(e.ID);
                    Start(e);
                    return;
                case BattleCueKind.Stand:
                    Stop(e.ID);
                    return;
                case BattleCueKind.Shot:
                    Shoot(w, e, Find(w, c.Other), Find(w, c.Third), c);
                    return;
            }
        }

        private static void Start(Entity e)
        {
            GameObject go = Body(e);
            var data = go != null ? go.GetComponent<AActorDataBehaviour>() : null;
            var animator = go != null ? go.GetComponent<Animator>() : null;
            CombatantAnimations set = data != null ? data.CurrentAnimationSet : null;
            if (set == null || animator == null) { return; }
            var clips = new List<AnimationClip>();
            float rate; // so that one step takes as long as on the host (MoveAnimationAct.CreatePath)
            if (set.IsUsingSimpleAnimationOverride())
            {
                OverrideClips s = set.simpleAnimationOverride.Value;
                clips.Add(s.looping);
                rate = 1f / Mathf.Max(0.05f, s.speed * set.speedMultiplier);
            }
            else
            {
                clips.Add(set.leftFootRun != null ? set.leftFootRun.target : null);
                clips.Add(set.rightFootRun != null ? set.rightFootRun.target : null);
                float speed = set.leftFootRun != null ? set.leftFootRun.speed : CombatantAnimations.DEFAULT_RUN_SPEED;
                rate = 1f / Mathf.Max(0.05f, speed * set.speedMultiplier * GroundCombatConstants.MOVEMENT_ANIMATION_SPEED_MODIFIER);
            }
            clips.RemoveAll(c => c == null);
            if (clips.Count == 0) { return; }
            var k = new Walk { Who = e, Graph = PlayableGraph.Create(), Last = go.transform.position, Moved = Time.time };
            k.Output = AnimationPlayableOutput.Create(k.Graph, "x2coop walk", animator);
            foreach (AnimationClip clip in clips)
            {
                AnimationClipPlayable p = AnimationClipPlayable.Create(k.Graph, clip);
                p.SetDuration(clip.length);
                p.SetSpeed(rate);
                k.Steps.Add(p);
            }
            k.Output.SetSourcePlayable(k.Steps[0]);
            k.Graph.Play();
            _walks[e.ID] = k;
        }

        private static void Stop(int id)
        {
            Walk k;
            if (!_walks.TryGetValue(id, out k)) { return; }
            _walks.Remove(id);
            End(k);
        }

        private static void End(Walk k)
        {
            try { if (k.Graph.IsValid()) { k.Graph.Destroy(); } }
            catch (Exception ex) { Note("walk end", ex); }
        }

        private static void Shoot(World w, Entity gun, Entity man, Entity ammo, BattleCue c)
        {
            Vector3 from = new Vector3(c.FromX, c.FromY, c.FromZ) / 1000f, to = new Vector3(c.ToX, c.ToY, c.ToZ) / 1000f;
            GameObject holder = Body(man);
            var data = holder != null ? FirearmAbility.GetConflictWeaponDataBehaviour(gun, holder) : default(Artitas.Utils.Optional<WeaponDataBehaviour>);
            if (data.IsSet)
            {
                from = data.Value.GetMuzzlePosition();
                if (ammo != null)
                {
                    AccessTools.Method(typeof(FirearmAbility), "CreateMuzzleFlash").Invoke(null, new object[] { gun, ammo, data.Value, to });
                }
            }
            if ((c.Flags & Silent) == 0 && gun.HasFireSounds())
            {
                var clip = gun.FireSounds().GetRandomSingleShot();
                if (clip.IsSet) { XenonautsMain.Instance.AudioManager.PlayOneShot(clip.Value, GroundCombatConstants.Audio.Materials.PROJECTILE, from); }
            }
            if (ammo == null || _tracers.Count > 60) { return; }
            var key = LookupKeys<ProjectileKey>.INSTANCE;
            var prefab = key.Directory.Value.GetExactWithFallbackWithSeparator(key.Construct(gun, ammo));
            if (prefab == null) { return; }
            GameObject go = UnityEngine.Object.Instantiate(prefab.Get(), DamageSystem.GameObjectsRoot.transform, true);
            var line = go.GetComponent<IProjectile>();
            go.transform.position = from;
            go.transform.LookAt(to);
            if (line != null) { line.Spawn(from, to); }
            go.SetActive(true);
            var animator = go.GetComponent<Animator>();
            if (line != null && animator != null) { animator.SetTrigger("start"); }
            _tracers.Add(new Tracer
            {
                Body = go, From = from, To = to, Born = Time.time, Time = Mathf.Clamp(c.Speed / 1000f, 0.02f, 5f),
                Fixed = line != null, Curved = (c.Flags & Curved) != 0,
            });
        }

        /// <summary>Guest, every frame.</summary>
        internal static void Tick()
        {
            if (_shown == null && !BattleMirror.Watching) { return; }
            try
            {
                World w = BattleMirror.Watching ? SaveReceiver.MirrorWorld : null;
                if (w == null) { Clear(); return; }
                Bind(w);
                Screen(w);
                List<int> done = null;
                foreach (var p in _walks)
                {
                    Walk k = p.Value;
                    GameObject go = k.Who.IsAlive() ? Body(k.Who) : null;
                    if (go != null && (go.transform.position - k.Last).sqrMagnitude > 0.0001f) { k.Last = go.transform.position; k.Moved = Time.time; }
                    if (go == null || !k.Graph.IsValid() || Time.time - k.Moved > 1.5f) { (done ?? (done = new List<int>())).Add(p.Key); continue; }
                    AnimationClipPlayable now = k.Steps[k.Step];
                    if (now.GetTime() < now.GetDuration()) { continue; }
                    double over = now.GetTime() - now.GetDuration();
                    k.Step = (k.Step + 1) % k.Steps.Count;
                    k.Steps[k.Step].SetTime(Math.Min(over, k.Steps[k.Step].GetDuration() * 0.5));
                    k.Output.SetSourcePlayable(k.Steps[k.Step]);
                }
                if (done != null) { foreach (int id in done) { Stop(id); } }
                for (int i = _tracers.Count - 1; i >= 0; i--)
                {
                    Tracer t = _tracers[i];
                    float f = (Time.time - t.Born) / t.Time;
                    if (t.Body == null || Time.time - t.Born > t.Time + 0.6f)
                    {
                        if (t.Body != null) { UnityEngine.Object.Destroy(t.Body); }
                        _tracers.RemoveAt(i);
                        continue;
                    }
                    if (t.Fixed) { continue; }
                    f = Mathf.Clamp01(f);
                    Vector3 at = Vector3.Lerp(t.From, t.To, f);
                    if (t.Curved) { at.y += (t.To - t.From).magnitude * 0.8f * f * (1f - f); }
                    t.Body.transform.position = at;
                }
            }
            catch (Exception ex) { Note("tick", ex); }
        }

        /// <summary>
        /// The game changes the panels between turns from inside its turn machine, which stands still on the guest.
        /// The phase and the turn owner do arrive, so ask for the same change.
        /// </summary>
        private static void Screen(World w)
        {
            var logic = w.GetSystem<GroundCombatLogicSystem>();
            if (logic.IsInPhase(GCPhases.DEPLOY_CONTROL)) { _screen = "deploy"; return; }
            Entity owner = w.FindTagged<TurnOwnerPlayerTag>();
            bool control = logic.IsInPhase(GCPhases.TURN_CONTROL) && owner != null;
            string want = control ? "turn " + owner.ID : "between";
            if (want == _screen) { return; }
            bool first = _screen == null;
            _screen = want;
            if (first) { return; } // the game's own load chose the right one
            var ui = w.GetSystem<GroundCombatUIStateSystem>();
            object trigger = control ? GroundCombatUITrigger.StartTurn : GroundCombatUITrigger.Reset;
            object[] args = control ? new object[] { new GCUIControlParameters(owner) } : new object[0];
            AccessTools.Method(typeof(GroundCombatUIStateSystem), "SafelyTrigger").Invoke(ui, new object[] { trigger, args });
            Log.Info("battle-cues: screen " + want + " -> " + ui.StateAccessor());
        }

        internal static int Milli(float v)
        {
            return float.IsNaN(v) || v > 2e6f || v < -2e6f ? 0 : (int)(v * 1000f);
        }

        private static void Note(string what, Exception ex)
        {
            if (Failed++ < 10) { Log.Warn("battle-cues: " + what + " failed: " + (ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex)); }
        }
    }
}
