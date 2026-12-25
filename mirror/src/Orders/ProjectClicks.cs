// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Reflection;
using Artitas;
using Common.Mechanics.Factions;
using Common.Scripts;
using Common.Systems;
using Common.Taxonomies;
using HarmonyLib;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Research;
using X2Coop.Session;
using Xenonauts;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.UI.Components.Project;
using Xenonauts.Strategy.UI.Elements.Project;
using Xenonauts.Strategy.UI.Elements.Project.Engineering;
using Xenonauts.Strategy.UI.Elements.Project.Research;
using MetaType = Xenonauts.Strategy.Components.ProjectMetaComponent.Type;

namespace X2Coop.Orders
{
    /// <summary>
    /// The guest uses the game's own research and engineering screens. A click there becomes the order the F6
    /// window already sends (ResearchLink, EngineeringLink); the game's handler never runs on the guest, and the
    /// screen follows when the host's change arrives. Cancelling and lowering give money back, so they stay
    /// with the host. The host and a player alone keep the game's handlers.
    /// </summary>
    internal static class ProjectClicks
    {
        private const string Off = "Only the host can change projects now. They can allow it in F6.";
        private const string Cancel = "Only the host can cancel a project or lower its number";
        private const string Wait = "Wait for the last order";
        private const string Asking = "Asking the host...";
        private const string NotNow = "The host's game is not ready. Try again.";
        private const string CannotStart = "That project cannot be started now.";
        private const float Gap = 0.5f;              // the host takes 2 orders a second; a held plus button clicks 10 times

        private static readonly ProjectWish Wish = new ProjectWish();
        private static bool _engineering, _research; // an order made by a click is under way
        private static ProjectClick _sent;
        private static float _now, _sentAt = -Gap;   // the frame's time, and when the last order went out
        private static bool _fresh;                  // the waiting click was made after the last answer: it does not count on it
        private static Guid _session;
        private static object _clicked;              // the game's screen a click came from
        private static object _screen, _state;       // the one to draw again after the answer
        private static float _redrawAt;
        private static MethodInfo _addButton;
        private static readonly MethodInfo ShowNumber = AccessTools.Method(typeof(ProjectQueueRowController), "SetQuantity");

        internal static void Apply(Harmony patcher)
        {
            Type row = typeof(ProjectQueueRowController);
            Patch(patcher, typeof(ResearchQueueElement), "EnqueueProject", nameof(EnqueuePrefix));
            Patch(patcher, typeof(EngineeringQueueElement), "EnqueueProject", nameof(EnqueuePrefix));
            Patch(patcher, typeof(ProjectInfoController), "OnProjectEnqueue", nameof(InfoPrefix));
            Patch(patcher, row, "OnDeltaQuantity", nameof(DeltaPrefix));
            Patch(patcher, row, "OnQuantityLeftEndEdit", nameof(TypedPrefix));
            Patch(patcher, row, "OnProjectDequeue", nameof(DequeuePrefix));
            Patch(patcher, row, "OnProjectTaskMoveUp", nameof(UpPrefix));
            Patch(patcher, row, "OnProjectTaskMoveDown", nameof(DownPrefix));
        }

        // Runs before GuestScreens' own prefix, which refuses the click when this one is missing.
        private static void Patch(Harmony patcher, Type type, string method, string prefix)
        {
            MethodInfo m = AccessTools.DeclaredMethod(type, method);
            if (m == null) { Log.Warn("projects: " + type.Name + "." + method + " not found, that button stays with the host"); return; }
            patcher.Patch(m, prefix: new HarmonyMethod(typeof(ProjectClicks), prefix));
        }

        // ------------------------------------------------------------------ the buttons
        // Nothing clicked or not a guest: true, so that GuestScreens or the game decides.

        private static bool Guest { get { return MirrorState.Mode != MirrorMode.Off && !Replication.StateApplier.InScope; } }

        private static bool EnqueuePrefix(object __instance, Entity __0, Entity __1)
        {
            return !Guest || __0 == null || __1 == null || Do(__instance, () => Enqueue(__0, __1));
        }

        private static bool InfoPrefix(ProjectInfoController __instance)
        {
            if (!Guest || __instance.Target == null || __instance.Target.X == null || __instance.Target.Y == null) { return true; }
            return Do(Owner(__instance.enqueueListener), () => Enqueue(__instance.Target.X, __instance.Target.Y));
        }

        private static bool DeltaPrefix(ProjectQueueRowController __instance, int __0)
        {
            return __0 == 0 || RowClick(__instance, () => Delta(__instance, __0));
        }

        private static bool TypedPrefix(ProjectQueueRowController __instance, string __0)
        {
            return RowClick(__instance, () =>
            {
                Entity task = __instance.Target.Y;
                Quantity shown = task.Quantity();
                int typed, left = Mathf.FloorToInt(Common.RangeExtensions.DeltaToMaximum(shown));
                // Leaving the field unchanged, or closing the screen, ends here too.
                bool other = int.TryParse(__0, out typed) && typed != left;
                // The number belongs to the host: the old one stays until the new one arrives.
                if (ShowNumber != null) { ShowNumber.Invoke(__instance, new object[] { task, shown }); }
                // Every tick of the host's clock draws this row again and with it the half typed number, so "25" can arrive as "51".
                if (other) { Refuse(typed < left ? Cancel : "Use the plus button to order more."); }
            });
        }

        private static bool DequeuePrefix(ProjectQueueRowController __instance)
        {
            return RowClick(__instance, () => Refuse(Cancel));
        }

        private static bool UpPrefix(ProjectQueueRowController __instance)
        {
            return RowClick(__instance, () => Click(ProjectClick.Up, HostId(__instance.Target.X), HostId(__instance.Target.Y), 1));
        }

        private static bool DownPrefix(ProjectQueueRowController __instance)
        {
            return RowClick(__instance, () => Click(ProjectClick.Down, HostId(__instance.Target.X), HostId(__instance.Target.Y), 1));
        }

        private static bool RowClick(ProjectQueueRowController row, Action act)
        {
            if (!Guest || row.Target == null || row.Target.X == null || row.Target.Y == null) { return true; }
            return Do(Owner(row.deltaQuantityListener), act);
        }

        /// <summary>Always false: the game's handler must not run on the guest, also when ours failed.</summary>
        private static bool Do(object screen, Action act)
        {
            try
            {
                _clicked = screen;
                act();
            }
            catch (Exception ex)
            {
                Log.Exception("projects click", ex);
                Refuse(NotNow);
            }
            return false;
        }

        // ------------------------------------------------------------------ from click to order

        private static void Delta(ProjectQueueRowController row, int by)
        {
            if (by < 0) { Refuse(Cancel); return; }
            Click(ProjectClick.More, HostId(row.Target.X), HostId(row.Target.Y), Mathf.Min(by, EngineeringLimits.More));
        }

        private static void Enqueue(Entity queue, Entity project)
        {
            if (queue.HasProjectType() && queue.ProjectType().Is(ProjectType.Research())) { Research(queue, project); return; }
            int q = HostId(queue), id = HostId(project);
            EngineeringViewMsg v = EngineeringLink.GuestView;
            EngineeringBase at = v == null ? null : ProjectRules.BaseOf(v, q);
            if (at == null || at.Staffed) { Click(ProjectClick.Add, q, id, 1); return; }
            if (!CanAsk(true)) { return; }
            // The game asks the same before it queues something where nobody works.
            Question(StrategyTranslation.DIALOG_CONFIRMATION_REQUIRED, string.Format(StrategyTranslation.DIALOG_NO_ENGINEERS, at.Name),
                () => Click(ProjectClick.AddUnstaffed, q, id, 1));
        }

        private static void Click(ProjectClick click, int queue, int id, int units)
        {
            EngineeringViewMsg v = EngineeringLink.GuestView;
            if (!CanAsk(v != null)) { return; }
            EngineeringBase at;
            EngineeringAction action;
            int target;
            string no = ProjectRules.Resolve(v, click, queue, id, out at, out action, out target);
            if (no != null && !EngineeringLink.Waiting) { Refuse(no); return; }
            bool early = !EngineeringLink.Waiting && _now - _sentAt < Gap;
            if (EngineeringLink.Waiting || Wish.Any || early)
            {
                if (!Wish.Any) { _fresh = early; }
                // Looked at again when the last order is through: it may have moved what was clicked.
                if (!Wish.Keep(click, queue, id, units)) { Refuse(Wait); return; }
                if (!_engineering && !early) { _sent = 0; } // the order under way came from the F6 window
            }
            else
            {
                if (!EngineeringLink.Order(action, at, target, units)) { Refuse(NotNow); return; }
                _sent = click;
                _sentAt = _now;
            }
            _engineering = true;
            Sent(v.SessionId);
        }

        private static void Sent(Guid session)
        {
            _session = session;
            _screen = _clicked;
            _state = State();
            GuestScreens.Tell(Asking);
        }

        private static void Research(Entity queue, Entity project)
        {
            ResearchViewMsg v = ResearchLink.GuestView;
            if (!CanAsk(v != null)) { return; }
            if (ResearchLink.Waiting) { Refuse(Wait); return; }
            int key = ProjectRules.ResearchKey(v, HostId(project));
            if (key == 0) { Refuse(CannotStart); return; }
            if (key == v.Active) { Refuse("That is being researched already."); return; }
            Entity now = null;
            foreach (Entity task in queue.ProjectQueue())
            {
                Entity p = task.Project().Value;
                if (v.Active != 0 && ProjectRules.ResearchKey(v, HostId(p)) == v.Active) { now = task; }
            }
            if (now != null && !now.Project().Value.ProjectMeta().Has(MetaType.Cancellable)) { Refuse(StrategyTranslation.PROJECT_NOT_CANCELLABLE); return; }
            // As in the game: nothing is asked when nothing is lost. When in doubt, ask.
            if (v.Active == 0 || (now != null && Common.RangeExtensions.AtMinimum(now.ProgressPoints()))) { Start(v.SessionId, key); return; }
            Guid epoch = v.Epoch;
            int active = v.Active;
            Question(StrategyTranslation.RESEARCH_CANCEL_TITLE, StrategyTranslation.RESEARCH_CANCEL_DESCRIPTION, () =>
            {
                ResearchViewMsg then = ResearchLink.GuestView;
                if (!CanAsk(then != null)) { return; }
                // The answer was about the project that was running then.
                if (then.Epoch != epoch || then.Active != active) { Refuse("The host's research has changed. Look again and retry."); return; }
                if (Array.IndexOf(then.Keys, key) < 0) { Refuse(CannotStart); return; }
                Start(then.SessionId, key);
            });
        }

        private static void Start(Guid session, int key)
        {
            ResearchLink.Order(key);
            if (!ResearchLink.Waiting) { Refuse(ResearchLink.GuestText ?? NotNow); return; }
            _research = true;
            Sent(session);
        }

        private static bool CanAsk(bool offered)
        {
            if (SessionClient.HostBusy) { Refuse(SessionClient.HostBusyText); return false; }
            if (SessionClient.Status != "in-session") { Refuse("No connection to the host right now."); return false; }
            if (MirrorState.Mode != MirrorMode.Active) { Refuse(NotNow); return false; }
            if (!offered) { Refuse(Off); return false; }
            return true;
        }

        internal static int HostId(Entity e)
        {
            Replication.EntityIdMap map = Replication.StateApplier.Map;
            return map == null || e == null || !e.IsAlive() ? -1 : map.HostIdLive(e.ID);
        }

        private static void Refuse(string why)
        {
            GuestScreens.Refusals++;
            Log.Info("projects: click refused, " + why);
            GuestScreens.Tell(why);
        }

        // ------------------------------------------------------------------ the answer

        /// <summary>Guest, every frame. An answer comes long after the click, so it is waited for here.</summary>
        internal static void Tick(Guid session, float now)
        {
#if X2COOP_PROBES
            Probes.ProjectClickProbe.Tick(now);
#endif
            _now = now;
            if (!_engineering && !_research && _redrawAt == 0f) { return; }
            try
            {
                if (session != _session) { Forget(); return; }
                if (_research && !ResearchLink.Waiting)
                {
                    _research = false;
                    _redrawAt = now + 0.5f;
                    GuestScreens.Tell(ResearchLink.GuestText ?? Off);
                }
                if (_engineering && !EngineeringLink.Waiting && (!Wish.Any || now - _sentAt >= Gap)) { Answered(now); }
                if (_redrawAt != 0f && now >= _redrawAt) { _redrawAt = 0f; Redraw(); }
            }
            catch (Exception ex)
            {
                Forget();
                Log.Exception("projects answer", ex);
            }
        }

        private static void Answered(float now)
        {
            _engineering = false;
            _redrawAt = now + 0.5f;
            bool done = EngineeringLink.GuestDone, more = Wish.Any, fresh = more && _fresh;
            Wish.Clear();
            _fresh = false;
            string text = EngineeringLink.GuestView == null ? Off
                : done && _sent == ProjectClick.Down ? "Moved down." : EngineeringLink.GuestText ?? NotNow;
            // A click made in the meantime counted on the first one, so it goes only when that one was carried out.
            if (!fresh) { GuestScreens.Tell(more && !done ? text + " Your next click was not sent." : text); }
            if (!more || (!done && !fresh)) { return; }
            object screen = _screen, state = _state;
            Click(Wish.Click, Wish.Queue, Wish.Id, Wish.Units);
            _screen = screen;
            _state = state;
        }

        private static void Forget()
        {
            _engineering = _research = _fresh = false;
            _redrawAt = 0f;
            _clicked = _screen = _state = null;
            Wish.Clear();
        }

        // ------------------------------------------------------------------ the game's screen

        private static object Owner(Delegate listener) { return listener == null ? null : listener.Target; }

        private static object State()
        {
            World w = SaveReceiver.MirrorWorld;
            StrategyUISystem ui = w == null ? null : w.GetSystem<StrategyUISystem>();
            return ui == null ? null : (object)GuestScreens.Current(ui);
        }

        /// <summary>
        /// The queue's rows follow the host's changes by themselves. The list and the info beside it do not:
        /// the game draws them again after its own click, so the same is done here after the answer.
        /// </summary>
        private static void Redraw()
        {
            var shown = _screen as MonoBehaviour;
            if (shown == null || !shown.isActiveAndEnabled || !Equals(_state, State())) { return; }
            var research = _screen as ResearchQueueElement;
            if (research != null)
            {
                research.availableProjectsController.Refresh(false, false);
                research.projectInfoController.Refresh();
                research.projectQueueController.Refresh();
            }
            var engineering = _screen as EngineeringQueueElement;
            if (engineering != null)
            {
                engineering.availableProjectsController.Refresh(false, false);
                engineering.projectInfoController.Refresh();
                engineering.projectQueueController.Refresh();
            }
        }

        /// <summary>The game's own yes/no box. It is only drawn: opening and closing it touches nothing in the campaign.</summary>
        private static void Question(string title, string text, Action yes)
        {
            World w = SaveReceiver.MirrorWorld;
            DialogSystem dialogs = w == null ? null : w.GetSystem<DialogSystem>();
            var buttons = new DialogBoxCallbacks();
            object screen = _clicked;
            if (dialogs == null
                || !Button(buttons, DialogSystem.ACCEPT, XenonautsTranslation.DIALOG_YES, () => { if (Guest) { Do(screen, yes); } })
                || !Button(buttons, DialogSystem.CANCEL, XenonautsTranslation.DIALOG_NO, null)) { Refuse("Use the F6 window for this one."); return; }
            dialogs.CreateSimpleDialog(new SimpleDialogBoxData { title = title, description = text, callbacks = buttons });
        }

        // By reflection only because of its last argument, a TextMeshPro type this project does not reference.
        private static bool Button(DialogBoxCallbacks buttons, Taxonomy id, string label, Action act)
        {
            if (_addButton == null)
            {
                foreach (MethodInfo m in typeof(DialogBoxCallbacks).GetMethods())
                {
                    ParameterInfo[] p = m.GetParameters();
                    if (m.Name == "Add" && p.Length == 6 && p[3].ParameterType == typeof(bool)) { _addButton = m; break; }
                }
                if (_addButton == null) { return false; }
            }
            Type alignment = _addButton.GetParameters()[5].ParameterType;
            _addButton.Invoke(buttons, new object[] { id, label, act, false, null, Enum.Parse(alignment, "Center") });
            return true;
        }
    }
}
