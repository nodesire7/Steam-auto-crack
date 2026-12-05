using System.Net;
using System.Net.Http;
using System.Text.Json;
using Serilog;

namespace SteamAutoCrack.Core.Utils.Network;

public sealed class GitHubAssetInfo
{
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public long Size { get; set; }
    public string? Sha256 { get; set; }
}

public sealed class GitHubReleaseInfo
{
    public string Owner { get; set; } = string.Empty;
    public string Repository { get; set; } = string.Empty;
    public string Tag { get; set; } = string.Empty;
    public List<GitHubAssetInfo> Assets { get; set; } = new();

    /// <summary>How this information was obtained: api, api-proxy, html, cache.</summary>
    public string Source { get; set; } = string.Empty;

    public DateTime FetchedUtc { get; set; } = DateTime.UtcNow;

    public GitHubAssetInfo? GetAsset(string name)
    {
        return Assets.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
///     Resolves the newest release of a GitHub repository. Three independent strategies are used so
///     that a rate limited API (HTTP 403), a blocked github.com or an unreachable mirror does not
///     stop the update:
///     1. api.github.com with/without token, directly or through the fastest mirror,
///     2. the "/releases/latest" redirect of the normal website (no API quota at all),
///     3. the last successful result cached on disk.
/// </summary>
public static class GitHubReleaseClient
{
    private static readonly ILogger _log = Log.ForContext(typeof(GitHubReleaseClient));
    private static readonly SemaphoreSlim CacheGate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(2);
    private static readonly TimeSpan CacheMaxAge = TimeSpan.FromDays(30);

    private static string CachePath => Path.Combine(Config.Config.TempPath, "network", "releases.json");

    public static async Task<GitHubReleaseInfo?> GetLatestAsync(string owner, string repository,
        string? token = null, IEnumerable<string>? expectedAssets = null,
        CancellationToken cancellationToken = default)
    {
        var cache = await LoadCacheAsync(cancellationToken).ConfigureAwait(false);
        var key = CacheKey(owner, repository);
        cache.TryGetValue(key, out var cached);

        if (cached != null && DateTime.UtcNow - cached.FetchedUtc < CacheTtl)
        {
            cached.Source = "cache";
            _log.Debug("Using cached release info for {owner}/{repo}: {tag}", owner, repository, cached.Tag);
            if (expectedAssets == null || expectedAssets.All(a => cached.GetAsset(a) != null)) return cached;
        }

        var expected = expectedAssets?.Where(a => !string.IsNullOrWhiteSpace(a)).Distinct().ToArray()
                       ?? Array.Empty<string>();

        // Strategy 1: official API (best data, digest included) when a token is available.
        if (!string.IsNullOrWhiteSpace(token))
        {
            var fromApi = await TryApiAsync(owner, repository, token.Trim(), null, cancellationToken)
                .ConfigureAwait(false);
            if (fromApi != null)
                return await StoreAsync(cache, key, fromApi, cancellationToken).ConfigureAwait(false);
        }

        // Strategy 2: website redirect, works without any API quota.
        var fromHtml = await TryWebsiteAsync(owner, repository, expected, cancellationToken).ConfigureAwait(false);
        if (fromHtml != null)
        {
            if (!string.IsNullOrWhiteSpace(token))
            {
                var enriched = await TryApiAsync(owner, repository, token.Trim(), fromHtml.Tag, cancellationToken)
                    .ConfigureAwait(false);
                if (enriched != null) fromHtml = enriched;
            }

            return await StoreAsync(cache, key, fromHtml, cancellationToken).ConfigureAwait(false);
        }

        // Strategy 3: last known good answer from the disk cache.
        if (cached != null && DateTime.UtcNow - cached.FetchedUtc < CacheMaxAge)
        {
            _log.Warning(
                "Could not reach GitHub, using cached release info for {owner}/{repo} ({tag}, {age:F0} h old).",
                owner, repository, cached.Tag, (DateTime.UtcNow - cached.FetchedUtc).TotalHours);
            cached.Source = "cache";
            return cached;
        }

        _log.Error("Could not resolve the latest release of {owner}/{repo} by any method.", owner, repository);
        return null;
    }

    /// <summary>
    ///     Forgets the cached release of a repository, e.g. after a corrupted download.
    /// </summary>
    public static async Task InvalidateAsync(string owner, string repository,
        CancellationToken cancellationToken = default)
    {
        var cache = await LoadCacheAsync(cancellationToken).ConfigureAwait(false);
        if (cache.Remove(CacheKey(owner, repository)))
            await SaveCacheAsync(cache, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<GitHubReleaseInfo?> TryApiAsync(string owner, string repository, string? token,
        string? tag, CancellationToken cancellationToken)
    {
        var apiUrl = string.IsNullOrWhiteSpace(tag)
            ? $"https://api.github.com/repos/{owner}/{repository}/releases/latest"
            : $"https://api.github.com/repos/{owner}/{repository}/releases/tags/{tag}";

        var routes = new List<string> { apiUrl };
        routes.AddRange(ProxyPool.Candidates(apiUrl).Where(u => !u.Equals(apiUrl, StringComparison.OrdinalIgnoreCase)));

        foreach (var route in routes)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, route);
                if (!string.IsNullOrWhiteSpace(token))
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
                request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
                request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(20));

                using var response = await HttpClientProvider.Client.SendAsync(request, cts.Token)
                    .ConfigureAwait(false);

                var isMirror = !route.Equals(apiUrl, StringComparison.OrdinalIgnoreCase);
                if (!response.IsSuccessStatusCode)
                {
                    var hint = (int)response.StatusCode == 403
                        ? " (API rate limit, set a GitHub token in config.json or keep using the redirect method)"
                        : string.Empty;
                    _log.Debug("GitHub API route {route} answered {code}{hint}.", route, (int)response.StatusCode, hint);
                    continue;
                }

                var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                var info = ParseRelease(owner, repository, json, isMirror ? "api-proxy" : "api");
                if (info != null) return info;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _log.Debug("GitHub API route {route} timed out.", route);
            }
            catch (Exception ex)
            {
                _log.Debug(ex, "GitHub API route {route} failed.", route);
            }
        }

        return null;
    }

    private static GitHubReleaseInfo? ParseRelease(string owner, string repository, string json, string source)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var tag = root.TryGetProperty("tag_name", out var tagElement) ? tagElement.GetString() : null;
            if (string.IsNullOrWhiteSpace(tag)) return null;

            var info = new GitHubReleaseInfo
            {
                Owner = owner, Repository = repository, Tag = tag!, Source = source
            };

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nameElement) ? nameElement.GetString() : null;
                    var url = asset.TryGetProperty("browser_download_url", out var urlElement)
                        ? urlElement.GetString()
                        : null;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) continue;

                    var item = new GitHubAssetInfo { Name = name!, Url = url! };
                    if (asset.TryGetProperty("size", out var sizeElement) &&
                        sizeElement.TryGetInt64(out var size))
                        item.Size = size;

                    if (asset.TryGetProperty("digest", out var digestElement))
                    {
                        var digest = digestElement.GetString();
                        if (!string.IsNullOrWhiteSpace(digest))
                        {
                            item.Sha256 = digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                                ? digest["sha256:".Length..].Trim()
                                : digest.Trim();
                        }
                    }

                    info.Assets.Add(item);
                }
            }

            return info;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Failed to parse the GitHub release JSON.");
            return null;
        }
    }

    private static async Task<GitHubReleaseInfo?> TryWebsiteAsync(string owner, string repository,
        string[] expectedAssets, CancellationToken cancellationToken)
    {
        var latestUrl = $"https://github.com/{owner}/{repository}/releases/latest";
        var routes = ProxyPool.Candidates(latestUrl);
        if (routes.Count == 0) routes = new[] { latestUrl };

        foreach (var route in routes)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(15));

                using var request = new HttpRequestMessage(HttpMethod.Head, route);
                using var response = await HttpClientProvider.Client.SendAsync(request, cts.Token)
                    .ConfigureAwait(false);

                var finalUri = response.RequestMessage?.RequestUri?.ToString() ?? route;
                var tag = ExtractTagFromUrl(finalUri);
                if (string.IsNullOrWhiteSpace(tag))
                {
                    _log.Debug("Could not read the release tag from {url}.", finalUri);
                    continue;
                }

                var info = new GitHubReleaseInfo
                {
                    Owner = owner, Repository = repository, Tag = tag!, Source = "html"
                };

                foreach (var assetName in expectedAssets)
                {
                    var assetUrl =
                        $"https://github.com/{owner}/{repository}/releases/download/{tag}/{Uri.EscapeDataString(assetName)}";
                    var asset = await ProbeAssetAsync(assetUrl, assetName, cancellationToken).ConfigureAwait(false);
                    if (asset != null) info.Assets.Add(asset);
                }

                if (expectedAssets.Length > 0 && info.Assets.Count == 0)
                {
                    _log.Debug("Release {tag} of {owner}/{repo} has no expected asset yet.", tag, owner, repository);
                    continue;
                }

                _log.Debug("Resolved {owner}/{repo} release {tag} via the website redirect.", owner, repository,
                    tag);
                return info;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _log.Debug("Website route {route} timed out.", route);
            }
            catch (Exception ex)
            {
                _log.Debug(ex, "Website route {route} failed.", route);
            }
        }

        return null;
    }

    private static async Task<GitHubAssetInfo?> ProbeAssetAsync(string url, string name,
        CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(20));

            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = await HttpClientProvider.Client.SendAsync(request, cts.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode) return null;

            var size = response.Content.Headers.ContentLength ?? 0;
            return new GitHubAssetInfo { Name = name, Url = url, Size = size };
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Failed to probe asset {url}.", url);
            return null;
        }
    }

    public static string? ExtractTagFromUrl(string url)
    {
        const string marker = "/releases/tag/";
        var index = url.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return null;
        var tag = url[(index + marker.Length)..];
        var cut = tag.IndexOfAny(new[] { '?', '#' });
        if (cut >= 0) tag = tag[..cut];
        tag = tag.Trim('/');
        return string.IsNullOrWhiteSpace(tag) ? null : Uri.UnescapeDataString(tag);
    }

    private static string CacheKey(string owner, string repository)
    {
        return $"{owner}/{repository}".ToLowerInvariant();
    }

    private static async Task<GitHubReleaseInfo> StoreAsync(Dictionary<string, GitHubReleaseInfo> cache, string key,
        GitHubReleaseInfo info, CancellationToken cancellationToken)
    {
        info.FetchedUtc = DateTime.UtcNow;
        cache[key] = info;
        await SaveCacheAsync(cache, cancellationToken).ConfigureAwait(false);
        _log.Information("Latest release of {key} is {tag} (via {source}).", key, info.Tag, info.Source);
        return info;
    }

    private static async Task<Dictionary<string, GitHubReleaseInfo>> LoadCacheAsync(
        CancellationToken cancellationToken)
    {
        await CacheGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(CachePath)) return new Dictionary<string, GitHubReleaseInfo>();
            var json = await File.ReadAllTextAsync(CachePath, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<Dictionary<string, GitHubReleaseInfo>>(json) ??
                   new Dictionary<string, GitHubReleaseInfo>();
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Failed to read the release cache.");
            return new Dictionary<string, GitHubReleaseInfo>();
        }
        finally
        {
            CacheGate.Release();
        }
    }

    private static async Task SaveCacheAsync(Dictionary<string, GitHubReleaseInfo> cache,
        CancellationToken cancellationToken)
    {
        await CacheGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = Path.GetDirectoryName(CachePath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(CachePath, JsonSerializer.Serialize(cache, JsonOptions), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Failed to write the release cache.");
        }
        finally
        {
            CacheGate.Release();
        }
    }
}
