#if X2COOP_PROBES
// Chungus integration: Nash Doggers. Test builds only.
using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Common.FSM.Events;
using Common.Scripts;
using Common.Systems;
using HarmonyLib;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Orders;
using X2Coop.Research;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.UI.Components.Project;
using Xenonauts.Strategy.UI.Elements.Project.Engineering;
using Xenonauts.Strategy.UI.Elements.Project.Research;
using States = Xenonauts.Strategy.Systems.StrategyUIStates;
using Triggers = Xenonauts.Strategy.Systems.StrategyUITriggers;

namespace X2Coop.Probes
{
    /// <summary>
    /// Guest: -x2coop.projectClicks=ms opens the game's workshop and research screens and presses their own buttons.
    /// After every answer it writes what the screen's rows show next to what the guest's campaign holds.
    /// </summary>
    internal static class ProjectClickProbe
    {
        private static IEnumerator<float> _run;
        private static float _next = -1f;
        private static bool _done, _busy;
        private static World _world;

        internal static void Tick(float now)
        {
            int after = DebugSettings.GetInt("projectClicks", 0);
            if (after <= 0 || _done || _busy || !MirrorState.Active) { return; }
            if (_next < 0f) { _next = now + after / 1000f; }
            _world = Session.SaveReceiver.MirrorWorld;
            if (now < _next || _world == null) { return; }
            if (_run == null) { _run = Run(); }
            _busy = true;
            try { if (_run.MoveNext()) { _next = now + _run.Current; } else { _done = true; } }
            catch (Exception ex) { _done = true; Log.Exception("dev: project clicks", ex); }
            finally { _busy = false; }
        }

        private static IEnumerator<float> Run()
        {
            for (int i = 0; i < 40 && (EngineeringLink.GuestView == null || ResearchLink.GuestView == null); i++) { yield return 0.5f; }
            foreach (States s in new[] { States.EngineeringQueue, States.ResearchQueue })
            {
                bool research = s == States.ResearchQueue;
                _world.QueueTrigger(Triggers.MoveTo, (Common.UI.DataStructures.IUIParameters)null, s);
                yield return 2f;
                var screen = (MonoBehaviour)Resources.FindObjectsOfTypeAll(research ? typeof(ResearchQueueElement) : typeof(EngineeringQueueElement))
                    .FirstOrDefault(x => ((MonoBehaviour)x).isActiveAndEnabled);
                if (screen == null) { Log.Warn("dev: project clicks, " + s + " did not open"); continue; }
                Rows("open " + s, screen);
                // Some cannot be made now (an aircraft needs an empty hangar): the host says so, and the next one is tried.
                string before = Shape(screen);
                // The workshop opens on one tab of its list; the rows of the other tabs are there too, but hidden.
                Func<AvailableProjectRowController[]> list = () => screen.GetComponentsInChildren<AvailableProjectRowController>(true)
                    .Where(x => x.Target != null && x.Target.X != null && x.Target.Y != null).ToArray();
                AvailableProjectRowController[] rowsAll = list();
                var info = (ProjectInfoController)AccessTools.Field(screen.GetType(), "projectInfoController").GetValue(screen);
                Log.Info("dev: project clicks, " + rowsAll.Length + " projects, " + rowsAll.Count(x => x.isActiveAndEnabled) + " on show, info panel "
                    + (info == null ? "none" : info.isActiveAndEnabled ? "on" : "off"));
                // The game locks what the test unlocked again and again, so the list changes: what was tried least comes next.
                var tried = new Dictionary<int, int>();
                Func<Entity, int> times = e => { int n; return tried.TryGetValue(e.ID, out n) ? n : 0; };
                for (int round = 0; round < 14; round++)
                {
                    AvailableProjectRowController pick = list().Where(x => times(x.Target.Y) < 3).OrderBy(x => times(x.Target.Y)).FirstOrDefault();
                    if (pick == null) { yield return 0.5f; continue; }
                    tried[pick.Target.Y.ID] = times(pick.Target.Y) + 1;
                    Press(pick, "OnProjectSelect", new object[] { true });
                    yield return 0.5f;
                    if (info != null && info.isActiveAndEnabled) { Press(info, "OnProjectEnqueue"); }
                    else { Press(pick, "OnProjectEnqueue"); }
                    yield return 1f;
                    DialogSystem box = _world.GetSystem<DialogSystem>();
                    if (box.Active)
                    {
                        Log.Info("dev: project clicks, the game's question is open");
                        var open = (System.Collections.IList)AccessTools.Field(typeof(DialogSystem), "_controllerStack").GetValue(box);
                        ((IDialogBoxResolver)open[open.Count - 1]).Resolve(DialogSystem.ACCEPT);
                    }
                    for (int i = 0; i < 12 && Shape(screen) == before; i++) { yield return 0.2f; }
                    Rows("start", screen);
                    if (Shape(screen) != before || (research && GuestScreens.Text == "Research started.")) { break; }
                }
                if (research) { continue; }
                ProjectQueueRowController[] held = Shown(screen);
                if (held.Length > 0)
                {
                    float had = held[held.Length - 1].Target.Y.Quantity().Maximum;
                    for (int i = 0; i < 20; i++) { Press(Shown(screen).Last(), "OnDeltaQuantity", new object[] { 1 }); yield return 0.1f; }
                    yield return 3f;
                    float has = Shown(screen).Last().Target.Y.Quantity().Maximum;
                    Log.Info("dev: project clicks, plus held for 20 clicks: " + had + " -> " + has + (has == had + 20f ? " ok" : " WRONG"));
                    Rows("held", screen);
                }
                foreach (string name in new[] { "OnDeltaQuantity", "OnProjectTaskMoveUp", "OnProjectTaskMoveDown", "OnProjectDequeue" })
                {
                    ProjectQueueRowController[] rows = Shown(screen);
                    if (rows.Length == 0) { break; }
                    ProjectQueueRowController row = name == "OnProjectTaskMoveDown" ? rows[0] : rows[rows.Length - 1];
                    for (int i = 0; i < (name == "OnDeltaQuantity" ? 3 : 1); i++) { Press(row, name, name == "OnDeltaQuantity" ? new object[] { 1 } : null); }
                    yield return 3f;
                    Rows(name, screen);
                }
            }
            _world.QueueTrigger(Triggers.MoveTo, (Common.UI.DataStructures.IUIParameters)null, States.GeoscapeMain);
            Log.Info("dev: project clicks done");
        }

        private static ProjectQueueRowController[] Shown(MonoBehaviour screen)
        {
            return screen.GetComponentsInChildren<ProjectQueueRowController>().Where(x => x.Target != null && x.Target.X != null && x.Target.Y != null)
                .OrderBy(x => x.transform.GetSiblingIndex()).ToArray();
        }

        private static string Shape(MonoBehaviour screen) { return string.Join(" ", Shown(screen).Select(x => x.Target.Y.ID.ToString()).ToArray()); }

        private static void Press(MonoBehaviour on, string method, object[] args = null)
        {
            if (on == null) { Log.Warn("dev: project clicks, nothing to press for " + method); return; }
            System.Reflection.MethodInfo m = AccessTools.DeclaredMethod(on.GetType(), method);
            m.Invoke(on, args ?? new object[m.GetParameters().Length]);
            Log.Info("dev: pressed " + method + " -> " + (GuestScreens.Text ?? "-"));
        }

        private static void Rows(string what, MonoBehaviour screen)
        {
            ProjectQueueRowController[] rows = Shown(screen);
            Func<Entity, string> one = t => t.ID + "x" + (t.HasQuantity() ? t.Quantity().Maximum : 1f);
            string shown = string.Join(" ", rows.Select(x => one(x.Target.Y)).ToArray());
            string held = rows.Length == 0 ? "?" : string.Join(" ", rows[0].Target.X.ProjectQueue().Select(one).ToArray());
            Log.Info("dev: project clicks, after " + what + " rows=[" + shown + "] queue=[" + held + "] " + (rows.Length > 0 && shown == held ? "same" : "DIFFERENT")
                + " text=" + (GuestScreens.Text ?? "-"));
        }
    }
}
#endif
