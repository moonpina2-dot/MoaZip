using System;
using System.IO;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace MoaZip;

// The CLR resolves the optional format readers on first use. Windows supplies
// the desktop runtime. No plug-in search path, codec installer or temp files.
internal static class Bootstrap
{
    private static readonly Assembly Program = typeof(Bootstrap).Assembly;

    private static readonly Dictionary<string, Assembly> Loaded = new(StringComparer.OrdinalIgnoreCase);

    [ModuleInitializer]
    internal static void InstallResolver() =>
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;

    private static Assembly? Resolve(object sender, ResolveEventArgs args)
    {
        var name = new AssemblyName(args.Name).Name;
        if (name == Program.GetName().Name) return Program;
        lock (Loaded)
        {
            if (Loaded.TryGetValue(name, out var assembly)) return assembly;
            var resource = ReadCodec(name);
            if (resource != null) Loaded.Add(name, resource);
            return resource;
        }
    }

    private static Assembly? ReadCodec(string name)
    {
        using var stream = Program.GetManifestResourceStream("Codecs." + name + ".dll");
        if (stream == null) return Core.Accelerated.LoadCodec(name);
        var data = new byte[checked((int)stream.Length)];
        int offset = 0;
        while (offset < data.Length)
        {
            int n = stream.Read(data, offset, data.Length - offset);
            if (n == 0) throw new EndOfStreamException();
            offset += n;
        }
        return Assembly.Load(data);
    }

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(uint processId);

    [STAThread]
    internal static int Main(string[] args)
    {
        if (args.Length > 0 && args[0].ToLowerInvariant() is "a" or "l" or "x" or "t" or
            "--help" or "--version" or "/?" or "-?" or "-h")
        {
            AttachConsole(uint.MaxValue);
            return CommandLine.Commands.Run(args);
        }
        return OpenWindow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int OpenWindow()
    {
        if (System.Windows.Application.ResourceAssembly == null) System.Windows.Application.ResourceAssembly = Program;
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}

// Entry point for the native single-file build. Native and managed command
// lines share Environment.GetCommandLineArgs, including quoted Unicode names.
[ComVisible(true), ClassInterface(ClassInterfaceType.AutoDispatch)]
public sealed class HostedApp
{
    public int Run()
    {
        AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
        AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
        var args = Environment.GetCommandLineArgs();
        var arguments = new string[Math.Max(0, args.Length - 1)];
        if (arguments.Length > 0) Array.Copy(args, 1, arguments, 0, arguments.Length);
        return Bootstrap.Main(arguments);
    }
}
