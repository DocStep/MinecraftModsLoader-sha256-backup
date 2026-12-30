using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Avalonia;

namespace ModLoader.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args) => Startup.Run(args);
}

internal static class Startup
{
    private static readonly string LibDir = Path.Combine(AppContext.BaseDirectory, "lib");

    public static int Run(string[] args)
    {
        AssemblyLoadContext.Default.Resolving += ResolveFromLib;
        TrySetNativeResolver(typeof(Startup).Assembly);
        if (args.Contains("--self-test", StringComparer.OrdinalIgnoreCase))
            return RunSelfTest();
        return RunApp(args);
    }

    private static int RunApp(string[] args) => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    private static int RunSelfTest()
    {
        try
        {
            foreach (var name in new[]
                     {
                         "Avalonia.Base", "Avalonia.Controls", "Avalonia.Win32", "Avalonia.Skia",
                         "Avalonia.Themes.Fluent", "SkiaSharp", "ModLoader.Core"
                     })
            {
                var assembly = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(name));
                if (string.IsNullOrWhiteSpace(assembly.Location) || !File.Exists(assembly.Location)) return 3;
            }
            if (Directory.Exists(LibDir))
            {
                foreach (var native in new[] { "libSkiaSharp.dll", "libHarfBuzzSharp.dll", "av_libglesv2.dll" })
                {
                    if (!NativeLibrary.TryLoad(Path.Combine(LibDir, native), out var handle)) return 2;
                    NativeLibrary.Free(handle);
                }
            }
            return 0;
        }
        catch
        {
            return 3;
        }
    }

    private static Assembly? ResolveFromLib(AssemblyLoadContext context, AssemblyName name)
    {
        if (string.IsNullOrWhiteSpace(name.Name)) return null;
        var path = Path.Combine(LibDir, name.Name + ".dll");
        if (!File.Exists(path)) return null;
        var assembly = context.LoadFromAssemblyPath(path);
        TrySetNativeResolver(assembly);
        return assembly;
    }

    private static void TrySetNativeResolver(Assembly assembly)
    {
        try { NativeLibrary.SetDllImportResolver(assembly, ResolveNative); }
        catch (InvalidOperationException) { }
    }

    private static IntPtr ResolveNative(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        foreach (var fileName in new[] { libraryName, libraryName + ".dll" })
        {
            var path = Path.Combine(LibDir, fileName);
            if (File.Exists(path) && NativeLibrary.TryLoad(path, assembly, searchPath, out var handle))
                return handle;
        }
        return IntPtr.Zero;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
