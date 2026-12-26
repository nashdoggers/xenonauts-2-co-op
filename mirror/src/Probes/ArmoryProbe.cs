#if X2COOP_PROBES
// Xenonauts 2 Co-op: Nash Doggers. Test builds only.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Artitas;
using Common.DataStructures;
using Common.FSM.Events;
using Common.Mechanics.Factions;
using Common.UI.DataStructures;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using X2Coop.Mirror;
using X2Coop.Replication;
using X2Coop.Session;
using Xenonauts;
using Xenonauts.Common.Components;
using Xenonauts.Common.Components.Item;
using Xenonauts.Strategy;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Systems;
using Xenonauts.Strategy.UI;

namespace X2Coop.Probes
{
    /// <summary>
    /// Two hidden games: the guest has the Armory open while the host sells a dropship it shows, or dismisses a soldier it
    /// lists. The guest's next click then closed his game. Probe builds only. -x2coop.armory=1 on both sides, and on the host
    /// -x2coop.hashOnReadyMs=0 -x2coop.hashResumeSpeed=0, so that no story comes up in between.
    /// The guest plays the script and asks the host for one thing at a time, by small files next to the two game folders.
    ///
    /// The parts, each with its own freshly opened Armory:
    ///   crew-*        the page of a soldier on board is open. The game redraws that page by itself, so the Armory usually
    ///                 opens again without a click; the clicks after it must work as always
    ///   sold-CLICK    a dropship without a crew is sold. Nothing redraws, so CLICK is the first thing on the old lists
    ///   dismissed-*   the game's own dismissal. A soldier goes back to those for hire and lives on, so the lists may stay
    ///                 as they are; the clicks must do no harm
    ///   gone-CLICK    a soldier who is deleted, as the game does with a machine that is sold. "page": it was his own page
    ///   last          the only dropship left is sold: no tabs, and the game then lists everybody at the base
    ///
    /// Every check writes "armory-NAME: ok ..." or "armory-NAME: WRONG expected ... got ...", the last line of a side is
    /// "armory: end ok=N wrong=N"; good is ok=28 wrong=0 on the host and ok=24 wrong=0 on the guest. A game that gives up because
    /// of an exception says so in "armory-closed: WRONG" and still writes its end line, and so does the other side then.
    /// (A click this script makes itself throws into the script instead: the check of that click then names the exception,
    /// and the parts after it still run.) It takes about four minutes with both games there; give it seven, because parts
    /// that go wrong wait longer. After five minutes the guest begins no more parts and says so in "armory-time: WRONG".
    ///
    /// What to take out of the mod to see a check fail, in the last block of GuestScreens.Apply:
    ///   crew-*                      the line with SeatsPrefix, or the name SetTargetSlot
    ///   sold-soldier                the name SetTargetActor
    ///   sold-tab                    the name SetTargetActor and the line with ArmoryTabPrefix: either one is enough to catch the click
    ///   sold-seat                   the name SetTargetSlot
    ///   sold-double, gone-double    the name of the double click, b__72_18
    ///   sold-next, sold-previous    the names NextSoldier and PreviousSoldier
    ///   sold-right, gone-right      the name of the right click, b__72_6
    ///   gone-*                      ArmoryGone: its last line returns null
    /// </summary>
    internal static class ArmoryProbe
    {
        private static readonly bool On = DebugSettings.GetInt("armory", 0) != 0;
        private static readonly bool IsHost = Environment.GetCommandLineArgs().Contains("-x2coop-host");
        private static readonly Stack<IEnumerator> Running = new Stack<IEnumerator>();
        private static float _wakeAt, _lookAt;
        private static int _ok, _wrong, _asked;
        private static bool _began, _met, _over, _ended;
        private static string _dir, _answer, _part = "start";

        private static float Now { get { return Time.realtimeSinceStartup; } }

        internal static void Tick(Runtime.Runner runner)
        {
            if (!On || runner == null || (runner.Transport == null && !_began) || Log.FilePath == null) { return; }
            try
            {
                if (!_began)
                {
                    _began = true;
                    _dir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Log.FilePath), Path.Combine("..", "..")));
                    // Left over from a run with the same name. The guest starts after the host.
                    if (IsHost) { foreach (string f in Directory.GetFiles(_dir, "armory-*")) { File.Delete(f); } }
                    Application.logMessageReceived += OnLog;
                    Application.quitting += OnQuit;
                    Log.Info("armory: begin " + (IsHost ? "host" : "guest"));
                    Running.Push(IsHost ? Host() : Guest());
                }
                IEnumerator over = Outside();
                if (over != null) { Running.Clear(); Running.Push(over); _wakeAt = 0f; }
                if (Running.Count == 0 || Now < _wakeAt) { return; }
                IEnumerator top = Running.Peek();
                if (!top.MoveNext()) { Running.Pop(); return; }
                if (top.Current is IEnumerator) { Running.Push((IEnumerator)top.Current); }
                else if (top.Current is float) { _wakeAt = Now + (float)top.Current; }
            }
            catch (Exception ex)
            {
                Exception real = Real(ex);
                Log.Exception("armory", real);
                Check("script", false, "no exception", real.GetType().Name + " " + real.Message + " in the part " + _part);
                // Only the part that threw is over: every part opens the Armory anew.
                bool whole = Running.Count < 2;
                while (Running.Count > 1) { Running.Pop(); }
                if (whole) { Running.Clear(); if (!_ended) { Running.Push(End()); } }
            }
        }

        private static Exception Real(Exception ex) { return ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex; }

        private static bool Check(string name, bool good, string expected, string got)
        {
            if (good) { _ok++; Log.Info("armory-" + name + ": ok " + got); }
            else { _wrong++; Log.Warn("armory-" + name + ": WRONG expected " + expected + " got " + got); }
            return good;
        }

        private static IEnumerator Until(Func<bool> what, float seconds)
        {
            for (float from = Now; !(_met = Sees(what)) && Now - from < seconds;) { yield return 0.1f; }
        }

        /// <summary>A thing that has only half arrived from the host cannot be asked yet.</summary>
        private static bool Sees(Func<bool> what)
        {
            try { return what(); }
            catch (Exception ex)
            {
                string odd = "armory: not ready to be asked, " + ex.GetType().Name + " in the part " + _part;
                if (odd != _odd) { _odd = odd; Log.Info(odd); }
                return false;
            }
        }

        private static string _odd;

        private static void Put(string file, string text)
        {
            string path = Path.Combine(_dir, "armory-" + file);
            File.WriteAllText(path + ".part", text);
            File.Move(path + ".part", path);
        }

        private static bool There(string file) { return File.Exists(Path.Combine(_dir, "armory-" + file)); }
        private static string Get(string file) { return File.ReadAllText(Path.Combine(_dir, "armory-" + file)); }

        private static void EndLine()
        {
            _ended = true;
            Log.Info("armory: end ok=" + _ok + " wrong=" + _wrong);
        }

        /// <summary>The host's end closes the run, so the guest writes his first.</summary>
        private static IEnumerator End()
        {
            EndLine();
            Put(IsHost ? "end-host" : "end-guest", "");
            if (!IsHost) { yield break; }
            yield return Until(() => There("end-guest"), 15f); // a host who ends first gives him time to see it
            yield return 2f;
            Application.Quit();
        }

        private static readonly FieldInfo Exiting = AccessTools.Field(typeof(XenonautsMain), "_isExiting");

        /// <summary>
        /// What ends a side from outside its script: its own game gave up, or the other side is through. The host is
        /// through after the guest, so for the guest that is a fault; without this he would be stopped with no end line.
        /// </summary>
        private static IEnumerator Outside()
        {
            if (_over || _ended || Now < _lookAt) { return null; }
            _lookAt = Now + 0.25f;
            if (XenonautsMain.Instance != null && (bool)Exiting.GetValue(XenonautsMain.Instance)) { _over = true; return Closed(); }
            if (!There(IsHost ? "end-guest" : "end-host")) { return null; }
            _over = true;
            if (!IsHost) { Check("host", false, "a host that goes on until the guest is through", "he ended first, in the part " + _part); }
            return End();
        }

        /// <summary>
        /// An exception outside this script. With mods the game stands still and shows a box about it, and quits only when
        /// somebody clicks there (XenonautsMain.Update, ShowModdedCrashAndExitAsync). Nobody does in a hidden game.
        /// </summary>
        private static IEnumerator Closed()
        {
            yield return 0.5f; // the mod writes the exception down meanwhile (ReportLink.LogFatal)
            ReadLog();
            Check("closed", false, "a game that goes on", "it gave up in the part " + _part + ", last fault: " + (_fault ?? "none seen"));
            yield return End();
        }

        /// <summary>The game quits for another reason: the last chance to say so.</summary>
        private static void OnQuit()
        {
            if (_ended) { return; }
            try
            {
                Check("closed", false, "a game that stays open", "it quit in the part " + _part + ", last fault: " + (_fault ?? "none seen"));
                EndLine();
                Put(IsHost ? "end-host" : "end-guest", "");
            }
            catch (Exception ex) { Log.Exception("armory quit", ex); }
        }

        // ------------------------------------------------------------------ both sides

        private static World W { get { return IsHost ? ScreenGuard.StrategyWorld : SaveReceiver.MirrorWorld; } }
        private static Entity Site { get { return W.GetSystem<GeoBaseSystem>().GetAliveGeoBases().FirstOrDefault(); } }
        private static StrikeTeamSystem Teams { get { return W.GetSystem<StrikeTeamSystem>(); } }
        /// <summary>The dropships the Armory would show if it were opened now.</summary>
        private static List<Entity> Ships { get { return Site == null ? new List<Entity>() : Teams.GetDefaultStrikeTeamsForGeoBase(Site); } }
        private static Entity[] Crew(Entity ship) { return StrikeTeamSystem.GetMembersOfStrikeTeam(ship).ToArray(); }
        private static bool AtBase(Entity man) { return man.IsAlive() && man.HasAssignedPersonnelOwner() && Equals(man.AssignedPersonnelOwner().Value, Site); }

        // ------------------------------------------------------------------ the host: one thing when asked

        private static Entity Me { get { return W.GetPlayer(XenonautsConstants.Players.XENONAUT); } }
        private static string Whole { get { return W.IsInIllegalState ? ", the world is broken" : ""; } }
        private static Template _model;
        private static Entity _stays; // the dropship without a crew that is there until the last part

        private static IEnumerator Host()
        {
            yield return Until(() => There("joined") && W != null, 150f);
            if (!Check("guest", _met, "a guest with a copy of the campaign", _met ? "there" : "not in time")) { yield return End(); yield break; }
            yield return 3f;
            _answer = null;
            yield return Build();
            if (_answer == null) { yield return End(); yield break; }
            Put("base", _answer);
            for (int n = 1; ; n++)
            {
                float from = Now;
                while (!There("ask-" + n))
                {
                    if (Now - from > 90f) { Check("guest-goes-on", false, "the guest to ask for something", "nothing for 90 s"); yield return End(); yield break; }
                    yield return 0.1f;
                }
                string[] ask = Get("ask-" + n).Split(' ');
                _part = string.Join(" ", ask);
                Log.Info("armory: the guest asks for " + _part);
                _answer = "that failed";
                yield return ask[0] == "ship" ? Ship() : ask[0] == "clear" ? Clear() : ask[0] == "sell" ? Sell(int.Parse(ask[1])) : Dismiss(int.Parse(ask[1]), ask[0] == "delete");
                Put("answer-" + n, _answer);
            }
        }

        /// <summary>The first base comes with a dropship and twelve soldiers, eight of them on board.</summary>
        private static IEnumerator Build()
        {
            if (Site == null)
            {
                var sys = W.GetSystem<GeoBaseSystem>();
                foreach (Entity city in UfoProbe.Cities(W).ToArray())
                {
                    Vector3 at = city.Position().value;
                    if (sys.CanBuildGeoBaseHere(at, true).Failed) { continue; }
                    sys.BuildGeoBase("Test Base", at);
                    break;
                }
            }
            yield return Until(() => Site != null && Ships.Any(s => Crew(s).Length > 1), 20f);
            Entity crewed = _met ? Ships.First(s => Crew(s).Length > 1) : null;
            if (!Check("base", _met, "a base and a dropship with a crew", _met ? "base " + Site.ID + ", dropship " + crewed.ID + " with " + Crew(crewed).Length + " people" : "none in 20 s")) { yield break; }
            _model = crewed.TemplateReference().value.Get();
            // The first base has an aircraft in every hangar, and the picture of the base cannot draw two dropships in one:
            // the interceptors make room.
            foreach (Entity jet in W.GetSystem<XenonautAircraftSystem>().GetXenonautAircraft().Where(a => a.IsAlive() && !Ships.Contains(a)).ToArray()) { Disband(jet); }
            yield return Ship(); // one that stays, so that a tab is left when another one is sold
            if (_answer == null) { yield break; }
            _stays = Ships.First(s => s.ID.ToString() == _answer);
            _answer = crewed.ID + " " + _answer;
        }

        /// <summary>A part that broke off leaves its dropship behind. It would take the only empty hangar from all parts after it.</summary>
        private static IEnumerator Clear()
        {
            foreach (Entity left in Ships.Where(s => !Equals(s, _stays)).ToArray())
            {
                Log.Info("armory: dropship " + left.ID + " is left over and goes");
                Disband(left);
            }
            yield return Until(() => Ships.All(s => Equals(s, _stays)), 5f);
            if (_met) { _answer = "Done"; }
        }

        /// <summary>One more dropship without a crew, free of charge and already at the base.</summary>
        private static IEnumerator Ship()
        {
            if (_stays != null) { yield return Clear(); _answer = "that failed"; }
            var planes = W.GetSystem<XenonautAircraftSystem>();
            Entity hangar = null;
            yield return Until(() => (hangar = planes.GetEmptyHangarInGeoBase(Site)) != null, 5f);
            if (!_met) { Check("ship", false, "an empty hangar", "none"); yield break; }
            Entity ship = planes.GenerateAircraft(Me, _model);
            planes.RequisitionAircraft(Me, hangar, ship, true, false);
            yield return Until(() => Ships.Contains(ship) && StrikeTeamSystem.GetEmptyStrikeTeamSlots(ship).Count() > 1, 5f);
            Check("ship", _met && Crew(ship).Length == 0 && !W.IsInIllegalState, "another dropship with empty seats", "dropship " + ship.ID + (_met ? "" : " is not ready") + Whole);
            if (_met) { _answer = ship.ID.ToString(); }
        }

        /// <summary>What the Yes of the game's own box does (AircraftInfoController.OnDisbandAircraft). It takes the crew off board too.</summary>
        private static Result Disband(Entity craft)
        {
            var planes = W.GetSystem<XenonautAircraftSystem>();
            Result may = planes.CanDisbandAircraftSlow(craft);
            if (may.Succeeded) { planes.DisbandAircraft(Me, W.GetSystem<TradingSystem>().GetMainShop(), craft, craft.HomeBase().Value, MainBaseSlots.Stores(), true); }
            return may;
        }

        private static IEnumerator Sell(int id)
        {
            Entity ship = Ships.First(s => s.ID == id);
            Entity[] crew = Crew(ship);
            float cash = Me.Cash().Value;
            Result may = Disband(ship);
            yield return Until(() => Ships.All(s => s.ID != id), 5f);
            int ashore = crew.Count(m => AtBase(m) && !m.HasAssignedStrikeTeamSlot());
            Check("sell", may.Succeeded && _met && ashore == crew.Length && !W.IsInIllegalState, "the dropship gone and its crew at the base",
                (may.Succeeded ? "" : may.FormattedMessages + ", ") + "dropship " + id + (_met ? " gone" : " still there") + ", " + ashore + " of " + crew.Length + " people off board, cash " + cash + " -> " + Me.Cash().Value + Whole);
            if (_met) { _answer = "Done"; }
        }

        /// <summary>
        /// The Yes of the box in the barracks (SoldiersManageElement.OnFire), or without the people for hire, as the stores
        /// do with a machine that is sold (BaseStoresSellElement.SellSelected): then he is deleted.
        /// </summary>
        private static IEnumerator Dismiss(int id, bool delete)
        {
            Entity home = Site, man = home.AssignedPersonnel().Values.First(p => p.ID == id);
            Result may = W.GetSystem<PersonnelManagementSystem>().CanFire(man);
            Entity pool = W.GetSystem<HiringPoolSystem>().GetHiringPool(Me, DivisionTypeComponent.Type.Soldier);
            W.HandleEvent(delete ? FirePersonnelCommand.Direct(home, new[] { man }) : FirePersonnelCommand.ToPool(home, pool, new[] { man }));
            yield return Until(() => home.AssignedPersonnel().Values.All(p => p.ID != id) && man.IsAlive() != delete, 5f);
            Check(delete ? "delete" : "dismiss", _met && may.Succeeded && !W.IsInIllegalState, delete ? "a soldier less in the world" : "a soldier less at the base, alive",
                "soldier " + id + (AtBase(man) ? " still at the base" : " left the base") + (man.IsAlive() ? ", alive" : ", deleted") + (may.Succeeded ? "" : ", " + may.FormattedMessages) + Whole);
            if (_met) { _answer = "Done"; }
        }

        // ------------------------------------------------------------------ the guest: what went wrong so far

        private static string _fault; // the newest
        private static int _thrown, _faults, _opened;
        private static long _readTo;

        /// <summary>What Unity itself reports. Runs inside its log, so it only counts.</summary>
        private static void OnLog(string text, string stack, LogType type)
        {
            if (type != LogType.Exception) { return; }
            _thrown++;
            _fault = text.Split('\n')[0] + " | " + string.Join(" < ", stack.Split('\n').Take(3).Select(x => x.Trim()).ToArray());
        }

        /// <summary>
        /// The mod's own log since the last look: errors, exceptions the mod caught in the game's events, and the line that
        /// the Armory opens again.
        /// </summary>
        private static void ReadLog()
        {
            string text;
            using (var file = new FileStream(Log.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                file.Seek(_readTo, SeekOrigin.Begin);
                var all = new byte[file.Length - _readTo];
                int got = file.Read(all, 0, all.Length);
                int whole = got == 0 ? 0 : Array.LastIndexOf(all, (byte)'\n', got - 1) + 1; // the last line may be half written
                _readTo += whole;
                text = System.Text.Encoding.UTF8.GetString(all, 0, whole);
            }
            foreach (string line in text.Split('\n'))
            {
                if (line.Contains("] armory")) { continue; } // this script's own
                if (line.Contains("guest-ui: the Armory opens again: ")) { _opened++; _why = line.Substring(line.IndexOf("again: ", StringComparison.Ordinal) + 7).Trim(); }
                else if (line.Contains("[ERROR]") || line.Contains("game fault in an event")) { _faults++; _fault = line.Trim(); }
            }
        }

        private static string _why; // the reason in the last such line

        /// <summary>How things stood when a part began.</summary>
        private struct Mark { internal int Faults, Opened; }
        private static int Faults { get { ReadLog(); return _faults + _thrown; } }
        private static int Opened { get { ReadLog(); return _opened; } }
        private static Mark Take() { return new Mark { Faults = Faults, Opened = Opened }; }
        private static string Since(Mark m)
        {
            return "opened again " + (Opened - m.Opened) + " times" + (Opened > m.Opened ? " (" + _why + ")" : "") + (Faults > m.Faults ? ", " + (Faults - m.Faults) + " faults, last " + _fault : ", no fault");
        }

        // ------------------------------------------------------------------ the guest: the Armory

        private static ArmoryElement Screen { get { return Resources.FindObjectsOfTypeAll<ArmoryElement>().Where(x => x.gameObject.scene.IsValid()).OrderByDescending(x => x.isActiveAndEnabled).First(); } }
        private static T Its<T>(string field) { return (T)AccessTools.Field(typeof(ArmoryElement), field).GetValue(Screen); }
        private static Entity ShownShip { get { return Its<Entity>("_targetStrikeTeam"); } }
        private static Entity ShownSeat { get { return Its<Entity>("_targetStrikeTeamSlot"); } }
        private static Entity ShownMan { get { return Its<Entity>("_targetActor"); } }
        private static List<Entity> Listed { get { return Its<List<Entity>>("_targetStrikeTeams") ?? new List<Entity>(); } }
        private static List<Entity> People { get { return Its<List<Entity>>("_availableActors") ?? new List<Entity>(); } }
        private static ArmoryNavTabController[] Tabs { get { return Its<IEnumerable>("_tabs").Cast<ArmoryNavTabController>().ToArray(); } }
        private static ArmoryStrikeTeamNavActorController[] Men { get { return Its<IEnumerable>("_actors").Cast<ArmoryStrikeTeamNavActorController>().ToArray(); } }
        private static ArmoryNavStrikeTeamSlotController[] Seats { get { return Its<IEnumerable>("_strikeTeamSlots").Cast<ArmoryNavStrikeTeamSlotController>().ToArray(); } }

        private static StrategyUISystem Ui { get { return W.GetSystem<StrategyUISystem>(); } }
        private static bool At(StrategyUIStates screen) { return MapClock.Shows(W, screen); }
        private static string Shows { get { return GuestScreens.Current(Ui) + " with " + Tabs.Length + " tabs, " + People.Count + " people"; } }

        /// <summary>The host knows it by another number.</summary>
        private static int HostId(Entity e) { return StateApplier.Map.HostIdLive(e.ID); }

        /// <summary>From the map, as a player gets there. Stories and reports are put away first.</summary>
        private static IEnumerator Open()
        {
            for (int i = 0; i < 20 && !(GuestScreens.Current(Ui) == StrategyUIStates.GeoscapeMain && GuestScreens.Frames(Ui).Sum(f => f.Count) == 0); i++)
            {
                GuestScreens.NoteInput();
                if (At(StrategyUIStates.Modal)) { W.QueueTrigger(StrategyUITriggers.Hide); }
                else if (GuestScreens.Current(Ui) != StrategyUIStates.GeoscapeMain) { W.QueueTrigger(StrategyUITriggers.MoveTo, (IUIParameters)null, StrategyUIStates.GeoscapeMain); }
                yield return 0.7f;
            }
            GuestScreens.NoteInput();
            W.QueueTrigger(StrategyUITriggers.MoveTo, (IUIParameters)null, StrategyUIStates.Armory);
            yield return Until(() => At(StrategyUIStates.Armory), 8f);
            yield return 1.2f;
            if (!At(StrategyUIStates.Armory)) { throw new InvalidOperationException("the Armory did not open, the guest is at " + GuestScreens.Current(Ui)); }
        }

        /// <summary>The tab of this dropship, or the one of the people without a seat.</summary>
        private static IEnumerator Turn(Entity ship)
        {
            if (!Equals(ShownShip, ship))
            {
                Click(ship == null ? Its<Toggle>("unassignedStrikeTeamTabToggle") : Tabs.First(t => Equals(t.Target, ship)).tabToggle);
                yield return 1.2f;
            }
            if (!Equals(ShownShip, ship)) { throw new InvalidOperationException("the tab did not turn to " + (ship == null ? "the people without a seat" : "dropship " + ship.ID)); }
        }

        private static void Click(Toggle what, PointerEventData.InputButton button = PointerEventData.InputButton.Left, int count = 1)
        {
            if (!what.IsActive() || !what.IsInteractable()) { throw new InvalidOperationException("nobody can click on " + what.name); }
            GuestScreens.NoteInput();
            what.OnPointerClick(new PointerEventData(EventSystem.current) { button = button, clickCount = count });
        }

        private static void Call(string method)
        {
            GuestScreens.NoteInput();
            AccessTools.DeclaredMethod(typeof(ArmoryElement), method).Invoke(Screen, null);
        }

        /// <summary>
        /// A click on what is on screen now, to be made later: whatever becomes of the lists, the player still sees this row.
        /// The arrow keys have no button; the game calls these two methods for them.
        /// </summary>
        private static Action Aim(string click, Entity ship, Entity man)
        {
            if (click == "next") { return () => Call("NextSoldier"); }
            if (click == "previous") { return () => Call("PreviousSoldier"); }
            if (click == "tab") { Toggle tab = Tabs.First(t => Equals(t.Target, ship)).tabToggle; return () => Click(tab); }
            if (click == "seat") { Toggle other = Seats.First(s => !Equals(s.Target, ShownSeat)).selectToggle; return () => Click(other); }
            if (click == "double")
            {
                Toggle same = Seats.First(s => Equals(s.Target, ShownSeat)).selectToggle;
                return () => { Click(same); Click(same, PointerEventData.InputButton.Left, 2); };
            }
            Toggle row = Men.First(m => man != null ? Equals(m.Target, man) : !Equals(m.Target, ShownMan)).selectToggle;
            if (click == "right") { return () => Click(row, PointerEventData.InputButton.Right); }
            return () => Click(row);
        }

        private static string _threw;

        /// <summary>In the game an exception here would leave the click, and the game would close.</summary>
        private static void Do(string name, Action click)
        {
            _threw = null;
            try { click(); }
            catch (Exception ex)
            {
                Exception real = Real(ex);
                _threw = real.GetType().Name + " " + real.Message;
                Log.Exception("armory click " + name, real);
            }
        }

        private static IEnumerator Ask(string what)
        {
            int n = ++_asked;
            Put("ask-" + n, what);
            yield return Until(() => There("answer-" + n) || There("end-host"), 30f);
            _answer = There("answer-" + n) ? Get("answer-" + n) : "no answer";
            if (_answer != "Done" && what != "ship") { throw new InvalidOperationException("the host was asked to " + what + ": " + _answer); }
        }

        private static IEnumerator Guest()
        {
            while (MirrorState.Mode != MirrorMode.Active || W == null || W.Disposed) { yield return 0.5f; } // a host who gives up waiting ends it, see Outside
            Put("joined", "");
            yield return Until(() => There("base") || There("end-host"), 60f);
            int[] ids = There("base") ? Get("base").Split(' ').Select(int.Parse).ToArray() : new int[2];
            Func<int, Entity> ship = id => Ships.FirstOrDefault(s => HostId(s) == id);
            yield return Until(() => ship(ids[0]) != null && ship(ids[1]) != null && Crew(ship(ids[0])).Length > 1, 40f);
            if (!Check("copy", _met, "the base with two dropships and a crew", _met ? Ships.Count + " dropships, " + Crew(ship(ids[0])).Length + " people on board" : "not in time")) { yield return End(); yield break; }
            yield return 2f;
            // Opened from the menu, the Armory shows the selected base and throws when there is none.
            yield return Until(() => Equals(W.GetSystem<GeoBaseSystem>().GetSelectedGeoBase(), Site), 5f);
            if (!_met) { Log.Info("armory: the base is not selected on the guest, so the first Armory may not open"); }
            var parts = new List<Func<IEnumerator>> { () => CrewSold(ids[0]) };
            string[] clicks = { "soldier", "tab", "seat", "double", "next", "previous", "right" };
            foreach (string click in clicks) { parts.Add(() => Sold(click)); }
            parts.Add(Dismissed);
            foreach (string click in clicks.Concat(new[] { "page" })) { parts.Add(() => Gone(click)); }
            parts.Add(Last);
            float from = Now;
            for (int i = 0; i < parts.Count; i++)
            {
                // Whoever starts the two games stops them after a while, and then there is no end line.
                if (Now - from > 300f) { Check("time", false, "all " + parts.Count + " parts in 300 s", i + " of them, the newest was " + _part); break; }
                yield return parts[i]();
            }
            yield return End();
        }

        /// <summary>The checks after a click on lists that were out of date.</summary>
        private static void Judge(string name, Mark m, bool old, int tabs, int people, Entity gone, string why)
        {
            bool open = At(StrategyUIStates.Armory);
            Check(name, _threw == null && old && open && Opened - m.Opened == 1 && Faults == m.Faults && _why.Contains(why) && Tabs.Length == tabs && Listed.Count == tabs
                && People.Count == people && !Listed.Contains(gone) && !People.Contains(gone),
                "old lists before the click, no exception, the Armory open again once (" + why + ") with " + tabs + " tabs and " + people + " people",
                (old ? "" : "lists that were not old, ") + (_threw == null ? "" : "threw " + _threw + ", ") + Shows + (Listed.Contains(gone) || People.Contains(gone) ? " and the old lists" : "") + ", " + Since(m));
        }

        /// <summary>The page of somebody on board is open when his dropship is sold. Then every click, one after another.</summary>
        private static IEnumerator CrewSold(int id)
        {
            _part = "crew";
            Entity ship = Ships.First(s => HostId(s) == id), other = Ships.First(s => HostId(s) != id);
            yield return Open();
            yield return Turn(ship);
            Entity man = Crew(ship).First(c => !Equals(c, ShownMan));
            Click(Seats.First(s => Equals(s.Target, man.AssignedStrikeTeamSlot().Value)).selectToggle);
            yield return 1.2f;
            Check("crew-page", At(StrategyUIStates.SoldierEditor) && Equals(ShownMan, man) && Equals(ShownShip, ship), "the page of soldier " + man.ID + " on board", Shows + ", soldier " + (ShownMan == null ? "none" : ShownMan.ID.ToString()));
            int tabs = Tabs.Length, people = People.Count;
            Toggle tab = Tabs.First(t => Equals(t.Target, ship)).tabToggle;
            Mark m = Take();
            yield return Ask("sell " + id);
            yield return Until(() => !Ships.Contains(ship), 15f);
            yield return 3f;
            Log.Info("armory: before the first click: " + Shows + ", " + Since(m));

            var bad = new List<string>();
            int made = 0;
            foreach (string click in new[] { "people", "soldier", "tab", "seat", "next", "previous", "people", "right" })
            {
                Do("crew-" + click, () =>
                {
                    if (click == "people") { Click(Its<Toggle>("unassignedStrikeTeamTabToggle")); return; }
                    // The tab of the sold one, for as long as it is on screen. After that the player can only click on the other.
                    if (click == "tab" && Tabs.Any(t => t.tabToggle == tab && Equals(t.Target, ship))) { Click(tab); return; }
                    Aim(click, other, null)();
                });
                made++;
                yield return 1.3f; // more than the second in which the mod keeps quiet
                if (_threw != null) { bad.Add(click + " threw " + _threw); }
                else if (!At(StrategyUIStates.Armory)) { bad.Add(click + " led to " + GuestScreens.Current(Ui)); }
                else if (click == "seat" && !Equals(ShownShip, other)) { bad.Add("seat did not show the other dropship"); }
                else if (click == "people" && ShownShip != null) { bad.Add("people did not show those without a seat"); }
            }
            Check("crew-clicks", bad.Count == 0 && Faults == m.Faults, "eight clicks without an exception that work as always", made + " clicks" + (bad.Count == 0 ? "" : ", " + string.Join(", ", bad.ToArray())) + (Faults > m.Faults ? ", last fault " + _fault : ""));
            Check("crew-fresh", At(StrategyUIStates.Armory) && Tabs.Length == tabs - 1 && !Listed.Contains(ship) && People.Count == people, "the Armory with " + (tabs - 1) + " tabs and " + people + " people", Shows + (Listed.Contains(ship) ? " and the sold dropship" : ""));
            Check("crew-once", Opened - m.Opened == 1, "the Armory to open again once in all that time", Since(m));
        }

        /// <summary>A dropship nobody is on board of: nothing on the guest's screen notices that it is gone.</summary>
        private static IEnumerator Sold(string click)
        {
            _part = "sold-" + click;
            yield return Ask("ship");
            int id;
            if (!int.TryParse(_answer, out id)) { throw new InvalidOperationException("no other dropship: " + _answer); }
            yield return Until(() => Ships.Any(s => HostId(s) == id && StrikeTeamSystem.GetEmptyStrikeTeamSlots(s).Count() > 1), 20f);
            Entity ship = Ships.First(s => HostId(s) == id);
            yield return Open();
            yield return Turn(click == "soldier" || click == "tab" || click == "right" ? null : ship);
            yield return SellAndClick(_part, ship, click);
        }

        private static IEnumerator SellAndClick(string name, Entity ship, string click)
        {
            Action aimed = Aim(click, ship, null);
            int tabs = Tabs.Length, people = People.Count;
            Mark m = Take();
            yield return Ask("sell " + HostId(ship));
            yield return Until(() => !Ships.Contains(ship), 15f);
            yield return 3f;
            bool old = Listed.Contains(ship) && Opened == m.Opened;
            Do(name, aimed);
            yield return 2.5f;
            // Also without any dropship: the game then asks for no seat that fits and lists everybody
            // (StrikeTeamSystem.GetAvailableActorsForStrikeTeamsAtGeoBase).
            Judge(name, m, old, tabs - 1, people, ship, "aircraft");
        }

        /// <summary>The game's own dismissal: he is among the people for hire now, and still on the guest's list.</summary>
        private static IEnumerator Dismissed()
        {
            _part = "dismissed";
            yield return Open();
            yield return Turn(null);
            Entity ship = Ships.First(), man = Men.Select(r => r.Target).First(p => !Equals(p, ShownMan));
            Mark m = Take();
            yield return Ask("dismiss " + HostId(man));
            yield return Until(() => !AtBase(man), 15f);
            yield return 3f;
            Log.Info("armory: the dismissed soldier is " + (People.Contains(man) ? "still" : "no longer") + " on the list, " + Since(m));
            var bad = new List<string>();
            int made = 0;
            foreach (string click in new[] { "soldier", "next", "previous", "right", "tab", "seat" })
            {
                Do("dismissed-" + click, () => Aim(click, ship, Men.Any(r => Equals(r.Target, man)) ? man : null)());
                made++;
                yield return 1.3f;
                if (_threw != null) { bad.Add(click + " threw " + _threw); }
                else if (!At(StrategyUIStates.Armory)) { bad.Add(click + " led to " + GuestScreens.Current(Ui)); }
            }
            Check("dismissed-clicks", bad.Count == 0 && Faults == m.Faults, "six clicks without an exception", made + " clicks" + (bad.Count == 0 ? "" : ", " + string.Join(", ", bad.ToArray())) + (Faults > m.Faults ? ", last fault " + _fault : ""));
            Check("dismissed-calm", Opened - m.Opened <= 1, "the Armory not to open again and again", Since(m) + ", he is " + (People.Contains(man) ? "still" : "no longer") + " on the list");
            yield return Open();
            Check("dismissed-fresh", !People.Contains(man), "a newly opened Armory without him", Shows);
        }

        /// <summary>A soldier on the list is deleted.</summary>
        private static IEnumerator Gone(string click)
        {
            _part = "gone-" + click;
            yield return Open();
            Entity ship = Ships.First();
            yield return Turn(null);
            Entity man = click == "page" ? ShownMan : Men.Select(r => r.Target).First(p => !Equals(p, ShownMan));
            yield return Turn(click == "seat" || click == "double" ? ship : null);
            Action aimed = Aim(click == "page" ? "next" : click, ship, man);
            int tabs = Tabs.Length, people = People.Count;
            Mark m = Take();
            yield return Ask("delete " + HostId(man));
            yield return Until(() => !AtBase(man), 15f);
            yield return 3f;
            bool old = People.Contains(man) && Opened == m.Opened;
            Do(_part, aimed);
            yield return 2.5f;
            Judge(_part, m, old, tabs, people - 1, man, "soldier");
        }

        /// <summary>A new campaign has one dropship. When the host sells that one, the Armory has no tabs left but still its people.</summary>
        private static IEnumerator Last()
        {
            _part = "last";
            if (Ships.Count > 1) { yield return Ask("clear"); yield return Until(() => Ships.Count == 1, 15f); }
            yield return Open();
            yield return Turn(null);
            yield return SellAndClick(_part, Ships.Single(), "soldier");
        }
    }
}
#endif
