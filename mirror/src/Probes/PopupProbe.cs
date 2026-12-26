#if X2COOP_PROBES
using System;
using Artitas;
using Common.FSM.Events;
using UnityEngine;
using Xenonauts.Common.GameOvers;
using Xenonauts.Strategy.Systems;
using Xenonauts.Common.GameOvers.UI.Elements;

namespace X2Coop.Probes
{
    /// <summary>
    /// Stand-in for the player around popups and the end of the campaign. Probe builds only.
    ///   -x2coop.endNextMs=N      either side: press Next on the closing screens (or the button of the box) every N ms
    ///   -x2coop.refuseSave=N     guest: turn down the first N saves, as if their contents were not allowed
    ///   -x2coop.reloadAfterMs=N  guest: press Reload map this long after such a refusal
    /// </summary>
    internal static class PopupProbe
    {
        private static int _refused;
        private static float _reloadAt, _nextPress;
        private static string _last;

        internal static string RefuseSave()
        {
            if (_refused >= DebugSettings.GetInt("refuseSave", 0)) { return null; }
            _refused++;
            int after = DebugSettings.GetInt("reloadAfterMs", 0);
            if (after > 0) { _reloadAt = Time.realtimeSinceStartup + after / 1000f; }
            return "refuseSave probe " + _refused;
        }

        internal static string Press<T>(string button) where T : UnityEngine.MonoBehaviour
        {
            foreach (T screen in UnityEngine.Object.FindObjectsOfType<T>())
            {
                if (!screen.isActiveAndEnabled) { continue; }
                var press = HarmonyLib.AccessTools.Method(typeof(T), button);
                press.Invoke(screen, new object[press.GetParameters().Length]); // the mouse report, which they do not read
                return typeof(T).Name + "." + button;
            }
            return null;
        }

        internal static void Tick()
        {
            try
            {
                float now = Time.realtimeSinceStartup;
                if (_reloadAt > 0f && now >= _reloadAt)
                {
                    _reloadAt = 0f;
                    Log.Info("popup-probe: panel says \"" + UI.CoopPanel.TitleNow + "\"; Reload map pressed, sent=" + Session.SessionClient.RequestResyncByPlayer());
                }
                int every = DebugSettings.GetInt("endNextMs", 0);
                if (every <= 0) { return; }
                World w = Session.ScreenGuard.StrategyWorld;
                StrategyGameOverSystem end = w != null && !w.Disposed ? w.GetSystem<StrategyGameOverSystem>() : null;
                string state = end != null ? end.StateMachine.State.ToString() : "no map";
                if (Mirror.PopupLink.BoxText != null) { state = "box: " + Mirror.PopupLink.BoxText.Replace("\n", " / "); }
                if (state != _last)
                {
                    _last = state;
                    _nextPress = now + every / 1000f;
                    Log.Info("popup-probe: end screen " + state + " mirror=" + Mirror.MirrorState.Mode);
                }
                if (now < _nextPress) { return; }
                _nextPress = now + every / 1000f;
                if (Mirror.PopupLink.BoxText != null) { Mirror.PopupLink.LeaveNow(); return; }
                if (end == null || end.StateMachine.State == GameOverUIState.Setup || end.StateMachine.State == GameOverUIState.Wait
                    || end.StateMachine.State == GameOverUIState.End || end.StateMachine.State == GameOverUIState.Disposed) { return; }
                // The real buttons: they hand on what the next screen needs, a bare Next makes the game close itself.
                string pressed = Press<GameOverMainElement>("OnShowCampaignStats") ?? Press<GameOverStatsElement>("OnNext") ?? Press<GameOverCreditsElement>("OnBack");
                Log.Info("popup-probe: pressed " + (pressed ?? "nothing, no button on screen"));
            }
            catch (Exception ex) { Log.Exception("popup probe", ex); }
        }
    }
}
#endif
