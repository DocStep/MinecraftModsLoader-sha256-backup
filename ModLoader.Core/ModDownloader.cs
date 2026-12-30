using System.IO.Compression;
using System.Text.Json;

namespace ModLoader.Core;

public sealed class ModDownloader
{
    private readonly ModrinthClient _client;

    public ModDownloader(ModrinthClient client) => _client = client;

    public async Task<DownloadSummary> RunAsync(DownloadOptions options, Action<string>? log = null, CancellationToken ct = default)
    {
        JarVersionPatcher.AuditTracker(options.ClientRoot, log);
        DownloadSummary summary = options.SourceKind switch
        {
            SourceKind.Collection => await DownloadCollectionAsync(options, log, ct).ConfigureAwait(false),
            SourceKind.List => await DownloadListAsync(options, log, ct).ConfigureAwait(false),
            SourceKind.Modpack => await DownloadModpackAsync(options, log, ct).ConfigureAwait(false),
            SourceKind.Excel => await DownloadExcelAsync(options, log, ct).ConfigureAwait(false),
            SourceKind.GoogleSheet => await DownloadGoogleSheetAsync(options, log, ct).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(options.SourceKind))
        };
        JarVersionPatcher.AuditTracker(options.ClientRoot, log);
        return summary;
    }

    public async Task<PreviewResult> PreviewAsync(
        DownloadOptions options, Action<string>? log = null, CancellationToken ct = default)
    {
        var result = new PreviewResult();
        switch (options.SourceKind)
        {
            case SourceKind.Collection:
            {
                var collectionId = InputParser.ParseCollectionId(options.SourceInput);
                if (collectionId == null)
                {
                    result.Warnings.Add($"Not a Modrinth collection link or id: '{options.SourceInput}'");
                    return result;
                }
                var collection = await _client.GetCollectionAsync(collectionId, ct).ConfigureAwait(false);
                if (collection.Projects.Count == 0)
                {
                    result.Warnings.Add($"Collection '{collection.Name}' is empty");
                    return result;
                }
                var projects = await _client.GetProjectsAsync(collection.Projects, ct).ConfigureAwait(false);
                foreach (var p in projects.Where(p => p.ProjectType is ProjectKind.Mod or ProjectKind.Resourcepack or ProjectKind.Shader)
                             .OrderBy(p => p.ProjectType).ThenBy(p => p.Title))
                {
                    result.Items.Add(new PreviewItem
                    {
                        Key = p.Id, ProjectId = p.Id, Title = p.Title, Slug = p.Slug, Kind = p.ProjectType,
                        IconUrl = p.IconUrl
                    });
                }
                var skipped = projects.Where(p => p.ProjectType is not (ProjectKind.Mod or ProjectKind.Resourcepack or ProjectKind.Shader)).ToList();
                if (skipped.Count > 0)
                    result.Warnings.Add("Skipped: " + string.Join(", ", skipped.Select(p => $"{p.Title} [{p.ProjectType}]")));
                await FillAvailabilityAsync(result.Items, options, ct).ConfigureAwait(false);
                log?.Invoke($"Loaded {result.Items.Count} item(s) from collection {collection.Name} ({result.Items.Count(i => i.Available)} available)");
                return result;
            }
            case SourceKind.List:
            {
                var entries = InputParser.ParseModrinthList(options.SourceInput);
                if (entries.Count == 0)
                {
                    result.Warnings.Add("Mod list is empty");
                    return result;
                }
                foreach (var entry in entries)
                {
                    try
                    {
                        ModProject? project = null;
                        try { project = await _client.GetProjectAsync(entry, ct).ConfigureAwait(false); }
                        catch (ModrinthNotFoundException)
                        {
                            project = await _client.FindProjectAsync(entry, options.McVersion, options.Loader, ct).ConfigureAwait(false);
                        }
                        if (project == null) { result.Warnings.Add($"{entry}: not found on Modrinth"); continue; }
                        result.Items.Add(new PreviewItem
                        {
                            Key = project.Id, ProjectId = project.Id, Title = project.Title,
                            Slug = project.Slug, Kind = project.ProjectType, IconUrl = project.IconUrl
                        });
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { result.Warnings.Add($"{entry}: {ex.Message}"); }
                }
                await FillAvailabilityAsync(result.Items, options, ct).ConfigureAwait(false);
                log?.Invoke($"Loaded {result.Items.Count} item(s) from mod list ({result.Items.Count(i => i.Available)} available)");
                return result;
            }
            case SourceKind.Excel:
            case SourceKind.GoogleSheet:
            {
                var path = options.SourceKind == SourceKind.Excel
                    ? options.SourceInput.Trim().Trim('"')
                    : null;
                string? temp = null;
                try
                {
                    if (options.SourceKind == SourceKind.GoogleSheet)
                    {
                        var exportUrl = InputParser.ParseGoogleSheetExportUrl(options.SourceInput);
                        if (exportUrl == null)
                        {
                            result.Warnings.Add($"Not a Google Sheets link: '{options.SourceInput}'");
                            return result;
                        }
                        temp = Path.GetTempFileName();
                        await _client.DownloadFileAsync(exportUrl, temp, null, ct).ConfigureAwait(false);
                        if (!ModrinthClient.IsZipFile(temp))
                        {
                            result.Warnings.Add("Google returned a login page instead of the sheet (share it as 'Anyone with the link')");
                            return result;
                        }
                        path = temp;
                    }
                    if (path == null || !File.Exists(path))
                    {
                        result.Warnings.Add($"Excel file not found: {path}");
                        return result;
                    }
                    var rows = XlsxReader.ReadSheet(path);
                    if (rows.Count < 2)
                    {
                        result.Warnings.Add("The sheet has no mod rows");
                        return result;
                    }
                    var header = rows[0];
                    int? nameCol = null, modrinthCol = null, versionCol = null;
                    foreach (var pair in header.Cells)
                    {
                        var h = pair.Value;
                        if (h == "Name") nameCol = pair.Key;
                        else if (h == "Modrinth") modrinthCol = pair.Key;
                        else if (XlsxReader.VersionHeaderMatches(h, options.McVersion)) versionCol = pair.Key;
                    }
                    if (versionCol == null && modrinthCol == null)
                    {
                        result.Warnings.Add($"No '{options.McVersion}' column and no 'Modrinth' column in the header row");
                        return result;
                    }
                    for (var i = 1; i < rows.Count; i++)
                    {
                        var row = rows[i];
                        var name = row.GetCell(nameCol);
                        var slug = row.GetCell(modrinthCol, preferLink: true);
                        var cell = row.GetCell(versionCol, preferLink: true);
                        if (name.Length == 0 && slug.Length == 0 && cell.Length == 0) continue;
                        var kind = ExcelRules.Classify(cell);
                        if (kind == ExcelCellKind.Skip) continue;
                        var extracted = ExcelRules.ExtractModrinthSlug(slug);
                        if (extracted != null) slug = extracted;
                        var label = name.Length > 0 ? name : slug.Length > 0 ? slug : $"row {row.Number}";
                        result.Items.Add(new PreviewItem
                        {
                            Key = $"row:{row.Number}",
                            Title = label,
                            Kind = "mod",
                            Detail = kind switch
                            {
                                ExcelCellKind.DirectUrl => "direct link",
                                ExcelCellKind.ModrinthUrl => "Modrinth link",
                                ExcelCellKind.Slug => cell,
                                _ => slug
                            }
                        });
                    }
                    log?.Invoke($"Loaded {result.Items.Count} item(s) from sheet");
                    return result;
                }
                finally
                {
                    if (temp != null && File.Exists(temp)) File.Delete(temp);
                }
            }
            case SourceKind.Modpack:
                result.Warnings.Add("Modpack source downloads all files listed in the pack; no item preview");
                return result;
            default:
                return result;
        }
    }

    public async Task FillAvailabilityAsync(List<PreviewItem> items, DownloadOptions options, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(8);
        var mode = AutoRebuildModes.Normalize(options.AutoRebuildMode);
        var tasks = items.Select(async item =>
        {
            if (string.IsNullOrWhiteSpace(item.ProjectId)) return;
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var loader = item.Kind == ProjectKind.Mod ? options.Loader : null;
                var versions = await _client.GetVersionsAsync(item.ProjectId, options.McVersion, loader, ct).ConfigureAwait(false);
                if (ModrinthClient.PickVersion(versions, options.ReleasesOnly) != null)
                {
                    item.Available = true;
                    item.NeedsRebuild = false;
                    item.Availability = "Available";
                    return;
                }
                var all = await _client.GetVersionsAsync(item.ProjectId, "", loader, ct).ConfigureAwait(false);
                var last = InputParser.MaxReleaseVersion(all.SelectMany(v => v.GameVersions));
                var rebuildPool = AutoRebuildModes.FilterVersions(all, options.McVersion, mode);
                var fallback = ModrinthClient.PickVersion(rebuildPool, options.ReleasesOnly);
                if (item.Kind == ProjectKind.Mod && options.AutoRebuild && fallback != null)
                {
                    var rebuildLast = InputParser.MaxReleaseVersion(rebuildPool.SelectMany(v => v.GameVersions)) ?? last;
                    item.Available = options.AutoRebuildDownloads;
                    item.NeedsRebuild = true;
                    item.Availability = rebuildLast != null ? $"Rebuild (last {rebuildLast})" : "Rebuild";
                    return;
                }
                item.Available = false;
                item.NeedsRebuild = false;
                var modeNote = mode == AutoRebuildModes.Any ? "" : $" [{mode} {options.McVersion}]";
                item.Availability = last != null ? $"No (last {last}){modeNote}" : $"No build{modeNote}";
            }
            catch (OperationCanceledException) { throw; }
            catch { item.Available = false; item.Availability = "Error"; }
            finally { gate.Release(); }
        }).ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private void CleanTargets(DownloadOptions options, Action<string>? log)
    {
        TargetCleaner.CleanTargets(options, log);
    }

    public async Task<DownloadSummary> DownloadCollectionAsync(
        DownloadOptions options, Action<string>? log = null, CancellationToken ct = default)
    {
        var summary = new DownloadSummary();
        var collectionId = InputParser.ParseCollectionId(options.SourceInput);
        if (collectionId == null)
        {
            Fail(summary, log, $"Not a Modrinth collection link or id: '{options.SourceInput}'");
            return summary;
        }

        log?.Invoke($"Loading collection {collectionId}...");
        ModrinthCollection collection;
        try
        {
            collection = await _client.GetCollectionAsync(collectionId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Fail(summary, log, $"Cannot load collection {collectionId}: {ex.Message}");
            return summary;
        }
        if (collection.Projects.Count == 0)
        {
            Fail(summary, log, $"Collection '{collection.Name}' is empty");
            return summary;
        }

        var projects = await _client.GetProjectsAsync(collection.Projects, ct).ConfigureAwait(false);
        var mods = projects.Where(p => p.ProjectType == ProjectKind.Mod).OrderBy(p => p.Title).ToList();
        var packs = projects.Where(p => p.ProjectType == ProjectKind.Resourcepack).OrderBy(p => p.Title).ToList();
        var shaders = projects.Where(p => p.ProjectType == ProjectKind.Shader).OrderBy(p => p.Title).ToList();
        var other = projects.Where(p => p.ProjectType is not (ProjectKind.Mod or ProjectKind.Resourcepack or ProjectKind.Shader)).ToList();

        log?.Invoke($"Collection: {collection.Name} - {mods.Count} mod(s), {packs.Count} resourcepack(s), {shaders.Count} shader(s)");
        if (other.Count > 0)
            log?.Invoke("Skipped: " + string.Join(", ", other.Select(p => $"{p.Title} [{p.ProjectType}]")));

        CleanTargets(options, log);

        var done = new HashSet<string>();
        if (options.DownloadMods)
            foreach (var project in mods)
            {
                if (!IsSelected(options, project.Id, summary, log)) continue;
                await InstallProjectAsync(project, options, options.ModsDir, ProjectKind.Mod,
                    summary, done, 0, log, null, ct).ConfigureAwait(false);
            }
        if (options.DownloadResourcepacks)
            foreach (var project in packs)
            {
                if (!IsSelected(options, project.Id, summary, log)) continue;
                await InstallProjectAsync(project, options, options.ResourcepacksDir, ProjectKind.Resourcepack,
                    summary, done, 0, log, null, ct).ConfigureAwait(false);
            }
        if (options.DownloadShaders)
            foreach (var project in shaders)
            {
                if (!IsSelected(options, project.Id, summary, log)) continue;
                await InstallProjectAsync(project, options, options.ShadersDir, ProjectKind.Shader,
                    summary, done, 0, log, null, ct).ConfigureAwait(false);
            }

        Finish(summary, log);
        return summary;
    }

    public async Task<DownloadSummary> DownloadListAsync(
        DownloadOptions options, Action<string>? log = null, CancellationToken ct = default)
    {
        var summary = new DownloadSummary();
        List<string> entries;
        try
        {
            entries = InputParser.ParseModrinthList(options.SourceInput);
        }
        catch (Exception ex)
        {
            Fail(summary, log, $"Cannot read mod list: {ex.Message}");
            return summary;
        }
        if (entries.Count == 0)
        {
            Fail(summary, log, "Mod list is empty");
            return summary;
        }

        CleanTargets(options, log);
        log?.Invoke($"Minecraft {options.McVersion} | {options.Loader} | {entries.Count} entr{(entries.Count == 1 ? "y" : "ies")}");

        var done = new HashSet<string>();
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            ModProject? project = null;
            try
            {
                project = await _client.GetProjectAsync(entry, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (ModrinthNotFoundException)
            {
                try
                {
                    project = await _client.FindProjectAsync(entry, options.McVersion, options.Loader, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Fail(summary, log, $"{entry}: {ex.Message}");
                    continue;
                }
                if (project == null)
                {
                    Fail(summary, log, $"{entry}: not found on Modrinth");
                    continue;
                }
            }
            catch (Exception ex)
            {
                Fail(summary, log, $"{entry}: {ex.Message}");
                continue;
            }

            if (project.ProjectType == ProjectKind.Mod && !options.DownloadMods) { summary.Skipped++; continue; }
            if (project.ProjectType == ProjectKind.Resourcepack && !options.DownloadResourcepacks) { summary.Skipped++; continue; }
            if (project.ProjectType == ProjectKind.Shader && !options.DownloadShaders) { summary.Skipped++; continue; }
            if (!IsSelected(options, project.Id, summary, log)) continue;

            var target = project.ProjectType switch
            {
                ProjectKind.Resourcepack => (options.ResourcepacksDir, ProjectKind.Resourcepack),
                ProjectKind.Shader => (options.ShadersDir, ProjectKind.Shader),
                _ => (options.ModsDir, ProjectKind.Mod)
            };
            await InstallProjectAsync(project, options, target.Item1, target.Item2,
                summary, done, 0, log, null, ct).ConfigureAwait(false);
        }

        Finish(summary, log);
        return summary;
    }

    public async Task<DownloadSummary> DownloadModpackAsync(
        DownloadOptions options, Action<string>? log = null, CancellationToken ct = default)
    {
        var summary = new DownloadSummary();
        var parsed = InputParser.ParseModpackLink(options.SourceInput);
        if (parsed == null)
        {
            Fail(summary, log, $"Not a Modrinth modpack link: '{options.SourceInput}'");
            return summary;
        }
        var (slug, versionRef) = parsed.Value;

        ModProject project;
        try
        {
            project = await _client.GetProjectAsync(slug, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Fail(summary, log, $"Modpack '{slug}' not found on Modrinth ({ex.Message})");
            return summary;
        }
        if (project.ProjectType != ProjectKind.Modpack)
        {
            Fail(summary, log, $"'{project.Title}' is a {project.ProjectType}, not a modpack");
            return summary;
        }
        log?.Invoke($"Modpack: {project.Title}");

        ModVersion? packVersion;
        try
        {
            if (versionRef != null)
            {
                packVersion = await _client.GetJsonAsync<ModVersion>(
                    $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(slug)}/version/{Uri.EscapeDataString(versionRef)}", ct).ConfigureAwait(false);
            }
            else
            {
                var all = await _client.GetJsonAsync<List<ModVersion>>(
                    $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(slug)}/version", ct).ConfigureAwait(false);
                if (all.Count == 0) { Fail(summary, log, "This modpack has no versions"); return summary; }
                var candidates = all.AsEnumerable();
                if (!string.IsNullOrWhiteSpace(options.McVersion))
                    candidates = candidates.Where(v => v.GameVersions.Contains(options.McVersion));
                if (!string.IsNullOrWhiteSpace(options.Loader))
                    candidates = candidates.Where(v => v.Loaders.Any(l => Loaders.AcceptsPackLoader(options.Loader, l)));
                var list = candidates.OrderByDescending(v => v.DatePublished).ToList();
                if (list.Count == 0)
                {
                    Fail(summary, log, $"No modpack version for MC {options.McVersion} / {options.Loader}");
                    return summary;
                }
                packVersion = ModrinthClient.PickVersion(list, options.ReleasesOnly);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Fail(summary, log, $"Cannot load modpack version: {ex.Message}");
            return summary;
        }

        if (packVersion == null)
        {
            Fail(summary, log, "No matching modpack version");
            return summary;
        }
        if (string.IsNullOrWhiteSpace(options.McVersion))
            options.McVersion = InputParser.MaxReleaseVersion(packVersion.GameVersions) ?? packVersion.GameVersions.FirstOrDefault() ?? "";
        var pre = packVersion.VersionType == "release" ? "" : $" ({packVersion.VersionType})";
        log?.Invoke($"Pack version: {packVersion.VersionNumber}{pre} | Minecraft {options.McVersion}");

        var packFile = packVersion.Files.FirstOrDefault(f => f.Filename.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase))
                       ?? packVersion.Files.FirstOrDefault(f => f.Primary)
                       ?? packVersion.Files.FirstOrDefault();
        if (packFile == null) { Fail(summary, log, "This pack version has no .mrpack file"); return summary; }

        var temp = Path.GetTempFileName();
        try
        {
            try
            {
                await _client.DownloadFileAsync(packFile.Url, temp, packFile.Hashes?.Sha1, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Fail(summary, log, $"Cannot download {packFile.Filename}: {ex.Message}");
                return summary;
            }

            using var fs = File.OpenRead(temp);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            var indexEntry = zip.GetEntry("modrinth.index.json");
            if (indexEntry == null) { Fail(summary, log, $"{packFile.Filename} is not a valid .mrpack"); return summary; }
            using var indexStream = indexEntry.Open();
            using var index = await JsonDocument.ParseAsync(indexStream, cancellationToken: ct).ConfigureAwait(false);
            var root = index.RootElement;

            if (root.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Object)
            {
                var required = deps.EnumerateObject().Select(p => $"{p.Name} {p.Value}");
                log?.Invoke("Pack requires: " + string.Join(", ", required));
            }

            CleanTargets(options, log);
            Directory.CreateDirectory(options.ModsDir);

            if (root.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
            {
                log?.Invoke($"Downloading files from pack index...");
                foreach (var file in files.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
                    var path = (file.TryGetProperty("path", out var pathEl) ? pathEl.GetString() : "")?.Replace('\\', '/') ?? "";
                    var name = Path.GetFileName(path);
                    if (path.Contains("../") || path.StartsWith('/') || path.Contains(':'))
                    {
                        Fail(summary, log, $"{name}: unsafe path in pack: {path}");
                        continue;
                    }
                    if (file.TryGetProperty("env", out var env) && env.ValueKind == JsonValueKind.Object &&
                        env.TryGetProperty("client", out var clientEnv) && clientEnv.GetString() == "unsupported")
                        continue;
                    if (!path.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
                    {
                        summary.Skipped++;
                        continue;
                    }
                    if (!options.DownloadMods) { summary.Skipped++; continue; }
                    string? sha1 = null;
                    if (file.TryGetProperty("hashes", out var hashes) && hashes.TryGetProperty("sha1", out var sha))
                        sha1 = sha.GetString();
                    var urls = file.TryGetProperty("downloads", out var downloads) && downloads.ValueKind == JsonValueKind.Array
                        ? downloads.EnumerateArray().Select(d => d.GetString() ?? "").Where(u => u.Length > 0).ToList()
                        : new List<string>();
                    var dest = Path.Combine(options.ModsDir, name);
                    if (File.Exists(dest) && !string.IsNullOrWhiteSpace(sha1) &&
                        ModrinthClient.FileSha1(dest).Equals(sha1, StringComparison.OrdinalIgnoreCase))
                    {
                        summary.UpToDate++;
                        continue;
                    }
                    var ok = false;
                    string err = "no download links in pack";
                    foreach (var url in urls)
                    {
                        try
                        {
                            log?.Invoke($"+ {name}");
                            await _client.DownloadFileAsync(url, dest, sha1, ct).ConfigureAwait(false);
                            summary.Added++;
                            summary.Downloaded.Add(dest);
                            ok = true;
                            break;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) { err = ex.Message; }
                    }
                    if (!ok) Fail(summary, log, $"{name}: {err}");
                }
            }

            foreach (var prefix in new[] { "overrides/", "client-overrides/" })
            {
                foreach (var entry in zip.Entries)
                {
                    if (!entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var rel = entry.FullName[prefix.Length..];
                    if (rel.Length == 0 || rel.EndsWith('/')) continue;
                    if (rel.Contains("../") || rel.StartsWith('/') || rel.Contains(':')) continue;
                    var isMod = rel.StartsWith("mods/", StringComparison.OrdinalIgnoreCase) &&
                                rel.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);
                    if (!isMod) continue;
                    if (!options.DownloadMods) { summary.Skipped++; continue; }
                    var dest = Path.Combine(options.ModsDir, Path.GetFileName(rel));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    using var input = entry.Open();
                    using var output = File.Create(dest);
                    await input.CopyToAsync(output, ct).ConfigureAwait(false);
                    log?.Invoke($"+ {Path.GetFileName(rel)} (bundled in the pack)");
                    summary.Added++;
                    summary.Downloaded.Add(dest);
                }
            }
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }

        Finish(summary, log);
        return summary;
    }

    public async Task<DownloadSummary> DownloadExcelAsync(
        DownloadOptions options, Action<string>? log = null, CancellationToken ct = default)
    {
        var summary = new DownloadSummary();
        var path = options.SourceInput.Trim().Trim('"');
        if (!File.Exists(path))
        {
            Fail(summary, log, $"Excel file not found: {path}");
            return summary;
        }
        try
        {
            var rows = XlsxReader.ReadSheet(path);
            if (rows.Count < 2)
            {
                Fail(summary, log, "The sheet has no mod rows");
                return summary;
            }
            CleanTargets(options, log);
            await ProcessExcelRows(rows, options, summary, log, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Fail(summary, log, $"Cannot read {Path.GetFileName(path)}: {ex.Message}");
        }
        Finish(summary, log);
        return summary;
    }

    public async Task<DownloadSummary> DownloadGoogleSheetAsync(
        DownloadOptions options, Action<string>? log = null, CancellationToken ct = default)
    {
        var summary = new DownloadSummary();
        var exportUrl = InputParser.ParseGoogleSheetExportUrl(options.SourceInput);
        if (exportUrl == null)
        {
            Fail(summary, log, $"Not a Google Sheets link: '{options.SourceInput}'");
            return summary;
        }
        var temp = Path.GetTempFileName();
        try
        {
            try
            {
                await _client.DownloadFileAsync(exportUrl, temp, null, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Fail(summary, log, $"Cannot download the sheet: {ex.Message} (share it as 'Anyone with the link')");
                return summary;
            }
            if (!ModrinthClient.IsZipFile(temp))
            {
                Fail(summary, log, "Google returned a login page instead of the sheet (share it as 'Anyone with the link')");
                return summary;
            }
            var rows = XlsxReader.ReadSheet(temp);
            if (rows.Count < 2)
            {
                Fail(summary, log, "The sheet has no mod rows");
                return summary;
            }
            CleanTargets(options, log);
            await ProcessExcelRows(rows, options, summary, log, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Fail(summary, log, $"Cannot read the sheet: {ex.Message}");
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        Finish(summary, log);
        return summary;
    }

    private async Task ProcessExcelRows(
        List<XlsxRow> rows, DownloadOptions options, DownloadSummary summary, Action<string>? log, CancellationToken ct)
    {
        var header = rows[0];
        int? nameCol = null, modrinthCol = null, versionCol = null;
        foreach (var pair in header.Cells)
        {
            var h = pair.Value;
            if (h == "Name") nameCol = pair.Key;
            else if (h == "Modrinth") modrinthCol = pair.Key;
            else if (XlsxReader.VersionHeaderMatches(h, options.McVersion)) versionCol = pair.Key;
        }
        if (versionCol == null && modrinthCol == null)
        {
            Fail(summary, log, $"No '{options.McVersion}' column and no 'Modrinth' column in the header row");
            return;
        }
        if (versionCol == null)
            log?.Invoke($"No '{options.McVersion}' column - using the 'Modrinth' column only");

        log?.Invoke($"Minecraft {options.McVersion} | {options.Loader} | {rows.Count - 1} row(s)");
        if (!options.DownloadMods)
        {
            log?.Invoke("Mods download is disabled - skipping spreadsheet rows");
            return;
        }

        var done = new HashSet<string>();
        for (var i = 1; i < rows.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var row = rows[i];
            if (options.SelectedRowKeys != null && !options.SelectedRowKeys.Contains($"row:{row.Number}"))
            {
                summary.Skipped++;
                continue;
            }
            var name = row.GetCell(nameCol);
            var slug = row.GetCell(modrinthCol, preferLink: true);
            var cell = row.GetCell(versionCol, preferLink: true);
            if (name.Length == 0 && slug.Length == 0 && cell.Length == 0) continue;

            var extracted = ExcelRules.ExtractModrinthSlug(slug);
            if (extracted != null) slug = extracted;
            var label = name.Length > 0 ? name : slug.Length > 0 ? slug : $"row {row.Number}";

            var kind = ExcelRules.Classify(cell);
            if (kind == ExcelCellKind.Skip)
            {
                log?.Invoke($"- {label} skipped for {options.McVersion}");
                summary.Skipped++;
                continue;
            }
            if (kind == ExcelCellKind.ModrinthUrl)
            {
                var cellSlug = ExcelRules.ExtractModrinthSlug(cell)!;
                await InstallBySlugAsync(cellSlug, label, options, summary, done, log, ct).ConfigureAwait(false);
                continue;
            }
            if (kind == ExcelCellKind.DirectUrl)
            {
                try
                {
                    log?.Invoke($"+ {label} -> direct link");
                    var result = await _client.DownloadDirectAsync(cell, options.ModsDir, label, ct).ConfigureAwait(false);
                    if (result.UpToDate)
                    {
                        summary.UpToDate++;
                        log?.Invoke($"= {result.FileName} (already up to date)");
                    }
                    else
                    {
                        summary.Added++;
                        summary.Downloaded.Add(Path.Combine(options.ModsDir, result.FileName));
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Fail(summary, log, $"{label}: {ex.Message}");
                }
                continue;
            }
            if (kind == ExcelCellKind.Slug) slug = cell.Trim();
            if (slug.Length > 0)
            {
                await InstallBySlugAsync(slug, label, options, summary, done, log, ct).ConfigureAwait(false);
                continue;
            }
            Fail(summary, log, $"{label}: no link in the '{options.McVersion}' column and no Modrinth slug");
        }
    }

    private async Task InstallBySlugAsync(
        string slug, string label, DownloadOptions options, DownloadSummary summary,
        HashSet<string> done, Action<string>? log, CancellationToken ct)
    {
        ModProject? project;
        try
        {
            project = await _client.GetProjectAsync(slug, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (ModrinthNotFoundException)
        {
            try
            {
                project = await _client.FindProjectAsync(slug, options.McVersion, options.Loader, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Fail(summary, log, $"{label}: {ex.Message}");
                return;
            }
            if (project == null)
            {
                Fail(summary, log, $"{label}: not found on Modrinth");
                return;
            }
        }
        catch (Exception ex)
        {
            Fail(summary, log, $"{label}: {ex.Message}");
            return;
        }
        await InstallProjectAsync(project, options, options.ModsDir, ProjectKind.Mod,
            summary, done, 0, log, null, ct, label).ConfigureAwait(false);
    }

    private async Task InstallProjectAsync(
        ModProject project, DownloadOptions options, string targetDir, string kind,
        DownloadSummary summary, HashSet<string> done, int depth, Action<string>? log, string? parent,
        CancellationToken ct, string? labelOverride = null)
    {
        ct.ThrowIfCancellationRequested();
        if (done.Contains(project.Id)) return;

        var label = labelOverride ?? project.Title;
        var indent = new string(' ', depth * 2);
        var suffix = parent == null ? "" : $" (required by {parent})";
        ModVersion? version;
        var needsRebuild = false;
        try
        {
            var loader = kind == ProjectKind.Mod ? options.Loader : null;
            var versions = await _client.GetVersionsAsync(project.Id, options.McVersion, loader, ct).ConfigureAwait(false);
            version = ModrinthClient.PickVersion(versions, options.ReleasesOnly);
            if (version == null && kind == ProjectKind.Mod && options.AutoRebuild && options.AutoRebuildDownloads)
            {
                var all = await _client.GetVersionsAsync(project.Id, "", loader, ct).ConfigureAwait(false);
                var rebuildPool = AutoRebuildModes.FilterVersions(all, options.McVersion, options.AutoRebuildMode);
                version = ModrinthClient.PickVersion(rebuildPool, options.ReleasesOnly);
                if (version != null) needsRebuild = true;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Fail(summary, log, $"{label}: {ex.Message}{suffix}", indent);
            return;
        }

        if (version == null)
        {
            var reason = kind == ProjectKind.Mod
                ? options.AutoRebuild && !options.AutoRebuildDownloads
                    ? $"no {options.Loader} build for MC {options.McVersion} (auto rebuild downloads is off){suffix}"
                    : $"no {options.Loader} build for MC {options.McVersion}{suffix}"
                : $"no build for MC {options.McVersion}{suffix}";
            Fail(summary, log, $"{label}: {reason}", indent);
            return;
        }

        var file = ModrinthClient.PickFile(version);
        if (file == null)
        {
            Fail(summary, log, $"{label}: version has no files", indent);
            return;
        }

        done.Add(project.Id);
        Directory.CreateDirectory(targetDir);
        var destination = Path.Combine(targetDir, Path.GetFileName(file.Filename));
        var pre = version.VersionType == "release" ? "" : $" ({version.VersionType})";

        try
        {
            if (needsRebuild && IsTrackedPatched(destination, options.ClientRoot, options.McVersion))
            {
                summary.UpToDate++;
                log?.Invoke($"{indent}= {label} -> {file.Filename} (rebuilt for MC {options.McVersion}, up to date)");
                await InstallDependenciesAsync(project, version, options, kind, summary, done, depth, log, ct).ConfigureAwait(false);
                return;
            }

            if (!needsRebuild && File.Exists(destination))
            {
                var existingHash = ModrinthClient.FileSha1(destination);
                if (!string.IsNullOrWhiteSpace(file.Hashes?.Sha1) &&
                    existingHash.Equals(file.Hashes.Sha1, StringComparison.OrdinalIgnoreCase))
                {
                    summary.UpToDate++;
                    log?.Invoke($"{indent}= {label} -> {file.Filename} (up to date)");
                    await InstallDependenciesAsync(project, version, options, kind, summary, done, depth, log, ct).ConfigureAwait(false);
                    return;
                }
            }

            if (needsRebuild)
            {
                var sourceMc = InputParser.MaxReleaseVersion(version.GameVersions) ?? "unknown";
                log?.Invoke($"{indent}+ {label} -> {version.VersionNumber}{pre} [auto rebuild MC {sourceMc} -> {options.McVersion}, mode {AutoRebuildModes.Display(options.AutoRebuildMode)}]");
                await _client.DownloadFileAsync(file.Url, destination, file.Hashes?.Sha1, ct).ConfigureAwait(false);
                try
                {
                    var patch = await Task.Run(() => JarVersionPatcher.Patch(destination, options.ClientRoot, options.McVersion), ct).ConfigureAwait(false);
                    foreach (var change in patch.Changes) log?.Invoke($"{indent}    {change}");
                    log?.Invoke($"{indent}    patched & tracked: {JarVersionPatcher.TrackerPath(options.ClientRoot)}");
                    if (!JarVersionPatcher.HasMarker(destination))
                        throw new InvalidOperationException($"patched jar is missing {JarVersionPatcher.MarkerEntry} marker");
                    var recorded = JarVersionPatcher.LoadTracker(options.ClientRoot).Any(r =>
                        r.File.Equals(patch.Record.File, StringComparison.OrdinalIgnoreCase) &&
                        r.PatchedSha1.Equals(patch.Record.PatchedSha1, StringComparison.OrdinalIgnoreCase));
                    if (!recorded) throw new InvalidOperationException("patched jar was not recorded in modified_mods/tracker.json");
                    summary.Rebuilt++;
                }
                catch
                {
                    if (File.Exists(destination)) File.Delete(destination);
                    throw;
                }
            }
            else
            {
                log?.Invoke($"{indent}+ {label} -> {version.VersionNumber}{pre}");
                await _client.DownloadFileAsync(file.Url, destination, file.Hashes?.Sha1, ct).ConfigureAwait(false);
            }
            summary.Added++;
            summary.Downloaded.Add(destination);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Fail(summary, log, $"{label}: {ex.Message}{suffix}", indent);
            return;
        }

        await InstallDependenciesAsync(project, version, options, kind, summary, done, depth, log, ct).ConfigureAwait(false);
    }

    private static bool IsTrackedPatched(string destination, string clientRoot, string mcVersion)
    {
        if (!File.Exists(destination)) return false;
        var fileName = Path.GetFileName(destination);
        var record = JarVersionPatcher.LoadTracker(clientRoot).FirstOrDefault(r =>
            r.File.Equals(fileName, StringComparison.OrdinalIgnoreCase) &&
            r.TargetMcVersion.Equals(mcVersion, StringComparison.OrdinalIgnoreCase));
        if (record == null) return false;
        return ModrinthClient.FileSha1(destination).Equals(record.PatchedSha1, StringComparison.OrdinalIgnoreCase);
    }

    private async Task InstallDependenciesAsync(
        ModProject project, ModVersion version, DownloadOptions options, string kind,
        DownloadSummary summary, HashSet<string> done, int depth, Action<string>? log, CancellationToken ct)
    {
        if (kind != ProjectKind.Mod || !options.WithDeps) return;
        foreach (var dependency in version.Dependencies)
        {
            if (dependency.DependencyType != "required" || string.IsNullOrWhiteSpace(dependency.ProjectId)) continue;
            if (done.Contains(dependency.ProjectId)) continue;
            if (options.ExcludedProjectIds?.Contains(dependency.ProjectId) == true)
            {
                log?.Invoke($"  - skipped unchecked dependency {dependency.ProjectId}");
                continue;
            }
            ModProject dep;
            try
            {
                dep = await _client.GetProjectAsync(dependency.ProjectId, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Fail(summary, log, $"{dependency.ProjectId}: {ex.Message}");
                continue;
            }
            await InstallProjectAsync(dep, options, options.ModsDir, kind, summary, done, depth + 1, log, project.Title, ct).ConfigureAwait(false);
        }
    }

    private static bool IsSelected(DownloadOptions options, string projectId, DownloadSummary summary, Action<string>? log)
    {
        if (options.SelectedProjectIds != null && !options.SelectedProjectIds.Contains(projectId))
        {
            summary.Skipped++;
            return false;
        }
        if (options.ExcludedProjectIds != null && options.ExcludedProjectIds.Contains(projectId))
        {
            summary.Skipped++;
            return false;
        }
        return true;
    }

    private static void Fail(DownloadSummary summary, Action<string>? log, string message, string indent = "")
    {
        summary.Failed++;
        summary.Errors.Add(message);
        log?.Invoke($"{indent}! {message}");
    }

    private static void Finish(DownloadSummary summary, Action<string>? log)
    {
        var rebuilt = summary.Rebuilt > 0 ? $", {summary.Rebuilt} rebuilt" : "";
        log?.Invoke($"Done: {summary.Added} downloaded{rebuilt}, {summary.UpToDate} already up to date, {summary.Skipped} skipped, {summary.Failed} failed.");
    }
}
