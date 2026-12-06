using System.Text.Json;
using Serilog;

namespace SteamAutoCrack.Core.Utils.Network;

/// <summary>
///     Reads the DLC list of an app from Steam's appinfo (the data SteamCmd publishes).
///     This is the authoritative list and contains DLCs that are no longer shown on the store page
///     (delisted packs), which the "appdetails" API omits. The Steam store can therefore return 12
///     DLCs while the app owns 14.
/// </summary>
public static class SteamAppInfoClient
{
    private const string ApiUrl = "https://api.steamcmd.net/v1/info/";
    private static readonly ILogger _log = Log.ForContext(typeof(SteamAppInfoClient));
    private static readonly SemaphoreSlim CacheGate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly TimeSpan CacheTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan StaleTtl = TimeSpan.FromDays(60);

    private static string CachePath => Path.Combine(Config.Config.TempPath, "network", "appinfo_cache.json");

    /// <summary>
    ///     Full DLC id list of an app according to the appinfo, empty when it cannot be resolved.
    /// </summary>
    public static async Task<IReadOnlyList<uint>> GetDlcIdsAsync(uint appId,
        CancellationToken cancellationToken = default)
    {
        var cache = await LoadCacheAsync(cancellationToken).ConfigureAwait(false);
        cache.TryGetValue(appId, out var cached);

        if (cached != null && DateTime.UtcNow - cached.FetchedUtc < CacheTtl)
            return cached.DlcIds;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(25));

                using var response = await HttpClientProvider.Client
                    .GetAsync(ApiUrl + appId, HttpCompletionOption.ResponseContentRead, cts.Token)
                    .ConfigureAwait(false);

                if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2 << attempt), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    _log.Debug("Appinfo request for {appId} answered {code}.", appId, (int)response.StatusCode);
                    break;
                }

                var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                var ids = ParseDlcIds(appId, json);
                if (ids.Count == 0)
                {
                    _log.Debug("Appinfo for {appId} contains no DLC list.", appId);
                    break;
                }

                cache[appId] = new CacheEntry { DlcIds = ids, FetchedUtc = DateTime.UtcNow };
                await SaveCacheAsync(cache, cancellationToken).ConfigureAwait(false);
                _log.Debug("Appinfo reports {count} DLC(s) for app {appId}.", ids.Count, appId);
                return ids;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _log.Debug("Appinfo request for {appId} timed out.", appId);
            }
            catch (Exception ex)
            {
                _log.Debug(ex, "Appinfo request for {appId} failed.", appId);
            }
        }

        if (cached != null && DateTime.UtcNow - cached.FetchedUtc < StaleTtl)
        {
            _log.Debug("Using cached appinfo DLC list for {appId} ({count} DLCs).", appId, cached.DlcIds.Count);
            return cached.DlcIds;
        }

        return Array.Empty<uint>();
    }

    /// <summary>
    ///     Parses "data.{appid}.extended.listofdlc" and, as an extra safety net, every
    ///     "data.{appid}.depots.*.dlcappid" entry.
    /// </summary>
    internal static List<uint> ParseDlcIds(uint appId, string json)
    {
        var result = new List<uint>();
        var seen = new HashSet<uint>();

        void Add(uint id)
        {
            if (id == 0 || !seen.Add(id)) return;
            result.Add(id);
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("data", out var data)) return result;

            JsonElement app;
            if (!data.TryGetProperty(appId.ToString(), out app))
            {
                if (data.ValueKind != JsonValueKind.Object) return result;
                var first = data.EnumerateObject().FirstOrDefault();
                if (first.Value.ValueKind != JsonValueKind.Object) return result;
                app = first.Value;
            }

            if (app.TryGetProperty("extended", out var extended) &&
                extended.TryGetProperty("listofdlc", out var listOfDlc))
            {
                if (listOfDlc.ValueKind == JsonValueKind.String)
                {
                    foreach (var part in (listOfDlc.GetString() ?? string.Empty)
                                 .Split(',', StringSplitOptions.RemoveEmptyEntries))
                        if (uint.TryParse(part.Trim(), out var id))
                            Add(id);
                }
                else if (listOfDlc.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in listOfDlc.EnumerateArray())
                        if (item.ValueKind == JsonValueKind.Number && item.TryGetUInt32(out var id))
                            Add(id);
                        else if (item.ValueKind == JsonValueKind.String &&
                                 uint.TryParse(item.GetString(), out var parsed))
                            Add(parsed);
                }
            }

            if (app.TryGetProperty("depots", out var depots) && depots.ValueKind == JsonValueKind.Object)
                foreach (var depot in depots.EnumerateObject())
                {
                    if (depot.Value.ValueKind != JsonValueKind.Object) continue;
                    if (!depot.Value.TryGetProperty("dlcappid", out var dlcAppId)) continue;

                    if (dlcAppId.ValueKind == JsonValueKind.String &&
                        uint.TryParse(dlcAppId.GetString(), out var id))
                        Add(id);
                    else if (dlcAppId.ValueKind == JsonValueKind.Number && dlcAppId.TryGetUInt32(out var numeric))
                        Add(numeric);
                }
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Failed to parse the appinfo of app {appId}.", appId);
        }

        return result;
    }

    private static async Task<Dictionary<uint, CacheEntry>> LoadCacheAsync(CancellationToken cancellationToken)
    {
        await CacheGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(CachePath)) return new Dictionary<uint, CacheEntry>();
            var json = await File.ReadAllTextAsync(CachePath, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<Dictionary<uint, CacheEntry>>(json)
                   ?? new Dictionary<uint, CacheEntry>();
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Failed to read the appinfo cache.");
            return new Dictionary<uint, CacheEntry>();
        }
        finally
        {
            CacheGate.Release();
        }
    }

    private static async Task SaveCacheAsync(Dictionary<uint, CacheEntry> cache,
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
            _log.Debug(ex, "Failed to write the appinfo cache.");
        }
        finally
        {
            CacheGate.Release();
        }
    }

    private sealed class CacheEntry
    {
        public List<uint> DlcIds { get; set; } = new();
        public DateTime FetchedUtc { get; set; }
    }
}
