using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Serilog;

namespace SteamAutoCrack.Core.Utils.Network;

public sealed class SteamStoreAppDetails
{
    public uint AppId { get; set; }
    public string? Name { get; set; }
    public string? Type { get; set; }
    public List<uint> Dlc { get; set; } = new();
    public DateTime FetchedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
///     Small client for the public Steam store endpoints. It is used as a fallback when the Steam
///     app list database (or SteamKit) cannot resolve a DLC name, which is the reason why DLC entries
///     used to end up as "Unknown Steam app".
/// </summary>
public static class SteamStoreClient
{
    private const int MaxConcurrentRequests = 2;
    private const int MinimumRequestIntervalMs = 400;
    private static readonly ILogger _log = Log.ForContext(typeof(SteamStoreClient));
    private static readonly SemaphoreSlim RequestGate = new(MaxConcurrentRequests, MaxConcurrentRequests);
    private static readonly ConcurrentDictionary<uint, SteamStoreAppDetails> MemoryCache = new();
    private static readonly SemaphoreSlim FileGate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static DateTime _lastRequestUtc = DateTime.MinValue;
    private static bool _cacheLoaded;
    private static DateTime _rateLimitedUntilUtc = DateTime.MinValue;

    private static string CachePath => Path.Combine(Config.Config.TempPath, "network", "appdetails_cache.json");

    /// <summary>
    ///     Name of a Steam app, resolved from the store. Returns null when it cannot be resolved.
    /// </summary>
    public static async Task<string?> GetNameAsync(uint appId, CancellationToken cancellationToken = default)
    {
        var details = await GetAppDetailsAsync(appId, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(details?.Name) ? null : details!.Name;
    }

    /// <summary>
    ///     DLC ids of an app according to the store page.
    /// </summary>
    public static async Task<List<uint>> GetDlcIdsAsync(uint appId, CancellationToken cancellationToken = default)
    {
        var details = await GetAppDetailsAsync(appId, cancellationToken).ConfigureAwait(false);
        return details?.Dlc ?? new List<uint>();
    }

    public static async Task<SteamStoreAppDetails?> GetAppDetailsAsync(uint appId,
        CancellationToken cancellationToken = default)
    {
        await EnsureCacheLoadedAsync(cancellationToken).ConfigureAwait(false);

        if (MemoryCache.TryGetValue(appId, out var cached) &&
            DateTime.UtcNow - cached.FetchedUtc < TimeSpan.FromDays(30))
            return cached;

        if (DateTime.UtcNow < _rateLimitedUntilUtc)
        {
            _log.Debug("Steam store rate limited until {until:HH:mm}, using cached data for app {appId}.",
                _rateLimitedUntilUtc, appId);
            return MemoryCache.TryGetValue(appId, out var fallback) ? fallback : null;
        }

        await RequestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ThrottleAsync(cancellationToken).ConfigureAwait(false);

            var url = $"https://store.steampowered.com/api/appdetails?appids={appId}&cc=us&l=english";
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    requestCts.CancelAfter(TimeSpan.FromSeconds(25));

                    using var response = await HttpClientProvider.Client
                        .GetAsync(url, HttpCompletionOption.ResponseContentRead, requestCts.Token)
                        .ConfigureAwait(false);

                    if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden)
                    {
                        var delay = GetRetryDelay(response, attempt);
                        _log.Warning("Steam store rate limited ({code}), waiting {delay:F0}s...",
                            (int)response.StatusCode, delay.TotalSeconds);
                        if (attempt >= 2)
                        {
                            // Stop hammering the endpoint, but try again later in the same session.
                            _rateLimitedUntilUtc = DateTime.UtcNow.AddMinutes(15);
                            break;
                        }

                        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if ((int)response.StatusCode >= 500)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1 << attempt), cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    response.EnsureSuccessStatusCode();
                    var json = await response.Content.ReadAsStringAsync(requestCts.Token).ConfigureAwait(false);
                    var details = Parse(appId, json);
                    if (details == null) return null;

                    MemoryCache[appId] = details;
                    await SaveCacheAsync(cancellationToken).ConfigureAwait(false);
                    return details;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    _log.Debug("Steam store request for app {appId} timed out.", appId);
                }
                catch (HttpRequestException ex)
                {
                    _log.Debug(ex, "Steam store request for app {appId} failed.", appId);
                    await Task.Delay(TimeSpan.FromSeconds(1 << attempt), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            RequestGate.Release();
        }

        return MemoryCache.TryGetValue(appId, out var last) ? last : null;
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
            return delta > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : delta;
        return TimeSpan.FromSeconds(Math.Min(20, 2 + attempt * 3));
    }

    private static async Task ThrottleAsync(CancellationToken cancellationToken)
    {
        var elapsed = DateTime.UtcNow - _lastRequestUtc;
        var wait = MinimumRequestIntervalMs - elapsed.TotalMilliseconds;
        if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait), cancellationToken).ConfigureAwait(false);
        _lastRequestUtc = DateTime.UtcNow;
    }

    private static SteamStoreAppDetails? Parse(uint appId, string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty(appId.ToString(), out var entry)) return null;
            if (!entry.TryGetProperty("success", out var success) || !success.GetBoolean()) return null;
            if (!entry.TryGetProperty("data", out var data)) return null;

            var details = new SteamStoreAppDetails { AppId = appId };
            if (data.TryGetProperty("name", out var name)) details.Name = name.GetString();
            if (data.TryGetProperty("type", out var type)) details.Type = type.GetString();
            if (data.TryGetProperty("dlc", out var dlc) && dlc.ValueKind == JsonValueKind.Array)
                foreach (var item in dlc.EnumerateArray())
                    if (item.TryGetUInt32(out var id))
                        details.Dlc.Add(id);

            return details;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Failed to parse store details of app {appId}.", appId);
            return null;
        }
    }

    private static async Task EnsureCacheLoadedAsync(CancellationToken cancellationToken)
    {
        if (_cacheLoaded) return;
        await FileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cacheLoaded) return;
            _cacheLoaded = true;
            if (!File.Exists(CachePath)) return;

            var json = await File.ReadAllTextAsync(CachePath, cancellationToken).ConfigureAwait(false);
            var stored = JsonSerializer.Deserialize<Dictionary<uint, SteamStoreAppDetails>>(json);
            if (stored == null) return;
            foreach (var pair in stored)
                if (DateTime.UtcNow - pair.Value.FetchedUtc < TimeSpan.FromDays(90))
                    MemoryCache[pair.Key] = pair.Value;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Failed to read the store details cache.");
        }
        finally
        {
            FileGate.Release();
        }
    }

    private static async Task SaveCacheAsync(CancellationToken cancellationToken)
    {
        await FileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = Path.GetDirectoryName(CachePath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var snapshot = MemoryCache.ToDictionary(p => p.Key, p => p.Value);
            await File.WriteAllTextAsync(CachePath, JsonSerializer.Serialize(snapshot, JsonOptions), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Failed to write the store details cache.");
        }
        finally
        {
            FileGate.Release();
        }
    }
}
