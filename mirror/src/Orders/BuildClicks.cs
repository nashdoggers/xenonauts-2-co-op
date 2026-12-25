// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Artitas;
using Common.Content;
using Common.Content.DataStructures;
using Common.Content.Descriptors;
using Common.FSM.Events;
using Common.Scripts;
using Common.Systems;
using HarmonyLib;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Net;
using Xenonauts;
using Xenonauts.Common.Util.Comparers;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.UI;
using Xenonauts.Strategy.UI.Elements.Project;
using Xenonauts.Strategy.UI.Elements.Project.Engineering;
using Xenonauts.Strategy.UI.Elements.Project.Research;
using Recruits = Strategy.UI.Elements.Soldiers.SoldiersRecruitElement;

namespace X2Coop.Orders
{
    /// <summary>
    /// The game's own screens on the guest: placing a building, hiring soldiers, hiring scientists and
    /// engineers. They work as always up to the click that would change the campaign. That click becomes
    /// the order the F6 window sends, and the screen follows when the host has answered.
    /// Demolishing, switching buildings on and off and dismissing people stay with the host.
    /// </summary>
    internal static partial class BuildLink
    {
        private const string NotListed = "The host's game does not list that yet. Try again in half a minute.";
        private const string MayBuild = "Only the host can change buildings. The host can allow it in F6.";
        private const string MayHire = "Only the host can hire people. The host can allow it in F6.";

        private static BuildOrderMsg _click;    // on its way, and it came from a screen of the game
        private static BuildCode _clickCode;    // the host's answer to it, 0 when there was none
        private static MonoBehaviour _clickScreen;
        private static Entity _clickBase, _preview;
        private static Entity[] _clickPeople;
        private static Template _plan;          // what the placement screen is holding
        private static float _showUntil, _nextShow;

        private static readonly FieldInfo FileOf = AccessTools.Field(typeof(AssetDescriptor), "assetPath");
        private static readonly FieldInfo HireCount = AccessTools.Field(typeof(ProjectRecruitElement), "_hireSelection");
        private static readonly MethodInfo DrawStaff = AccessTools.DeclaredMethod(typeof(ProjectRecruitElement), "UpdateUI");
        private static readonly FieldInfo RecruitPool = AccessTools.Field(typeof(Recruits), "_soldierHiringPool");
        private static readonly FieldInfo RecruitSort = AccessTools.Field(typeof(Recruits), "_comparer");

        /// <summary>No list from the host: either the leave is missing, or the host is just not on the map.</summary>
        private static string Why(string leave)
        {
            return Session.SessionClient.HostBusy ? Session.SessionClient.HostBusyText
                : Session.SessionClient.Status != "in-session" ? "No connection to the host right now."
                : MirrorState.Mode != MirrorMode.Active ? "The map is not live right now. Try again in a moment." : leave;
        }

        private static void ApplyClicks(Harmony patcher)
        {
            if (Hook(patcher, typeof(Recruits), "OnHire", nameof(RecruitPrefix)) == null
                || Hook(patcher, typeof(ProjectRecruitElement), "HireFireOperation", nameof(StaffPrefix)) == null)
            {
                Log.Warn("build: a hire button was not found, the guest hires in the F6 window");
            }
            // The placement screen is opened to the guest last, when everything that keeps it harmless is in place.
            MethodInfo enter = AccessTools.DeclaredMethod(typeof(ConstructBuildingElement), "OnEnter");
            if (enter == null || Hook(patcher, typeof(ConstructBuildingElement), "OnLeftClickSlot", nameof(PlacePrefix)) == null
                || Hook(patcher, typeof(StrategyUISystem), "TriggerEventOnFSM", nameof(OpenPrefix)) == null)
            {
                Log.Warn("build: the placement screen was not found, the guest builds in the F6 window");
                return;
            }
            patcher.Patch(enter, postfix: new HarmonyMethod(typeof(BuildLink), nameof(PreviewPostfix)));
            GuestScreens.Allow(StrategyUIStates.ConstructBuilding);
        }

        private static MethodInfo Hook(Harmony patcher, Type type, string name, string prefix)
        {
            MethodInfo target = AccessTools.DeclaredMethod(type, name);
            // Before the checks of GuestScreens and UIPickGate, which refuse what is not handled here.
            if (target != null) { patcher.Patch(target, prefix: new HarmonyMethod(typeof(BuildLink), prefix) { priority = Priority.High }); }
            return target;
        }

        // ---- the game's screens ----

        /// <summary>The door of the placement screen: GuestScreens no longer keeps it, so a guest without leave stops here.</summary>
        private static bool OpenPrefix(TriggerCommand<StrategyUITriggers> __0)
        {
            if (MirrorState.Mode == MirrorMode.Off || __0 == null || __0.Trigger != StrategyUITriggers.Build) { return true; }
            try
            {
                object[] p = (__0 as IParameterizedTriggerCommand)?.Parameters;
                var plan = p != null && p.Length > 0 ? p[0] as ConstructBuildingElement.Parameters : null;
                if (plan == null) { return true; }
                // The forced one places the lift of a new base, which is the host's.
                if (GuestReady(_uiRunner) && !plan.Force && !plan.IgnoreAfford && !plan.IgnoreUnlock) { return true; }
                GuestScreens.Hint(Why(MayBuild));
            }
            catch (Exception ex) { Log.Exception("build open", ex); }
            return false;
        }

        /// <summary>
        /// The building under the mouse is an entity that only lives while the screen is open. Its number may be the one
        /// the host gives to the building it makes next, and that one must not land on the preview.
        /// </summary>
        private static void PreviewPostfix(ConstructBuildingElement __instance, ConstructBuildingElement.Parameters __0)
        {
            if (MirrorState.Mode == MirrorMode.Off) { return; }
            try
            {
                _plan = __0.TargetBuilding;
                Replication.StateApplier.Map?.MadeHere(__instance.TargetBuilding.ID);
            }
            catch (Exception ex) { Log.Exception("build preview", ex); }
        }

        /// <summary>The game's own step would put the building into this world alone, so it never runs on the guest.</summary>
        private static bool PlacePrefix(ConstructBuildingElement __instance, Entity __0, Entity __1, Vector3 __2, OrientationComponent __3)
        {
            if (MirrorState.Mode == MirrorMode.Off) { return true; }
            try
            {
                if (!GuestReady(_uiRunner)) { GuestScreens.Hint(Why(MayBuild)); return false; }
                int site = BaseKey(__0), type = TypeKey(_plan);
                if (site == 0 || type == 0) { GuestScreens.Hint(NotListed); return false; }
                if (Ask(new BuildOrderMsg
                {
                    Action = BuildAction.Construct, BaseKey = site, Target = type,
                    X = (byte)Mathf.RoundToInt(__2.x), Y = (byte)Mathf.RoundToInt(__2.y),
                    Turned = __3.value == OrientationComponent.Orientation.Vertical,
                }))
                {
                    _clickScreen = __instance;
                    _clickBase = __0;
                    _preview = __1;
                }
            }
            catch (Exception ex) { Log.Exception("build click", ex); }
            return false;
        }

        private static bool RecruitPrefix(Recruits __instance, List<Entity> ____selection)
        {
            if (MirrorState.Mode == MirrorMode.Off) { return true; }
            try
            {
                if (!GuestReady(_uiRunner)) { GuestScreens.Hint(Why(MayHire)); return false; }
                if (____selection.Count == 0) { return false; }
                int site = BaseKey(__instance.TargetGeoBase);
                int[] who = ____selection.Select(SoldierKey).ToArray();
                if (site == 0 || who.Contains(0) || who.Length > BuildOrderMsg.MaxAlso + 1)
                {
                    GuestScreens.Hint("The host's list is another one now. Open this screen again.");
                    return false;
                }
                if (Ask(new BuildOrderMsg { Action = BuildAction.HireSoldier, BaseKey = site, Target = who[0], Also = who.Skip(1).ToArray(), Quantity = 1 }))
                {
                    _clickScreen = __instance;
                    _clickBase = __instance.TargetGeoBase;
                    _clickPeople = ____selection.ToArray();
                }
            }
            catch (Exception ex) { Log.Exception("hire click", ex); }
            return false;
        }

        private static bool StaffPrefix(ProjectRecruitElement __instance, int ____hireSelection, List<Entity> ____fireSelection)
        {
            if (MirrorState.Mode == MirrorMode.Off) { return true; }
            try
            {
                if (____fireSelection.Count > 0) { GuestScreens.Hint("Only the host can dismiss people"); return false; }
                if (!GuestReady(_uiRunner)) { GuestScreens.Hint(Why(MayHire)); return false; }
                int kind = __instance is ResearchRecruitElement ? Scientist : __instance is EngineeringRecruitElement ? Engineer : 0;
                int site = BaseKey(__instance.TargetGeoBase);
                if (kind == 0 || ____hireSelection < 1) { return false; }
                if (site == 0) { GuestScreens.Hint(NotListed); return false; }
                if (____hireSelection > MaxHire) { GuestScreens.Hint("At most " + MaxHire + " people at a time"); return false; }
                if (Ask(new BuildOrderMsg { Action = BuildAction.HireStaff, BaseKey = site, Target = kind, Quantity = (byte)____hireSelection }))
                {
                    _clickScreen = __instance;
                    _clickBase = __instance.TargetGeoBase;
                }
            }
            catch (Exception ex) { Log.Exception("staff click", ex); }
            return false;
        }

        // ---- which one is that on the host? ----

        private static int HostNumber(Entity e)
        {
            return e == null || !e.IsAlive() || Replication.StateApplier.Map == null ? -1 : Replication.StateApplier.Map.HostIdLive(e.ID);
        }

        /// <summary>0 when the host has not listed it. So do the other two; keys begin at 1.</summary>
        private static int BaseKey(Entity site)
        {
            int id = HostNumber(site);
            return id < 0 ? 0 : GuestView.Bases.FirstOrDefault(b => b.Entity == id).Key;
        }

        private static int SoldierKey(Entity who)
        {
            int id = HostNumber(who);
            return id < 0 ? 0 : GuestView.Hires.FirstOrDefault(h => h.Action == BuildAction.HireSoldier && h.Entity == id).Key;
        }

        private static int TypeKey(Template plan)
        {
            foreach (AssetReference<Template> reference in StrategyConstants.BUILDINGS)
            {
                if (plan == null || !ReferenceEquals(reference.Get(), plan)) { continue; }
                string path = PathOf(reference);
                return path.Length == 0 ? 0 : GuestView.Types.FirstOrDefault(t => t.Path == path).Key;
            }
            return 0;
        }

        private static string PathOf(AssetReference<Template> reference)
        {
            var asset = reference.Descriptor as AssetDescriptor;
            var path = asset != null && FileOf != null ? FileOf.GetValue(asset) as AssetPath : null;
            string s = path != null ? path.relativePath : null;
            return string.IsNullOrEmpty(s) || Encoding.UTF8.GetByteCount(s) > BuildViewMsg.MaxName ? string.Empty : s;
        }

        // ---- the order and its answer ----

        private static bool Ask(BuildOrderMsg o)
        {
            if (Waiting) { GuestScreens.Hint("Wait for the last order"); return false; }
            if (!Order(_uiRunner, o))
            {
                GuestScreens.Hint(Session.SessionClient.HostBusy ? Session.SessionClient.HostBusyText : "The host did not get that. Try again.");
                return false;
            }
            _click = o;
            _clickCode = 0;
            _showUntil = 0f;
            GuestScreens.Hint(GuestText);
            return true;
        }

        private static void ClickTick(float now)
        {
            try
            {
                if (_click != null && !ReferenceEquals(_click, _pending)) { Answered(now); }
                if (_showUntil == 0f || now < _nextShow) { return; }
                _nextShow = now + 0.25f;
                if (Follow(now >= _showUntil)) { ForgetClick(); }
            }
            catch (Exception ex) { ForgetClick(); Log.Exception("build click answer", ex); }
        }

        private static void Answered(float now)
        {
            BuildOrderMsg o = _click;
            _click = null;
            string text = _clickCode == 0 && GuestView == null ? "The host does not allow that any more." : GuestText ?? string.Empty;
            if (_clickCode == BuildCode.NeedsConfirm) { AskSure(o, text); return; }
            GuestScreens.Tell(text.Replace("\n", " "));
            if (_clickCode != BuildCode.Applied) { ForgetClick(); return; } // the screen stays as it is, for another try
            var staff = _clickScreen as ProjectRecruitElement;
            if (staff != null) { HireCount.SetValue(staff, 0); }
            _showUntil = now + 3f;
            _nextShow = 0f;
        }

        /// <summary>
        /// The game changes its screen in the same step as the campaign. Here the change arrives a moment after the answer,
        /// so the screen is brought up to date until it is there. True when that is done.
        /// </summary>
        private static bool Follow(bool last)
        {
            var placing = _clickScreen as ConstructBuildingElement;
            if (placing != null)
            {
                if (ReferenceEquals(placing.TargetBuilding, _preview)) { placing.DiscardAndDismiss(); } // else another building was picked meanwhile
                return true;
            }
            var staff = _clickScreen as ProjectRecruitElement;
            if (staff != null)
            {
                if (!ReferenceEquals(staff.TargetGeoBase, _clickBase)) { return true; }
                DrawStaff.Invoke(staff, null);
                return last;
            }
            var recruits = _clickScreen as Recruits;
            if (recruits == null || !ReferenceEquals(recruits.TargetGeoBase, _clickBase)) { return true; }
            if (!last && ((Family)RecruitPool.GetValue(recruits)).Any(e => _clickPeople.Contains(e))) { return false; }
            World w = Session.SaveReceiver.MirrorWorld;
            if (w == null || GuestScreens.Current(w.GetSystem<StrategyUISystem>()) != StrategyUIStates.SoldiersRecruit) { return last; }
            // The list is only filled when the screen opens, so the game opens it again after a hire. So do we.
            var sort = (StrategyActorComparer)RecruitSort.GetValue(recruits);
            w.QueueTrigger(StrategyUITriggers.MoveTo, new Recruits.Parameters(_clickBase) { SortField = sort.sortField, SortOrder = sort.sortOrder },
                StrategyUIStates.SoldiersRecruit);
            return true;
        }

        /// <summary>The game's own question, with the words of the host's game.</summary>
        private static void AskSure(BuildOrderMsg o, string text)
        {
            try
            {
                // By reflection only because of its last argument, a TextMeshPro type this project does not reference.
                MethodInfo add = typeof(DialogBoxCallbacks).GetMethods().First(m => m.Name == "Add" && m.GetParameters().Length == 6);
                object centered = Enum.Parse(add.GetParameters()[5].ParameterType, "Center");
                var answers = new DialogBoxCallbacks();
                add.Invoke(answers, new object[] { DialogSystem.ACCEPT, (string)XenonautsTranslation.DIALOG_YES, (Action)(() => Sure(o, true)), false, null, centered });
                add.Invoke(answers, new object[] { DialogSystem.CANCEL, (string)XenonautsTranslation.DIALOG_NO, (Action)(() => Sure(o, false)), false, null, centered });
                Session.SaveReceiver.MirrorWorld.QueueEvent(ShowDialogCommand.Create(StrategyTranslation.DIALOG_CONFIRMATION_REQUIRED, text, answers));
            }
            catch (Exception ex)
            {
                Log.Exception("build question", ex);
                GuestScreens.Tell(text.Replace("\n", " ") + " Answer in the F6 window.");
            }
        }

        private static void Sure(BuildOrderMsg o, bool yes)
        {
            try
            {
                bool open = ReferenceEquals(GuestConfirm, o); // the F6 window asks the same, and may have been faster
                if (yes && !open) { GuestScreens.Tell("That question is no longer open. Click again."); }
                if (yes && open)
                {
                    Ask(new BuildOrderMsg { Action = o.Action, BaseKey = o.BaseKey, Target = o.Target, X = o.X, Y = o.Y, Turned = o.Turned, Confirmed = true });
                    return;
                }
                if (open) { GuestConfirm = null; GuestText = null; }
                ForgetClick();
            }
            catch (Exception ex) { Log.Exception("build confirm", ex); }
        }

        private static void ForgetClick()
        {
            _click = null;
            _clickScreen = null;
            _clickBase = _preview = null;
            _clickPeople = null;
            _showUntil = 0f;
        }
    }
}
