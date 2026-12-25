#if X2COOP_PROBES
using System;
using System.Collections.Generic;
using System.Linq;
using Artitas;
using Common.Boards;
using HarmonyLib;
using UnityEngine;
using X2Coop.Net;
using Xenonauts.GroundCombat;

namespace X2Coop.Battle
{
    /// <summary>The orders BattleProbe gives. Each step waits for the host's answer and compares before with after.</summary>
    internal static class BattleScript
    {
        private static BattleSquadMsg S { get { return BattleRequests.Squad; } }

        private static BattleSoldier Me(int key) { return S.Soldiers.First(s => s.Key == key); }

        private static string Show(BattleSoldier s)
        {
            int ammo = s.Items.Length == 0 ? -1 : s.Items[0].Ammo;
            return "at " + s.Floor + "," + s.I + "," + s.J + " facing " + s.Facing + " tu " + s.Time + " ammo " + ammo + (s.Crouched ? " crouched" : "");
        }

        private static BattleOrder Order(BattleAction a, int soldier)
        {
            return new BattleOrder { Epoch = S.Epoch, Round = S.Round, Sequence = S.LastSequence + 1, Action = a, Soldier = soldier };
        }

        private static IEnumerable<bool> Pause(float seconds)
        {
            float until = Time.realtimeSinceStartup + seconds;
            while (Time.realtimeSinceStartup < until) { yield return true; }
        }

        private static IEnumerable<bool> Answer()
        {
            while (BattleRequests.Waiting) { yield return true; }
            foreach (bool b in Pause(0.8f)) { yield return b; } // and a fresh list
        }

        internal static IEnumerable<bool> Run()
        {
            float from = Time.realtimeSinceStartup;
            while (S == null) { if (Time.realtimeSinceStartup - from > 20f) { throw new Exception("no list from the host"); } yield return true; }
            foreach (BattleSoldier s in S.Soldiers)
            {
                Log.Info("bprobe: soldier " + s.Key + (s.Yours ? " guest " : " host ") + Show(s) + "/" + s.TimeMax + " able=" + s.Able + " hp=" + s.Health + " items: "
                    + string.Join("; ", s.Items.Select(i => i.Key + " " + i.Name + " " + i.Ammo + "/" + i.AmmoMax + " ["
                        + string.Join(", ", i.Modes.Select((m, n) => m + "=" + i.Costs[n])) + "]")));
            }
            Log.Info("bprobe: targets in sight: " + S.Targets.Length);
            BattleSoldier mine = S.Soldiers.FirstOrDefault(s => s.Yours && s.Able);
            BattleSoldier his = S.Soldiers.FirstOrDefault(s => !s.Yours && s.Able);
            BattleProbe.Check("both players have a soldier", mine.Key != 0 && his.Key != 0, "guest " + mine.Key + ", host " + his.Key);
            if (mine.Key == 0) { yield break; }
            int me = mine.Key;

            // ---- a move: the nearest tile the host accepts ----
            BattleSoldier before = Me(me);
            foreach (Address d in BattleOrders.Around)
            {
                before = Me(me);
                BattleRequests.Move(me, before.Floor, before.I + d.i * 4, before.J + d.j * 4);
                foreach (bool b in Answer()) { yield return b; }
                if (BattleRequests.LastResult.Code == BattleCode.Done || BattleRequests.LastResult.Code == BattleCode.Stopped) { break; }
                foreach (bool b in Pause(0.4f)) { yield return b; }
            }
            BattleSoldier after = Me(me);
            BattleProbe.Check("move", BattleRequests.LastResult.Code == BattleCode.Done && (after.I != before.I || after.J != before.J) && after.Time < before.Time,
                BattleRequests.LastResult.Code + ": " + Show(before) + " -> " + Show(after));

            // ---- a turn to look the other way ----
            before = Me(me);
            Address back = BattleOrders.Around[(before.Facing == 255 ? 2 : before.Facing + 2) % 8];
            BattleRequests.Turn(me, before.Floor, before.I + back.i * 2, before.J + back.j * 2);
            foreach (bool b in Answer()) { yield return b; }
            after = Me(me);
            BattleProbe.Check("turn", BattleRequests.LastResult.Code == BattleCode.Done && after.Facing != before.Facing && after.Time < before.Time,
                BattleRequests.LastResult.Code + ": " + Show(before) + " -> " + Show(after));

            // ---- crouch, again, stand ----
            before = Me(me);
            BattleRequests.Crouch(me, true);
            foreach (bool b in Answer()) { yield return b; }
            after = Me(me);
            BattleProbe.Check("crouch", BattleRequests.LastResult.Code == BattleCode.Done && after.Crouched, BattleRequests.LastResult.Code + ": " + Show(before) + " -> " + Show(after));
            BattleRequests.Crouch(me, true);
            foreach (bool b in Answer()) { yield return b; }
            BattleProbe.Check("crouch twice refused", BattleRequests.LastResult.Code == BattleCode.AlreadySo, BattleRequests.LastResult.Code.ToString());

            // ---- a shot at the ground ahead: a fresh soldier with a loaded gun ----
            BattleSoldier gun = S.Soldiers.FirstOrDefault(s => s.Yours && s.Able && s.Key != me && s.Items.Any(i => i.Ammo > 0));
            if (gun.Key == 0) { gun = S.Soldiers.FirstOrDefault(s => s.Yours && s.Able && s.Items.Any(i => i.Ammo > 0)); }
            if (gun.Key == 0) { BattleProbe.Check("shot", false, "no guest soldier has a loaded gun"); }
            else
            {
                BattleItem item = gun.Items.First(i => i.Ammo > 0);
                int cheap = Array.IndexOf(item.Costs, item.Costs.Min());
                for (int n = 0; n < 8; n++)
                {
                    before = Me(gun.Key);
                    Address d = BattleOrders.Around[((before.Facing == 255 ? 0 : before.Facing) + n) % 8];
                    BattleRequests.AttackTile(gun.Key, item.Key, item.Modes[cheap], before.Floor, before.I + d.i * 6, before.J + d.j * 6, true);
                    foreach (bool b in Answer()) { yield return b; }
                    if (BattleRequests.LastResult.Code == BattleCode.Done) { break; }
                    foreach (bool b in Pause(0.4f)) { yield return b; }
                }
                after = Me(gun.Key);
                int was = before.Items.First(i => i.Key == item.Key).Ammo, now = after.Items.First(i => i.Key == item.Key).Ammo;
                BattleProbe.Check("shot with " + item.Name + " " + item.Modes[cheap], BattleRequests.LastResult.Code == BattleCode.Done && now < was && after.Time < before.Time,
                    BattleRequests.LastResult.Code + ": " + Show(before) + " -> " + Show(after) + ", ammo " + was + " -> " + now);

                // ---- reload it ----
                before = after;
                BattleRequests.Reload(gun.Key, item.Key);
                foreach (bool b in Answer()) { yield return b; }
                after = Me(gun.Key);
                if (BattleRequests.LastResult.Code == BattleCode.NoAmmo) { Log.Info("bprobe: note  reload not tried, this soldier carries no spare magazine"); }
                else BattleProbe.Check("reload", BattleRequests.LastResult.Code == BattleCode.Done && after.Items.First(i => i.Key == item.Key).Ammo > now && after.Time <= before.Time,
                    BattleRequests.LastResult.Code + ": " + Show(before) + " -> " + Show(after));
            }

            foreach (bool b in ShootSomeone()) { yield return b; }

            // ---- a throw ----
            BattleSoldier thrower = S.Soldiers.FirstOrDefault(s => s.Yours && s.Able && s.Items.Any(i => i.Ammo < 0 && i.Modes.Length > 0 && i.Costs[0] <= s.Time));
            if (thrower.Key == 0) { Log.Info("bprobe: note  no guest soldier has something to throw"); }
            else
            {
                BattleItem item = thrower.Items.First(i => i.Ammo < 0 && i.Modes.Length > 0);
                for (int n = 0; n < 8; n++)
                {
                    before = Me(thrower.Key);
                    Address d = BattleOrders.Around[((before.Facing == 255 ? 0 : before.Facing) + n) % 8];
                    BattleRequests.AttackTile(thrower.Key, item.Key, item.Modes[0], before.Floor, before.I + d.i * 8, before.J + d.j * 8, true);
                    foreach (bool b in Answer()) { yield return b; }
                    if (BattleRequests.LastResult.Code == BattleCode.Done) { break; }
                    foreach (bool b in Pause(0.4f)) { yield return b; }
                }
                after = Me(thrower.Key);
                BattleProbe.Check("throw " + item.Name + " " + item.Modes[0], BattleRequests.LastResult.Code == BattleCode.Done && after.Time < before.Time,
                    BattleRequests.LastResult.Code + ": " + Show(before) + " -> " + Show(after) + ", items " + before.Items.Length + " -> " + after.Items.Length);
            }

            // ---- orders the host must refuse, sent past the guest's own checks ----
            foreach (bool b in Pause(3f)) { yield return b; }
            string all = string.Join(" | ", S.Soldiers.Select(Show));
            foreach (var bad in Bad(me, his.Key))
            {
                BattleCode got = BattleProbe.Raw(bad.Item3);
                BattleProbe.Check("refused: " + bad.Item1, got == bad.Item2, got + ", expected " + bad.Item2);
                foreach (bool b in Pause(0.7f)) { yield return b; }
            }
            foreach (bool b in Pause(0.6f)) { yield return b; }
            BattleProbe.Check("refused orders changed nothing", all == string.Join(" | ", S.Soldiers.Select(Show)), S.Soldiers.Length + " soldiers compared");

            // ---- a second order while the first still runs, then a flood ----
            BattleSoldier other = S.Soldiers.Where(s => s.Yours && s.Able).OrderByDescending(s => s.Time).First();
            BattleCode first = BattleCode.None;
            foreach (Address d in BattleOrders.Around)
            {
                BattleOrder go = Order(BattleAction.Move, other.Key);
                go.Floor = other.Floor; go.I = other.I + d.i * 2; go.J = other.J + d.j * 2;
                first = BattleProbe.Raw(go);
                if (first == BattleCode.None) { go.Sequence++; BattleProbe.Check("refused: second order at once", BattleProbe.Raw(go) == BattleCode.Busy, "first was " + go.Action); break; }
                foreach (bool b in Pause(0.6f)) { yield return b; }
            }
            foreach (bool b in Pause(6f)) { yield return b; }
            int fast = 0, silent = 0;
            for (int n = 0; n < 60; n++)
            {
                BattleOrder o = Order(BattleAction.Crouch, his.Key);
                o.Sequence += n;
                BattleCode c = BattleProbe.Raw(o);
                if (c == BattleCode.TooFast) { fast++; } else if (c == BattleCode.None) { silent++; }
            }
            BattleProbe.Check("refused: 60 orders in one frame", fast >= 50 && silent == 0, fast + " told to slow down, " + silent + " without an answer");
            foreach (bool b in Pause(3f)) { yield return b; }

            // ---- the host changes who commands whom ----
            BattleOrders.SetOwner(me, false);
            BattleProbe.Check("refused: soldier taken back by the host", BattleProbe.Raw(Order(BattleAction.Stand, me)) == BattleCode.NotYours, "NotYours");
            BattleOrders.SetOwner(me, true);
            foreach (bool b in Pause(1f)) { yield return b; }

            // ---- the turn ends only when both are ready ----
            World w = BattleOrders.BattleWorld();
            int round = S.Round;
            var ui = w.GetSystem<Xenonauts.UI.GroundCombatUIStateSystem>();
            bool ended = ui.TryEndTurn(w, BattleOrders.Player(w));
            foreach (bool b in Pause(2f)) { yield return b; }
            BattleProbe.Check("host alone cannot end the turn", !ended && BattleOrders.PlayersTurn(w) && S.HostReady, "ended=" + ended + " hostReady=" + S.HostReady);
            BattleRequests.Ready(true);
            foreach (bool b in Pause(2f)) { yield return b; }
            BattleProbe.Check("both ready ends the turn", !BattleOrders.PlayersTurn(w), "round " + round + " players turn=" + BattleOrders.PlayersTurn(w));
            BattleCode late = BattleProbe.Raw(Order(BattleAction.Stand, me));
            BattleProbe.Check("refused: order outside the player's turn", late == BattleCode.NotPlayersTurn, late.ToString());
            float asked = Time.realtimeSinceStartup;
            while (!(BattleOrders.PlayersTurn(w) && S.Round > round) && Time.realtimeSinceStartup - asked < 90f) { yield return true; }
            foreach (bool b in Pause(1.5f)) { yield return b; }
            BattleProbe.Check("next round opens for orders", S.Round > round && S.PlayersTurn && !S.HostReady && !S.GuestReady, "round " + S.Round + " after " + (int)(Time.realtimeSinceStartup - asked) + "s");
            BattleOrder stale = Order(BattleAction.Stand, me);
            stale.Round = round;
            BattleCode old = BattleProbe.Raw(stale);
            BattleProbe.Check("refused: order from last round", old == BattleCode.OldTurn, old.ToString());
            foreach (bool b in Pause(1f)) { yield return b; }
            foreach (bool b in OpenDoor(w)) { yield return b; }
        }

        /// <summary>A shot at a unit on the host's target list, by whichever guest soldier has a chance to hit.</summary>
        private static IEnumerable<bool> ShootSomeone()
        {
            if (S.Targets.Length == 0) { Log.Info("bprobe: note  nobody in sight to shoot at"); yield break; }
            BattleTarget t = S.Targets[0];
            string tried = "";
            foreach (int key in S.Soldiers.Where(s => s.Yours && s.Able && s.Items.Any(i => i.Ammo > 0)).Select(s => s.Key).ToList())
            {
                BattleSoldier before = Me(key);
                BattleItem gun = before.Items.First(i => i.Ammo > 0);
                BattleRequests.Attack(key, gun.Key, gun.Modes[Array.IndexOf(gun.Costs, gun.Costs.Min())], t.Key, false);
                foreach (bool b in Answer()) { yield return b; }
                BattleCode code = BattleRequests.LastResult.Code;
                tried += key + "=" + code + " ";
                if (code != BattleCode.Done && code != BattleCode.Stopped) { continue; }
                BattleSoldier after = Me(key);
                int left = after.Items.First(i => i.Key == gun.Key).Ammo;
                BattleProbe.Check("shot at " + t.Name, code == BattleCode.Done && left < gun.Ammo && after.Time < before.Time,
                    code + ": " + Show(before) + " -> " + Show(after) + ", target at " + t.Floor + "," + t.I + "," + t.J);
                yield break;
            }
            Log.Info("bprobe: note  no guest soldier could shoot at " + t.Name + ": " + tried);
        }

        /// <summary>Walks a guest soldier to the nearest door it can reach and opens or closes it.</summary>
        private static IEnumerable<bool> OpenDoor(World w)
        {
            var doors = ((System.Collections.IEnumerable)AccessTools.Field(typeof(DoorSystem), "doors").GetValue(w.GetSystem<DoorSystem>())).Cast<Entity>().ToList();
            var ways = new List<Tuple<int, int, Address, Entity>>();
            foreach (Entity door in doors)
            {
                foreach (Address a in door.Footprint().value)
                {
                    for (int i = a.i - 1; i <= a.i + 1; i++)
                    {
                        for (int j = a.j - 1; j <= a.j + 1; j++)
                        {
                            if (i < 1 || j < 1 || i % 2 == 0 || j % 2 == 0) { continue; } // tile centres are odd
                            foreach (BattleSoldier s in S.Soldiers.Where(x => x.Yours && x.Able && x.Floor == a.floor))
                            {
                                ways.Add(Tuple.Create(Math.Abs(s.I - i) + Math.Abs(s.J - j), s.Key, new Address(a.floor, i, j), door));
                            }
                        }
                    }
                }
            }
            string tried = "";
            foreach (var way in ways.OrderBy(x => x.Item1).Take(10))
            {
                BattleSoldier s = Me(way.Item2);
                Address to = way.Item3;
                if (s.I != to.i || s.J != to.j)
                {
                    BattleRequests.Move(s.Key, to.floor, to.i, to.j);
                    foreach (bool b in Answer()) { yield return b; }
                    tried += BattleRequests.LastResult.Code + " ";
                    if (BattleRequests.LastResult.Code != BattleCode.Done) { continue; }
                }
                bool open = way.Item4.DoorState().IsInOpenState();
                BattleSoldier before = Me(s.Key);
                BattleRequests.Use(s.Key, to.floor, to.i, to.j);
                foreach (bool b in Answer()) { yield return b; }
                bool now = way.Item4.DoorState().IsInOpenState();
                BattleProbe.Check("door", BattleRequests.LastResult.Code == BattleCode.Done && now != open,
                    BattleRequests.LastResult.Code + ": open " + open + " -> " + now + ", " + Show(before) + " -> " + Show(Me(s.Key)));
                yield break;
            }
            Log.Info("bprobe: note  no door tried, " + doors.Count + " doors on the map, nearest ways: " + tried);
        }

        /// <summary>A real guest over the real connection: move, turn, shoot, one bad order, ready.</summary>
        internal static IEnumerable<bool> RunGuest()
        {
            while (S == null || !S.PlayersTurn) { yield return true; }
            BattleSoldier mine = S.Soldiers.FirstOrDefault(s => s.Yours && s.Able && s.Items.Any(i => i.Ammo > 0));
            BattleProbe.Check("the guest has a soldier with a gun", mine.Key != 0, S.Soldiers.Length + " soldiers, " + S.Targets.Length + " targets");
            if (mine.Key == 0) { yield break; }
            int me = mine.Key;
            BattleSoldier before = mine, after = mine;
            foreach (Address d in BattleOrders.Around)
            {
                before = Me(me);
                BattleRequests.Move(me, before.Floor, before.I + d.i * 4, before.J + d.j * 4);
                foreach (bool b in Answer()) { yield return b; }
                after = Me(me);
                if (BattleRequests.LastResult != null && BattleRequests.LastResult.Code == BattleCode.Done) { break; }
            }
            BattleProbe.Check("move over the connection", BattleRequests.LastResult.Code == BattleCode.Done && (after.I != before.I || after.J != before.J) && after.Time < before.Time, Show(before) + " -> " + Show(after));
            before = after;
            Address back = BattleOrders.Around[(before.Facing == 255 ? 2 : before.Facing + 2) % 8];
            BattleRequests.Turn(me, before.Floor, before.I + back.i * 2, before.J + back.j * 2);
            foreach (bool b in Answer()) { yield return b; }
            after = Me(me);
            BattleProbe.Check("turn over the connection", BattleRequests.LastResult.Code == BattleCode.Done && after.Facing != before.Facing && after.Time < before.Time, BattleRequests.LastResult.Code + ": " + Show(before) + " -> " + Show(after));
            BattleItem item = after.Items.First(i => i.Ammo > 0);
            int cheap = Array.IndexOf(item.Costs, item.Costs.Min());
            for (int n = 0; n < 8; n++)
            {
                before = Me(me);
                Address d = BattleOrders.Around[((before.Facing == 255 ? 0 : before.Facing) + n) % 8];
                BattleRequests.AttackTile(me, item.Key, item.Modes[cheap], before.Floor, before.I + d.i * 6, before.J + d.j * 6, true);
                foreach (bool b in Answer()) { yield return b; }
                if (BattleRequests.LastResult.Code == BattleCode.Done) { break; }
            }
            after = Me(me);
            int was = before.Items.First(i => i.Key == item.Key).Ammo, left = after.Items.First(i => i.Key == item.Key).Ammo;
            BattleProbe.Check("shot over the connection", BattleRequests.LastResult.Code == BattleCode.Done && left < was && after.Time < before.Time, Show(before) + " -> " + Show(after) + ", ammo " + was + " -> " + left);
            BattleRequests.Crouch(S.Soldiers.First(s => !s.Yours).Key, true);
            foreach (bool b in Answer()) { yield return b; }
            BattleProbe.Check("refused over the connection: the host's soldier", BattleRequests.LastResult.Code == BattleCode.NotYours, BattleRequests.LastResult.Code.ToString());
            int round = S.Round;
            BattleRequests.Ready(true);
            float asked = Time.realtimeSinceStartup;
            while (!(S.Round > round && S.PlayersTurn) && Time.realtimeSinceStartup - asked < 120f) { yield return true; }
            BattleProbe.Check("the next round reached the guest", S.Round > round, "round " + round + " -> " + S.Round);
        }

        /// <summary>The host's side of the same: ends the turn once the guest is ready.</summary>
        internal static IEnumerable<bool> RunHost()
        {
            World w = BattleOrders.BattleWorld();
            int round = BattleOrders.Round(w);
            float asked = Time.realtimeSinceStartup;
            while (BattleOrders.View == null || !BattleOrders.View.GuestReady)
            {
                if (Time.realtimeSinceStartup - asked > 150f) { BattleProbe.Check("the guest got ready", false, "waited 150 s"); yield break; }
                yield return true;
            }
            bool ended = w.GetSystem<Xenonauts.UI.GroundCombatUIStateSystem>().TryEndTurn(w, BattleOrders.Player(w));
            BattleProbe.Check("the host's click ends the turn the guest is ready for", ended, "round " + round);
            while (BattleOrders.Round(w) == round || !BattleOrders.PlayersTurn(w)) { yield return true; }
            foreach (bool b in Pause(6f)) { yield return b; }
        }

        private static IEnumerable<Tuple<string, BattleCode, BattleOrder>> Bad(int me, int his)
        {
            BattleOrder o = Order(BattleAction.Crouch, his);
            yield return Tuple.Create("the host's soldier", BattleCode.NotYours, o);
            o = Order(BattleAction.Stand, 999999);
            yield return Tuple.Create("a soldier who does not exist", BattleCode.NotYours, o);
            o = Order(BattleAction.Stand, me); o.Epoch = Guid.NewGuid();
            yield return Tuple.Create("another battle", BattleCode.OldBattle, o);
            o = Order(BattleAction.Stand, me); o.Sequence = S.LastSequence;
            yield return Tuple.Create("a used number", BattleCode.Repeated, o);
            o = Order((BattleAction)77, me);
            yield return Tuple.Create("an unknown action", BattleCode.BadOrder, o);
            o = Order(BattleAction.Move, me); o.I = -5; o.J = 100000;
            yield return Tuple.Create("a tile off the scale", BattleCode.BadOrder, o);
            o = Order(BattleAction.Move, me); o.I = 2000; o.J = 2000;
            yield return Tuple.Create("a tile off the map", BattleCode.NoPath, o);
            BattleSoldier s = Me(me);
            o = Order(BattleAction.Move, me); o.Floor = s.Floor; o.I = s.I; o.J = s.J;
            yield return Tuple.Create("a move to where it stands", BattleCode.AlreadySo, o);
            o = Order(BattleAction.Attack, me); o.Mode = "made up"; o.Target = his;
            yield return Tuple.Create("a made-up fire mode", BattleCode.NoSuchMode, o);
            if (s.Items.Length > 0 && s.Items[0].Modes.Length > 0)
            {
                o = Order(BattleAction.Attack, me); o.Mode = s.Items[0].Modes[0]; o.Item = s.Items[0].Key; o.Target = 888888;
                yield return Tuple.Create("a target the host never named", BattleCode.NoTarget, o);
                o = Order(BattleAction.Attack, me); o.Mode = s.Items[0].Modes[0]; o.Item = s.Items[0].Key; o.Target = his;
                yield return Tuple.Create("shooting a friend by slip", BattleCode.NoTarget, o);
            }
            BattleSoldier h = Me(his);
            if (h.Items.Length > 0 && h.Items[0].Modes.Length > 0)
            {
                o = Order(BattleAction.Attack, me); o.Mode = h.Items[0].Modes[0]; o.Item = h.Items[0].Key; o.Floor = s.Floor; o.I = s.I + 2; o.J = s.J;
                yield return Tuple.Create("another soldier's gun", BattleCode.NoSuchMode, o);
            }
        }
    }
}
#endif
