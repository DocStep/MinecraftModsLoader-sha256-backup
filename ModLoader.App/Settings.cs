using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModLoader.Core;

namespace ModLoader.App;

public sealed class AppSettings
{
    [JsonPropertyName("collection")] public string Collection { get; set; } = "";
    [JsonPropertyName("listText")] public string ListText { get; set; } = "";
    [JsonPropertyName("modpack")] public string Modpack { get; set; } = "";
    [JsonPropertyName("excelPath")] public string ExcelPath { get; set; } = "";
    [JsonPropertyName("sheetUrl")] public string SheetUrl { get; set; } = "";
    [JsonPropertyName("clientRoot")] public string ClientRoot { get; set; } = "";
    [JsonPropertyName("mcVersion")] public string McVersion { get; set; } = "";
    [JsonPropertyName("loader")] public string Loader { get; set; } = "fabric";
    [JsonPropertyName("downloadMods")] public bool DownloadMods { get; set; } = true;
    [JsonPropertyName("downloadResourcepacks")] public bool DownloadResourcepacks { get; set; } = true;
    [JsonPropertyName("downloadShaders")] public bool DownloadShaders { get; set; } = true;
    [JsonPropertyName("cleanMods")] public bool CleanMods { get; set; } = true;
    [JsonPropertyName("cleanResourcepacks")] public bool CleanResourcepacks { get; set; }
    [JsonPropertyName("cleanShaders")] public bool CleanShaders { get; set; }
    [JsonPropertyName("withDeps")] public bool WithDeps { get; set; } = true;
    [JsonPropertyName("releasesOnly")] public bool ReleasesOnly { get; set; }
    [JsonPropertyName("autoRebuild")] public bool AutoRebuild { get; set; } = true;
    [JsonPropertyName("autoRebuildDownloads")] public bool AutoRebuildDownloads { get; set; } = true;
    [JsonPropertyName("autoRebuildMode")] public string AutoRebuildMode { get; set; } = AutoRebuildModes.Any;
    [JsonPropertyName("targetCatalog")] public List<TargetPackEntry> TargetCatalog { get; set; } = new();
    [JsonPropertyName("activeTab")] public string ActiveTab { get; set; } = "Collection";
    [JsonPropertyName("wantSelections")] public Dictionary<string, bool> WantSelections { get; set; } = new();
    [JsonPropertyName("getSelections")] public Dictionary<string, bool> GetSelections { get; set; } = new();
    [JsonPropertyName("modSelections")] public Dictionary<string, bool> ModSelections { get; set; } = new();
    [JsonPropertyName("jarPath")] public string JarPath { get; set; } = "";
    [JsonPropertyName("patchVersion")] public string PatchVersion { get; set; } = "";

    private static string SettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ModsLoader", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath)) ?? new AppSettings();
        }
        catch { }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}
