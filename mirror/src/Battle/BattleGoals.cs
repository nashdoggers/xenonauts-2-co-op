// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Artitas;
using Common.UI.Toasts;
using HarmonyLib;
using UnityEngine;
using Xenonauts.Common.Systems;
using Xenonauts.GroundCombat.UI;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Runtime;
using X2Coop.Session;

namespace X2Coop.Battle
{
    /// <summary>
    /// The mission goals and the notices of a watched battle. The game words both while it runs turns, actions and
    /// deaths, which the guest's copy never does: its goals stood still from the moment it was loaded, and it never
    /// read that somebody panicked, bled or was seen. The host sends the words it shows, the guest draws them with
    /// the game's own panel and notice.
    /// </summary>
    public static class BattleGoals
    {
        private const int MaxNotes = 8;       // waiting at once; more would only push each other off the screen
        private const string GoalClasses = "Xenonauts.GroundCombat.Systems.Objectives.";

        /// <summary>
        /// Where the game raises notices only on the PC that runs the battle, besides the goals themselves. All others stay on the
        /// PC they are on: most answer a click ("not enough time units"), and a new wound or a stunned soldier is seen in the
        /// data, so the guest's game raises that one itself.
        /// </summary>
        internal static readonly string[] NoteClasses =
        {
            "Common.Boards.System.PanicAct",
            "Common.Boards.System.FleeAct",
            "Common.Boards.System.BerserkAct",
            "Xenonauts.GroundCombat.Abilities.MesmerizeAbility",
            "Xenonauts.GroundCombat.Abilities.MindControlAbility",
            "Xenonauts.GroundCombat.Abilities.MindControlAttackAbility",
            "Xenonauts.GroundCombat.BleedingSystem",
            "Xenonauts.GroundCombat.EvacuationSystem",
            "Xenonauts.GroundCombat.UI.GCKnownEnemyActorsFragment",
        };
        internal const string NewWound = "GenerateNewBleedingWoundMessage"; // of BleedingSystem: the one the guest has

        internal static int Failed;

        public static void Apply(Harmony patcher)
        {
            Patch(patcher, "goals", () => AccessTools.Method(typeof(GCObjectivesFragment), "UpdateObjectiveDescription"), nameof(DrawPrefix), nameof(DrawPostfix));
            Patch(patcher, "notices", () => typeof(ShowToastCommand).GetConstructors().Single(), null, nameof(NotePostfix));
        }

        private static void Patch(Harmony patcher, string what, Func<MethodBase> find, string before, string after)
        {
            try
            {
                MethodBase m = find();
                if (m == null) { Log.Warn("battle-goals: method not found, " + what + " are not shared"); return; }
                patcher.Patch(m, before == null ? null : new HarmonyMethod(AccessTools.Method(typeof(BattleGoals), before)), new HarmonyMethod(AccessTools.Method(typeof(BattleGoals), after)));
                Log.Info("battle-goals: patch-applied " + m.DeclaringType.Name + "." + m.Name);
            }
            catch (Exception ex) { Log.Exception("battle-goals patch " + what, ex); }
        }

        // ---- host ----------------------------------------------------------------------

        private static World _from;          // the battle _kept belongs to
        private static BattleLine[] _kept;   // what the host's panel shows
        private static BattleLine[] _told;   // what this copy of the guest was told last
        private static readonly List<BattleGoalsMsg> _notes = new List<BattleGoalsMsg>();

        /// <summary>Always, not only for a guest: the panel is often drawn before one is there, and then not again for a whole turn.</summary>
        private static void DrawPostfix(GCObjectivesFragment __instance, ObjectiveUIUpdateCommand __0)
        {
            try
            {
                if (MirrorState.Mode != MirrorMode.Off || __0 == null || __0.Statuses == null) { return; }
                World w = __instance.World;
                if (!BattleWatch.IsBattle(w)) { return; }
                _kept = __0.Statuses.Where(s => s != null).Take(BattleGoalsMsg.MaxLines).Select(s => new BattleLine { State = Picture(s.Result), Text = Words(s.Text) }).ToArray();
                _from = w;
            }
            catch (Exception ex) { Note("goals of the host", ex); }
        }

        private static byte Picture(Objective.Result r) { return r == Objective.Result.Ongoing ? (byte)0 : r == Objective.Result.Passed ? (byte)1 : (byte)2; }

        private static string Words(string text) { return ShowPopupMsg.Cut(BattleGoalsMsg.Plain(text), BattleGoalsMsg.MaxTextBytes); }

        private static void NotePostfix(ShowToastCommand __instance)
        {
            try
            {
                if (MirrorState.Mode != MirrorMode.Off || !SessionHost.HasGuest || !BattleWatch.Open || MirrorState.HostJoinFreeze) { return; }
                if (_notes.Count >= MaxNotes || BattleWatch.Live == null || !Shared(new StackTrace(1, false))) { return; }
                string text = Words(__instance.Message);
                if (text.Length == 0) { return; }
                _notes.Add(new BattleGoalsMsg
                {
                    Kind = BattleTextKind.Note, Tenths = (byte)Mathf.Clamp(Mathf.RoundToInt(__instance.Lifetime * 10f), 1, byte.MaxValue),
                    Lines = new[] { new BattleLine { Text = text } },
                });
            }
            catch (Exception ex) { Note("notice of the host", ex); }
        }

        /// <summary>Who wrote the notice decides: its words are in any language, and the command does not say.</summary>
        private static bool Shared(StackTrace stack)
        {
            for (int i = 0; i < stack.FrameCount && i < 8; i++)
            {
                MethodBase m = stack.GetFrame(i).GetMethod();
                Type t = m == null ? null : m.DeclaringType;
                if (t == null || t == typeof(ShowToastCommand) || t.FullName.StartsWith("MonoMod.", StringComparison.Ordinal)) { continue; } // our hook on the way here
                while (t.DeclaringType != null) { t = t.DeclaringType; }
                return Shares(t.FullName, m.Name);
            }
            return false;
        }

        internal static bool Shares(string type, string method)
        {
            return type != null && method != NewWound && (type.StartsWith(GoalClasses, StringComparison.Ordinal) || Array.IndexOf(NoteClasses, type) >= 0);
        }

        /// <summary>Every frame.</summary>
        internal static void Flush(Runner r)
        {
            try
            {
                if (_from != null && _from.Disposed) { _from = null; _kept = null; _told = null; }
                if (_for != null && _for.Disposed) { _for = null; _goals = null; } // runs on every PC, also after the session
                if (!BattleWatch.Open || !SessionHost.HasGuest) { _notes.Clear(); _told = null; return; }
                if (MirrorState.HostJoinFreeze) { return; }
                if (_kept != null && !Same(_kept, _told) && ReferenceEquals(_from, BattleWatch.Live))
                {
                    _told = _kept; // first: what cannot be sent now cannot be sent in the next frame either
                    if (Send(r, new BattleGoalsMsg { Kind = BattleTextKind.Goals, Lines = _kept })) { Log.Info("battle-goals: told the guest, lines=" + _kept.Length); }
                }
                if (_notes.Count == 0) { return; }
                foreach (BattleGoalsMsg m in _notes) { Send(r, m); }
                _notes.Clear();
            }
            catch (Exception ex) { _notes.Clear(); Note("send", ex); }
        }

        private static bool Send(Runner r, BattleGoalsMsg m)
        {
            m.SessionId = r.SessionId;
            byte[] data = MsgCodec.Encode(m);
            return data != null && r.Transport.Send(SessionHost.GuestPeerId, MsgCodec.ChannelFor(m.Type), data, 0, data.Length, MsgCodec.DeliveryFor(m.Type));
        }

        private static bool Same(BattleLine[] a, BattleLine[] b)
        {
            if (ReferenceEquals(a, b)) { return true; }
            if (a == null || b == null || a.Length != b.Length) { return false; }
            for (int i = 0; i < a.Length; i++) { if (a[i].State != b[i].State || a[i].Text != b[i].Text) { return false; } }
            return true;
        }

        /// <summary>A copy of the battle is being cut. It knows nothing of the panel, so the goals are told again.</summary>
        internal static void NewCopy()
        {
            _told = null;
            _notes.Clear();
        }

        // ---- guest ---------------------------------------------------------------------

        private static World _for;                  // the copy _goals belongs to. While it is set, only we draw the panel in it.
        private static BattleLine[] _goals;
        private static bool _drawn, _drawing;
        private static float _next;
#if X2COOP_PROBES
        internal static bool Shown { get { return _for != null && _drawn; } }
#endif
        private static readonly Queue<BattleGoalsMsg> _say = new Queue<BattleGoalsMsg>();

        internal static void OnGoals(BattleGoalsMsg m)
        {
            if (!BattleMirror.Watching) { return; }
            if (m.Kind == BattleTextKind.Note)
            {
                if (_say.Count < MaxNotes) { _say.Enqueue(m); }
                return;
            }
            _for = SaveReceiver.MirrorWorld;
            _goals = m.Lines;
            _drawn = false;
            _next = 0f;
        }

        /// <summary>
        /// The guest's own game redraws the goals now and then, for example when somebody picks up a data stick, but it counts only
        /// what happened since its copy was loaded. Once the host has told us its goals, that must not cover them.
        /// </summary>
        private static bool DrawPrefix(GCObjectivesFragment __instance)
        {
            try
            {
                if (_for == null || !ReferenceEquals(__instance.World, _for)) { return true; }
                if (_drawing) { _drawn = true; }
                return _drawing;
            }
            catch (Exception ex) { Note("goals of the guest", ex); return true; }
        }

        /// <summary>Guest, every frame. Not from the message itself: the screen cannot change while the world applies deltas.</summary>
        internal static void Tick()
        {
            if (_for == null && _say.Count == 0) { return; }
            try { Step(); }
            catch (Exception ex)
            {
                _say.Clear();
                Note("guest", ex);
            }
        }

        private static void Step()
        {
            World w = BattleMirror.Watching ? SaveReceiver.MirrorWorld : null;
            if (_for != null && w != null && !ReferenceEquals(w, _for)) { _for = null; _goals = null; }
            if (w == null || w.Disposed) { _say.Clear(); return; }
            if (w.IsMutationDelayed()) { return; }
            // The panel is there from the first turn on, so during deployment nobody takes this yet.
            if (_for != null && !_drawn && Time.realtimeSinceStartup >= _next)
            {
                _next = Time.realtimeSinceStartup + 0.5f;
                Draw(w);
            }
            while (_say.Count > 0)
            {
                BattleGoalsMsg m = _say.Dequeue();
                if (m.Lines[0].Text.Trim().Length > 0) { w.HandleEvent(new ShowToastCommand(m.Lines[0].Text, Mathf.Clamp(m.Tenths / 10f, 1f, 10f))); }
            }
        }

        private static void Draw(World w)
        {
            var all = new ObjectiveUIUpdateCommand();
            foreach (BattleLine l in _goals)
            {
                all.Statuses.Add(new ObjectiveUIUpdateCommand.ObjectiveStatus(l.State == 0 ? Objective.Result.Ongoing : l.State == 1 ? Objective.Result.Passed : Objective.Result.Failed, l.Text));
            }
            _drawing = true;
            try { w.HandleEvent(all); }
            catch { _drawn = true; throw; } // it would fail again every time
            finally { _drawing = false; }
            if (_drawn) { Log.Info("battle-goals: the host's goals are on the screen, lines=" + _goals.Length); }
        }

        private static void Note(string what, Exception ex)
        {
            if (Failed++ < 5) { Log.Exception("battle-goals " + what, ex); }
        }
    }
}
