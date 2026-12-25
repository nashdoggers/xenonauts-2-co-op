// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Reflection;
using Artitas;
using Common.Boards;
using Common.Cameras;
using Common.Content;
using Common.Content.DataStructures;
using Common.Content.Descriptors;
using Common.Util;
using HarmonyLib;
using FlyingWormConsole3.LiteNetLib;
using UniversalTweenEngine;
using UnityEngine;
using Xenonauts;
using Xenonauts.Common;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Abilities;
using Xenonauts.GroundCombat.Abilities.Shoot;
using Xenonauts.GroundCombat.Components.Groups;
using Xenonauts.GroundCombat.Events;
using Xenonauts.GroundCombat.Systems;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Runtime;
using X2Coop.Session;

namespace X2Coop.Battle
{
    /// <summary>
    /// Thrown things, explosions and the words above soldiers in a watched battle. Smoke, fire and a grenade that waits on the ground are part of
    /// the battle and come with the deltas. The flight, the flash, the bang and the shake are not: the game plays them
    /// from inside a running action, and the guest runs none. The host tells, the guest shows. Nothing here changes the
    /// battle. x2coop.battleCues=0 on the host turns it off together with BattleCues.
    /// </summary>
    public static class BattleBlasts
    {
        private const float Gravity = -9.8f, Speed = 1.5f; // ArcProjectile.CreateTween
        private const string AnySound = "explode^default";

        internal static int Sent, Shown, Failed;

        public static void Apply(Harmony patcher)
        {
            Patch(patcher, AccessTools.Method(typeof(GroundCombatAudioSystem), "ProduceShotSound"), nameof(ThrowPrefix));
            Patch(patcher, AccessTools.Method(typeof(DamageSystem), "ProduceVisualsOfExplosion"), nameof(BlastPrefix));
            Patch(patcher, AccessTools.Method(typeof(SpawnPrefabEffect), "Apply"), nameof(EffectPrefix));
            Patch(patcher, AccessTools.Method(typeof(EnvironmentEffectsSystem), "HandleEventOnEffect"), nameof(HarmPrefix));
            Patch(patcher, Ticker, nameof(TextPrefix));
        }

        private static void Patch(Harmony patcher, MethodBase m, string name)
        {
            try
            {
                if (m == null) { Log.Warn("battle-blasts: method not found for " + name); return; }
                patcher.Patch(m, new HarmonyMethod(AccessTools.Method(typeof(BattleBlasts), name)));
                Log.Info("battle-blasts: patch-applied " + m.DeclaringType.Name + "." + m.Name);
            }
            catch (Exception ex) { Log.Exception("battle-blasts patch " + name, ex); }
        }

        // ---- host: collect -------------------------------------------------------------

        private static readonly List<BattleBlast> _out = new List<BattleBlast>();

        private static void Add(BattleBlast b)
        {
            // A guest that is still loading gets a copy of the battle in which this is over.
            if (!MirrorState.HostJoinFreeze && _out.Count < 500) { _out.Add(b); }
        }

        /// <summary>The game tells its sound system at the moment a thing leaves the hand. Shots are BattleCues' part.</summary>
        private static void ThrowPrefix(ProjectileShotEvent __0)
        {
            try
            {
                Projectile p = __0 != null ? __0.Projectile : null;
                var c = p != null ? p.Conflict as ThrowingConflict : null;
                if (c == null || !BattleCues.Wanted(c.World)) { return; }
                BattleBlast b = At(BattleBlastKind.Throw, p.Start);
                b.Name = LookupKeys<ProjectileKey>.INSTANCE.Construct(c.AbilitySource);
                b.Size = c.AngleForArc.GetOr(0);
                b.ToX = BattleCues.Milli(p.End.x);
                b.ToY = BattleCues.Milli(p.End.y);
                b.ToZ = BattleCues.Milli(p.End.z);
                Add(b);
            }
            catch (Exception ex) { Note("throw", ex); }
        }

        /// <summary>Every explosion passes here: grenades, rockets, charges, mines, tanks of fuel, dying aliens.</summary>
        private static void BlastPrefix(DamageSystem __instance, ShockwaveStartReport __0)
        {
            try
            {
                if (__0 == null || !BattleCues.Wanted(__instance.World)) { return; }
                RaycastHit hit = __0.Cause.Hit;
                BattleBlast b = At(BattleBlastKind.Blast, hit.collider != null ? hit.point : __0.Cause.ImpactAddress.position);
                b.Size = (int)Mathf.Clamp(__0.Damage.explosionForce, 0f, 100000f);
                b.Prefab = PathOf(__0.Damage.explosionPrefab, ref b.Screen);
                b.Name = Sound(__0.Conflict);
                Add(b);
            }
            catch (Exception ex) { Note("blast", ex); }
        }

        // Every number and word that rises above a soldier goes through this one: damage, healing, stun, a miss.
        private static readonly MethodInfo Ticker = AccessTools.Method(typeof(EntityMessageTickerSystem), "ShowMessageTickerInStack");

        private static void TextPrefix(Entity __0, string __1)
        {
            try
            {
                if (__0 == null || string.IsNullOrEmpty(__1) || __1.Length > 80 || !BattleCues.Wanted(__0.World)) { return; }
                Add(new BattleBlast { Kind = BattleBlastKind.Text, Size = __0.ID, Name = __1, Prefab = string.Empty });
            }
            catch (Exception ex) { Note("text", ex); }
        }

        private static string Sound(BaseConflict c)
        {
            try { return c != null && c.AbilitySource != null ? LookupKeys<ExplosionSoundKey>.INSTANCE.Construct(c.AbilitySource) : AnySound; }
            catch { return AnySound; }
        }

        // The game keeps this interface to itself.
        private static readonly MethodInfo Places = AccessTools.PropertyGetter(AccessTools.TypeByName("Xenonauts.GroundCombat.Events.ITargetAddresses"), "TargetAddresses");

        private static void EffectPrefix(SpawnPrefabEffect __instance, Entity __1, IEvent __2)
        {
            try
            {
                if (__1 == null || !BattleCues.Wanted(__1.World)) { return; }
                byte screen = 0;
                string prefab = PathOf(__instance.Prefab, ref screen), sound = PathOf(__instance.audioClip, ref screen);
                List<Address> places = Places.DeclaringType.IsInstanceOfType(__2) ? (List<Address>)Places.Invoke(__2, null) : new List<Address> { __1.Address().value };
                for (int i = 0; i < places.Count && i < BattleBlastsMsg.MaxBlasts; i++)
                {
                    BattleBlast b = At(BattleBlastKind.Effect, places[i].position);
                    b.Screen = screen;
                    b.Prefab = prefab;
                    b.Name = i == 0 ? sound : string.Empty; // the game plays it once, at the first place
                    Add(b);
                }
            }
            catch (Exception ex) { Note("effect", ex); }
        }

        private static BattleBlast At(BattleBlastKind kind, Vector3 at)
        {
            return new BattleBlast
            {
                Kind = kind, Name = string.Empty, Prefab = string.Empty,
                FromX = BattleCues.Milli(at.x), FromY = BattleCues.Milli(at.y), FromZ = BattleCues.Milli(at.z),
            };
        }

        private static readonly FieldInfo AssetPathOf = AccessTools.Field(typeof(AssetDescriptor), "assetPath");

        // Only the path inside the game's content, never where the game is installed.
        private static string PathOf(object reference, ref byte screen)
        {
            var asset = (reference as IAssetReference)?.Descriptor as AssetDescriptor;
            var path = asset != null && AssetPathOf != null ? AssetPathOf.GetValue(asset) as AssetPath : null;
            if (path == null || !BattleBlastsMsg.SafePath(path.relativePath)) { return string.Empty; }
            screen = path.screen is GameScreens ? (byte)((int)(GameScreens)path.screen + 1) : (byte)0;
            return path.relativePath;
        }

        /// <summary>Host, every frame.</summary>
        internal static void Flush(Runner r)
        {
            if (_out.Count == 0) { return; }
            if (!BattleWatch.Open || !SessionHost.HasGuest || r == null) { _out.Clear(); return; }
            for (int at = 0; at < _out.Count; at += BattleBlastsMsg.MaxBlasts)
            {
                int n = Math.Min(BattleBlastsMsg.MaxBlasts, _out.Count - at);
                byte[] data = MsgCodec.Encode(new BattleBlastsMsg { SessionId = r.SessionId, Blasts = _out.GetRange(at, n).ToArray() });
                if (data == null) { break; }
                r.Transport.Send(SessionHost.GuestPeerId, MsgCodec.ChannelFor(MsgType.BattleBlasts), data, 0, data.Length, DeliveryMethod.ReliableOrdered);
                Sent += n;
            }
            _out.Clear();
        }

        /// <summary>A copy of the battle is being cut: it holds everything up to now.</summary>
        internal static void NewCopy() { _out.Clear(); }

        // ---- guest: show ---------------------------------------------------------------

        private sealed class Flight
        {
            public GameObject Body;
            public Arc Way;
            public float Born, Time;
        }

        private static readonly List<Flight> _flights = new List<Flight>();

        internal static void OnBlasts(BattleBlastsMsg m)
        {
            if (!BattleMirror.Watching) { return; }
            World w = SaveReceiver.MirrorWorld;
            string log = string.Empty;
            foreach (BattleBlast b in m.Blasts)
            {
                try
                {
                    bool seen = Show(w, b);
                    Shown++;
                    if (log.Length < 300) { log += " | " + b.Kind + " " + (b.Kind == BattleBlastKind.Throw || b.Kind == BattleBlastKind.Text ? b.Name : b.Prefab) + (seen ? "" : " (no picture)"); }
                }
                catch (Exception ex) { Note(b.Kind.ToString(), ex); }
            }
            Log.Info("battle-blasts: " + m.Blasts.Length + log);
        }

        private static bool Show(World w, BattleBlast b)
        {
            Vector3 from = new Vector3(b.FromX, b.FromY, b.FromZ) / 1000f;
            if (b.Kind == BattleBlastKind.Throw) { return Throw(b, from); }
            if (b.Kind == BattleBlastKind.Text)
            {
                Entity who = BattleCues.Find(w, b.Size);
                if (BattleCues.Body(who) == null) { return false; }
                Ticker.Invoke(w.GetSystem<EntityMessageTickerSystem>(), new object[] { who, b.Name }); // shows it only where this player can see
                return true;
            }
            GameObject prefab = Load<GameObject>(b.Prefab, b.Screen)?.Get();
            // The game puts a picture of the flat kind on a marker of its own in the battle. No explosion is one.
            bool seen = prefab != null && prefab.GetComponent<CanvasRenderer>() == null;
            if (seen) { UnityEngine.Object.Instantiate(prefab, from, Quaternion.identity).transform.SetParent(DamageSystem.GameObjectsRoot.transform); }
            if (b.Kind == BattleBlastKind.Effect)
            {
                AssetReference<AudioClip> own = Load<AudioClip>(b.Name, b.Screen);
                if (own != null) { XenonautsMain.Instance.AudioManager.PlayOneShot(own, GroundCombatConstants.Audio.Materials.DOOR, from); }
                return seen;
            }
            var sound = LookupKeys<ExplosionSoundKey>.INSTANCE.Directory.Value.GetExactWithFallbackWithSeparator(b.Name);
            if (sound != null) { XenonautsMain.Instance.AudioManager.PlayOneShot(sound, GroundCombatConstants.Audio.Materials.EXPLOSION, from); }
            Entity camera = b.Size > 0 ? w.FindTagged<ActiveCameraTag>() : null;
            if (camera != null)
            {
                w.HandleEvent(new ShakeCameraCommand(camera, GroundCombatConstants.CameraShake.EXPLOSION_INTENSITY_PER_FORCE * Math.Min(b.Size, 3000),
                    GroundCombatConstants.CameraShake.EXPLOSION_DURATION, TweenEquations.easeInBack));
            }
            return seen;
        }

        private static bool Throw(BattleBlast b, Vector3 from)
        {
            var prefab = LookupKeys<ProjectileKey>.INSTANCE.Directory.Value.GetExactWithFallbackWithSeparator(b.Name);
            if (prefab == null || _flights.Count > 60) { return false; }
            Arc way = Arc.Create(from, new Vector3(b.ToX, b.ToY, b.ToZ) / 1000f, b.Size, Gravity);
            float time = Mathf.Min(way.GetDuration(), GroundCombatConstants.PROJECTILE_MAX_ANIMATION_TIME) / Speed;
            GameObject go = UnityEngine.Object.Instantiate(prefab.Get(), DamageSystem.GameObjectsRoot.transform, true);
            go.transform.position = from;
            go.SetActive(true);
            _flights.Add(new Flight { Body = go, Way = way, Born = Time.time, Time = time > 0.05f ? time : 0.05f });
            return true;
        }

        private static AssetReference<T> Load<T>(string path, byte part) where T : class
        {
            if (!BattleBlastsMsg.SafePath(path)) { return null; }
            Enum screen = part > 0 && Enum.IsDefined(typeof(GameScreens), part - 1) ? (GameScreens)(part - 1) : (Enum)null;
            AssetReference<T> r = AssetReference.Asset<T>(path, screen, default(Source), null, Artitas.Utils.Optional.None);
            return r.Exists() ? r : null;
        }

        /// <summary>Guest, every frame, after the deltas of the frame.</summary>
        internal static void Tick()
        {
            World w = BattleMirror.Watching ? SaveReceiver.MirrorWorld : null;
            if (w == null) { Clear(); return; }
            try
            {
                Hide(w);
                for (int i = _flights.Count - 1; i >= 0; i--)
                {
                    Flight f = _flights[i];
                    float at = (Time.time - f.Born) / f.Time;
                    if (f.Body != null && at < 1f) { f.Body.transform.position = f.Way.Update(at); continue; }
                    if (f.Body != null) { UnityEngine.Object.Destroy(f.Body); }
                    _flights.RemoveAt(i);
                }
            }
            catch (Exception ex) { Note("tick", ex); }
        }

        /// <summary>
        /// The deltas bring the thing in flight too, a dozen times a second and from the moment the arm goes up. The host
        /// keeps it out of sight until it leaves the hand; here the cues draw every flight, so it does not show. A planted
        /// charge is the same kind of thing, and must show: it is the one that lies still.
        /// </summary>
        private static void Hide(World w)
        {
            foreach (Entity e in w.FindGroup<ProjectilesGroup>())
            {
                GameObject go = e.IsAlive() ? BattleCues.Body(e) : null;
                if (go == null) { continue; }
                Vector3 at = go.transform.position;
                Thing t;
                if (!_things.TryGetValue(e.ID, out t) || t.Body != go) { _things[e.ID] = t = new Thing { Body = go, At = at, Since = Time.time }; }
                if ((at - t.At).sqrMagnitude > 0.0001f) { t.At = at; t.Since = Time.time; }
                if (Time.time - t.Since < LiesAfter)
                {
                    if (go.activeSelf) { go.SetActive(false); t.Hidden = true; }
                }
                else if (t.Hidden) { go.SetActive(true); t.Hidden = false; }
            }
        }

        private const float LiesAfter = 3f; // longer than an arm goes up before a throw

        private sealed class Thing
        {
            public GameObject Body;
            public Vector3 At;
            public float Since;
            public bool Hidden;
        }

        private static readonly Dictionary<int, Thing> _things = new Dictionary<int, Thing>();

        private static void Clear()
        {
            foreach (Flight f in _flights) { if (f.Body != null) { UnityEngine.Object.Destroy(f.Body); } }
            _flights.Clear();
            _things.Clear();
        }

        /// <summary>
        /// Smoke, fire, gas and mines work on whoever they touch, and drawing them asks for that too. On the guest they
        /// only show: what they do is the host's, and comes with the deltas.
        /// </summary>
        private static bool HarmPrefix(Entity __0)
        {
            try { return !BattleMirror.Watching || __0 == null || !ReferenceEquals(__0.World, SaveReceiver.MirrorWorld); }
            catch (Exception ex) { Note("harm", ex); return true; }
        }

        private static void Note(string what, Exception ex)
        {
            if (Failed++ < 10) { Log.Warn("battle-blasts: " + what + " failed: " + (ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex)); }
        }
    }
}
