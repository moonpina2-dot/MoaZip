#nullable enable
using System;
using System.Reflection;
using System.Runtime.InteropServices;

namespace MoaZip;

// Test-only entry point for the native Windows host. The harness loads its
// normal project reference and calls the exported engine from this process.
[ComVisible(true), ClassInterface(ClassInterfaceType.AutoDispatch)]
public sealed class HostedApp
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string? name);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(uint processId);

    public int Run()
    {
        try
        {
            AttachConsole(uint.MaxValue);
            AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
            AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
            if (GetProcAddress(GetModuleHandleW(null), "MoaArchive") == IntPtr.Zero)
                throw new InvalidOperationException("Missing native archive export");
            var entry = Assembly.GetExecutingAssembly().EntryPoint!;
            var parameters = entry.GetParameters().Length == 0 ? null : new object[] { Array.Empty<string>() };
            return (int)entry.Invoke(null, parameters)!;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
