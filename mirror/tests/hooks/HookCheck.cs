// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;

/// <summary>
/// Attaches every hook of the mod to the real game code, without starting the game.
/// HookCheck.exe &lt;X2Coop.dll&gt; &lt;the game's Managed folder&gt;. Exit code 0: every hook fits.
/// A hook with a wrong name or argument is only a line in the log when the game runs, and its feature is silently gone.
/// </summary>
internal static class HookCheck
{
    private static readonly List<string> Bad = new List<string>(), Open = new List<string>();
    private static string _managed, _now = "?";

    private static int Main(string[] a)
    {
        _managed = a[1];
        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string f = Path.Combine(_managed, new AssemblyName(e.Name).Name + ".dll");
            return File.Exists(f) ? Assembly.LoadFrom(f) : null;
        };
        StandIns(Environment.GetEnvironmentVariable("HOOK_CHECK_STAND_INS"));
        return Run(Path.GetFullPath(a[0]));
    }

    [DllImport("mono-2.0-bdwgc.dll", CallingConvention = CallingConvention.Cdecl)] private static extern void mono_add_internal_call(string name, IntPtr code);

    private static void StandIns(string pointers)
    {
        if (string.IsNullOrEmpty(pointers)) { return; }
        string[] p = pointers.Split(',');
        IntPtr nothing = new IntPtr(long.Parse(p[0])), text = new IntPtr(long.Parse(p[1]));
        foreach (string f in Directory.GetFiles(_managed, "UnityEngine*.dll"))
        {
            Type[] types;
            try { types = Assembly.LoadFrom(f).GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }
            foreach (Type t in types)
            {
                foreach (MethodInfo m in t.GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if ((m.GetMethodImplementationFlags() & MethodImplAttributes.InternalCall) == 0) { continue; }
                    mono_add_internal_call(t.FullName.Replace('+', '/') + "::" + m.Name, m.ReturnType == typeof(string) ? text : nothing);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string dll)
    {
        Assembly mod = Assembly.LoadFrom(dll);
        var own = new Harmony("hook-check-log");
        own.Patch(AccessTools.Method(mod.GetType("X2Coop.Log", true), "Write"), new HarmonyMethod(typeof(HookCheck), "Line"));
        var patcher = new Harmony("hook-check");
        int classes = 0;
        foreach (Type t in mod.GetTypes().OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            foreach (MethodInfo m in t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (m.Name != "Apply") { continue; }
                ParameterInfo[] p = m.GetParameters();
                if (p.Length != 1 || p[0].ParameterType != typeof(Harmony)) { continue; }
                classes++;
                _now = t.Name;
                try { m.Invoke(null, new object[] { patcher }); }
                catch (TargetInvocationException ex) { Bad.Add(_now + ": " + ex.InnerException); }
            }
        }
        int hooks = 0;
        foreach (MethodBase target in Harmony.GetAllPatchedMethods().ToArray())
        {
            Patches all = Harmony.GetPatchInfo(target);
            foreach (Patch x in all.Prefixes.Concat(all.Postfixes).Concat(all.Finalizers).Where(x => x.owner == "hook-check")) { hooks++; Fits(target, x.PatchMethod); }
            hooks += all.Transpilers.Count(x => x.owner == "hook-check");
        }
        var hooked = new HashSet<MethodBase>(Harmony.GetAllPatchedMethods());
        foreach (MethodBase target in hooked) { Replaced(target, hooked); }
        Console.WriteLine("classes with hooks " + classes + ", hooks attached " + hooks + ", problems " + Bad.Count);
        foreach (string o in Open.Distinct()) { Console.WriteLine("ONLY IN THE GAME " + o); }
        foreach (string b in Bad) { Console.WriteLine("PROBLEM " + b); }
        return Bad.Count == 0 && hooks > 0 ? 0 : 1;
    }

    // Everything the mod says while it attaches. What goes wrong is a WARN or an ERROR.
    private static bool Line(string level, string message)
    {
        // Some classes of the game need a loaded campaign before they can be touched. Only the game can tell for these.
        if (level == "ERROR" && message != null && message.Contains("TypeInitializationException")) { Open.Add(message.Substring(0, message.IndexOf(": System."))); }
        else if (level == "WARN" && Open.Count > 0 && message != null && message.EndsWith(Open[Open.Count - 1].Split(' ').Last(), StringComparison.Ordinal)) { }
        else if (level != "INFO") { Bad.Add(_now + " [" + level + "] " + message); }
        return false;
    }

    // Harmony hands over arguments by number without checking that they fit.
    private static void Fits(MethodBase target, MethodInfo hook)
    {
        ParameterInfo[] has = target.GetParameters();
        foreach (ParameterInfo p in hook.GetParameters())
        {
            Type want = Bare(p.ParameterType), got;
            int n;
            if (p.Name.StartsWith("___", StringComparison.Ordinal))
            {
                FieldInfo f = AccessTools.Field(target.DeclaringType, p.Name.Substring(3));
                if (f == null) { Say(target, hook, "there is no field " + p.Name.Substring(3)); continue; }
                got = f.FieldType;
            }
            else if (p.Name == "__instance") { got = target.DeclaringType; if (target.IsStatic) { Say(target, hook, "__instance of a static method"); continue; } }
            else if (p.Name == "__result")
            {
                got = target is MethodInfo ? ((MethodInfo)target).ReturnType : typeof(void);
                if (got == typeof(void)) { Say(target, hook, "__result of a method that returns nothing"); continue; }
            }
            else if (p.Name.StartsWith("__", StringComparison.Ordinal) && int.TryParse(p.Name.Substring(2), out n))
            {
                if (n >= has.Length) { Say(target, hook, p.Name + " but there are only " + has.Length + " arguments"); continue; }
                got = has[n].ParameterType;
            }
            else if (p.Name.StartsWith("__", StringComparison.Ordinal)) { continue; }
            else
            {
                ParameterInfo same = has.FirstOrDefault(x => x.Name == p.Name);
                if (same == null) { Say(target, hook, "there is no argument " + p.Name); continue; }
                got = same.ParameterType;
            }
            got = Bare(got);
            bool ok = want == got || want == typeof(object) || (!got.IsValueType && !want.IsValueType && want.IsAssignableFrom(got) && !p.ParameterType.IsByRef)
                || (p.Name == "__instance" && want.IsAssignableFrom(got));
            if (!ok) { Say(target, hook, p.Name + " is a " + got.Name + ", the hook expects a " + want.Name); }
        }
    }

    // A hook on a virtual method does not run for a class that replaces the method.
    private static void Replaced(MethodBase target, HashSet<MethodBase> hooked)
    {
        if (!target.IsVirtual || target.IsFinal || target.DeclaringType.IsGenericType) { return; }
        Type[] args = target.GetParameters().Select(p => p.ParameterType).ToArray();
        foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type[] types;
            try { types = a.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }
            foreach (Type t in types.Where(t => t != target.DeclaringType && target.DeclaringType.IsAssignableFrom(t) && !t.IsInterface))
            {
                MethodInfo m = t.GetMethod(target.Name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, args, null);
                if (m != null && !hooked.Contains(m)) { Console.WriteLine("REPLACED " + target.DeclaringType.Name + "." + target.Name + " by " + t.Name); }
            }
        }
    }

    private static Type Bare(Type t) { return t.IsByRef ? t.GetElementType() : t; }

    private static void Say(MethodBase target, MethodInfo hook, string what)
    {
        Bad.Add(hook.DeclaringType.Name + "." + hook.Name + " on " + target.DeclaringType.Name + "." + target.Name + ": " + what);
    }
}
