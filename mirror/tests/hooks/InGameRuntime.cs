// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.IO;
using System.Runtime.InteropServices;

/// <summary>InGameRuntime.exe &lt;game folder&gt; &lt;program.exe&gt; [arguments]: runs a program in the Mono runtime the game brings along.</summary>
internal static class InGameRuntime
{
    private const string Mono = "mono-2.0-bdwgc.dll";
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryW(string path);
    [DllImport(Mono, CallingConvention = CallingConvention.Cdecl)] private static extern void mono_set_dirs(string lib, string etc);
    [DllImport(Mono, CallingConvention = CallingConvention.Cdecl)] private static extern void mono_set_assemblies_path(string path);
    [DllImport(Mono, CallingConvention = CallingConvention.Cdecl)] private static extern void mono_config_parse(string file);
    [DllImport(Mono, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr mono_jit_init_version(string name, string version);
    [DllImport(Mono, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr mono_domain_assembly_open(IntPtr domain, string file);
    [DllImport(Mono, CallingConvention = CallingConvention.Cdecl)] private static extern int mono_jit_exec(IntPtr domain, IntPtr assembly, int argc, string[] argv);

    [DllImport(Mono, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr mono_string_new(IntPtr domain, string text);

    // Unity's engine functions exist only inside the game. These stand in for all of them: nothing, or a folder name.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr StandIn();
    private static IntPtr _domain;
    private static string _folder;
    private static readonly StandIn Nothing = () => IntPtr.Zero, Text = () => mono_string_new(_domain, _folder);

    private static int Main(string[] a)
    {
        string mono = Path.Combine(a[0], "MonoBleedingEdge"), managed = Path.Combine(a[0], "Xenonauts2_Data", "Managed");
        if (LoadLibraryW(Path.Combine(mono, "EmbedRuntime", Mono)) == IntPtr.Zero) { Console.WriteLine("the game's runtime did not load: " + Marshal.GetLastWin32Error()); return 3; }
        mono_set_dirs(managed, Path.Combine(mono, "etc"));
        mono_set_assemblies_path(managed);
        mono_config_parse(null);
        IntPtr domain = mono_jit_init_version("hook-check", "v4.0.30319");
        _domain = domain;
        _folder = Path.GetDirectoryName(Path.GetFullPath(a[1])).Replace('\\', '/');
        Environment.SetEnvironmentVariable("HOOK_CHECK_STAND_INS", Marshal.GetFunctionPointerForDelegate(Nothing) + "," + Marshal.GetFunctionPointerForDelegate(Text));
        IntPtr program = mono_domain_assembly_open(domain, Path.GetFullPath(a[1]));
        if (program == IntPtr.Zero) { Console.WriteLine("the program did not load"); return 3; }
        var argv = new string[a.Length - 1];
        Array.Copy(a, 1, argv, 0, argv.Length);
        int code = mono_jit_exec(domain, program, argv.Length, argv);
        Console.Out.Flush();
        Environment.Exit(code);
        return code;
    }
}
