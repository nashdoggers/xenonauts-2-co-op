#if X2COOP_PROBES
// Chungus integration: Nash Doggers. Test builds only.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Artitas;
using Common.FSM.Events;
using Common.UI.DataStructures;
using HarmonyLib;
using UnityEngine;
using X2Coop.Mirror;
using Xenonauts.Strategy.Systems;
using States = Xenonauts.Strategy.Systems.StrategyUIStates;
using Triggers = Xenonauts.Strategy.Systems.StrategyUITriggers;

namespace X2Coop.Probes
{
    /// <summary>
    /// Guest: -x2coop.guestTour=ms opens every screen through the game's own UI triggers, clicks
    /// everything clickable on it, then calls every guarded handler. -x2coop.tourClicks=n caps the
    /// clicks per screen (0 = only look). Host: -x2coop.hostPopupMs=ms raises a report that opens by
    /// itself; -x2coop.hostDismissMs=ms answers any popup or story that stays open that long.
    /// </summary>
    internal static class GuestTour
    {
        private static readonly States[] Screens =
        {
            States.GeoscapeMain, States.MainBase, States.ResearchQueue, States.ResearchRecruit, States.ResearchTransfer,
            States.EngineeringQueue, States.EngineeringRecruit, States.EngineeringTransfer,
            States.SoldiersManage, States.SoldiersRecruit, States.SoldiersMemorial, States.Armory,
            States.BaseStoresSell, States.BaseStoresTransfer, States.AircraftOverview, States.XenopediaBrowser,
        };

        private static World _world;
        private static float _start = -1, _next, _hostNext, _hostOpen = -1;
        private static bool _done, _popupSent;
        private static IEnumerator<float> _run;
        private static int _errors;
        private static readonly List<string> Errors = new List<string>();
        private static bool _tap;

        internal static void Tick()
        {
            try { HostTick(); } catch (Exception ex) { Log.Exception("tour host", ex); }
            int after = DebugSettings.GetInt("guestTour", 0);
            if (after <= 0 || _done || !MirrorState.Active) { return; }
            float now = Time.realtimeSinceStartup;
            if (_start < 0) { _start = now + after / 1000f; }
            if (now < _start || now < _next) { return; }
            if (!_tap) { _tap = true; Application.logMessageReceived += OnLog; }
            _world = Session.SaveReceiver.MirrorWorld;
            if (_world == null) { return; }
            if (_run == null) { _run = Tour(); }
            try
            {
                if (_run.MoveNext()) { _next = now + _run.Current; } else { _done = true; }
            }
            catch (Exception ex) { _done = true; Log.Exception("tour stopped", ex); }
        }

        private static void OnLog(string text, string stack, LogType type)
        {
            if (type != LogType.Exception && type != LogType.Error) { return; }
            _errors++;
            string line = text.Split('\n')[0] + " | " + string.Join(" < ", stack.Split('\n').Take(5).Select(x => x.Trim()).ToArray());
            if (Errors.Count < 6 && !Errors.Contains(line)) { Errors.Add(line); }
        }

        private static StrategyUISystem Ui { get { return _world.GetSystem<StrategyUISystem>(); } }
        private static States Now { get { return GuestScreens.Current(Ui); } }

        private struct Mark { public long Muts, Dels, Made, Refused; public int Err; }
        private static Mark Take()
        {
            return new Mark { Muts = MirrorFirewall.BlockedMutations, Dels = MirrorFirewall.BlockedDeletes, Made = MirrorFirewall.GuestLocalCreates, Refused = GuestScreens.Refusals, Err = _errors };
        }
        private static string Since(Mark m)
        {
            string s = " refused=" + (GuestScreens.Refusals - m.Refused) + " dropped=" + (MirrorFirewall.BlockedMutations - m.Muts)
                + "+" + (MirrorFirewall.BlockedDeletes - m.Dels) + " made=" + (MirrorFirewall.GuestLocalCreates - m.Made) + " errors=" + (_errors - m.Err);
            foreach (string e in Errors) { s += "\n      " + e; }
            Errors.Clear();
            return s;
        }

        private static void Go(States s)
        {
            // The recruit tabs are opened with the base they are for. The others look it up.
            IUIParameters p = s == States.ResearchRecruit || s == States.EngineeringRecruit
                ? new Xenonauts.Strategy.UI.GeoBaseContextParameters(_world.GetSystem<GeoBaseSystem>().GetSelectedGeoBase()) : null;
            _world.QueueTrigger(Triggers.MoveTo, p, s);
        }

        private static IEnumerator<float> Tour()
        {
            int clicks = DebugSettings.GetInt("tourClicks", 60);
            Log.Info("tour: start state=" + Now + " bases=" + _world.GetSystem<GeoBaseSystem>().GetAliveGeoBases().Count());
            foreach (States s in Screens)
            {
                Mark m = Take();
                Go(s);
                yield return 1.2f;
                States at = Now;
                Log.Info("tour: open " + s + " -> " + (Same(at, s) ? "ok" : "AT " + at) + Since(m));
                if (!Same(at, s) || clicks <= 0) { continue; }
                List<Component> list = Clickables(clicks);
                m = Take();
                int did = 0, moved = 0;
                Log.Info("tour:   can click: " + string.Join(", ", list.Select(x => (x.transform.parent != null ? x.transform.parent.name + "/" : "") + x.name).Distinct().ToArray()));
                foreach (Component c in list)
                {
                    if (c == null || !c.gameObject.activeInHierarchy) { continue; }
                    string name = PathOf(c.transform);
                    Mark one = Take();
                    GuestScreens.NoteInput();
                    string threw = null;
                    try { Click(c); } catch (Exception ex) { threw = (ex.InnerException ?? ex).GetType().Name + " " + (ex.InnerException ?? ex).Message; }
                    did++;
                    yield return 0.06f;
                    if (c != null && c.GetType().Name.Contains("Dropdown"))
                    {
                        // Pick the last entry, as a player would.
                        yield return 0.2f;
                        MonoBehaviour pick = c.GetComponentsInChildren<MonoBehaviour>(false)
                            .LastOrDefault(x => x != c && Clicker.IsInstanceOfType(x) && x.GetType().Name.Contains("Toggle"));
                        GuestScreens.NoteInput();
                        if (pick != null) { try { Click(pick); } catch (Exception ex) { threw = "pick " + (ex.InnerException ?? ex).Message; } }
                        yield return 0.6f;
                        Log.Info("tour:   dropdown " + name + (pick != null ? " picked" : " EMPTY") + " value=" + AccessTools.Property(c.GetType(), "value").GetValue(c, null)
                            + " text=" + (GuestScreens.Text ?? "-") + Since(one));
                    }
                    States then = Now;
                    bool odd = MirrorFirewall.GuestLocalCreates != one.Made || _errors != one.Err || MirrorFirewall.BlockedDeletes != one.Dels || threw != null;
                    if (odd || MirrorFirewall.BlockedMutations != one.Muts || !Same(then, s))
                    {
                        Log.Info("tour:   click " + name + " -> " + then + (threw != null ? " THREW " + threw : "") + Since(one));
                    }
                    if (!Same(then, s))
                    {
                        moved++;
                        yield return 0.6f;
                        for (int i = 0; i < 4 && !Same(Now, s); i++) { _world.QueueTrigger(Triggers.Hide); yield return 0.3f; if (!Same(Now, s)) { Go(s); yield return 0.7f; } }
                        if (!Same(Now, s)) { Log.Warn("tour:   STUCK at " + Now + " after " + name); break; }
                    }
                }
                if (s == States.GeoscapeMain) { yield return 0.7f; Log.Info("tour: map buttons still pressed: " + Pressed()); }
                Log.Info("tour: clicked " + did + "/" + list.Count + " on " + s + " moved=" + moved + Since(m) + " text=" + (GuestScreens.Text ?? "-"));
            }
            foreach (float f in Bases()) { yield return f; }
            foreach (float f in Menus()) { yield return f; }
            foreach (float f in Broken()) { yield return f; }
            foreach (float f in Popups()) { yield return f; }
            Handlers();
            Triggers2();
            Go(States.GeoscapeMain);
            yield return 1.5f;
            Log.Info("tour: end state=" + Now + " queued=" + GuestScreens.Frames(Ui).Sum(x => x.Count) + " refusals=" + GuestScreens.Refusals + " | " + MirrorFirewall.Summary());
        }

        private static string Pressed()
        {
            Type map = typeof(Xenonauts.Strategy.UI.GeoscapeMainElement);
            UnityEngine.Object e = Resources.FindObjectsOfTypeAll(map).FirstOrDefault(x => ((MonoBehaviour)x).isActiveAndEnabled);
            if (e == null) { return "no map"; }
            string s = "";
            foreach (string f in new[] { "_togglesToState", "speedButtons" })
            {
                foreach (DictionaryEntry d in (IDictionary)AccessTools.Field(map, f).GetValue(e))
                {
                    if ((bool)AccessTools.Property(d.Value.GetType(), "isOn").GetValue(d.Value, null)) { s += f + ":" + d.Key + " "; }
                }
            }
            return s + "clockSpeed=" + AccessTools.Method(map, "FindCurrentTimeSpeed").Invoke(e, null);
        }

        private static bool Same(States at, States want) { return at == want || want == States.Armory && at == States.SoldierEditor; }

        // This tab without its base throws while it opens. The guest must end up on the map, not stuck.
        private static IEnumerable<float> Broken()
        {
            Mark m = Take();
            _world.QueueTrigger(Triggers.MoveTo, (IUIParameters)null, States.ResearchRecruit);
            yield return 1.5f;
            string at = Now.ToString();
            Go(States.MainBase);
            yield return 1.2f;
            Log.Info("tour: broken screen -> " + at + ", then " + Now + " text=" + (GuestScreens.Text ?? "-") + Since(m));
        }

        // Looks at each base in turn. The host's own choice must stay what it was.
        private static IEnumerable<float> Bases()
        {
            GeoBaseSystem sys = _world.GetSystem<GeoBaseSystem>();
            foreach (Entity b in sys.GetAliveGeoBases().ToList())
            {
                Mark m = Take();
                Go(States.GeoscapeMain);
                yield return 1f;
                sys.SetSelectedGeoBase(b);
                Go(States.MainBase);
                yield return 1.2f;
                Log.Info("tour: base " + b.ID + " -> " + Now + " shown=" + sys.GetSelectedGeoBase().ID + " worldSays=" + b.HasSelected() + Since(m));
            }
        }

        private static IEnumerable<float> Menus()
        {
            Mark m = Take();
            _world.QueueTrigger(Triggers.ShowModal, (IUIParameters)null, States.PauseMenu, StrategyUISystem.ShowModalParameters.Singleton(0));
            yield return 0.2f;
            Go(States.GeoscapeMain);
            yield return 1.5f;
            Log.Info("tour: pause menu -> " + Now + Since(m));
            // SettingsRootMenu opens the first tab with its settings, as the player's click does. A tab alone always throws.
            foreach (States s in new[] { States.LoadMenu, States.SaveMenu, States.SettingsRootMenu })
            {
                m = Take();
                GuestScreens.NoteInput();
                Go(s);
                yield return 0.9f;
                Log.Info("tour: menu " + s + " -> " + Now + " text=" + (GuestScreens.Text ?? "-") + Since(m));
            }
            for (int i = 0; i < 4 && Now != States.GeoscapeMain; i++) { _world.QueueTrigger(Triggers.Hide); yield return 0.8f; }
            Log.Info("tour: menus closed -> " + Now);
        }

        private static IEnumerable<float> Popups()
        {
            Go(States.GeoscapeMain);
            yield return 1f;
            foreach (States s in new[] { States.LaunchGCMission, States.GeoBaseDefence, States.AirCombat, States.AirDestinationReached })
            {
                Mark m = Take();
                yield return 0.6f; // no input for a while: this one is the host's
                _world.QueueTrigger(Triggers.ShowModal, (IUIParameters)null, s, StrategyUISystem.ShowModalParameters.Default(0));
                yield return 0.5f;
                Log.Info("tour: host popup " + s + " -> " + Now + " text=" + (GuestScreens.Text ?? "-") + Since(m));
            }
        }

        // Every guarded handler, called directly. The guard must stop it before it touches its (missing) arguments.
        private static void Handlers()
        {
            int ok = 0, absent = 0;
            var bad = new List<string>();
            foreach (MethodInfo h in GuestScreens.Guarded.OfType<MethodInfo>())
            {
                long before = GuestScreens.Refusals;
                object target = null;
                if (typeof(BaseSystem).IsAssignableFrom(h.DeclaringType)) { target = _world.GetSystem(h.DeclaringType); }
                else if (typeof(UnityEngine.Object).IsAssignableFrom(h.DeclaringType)) { UnityEngine.Object[] found = Resources.FindObjectsOfTypeAll(h.DeclaringType); target = found.FirstOrDefault(x => x.GetType() == h.DeclaringType) ?? found.FirstOrDefault(); }
                if (target == null) { absent++; continue; }
                object[] args = h.GetParameters().Select(x => x.ParameterType.IsValueType ? Activator.CreateInstance(x.ParameterType) : null).ToArray();
                try { h.Invoke(target, args); } catch (Exception ex) { bad.Add(h.DeclaringType.Name + "." + h.Name + ":" + (ex.InnerException ?? ex).GetType().Name); continue; }
                if (GuestScreens.Refusals > before) { ok++; } else { bad.Add(h.DeclaringType.Name + "." + h.Name + ":not refused"); }
            }
            Log.Info("tour: handlers refused=" + ok + " noInstance=" + absent + " bad=" + bad.Count + " " + string.Join(", ", bad.ToArray()));
        }

        // A click must not be able to start or finish an activity.
        private static void Triggers2()
        {
            int tried = 0, moved = 0;
            foreach (Entity e in _world.EntityManager.FindAliveEntities())
            {
                if (e == null || !e.HasBuildingStateMachine() || tried >= 5) { continue; }
                tried++;
                object before = e.BuildingStateMachine().State;
                foreach (object t in Enum.GetValues(typeof(Xenonauts.Strategy.Components.BuildingStateMachineComponent.Triggers)))
                {
                    e.TriggerBuildingStateMachine((Xenonauts.Strategy.Components.BuildingStateMachineComponent.Triggers)t);
                }
                if (!Equals(before, e.BuildingStateMachine().State)) { moved++; }
            }
            Log.Info("tour: state machines tried=" + tried + " moved=" + moved);
        }

        // ------------------------------------------------------------------ clicking

        private static readonly Type Clicker = AccessTools.TypeByName("UnityEngine.EventSystems.IPointerClickHandler");
        private static readonly Type PointerData = AccessTools.TypeByName("UnityEngine.EventSystems.PointerEventData");
        private static readonly Type Events = AccessTools.TypeByName("UnityEngine.EventSystems.EventSystem");

        private static bool _navDone;

        private static List<Component> Clickables(int max)
        {
            var result = new List<Component>();
            var seen = new Dictionary<string, int>();
            foreach (MonoBehaviour b in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
            {
                if (b == null || !b.isActiveAndEnabled || !b.gameObject.activeInHierarchy || !Clicker.IsInstanceOfType(b)) { continue; }
                string path = PathOf(b.transform);
                if (_navDone && path.Contains("nav_menu")) { continue; }
                if (path.IndexOf("quit", StringComparison.OrdinalIgnoreCase) >= 0 || path.IndexOf("tooltip", StringComparison.OrdinalIgnoreCase) >= 0) { continue; }
                string key = b.GetType().Name + System.Text.RegularExpressions.Regex.Replace(path, @"\d+", "#");
                seen.TryGetValue(key, out int n);
                if (n >= 2) { continue; }
                seen[key] = n + 1;
                result.Add(b);
            }
            _navDone = true;
            return result.Take(max).ToList();
        }

        private static void Click(Component c)
        {
            object es = AccessTools.Property(Events, "current").GetValue(null, null);
            object data = Activator.CreateInstance(PointerData, es);
            AccessTools.Method(Clicker, "OnPointerClick").Invoke(c, new[] { data });
        }

        private static string PathOf(Transform t)
        {
            string s = t.name;
            for (int i = 0; i < 3 && t.parent != null; i++) { t = t.parent; s = t.name + "/" + s; }
            return s;
        }

        // ------------------------------------------------------------------ host

        private static void HostTick()
        {
            int popup = DebugSettings.GetInt("hostPopupMs", 0), dismiss = DebugSettings.GetInt("hostDismissMs", 0);
            if (popup <= 0 && dismiss <= 0 || MirrorState.Mode != MirrorMode.Off) { return; }
            float now = Time.realtimeSinceStartup;
            if (now < _hostNext) { return; }
            _hostNext = now + 0.5f;
            World w = Session.ScreenGuard.StrategyWorld;
            StrategyUISystem ui = w != null ? w.GetSystem<StrategyUISystem>() : null;
            if (ui == null || !Session.SessionHost.HasGuest) { _hostOpen = -1; return; }
            if (popup > 0 && !_popupSent)
            {
                if (_start < 0) { _start = now + popup / 1000f; }
                if (now >= _start)
                {
                    _popupSent = true;
                    Entity b = w.GetSystem<GeoBaseSystem>().GetAliveGeoBases().FirstOrDefault();
                    if (b == null) { _popupSent = false; return; }
                    global::Strategy.Data.Notifications.GenerateFundingReportNotification(b, new FundingReport(DateTime.UtcNow), new FundingReport(DateTime.UtcNow));
                    Log.Info("tour: host raised a report");
                }
            }
            if (dismiss <= 0) { return; }
            var ink = w.GetSystem<Common.Ink.InkSystem>();
            bool story = AccessTools.Field(typeof(Common.Ink.InkSystem), "_activeStory").GetValue(ink) != null;
            bool modal = ui.StateMachine.IsInState(States.Modal);
            if (!story && !modal) { _hostOpen = -1; return; }
            if (_hostOpen < 0) { _hostOpen = now; Log.Info("tour: host has " + (modal ? "popup " + ui.StateMachine.State : "a story") + " open"); return; }
            if (now - _hostOpen < dismiss / 1000f) { return; }
            _hostOpen = -1;
            Log.Info("tour: host answers " + (modal ? "popup " + ui.StateMachine.State : "the story"));
            if (modal) { w.QueueTrigger(Triggers.Hide); }
            else { AccessTools.Method(typeof(Common.Ink.InkSystem), "EndStory").Invoke(ink, null); }
        }
    }
}
#endif
