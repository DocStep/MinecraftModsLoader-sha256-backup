using System.IO.Compression;
using System.Text;
using ModLoader.Core;

namespace ModLoader.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static async Task<int> Main(string[] args)
    {
        var network = args.Contains("--network", StringComparer.OrdinalIgnoreCase) || !args.Contains("--offline", StringComparer.OrdinalIgnoreCase);
        Run("parse collection url", () =>
        {
            Check(InputParser.ParseCollectionId("https://modrinth.com/collection/tDyddRCT") == "tDyddRCT");
            Check(InputParser.ParseCollectionId("tDyddRCT") == "tDyddRCT");
            Check(InputParser.ParseCollectionId("not a link with spaces") == null);
            Check(InputParser.ParseCollectionId("") == null);
        });
        Run("parse .url file", () =>
        {
            var path = Path.Combine(Path.GetTempPath(), $"modloader_{Guid.NewGuid():N}.url");
            File.WriteAllText(path, "[InternetShortcut]\r\nURL=https://modrinth.com/collection/tDyddRCT\r\n");
            try { Check(InputParser.ParseCollectionId(path) == "tDyddRCT"); }
            finally { File.Delete(path); }
        });
        Run("max release version ignores snapshots", () =>
        {
            Check(InputParser.MaxReleaseVersion(new[] { "1.20.1", "26.4.1", "26.4", "1.21.11-pre1", "1.21.10" }) == "26.4.1");
        });
        Run("version pick prefers release over newer beta", () =>
        {
            var versions = new[]
            {
                new ModVersion { Id = "b", VersionType = "beta", DatePublished = DateTimeOffset.Parse("2026-01-02T00:00:00Z") },
                new ModVersion { Id = "r", VersionType = "release", DatePublished = DateTimeOffset.Parse("2026-01-01T00:00:00Z") },
            };
            Check(ModrinthClient.PickVersion(versions, false)?.Id == "r");
            Check(ModrinthClient.PickVersion(versions, true)?.Id == "r");
            var betaOnly = versions.Where(v => v.VersionType == "beta").ToArray();
            Check(ModrinthClient.PickVersion(betaOnly, false)?.Id == "b");
            Check(ModrinthClient.PickVersion(betaOnly, true) == null);
        });
        Run("primary file preferred", () =>
        {
            var version = new ModVersion
            {
                Files = new()
                {
                    new ModVersionFile { Filename = "a.jar", Primary = false },
                    new ModVersionFile { Filename = "b.jar", Primary = true },
                }
            };
            Check(ModrinthClient.PickFile(version)?.Filename == "b.jar");
            version.Files.Clear();
            version.Files.Add(new ModVersionFile { Filename = "a.jar" });
            Check(ModrinthClient.PickFile(version)?.Filename == "a.jar");
        });
        Run("clean targets", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"modloader_test_{Guid.NewGuid():N}");
            var mods = Path.Combine(root, "mods");
            var packs = Path.Combine(root, "resourcepacks");
            Directory.CreateDirectory(mods);
            Directory.CreateDirectory(packs);
            File.WriteAllText(Path.Combine(mods, "old.jar"), "x");
            File.WriteAllText(Path.Combine(mods, "keep.txt"), "x");
            File.WriteAllText(Path.Combine(packs, "pack.zip"), "x");
            Directory.CreateDirectory(Path.Combine(packs, "folder"));
            Check(TargetCleaner.CleanJars(mods) == 1);
            Check(File.Exists(Path.Combine(mods, "keep.txt")));
            Check(TargetCleaner.CleanDirectory(packs) == 2);
            Check(Directory.GetFileSystemEntries(packs).Length == 0);
            Directory.Delete(root, true);
        });
        Run("auto rebuild version line modes", () =>
        {
            Check(AutoRebuildModes.Normalize(null) == AutoRebuildModes.Any);
            Check(AutoRebuildModes.Normalize("MAJOR") == AutoRebuildModes.Major);
            Check(AutoRebuildModes.Normalize("minor") == AutoRebuildModes.Minor);
            Check(InputParser.VersionInLine("26.4", "26.4.1", AutoRebuildModes.Any));
            Check(InputParser.VersionInLine("26.4", "26.4.1", AutoRebuildModes.Major));
            Check(InputParser.VersionInLine("26.3", "26.4.1", AutoRebuildModes.Major));
            Check(!InputParser.VersionInLine("27.0", "26.4.1", AutoRebuildModes.Major));
            Check(InputParser.VersionInLine("26.4", "26.4.1", AutoRebuildModes.Minor));
            Check(InputParser.VersionInLine("26.4.2", "26.4.1", AutoRebuildModes.Minor));
            Check(!InputParser.VersionInLine("26.3", "26.4.1", AutoRebuildModes.Minor));
            Check(!InputParser.VersionInLine("26", "26.4.1", AutoRebuildModes.Minor));
            Check(InputParser.VersionInLine("1.20.1", "1.20.4", AutoRebuildModes.Minor));
            Check(!InputParser.VersionInLine("1.21.1", "1.20.4", AutoRebuildModes.Minor));
            var versions = new List<ModVersion>
            {
                new() { Id = "old", VersionType = "release", DatePublished = DateTimeOffset.Parse("2026-01-01T00:00:00Z"), GameVersions = new() { "26.3.1" } },
                new() { Id = "line", VersionType = "release", DatePublished = DateTimeOffset.Parse("2026-01-02T00:00:00Z"), GameVersions = new() { "26.4" } },
                new() { Id = "other", VersionType = "release", DatePublished = DateTimeOffset.Parse("2026-01-03T00:00:00Z"), GameVersions = new() { "1.21.1" } }
            };
            Check(ModrinthClient.PickVersion(AutoRebuildModes.FilterVersions(versions, "26.4.1", AutoRebuildModes.Any), false)?.Id == "other");
            Check(ModrinthClient.PickVersion(AutoRebuildModes.FilterVersions(versions, "26.4.1", AutoRebuildModes.Major), false)?.Id == "line");
            Check(ModrinthClient.PickVersion(AutoRebuildModes.FilterVersions(versions, "26.4.1", AutoRebuildModes.Minor), false)?.Id == "line");
            Check(AutoRebuildModes.FilterVersions(versions, "26.5.0", AutoRebuildModes.Minor).Count == 0);
            Check(AutoRebuildModes.FilterVersions(versions, "26.5.0", AutoRebuildModes.Major).Count == 2);
        });
        Run("target pack export/import roundtrip", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"modloader_target_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "target-modpack.json");
            try
            {
                var pack = new TargetPack
                {
                    McVersion = "26.4.1",
                    Loader = "fabric",
                    ExportedUtc = "2026-12-30T00:00:00Z",
                    Mods =
                    {
                        new TargetPackEntry { Key = "AANobbMI", ProjectId = "AANobbMI", Slug = "sodium", Title = "Sodium", Kind = "mod" }
                    }
                };
                pack.Save(path);
                var loaded = TargetPack.Load(path);
                Check(loaded.Format == TargetPack.CurrentFormat);
                Check(loaded.McVersion == "26.4.1" && loaded.Loader == "fabric");
                Check(loaded.Mods.Count == 1);
                Check(loaded.Mods[0].Key == "AANobbMI" && loaded.Mods[0].Slug == "sodium" && loaded.Mods[0].Title == "Sodium");
                var bad = Path.Combine(dir, "bad.json");
                File.WriteAllText(bad, "{\"format\":\"other\"}");
                var threw = false;
                try { TargetPack.Load(bad); }
                catch (InvalidOperationException) { threw = true; }
                Check(threw);
            }
            finally { Directory.Delete(dir, true); }
        });
        Run("tracker audit recovers untracked rebuilt mod", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"modloader_audit_{Guid.NewGuid():N}");
            var mods = Path.Combine(root, "mods");
            Directory.CreateDirectory(mods);
            var jar = Path.Combine(mods, "tracked-mod.jar");
            using (var fs = File.Create(jar))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "fabric.mod.json",
                    "{\"schemaVersion\":1,\"id\":\"sample\",\"depends\":{\"minecraft\":\"1.20.1\"}}");
            }
            try
            {
                var patched = JarVersionPatcher.Patch(jar, root, "26.4.1");
                Check(JarVersionPatcher.HasMarker(jar));
                var trackerPath = JarVersionPatcher.TrackerPath(root);
                Check(File.Exists(trackerPath));
                Check(JarVersionPatcher.LoadTracker(root).Count == 1);

                File.Delete(trackerPath);
                var audit = JarVersionPatcher.AuditTracker(root);
                Check(audit.Warnings.Count == 1 && audit.Warnings[0].Contains("not in tracker"));
                Check(audit.Recovered.SequenceEqual(new[] { "tracked-mod.jar" }));
                var recovered = JarVersionPatcher.LoadTracker(root);
                Check(recovered.Count == 1 && recovered[0].File == "tracked-mod.jar");
                Check(recovered[0].PatchedSha1 == ModrinthClient.FileSha1(jar));
                Check(recovered[0].TargetMcVersion == "26.4.1");

                var second = JarVersionPatcher.AuditTracker(root);
                Check(second.Warnings.Count == 0);

                var marker = JarVersionPatcher.ReadMarker(jar)!;
                File.Delete(jar);
                using (var fs = File.Create(jar))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    WriteEntry(zip, "fabric.mod.json",
                        "{\"schemaVersion\":1,\"id\":\"sample\",\"depends\":{\"minecraft\":\"26.4.1\"}}");
                    WriteEntry(zip, JarVersionPatcher.MarkerEntry,
                        System.Text.Json.JsonSerializer.Serialize(marker));
                }
                var changed = JarVersionPatcher.AuditTracker(root);
                Check(changed.Warnings.Any(w => w.Contains("changed outside ModLoader")));
                Check(JarVersionPatcher.LoadTracker(root)[0].PatchedSha1 == ModrinthClient.FileSha1(jar));

                File.WriteAllText(jar, "not a zip anymore");
                var noMarker = JarVersionPatcher.AuditTracker(root);
                Check(noMarker.Warnings.Any(w => w.Contains("no patch marker")));
                Check(File.Exists(patched.BackupPath));
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        });
        Run("defaults: lowercase types and clean flags", () =>
        {
            var opts = new DownloadOptions { ClientRoot = "C:\\MC" };
            Check(opts.ModsDir == Path.Combine("C:\\MC", "mods"));
            Check(opts.ResourcepacksDir == Path.Combine("C:\\MC", "resourcepacks"));
            Check(opts.ShadersDir == Path.Combine("C:\\MC", "shaders"));
            Check(opts.DownloadMods && opts.DownloadResourcepacks && opts.DownloadShaders);
            Check(opts.CleanMods);
            Check(!opts.CleanResourcepacks);
            Check(!opts.CleanShaders);
            Check(opts.Loader == Loaders.Fabric);
            Check(opts.AutoRebuild && opts.AutoRebuildDownloads);
            Check(opts.AutoRebuildMode == AutoRebuildModes.Any);
        });
        Run("loaders", () =>
        {
            Check(Loaders.All.SequenceEqual(new[]
            {
                "fabric", "quilt", "forge", "neoforge", "liteloader", "modloader", "rift", "ornithe", "legacy-fabric", "nilloader"
            }));
            Check(Loaders.Map("fabric").SequenceEqual(new[] { "fabric" }));
            Check(Loaders.Map("quilt").SequenceEqual(new[] { "quilt", "fabric" }));
            Check(Loaders.Map("forge").SequenceEqual(new[] { "forge" }));
            Check(Loaders.Map("neoforge").SequenceEqual(new[] { "neoforge" }));
            Check(Loaders.Map("liteloader").SequenceEqual(new[] { "liteloader" }));
            Check(Loaders.Normalize("fabric-like") == "quilt");
            Check(Loaders.Normalize("fabric (other versions)") == "quilt");
            Check(Loaders.Normalize("forge family") == "neoforge");
            Check(Loaders.Normalize("legacy-fabric") == "legacy-fabric");
            Check(Loaders.Display("quilt") == "Quilt");
            Check(Loaders.Display("neoforge") == "NeoForge");
            Check(Loaders.Display("legacy-fabric") == "Legacy Fabric");
            Check(Loaders.Normalize(Loaders.Display("quilt")) == "quilt");
            Check(Loaders.Normalize(Loaders.Display("legacy-fabric")) == "legacy-fabric");
            Check(Loaders.AcceptsPackLoader("quilt", "fabric"));
            Check(!Loaders.AcceptsPackLoader("fabric", "forge"));
        });
        Run("per-type clean flags", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"modloader_clean_{Guid.NewGuid():N}");
            var options = new DownloadOptions { ClientRoot = root };
            Directory.CreateDirectory(options.ModsDir);
            Directory.CreateDirectory(options.ResourcepacksDir);
            Directory.CreateDirectory(options.ShadersDir);
            File.WriteAllText(Path.Combine(options.ModsDir, "old.jar"), "x");
            File.WriteAllText(Path.Combine(options.ResourcepacksDir, "old.zip"), "x");
            File.WriteAllText(Path.Combine(options.ShadersDir, "old.zip"), "x");
            TargetCleaner.CleanTargets(options);
            Check(!File.Exists(Path.Combine(options.ModsDir, "old.jar")));
            Check(File.Exists(Path.Combine(options.ResourcepacksDir, "old.zip")));
            Check(File.Exists(Path.Combine(options.ShadersDir, "old.zip")));
            Directory.Delete(root, true);
        });
        Run("mod list parsing", () =>
        {
            var path = Path.Combine(Path.GetTempPath(), $"modloader_list_{Guid.NewGuid():N}.txt");
            File.WriteAllText(path, "# comment\nsodium\nhttps://modrinth.com/mod/lithium\n");
            try
            {
                var list = InputParser.ParseModrinthList(path);
                Check(list.SequenceEqual(new[] { "sodium", "lithium" }));
                Check(InputParser.ParseModrinthList("sodium # x\n\n  lithium  ").SequenceEqual(new[] { "sodium", "lithium" }));
            }
            finally { File.Delete(path); }
        });
        Run("excel rules and header match", () =>
        {
            Check(ExcelRules.Classify("") == ExcelCellKind.Empty);
            Check(ExcelRules.Classify("x") == ExcelCellKind.Skip);
            Check(ExcelRules.Classify("SKIP") == ExcelCellKind.Skip);
            Check(ExcelRules.Classify("https://modrinth.com/mod/sodium") == ExcelCellKind.ModrinthUrl);
            Check(ExcelRules.Classify("https://example.com/a.jar") == ExcelCellKind.DirectUrl);
            Check(ExcelRules.Classify("sodium") == ExcelCellKind.Slug);
            Check(ExcelRules.ExtractModrinthSlug("https://modrinth.com/mod/sodium") == "sodium");
            Check(XlsxReader.VersionHeaderMatches("1.2", "1.20"));
            Check(XlsxReader.VersionHeaderMatches("1.21.1", "1.21.1"));
            Check(!XlsxReader.VersionHeaderMatches("1.20.1", "1.21.1"));
        });
        Run("links: modpack and google sheet", () =>
        {
            var pack = InputParser.ParseModpackLink("https://modrinth.com/modpack/create.ultimate/version/1.2.3");
            Check(pack != null && pack.Value.Slug == "create.ultimate" && pack.Value.VersionRef == "1.2.3");
            Check(InputParser.ParseGoogleSheetExportUrl("https://docs.google.com/spreadsheets/d/abc123/edit#gid=0")
                  == "https://docs.google.com/spreadsheets/d/abc123/export?format=xlsx");
            Check(InputParser.ParseGoogleSheetExportUrl("https://docs.google.com/spreadsheets/d/e/2PACX-1/pubhtml")
                  == "https://docs.google.com/spreadsheets/d/e/2PACX-1/pub?output=xlsx");
        });

        Run("jar version patch + tracking", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"modloader_patch_{Guid.NewGuid():N}");
            var mods = Path.Combine(root, "mods");
            Directory.CreateDirectory(mods);
            var jar = Path.Combine(mods, "sample-mod.jar");
            using (var fs = File.Create(jar))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "fabric.mod.json",
                    "{\"schemaVersion\":1,\"id\":\"sample\",\"depends\":{\"minecraft\":\"1.20.1\",\"fabricloader\":\">=0.15\"}}");
                WriteEntry(zip, "META-INF/mods.toml",
                    "modLoader=\"javafml\"\n[[dependencies.sample]]\n    modId=\"minecraft\"\n    versionRange=\"[1.20.1,1.21)\"\n[[dependencies.sample]]\n    modId=\"forge\"\n    versionRange=\"[47,)\"\n");
                WriteEntry(zip, "assets/sample.txt", "hello");
            }
            try
            {
                var originalSha = ModrinthClient.FileSha1(jar);
                var result = JarVersionPatcher.Patch(jar, root, "1.21.1");
                Check(result.Changes.Count == 2);
                Check(result.Record.TargetMcVersion == "1.21.1");
                Check(result.Record.OriginalSha1 == originalSha);
                Check(result.Record.PatchedSha1 == ModrinthClient.FileSha1(jar));
                Check(File.Exists(result.BackupPath));
                Check(ModrinthClient.FileSha1(result.BackupPath) == originalSha);

                using (var fs = File.OpenRead(jar))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
                {
                    var fabric = ReadEntry(zip, "fabric.mod.json");
                    Check(fabric.Contains("\"minecraft\": \"1.21.1\""));
                    Check(fabric.Contains("fabricloader"));
                    var toml = ReadEntry(zip, "META-INF/mods.toml");
                    Check(toml.Contains("versionRange=\"[1.21.1]\""));
                    Check(toml.Contains("versionRange=\"[47,)\""));
                    Check(ReadEntry(zip, "assets/sample.txt") == "hello");
                    Check(zip.GetEntry(JarVersionPatcher.MarkerEntry) != null);
                }

                var tracker = JarVersionPatcher.LoadTracker(root);
                Check(tracker.Count == 1 && tracker[0].File == "sample-mod.jar" && tracker[0].TargetMcVersion == "1.21.1");
                Check(File.Exists(JarVersionPatcher.TrackerPath(root)));

                var badJar = Path.Combine(root, "bad.jar");
                using (var fs = File.Create(badJar))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                    WriteEntry(zip, "readme.txt", "nope");
                var threw = false;
                try { JarVersionPatcher.Patch(badJar, root, "1.21.1"); }
                catch (InvalidOperationException) { threw = true; }
                Check(threw);
            }
            finally { Directory.Delete(root, true); }
        });

        if (network)
        {
            await RunAsync("network: collection + project types", async () =>
            {
                using var client = new ModrinthClient();
                var collection = await client.GetCollectionAsync("tDyddRCT");
                Check(collection.Projects.Count > 0);
                var projects = await client.GetProjectsAsync(collection.Projects);
                Check(projects.Any(p => p.ProjectType == ProjectKind.Mod));
            });
            await RunAsync("network: collection preview", async () =>
            {
                using var client = new ModrinthClient();
                var downloader = new ModDownloader(client);
                var preview = await downloader.PreviewAsync(new DownloadOptions
                {
                    SourceKind = SourceKind.Collection,
                    SourceInput = "https://modrinth.com/collection/tDyddRCT",
                    McVersion = "1.21.1",
                    Loader = Loaders.Fabric
                });
                Check(preview.Items.Count > 0);
                Check(preview.Items.All(i => i.ProjectId != null && i.Kind is "mod" or "resourcepack" or "shader"));
                Check(preview.Items.Any(i => i.Kind == "mod"));
                Check(preview.Items.Any(i => !string.IsNullOrWhiteSpace(i.IconUrl)));
            });
            await RunAsync("network: latest minecraft release", async () =>
            {
                using var client = new ModrinthClient();
                var latest = await client.GetLatestMinecraftVersionAsync();
                Check(!string.IsNullOrWhiteSpace(latest) && latest.Count(c => c == '.') >= 1);
            });
            await RunAsync("network: versions + pick file", async () =>
            {
                using var client = new ModrinthClient();
                var versions = await client.GetVersionsAsync("sodium", "1.21.1", "fabric");
                Check(versions.Count > 0);
                var picked = ModrinthClient.PickVersion(versions, false);
                Check(picked != null);
                Check(ModrinthClient.PickFile(picked!) != null);
            });
            await RunAsync("network: list flow with clean mods default", async () =>
            {
                var root = Path.Combine(Path.GetTempPath(), $"modloader_listflow_{Guid.NewGuid():N}");
                Directory.CreateDirectory(Path.Combine(root, "mods"));
                File.WriteAllText(Path.Combine(root, "mods", "old.jar"), "x");
                try
                {
                    using var client = new ModrinthClient();
                    var downloader = new ModDownloader(client);
                    var options = new DownloadOptions
                    {
                        SourceKind = SourceKind.List,
                        SourceInput = "sodium",
                        ClientRoot = root,
                        McVersion = "1.21.1",
                        Loader = Loaders.Fabric,
                        WithDeps = false
                    };
                    var preview = await downloader.PreviewAsync(options);
                    Check(preview.Items.Count == 1 && preview.Items[0].ProjectId != null);
                    Check(preview.Items[0].Available);
                    var oldOptions = new DownloadOptions
                    {
                        SourceKind = SourceKind.List,
                        SourceInput = "sodium",
                        McVersion = "1.7.10",
                        Loader = Loaders.Fabric,
                        AutoRebuild = false
                    };
                    var oldPreview = await downloader.PreviewAsync(oldOptions);
                    Check(!oldPreview.Items[0].Available);
                    Check(oldPreview.Items[0].Availability.StartsWith("No"));

                    oldOptions.AutoRebuild = true;
                    var rebuildPreview = await downloader.PreviewAsync(oldOptions);
                    Check(rebuildPreview.Items[0].Available);
                    Check(rebuildPreview.Items[0].NeedsRebuild);
                    Check(rebuildPreview.Items[0].Availability.StartsWith("Rebuild"));

                    options.SelectedProjectIds = new HashSet<string>();
                    options.ExcludedProjectIds = null;
                    var none = await downloader.DownloadListAsync(options);
                    Check(none.Failed == 0 && none.Added == 0 && none.Skipped == 1);

                    options.SelectedProjectIds = new HashSet<string> { preview.Items[0].ProjectId! };
                    var first = await downloader.DownloadListAsync(options);
                    Check(first.Failed == 0);
                    Check(first.Added >= 1);
                    Check(!File.Exists(Path.Combine(root, "mods", "old.jar")));
                    Check(Directory.GetFiles(Path.Combine(root, "mods"), "*.jar").Length >= 1);
                    options.CleanMods = false;
                    options.SelectedProjectIds = null;
                    var second = await downloader.DownloadListAsync(options);
                    Check(second.Failed == 0);
                    Check(second.UpToDate >= 1);
                    Check(second.Added == 0);
                }
                finally { Directory.Delete(root, true); }
            });
            await RunAsync("network: auto rebuild download + tracking", async () =>
            {
                var root = Path.Combine(Path.GetTempPath(), $"modloader_autorebuild_{Guid.NewGuid():N}");
                try
                {
                    using var client = new ModrinthClient();
                    var downloader = new ModDownloader(client);
                    var options = new DownloadOptions
                    {
                        SourceKind = SourceKind.List,
                        SourceInput = "sodium",
                        ClientRoot = root,
                        McVersion = "1.7.10",
                        Loader = Loaders.Fabric,
                        WithDeps = false,
                        AutoRebuild = true
                    };
                    var first = await downloader.DownloadListAsync(options);
                    Check(first.Failed == 0);
                    Check(first.Added >= 1);
                    var tracker = JarVersionPatcher.LoadTracker(root);
                    Check(tracker.Count >= 1 && tracker[0].TargetMcVersion == "1.7.10");
                    Check(File.Exists(Path.Combine(root, "modified_mods", "tracker.json")));
                    Check(File.Exists(Path.Combine(root, "modified_mods", "originals", tracker[0].File)));
                    options.CleanMods = false;
                    var second = await downloader.DownloadListAsync(options);
                    Check(second.Failed == 0);
                    Check(second.UpToDate >= 1);
                    Check(second.Added == 0);
                }
                finally
                {
                    if (Directory.Exists(root)) Directory.Delete(root, true);
                }
            });
            await RunAsync("network: download + sha1 verify + up-to-date", async () =>
            {
                using var client = new ModrinthClient();
                var versions = await client.GetVersionsAsync("sodium", "1.21.1", "fabric");
                var version = ModrinthClient.PickVersion(versions, false)!;
                var file = ModrinthClient.PickFile(version)!;
                var dir = Path.Combine(Path.GetTempPath(), $"modloader_dl_{Guid.NewGuid():N}");
                Directory.CreateDirectory(dir);
                try
                {
                    var dest = Path.Combine(dir, file.Filename);
                    await client.DownloadFileAsync(file.Url, dest, file.Hashes?.Sha1);
                    Check(File.Exists(dest) && new FileInfo(dest).Length > 1000);
                    Check(ModrinthClient.FileSha1(dest).Equals(file.Hashes?.Sha1, StringComparison.OrdinalIgnoreCase));
                }
                finally { Directory.Delete(dir, true); }
            });
        }

        Console.WriteLine($"Tests: {_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"PASS {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"FAIL {name}: {ex.Message}");
        }
    }

    private static async Task RunAsync(string name, Func<Task> test)
    {
        try
        {
            await test();
            _passed++;
            Console.WriteLine($"PASS {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"FAIL {name}: {ex.Message}");
        }
    }

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name);
        using var stream = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(content);
        stream.Write(bytes);
    }

    private static string ReadEntry(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name) ?? throw new Exception("missing entry " + name);
        using var stream = entry.Open();
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static void Check(bool condition)
    {
        if (!condition) throw new Exception("assertion failed");
    }
}
