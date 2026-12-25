using System;
using System.Reflection;
using Artitas;
using HarmonyLib;
using UnityEngine;
using X2Coop.Session;
using Xenonauts.Common.Systems;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Systems;

namespace X2Coop.Social
{
    /// <summary>
    /// Map position to screen and back, through the camera and the calls the game's own picking uses
    /// (GeoscapePickingSystem.GeneratePickingReport): a flat map seen by an orthographic camera.
    /// </summary>
    internal static class SocialMap
    {
        private static int _frame = -1;
        private static Camera _camera;
        private static bool _failed, _soundFailed, _battleSoundFailed;

        /// <summary>The map's camera while the map is on screen, else null.</summary>
        internal static Camera Camera
        {
            get
            {
                if (_frame == Time.frameCount) { return _camera; }
                _frame = Time.frameCount;
                _camera = null;
                try
                {
                    World w = ScreenGuard.StrategyWorld;
                    StrategyUISystem ui = w != null ? w.GetSystem<StrategyUISystem>() : null;
                    if (ui == null || ui.StateMachine == null || !ui.StateMachine.IsInState(StrategyUIStates.Geoscape)
                        || ui.StateMachine.IsInState(StrategyUIStates.PauseMenu)) { return null; }
                    GeoscapeCameraSystem cameras = w.GetSystem<GeoscapeCameraSystem>();
                    _camera = cameras != null ? cameras.ActiveUnityCamera : null;
                }
                catch (Exception ex)
                {
                    if (!_failed) { _failed = true; Log.Exception("social map camera", ex); }
                }
                return _camera;
            }
        }

        /// <summary>Screen pixels, y up as in Input.mousePosition, to a map position.</summary>
        internal static Vector2 ToMap(Camera camera, Vector2 screen)
        {
            return camera.ScreenToWorldPoint(new Vector3(screen.x, screen.y, 0f));
        }

        /// <summary>Map position to screen pixels, y up, using the copy of the repeating map nearest to the view.</summary>
        internal static Vector2 ToScreen(Camera camera, float x, float y)
        {
            float middle = camera.ViewportToWorldPoint(new Vector3(0.5f, 0.5f, 0f)).x;
            return camera.WorldToScreenPoint(new Vector3(SocialRules.NearestCopy(x, middle), y, 0f));
        }

        /// <summary>The game's popup chime. By reflection because the build does not reference Unity's audio module.</summary>
        internal static void PlaySound(bool battle)
        {
            if (battle ? _battleSoundFailed : _soundFailed) { return; }
            try
            {
                if (battle) // the chime belongs to the map and is not loaded here; the game's stories play a sound by its name
                {
                    AccessTools.Method(typeof(XenonautsAudioSystem), "InkPlaySFX_UIOneShot").Invoke(null, new object[] { "sfx/generic_popup", "Strategy" });
                    return;
                }
                MethodInfo play = AccessTools.Method(typeof(XenonautsAudioSystem), "PlayOneShot");
                ParameterInfo[] p = play.GetParameters();
                var args = new object[p.Length];
                args[0] = AccessTools.Field(typeof(StrategyConstants), "GENERIC_POPUP_SOUND").GetValue(null);
                args[1] = AccessTools.Field(typeof(Common.Constants.Audio.Materials), "SFX_UI").GetValue(null);
                for (int i = 2; i < p.Length; i++) { args[i] = Activator.CreateInstance(p[i].ParameterType); }
                play.Invoke(null, args);
            }
            catch (Exception ex)
            {
                if (battle) { _battleSoundFailed = true; } else { _soundFailed = true; }
                Log.Warn("social: no ping sound (" + (ex.InnerException ?? ex).GetType().Name + ")");
            }
        }
    }
}
