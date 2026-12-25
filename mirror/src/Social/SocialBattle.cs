// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Linq;
using Artitas;
using Common.Boards;
using Common.Input;
using Common.Input.DataStructures;
using UnityEngine;
using X2Coop.Battle;
using X2Coop.Mirror;
using X2Coop.Session;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Picking;
using Xenonauts.GroundCombat.Systems;

namespace X2Coop.Social
{
    /// <summary>What a ping needs of the battle on screen: its camera, the tile under the mouse, and where a tile is.</summary>
    internal static class SocialBattle
    {
        private static int _frame = -1;
        private static World _world;
        private static Camera _camera;
        private static bool _failed;

        /// <summary>The battle both players look at, else null: the host's while the guest watches it, or the guest's copy.</summary>
        private static World Shared
        {
            get
            {
                if (BattleMirror.Watching) { return SaveReceiver.MirrorWorld; }
                return SocialLink.IsHost && BattleWatch.Open ? BattleWatch.Live : null;
            }
        }

        internal static Camera Camera
        {
            get
            {
                if (_frame == Time.frameCount) { return _camera; }
                _frame = Time.frameCount;
                _camera = null;
                _world = null;
                try
                {
                    World w = Shared;
                    var cameras = w == null ? null : w.GetSystem<GroundCombatCameraSystem>();
                    _camera = cameras == null ? null : cameras.ActiveUnityCamera;
                    if (_camera != null) { _world = w; }
                }
                catch (Exception ex) { Fail("camera", ex); }
                return _camera;
            }
        }

        private static BoardParam Board { get { return _world.GetSystem<GCBoardSystem>().Board.BoardParam; } }

        /// <summary>
        /// Asks the game's own picking what is under this point of the screen, as it does for the cursor on every frame.
        /// A soldier or alien counts as the tile they stand on.
        /// </summary>
        internal static bool Under(Vector3 screen, out Address at)
        {
            at = Address.EMPTY;
            if (Camera == null) { return false; }
            try
            {
                var look = new MouseHoverReport(screen, KeyState.None, KeyCode.None, Modifiers.None);
                _world.GetSystem<GCPickingSystem>().AttachPickingReport(look);
                GCPickingReport found = look.Context.OfType<GCPickingReport>().LastOrDefault();
                if (found == null || !found.Success) { return false; }
                Entity unit = found.PickedEntity;
                at = unit != null && unit.IsAlive() && unit.HasAddress() ? unit.Address().value : found.GetTileAddress();
                return at.isValid;
            }
            catch (Exception ex) { Fail("tile", ex); return false; }
        }

        /// <summary>Where that place of the board is. False when this battle has no such place.</summary>
        internal static bool Place(int floor, int i, int j, out Vector3 at)
        {
            at = Vector3.zero;
            if (Camera == null) { return false; }
            try
            {
                BoardParam board = Board;
                if (!Address.ComputeValidity(floor, i, j, board)) { return false; }
                at = new Address(floor, i, j, board).position;
                return true;
            }
            catch (Exception ex) { Fail("place", ex); return false; }
        }

        private static void Fail(string what, Exception ex)
        {
            if (_failed) { return; }
            _failed = true;
            Log.Exception("social battle " + what, ex);
        }
    }
}
