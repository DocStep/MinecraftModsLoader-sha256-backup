using System.Text.Json;
using System.Text.Json.Serialization;

namespace ModLoader.Core;

public sealed class TargetPackEntry
{
    public string Key { get; set; } = "";
    public string? ProjectId { get; set; }
    public string Slug { get; set; } = "";
    public string Title { get; set; } = "";
    public string Kind { get; set; } = "";
}

public sealed class TargetPack
{
    public const string CurrentFormat = "modloader-targetpack";

    public string Format { get; set; } = CurrentFormat;
    public int Version { get; set; } = 1;
    public string McVersion { get; set; } = "";
    public string Loader { get; set; } = "";
    public string ExportedUtc { get; set; } = "";
    [JsonPropertyName("trackedMods")] public List<TargetPackEntry> Mods { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOut = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static TargetPack Load(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Target pack file not found", path);
        var pack = JsonSerializer.Deserialize<TargetPack>(File.ReadAllText(path), JsonOut)
                   ?? throw new InvalidOperationException("Target pack file is empty");
        if (!string.Equals(pack.Format, CurrentFormat, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Not a ModLoader target pack: {Path.GetFileName(path)}");
        pack.Mods ??= new List<TargetPackEntry>();
        return pack;
    }

    public void Save(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOut));
    }
}
