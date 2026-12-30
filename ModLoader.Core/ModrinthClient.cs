using System.Net;
using System.Text.Json;

namespace ModLoader.Core;

public sealed class ModrinthClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly JsonSerializerOptions _json = new() { PropertyNameCaseInsensitive = true };

    public ModrinthClient(string token = "")
    {
        var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All };
        _http = new HttpClient(handler);
        _http.DefaultRequestHeaders.Add("User-Agent", "mc-mod-loader-app/1.0");
        if (!string.IsNullOrWhiteSpace(token))
            _http.DefaultRequestHeaders.Add("Authorization", token);
    }

    public async Task<T> GetJsonAsync<T>(string url, CancellationToken ct = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 5)
            {
                var wait = 15;
                if (response.Headers.TryGetValues("X-Ratelimit-Reset", out var values))
                {
                    var first = values.FirstOrDefault();
                    if (int.TryParse(first, out var seconds) && seconds > 0) wait = seconds + 1;
                }
                await Task.Delay(TimeSpan.FromSeconds(wait), ct).ConfigureAwait(false);
                continue;
            }
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new ModrinthNotFoundException(url);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return await JsonSerializer.DeserializeAsync<T>(stream, _json, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Empty response from Modrinth");
        }
    }

    public async Task<ModrinthCollection> GetCollectionAsync(string collectionId, CancellationToken ct = default)
    {
        var url = $"https://api.modrinth.com/v3/collection/{Uri.EscapeDataString(collectionId)}";
        try
        {
            return await GetJsonAsync<ModrinthCollection>(url, ct).ConfigureAwait(false);
        }
        catch (ModrinthNotFoundException)
        {
            return await GetJsonAsync<ModrinthCollection>(
                $"https://api.modrinth.com/v2/collection/{Uri.EscapeDataString(collectionId)}", ct).ConfigureAwait(false);
        }
    }

    public async Task<List<ModProject>> GetProjectsAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        var result = new List<ModProject>();
        for (var i = 0; i < ids.Count; i += 50)
        {
            var chunk = ids.Skip(i).Take(50).ToList();
            var q = Uri.EscapeDataString("[" + string.Join(",", chunk.Select(id => $"\"{id}\"")) + "]");
            var projects = await GetJsonAsync<List<ModProject>>(
                $"https://api.modrinth.com/v2/projects?ids={q}", ct).ConfigureAwait(false);
            result.AddRange(projects);
        }
        return result;
    }

    public async Task<ModProject> GetProjectAsync(string idOrSlug, CancellationToken ct = default)
    {
        return await GetJsonAsync<ModProject>(
            $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(idOrSlug)}", ct).ConfigureAwait(false);
    }

    public async Task<List<ModVersion>> GetVersionsAsync(
        string projectId, string mcVersion, string? loader, CancellationToken ct = default)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(mcVersion))
            query.Add($"game_versions={Uri.EscapeDataString("[\"" + mcVersion + "\"]")}");
        if (!string.IsNullOrWhiteSpace(loader))
        {
            var loaders = Loaders.Map(loader);
            query.Add($"loaders={Uri.EscapeDataString("[" + string.Join(",", loaders.Select(l => $"\"{l}\"")) + "]")}");
        }
        var url = $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(projectId)}/version?{string.Join("&", query)}";
        return await GetJsonAsync<List<ModVersion>>(url, ct).ConfigureAwait(false);
    }

    public async Task<ModProject?> FindProjectAsync(string query, string mcVersion, string loader, CancellationToken ct = default)
    {
        var wanted = InputParser.NormalizeTitle(query);
        var loaderCats = string.Join(",", Loaders.Map(loader).Select(l => $"\"categories:{l}\""));
        var facets = new[]
        {
            $"[[\"project_type:mod\"],[{loaderCats}],[\"versions:{mcVersion}\"]]",
            $"[[\"project_type:mod\"],[{loaderCats}]]",
            "[[\"project_type:mod\"]]"
        };
        foreach (var facet in facets)
        {
            var url = $"https://api.modrinth.com/v2/search?limit=10&query={Uri.EscapeDataString(query)}&facets={Uri.EscapeDataString(facet)}";
            var result = await GetJsonAsync<SearchResult>(url, ct).ConfigureAwait(false);
            var exact = result.Hits.FirstOrDefault(h =>
                InputParser.NormalizeTitle(h.Title) == wanted || InputParser.NormalizeTitle(h.Slug) == wanted);
            if (exact != null)
                return await GetProjectAsync(exact.Slug, ct).ConfigureAwait(false);
        }
        return null;
    }

    public async Task<string?> GetLatestMinecraftVersionAsync(CancellationToken ct = default)
    {
        var tags = await GetJsonAsync<List<GameVersionTag>>(
            "https://api.modrinth.com/v2/tag/game_version", ct).ConfigureAwait(false);
        return InputParser.MaxReleaseVersion(
            tags.Where(t => t.VersionType == "release").Select(t => t.Version));
    }

    public static ModVersion? PickVersion(IEnumerable<ModVersion> versions, bool releasesOnly)
    {
        var list = versions.OrderByDescending(v => v.DatePublished).ToList();
        var release = list.FirstOrDefault(v => v.VersionType == "release");
        if (release != null) return release;
        return releasesOnly ? null : list.FirstOrDefault();
    }

    public static ModVersionFile? PickFile(ModVersion version)
    {
        return version.Files.FirstOrDefault(f => f.Primary) ?? version.Files.FirstOrDefault();
    }

    public sealed class DirectDownloadResult
    {
        public bool Added { get; set; }
        public bool UpToDate { get; set; }
        public string FileName { get; set; } = "";
    }

    public async Task<DirectDownloadResult> DownloadDirectAsync(
        string url, string targetDir, string label, CancellationToken ct = default)
    {
        Directory.CreateDirectory(targetDir);
        var temp = Path.Combine(targetDir, "_download_" + Guid.NewGuid().ToString("N") + ".part");
        try
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = File.Create(temp))
            {
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            }

            await using (var check = File.OpenRead(temp))
            {
                var sig = new byte[2];
                var read = await check.ReadAsync(sig.AsMemory(0, 2), ct).ConfigureAwait(false);
                if (read < 2 || sig[0] != 0x50 || sig[1] != 0x4B)
                    throw new InvalidOperationException("direct link returned a web page, not a .jar (use a direct download link)");
            }

            var fileName = InputParser.FilenameFromDisposition(response.Content.Headers.ContentDisposition?.ToString());
            if (string.IsNullOrWhiteSpace(fileName))
            {
                var finalUri = response.RequestMessage?.RequestUri ?? new Uri(url);
                fileName = Uri.UnescapeDataString(finalUri.Segments.LastOrDefault() ?? "");
            }
            fileName = InputParser.SanitizeFileName(fileName);
            if (!fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                fileName = InputParser.SanitizeFileName(label) + ".jar";

            var dest = Path.Combine(targetDir, fileName);
            if (File.Exists(dest) && FileSha1(dest) == FileSha1(temp))
            {
                File.Delete(temp);
                return new DirectDownloadResult { Added = false, UpToDate = true, FileName = fileName };
            }
            File.Move(temp, dest, overwrite: true);
            return new DirectDownloadResult { Added = true, FileName = fileName };
        }
        catch
        {
            if (File.Exists(temp)) File.Delete(temp);
            throw;
        }
    }

    public async Task DownloadFileAsync(
        string url, string destinationPath, string? sha1, CancellationToken ct = default)
    {
        var temp = destinationPath + ".part";
        try
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = File.Create(temp))
            {
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            }
            if (!string.IsNullOrWhiteSpace(sha1))
            {
                var hash = FileSha1(temp);
                if (!hash.Equals(sha1, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(temp);
                    throw new InvalidOperationException("checksum mismatch");
                }
            }
            File.Move(temp, destinationPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(temp)) File.Delete(temp);
            throw;
        }
    }

    public async Task<string> DownloadRawTempFileAsync(string url, CancellationToken ct = default)
    {
        var temp = Path.GetTempFileName();
        try
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var output = File.Create(temp);
            await input.CopyToAsync(output, ct).ConfigureAwait(false);
            return temp;
        }
        catch
        {
            if (File.Exists(temp)) File.Delete(temp);
            throw;
        }
    }

    public static string FileSha1(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(stream));
    }

    public static bool IsZipFile(string path)
    {
        using var stream = File.OpenRead(path);
        var sig = new byte[2];
        var read = stream.Read(sig, 0, 2);
        return read == 2 && sig[0] == 0x50 && sig[1] == 0x4B;
    }

    public void Dispose() => _http.Dispose();

    private sealed class GameVersionTag
    {
        [System.Text.Json.Serialization.JsonPropertyName("version")] public string Version { get; set; } = "";
        [System.Text.Json.Serialization.JsonPropertyName("version_type")] public string VersionType { get; set; } = "";
    }

    private sealed class SearchResult
    {
        [System.Text.Json.Serialization.JsonPropertyName("hits")] public List<SearchHit> Hits { get; set; } = new();
    }

    private sealed class SearchHit
    {
        [System.Text.Json.Serialization.JsonPropertyName("slug")] public string Slug { get; set; } = "";
        [System.Text.Json.Serialization.JsonPropertyName("title")] public string Title { get; set; } = "";
    }
}

public sealed class ModrinthNotFoundException : Exception
{
    public ModrinthNotFoundException(string url) : base($"Not found: {url}") { }
}
