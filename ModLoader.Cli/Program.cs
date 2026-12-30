using ModLoader.Core;

namespace ModLoader.Cli;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintHelp();
            return args.Length == 0 ? 1 : 0;
        }

        var command = args[0].ToLowerInvariant();
        var options = new DownloadOptions();
        var positionals = new List<string>();
        var cleanModsSet = false;
        var cleanResourcepacksSet = false;
        var cleanShadersSet = false;
        var modsSet = false;
        var resourcepacksSet = false;
        var shadersSet = false;

        switch (command)
        {
            case "collection": options.SourceKind = SourceKind.Collection; break;
            case "list": options.SourceKind = SourceKind.List; break;
            case "modpack": options.SourceKind = SourceKind.Modpack; break;
            case "excel": options.SourceKind = SourceKind.Excel; break;
            case "sheet":
            case "googlesheet":
            case "google-sheet": options.SourceKind = SourceKind.GoogleSheet; break;
            case "patch": options.SourceKind = SourceKind.List; break;
            default:
                Console.Error.WriteLine($"Unknown command '{command}'. Use --help.");
                return 1;
        }

        for (var i = 1; i < args.Length; i++)
        {
            var a = args[i];
            string? Next() => i + 1 < args.Length ? args[++i] : null;

            switch (a.ToLowerInvariant())
            {
                case "--root": options.ClientRoot = Next() ?? options.ClientRoot; break;
                case "--mc": case "--version": options.McVersion = Next() ?? options.McVersion; break;
                case "--loader": options.Loader = Loaders.Normalize(Next() ?? options.Loader); break;
                case "--source": options.SourceInput = Next() ?? options.SourceInput; break;
                case "--types":
                    options.DownloadMods = options.DownloadResourcepacks = options.DownloadShaders = false;
                    modsSet = resourcepacksSet = shadersSet = true;
                    foreach (var t in (Next() ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (t.Equals("mods", StringComparison.OrdinalIgnoreCase)) options.DownloadMods = true;
                        else if (t.Equals("resourcepacks", StringComparison.OrdinalIgnoreCase)) options.DownloadResourcepacks = true;
                        else if (t.Equals("shaders", StringComparison.OrdinalIgnoreCase)) options.DownloadShaders = true;
                    }
                    break;
                case "--no-mods": options.DownloadMods = false; modsSet = true; break;
                case "--no-resourcepacks": options.DownloadResourcepacks = false; resourcepacksSet = true; break;
                case "--no-shaders": options.DownloadShaders = false; shadersSet = true; break;
                case "--clean-mods": options.CleanMods = true; cleanModsSet = true; break;
                case "--no-clean-mods": options.CleanMods = false; cleanModsSet = true; break;
                case "--clean-resourcepacks": options.CleanResourcepacks = true; cleanResourcepacksSet = true; break;
                case "--no-clean-resourcepacks": options.CleanResourcepacks = false; cleanResourcepacksSet = true; break;
                case "--clean-shaders": options.CleanShaders = true; cleanShadersSet = true; break;
                case "--no-clean-shaders": options.CleanShaders = false; cleanShadersSet = true; break;
                case "--no-deps": options.WithDeps = false; break;
                case "--releases-only": options.ReleasesOnly = true; break;
                case "--no-auto-rebuild": options.AutoRebuild = false; break;
                case "--auto-rebuild": options.AutoRebuild = true; break;
                case "--no-auto-rebuild-downloads": options.AutoRebuildDownloads = false; break;
                case "--auto-rebuild-downloads": options.AutoRebuildDownloads = true; break;
                case "--auto-rebuild-mode": options.AutoRebuildMode = AutoRebuildModes.Normalize(Next()); break;
                default:
                    if (a.StartsWith("--"))
                    {
                        Console.Error.WriteLine($"Unknown option '{a}'. Use --help.");
                        return 1;
                    }
                    positionals.Add(a);
                    break;
            }
        }

        _ = modsSet; _ = resourcepacksSet; _ = shadersSet;
        _ = cleanModsSet; _ = cleanResourcepacksSet; _ = cleanShadersSet;

        if (command == "list")
        {
            if (positionals.Count == 0)
            {
                var defaultFile = Path.Combine(Environment.CurrentDirectory, "mods.txt");
                if (!File.Exists(defaultFile))
                {
                    Console.Error.WriteLine("No mod list given and mods.txt not found in current directory.");
                    return 1;
                }
                options.SourceInput = defaultFile;
            }
            else if (positionals.Count == 1)
            {
                options.SourceInput = positionals[0];
            }
            else
            {
                options.SourceInput = string.Join("\n", positionals.Select(p => p.Replace("#", "#")));
            }
        }
        else if (positionals.Count > 0 && string.IsNullOrWhiteSpace(options.SourceInput))
        {
            options.SourceInput = positionals[0];
        }

        if (command == "patch")
        {
            var jar = positionals.FirstOrDefault() ?? options.SourceInput;
            if (string.IsNullOrWhiteSpace(jar) || !File.Exists(jar))
            {
                Console.Error.WriteLine("Select an existing jar: ModLoader.Cli patch <file.jar> --mc <version> [--root <dir>]");
                return 1;
            }
            if (string.IsNullOrWhiteSpace(options.McVersion))
            {
                Console.Error.WriteLine("Target Minecraft version is required: --mc <version>");
                return 1;
            }
            var patchRoot = string.IsNullOrWhiteSpace(options.ClientRoot) ? Environment.CurrentDirectory : options.ClientRoot;
            try
            {
                var result = JarVersionPatcher.Patch(jar, patchRoot, options.McVersion);
                Console.WriteLine($"Patched {result.Record.File} for MC {options.McVersion}");
                foreach (var change in result.Changes) Console.WriteLine($"  {change}");
                Console.WriteLine($"Backup: {result.BackupPath}");
                Console.WriteLine($"Tracker: {JarVersionPatcher.TrackerPath(patchRoot)}");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Patch failed: {ex.Message}");
                return 1;
            }
        }

        if (!Loaders.All.Contains(options.Loader))
        {
            Console.Error.WriteLine($"Invalid loader '{options.Loader}'. Use: {string.Join(", ", Loaders.All)}");
            return 1;
        }
        if (string.IsNullOrWhiteSpace(options.SourceInput))
        {
            Console.Error.WriteLine("Missing source argument. Use --help.");
            return 1;
        }

        using var client = new ModrinthClient();
        if (options.SourceKind is SourceKind.Collection or SourceKind.List)
        {
            if (options.SourceKind == SourceKind.Collection)
                options.SourceInput = ReadUrlFileIfNeeded(options.SourceInput);
        }
        if (options.SourceKind == SourceKind.Modpack)
            options.SourceInput = ReadUrlFileIfNeeded(options.SourceInput);
        if (options.SourceKind == SourceKind.GoogleSheet)
            options.SourceInput = ReadUrlFileIfNeeded(options.SourceInput);

        if (string.IsNullOrWhiteSpace(options.McVersion))
        {
            try
            {
                options.McVersion = await client.GetLatestMinecraftVersionAsync() ?? "";
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Could not fetch latest Minecraft version: {ex.Message}");
                return 1;
            }
        }
        if (string.IsNullOrWhiteSpace(options.ClientRoot))
            options.ClientRoot = Environment.CurrentDirectory;

        Console.WriteLine($"Mode: {options.SourceKind} | MC {options.McVersion} | {options.Loader} | root {options.ClientRoot} | auto-rebuild={(options.AutoRebuild ? "on" : "off")} downloads={(options.AutoRebuildDownloads ? "on" : "off")} mode={AutoRebuildModes.Display(options.AutoRebuildMode)}");
        Console.WriteLine($"Targets: mods={(options.DownloadMods ? "on" : "off")} (clean={(options.CleanMods ? "on" : "off")}), " +
                          $"resourcepacks={(options.DownloadResourcepacks ? "on" : "off")} (clean={(options.CleanResourcepacks ? "on" : "off")}), " +
                          $"shaders={(options.DownloadShaders ? "on" : "off")} (clean={(options.CleanShaders ? "on" : "off")})");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        var downloader = new ModDownloader(client);
        try
        {
            var summary = await downloader.RunAsync(options, Console.WriteLine, cts.Token);
            return summary.Failed > 0 ? 1 : 0;
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("Cancelled.");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static string ReadUrlFileIfNeeded(string input)
    {
        var s = input.Trim().Trim('"');
        if (File.Exists(s) && Path.GetExtension(s).Equals(".url", StringComparison.OrdinalIgnoreCase))
        {
            var match = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(s), @"https?://\S+");
            if (match.Success) return match.Value.Trim();
        }
        return input;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
Usage:
  ModLoader.Cli collection <link-or-id> [options]
  ModLoader.Cli list [file-or-slug ...] [options]
  ModLoader.Cli modpack <link> [options]
  ModLoader.Cli excel <file.xlsx> [options]
  ModLoader.Cli sheet <google-sheets-link> [options]
  ModLoader.Cli patch <file.jar> --mc <version> [--root <dir>]

Options:
  --root <dir>              Client root; folders are <root>\mods, <root>\resourcepacks, <root>\shaders (default: current dir)
  --mc <version>            Minecraft version (default: latest Modrinth release)
  --loader <name>           fabric | quilt | forge | neoforge | liteloader | modloader | rift | ornithe | legacy-fabric | nilloader (default: fabric)
  --types <list>            Comma list of mods,resourcepacks,shaders (default: all)
  --no-mods | --no-resourcepacks | --no-shaders
  --clean-mods              Clean mods folder before download (default: on)
  --no-clean-mods
  --clean-resourcepacks     Clean resourcepacks folder before download (default: off)
  --clean-shaders           Clean shaders folder before download (default: off)
  --no-deps                 Do not download required dependencies
  --releases-only           Only use release builds
  --no-auto-rebuild         Do not auto-download + patch incompatible mods for target MC
  --no-auto-rebuild-downloads
                            Show rebuild candidates in preview but do not download/patch them
  --auto-rebuild-mode <mode>
                            any | major (26.*) | minor (26.4.*) version-line match for rebuild fallback
""");
    }
}
