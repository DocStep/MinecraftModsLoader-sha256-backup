namespace ModLoader.Core;

public static class TargetCleaner
{
    public static int CleanJars(string dir, Action<string>? log = null)
    {
        if (!Directory.Exists(dir)) return 0;
        var jars = Directory.GetFiles(dir, "*.jar");
        foreach (var jar in jars) File.Delete(jar);
        log?.Invoke($"Cleaned {jars.Length} jar(s) from {dir}");
        return jars.Length;
    }

    public static int CleanDirectory(string dir, Action<string>? log = null)
    {
        if (!Directory.Exists(dir)) return 0;
        var count = 0;
        foreach (var file in Directory.GetFiles(dir))
        {
            File.Delete(file);
            count++;
        }
        foreach (var sub in Directory.GetDirectories(dir))
        {
            Directory.Delete(sub, recursive: true);
            count++;
        }
        log?.Invoke($"Cleaned {count} item(s) from {dir}");
        return count;
    }

    public static int CleanTargets(DownloadOptions options, Action<string>? log = null)
    {
        var count = 0;
        if (options.DownloadMods && options.CleanMods) count += CleanDirectory(options.ModsDir, log);
        if (options.DownloadResourcepacks && options.CleanResourcepacks) count += CleanDirectory(options.ResourcepacksDir, log);
        if (options.DownloadShaders && options.CleanShaders) count += CleanDirectory(options.ShadersDir, log);
        return count;
    }
}
