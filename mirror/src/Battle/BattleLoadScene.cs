#if X2COOP_PROBES
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Artitas;
using Code.Screens.Common.Systems;
using Common.Boards;
using Common.Content;
using Common.Content.DataStructures;
using Common.Content.Descriptors;
using Common.FSM.Events;
using Common.Mechanics.Factions;
using Common.Systems;
using HarmonyLib;
using UnityEngine;
using X2Coop.Mirror;
using X2Coop.Net;
using X2Coop.Probes;
using X2Coop.Replication;
using X2Coop.Session;
using X2Coop.Social;
using Xenonauts;
using Xenonauts.Common.Events;
using Xenonauts.Common.UI.Components;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Animation.Acts;
using Xenonauts.GroundCombat.Systems;
using Xenonauts.GroundCombat.UI;
using Xenonauts.GroundCombat.UI.Elements;
using Xenonauts.GroundCombat.UI.Fragments;
using Xenonauts.GroundCombat.Utils;
using Xenonauts.UI;

namespace X2Coop.Battle
{
    /// <summary>
    /// Probe builds only.
    ///   -x2coop.battleClicks=22   "bload", on both PCs: the host loads a save of the battle the guest is in.
    ///     1  the host saves in the game's save menu, gives an order and loads that save in the game's load menu. The guest
    ///        does nothing and has to be in the loaded battle, with the soldiers, places and commands of the save
    ///     2  the host loads it again, and the guest quits to its main menu while the host has no battle. It stays there,
    ///        the host reads it in F6 and plays and ends the turn alone
    ///     3  the guest presses "Reload map" and is in the battle again
    /// Lines are "bload-part-step: ok ..." or "... WRONG expected ..., got ...". Each part has its own time, and one that
    /// fails leaves the next ones their turn. The save is deleted at the end; only files with the test's name are touched.
    /// Words, waiting and chat lines as in BattleFixScenes.
    /// </summary>
    internal static partial class BattleClickScript
    {
        private const string LoadTest = "bload", SaveName = "x2coop_bload_test";
        private const int LoadPlan = 22;

        private static string _save;                               // the file the host's save menu wrote
        private static List<string> _saved = new List<string>();   // the soldiers at that moment, on either PC
        private static int _savedRound;

        // ---- both ----

        /// <summary>What the next lines are about.</summary>
        private static void Now(string step) { _test = LoadTest + "-" + step; }

        /// <summary>One part: its own time limit, and whatever goes wrong in it, the next part comes.</summary>
        private static IEnumerable<bool> Guarded(string part, float limit, IEnumerable<bool> steps)
        {
            float whole = _until;
            _until = Mathf.Min(whole, Time.realtimeSinceStartup + limit);
            Now(part);
            using (IEnumerator<bool> step = steps.GetEnumerator())
            {
                while (true)
                {
                    bool more;
                    try { more = step.MoveNext(); }
                    catch (Exception ex)
                    {
                        Log.Exception(_test, ex);
                        Judge("every step to run", false, ex.GetType().Name + ": " + ex.Message);
                        more = false;
                    }
                    if (!more) { break; }
                    yield return true;
                }
            }
            _until = whole;
            _test = LoadTest;
        }

        /// <summary>One line for each soldier. Keys and numbers are new after a load; hit points are the test's own.</summary>
        private static List<string> Lines(BattleSquadMsg list)
        {
            return list == null ? new List<string>() : list.Soldiers.Select(s => s.Name + " at " + s.Floor + "," + s.I + "," + s.J + " facing " + s.Facing
                + " tu " + s.Time + (s.Crouched ? " crouched" : string.Empty) + (s.Yours ? " guest's" : " host's")).OrderBy(x => x, StringComparer.Ordinal).ToList();
        }

        private static bool Same(List<string> a, List<string> b) { return a.Count > 0 && a.SequenceEqual(b); }

        private static string Differs(List<string> was, List<string> now)
        {
            string gone = string.Join(" / ", was.Except(now).Take(3)), other = string.Join(" / ", now.Except(was).Take(3));
            return was.Count + " saved, " + now.Count + " now" + (gone.Length + other.Length == 0 ? ", all the same" : ", saved: " + gone + ", now: " + other);
        }

        // ---- host: the game's own menus ----

        private static bool OfTest(string file)
        {
            return file == _save || System.IO.Path.GetFileName(file).IndexOf(SaveName, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static IEnumerable<bool> OpenMenu<T>(World w, string click, GroundCombatUIState page) where T : UnityEngine.Object
        {
            Do("pause menu", () => w.QueueTrigger(GroundCombatUITrigger.Pause));
            foreach (bool b in Till(() => PartOf<PauseMenuElement>(w) != null && HostUi(w) == GroundCombatUIState.PauseMenu, 5f)) { yield return b; }
            MenuClick<PauseMenuElement>(w, click);
            foreach (bool b in Till(() => PartOf<T>(w) != null && HostUi(w) == page, 5f)) { yield return b; }
        }

        /// <summary>Pause, Save, a name, Save. If that writes nothing the save is made without the menu, so the loads can still be tried.</summary>
        private static IEnumerable<bool> SaveBattle(World w)
        {
            List<string> before = SafetyProbe.Files();
            Func<bool> written = () => (_save = SafetyProbe.Files().Except(before).FirstOrDefault(OfTest)) != null;
            Toasts.Clear();
            foreach (bool b in OpenMenu<GCSaveMenuElement>(w, "MoveToSaveMenu", GroundCombatUIState.SaveMenu)) { yield return b; }
            foreach (bool b in Till(() => false, 1f)) { yield return b; }
            string page = HostUi(w).ToString();
            Do("name of the save", () => Traverse.Create(AccessTools.Field(typeof(GCSaveMenuElement), "fileNameInputField").GetValue(PartOf<GCSaveMenuElement>(w))).Property("text").SetValue(SaveName));
            yield return true;
            MenuClick<GCSaveMenuElement>(w, "SaveSaveGameFirstPass");
            foreach (bool b in Till(written, 10f)) { yield return b; }
            Judge("the game's save menu to write the shared battle under the name typed", _save != null,
                "page " + page + ", file " + (_save == null ? "none" : System.IO.Path.GetFileName(_save)) + (Toasts.Count == 0 ? string.Empty : ", told: " + string.Join(" / ", Toasts)));
            for (int n = 0; n < 4 && HostUi(w) != GroundCombatUIState.PlayerControl; n++)
            {
                Do("back", () => w.QueueTrigger(GroundCombatUITrigger.Return));
                foreach (bool b in Till(() => HostUi(w) == GroundCombatUIState.PlayerControl, 1f)) { yield return b; }
            }
            if (_save != null) { yield break; }
            Do("save without the menu", () =>
            {
                var group = XenonautsConstants.SaveGameGroups.USER
                    .Suffix(new SaveGameGroup.StringInformationSegment(SaveGameGroup.InformationSegment.InformationType.Identity
                        | SaveGameGroup.InformationSegment.InformationType.Display, SaveName))
                    .Suffix(new SaveGameGroup.GameScreensInformationSegment(SaveGameGroup.InformationSegment.InformationType.None, GameScreens.GroundCombat));
                w.HandleEvent(new SaveGameRequest(SaveName, group, DateTime.Now));
                w.HandleEvent(new ProcessSaveGameRequestsCommand());
            });
            foreach (bool b in Till(written, 10f)) { yield return b; }
            Tell("saved without the menu: " + (_save == null ? "no file either" : System.IO.Path.GetFileName(_save)));
        }

        private static bool _leftMeanwhile; // the guest's leaving was counted while the host had no battle

        /// <summary>Pause, Load, a click on the save, Load. Goes on when the host can play again.</summary>
        private static IEnumerable<bool> LoadBattle(string part)
        {
            World old = BattleOrders.BattleWorld();
            _leftMeanwhile = false;
            Func<bool> begun = () => Screens.IsTransitioning || !ReferenceEquals(BattleOrders.BattleWorld(), old);
            Func<bool> back = () =>
            {
                World w = BattleOrders.BattleWorld();
                return w != null && !ReferenceEquals(w, old) && !Screens.IsTransitioning && BattleOrders.PlayersTurn(w);
            };
            bool row = false, menu = false;
            if (old != null && _save != null)
            {
                foreach (bool b in OpenMenu<GCLoadMenuElement>(old, "MoveToLoadMenu", GroundCombatUIState.LoadMenu)) { yield return b; }
                foreach (bool b in Till(() => MapxProbe.Row(_save) != null, 10f)) { yield return b; } // the list fills bit by bit
                foreach (bool b in Till(() => false, 1f)) { yield return b; }
                LoadSaveGameRowController line = MapxProbe.Row(_save);
                row = line != null;
                if (row)
                {
                    Do("click on the save", () => AccessTools.Method(typeof(GCLoadMenuElement), "SetSelectedSaveGameRow").Invoke(PartOf<GCLoadMenuElement>(old), new object[] { line }));
                    foreach (bool b in Till(() => false, 1.5f)) { yield return b; }
                    DialogSystem box = old.GetSystem<DialogSystem>();
                    MenuClick<GCLoadMenuElement>(old, "OnLoad");
                    foreach (bool b in Till(() => begun() || box.Active, 3f)) { yield return b; }
                    if (!begun() && box.Active)
                    {
                        Tell("the game asks before it loads, the answer is yes");
                        Yes(box);
                        foreach (bool b in Till(begun, 3f)) { yield return b; }
                    }
                    menu = begun();
                }
                if (!menu)
                {
                    Do("load without the menu", () => SaveGameSystem.LoadGame(new FileDescriptor(_save, typeof(SaveGame)), false));
                    foreach (bool b in Till(begun, 5f)) { yield return b; }
                }
            }
            float from = Time.realtimeSinceStartup;
            if (begun())
            {
                foreach (bool b in Till(() =>
                {
                    if (BattleWatch.Left && BattleWatch.Current == null) { _leftMeanwhile = true; }
                    BattleProbe.Accept();
                    return back();
                }, 90f)) { yield return b; }
            }
            Now(part + "-load");
            Judge("the game's load menu to bring the host back into the saved battle, on its turn", menu && back(),
                "save in the list=" + row + ", loaded with the menu=" + menu + ", back=" + back() + " after " + (int)(Time.realtimeSinceStartup - from) + "s, " + Place());
            foreach (bool b in Till(() => BattleOrders.View != null, 15f)) { yield return b; }
        }

        /// <summary>Also when a part before it failed. What the game does not delete goes with the file system.</summary>
        private static void DeleteSave()
        {
            List<string> files = SafetyProbe.Files().Where(OfTest).ToList();
            foreach (string f in files) { Do("delete the save", () => AssetReference.ContentManager.Delete(new FileDescriptor(f, typeof(SaveGame)))); }
            List<string> left = SafetyProbe.Files().Where(OfTest).ToList();
            Now("end-delete");
            Judge("no save of the test to be left", left.Count == 0, files.Count + " deleted, " + left.Count + " left");
            foreach (string f in left) { Do("delete the file", () => File.Delete(f)); }
            _test = LoadTest;
        }

        // ---- host ----

        private static List<Entity> Fighters(World w) { return BattleOrders.Player(w).Controlling().Where(e => e.IsCombatantConsciousOnBoard()).OrderBy(e => e.ID).ToList(); }

        private static IEnumerable<bool> HostLoads()
        {
            Listen();
            foreach (bool b in Guarded("0-start", 60f, HostStarts())) { yield return b; }
            foreach (bool b in Guarded("1-save", 150f, HostFirstLoad())) { yield return b; }
            foreach (bool b in Say("load again")) { yield return b; }
            foreach (bool b in Guarded("2-load", 210f, HostSecondLoad())) { yield return b; }
            foreach (bool b in Say("come back")) { yield return b; }
            foreach (bool b in Guarded("3-back", 100f, HostTakesBack())) { yield return b; }
            DeleteSave();
        }

        private static IEnumerable<bool> HostStarts()
        {
            World w = BattleOrders.BattleWorld();
            foreach (bool b in Till(() => BattleOrders.View != null && PartOf<GCTurnControlFragment>(w) != null, 15f)) { yield return b; }
            List<Entity> men = Fighters(w);
            // Before the save, so every loaded battle has it too: nobody dies, and three far aliens make a short turn.
            foreach (Entity e in men) { e.AddHitPoints(0f, 400f, 400f); }
            List<Entity> aliens = w.GetPlayer(XenonautsConstants.Players.ALIEN).Controlling().Where(e => e.IsCombatantConsciousOnBoard())
                .OrderByDescending(e => men.Min(m => (m.Address().value.position - e.Address().value.position).sqrMagnitude)).ToList();
            foreach (Entity e in aliens.Take(3)) { e.AddHitPoints(0f, 400f, 400f); }
            foreach (Entity e in aliens.Skip(3)) { e.HitPointsToMinimum(); foreach (bool b in Till(() => false, 0.3f)) { yield return b; } }
            var acts = w.GetSystem<ActionSystem>();
            foreach (bool b in Till(() => !acts.IsBusy && acts.IsEmpty, 12f)) { yield return b; }
            foreach (bool b in Say("begin")) { yield return b; }
            foreach (bool b in Till(() => Heard("ready"), 25f)) { yield return b; }
            int his = men.Count(BattleOrders.GuestCommands);
            Judge("the host and the guest to have soldiers each in a battle both see", Heard("ready") && his > 0 && his < men.Count && BattleWatch.Open,
                his + " of " + men.Count + " are the guest's, guest ready=" + Heard("ready") + ", " + aliens.Count + " aliens, " + Here(w));
        }

        private static IEnumerable<bool> HostFirstLoad()
        {
            World w = BattleOrders.BattleWorld();
            foreach (bool b in SaveBattle(w)) { yield return b; }
            foreach (bool b in Till(() => false, 0.7f)) { yield return b; } // the list goes out twice a second
            _saved = Lines(BattleOrders.View);
            _savedRound = BattleOrders.Round(w);
            foreach (bool b in Say("saved")) { yield return b; }
            foreach (bool b in Till(() => Heard("noted"), 20f)) { yield return b; }

            Now("1-order");
            Entity own = Fighters(w).First(e => !BattleOrders.GuestCommands(e) && e.GCCombatantMeta().CanCrouch());
            var saw = new List<string>();
            foreach (bool b in HostCrouches(w, own, saw)) { yield return b; }
            foreach (bool b in Till(() => !Same(_saved, Lines(BattleOrders.View)), 3f)) { yield return b; }
            Judge("the battle to go on after the save", saw.Contains("done") && !Same(_saved, Lines(BattleOrders.View)), saw[0]);

            foreach (bool b in Say("loading the save")) { yield return b; }
            foreach (bool b in LoadBattle("1")) { yield return b; }
            w = BattleOrders.BattleWorld();
            BattleSquadMsg first = BattleOrders.View;
            Now("1-squad");
            Judge("the loaded battle to have the soldiers, places and commands of the save, without the order given after it",
                Same(_saved, Lines(first)) && BattleOrders.Round(w) == _savedRound, Differs(_saved, Lines(first)) + ", round " + _savedRound + " -> " + BattleOrders.Round(w));
            foreach (bool b in Till(() => Heard("through with the loaded battle"), 90f)) { yield return b; }
            foreach (bool b in Till(() => false, 0.7f)) { yield return b; }
            Now("1-guest");
            List<string> obeyed = first == null || BattleOrders.View == null ? new List<string>() : first.Soldiers
                .Where(s => s.Yours && BattleOrders.View.Soldiers.Any(n => n.Key == s.Key && n.Crouched != s.Crouched)).Select(s => s.Name).ToList();
            Judge("the guest to be in the loaded battle and one of its soldiers to have done what it ordered", BattleWatch.Open && !BattleWatch.Blind && obeyed.Count == 1,
                "obeyed: " + (obeyed.Count == 0 ? "nobody" : string.Join(", ", obeyed)) + ", open=" + BattleWatch.Open + ", " + Here(w));
        }

        private static IEnumerable<bool> HostSecondLoad()
        {
            foreach (bool b in LoadBattle("2")) { yield return b; }
            World w = BattleOrders.BattleWorld();
            Now("2-left");
            Judge("the guest to count as having left, from a moment when the host had no battle", _leftMeanwhile && BattleWatch.Left && BattleWatch.Blind && SocialLink.Peer >= 0,
                "left during the load=" + _leftMeanwhile + ", connected=" + (SocialLink.Peer >= 0) + ", " + Here(w));
            Now("2-reads");
            const string alone = "Your friend is not in this battle.";
            foreach (bool b in Till(() => Reads(alone), 3f)) { yield return b; }
            Judge("F6 to tell the host that the friend is out", Reads(alone), "\"" + UI.CoopPanel.TitleNow + "\"");
            Tell("a line over the battle says so too=" + (Shown(w, BattleWords.Alone(true, true)) || Shown(w, BattleWords.Alone(false, true))));
            foreach (bool b in Till(() => false, 5f)) { yield return b; }
            Now("2-nocopy");
            Judge("no copy to go to a guest who left", BattleWatch.Blind && !BattleWatch.Asked && !MirrorState.HostJoinFreeze && BattleWatch.Ready(w), Here(w) + ", could be sent=" + BattleWatch.Ready(w));

            Now("2-order");
            List<Entity> men = Fighters(w);
            Entity his = men.FirstOrDefault(e => _saved.Any(l => l.StartsWith(Name(e) + " at ", StringComparison.Ordinal) && l.EndsWith(" guest's", StringComparison.Ordinal)) && e.GCCombatantMeta().CanCrouch());
            var saw = new List<string>();
            if (his != null) { foreach (bool b in HostCrouches(w, his, saw)) { yield return b; } }
            Judge("a soldier the guest had commanded to take the host's order", saw.Contains("done") && !men.Any(BattleOrders.GuestCommands),
                (saw.Count == 0 ? "none of them found" : saw[0]) + ", commanded by the guest: " + men.Count(BattleOrders.GuestCommands));

            Now("2-turn");
            int round = BattleOrders.Round(w), ends = _ends;
            for (int n = 0; n < 6 && _ends == ends; n++) { EndTurnButton(w, true); foreach (bool b in Till(() => _ends > ends, 0.5f)) { yield return b; } }
            Judge("End turn not to wait for a guest who left", _ends == ends + 1, "turns ended " + (_ends - ends) + ", " + Here(w));
            if (_ends == ends) { BattleOrders.HostReady(false); yield break; }
            foreach (bool b in Till(() => BattleOrders.Round(w) > round && BattleOrders.PlayersTurn(w), 130f)) { yield return b; }
            Now("2-round");
            Judge("the host's next turn to come", BattleOrders.Round(w) == round + 1 && BattleOrders.PlayersTurn(w) && BattleWatch.Blind, Here(w));
        }

        private static IEnumerable<bool> HostTakesBack()
        {
            World w = BattleOrders.BattleWorld();
            foreach (bool b in Till(() => Heard("back in the battle"), 95f)) { yield return b; }
            Judge("the guest to be back in the battle after Reload map", Heard("back in the battle") && !BattleWatch.Blind && !BattleWatch.Left && BattleWatch.Open, Here(w));
            Now("3-squad");
            int had = _saved.Count(l => l.EndsWith(" guest's", StringComparison.Ordinal)), has = Fighters(w).Count(BattleOrders.GuestCommands);
            Judge("its soldiers to be its own again", had > 0 && has == had, has + " of " + had);
        }

        // ---- guest ----

        /// <summary>The soldiers whom the guest's own battle shows otherwise than the host's list.</summary>
        private static List<string> NotAsListed()
        {
            var off = new List<string>();
            foreach (BattleSoldier s in S.Soldiers)
            {
                Entity e = BattleClicks.Local(W, s.Id);
                if (e == null || !e.HasAddress()) { off.Add(s.Name + " is missing"); continue; }
                Address at = e.Address().value;
                string here = Show(new BattleSoldier
                {
                    Floor = at.floor, I = at.i, J = at.j, Facing = BattleOrders.Facing(e), Time = (int)e.TimeUnits().Value,
                    Health = (int)e.HitPoints().Value, Crouched = CrouchAct.IsCrouching(e),
                });
                if (here != Show(s)) { off.Add(s.Name + ": list " + Show(s) + ", here " + here); }
            }
            return off;
        }

        private static IEnumerable<bool> GuestLoads()
        {
            foreach (bool b in Till(() => Playing && Heard("begin"), 250f)) { yield return b; }
            _until = Time.realtimeSinceStartup + 540f;
            Now("0-start");
            Judge("the guest to command soldiers in the battle", First() != 0 && Heard("begin"), "watching=" + BattleMirror.Watching + ", " + State());
            foreach (bool b in Say("ready")) { yield return b; }
            foreach (bool b in Guarded("1-follow", 190f, GuestFollows())) { yield return b; }
            foreach (bool b in Say("through with the loaded battle")) { yield return b; }
            foreach (bool b in Guarded("2-quit", 260f, GuestLeaves())) { yield return b; }
            foreach (bool b in Guarded("3-back", 95f, GuestComesBack())) { yield return b; }
            _test = LoadTest;
        }

        private static IEnumerable<bool> GuestFollows()
        {
            foreach (bool b in Till(() => Heard("saved"), 60f)) { yield return b; }
            foreach (bool b in Till(() => false, 0.7f)) { yield return b; }
            _saved = Lines(S);
            _savedRound = S == null ? -1 : S.Round;
            Guid list = S == null ? Guid.Empty : S.Epoch;
            World old = W;
            foreach (bool b in Say("noted")) { yield return b; }
            foreach (bool b in Till(() => Heard("loading the save"), 45f)) { yield return b; }

            // Nothing is pressed from here on. "load again" means that the host has given this part up.
            var read = new List<string>();
            Func<bool> there = () => Playing && !ReferenceEquals(W, old) && S.Epoch != list;
            foreach (bool b in Till(() =>
            {
                string title = UI.CoopPanel.TitleNow ?? string.Empty;
                if (title.IndexOf('%') < 0 && !read.Contains(title)) { read.Add(title); }
                return there() || Heard("load again");
            }, 120f)) { yield return b; }
            foreach (bool b in Till(() => Reads(Follows), 3f)) { yield return b; }
            Tell("F6 read meanwhile: " + string.Join(" / ", read));
            bool came = there();
            Judge("the guest to be brought into the loaded battle by itself", came && Reads(Follows) && S.Round == _savedRound, "new battle=" + came + ", " + Place() + ", " + State());
            if (!came) { yield break; }

            foreach (bool b in Till(() => Same(_saved, Lines(S)) && NotAsListed().Count == 0, 5f)) { yield return b; }
            Now("1-squad");
            Judge("the host's list to have the soldiers, places and commands of the save", Same(_saved, Lines(S)), Differs(_saved, Lines(S)));
            Now("1-copy");
            List<string> off = NotAsListed();
            Judge("the guest's own battle to show them as the list has them", off.Count == 0, off.Count == 0 ? S.Soldiers.Length + " soldiers" : string.Join(" / ", off.Take(3)));
            Now("1-order");
            int who = First();
            if (who == 0) { Judge("a soldier of the guest who can act in the loaded battle", false, "nobody, " + State()); yield break; }
            foreach (bool b in GuestOrders(who, "in the loaded battle")) { yield return b; }
            foreach (bool b in Till(() => NotAsListed().Count == 0, 5f)) { yield return b; }
            Now("1-shown");
            off = NotAsListed();
            Judge("the guest's own battle to show the order carried out", off.Count == 0, off.Count == 0 ? Show(Me(who)) : string.Join(" / ", off.Take(3)));
        }

        private static IEnumerable<bool> GuestLeaves()
        {
            foreach (bool b in Till(() => Heard("load again"), 60f)) { yield return b; }
            // The host closes its battle some seconds before it has the next one: now is the moment.
            foreach (bool b in Till(() => StateApplier.HostLeft, 45f)) { yield return b; }
            Tell("the host's battle is closed=" + StateApplier.HostLeft + ", " + Place());
            foreach (bool b in QuitToMenu("after it quit while the host loads")) { yield return b; }
            foreach (bool b in Till(() => Heard("come back"), 230f)) { yield return b; }
            Now("2-stay");
            Judge("the loaded battle not to pull the guest out of its main menu", Heard("come back") && AtMenu && MirrorState.Mode == MirrorMode.Detached, Place());
        }

        private static IEnumerable<bool> GuestComesBack()
        {
            Do("reload map", () => AccessTools.Method(typeof(UI.CoopPanel), "OnReloadClicked").Invoke(null, null));
            foreach (bool b in Till(() => Playing && Reads(Follows), 80f)) { yield return b; }
            Judge("Reload map to bring the guest into the battle again, a round later", Playing && Reads(Follows) && S.Round == _savedRound + 1, Place() + ", " + State());
            Now("3-order");
            int who = Playing ? First() : 0;
            if (who == 0) { Judge("a soldier of the guest who can act after coming back", false, "nobody, " + State()); yield break; }
            foreach (bool b in GuestOrders(who, "after coming back")) { yield return b; }
            foreach (bool b in Say("back in the battle")) { yield return b; }
        }
    }
}
#endif
