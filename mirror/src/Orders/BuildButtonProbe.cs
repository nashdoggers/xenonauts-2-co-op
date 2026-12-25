// Chungus integration: Nash Doggers. Not part of the upstream mod.
#if X2COOP_PROBES
using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Common.Content;
using Common.Content.DataStructures;
using Common.FSM.Events;
using HarmonyLib;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Net;
using Xenonauts;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.UI;
using Xenonauts.Strategy.UI.Elements.Project;
using Xenonauts.Strategy.UI.Elements.Project.Research;
using Recruits = Strategy.UI.Elements.Soldiers.SoldiersRecruitElement;

namespace X2Coop.Orders
{
    /// <summary>
    /// Test only. -x2coop.buildButtons=1 on the guest: it opens the game's own screens and presses their buttons.
    /// One building from the base's list, a scientist, two soldiers at once, then the same with the host's leave gone
    /// (-x2coop.buildButtonsHost=1 on the host takes it back after the third order). Before all that it renames a soldier.
    /// -x2coop.allowAllPress=<ms> on the host, with allowAll=0: "Allow everything" is pressed that long after a guest is there.
    /// </summary>
    internal static partial class BuildLink
    {
        private static IEnumerator<float> _press;
        private static float _pressAt, _leaveAt;
        private static bool _pressDone, _allPressed;
        private static float _allAt;

        private static void Buttons(float now)
        {
            int press = DebugSettings.GetInt("allowAllPress", 0);
            if (press > 0 && !_allPressed && MirrorState.Mode == MirrorMode.Off && Session.HostMapReady.Ready && Session.SessionHost.GuestPeerId >= 0)
            {
                if (_allAt == 0f) { _allAt = now + press / 1000f; Log.Info("build-buttons: allowed before the button: " + HostAllowed); }
                if (now > _allAt) { _allPressed = true; UI.Permissions.AllowAll(); }
            }
            if (DebugSettings.GetInt("buildButtonsHost", 0) == 1 && MirrorState.Mode == MirrorMode.Off && _applied >= 3 && HostAllowed)
            {
                if (_leaveAt == 0f) { _leaveAt = now + 6f; }
                if (now > _leaveAt) { HostAllowed = false; Log.Info("build-buttons: the host takes the leave back"); }
            }
            if (_pressDone || now < _pressAt || DebugSettings.GetInt("buildButtons", 0) == 0) { return; }
            if (_press == null && (MirrorState.Mode != MirrorMode.Active || GuestView == null || GuestView.Bases.Length == 0 || GuestView.Types.Length == 0)) { return; }
            if (_press == null) { _press = PressAll(); _pressAt = now + 3f; return; }
            try { if (_press.MoveNext()) { _pressAt = now + _press.Current; } else { _pressDone = true; } }
            catch (Exception ex) { _pressDone = true; Log.Exception("build-buttons stopped", ex); }
        }

        /// <summary>The other button test uses the same screens and waits for this one.</summary>
        internal static bool ButtonsDone { get { return _pressDone || DebugSettings.GetInt("buildButtons", 0) == 0; } }

        private static World Theirs { get { return Session.SaveReceiver.MirrorWorld; } }
        private static StrategyUIStates On { get { return GuestScreens.Current(Theirs.GetSystem<StrategyUISystem>()); } }
        private static T Shown<T>() where T : MonoBehaviour { return Resources.FindObjectsOfTypeAll<T>().First(x => x.gameObject.scene.IsValid()); }
        private static object Call(object on, Type from, string method, params object[] with)
        {
            var m = AccessTools.DeclaredMethod(from, method);
            Array.Resize(ref with, m.GetParameters().Length); // what a click would bring along is null here
            return m.Invoke(on, with);
        }
        private static int Built(Entity site) { return site.HasBuildings() ? site.Buildings().Values.Count(b => b.HasBuildingStateMachine()) : 0; }

        private static void Verdict(string what, bool ok, string more)
        {
            Log.Info("build-buttons: " + (ok ? "ok    " : "WRONG ") + what + " (" + more + ") screen " + On + ", told: " + (GuestScreens.Text ?? "-"));
        }

        private static void Open(StrategyUIStates screen, Common.UI.DataStructures.IUIParameters with)
        {
            GuestScreens.NoteInput();
            Theirs.QueueTrigger(StrategyUITriggers.MoveTo, with, screen);
        }

        private static IEnumerator<float> PressAll()
        {
            // ---- a new name, in the soldier screen's own box ----
            const string Name = "Sergeant Test";
            Open(StrategyUIStates.Armory, null);
            yield return 3f;
            SoldierInfoPanelController card = Resources.FindObjectsOfTypeAll<SoldierInfoPanelController>()
                .FirstOrDefault(c => c.isActiveAndEnabled && c.Target != null && c.Target.X != null && c.Target.X.IsAlive());
            Entity man = card == null ? null : card.Target.X;
            string old = man == null ? "nobody" : man.Name().value;
            if (man != null)
            {
                GuestScreens.NoteInput();
                Call(card, typeof(SoldierInfoPanelController), "<OnCreate>b__38_15", Name);
                float until = Time.realtimeSinceStartup + 12f;
                while (Time.realtimeSinceStartup < until && man.IsAlive() && man.Name().value != Name) { yield return 0.2f; }
            }
            Verdict("a soldier gets a new name", man != null && old != Name && man.IsAlive() && man.Name().value == Name, "had a name: " + (old.Length > 0));

            Entity site = Theirs.GetSystem<GeoBaseSystem>().GetSelectedGeoBase();
            for (int round = 0; round < 2; round++)
            {
                bool allowed = round == 0;
                string when = allowed ? "" : ", leave gone";

                // ---- a building: the base screen, its list, a place ----
                Open(StrategyUIStates.MainBase, null);
                yield return 2.5f;
                int before = Built(site);
                bool clicked = false, opened = false;
                foreach (AssetReference<Template> r in StrategyConstants.BUILDINGS)
                {
                    if (TypeKey(r.Get()) == 0 && allowed) { continue; }
                    GuestScreens.NoteInput();
                    Shown<MainBaseElement>().SetSelectedTemplate(r.Get(), false);
                    yield return 1.2f;
                    if (On != StrategyUIStates.ConstructBuilding) { if (!allowed) { break; } continue; }
                    opened = true;
                    var placing = Shown<ConstructBuildingElement>();
                    Entity e = placing.TargetBuilding;
                    var grid = site.BuildingGrid().value;
                    var rules = Theirs.GetSystem<BuildingsManagementSystem>();
                    for (int i = 0; i < grid.Width * grid.Depth && !clicked; i++)
                    {
                        Quaternion q = Place(e, i % grid.Width, i / grid.Width, false);
                        if (!rules.CanConstructBuildingFast(site, e, e.Position().value, q, false, false)) { continue; }
                        GuestScreens.NoteInput();
                        Call(placing, typeof(ConstructBuildingElement), "OnLeftClickSlot", site, e, new Vector3(i % grid.Width, i / grid.Width), new OrientationComponent { value = OrientationComponent.Orientation.Horizontal });
                        clicked = true;
                    }
                    if (clicked) { break; }
                }
                if (allowed)
                {
                    float until = Time.realtimeSinceStartup + 12f;
                    while (Time.realtimeSinceStartup < until && (Built(site) == before || On == StrategyUIStates.ConstructBuilding)) { yield return 0.2f; }
                    Verdict("a building is placed from the base's own list", clicked && Built(site) == before + 1 && On != StrategyUIStates.ConstructBuilding,
                        "buildings " + before + " -> " + Built(site) + ", after " + (12f - until + Time.realtimeSinceStartup).ToString("0.0") + " s");
                }
                else { Verdict("no placement screen" + when, !opened && Built(site) == before, "buildings " + Built(site)); }
                yield return 2f;

                // ---- scientists ----
                Open(StrategyUIStates.ResearchRecruit, new GeoBaseContextParameters(site));
                yield return 2.5f;
                var staff = Shown<ResearchRecruitElement>();
                int was = Staff(site);
                HireCount.SetValue(staff, 1);
                DrawStaff.Invoke(staff, null);
                GuestScreens.NoteInput();
                Call(staff, typeof(ProjectRecruitElement), "HireFireOperation");
                {
                    float until = Time.realtimeSinceStartup + (allowed ? 10f : 4f);
                    while (Time.realtimeSinceStartup < until && Staff(site) == was) { yield return 0.2f; }
                }
                yield return 1f;
                Verdict("a scientist hired" + when, (Staff(site) != was) == allowed, "staff " + was + " -> " + Staff(site) + ", counter " + HireCount.GetValue(staff));

                // ---- soldiers: two at once ----
                Open(StrategyUIStates.SoldiersRecruit, new Recruits.Parameters(site));
                yield return 2.5f;
                var hire = Shown<Recruits>();
                List<Entity> pool = ((Family)RecruitPool.GetValue(hire)).ToList(), two = pool.Take(2).ToList();
                GuestScreens.NoteInput();
                foreach (Entity who in two) { Call(hire, typeof(Recruits), "AddOrRemoveFromSelection", who, true); }
                Call(hire, typeof(Recruits), "OnHire");
                {
                    float until = Time.realtimeSinceStartup + (allowed ? 10f : 4f);
                    while (Time.realtimeSinceStartup < until && ((Family)RecruitPool.GetValue(hire)).Any(two.Contains)) { yield return 0.2f; }
                }
                yield return 2f;
                int left = ((Family)RecruitPool.GetValue(hire)).Count(two.Contains);
                Verdict("two soldiers hired at once" + when, two.Count == 2 && left == (allowed ? 0 : 2), "pool " + pool.Count + " -> " + ((Family)RecruitPool.GetValue(hire)).Count());
                if (allowed)
                {
                    float until = Time.realtimeSinceStartup + 20f;
                    while (Time.realtimeSinceStartup < until && GuestView != null) { yield return 0.5f; }
                    if (GuestView != null) { Log.Info("build-buttons: the leave stays, second round left out"); break; }
                }
            }
            Open(StrategyUIStates.GeoscapeMain, null);
            Log.Info("build-buttons: done");
        }
    }
}
#endif
