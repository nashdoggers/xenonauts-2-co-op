using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Artitas.Utils;
using Common.Mechanics.Factions;
using HarmonyLib;
using X2Coop.Net;
using X2Coop.Runtime;
using Xenonauts.AirCombat;
using Xenonauts.AirCombat.Core;
using Xenonauts.AirCombat.Mechanics;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Systems;
using Players = Xenonauts.XenonautsConstants.Players;

namespace X2Coop.AirWatch
{
    /// <summary>
    /// Air combat runs in a world of its own inside the living strategy world, so the guest's map
    /// just stops. This tells the guest why, and with -x2coop.airWatch=1 on the HOST also streams
    /// a picture of the fight. It only reads the host's game. Everything is tied to the session id,
    /// so nothing carries over to another session.
    /// </summary>
    internal static class AirCombatLink
    {
        // ---- host ----
        private const float Every = 0.1f, EndHold = 0.5f;
        private static readonly System.Reflection.FieldInfo DriverField = AccessTools.Field(typeof(AirCombatDriverSystem), "_acDriver");
        private static readonly System.Reflection.FieldInfo WorldField = AccessTools.Field(typeof(AirCombatController), "_acWorld");
        private static AirCombatStatusMsg _sent;   // null: this guest has been told nothing
        private static Guid _session;
        private static float _next, _quietSince;
        private static int _number, _errors;
        private static bool _failed;
        internal static AirCombatEnd LastEnd;

        internal static bool HostLive { get { return DebugSettings.GetInt("airWatch", 0) != 0; } }

        /// <summary>Host main thread, every frame. Ten looks a second.</summary>
        internal static void HostTick(Runner runner, float now)
        {
            int peer = Session.SessionHost.GuestPeerId;
            if (_failed || peer < 0 || now < _next || runner.SessionId == Guid.Empty) { return; }
            _next = now + Every;
            if (runner.SessionId != _session) { _session = runner.SessionId; _sent = null; }
            try
            {
                World battle;
                AirCombatStatusMsg s = Look(out battle);
                if (s.Phase == AirCombatPhase.None && _sent != null && _sent.Phase != AirCombatPhase.None)
                {
                    // The result dialog opens a few frames after the battle closes.
                    if (_quietSince == 0f) { _quietSince = now; }
                    if (now - _quietSince < EndHold) { return; }
                }
                _quietSince = 0f;
                if (Changed(s))
                {
                    s.SessionId = _session;
                    if (!Send(runner, peer, s)) { return; }
                    _sent = s;
                    Log.Info("air combat: told guest phase=" + s.Phase + " end=" + s.End + " aircraft=" + s.Units.Length + " live=" + s.Live);
                }
                if (s.Live && battle != null) { Send(runner, peer, Frame(battle)); }
            }
            catch (Exception ex)
            {
                // Never get in the way of the host's fight. A world closing under us can throw once;
                // if it keeps failing, take the guest's banner down and stay quiet.
                Log.Exception("air combat link", ex);
                if (++_errors < 5) { _next = now + 1f; return; }
                _failed = true;
                Log.Warn("air combat: link off for this session");
                if (_sent != null) { Send(runner, peer, new AirCombatStatusMsg { SessionId = _session }); }
            }
        }

        private static AirCombatStatusMsg Look(out World battle)
        {
            battle = null;
            var s = new AirCombatStatusMsg();
            World w = Session.ScreenGuard.StrategyWorld;
            AirCombatDriverSystem system = w != null ? w.GetSystem<AirCombatDriverSystem>() : null;
            if (system == null) { return s; }
            object driver = DriverField.GetValue(system);
            if (driver == null)
            {
                if (Session.MapClock.Shows(w, StrategyUIStates.AirMissionResult))
                {
                    s.Phase = AirCombatPhase.Result;
                    s.End = LastEnd;
                }
                return s;
            }
            LastEnd = AirCombatEnd.Unknown;
            var fight = driver as AirCombatController;
            if (fight == null) { s.Phase = AirCombatPhase.AutoResolve; return s; }
            s.Phase = AirCombatPhase.Deploying;
            World ac = (World)WorldField.GetValue(fight);
            ACLogicSystem logic = ac != null ? ac.GetSystem<ACLogicSystem>() : null;
            if (logic == null || logic.StateMachine == null) { return s; }
            ACStates state = logic.StateMachine.State;
            if (state >= ACStates.Combat) { s.Phase = AirCombatPhase.Fighting; }
            if (!HostLive || state < ACStates.Deploy) { return s; }
            s.Live = true;
            battle = ac;
            Entity aliens = ac.GetPlayer(Players.ALIEN);
            s.Units = Aircraft(ac).Select(a => new AirUnitInfo
            {
                Id = a.ID, Alien = a.HasOwner() && a.Owner().Value == aliens, HitPoints = Whole(a.HitPoints().Maximum), Name = Name(a),
            }).ToArray();
            return s;
        }

        private static IEnumerable<Entity> Aircraft(World ac)
        {
            return ac.FindGroup<AircraftGroup>().Where(a => a.HasTransformation() && a.HasHitPoints())
                .OrderBy(a => a.ID).Take(AirCombatStatusMsg.MaxUnits);
        }

        private static string Name(Entity a)
        {
            string n = a.HasName() ? a.Name().ToDisplayString() : null;
            return string.IsNullOrEmpty(n) ? "Aircraft" : n.Length > 30 ? n.Substring(0, 30) : n;
        }

        private static ushort Whole(float v) { return (ushort)Math.Max(0f, Math.Min(ushort.MaxValue, (float)Math.Ceiling(v))); }

        private static bool Changed(AirCombatStatusMsg s)
        {
            if (_sent == null) { return s.Phase != AirCombatPhase.None; }
            return s.Phase != _sent.Phase || s.End != _sent.End || s.Live != _sent.Live
                || !s.Units.Select(u => u.Id).SequenceEqual(_sent.Units.Select(u => u.Id));
        }

        private static AirCombatFrameMsg Frame(World ac)
        {
            Entity aliens = ac.GetPlayer(Players.ALIEN);
            return new AirCombatFrameMsg
            {
                SessionId = _session, Number = ++_number, Speed = (byte)Math.Max(0, Math.Min(255, ac.GetSystem<ACLogicSystem>().Speed)),
                Units = Aircraft(ac).Select(a => new AirUnitFrame
                {
                    Id = a.ID, X = AirCombatFrameMsg.Pack(a.Transformation().position.x), Z = AirCombatFrameMsg.Pack(a.Transformation().position.z),
                    Heading = (byte)((int)Math.Round(a.Transformation().rotation.eulerAngles.y * 256f / 360f) & 255),
                    HitPoints = Whole(a.HitPoints().Value),
                    State = a.HitPoints().Value <= 0f ? AirUnitState.Destroyed
                        : a.HasAirCombatRetreatableLifecycleState() && a.AirCombatRetreatableLifecycleState().value
                            == AirCombatRetreatableLifecycleStateComponent.States.Retreated ? AirUnitState.Retreated : AirUnitState.Flying,
                }).ToArray(),
                Shots = ac.FindGroup<AirCombatProjectileGroup>().Where(p => p.HasTransformation()).Take(AirCombatFrameMsg.MaxShots)
                    .Select(p => new AirShotFrame
                    {
                        X = AirCombatFrameMsg.Pack(p.Transformation().position.x), Z = AirCombatFrameMsg.Pack(p.Transformation().position.z),
                        Alien = p.HasOwner() && p.Owner().Value == aliens,
                    }).ToArray(),
            };
        }

        private static bool Send(Runner runner, int peer, NetMessage msg)
        {
            byte[] wire = MsgCodec.Encode(msg);
            return wire != null && runner.Transport != null
                && runner.Transport.Send(peer, MsgCodec.ChannelFor(msg.Type), wire, 0, wire.Length, MsgCodec.DeliveryFor(msg.Type));
        }

        // ---- guest ----
        private static AirCombatStatusMsg _status;
        private static AirPicture _picture;

        internal static void OnStatus(AirCombatStatusMsg msg, float now)
        {
            _status = msg;
            if (!msg.Live) { _picture = null; }
            else
            {
                if (_picture == null) { _picture = new AirPicture(); }
                _picture.SetRoster(msg.Units);
            }
            Log.Info("air combat: host phase=" + msg.Phase + " end=" + msg.End + " aircraft=" + msg.Units.Length + " live=" + msg.Live);
        }

        internal static void OnFrame(AirCombatFrameMsg msg, float now)
        {
            if (_picture != null && _status != null && _status.SessionId == msg.SessionId) { _picture.Add(msg, now); }
        }

        /// <summary>What to tell the guest's player, null when the host is not in air combat.</summary>
        internal static string GuestText(Runner runner)
        {
            return _status != null && runner != null && _status.SessionId == runner.SessionId ? _status.Text : null;
        }

        internal static AirPicture GuestPicture(Runner runner) { return GuestText(runner) != null ? _picture : null; }

        internal static void Reset()
        {
            _sent = null;
            _session = Guid.Empty;
            _failed = false;
            _errors = 0;
            _quietSince = 0f;
            LastEnd = AirCombatEnd.Unknown;
            _status = null;
            _picture = null;
        }
    }

    /// <summary>A mirror only watches: it must never open a battle of its own, whatever its copied missions say.</summary>
    [HarmonyPatch(typeof(AirCombatDriverSystem), nameof(AirCombatDriverSystem.StartAirCombat))]
    internal static class AirCombatStartPatch
    {
        private static bool Prefix(AirCombatDriverSystem __instance)
        {
            try
            {
                World mirror = Session.SaveReceiver.MirrorWorld; // null on the host
                if (mirror == null || !ReferenceEquals(__instance.World, mirror)) { return true; }
                Log.Warn("air combat: stopped the mirror from starting its own battle");
                return false;
            }
            catch (Exception ex) { Log.Exception("air combat start", ex); return true; }
        }
    }

    /// <summary>Notes how the host's air combat ended, before the game throws the result away.</summary>
    [HarmonyPatch(typeof(AirCombatDriverSystem), nameof(AirCombatDriverSystem.EndAirCombat))]
    internal static class AirCombatEndPatch
    {
        private static void Prefix(EndAirCombatCommand command)
        {
            try
            {
                var o = command != null && command.Result != null ? command.Result.Outcome as AirCombatOutcome : null;
                AirCombatLink.LastEnd = o == null ? AirCombatEnd.Unknown : (AirCombatEnd)((int)o.State + 1);
            }
            catch (Exception ex) { Log.Exception("air combat outcome", ex); }
        }
    }
}
