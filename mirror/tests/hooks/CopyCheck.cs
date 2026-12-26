// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Artitas;
using Common.Components;
using HarmonyLib;
using UnityEngine;
using Xenonauts.Common.Components.Item;
using Xenonauts.GroundCombat;
using Xenonauts.GroundCombat.Components;
using Xenonauts.Strategy.Systems;
using Xenonauts.UI;

/// <summary>
/// What keeps the guest's copy right between two full copies: the cell of a moved item, the world check that finds and
/// repairs differences, a number used again in the frame a copy is cut; and the old copy while the next one is on its way.
/// </summary>
internal static partial class PackCheck
{
    private static object _asked;

    private static bool TakeAsked(object __2, ref bool __result) { _asked = __2; __result = true; return false; }

    private static WeakReference<World> Weak(World w) { return w == null ? null : new WeakReference<World>(w); }

    /// <summary>In Sync(), with its two worlds. <paramref name="carry"/>: one frame of the host, sent and applied.</summary>
    private static void Copies(World host, World guest, Entity soldier, Entity item, Action carry)
    {
        object map = Mod("StateApplier").GetProperty("Map", Any).GetValue(null, null);
        MethodInfo local = Mod("EntityIdMap").GetMethod("GuestIdLive", Any);
        Func<Entity, Entity> twin = e => { int id = (int)local.Invoke(map, new object[] { e.ID }); return id < 0 ? null : guest.EntityManager.GetEntity(id); };
        Func<Entity, string> cell = e => e == null ? "nothing" : e.HasPosition() ? e.Position().value.ToString() : "none";

        // An item goes to another slot: these are the calls of the game's RemoveFromSlot and AddToSlotInternal.
        Entity from = item.Carrier().Value;
        Entity to = ((IEnumerable<Entity>)Do("BattlePack", "SlotsOf", soldier)).First(s => s.ID != from.ID && (s.InventorySlotType().Is(CombatantSlots.Belt()) || s.InventorySlotType().Is(CombatantSlots.Backpack())));
        Action<Entity, Vector3> put = (slot, at) =>
        {
            item.DetachFromCarrier();
            if (item.HasPosition()) { item.RemovePosition(); }
            item.AddPosition(at);
            item.LinkToCarrier(slot);
        };
        put(to, new Vector3(3f, 0f, 1f));
        carry();
        Check("a moved item comes with its cell", item.HasPosition() && cell(twin(item)) == cell(item), cell(item) + " on the host, " + cell(twin(item)) + " on the guest");
        put(from, new Vector3(1f, 0f, 0f));
        carry();
        Check("and again from there", cell(twin(item)) == cell(item), cell(item) + " on the host, " + cell(twin(item)) + " on the guest");
        Entity flier = host.CreateEntity();
        flier.AddPosition(Vector3.zero);
        carry();
        flier.AddPosition(new Vector3(9f, 0f, 9f));
        carry();
        Check("what flies over the globe keeps to its slow lane", Sent.Count == 0 && cell(twin(flier)) != cell(flier), Sent.Count + " changes sent at once");
        flier.Delete();
        carry();

        Again(host, carry, twin);
        Drift(host, guest, carry, twin);
    }

    /// <summary>A number goes to a new thing in the very frame a full copy is cut.</summary>
    private static void Again(World host, Action carry, Func<Entity, Entity> twin)
    {
        Entity old = host.CreateEntity(), gone = host.CreateEntity();
        carry();
        int number = old.ID, unused = gone.ID;
        old.Delete();
        carry();
        Entity next = null;
        for (int i = 0; i < 100 && (next == null || next.ID != number); i++) { next = host.CreateEntity(); }
        gone.Delete();
        carry();
        Check("the number is used again", next.ID == number && !host.EntityManager.IsAlive(unused), "not within 100");
        // Once more, now with the copy cut before the end of the frame, so nothing is heard of the new thing's making.
        next.Delete();
        carry();
        next = null;
        for (int i = 0; i < 200 && (next == null || next.ID != number); i++) { next = host.CreateEntity(); }
        Do("DeltaSender", "OnSaveSerialized");
        carry();
        next.AddName("after the copy");
        carry();
        Check("a new thing with an old number, made as the copy was cut, is still sent", next.ID == number && Sent.Any(o => (int)Of(o, "EntityId") == number), Sent.Count + " changes sent");
        next.Delete();
        carry();
    }

    private static void Drift(World host, World guest, Action carry, Func<Entity, Entity> twin)
    {
        Type watch = Mod("DriftWatch");
        Func<string, object> see = f => AccessTools.Field(watch, f).GetValue(null);
        Action<string, object> set = (f, v) => AccessTools.Field(watch, f).SetValue(null, v);
        MethodInfo check = watch.GetMethod("Check", Any), compare = watch.GetMethod("Compare", Any), report = watch.GetMethod("OnReport", Any);
        var suspects = (IDictionary)see("_suspects");
        var left = (HashSet<long>)see("_left");
        object runner = Bare(Mod("Runner"));
        Type answer = Mod("DriftReportMsg");
        int name = (int)watch.GetMethod("KeyOf", Any).Invoke(null, new object[] { typeof(NameComponent) }), cid = guest.ComponentManager.FindComponentId(typeof(NameComponent));
        Func<int, long> id = e => ((long)e << 32) | (uint)name;
        var h = new Harmony("drift-check");
        h.Patch(AccessTools.PropertyGetter(Mod("ScreenGuard"), "StrategyWorld"), new HarmonyMethod(typeof(PackCheck).GetMethod("HostWorld", Any)));
        h.Patch(watch.GetMethod("Send", Any), new HarmonyMethod(typeof(PackCheck).GetMethod("TakeAsked", Any)));

        // One question of the host's, answered by the guest's own compare. Nothing waits for the clock here.
        Action look = () =>
        {
            set("_passAt", 0L);
            foreach (object s in suspects.Values) { AccessTools.Field(s.GetType(), "DueAt").SetValue(s, 0L); }
            _asked = null;
            check.Invoke(null, new object[] { runner, host, 1000000L, false });
            if (_asked == null) { return; }
            object msg = _asked;
            var diffs = new List<int>();
            object back = Activator.CreateInstance(answer, true);
            AccessTools.Field(answer, "Seq").SetValue(back, Of(msg, "Seq"));
            AccessTools.Field(answer, "Items").SetValue(back, compare.Invoke(null, new object[] { msg, diffs }));
            AccessTools.Field(answer, "Data").SetValue(back, diffs.ToArray());
            report.Invoke(null, new[] { See("SessionHost", "GuestPeerId"), back });
        };
        // Until the check has been round the whole world once more, or gives up trying.
        Func<Action, bool> pass = each =>
        {
            int was = (int)see("_sweeps");
            for (int i = 0; i < 400 && (int)see("_sweeps") == was; i++) { if (each != null) { each(); } look(); }
            return (int)see("_sweeps") > was;
        };
        Action<Entity> spoil = e => guest.ComponentManager.AddComponent(twin(e).ID, cid, new NameComponent { value = "spoilt" });
        Func<string> state = () => suspects.Count + " suspects, " + left.Count + " left, passes " + see("_sweeps") + "; " + string.Join(" | ", Said.Take(3).ToArray());
        try
        {
            watch.GetMethod("Reset", Any).Invoke(null, null);
            watch.GetMethod("NoteGuestReady", Any).Invoke(null, null);
            Entity a = host.CreateEntity(), b = host.CreateEntity(), c = host.CreateEntity(), d = host.CreateEntity();
            foreach (Entity e in new[] { a, b, c, d }) { e.AddName("right " + e.ID); }
            carry();
            Said.Clear();
            Check("the world check gets round", pass(null) && pass(null), state());

            for (int i = 0; i < 40 && !left.Contains(id(a.ID)); i++) { carry(); spoil(a); look(); }
            Check("what three resends do not help is given up on", left.Contains(id(a.ID)) && ((string)watch.GetMethod("Note", Any).Invoke(null, new object[] { true })).Contains("still differ"), state());
            pass(() => { carry(); spoil(a); });
            Check("it stays on the list while it differs", left.Contains(id(a.ID)), state());
            a.AddName("right again");
            carry();
            pass(null);
            Check("a value that is equal again is no longer counted", !left.Contains(id(a.ID)), state());
            for (int i = 0; i < 40 && !suspects.Contains(id(a.ID)); i++) { spoil(a); look(); }
            Check("and the next difference there is found", suspects.Contains(id(a.ID)), state());
            carry();
            pass(null);

            // The thing itself goes, on both PCs.
            left.Add(id(b.ID));
            left.Add(((long)b.ID) << 32);
            int number = b.ID;
            b.Delete();
            carry();
            pass(null);
            Check("what belonged to a thing that is gone is no longer counted", !left.Any(x => (int)(x >> 32) == number), state());

            // A change that still waits to be sent says nothing about the value.
            left.Add(id(c.ID));
            c.AddName("on its way");
            Do("ReplicationSource", "FlushFrame");
            Do("DeltaSender", "FoldFrameOps", host);
            pass(null);
            Check("a value that was not compared stays on the list", left.Contains(id(c.ID)), state());
            carry();
            pass(null);
            Check("until it was", !left.Contains(id(c.ID)), state());

            // The number of a thing that differed goes to a map icon, which the game does not save.
            for (int i = 0; i < 400 && !suspects.Contains(id(d.ID)); i++) { spoil(d); look(); }
            bool found = suspects.Contains(id(d.ID));
            d.AddExcludeFromSerialization();
            Check("a map icon under the number of a difference does not stop the check", found && pass(null) && pass(null) && !suspects.Contains(id(d.ID)), "found " + found + ", " + state());
            d.RemoveExcludeFromSerialization();
            d.Delete();
            carry();
            Check("the thing goes on both sides", twin(d) == null, "still on the guest");
            Check("the world check had no errors", !Said.Any(s => s.StartsWith("ERROR")), state());
        }
        finally
        {
            watch.GetMethod("Reset", Any).Invoke(null, null);
            h.UnpatchAll("drift-check");
            carry();
        }
    }

    /// <summary>The guest's side of a download that is cut off, with three small worlds for the copies. Last of all: it takes back Sync()'s own idea of the guest's world.</summary>
    private static void Holding(string dll)
    {
        _mod = Assembly.LoadFrom(dll);
        var h = new Harmony("holding-check");
        h.Unpatch(AccessTools.PropertyGetter(Mod("SaveReceiver"), "MirrorWorld"), HarmonyPatchType.Prefix, "sync-check");
        foreach (MethodInfo m in Mod("Log").GetMethods(Any).Where(x => x.GetParameters().Length == 2 && x.GetParameters()[0].Name == "level" && x.GetParameters()[1].Name == "message")) { h.Patch(m, new HarmonyMethod(typeof(PackCheck).GetMethod("Hear", Any))); }
        Type receiver = Mod("SaveReceiver"), offer = Mod("SaveOfferMsg"), wire = Mod("NetTransport"), client = Mod("SessionClient");
        FieldInfo mode = Mod("MirrorState").GetField("Mode", Any), live = AccessTools.Field(receiver, "_mirrorWorld"), before = AccessTools.Field(receiver, "_beforeOffer");
        object off = mode.GetValue(null), runner = Bare(Mod("Runner")), link = Activator.CreateInstance(wire);
        FieldInfo role = AccessTools.Field(wire, "_role"), busy = AccessTools.Field(client, "_hostBusy");
        role.SetValue(link, Enum.Parse(role.FieldType, "Guest"));
        AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr").SetValue(runner, new IntPtr(1)); // or Unity says it is null
        AccessTools.Property(Mod("Runner"), "Transport").GetSetMethod(true).Invoke(runner, new[] { link });
        Func<string, World> make = n => { World w = new GlobalWorldConfiguration().Build(); w.Name = n; return w; };
        Func<World> mirror = () => (World)See("SaveReceiver", "MirrorWorld");
        Func<string> at = () => mode.GetValue(null).ToString();
        Action<World> up = w => { before.SetValue(null, null); live.SetValue(null, Weak(w)); mode.SetValue(null, Enum.Parse(mode.FieldType, w == null ? "Off" : "Active")); };
        Action offered = () =>
        {
            object o = Activator.CreateInstance(offer, true);
            AccessTools.Field(offer, "ByteCount").SetValue(o, 100000L);
            AccessTools.Field(offer, "Sha256").SetValue(o, new byte[32]);
            receiver.GetMethod("OnSaveOffer", Any).Invoke(null, new[] { runner, o });
        };
        Action dropped = () => receiver.GetMethod("HoldForRejoin", Any).Invoke(null, null);
        Action<string> fails = why => receiver.GetMethod("FailLoad", Any).Invoke(null, new[] { runner, Enum.Parse(Mod("GuestReadyStatus"), "LoadFailed"), why });
        MethodInfo tick = Mod("ClockFreeze").GetMethod("UpdateTimeOnBasePrefix", Any), act = Mod("BattleMirror").GetMethod("Refuse", Any);
        Func<World, bool> runs = w =>
        {
            object clock = Bare(typeof(TimeTransitionSystem));
            AccessTools.Field(typeof(BaseSystem), "<World>k__BackingField").SetValue(clock, w);
            return (bool)tick.Invoke(null, new[] { clock, null });
        };
        Func<World, bool> acts = w => !(bool)act.Invoke(null, new object[] { w, "a test" });
        Func<World, string> turn = w =>
        {
            object screen = Bare(typeof(GroundCombatUIStateSystem));
            AccessTools.Field(typeof(BaseSystem), "<World>k__BackingField").SetValue(screen, w);
            var can = new object[] { screen, true };
            bool asks = (bool)Mod("BattleMirror").GetMethod("CanEndTurnPrefix", Any).Invoke(null, can);
            bool ends = (bool)Mod("BattleClicks").GetMethod("EndTurnPrefix", Any).Invoke(null, new object[] { screen, true });
            return asks || ends || (bool)can[1] ? "ends" : "held";
        };
        World geo = make("StrategyWorld"), other = make("StrategyWorld"), battle = make("GroundCombatWorld");
        try
        {
            up(geo);
            Check("the guest's map is held, another is not", !runs(geo) && runs(other), "map runs " + runs(geo) + ", other runs " + runs(other));
            offered();
            Check("the old map is held during a download", at() == "Receiving" && !runs(geo) && runs(other), at() + ", map runs " + runs(geo));
            dropped();
            Check("a download cut off gives the old map back, held", at() == "Active" && mirror() == geo && !runs(geo), at() + ", map runs " + runs(geo));
            offered();
            dropped();
            Check("also the second time", at() == "Active" && mirror() == geo && !runs(geo), at() + ", map runs " + runs(geo));
            offered();
            fails("a broken download");
            Check("the old map is held after a failed download", at() == "Detached" && !runs(geo), at() + ", map runs " + runs(geo));
            offered();
            dropped();
            Check("and it is still known when the next one is cut off", at() == "Active" && mirror() == geo, at());
            offered();
            fails("a broken download");
            bool again = (bool)Do("Rejoin", "OnLost", true, "Timeout");
            Do("Rejoin", "Stop", "a test");
            dropped();
            Check("the line drops after a failed download", again && at() == "Active" && mirror() == geo, at() + ", tries again " + again);

            up(null);
            offered();
            Check("a first join has no old map", See("SaveReceiver", "OldCopy") == null, "one");
            dropped();
            Check("a first join that is cut off has nothing to hold", at() == "Detached" && mirror() == null, at());
            up(other);
            offered();
            AccessTools.Property(typeof(World), "Disposed").GetSetMethod(true).Invoke(other, new object[] { true });
            dropped();
            again = (bool)Do("Rejoin", "OnLost", true, "Timeout");
            Do("Rejoin", "Stop", "a test");
            Check("a map the player has left does not come back", at() == "Detached" && mirror() == null && !again, at() + ", tries again " + again);

            // The host is in a battle and its copy cannot be written to disk.
            up(geo);
            busy.SetValue(null, true);
            offered();
            fails("write failed: IOException");
            Check("a battle that cannot be written leaves the map, held", at() == "Active" && mirror() == geo && !runs(geo), at() + ", map runs " + runs(geo));
            Check("nothing of the battle reaches it, and a new copy is asked for later", (bool)See("StateApplier", "_hostLeft") && (bool)See("SessionClient", "_resyncOnReturn"),
                "host left " + See("StateApplier", "_hostLeft") + ", asks " + See("SessionClient", "_resyncOnReturn"));
            up(geo);
            offered();
            before.SetValue(null, null); // as StartLoad: the game was told to load
            fails("no world after the load");
            Check("once a load has begun there is no map to go back to", at() == "Detached" && mirror() == null && (bool)See("SessionClient", "_resyncOnReturn"), at());
            busy.SetValue(null, false);

            // The guest watched this battle already, and a fresh copy of it fails: its map still has to come back afterwards.
            FieldInfo away = Mod("SessionClient").GetField("_hostAway", Any), wants = Mod("SessionClient").GetField("_resyncOnReturn", Any), tries = receiver.GetField("_resyncsSent", Any);
            object triesWas = tries.GetValue(null);
            foreach (bool gone in new[] { true, false })
            {
                foreach (int spent in new[] { 0, 99 })
                {
                    up(battle);
                    offered();
                    before.SetValue(null, null);
                    wants.SetValue(null, false);
                    away.SetValue(null, gone);
                    tries.SetValue(null, spent);
                    fails("no world after the load");
                    Check("a fresh copy that fails " + (gone ? "in the battle: the map is asked for when the host is back" : "on the map: nothing waits for the host") + ", tries " + spent,
                        at() == "Detached" && (bool)wants.GetValue(null) == gone, at() + ", asks " + wants.GetValue(null));
                }
            }
            tries.SetValue(null, triesWas);
            away.SetValue(null, false);
            wants.SetValue(null, false);

            // The host ends the session during a download.
            up(geo);
            offered();
            receiver.GetField("_copyLoaded", Any).SetValue(null, true);
            h.Patch(receiver.GetMethod("HostCopyOpen", Any), new HarmonyMethod(typeof(PackCheck).GetMethod("Yes", Any))); // it asks the game's screens
            receiver.GetMethod("Reset", Any).Invoke(null, null);
            Check("the old map stays read-only when the session ends during a download", at() == "Ended" && mirror() == geo && (bool)See("MirrorState", "HeldLive") && !runs(geo), at() + ", held " + See("MirrorState", "HeldLive"));
            Do("SaveReceiver", "ReleaseCopy");
            Check("and is let go in the end", at() == "Off" && mirror() == null && See("SaveReceiver", "OldCopy") == null, at());

            up(battle);
            Check("the guest's battle does nothing by itself", !acts(battle) && turn(battle) == "held", "acts " + acts(battle) + ", turn " + turn(battle));
            offered();
            Check("nor during a download", !acts(battle) && turn(battle) == "held", "acts " + acts(battle) + ", turn " + turn(battle));
            dropped();
            Check("nor after it was cut off", at() == "Active" && !acts(battle) && turn(battle) == "held", at() + ", acts " + acts(battle) + ", turn " + turn(battle));
            // F6 says "you see it as it happens" of a battle only as long as that is so.
            FieldInfo panel = AccessTools.Field(Mod("CoopPanel"), "_runner");
            object was = panel.GetValue(null);
            Func<bool> follows = () => (bool)Of(Do("CoopPanel", "ReadFacts"), "InBattle");
            panel.SetValue(null, runner);
            Do("StateApplier", "NoteBaselineSeq", 0L); // a copy was offered
            Check("the guest follows the battle", follows(), "no");
            Do("StateApplier", "NoteHostLeft"); // the host unticked "watch", or loads a save
            Check("not once the host stops sending it", !follows(), "still said to be live");
            Do("StateApplier", "NoteBaselineSeq", 0L);
            Check("and again with the next copy", follows(), "no");
            panel.SetValue(null, was);
            // While the line is down the guest may still look around the battle it commanded.
            PropertyInfo squad = AccessTools.Property(Mod("BattleRequests"), "Squad");
            FieldInfo next = Mod("BattleClicks").GetField("_nextCheck", Any); // the clock stands still here, so the wait between two looks is taken out
            Action look = () => { next.SetValue(null, 0f); Do("BattleClicks", "Tick"); };
            Action command = () => { up(battle); squad.GetSetMethod(true).Invoke(null, new[] { Activator.CreateInstance(Mod("BattleSquadMsg"), true) }); look(); };
            Action lost = () => { Do("BattleRequests", "Reset"); Do("Rejoin", "OnLost", true, "Timeout"); dropped(); look(); };
            Func<string> may = () => "commands " + See("BattleClicks", "_on") + ", waits " + See("BattleClicks", "_cut") + ", looks around " + See("BattleView", "_on");
            const string around = "commands False, waits True, looks around True", still = "commands False, waits False, looks around False";
            command();
            lost();
            Check("the guest looks around while the line is down", may() == around, may());
            offered();
            look();
            lost();
            Check("also when the download after it is cut off", may() == around, may());
            Do("Rejoin", "Stop", "a test");
            command();
            offered();
            look();
            Check("not during a download", may() == still, may());
            lost();
            Check("and when a download is the first to be cut off", may() == around, may());
            Do("Rejoin", "Stop", "a test");
            command();
            Do("BattleRequests", "Reset"); // the host closed the list
            look();
            lost();
            Check("a guest that no longer commanded does not", may() == still, may());
            Do("Rejoin", "Stop", "a test");
            look();
            up(null);
            Check("a player alone plays his own battle", acts(battle) && turn(battle) == "ends", "acts " + acts(battle) + ", turn " + turn(battle));
        }
        finally
        {
            up(null);
            mode.SetValue(null, off);
            busy.SetValue(null, false);
            AccessTools.Field(client, "_resyncOnReturn").SetValue(null, false);
            receiver.GetField("_buf", Any).SetValue(null, null);
            AccessTools.Field(receiver, "_resyncsSent").SetValue(null, 0);
            Do("StateApplier", "Reset");
            Do("DeltaSink", "Reset");
            h.UnpatchAll("holding-check");
        }
    }
}
