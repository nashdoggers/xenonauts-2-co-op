#if X2COOP_PROBES
// Chungus integration: Nash Doggers. Test builds only.
using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Common.FSM.Events;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using X2Coop.Mirror;
using X2Coop.Net;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.UI;
using States = Xenonauts.Strategy.Systems.StrategyUIStates;

namespace X2Coop.Orders
{
    /// <summary>
    /// Test only. Guest: -x2coop.flyButtons=1 opens the game's own windows and presses their buttons:
    /// Intercept on the first UFO, launch, then the squadron's patrol and return. The host needs a UFO
    /// on the map: -x2coop.aircraftHost=2 spawns a scout at once. 2: closes the launch window and leaves the host's game.
    /// </summary>
    internal static class AircraftButtonProbe
    {
        private static IEnumerator<float> _run;
        private static float _next;
        private static bool _done;

        internal static void Tick(float now)
        {
            if (_done || now < _next || DebugSettings.GetInt("flyButtons", 0) == 0 || !BuildLink.ButtonsDone) { return; }
            AircraftViewMsg v = AircraftGuest.View;
            if (_run == null && (AircraftGuest.Blocked != null || !v.Items.Any(i => i.Kind == AircraftKind.Ufo) || !v.Items.Any(i => i.Kind == AircraftKind.Aircraft && i.CanOrder))) { return; }
            if (_run == null) { _run = Run(); }
            try { if (_run.MoveNext()) { _next = now + _run.Current; } else { _done = true; } }
            catch (Exception ex) { _done = true; Log.Exception("fly-buttons stopped", ex); }
        }

        private static World W { get { return Session.SaveReceiver.MirrorWorld; } }
        private static States Now { get { return GuestScreens.Current(W.GetSystem<StrategyUISystem>()); } }

        private static void Say(string what)
        {
            Log.Info("fly-buttons: " + what + " -> screen " + Now + ", told: " + (GuestScreens.Text ?? "-") + ", answer: " + AircraftGuest.LastAnswer
                + ", list: " + string.Join(" | ", AircraftGuest.View.Items.Where(i => i.Kind == AircraftKind.Squadron || i.Kind == AircraftKind.Ufo).Select(i => i.Name + ": " + i.Status).ToArray()));
        }

        private static Entity Mine(AircraftKind kind)
        {
            int id = AircraftGuest.View.Items.Where(i => i.Kind == kind).Select(i => Replication.StateApplier.Map.GuestIdLive(i.Id)).FirstOrDefault(i => i >= 0);
            return id > 0 ? W.EntityManager.GetEntity(id) : null;
        }

        private static T Window<T>() where T : MonoBehaviour { return Resources.FindObjectsOfTypeAll<T>().First(x => x.gameObject.scene.IsValid()); }

        private static void Open<P>(P about, States state) where P : Common.UI.DataStructures.IUIParameters
        {
            GuestScreens.NoteInput();
            W.QueueTrigger(StrategyUITriggers.ShowModal, about, state, StrategyUISystem.ShowModalParameters.Default(0));
        }

        private static void Press(object window, string button, params object[] with)
        {
            GuestScreens.NoteInput();
            AccessTools.DeclaredMethod(window.GetType(), button).Invoke(window, with);
        }

        private static IEnumerator<float> Run()
        {
            // The welcome window and the host's popups come first, one after the other. A player closes them.
            for (int i = 0; i < 12 && Now != States.GeoscapeMain; i++) { W.QueueTrigger(StrategyUITriggers.Hide); yield return 0.7f; }
            Say("map");
            Entity ufo = Mine(AircraftKind.Ufo);
            if (ufo == null) { Say("no UFO"); yield break; }
            Open(new AirUFOInfoElement.Parameters(ufo), States.AirUFOInfo);
            for (int i = 0; i < 20 && Now != States.AirUFOInfo; i++) { yield return 0.2f; }
            yield return 0.5f;
            Say("UFO window");
            if (Now != States.AirUFOInfo) { yield break; }
            Press(Window<AirUFOInfoElement>(), "OnIntercept", ufo);
            for (int i = 0; i < 20 && Now != States.AirLaunchControl; i++) { yield return 0.2f; }
            yield return 0.5f;
            if (Now != States.AirLaunchControl) { Say("Intercept, no launch window"); yield break; }
            if (DebugSettings.GetInt("flyButtons", 0) == 2)
            {
                W.QueueTrigger(StrategyUITriggers.Hide);
                yield return 1.5f;
                Say("launch window closed");
                AircraftLink.Runner.Transport.Stop();
                yield return 15f; // the main menu, with the map and the UFO gone
                Log.Info("fly-buttons: left, map copy there: " + (W != null));
                yield break;
            }
            var launch = Window<AirLaunchControlElement>();
            var ticked = (List<Entity>)AccessTools.Field(typeof(AirLaunchControlElement), "_selectedAircraft").GetValue(launch);
            if (ticked.Count == 0) { ticked.Add(Mine(AircraftKind.Aircraft)); }
            Say("Intercept, ticked " + string.Join(", ", ticked.Select(t => t.Name().value).ToArray()));
            Press(launch, "OnSlowLaunch", new PointerEventData(EventSystem.current));
            yield return 3f;
            Say("Launch");
            foreach (string button in new[] { "OnPatrolLocalArea", "OnReturnToBase" })
            {
                Entity squadron = Mine(AircraftKind.Squadron);
                if (squadron == null) { Say("no squadron for " + button); yield break; }
                Open(new AirSquadronInfoElement.Parameters(squadron), States.AirSquadronInfo);
                for (int i = 0; i < 20 && Now != States.AirSquadronInfo; i++) { yield return 0.2f; }
                yield return 0.5f;
                Say("squadron window");
                if (Now != States.AirSquadronInfo) { yield break; }
                Press(Window<AirSquadronInfoElement>(), button, squadron);
                yield return 3f;
                Say(button);
            }
            Log.Info("fly-buttons: done");
        }
    }
}
#endif
