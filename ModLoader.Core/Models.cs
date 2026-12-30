using System.Text.Json.Serialization;

namespace ModLoader.Core;

public static class ProjectKind
{
    public const string Mod = "mod";
    public const string Resourcepack = "resourcepack";
    public const string Shader = "shader";
    public const string Modpack = "modpack";
}

public enum SourceKind
{
    Collection,
    List,
    Modpack,
    Excel,
    GoogleSheet
}

public static class Loaders
{
    public const string Fabric = "fabric";
    public const string Quilt = "quilt";
    public const string Forge = "forge";
    public const string NeoForge = "neoforge";
    public const string LiteLoader = "liteloader";
    public const string ModLoader = "modloader";
    public const string Rift = "rift";
    public const string Ornithe = "ornithe";
    public const string LegacyFabric = "legacy-fabric";
    public const string NilLoader = "nilloader";

    public static readonly string[] All =
    {
        Fabric, Quilt, Forge, NeoForge, LiteLoader, ModLoader, Rift, Ornithe, LegacyFabric, NilLoader
    };

    public static string Display(string loader) => Normalize(loader) switch
    {
        Fabric => "Fabric",
        Quilt => "Quilt",
        Forge => "Forge",
        NeoForge => "NeoForge",
        LiteLoader => "LiteLoader",
        ModLoader => "ModLoader",
        Rift => "Rift",
        Ornithe => "Ornithe",
        LegacyFabric => "Legacy Fabric",
        NilLoader => "NilLoader",
        "babric" => "Babric",
        "bta-babric" => "BTA-Babric",
        "java-agent" => "Java Agent",
        "canvas" => "Canvas",
        "iris" => "Iris",
        "optifine" => "OptiFine",
        var other => other
    };

    public static string Normalize(string loader)
    {
        var l = loader.Trim().ToLowerInvariant()
            .Replace("(other versions)", " like")
            .Replace("other versions", "like")
            .Replace('-', ' ').Replace('_', ' ');
        while (l.Contains("  ")) l = l.Replace("  ", " ");
        l = l.Trim();
        return l switch
        {
            "fabric family" or "fabric like" or "fabric like " or "quilt fabric" => Quilt,
            "forge family" or "forge like" or "forge like " => NeoForge,
            "neoforge" => NeoForge,
            "legacy fabric" or "legacyfabric" => LegacyFabric,
            "liteloader" or "lite loader" => LiteLoader,
            "modloader" or "mod loader" => ModLoader,
            "nilloader" or "nil loader" => NilLoader,
            "babric" => "babric",
            "bta-babric" or "bta babric" => "bta-babric",
            "java-agent" or "java agent" => "java-agent",
            "canvas" => "canvas",
            "iris" => "iris",
            "optifine" => "optifine",
            _ => l
        };
    }

    public static string[] Map(string loader)
    {
        return Normalize(loader) switch
        {
            Quilt => new[] { "quilt", "fabric" },
            NeoForge => new[] { "neoforge" },
            var other => new[] { other }
        };
    }

    public static bool AcceptsPackLoader(string loader, string packLoader)
    {
        var accepted = Map(loader);
        return accepted.Contains(packLoader.Trim().ToLowerInvariant());
    }
}

public sealed class ModProject
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("slug")] public string Slug { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("project_type")] public string ProjectType { get; set; } = "";
    [JsonPropertyName("icon_url")] public string? IconUrl { get; set; }
    [JsonPropertyName("game_versions")] public List<string> GameVersions { get; set; } = new();
    [JsonPropertyName("loaders")] public List<string> Loaders { get; set; } = new();
}

public sealed class ModVersionFile
{
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("filename")] public string Filename { get; set; } = "";
    [JsonPropertyName("primary")] public bool Primary { get; set; }
    [JsonPropertyName("hashes")] public VersionHashes? Hashes { get; set; }
}

public sealed class VersionHashes
{
    [JsonPropertyName("sha1")] public string? Sha1 { get; set; }
}

public sealed class VersionDependency
{
    [JsonPropertyName("dependency_type")] public string DependencyType { get; set; } = "";
    [JsonPropertyName("project_id")] public string? ProjectId { get; set; }
}

public sealed class ModVersion
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("project_id")] public string ProjectId { get; set; } = "";
    [JsonPropertyName("version_number")] public string VersionNumber { get; set; } = "";
    [JsonPropertyName("version_type")] public string VersionType { get; set; } = "";
    [JsonPropertyName("date_published")] public DateTimeOffset DatePublished { get; set; }
    [JsonPropertyName("game_versions")] public List<string> GameVersions { get; set; } = new();
    [JsonPropertyName("loaders")] public List<string> Loaders { get; set; } = new();
    [JsonPropertyName("files")] public List<ModVersionFile> Files { get; set; } = new();
    [JsonPropertyName("dependencies")] public List<VersionDependency> Dependencies { get; set; } = new();
}

public sealed class ModrinthCollection
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("projects")] public List<string> Projects { get; set; } = new();
}

public sealed class DownloadOptions
{
    public SourceKind SourceKind { get; set; } = SourceKind.Collection;
    public string SourceInput { get; set; } = "";
    public string McVersion { get; set; } = "";
    public string Loader { get; set; } = Loaders.Fabric;
    public string ClientRoot { get; set; } = ".";
    public bool DownloadMods { get; set; } = true;
    public bool DownloadResourcepacks { get; set; } = true;
    public bool DownloadShaders { get; set; } = true;
    public bool CleanMods { get; set; } = true;
    public bool CleanResourcepacks { get; set; }
    public bool CleanShaders { get; set; }
    public bool WithDeps { get; set; } = true;
    public bool ReleasesOnly { get; set; }
    public bool AutoRebuild { get; set; } = true;
    public bool AutoRebuildDownloads { get; set; } = true;
    public string AutoRebuildMode { get; set; } = AutoRebuildModes.Any;
    public HashSet<string>? SelectedProjectIds { get; set; }
    public HashSet<string>? ExcludedProjectIds { get; set; }
    public HashSet<string>? SelectedRowKeys { get; set; }

    public string ModsDir => Path.Combine(ClientRoot, "mods");
    public string ResourcepacksDir => Path.Combine(ClientRoot, "resourcepacks");
    public string ShadersDir => Path.Combine(ClientRoot, "shaders");
}

public sealed class PreviewItem
{
    public string Key { get; set; } = "";
    public string? ProjectId { get; set; }
    public string Title { get; set; } = "";
    public string Slug { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Detail { get; set; } = "";
    public string? IconUrl { get; set; }
    public bool Available { get; set; } = true;
    public string Availability { get; set; } = "Available";
    public bool NeedsRebuild { get; set; }
    public bool Removable { get; set; }
}

public static class AutoRebuildModes
{
    public const string Any = "any";
    public const string Major = "major";
    public const string Minor = "minor";

    public static readonly string[] All = { Any, Major, Minor };

    public static string Normalize(string? mode)
    {
        var m = (mode ?? "").Trim().ToLowerInvariant();
        return m switch
        {
            "off" or "none" or "disabled" => Any,
            Major => Major,
            Minor => Minor,
            _ => Any
        };
    }

    public static string Display(string? mode) => Normalize(mode) switch
    {
        Major => "major (26.*)",
        Minor => "minor (26.4.*)",
        _ => "any"
    };

    public static List<ModVersion> FilterVersions(IEnumerable<ModVersion> versions, string targetMc, string? mode)
    {
        var normalized = Normalize(mode);
        if (normalized == Any) return versions.ToList();
        return versions.Where(v => v.GameVersions.Any(gv => InputParser.VersionInLine(gv, targetMc, normalized))).ToList();
    }
}

public sealed class PreviewResult
{
    public List<PreviewItem> Items { get; } = new();
    public List<string> Warnings { get; } = new();
}

public sealed class DownloadSummary
{
    public int Added { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }
    public int UpToDate { get; set; }
    public int Rebuilt { get; set; }
    public List<string> Errors { get; } = new();
    public List<string> Downloaded { get; } = new();
}

public static class InputParser
{
    public static string? ParseCollectionId(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var s = input.Trim().Trim('"');
        if (File.Exists(s))
        {
            var text = File.ReadAllText(s);
            var m = System.Text.RegularExpressions.Regex.Match(text, @"https?://\S+");
            if (m.Success) s = m.Value;
        }
        var match = System.Text.RegularExpressions.Regex.Match(s, @"collection/([A-Za-z0-9]+)");
        if (match.Success) return match.Groups[1].Value;
        if (System.Text.RegularExpressions.Regex.IsMatch(s, @"^[A-Za-z0-9]+$")) return s;
        return null;
    }

    public static (string Slug, string? VersionRef)? ParseModpackLink(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var s = input.Trim().Trim('"');
        var m = System.Text.RegularExpressions.Regex.Match(
            s, @"modrinth\.com/(?:modpack|project)/([^/?#\s]+)(?:/version/([^/?#\s]+))?");
        if (m.Success) return (m.Groups[1].Value, m.Groups[2].Success ? m.Groups[2].Value : null);
        if (System.Text.RegularExpressions.Regex.IsMatch(s, @"^[\w.-]+$")) return (s, null);
        return null;
    }

    public static string? ParseGoogleSheetExportUrl(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var s = input.Trim().Trim('"');
        var pub = System.Text.RegularExpressions.Regex.Match(s, @"/spreadsheets/d/e/([\w-]+)");
        if (pub.Success) return $"https://docs.google.com/spreadsheets/d/e/{pub.Groups[1].Value}/pub?output=xlsx";
        var normal = System.Text.RegularExpressions.Regex.Match(s, @"/spreadsheets/d/([\w-]+)");
        if (normal.Success) return $"https://docs.google.com/spreadsheets/d/{normal.Groups[1].Value}/export?format=xlsx";
        return null;
    }

    public static List<string> ParseModrinthList(string input)
    {
        IEnumerable<string> lines;
        if (!string.IsNullOrWhiteSpace(input) && File.Exists(input.Trim().Trim('"')))
            lines = File.ReadAllLines(input.Trim().Trim('"'));
        else
            lines = input.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        var result = new List<string>();
        foreach (var raw in lines)
        {
            var line = System.Text.RegularExpressions.Regex.Replace(raw, "#.*$", "").Trim();
            if (line.Length == 0) continue;
            var url = System.Text.RegularExpressions.Regex.Match(line, @"modrinth\.com/[a-z]+/([^/?#\s]+)");
            result.Add(url.Success ? url.Groups[1].Value : line);
        }
        return result;
    }

    public static string NormalizeTitle(string s)
    {
        s = System.Text.RegularExpressions.Regex.Replace(s.ToLowerInvariant(), @"\s*\([^)]*\)\s*$", "");
        var tokens = s.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t is "&" or "and" or "n" or "n'" or "'n'" ? "and" : t);
        var joined = string.Concat(tokens);
        return System.Text.RegularExpressions.Regex.Replace(joined, @"[^\p{L}\p{Nd}]", "");
    }

    public static string? MaxReleaseVersion(IEnumerable<string> versions)
    {
        return versions
            .Where(v => System.Text.RegularExpressions.Regex.IsMatch(v, @"^\d+\.\d+(\.\d+)?$"))
            .OrderByDescending(v => Version.TryParse(v, out var parsed) ? parsed : new Version(0, 0))
            .FirstOrDefault();
    }

    public static bool VersionInLine(string sourceVersion, string targetMc, string? mode)
    {
        var normalized = AutoRebuildModes.Normalize(mode);
        if (normalized == AutoRebuildModes.Any) return true;
        var source = VersionParts(sourceVersion);
        var target = VersionParts(targetMc);
        if (source == null || target == null) return false;
        if (source.Value.Major != target.Value.Major) return false;
        if (normalized == AutoRebuildModes.Major) return true;
        return source.Value.Minor != null && target.Value.Minor != null && source.Value.Minor == target.Value.Minor;
    }

    private static (int Major, int? Minor)? VersionParts(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;
        var match = System.Text.RegularExpressions.Regex.Match(version.Trim(), @"^(\d+)(?:\.(\d+))?");
        if (!match.Success) return null;
        var major = int.Parse(match.Groups[1].Value);
        int? minor = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : null;
        return (major, minor);
    }

    public static string? FilenameFromDisposition(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        var star = System.Text.RegularExpressions.Regex.Match(header, @"filename\*=utf-8''([^;]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (star.Success) return Uri.UnescapeDataString(star.Groups[1].Value.Trim('"'));
        var plain = System.Text.RegularExpressions.Regex.Match(header, @"filename=""?([^"";]+)""?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return plain.Success ? plain.Groups[1].Value : null;
    }

    public static string SanitizeFileName(string name)
    {
        var cleaned = System.Text.RegularExpressions.Regex.Replace(name, @"[\\/:*?""<>|]", "_");
        return string.IsNullOrWhiteSpace(cleaned) ? "download.jar" : cleaned;
    }
}
