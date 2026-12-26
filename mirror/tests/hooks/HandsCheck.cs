// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Artitas;
using Artitas.Utils;
using Common.Systems;
using Common.UI.Toasts;
using HarmonyLib;
using Xenonauts.Common.Assets.Identifiers;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Animation.Acts;
using Xenonauts.GroundCombat.Components;
using Xenonauts.GroundCombat.Systems;
using Xenonauts.GroundCombat.Systems.Objectives;
using Xenonauts.GroundCombat.UI.Elements;
using Xenonauts.Strategy.Components;
using Xenonauts.Strategy.Systems;

/// <summary>
/// The host clicks on people or answers a box after an order of the guest has changed what it is about. The game
/// throws there, which closes it, so the mod must stop such a click and must let every other click through.
/// </summary>
internal static partial class PackCheck
{
    private static int _reached;

    /// <summary>Stands where the game's own code would run.</summary>
    private static bool Reached() { _reached++; return false; }

    /// <summary>Right after Screens(): _host is still a world of the game there. Later checks put worlds of their own in its place.</summary>
    private static void Hands()
    {
        FieldInfo mode = Mod("MirrorState").GetField("Mode", Any);
        object off = mode.GetValue(null);
        var h = new Harmony("hands-check");
        Type staff = typeof(PersonnelManagementSystem);
        var asked = new[]
        {
            AccessTools.Method(staff, "Hire", new[] { typeof(HirePersonnelCommand) }),
            AccessTools.Method(staff, "Fire", new[] { typeof(FirePersonnelCommand) }),
            AccessTools.Method(staff, "Transfer", new[] { typeof(IEnumerable<TTuple<Entity, float>>), typeof(Entity) }),
        };
        var last = new HarmonyMethod(typeof(PackCheck).GetMethod("Reached", Any)) { priority = Priority.Last };
        try
        {
            foreach (MethodInfo m in asked) { h.Patch(m, last); }
            Mod("HostHands").GetMethod("Apply", Any).Invoke(null, new object[] { h });

            var system = (PersonnelManagementSystem)Bare(staff);
            AccessTools.Field(typeof(BaseSystem), "<World>k__BackingField").SetValue(system, _host);
            Entity home = _host.CreateEntity(), pool = _host.CreateEntity();
            Func<ActorAssignment, Entity, Entity> person = (state, owner) =>
            {
                Entity e = _host.CreateEntity();
                e.Add(new HumanActorAssignmentStateMachineComponent { State = state });
                e.LinkToAssignedPersonnelOwner(owner);
                return e;
            };
            Entity free = person(ActorAssignment.Hireable, pool), taken = person(ActorAssignment.Travelling, home);
            Entity idle = person(ActorAssignment.Available, home), away = person(ActorAssignment.OnMission, home), gone = person(ActorAssignment.Available, home);
            gone.Delete();

            int told = _host.QueuedEvents.Count;
            Func<Action, string> does = act =>
            {
                _reached = 0;
                int before = _host.QueuedEvents.Count;
                act();
                return (_reached == 1 ? "done" : "dropped") + (_host.QueuedEvents.Count > before ? ", told" : "");
            };
            Func<Entity[], string> hire = who => does(() => system.Hire(HirePersonnelCommand.FromPoolSpecific(home, pool, who, false, false, true)));
            Func<Entity[], string> fire = who => does(() => system.Fire(FirePersonnelCommand.ToPool(home, pool, who)));
            Func<Entity[], string> move = who => does(() => system.Transfer(who, pool));
            Action<string, string, string> says = (what, got, want) => Check(what, got == want, got + " instead of " + want);

            says("the host hires somebody", hire(new[] { free }), "done");
            says("the host hires somebody the guest has hired", hire(new[] { taken }), "dropped, told");
            says("the host hires two, and the guest has hired one of them", hire(new[] { free, taken }), "dropped, told");
            says("the host hires staff by number", does(() => system.Hire(HirePersonnelCommand.FromPoolGeneric(home, pool, 2, false, false, true))), "done");
            says("the game brings somebody of its own", does(() => system.Hire(HirePersonnelCommand.Direct(home, new[] { taken }, true, false))), "done");
            says("the host dismisses a soldier", fire(new[] { idle }), "done");
            says("the host dismisses somebody on the way to the base", fire(new[] { taken }), "done");
            says("the host dismisses a soldier the guest has sent out", fire(new[] { away }), "dropped, told");
            says("the host dismisses one person twice, from a list that has shifted", fire(new[] { idle, idle }), "dropped, told");
            says("the host dismisses somebody who is gone", fire(new[] { gone }), "dropped, told");
            says("the host moves a soldier to another base", move(new[] { idle }), "done");
            says("the host moves a soldier the guest has sent out", move(new[] { idle, away }), "dropped, told");
            says("the host moves one person twice, from a list that has shifted", move(new[] { idle, idle }), "dropped, told");
            mode.SetValue(null, Enum.Parse(mode.FieldType, "Active"));
            says("the guest's copy is left to its own rules", fire(new[] { away }), "done");
            mode.SetValue(null, off);

            Func<bool> deciding = () => (bool)Do("HostHands", "Deciding", _host);
            Check("orders are not held up for nothing", !deciding(), "held up by one of " + string.Join(", ", _host.QueuedEvents.Select(e => e.GetType().Name).ToArray()));
            foreach (Type t in new[] { typeof(ShowDialogCommand), typeof(ShowMultiChoiceDialogCommand), typeof(ShowInputDialogCommand), typeof(HirePersonnelCommand) })
            {
                int count = _host.QueuedEvents.Count;
                _host.QueuedEvents.AddToBack((IEvent)Bare(t));
                bool held = deciding() && _host.QueuedEvents.Count == count + 1;
                _host.QueuedEvents.RemoveFromBack();
                Check("an order waits for " + t.Name, held && !deciding(), "carried out first, or the queue was changed");
            }
            while (_host.QueuedEvents.Count > told) { _host.QueuedEvents.RemoveFromBack(); }
        }
        finally { mode.SetValue(null, off); h.UnpatchAll("hands-check"); }
    }

    private static bool No(ref bool __result) { __result = false; return false; }

    /// <summary>
    /// The same in a battle: the guest's soldiers move behind the host's save menu and behind the box that asks whether
    /// to leave. The game's own save rule and its own count of who is outside, in a world of their own.
    /// </summary>
    private static void BattleHands(Type orders)
    {
        World before = _host;
        var acts = new ActionSystem();
        Side side = Build(acts, new GroundCombatSaveGameSystem());
        World w = side.World;
        Entity who = side.Soldier, me = w.CreateEntity(), enemy = w.CreateEntity();
        me.JoinLocalPlayers();
        me.TagAsActivePlayer();
        me.TagAsTurnOwnerPlayer();
        who.JoinCombatants();
        who.LinkToOwner(me);
        who.AddAddress(new Common.Boards.Address(0, 1, 1));
        who.AddLifeStatus((LifeStatusComponent.Status)0);
        const GCCombatantMetaComponent.Type Inside = GCCombatantMetaComponent.Type.Extractable;
        who.AddGCCombatantMeta(Inside);

        Func<string, FieldInfo> field = name => AccessTools.Field(orders, name);
        var held = new[] { "_world", "_squadWorld", "_split", "_job", "_session", "_gate", "_nextScan" }.ToDictionary(n => n, n => field(n).GetValue(null));
        FieldInfo seat = Mod("SessionHost").GetField("_guestPeerId", Any);
        object nobody = seat.GetValue(null), vote = field("Vote").GetValue(null), job = Activator.CreateInstance(orders.GetNestedType("Job", Any), true);
        var guests = (HashSet<Entity>)field("GuestUnits").GetValue(null);
        var h = new Harmony("battle-hands-check");
        Func<string, HarmonyMethod> mine = n => new HarmonyMethod(typeof(PackCheck).GetMethod(n, Any)) { priority = Priority.Last };
        Action<bool> shared = on => { field("_squadWorld").SetValue(null, on ? w : before); field("_split").SetValue(null, true); };

        // What a click does: "done" when it goes through to the game, or what the host is told instead.
        Func<Action, string> does = act =>
        {
            _reached = 0;
            int queued = w.QueuedEvents.Count;
            act();
            string told = string.Join("|", w.QueuedEvents.Skip(queued).OfType<ShowToastCommand>().Select(t => t.Message).ToArray());
            int leaves = w.QueuedEvents.Skip(queued).OfType<AbortMissionObjectiveCommand>().Count();
            while (w.QueuedEvents.Count > queued) { w.QueuedEvents.RemoveFromBack(); }
            return (_reached + leaves == 1 ? "done" : "") + told;
        };
        Action<string, string, string> says = (what, got, want) => Check("battle, " + what, got == want && Said.Count == 0, "\"" + got + "\" instead of \"" + want + "\"; the mod said: " + string.Join(" | ", Said.Take(3).ToArray()));
        const string Moving = "Not saved: a soldier is still moving. Try again in a moment.", Later = "Not saved: the game cannot save right now. Try again in a moment.", Gone = "A soldier left the zone. The mission goes on.";
        try
        {
            Said.Clear();
            Do("BattleBoxes", "Apply", h);

            // ---- saving ----
            var clicks = new Dictionary<string, KeyValuePair<object, MethodInfo>>();
            foreach (var x in new[] { new { Name = "Save and quit", Menu = typeof(PauseMenuElement), Click = "SaveAndQuit" }, new { Name = "the Save button", Menu = typeof(GCSaveMenuElement), Click = "SaveSaveGameFirstPass" } })
            {
                object menu = Bare(x.Menu);
                Traverse.Create(menu).Property("World").SetValue(w);
                MethodInfo click = AccessTools.Method(x.Menu, x.Click);
                click = AccessTools.DeclaredMethod(click.DeclaringType, x.Click);
                h.Patch(click, mine("Reached"));
                clicks[x.Name] = new KeyValuePair<object, MethodInfo>(menu, click);
            }
            Action<string, string> save = (when, want) => { foreach (var c in clicks) { says(c.Key + " " + when, does(() => c.Value.Value.Invoke(c.Value.Key, new object[c.Value.Value.GetParameters().Length])), want); } };
            shared(true);
            field("_job").SetValue(null, null);
            save("while nothing moves", "done");
            field("_job").SetValue(null, job);
            save("while the guest's order runs", Moving);
            field("_job").SetValue(null, null);
            enemy.TagAsTurnOwnerPlayer();
            save("after the turn has ended behind the menu", Later);
            me.TagAsTurnOwnerPlayer();
            save("in the next turn", "done");
            w.HandleEvent(new Walking(who).CreateActCommand(true, false));
            Check("battle, a walk keeps the game busy", acts.IsBusy, "it does not");
            save("while a soldier walks", Moving);
            shared(false);
            save("in a battle without a guest", "done");
            shared(true);

            // ---- leaving ----
            foreach (Type goal in new[] { typeof(AbortMissionGCObjective), typeof(CaptureResourcesPlayerGCObjective) })
            {
                var leave = (AbortMissionGCObjective)Bare(goal);
                leave.Owner = me;
                MethodInfo yes = AccessTools.GetDeclaredMethods(goal).Single(m => m.Name.StartsWith("<EndIfAllInsideExtraction>", StringComparison.Ordinal) && m.Name.EndsWith("_0", StringComparison.Ordinal));
                Func<string> answer = () => does(() => yes.Invoke(leave, null));
                says("a yes to leaving with everybody in the zone, " + goal.Name, answer(), "done");
                who.AddGCCombatantMeta(0);
                says("a yes to leaving after a soldier has walked out, " + goal.Name, answer(), Gone);
                shared(false);
                says("the same without a guest, " + goal.Name, answer(), "done");
                shared(true);
                who.AddLifeStatus((LifeStatusComponent.Status)4);
                says("a yes to leaving an unconscious soldier behind, " + goal.Name, answer(), "done");
                who.AddLifeStatus((LifeStatusComponent.Status)0);
                who.AddGCCombatantMeta(Inside);
            }

            // ---- the guest while the host has a box open ----
            foreach (string n in new[] { "PlayersTurn", "Able", "IsHost" }) { h.Patch(AccessTools.Method(orders, n), mine("Yes")); }
            h.Patch(AccessTools.Method(orders, "Acting"), mine("No"));
            h.Patch(AccessTools.Method(orders, "BattleWorld"), mine("HostWorld"));
            h.Patch(AccessTools.Method(orders, "EndTurn"), mine("Reached"));
            _host = w;
            field("_world").SetValue(null, w);
            field("_session").SetValue(null, Talk);
            field("_nextScan").SetValue(null, float.MaxValue);
            seat.SetValue(null, 7);
            guests.Add(who);
            object order = Order(Mod("BattleOrder"), "Release", 1L); // a soldier who keeps no time units: "nothing to do"
            AccessTools.Field(order.GetType(), "Soldier").SetValue(order, Do("BattleOrders", "Key", who));
            Func<string> takes = () => Do("BattleOrders", "Take", 7, order, 0f, null, "").ToString();
            Func<string> frame = () =>
            {
                AccessTools.Method(vote.GetType(), "SetHost").Invoke(vote, new object[] { true });
                return does(() => Do("BattleOrders", "HostTick", _runner, 1f));
            };
            Do("BattleOrders", "HostTick", _runner, 1f); // the first frame of the round forgets the votes
            Check("battle, an order is looked at", takes() == "AlreadySo" && Said.Count == 0, takes() + "; the mod said: " + string.Join(" | ", Said.Take(3).ToArray()));
            says("the turn ends when both are ready", frame(), "done");
            w.QueuedEvents.AddToBack((IEvent)Bare(typeof(ShowDialogCommand)));
            Check("battle, an order waits for the host's answer", takes() == "HostDeciding", takes());
            says("the turn does not end behind the host's box", frame(), "");
            w.QueuedEvents.RemoveFromBack();
            Check("battle, the next order is looked at again", takes() == "AlreadySo", takes());
            says("then the turn ends", frame(), "done");
            Check("battle, the guest is told why", (string)Do("BattleRequests", "Say", Enum.Parse(Mod("BattleCode"), "HostDeciding")) == "The host is answering a question. Try again in a moment.", "something else");
        }
        finally
        {
            h.UnpatchAll("battle-hands-check");
            _host = before;
            guests.Remove(who);
            seat.SetValue(null, nobody);
            AccessTools.Method(vote.GetType(), "Begin").Invoke(vote, new object[] { -1 });
            foreach (var x in held) { field(x.Key).SetValue(null, x.Value); }
        }
    }
}
