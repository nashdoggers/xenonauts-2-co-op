// Xenonauts 2 Co-op: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Artitas;
using Artitas.Utils;
using Common.Input;
using Common.Input.DataStructures;
using Common.Scripts;
using Common.Systems;
using Common.UI.Elements;
using HarmonyLib;
using Strategy.UI.Elements;
using UnityEngine;

/// <summary>
/// The mouse wheel over the mod's windows, and Enter in the chat, with the game's own reader and the mod's own
/// code. The mouse stays at the top left: a program without the game's engine has it there.
/// </summary>
internal static partial class PackCheck
{
    private static int _reports, _frame, _enterAt = -1;
    private static bool _box, _typing;

    private static void Inputs()
    {
        var h = new Harmony("input-check");
        Func<string, HarmonyMethod> mine = name => new HarmonyMethod(typeof(PackCheck).GetMethod(name, Any));
        h.Patch(AccessTools.PropertyGetter(typeof(Input), "mouseScrollDelta"), postfix: mine("OneNotch"));
        h.Patch(typeof(MouseScrollReport).GetConstructors()[0], postfix: mine("CountReport"));
        Mod("PanelInputGuard").GetMethod("Apply", Any).Invoke(null, new object[] { h });

        Type panel = Mod("CoopPanel"), pack = Mod("BattlePackView");
        FieldInfo shown = panel.GetField("_visible", Any), at = panel.GetField("_winRect", Any), open = pack.GetField("_open", Any), where = pack.GetField("_rect", Any);
        object was = at.GetValue(null), wasPack = where.GetValue(null);
        Rect under = new Rect(-20f, -20f, 460f, 300f), beside = new Rect(300f, 300f, 460f, 300f);
        try
        {
            Check("the wheel reaches the game while no window is open", Turn() == 1, "reports " + _reports);
            shown.SetValue(null, true);
            at.SetValue(null, beside);
            Check("the wheel reaches the game beside the F6 window", Turn() == 1, "reports " + _reports);
            at.SetValue(null, under);
            Check("the wheel over the F6 window does not reach the game", Turn() == 0, "reports " + _reports);
            shown.SetValue(null, false);
            where.SetValue(null, under);
            Check("the wheel reaches the game while the pack window is closed", Turn() == 1, "reports " + _reports);
            open.SetValue(null, true);
            Check("the wheel over the pack window does not reach the game", Turn() == 0, "reports " + _reports);
        }
        finally
        {
            shown.SetValue(null, false);
            open.SetValue(null, false);
            at.SetValue(null, was);
            where.SetValue(null, wasPack);
        }

        // The F6 window asks this before it draws the part. Without a list the part is not drawn at all.
        FieldInfo asking = Mod("ResearchPanel").GetField("_asking", Any);
        asking.SetValue(null, 7);
        Check("the research part goes away with the session", !(bool)Mod("ResearchPanel").GetMethod("Visible", Any).Invoke(null, new object[] { false, false }), "still listed");
        Check("and takes its open question along", (int)asking.GetValue(null) == 0, "asks about " + asking.GetValue(null));

        // What the host may keep to itself has to be there before the friend is.
        Type build = Mod("BuildLink"), time = Mod("TimeLink");
        FieldInfo buildRunner = build.GetField("_uiRunner", Any), timeRunner = time.GetField("_runner", Any), count = time.GetField("_pauseCount", Any), role = Mod("NetTransport").GetField("_role", Any), seat = Mod("SessionHost").GetField("_guestPeerId", Any);
        object wire = AccessTools.PropertyGetter(_runner.GetType(), "Transport").Invoke(_runner, null);
        object[] old = { buildRunner.GetValue(null), timeRunner.GetValue(null), count.GetValue(null), role.GetValue(wire), seat.GetValue(null) };
        Func<string> parts = () => "Base orders " + Do("BuildLink", "PanelVisible") + ", Time " + Do("TimeLink", "PanelVisible");
        try
        {
            buildRunner.SetValue(null, _runner);
            timeRunner.SetValue(null, _runner);
            count.SetValue(null, AccessTools.FieldRefAccess<Xenonauts.Strategy.Systems.TimeTransitionSystem, int>("_pauseCounter"));
            seat.SetValue(null, -1);
            role.SetValue(wire, Enum.Parse(role.FieldType, "Host"));
            string hosting = parts();
            role.SetValue(wire, Enum.Parse(role.FieldType, "None"));
            string alone = parts();
            Check("F6 has the parts for building and time before a friend is there", hosting == "Base orders True, Time True", hosting);
            Check("and has neither while nobody hosts", alone == "Base orders False, Time False", alone);
            Check("there is no clock to stop for nobody", !(bool)See("TimeLink", "HostMayPause"), "Pause is offered");
        }
        finally
        {
            buildRunner.SetValue(null, old[0]);
            timeRunner.SetValue(null, old[1]);
            count.SetValue(null, old[2]);
            role.SetValue(wire, old[3]);
            seat.SetValue(null, old[4]);
        }

        // Enter on the map. What the keyboard, the game's boxes and the connection say is made up here.
        Type social = Mod("SocialInput");
        h.Patch(AccessTools.Method(social, "Poll"), transpiler: mine("OwnFrames"));
        h.Patch(AccessTools.Method(typeof(Input), "GetKeyDown", new[] { typeof(KeyCode) }), postfix: mine("FakeEnterDown"));
        h.Patch(AccessTools.Method(social, "GameWantsEnter"), postfix: mine("FakeBox"));
        h.Patch(AccessTools.Method(social, "GameTyping"), postfix: mine("FakeTyping"));
        h.Patch(AccessTools.PropertyGetter(Mod("ScreenGuard"), "IsOnStrategy"), postfix: mine("Always"));
        h.Patch(AccessTools.PropertyGetter(Mod("SocialLink"), "Enabled"), postfix: mine("Always"));
        h.Patch(AccessTools.PropertyGetter(Mod("SocialLink"), "Peer"), postfix: mine("Someone"));
        _frame = 100;
        foreach (bool typing in new[] { false, true })
        {
            string what = typing ? "ends typing in the game" : "closes a box of the game";
            Check("Enter that " + what + " leaves the chat shut, the game first", !Press(typing, true), "it opened");
            Check("Enter that " + what + " leaves the chat shut, the mod first", !Press(typing, false), "it opened");
            Check("the next Enter opens the chat", Press(null, true), "it stayed shut");
        }
        h.UnpatchAll("input-check");
        Messages();
    }

    /// <summary>Enter on a message of the mod, with the game's own window. Its words and the player's settings are made up.</summary>
    private static void Messages()
    {
        var h = new Harmony("message-check");
        Func<string, HarmonyMethod> mine = name => new HarmonyMethod(typeof(PackCheck).GetMethod(name, Any));
        h.Patch(typeof(Xenonauts.StaticLocalization).GetMethods(Any).First(m => m.Name == "op_Implicit" && m.ReturnType == typeof(string)), mine("AnyWord"));
        h.Patch(AccessTools.Method(typeof(XenonautsInputMapExtensions), "TestAction"), mine("NoSettings"));
        try
        {
            var ok = (DialogBoxCallbacks)Do("PopupLink", "OkButton");
            Check("a message of the mod has the one button of the game's own", ok.Count() == 1 && ok.ContainsKey(DialogSystem.ACCEPT), "it has " + ok.Count());
            Check("Enter closes a message of the mod", Answered(ok, KeyCode.Return, null), "it stayed");
            Check("so does Space", Answered(ok, KeyCode.Space, null), "it stayed");
            Check("another key does not", !Answered(ok, KeyCode.A, null), "it closed");
            // A test that cuts a story off has to close its window too: the story itself did not get to that.
            Check("the game gives Enter to the window of a story first", !Answered(ok, KeyCode.Return, true), "it closed");
            Check("and to the message once that window is gone", Answered(ok, KeyCode.Return, false), "it stayed");
        }
        finally { h.UnpatchAll("message-check"); }
    }

    /// <summary>A key goes down while a message is open, and a story's window that shows or has gone comes before it. Did the message take it as its answer?</summary>
    private static bool Answered(DialogBoxCallbacks buttons, KeyCode key, bool? story)
    {
        var press = new KeyboardCodeStateReport(Vector2.zero, KeyState.Down, key, Modifiers.None);
        if (story != null)
        {
            var talk = new CharacterDialogueElement();
            SetOn(talk, "IsVisible", story.Value);
            talk.Handle(press);
        }
        var box = new GenericModalElement();
        SetOn(box, "Params", GenericModalElement.Parameters.Custom("title", "text", false, buttons, default(Optional<Common.Commands.DialogTimeoutData>)));
        SetOn(box, "Active", true);
        try { box.Handle(press); }
        catch (NullReferenceException) { } // answered, and no world to tell
        return (bool)AccessTools.Field(typeof(GenericModalElement), "_resolved").GetValue(box);
    }

    /// <summary>The game sets these itself when a window opens, in a base class.</summary>
    private static void SetOn(object window, string property, object value)
    {
        FieldInfo f = null;
        for (Type t = window.GetType(); f == null; t = t.BaseType) { f = t.GetField("<" + property + ">k__BackingField", Any | BindingFlags.DeclaredOnly); }
        f.SetValue(window, value);
    }

    private static IInputSettingsProvider _noSettings;
    private static bool AnyWord(ref string __result) { __result = "OK"; return false; }
    private static void NoSettings(ref IInputSettingsProvider __2)
    {
        if (__2 != null) { return; }
        if (_noSettings == null)
        {
            Type real = typeof(IInputSettingsProvider).Assembly.GetTypes().First(t => !t.IsAbstract && typeof(IInputSettingsProvider).IsAssignableFrom(t));
            _noSettings = (IInputSettingsProvider)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(real);
        }
        __2 = _noSettings;
    }

    /// <summary>One notch of the wheel. How many reports the game makes of it.</summary>
    private static int Turn()
    {
        _reports = 0;
        try { AccessTools.Method(typeof(InputSystem), "GenerateMouseScrollReport").Invoke(new InputSystem(), new object[] { Common.Input.DataStructures.Modifiers.None }); }
        catch (TargetInvocationException ex) { if (!(ex.InnerException is NullReferenceException)) { throw; } } // no world to tell
        return _reports;
    }

    /// <summary>Enter goes down while a box is open, or a text box has the keyboard, or neither. Did the chat open?</summary>
    private static bool Press(bool? typing, bool gameFirst)
    {
        Type social = Mod("SocialInput");
        object guard = social.GetField("Guard", Any).GetValue(null);
        Action poll = () => { _frame++; social.GetMethod("Poll", Any).Invoke(null, null); };
        for (int i = 0; i < 5; i++) { poll(); }
        _box = typing == false;
        _typing = typing == true;
        for (int i = 0; i < 5; i++) { poll(); }
        _enterAt = _frame + 1;
        if (gameFirst) { _box = _typing = false; } // the game's Update has run in that frame
        poll();
        _box = _typing = false;
        poll();
        bool open = (bool)guard.GetType().GetProperty("Open").GetValue(guard, null);
        guard.GetType().GetMethod("Stop").Invoke(guard, null);
        return open;
    }

    private static void OneNotch(ref Vector2 __result) { __result = new Vector2(0f, 1f); }
    private static void CountReport() { _reports++; }
    private static int FrameNow() { return _frame; }
    /// <summary>The engine counts no frames here, and its own counter cannot be patched.</summary>
    private static IEnumerable<CodeInstruction> OwnFrames(IEnumerable<CodeInstruction> code)
    {
        return Transpilers.MethodReplacer(code, AccessTools.PropertyGetter(typeof(Time), "frameCount"), typeof(PackCheck).GetMethod("FrameNow", Any));
    }
    private static void FakeEnterDown(KeyCode __0, ref bool __result) { __result = __0 == KeyCode.Return && _enterAt == _frame; }
    private static void FakeBox(ref bool __result) { __result = _box; }
    private static void FakeTyping(ref bool __result) { __result = _typing; }
    private static void Always(ref bool __result) { __result = true; }
    private static void Someone(ref int __result) { __result = 0; }
}
