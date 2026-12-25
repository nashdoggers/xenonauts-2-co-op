// Chungus integration: Nash Doggers. Not part of the upstream mod.
#if X2COOP_PROBES
using System;
using System.Linq;
using System.Text;
using Artitas;
using UnityEngine;
using X2Coop.Net;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Systems;
using States = Xenonauts.Strategy.Components.BuildingStateMachineComponent.States;

namespace X2Coop.Orders
{
    /// <summary>
    /// Test only. -x2coop.autoBuild=&lt;ms&gt; on the guest walks through a fixed list of good and bad
    /// orders; -x2coop.buildCensus=1 on both sides logs what each world holds, so the logs can be
    /// compared; -x2coop.buildPoor=1 on the host takes the money away after the third good order.
    /// </summary>
    internal static partial class BuildLink
    {
        private static float _autoAt, _censusAt;
        private static int _autoStep, _autoType;
        private static string _census;
        private static BuildOrderMsg _autoSent;
        private static bool _poorDone;
        private static Entity _uiGhost;
        private static float _uiAt;

        internal static void ProbeTick(Runtime.Runner runner, float now)
        {
            try
            {
                Census(now);
                Poor();
                UiBuild(now);
                Auto(runner, now);
                Buttons(now);
            }
            catch (Exception ex) { Log.Exception("dev build", ex); _checking = null; _autoStep = 99; _uiAt = -1f; _censusAt = float.MaxValue; }
        }

        private static void Census(float now)
        {
            if (now < _censusAt || DebugSettings.GetInt("buildCensus", 0) == 0) { return; }
            _censusAt = now + 1f;
            World w = Session.ScreenGuard.StrategyWorld;
            if (w == null || w.IsMutationDelayed()) { return; }
            var s = new StringBuilder();
            Entity[] bases;
            try { bases = w.GetSystem<GeoBaseSystem>().GetAliveGeoBases().ToArray(); }
            catch (ArgumentNullException) { return; } // the world is still being set up
            foreach (Entity b in bases)
            {
                if (!b.HasBuildingGrid()) { s.Append(" [no grid]"); continue; }
                BuildBase d = Describe(b);
                s.Append(" [").Append(string.Concat(d.Cells.Select(c => c.ToString()).ToArray()))
                    .Append(" linked=").Append(b.HasBuildings() ? b.Buildings().Values.Count(x => x.HasBuildingStateMachine()) : 0)
                    .Append(" constructing=").Append(b.HasBuildings() ? b.Buildings().Values.Count(x => x.HasBuildingStateMachine() && x.IsInBuildingStateMachine(States.Constructing)) : 0)
                    .Append(" buildings=").Append(b.BuildingGrid().value.GetAllBuildings().Count())
                    .Append(" staff=").Append(Staff(b)).Append(" funds=").Append(Funds(b.Owner().Value)).Append(']');
            }
            string line = s.ToString();
            if (line == _census) { return; }
            _census = line;
            Log.Info("dev: build census" + line);
        }

        private static void Poor()
        {
            if (_poorDone || _applied < 3 || DebugSettings.GetInt("buildPoor", 0) == 0 || !Ready() || Bases.Count == 0) { return; }
            _poorDone = true;
            Entity player = Bases.Values.First().Owner().Value;
            player.DeltaCash(-(player.Cash().Value - 1000f));
            Log.Info("dev: host funds set to " + Funds(player));
        }

        // -x2coop.uiBuild=<ms>, host: build the way the base screen does it, where the preview entity is
        // made long before the player clicks a cell.
        private static void UiBuild(float now)
        {
            int ms = DebugSettings.GetInt("uiBuild", 0);
            if (ms <= 0 || _uiAt < 0f || !Ready() || Bases.Count == 0 || _types.Length == 0) { return; }
            if (_uiAt == 0f) { _uiAt = now + ms / 1000f; return; }
            if (now < _uiAt) { return; }
            Entity b = Bases.OrderBy(x => x.Key).First().Value;
            var sys = _world.GetSystem<BuildingsManagementSystem>();
            var grid = b.BuildingGrid().value;
            if (_uiGhost == null)
            {
                foreach (BuildType t in _types)
                {
                    Entity e = Plan(b, Types[t.Key]);
                    _checking = e;
                    for (int i = 0; i < grid.Width * grid.Depth; i++)
                    {
                        Quaternion r = Place(e, i % grid.Width, i / grid.Width, false);
                        if (!sys.CanConstructBuildingFast(b, e, e.Position().value, r, false, false)) { continue; }
                        _checking = null;
                        _uiGhost = e;
                        _uiAt = now + 2f;
                        Log.Info("dev: ui build preview " + t.Name + " e=" + e.ID);
                        return;
                    }
                    _checking = null;
                    e.Delete();
                }
                _uiAt = -1f;
                Log.Warn("dev: ui build found no cell");
                return;
            }
            _uiAt = -1f;
            _uiGhost.RemoveExcludeFromSerialization();
            sys.ConstructBuilding(b, _uiGhost, _uiGhost.Position().value, _uiGhost.Rotation().value, false);
            Log.Info("dev: ui build done e=" + _uiGhost.ID);
        }

        private static void Auto(Runtime.Runner runner, float now)
        {
            int ms = DebugSettings.GetInt("autoBuild", 0);
            BuildViewMsg v = GuestView;
            if (ms <= 0 || v == null || v.Bases.Length == 0 || v.Types.Length == 0 || _autoStep > 9 || Waiting
                || Mirror.MirrorState.Mode != Mirror.MirrorMode.Active) { return; }
            if (_autoAt == 0f) { _autoAt = now + ms / 1000f; return; }
            if (now < _autoAt) { return; }
            _autoAt = now + ms / 1000f;
            BuildBase b = v.Bases[0];
            if (_autoStep == 0)
            {
                Log.Info("dev: build list funds=" + v.Funds + " base=" + b.Name + " " + b.Width + "x" + b.Depth + " types=["
                    + string.Join(", ", v.Types.Select(t => t.Name + " " + t.Cost + " " + t.Width + "x" + t.Depth + " " + t.Hours + "h").ToArray())
                    + "] hires=[" + string.Join(", ", v.Hires.Select(h => h.Action + " " + h.Cost).ToArray()) + "]");
                _autoStep = 1;
            }
            if (_autoStep == 1)
            {
                // Find a building with a place to go, one type after the other.
                BuildCellsMsg c = GuestCells;
                if (c != null && c.TypeKey == v.Types[_autoType].Key)
                {
                    int cell = Array.FindIndex(c.Cells, x => x != 0);
                    Log.Info("dev: build cells type=" + v.Types[_autoType].Name + " " + string.Concat(c.Cells.Select(x => x.ToString()).ToArray())
                        + " reason=" + c.Reason.Replace("\n", " / "));
                    if (cell >= 0)
                    {
                        _autoStep = 2;
                        AutoOrder(runner, new BuildOrderMsg
                        {
                            Action = BuildAction.Construct, BaseKey = b.Key, Target = c.TypeKey, X = (byte)(cell % b.Width),
                            Y = (byte)(cell / b.Width), Turned = (c.Cells[cell] & 1) == 0,
                        });
                        return;
                    }
                    _autoType = (_autoType + 1) % v.Types.Length;
                }
                AskCells(runner, b.Key, v.Types[_autoType].Key);
                return;
            }
            int type = v.Types[_autoType].Key;
            int step = _autoStep++;
            Log.Info("dev: build step " + step);
            if (step == 2)
            {
                if (GuestConfirm != null)
                {
                    BuildOrderMsg o = GuestConfirm;
                    _autoStep = 2;
                    AutoOrder(runner, new BuildOrderMsg
                    {
                        Action = o.Action, BaseKey = o.BaseKey, Target = o.Target, X = o.X, Y = o.Y, Turned = o.Turned, Confirmed = true,
                    });
                    return;
                }
                Send(runner.Transport.ServerPeerId, _autoSent); // the very same order twice: must not build twice
                Send(runner.Transport.ServerPeerId, _autoSent);
            }
            else if (step == 3)
            {
                int taken = Array.FindIndex(b.Cells, x => x != 0);
                AutoOrder(runner, new BuildOrderMsg
                {
                    Action = BuildAction.Construct, BaseKey = b.Key, Target = type, X = (byte)(taken % b.Width), Y = (byte)(taken / b.Width), Confirmed = true,
                });
            }
            else if (step == 4)
            {
                AutoOrder(runner, new BuildOrderMsg { Action = BuildAction.Construct, BaseKey = b.Key, Target = type, X = 200, Y = 200, Confirmed = true });
            }
            else if (step == 5)
            {
                v.LastSequence += 7; // a wrong number: must be refused
                AutoOrder(runner, new BuildOrderMsg { Action = BuildAction.HireStaff, BaseKey = b.Key, Target = Scientist, Quantity = 1 });
                v.LastSequence -= 7;
            }
            else if (step == 6)
            {
                AutoOrder(runner, new BuildOrderMsg { Action = BuildAction.HireStaff, BaseKey = b.Key, Target = Scientist, Quantity = 2 });
            }
            else if (step == 7)
            {
                BuildHire who = v.Hires.FirstOrDefault(h => h.Action == BuildAction.HireSoldier);
                AutoOrder(runner, new BuildOrderMsg { Action = BuildAction.HireSoldier, BaseKey = b.Key, Target = who.Key, Quantity = 1 });
            }
            else if (step == 8)
            {
                BuildCellsMsg c = GuestCells; // null once the base changed; any free cell will do, the money check comes too
                int free = c != null ? Array.FindIndex(c.Cells, x => x != 0) : -1;
                if (free < 0) { free = Array.FindIndex(b.Cells, x => x == 0); }
                AutoOrder(runner, new BuildOrderMsg
                {
                    Action = BuildAction.Construct, BaseKey = b.Key, Target = type, X = (byte)(free % b.Width), Y = (byte)(free / b.Width), Confirmed = true,
                });
            }
            else if (step == 9)
            {
                BuildHire who = v.Hires.FirstOrDefault(h => h.Action == BuildAction.HireSoldier);
                AutoOrder(runner, new BuildOrderMsg { Action = BuildAction.HireSoldier, BaseKey = b.Key, Target = who.Key, Quantity = 1 });
            }
        }

        private static void AutoOrder(Runtime.Runner runner, BuildOrderMsg o)
        {
            if (Order(runner, o)) { _autoSent = o; } else { Log.Warn("dev: order not sent"); }
        }
    }
}
#endif
