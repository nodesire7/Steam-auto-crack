using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using FuzzySharp;
using FuzzySharp.SimilarityRatio;
using FuzzySharp.SimilarityRatio.Scorer.Composite;
using NinjaNye.SearchExtensions;
using Serilog;
using SQLite;
using SteamAutoCrack.Core.Utils.Network;

namespace SteamAutoCrack.Core.Utils;

[Table("steamapp")]
public class SteamApp
{
    [JsonPropertyName("appid")]
    [Column("appid")]
    [PrimaryKey]
    public uint? AppId { get; set; }

    [JsonPropertyName("name")]
    [Column("name")]
    public string? Name { get; set; }

    public override string ToString()
    {
        return $"{AppId}={Name}";
    }
}

public class AppList
{
    [JsonPropertyName("apps")] public List<SteamApp>? Apps { get; set; }

    [JsonPropertyName("have_more_results")]
    public bool HaveMoreResults { get; set; }

    [JsonPropertyName("last_appid")] public uint LastAppId { get; set; }
}

public class StoreSteamAppsV1
{
    [JsonPropertyName("response")] public AppList? AppList { get; set; }
}

public class SteamAppList
{
    private const int FuzzySearchScore = 80;

    private static readonly string steamapplisturl = "https://api.steampowered.com/IStoreService/GetAppList/v1/";

    private static readonly ILogger _log = Log.ForContext<SteamAppList>();

    private static bool bInited;

    private static bool bDisposed;

    private static readonly string Database = Path.Combine(Config.Config.TempPath, "SteamAppList.db");

    public static SQLiteAsyncConnection? db;

    private static TaskCompletionSource<bool> _initializationTcs = new();

    public static async Task<bool> Initialize(bool forceupdate = false, CancellationToken cancellationToken = default)
    {
        try
        {
            bDisposed = false;
            _log.Debug("Initializing Steam App list...");
            if (!Directory.Exists(Config.Config.TempPath))
                Directory.CreateDirectory(Config.Config.TempPath);

            _initializationTcs = new TaskCompletionSource<bool>();

            db = new SQLiteAsyncConnection(Database);
            await db.CreateTableAsync<SteamApp>().ConfigureAwait(false);
            var count = await db.Table<SteamApp>().CountAsync().ConfigureAwait(false);

            var dbExistsWithData = File.Exists(Database) && count > 0;
            var needsUpdate = DateTime.Now.Subtract(File.GetLastWriteTimeUtc(Database)).TotalDays >= 7 || count == 0 ||
                              forceupdate;
            if (bInited && !needsUpdate && !forceupdate)
            {
                _log.Debug("Already initialized Steam App list.");
                return true;
            }

            // Make db firstly inited if there's data
            if (dbExistsWithData)
            {
                _log.Debug("Database exists with {count} apps. Marking as initialized.", count);
                bInited = true;
                _initializationTcs.TrySetResult(true);
            }

            if (needsUpdate)
                try
                {
                    _log.Information("Updating Steam App list...");
                    if (string.IsNullOrWhiteSpace(Config.Config.EMUGameInfoConfigs.SteamWebAPIKey))
                    {
                        _log.Warning(
                            "Steam Web API Key / Access Token not set, the Steam app list cannot be refreshed. " +
                            "DLC names will be resolved from the Steam store instead.");
                        if (!dbExistsWithData) bDisposed = true;
                        return false;
                    }

                    var lastAppId = 0u;
                    var haveMore = false;
                    var allApps = new List<SteamApp>();
                    var requestKey = Config.Config.EMUGameInfoConfigs.SteamWebAPIKey;
                    var authParam = Config.Config.EMUGameInfoConfigs.SteamWebAPIKeyType == SteamWebAPIKeyType.AccessToken
                        ? $"key=&access_token={requestKey}"
                        : $"key={requestKey}";

                    var maxRetries = Math.Max(3, Config.Config.NetworkConfigs.MaxRetries);

                    do
                    {
                        var url = $"{steamapplisturl}?{authParam}&max_results=50000&last_appid={lastAppId}";
                        _log.Debug("Requesting Steam App list batch with last_appid={lastAppId}", lastAppId);

                        var steamApps = await FetchBatchAsync(url, maxRetries, cancellationToken).ConfigureAwait(false);
                        if (steamApps == null)
                        {
                            _log.Error("Exhausted retries fetching the Steam App list, keeping the existing database.");
                            if (!dbExistsWithData) bDisposed = true;
                            return false;
                        }

                        if (steamApps.AppList?.Apps is { Count: > 0 })
                        {
                            allApps.AddRange(steamApps.AppList.Apps);
                            _log.Debug("Fetched {count} apps in this batch.", steamApps.AppList.Apps.Count);
                        }

                        haveMore = steamApps.AppList?.HaveMoreResults ?? false;
                        lastAppId = steamApps.AppList?.LastAppId ?? 0;
                    } while (haveMore);

                    if (allApps.Count > 0)
                    {
                        await db.InsertAllAsync(allApps, "OR IGNORE").ConfigureAwait(false);
                        _log.Information("Updated Steam App list. Total fetched apps: {count}", allApps.Count);
                    }
                    else
                    {
                        _log.Information("No apps fetched from Steam App list update, keeping the existing database.");
                        if (!dbExistsWithData) bDisposed = true;
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    _log.Error(ex, "Failed to update Steam App list, keeping the existing database.");
                    if (!dbExistsWithData) bDisposed = true;
                    return false;
                }
            else
                _log.Information("Applist already updated to latest version.");

            if (!dbExistsWithData)
            {
                bInited = true;
                _initializationTcs.TrySetResult(true);
            }

            var updatedCount = await db.Table<SteamApp>().CountAsync().ConfigureAwait(false);
            _log.Information("Initialized Steam App list, App Count: {count}", updatedCount);
            return true;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Failed to initialize Steam App list.");
            bDisposed = true;
            return false;
        }
    }

    /// <summary>
    ///     Fetches one page of the app list, retrying with a backoff that honours "Retry-After".
    /// </summary>
    private static async Task<StoreSteamAppsV1?> FetchBatchAsync(string url, int maxRetries,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= maxRetries; attempt++)
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(60));

                using var response = await HttpClientProvider.Client
                    .SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    _log.Error("Steam rejected the Web API key / access token ({code}). " +
                               "Check the key in the settings; DLC names will be resolved from the store instead.",
                        (int)response.StatusCode);
                    return null;
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                {
                    var delay = GetRetryDelay(response, attempt);
                    _log.Warning("Steam app list request failed with {code}, retrying in {seconds:F0}s...",
                        (int)response.StatusCode, delay.TotalSeconds);
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                response.EnsureSuccessStatusCode();
                var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                return DeserializeSteamApps(body);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Failed to fetch Steam App batch (attempt {attempt}/{maxRetries}).", attempt,
                    maxRetries);
                if (attempt < maxRetries)
                    await Task.Delay(TimeSpan.FromSeconds(1 << (attempt - 1)), cancellationToken).ConfigureAwait(false);
            }

        return null;
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
            return delta > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : delta;
        return TimeSpan.FromSeconds(Math.Min(20, 2 << attempt));
    }

    public static async Task WaitForReady()
    {
        if (bDisposed)
        {
            _log.Error("Not initialized Steam App list.");
            throw new Exception("Not initialized Steam App list.");
        }

        _log.Debug("Waiting for Steam App list initialized...");
        await _initializationTcs.Task.ConfigureAwait(false);
    }

    private static StoreSteamAppsV1? DeserializeSteamApps(string json)
    {
        try
        {
            var opts = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            };
            return JsonSerializer.Deserialize<StoreSteamAppsV1>(json, opts);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Failed to deserialize Steam App list JSON.");
            return null;
        }
    }

    public static async Task<IEnumerable<SteamApp>> GetListOfAppsByName(string name)
    {
        var query = await db!.Table<SteamApp>().ToListAsync().ConfigureAwait(false);
        var SearchOfAppsByName = query.Search(x => x.Name)
            .SetCulture(StringComparison.OrdinalIgnoreCase)
            .ContainingAll(name.Split(' '));
        var listOfAppsByName = SearchOfAppsByName.ToList();
        if (uint.TryParse(name, out var appid))
        {
            var app = await GetAppById(appid).ConfigureAwait(false);
            var appToRemove = listOfAppsByName.Find(d => d.AppId == appid);
            if (appToRemove != null) listOfAppsByName.Remove(appToRemove);
            if (app != null) listOfAppsByName.Insert(0, app);
        }

        return listOfAppsByName;
    }

    public static async Task<IEnumerable<SteamApp>> GetListOfAppsByNameFuzzy(string name)
    {
        var query = await db!.Table<SteamApp>().ToListAsync().ConfigureAwait(false);
        var listOfAppsByName = new List<SteamApp>();
        var results = Process.ExtractTop(new SteamApp { Name = name }, query, x => x.Name?.ToLower(),
            ScorerCache.Get<WeightedRatioScorer>(), FuzzySearchScore);
        foreach (var item in results) listOfAppsByName.Add(item.Value);

        if (uint.TryParse(name, out var appid))
        {
            var app = await GetAppById(appid).ConfigureAwait(false);
            var appToRemove = listOfAppsByName.Find(d => d.AppId == appid);
            if (appToRemove != null) listOfAppsByName.Remove(appToRemove);
            if (app != null) listOfAppsByName.Insert(0, app);
        }

        return listOfAppsByName;
    }

    public static async Task<SteamApp?> GetAppByName(string name)
    {
        _log?.Debug($"Trying to get app name for app: {name}");
        var app = await db!.Table<SteamApp>()
            .FirstOrDefaultAsync(x => x.Name != null && x.Name.Equals(name))
            .ConfigureAwait(false);
        if (app != null) _log?.Debug($"Successfully got app name for app: {app}");
        return app;
    }

    public static async Task<SteamApp> GetAppById(uint appid)
    {
        _log?.Debug($"Trying to get app with ID {appid}");
        if (db != null)
        {
            var app = await db.Table<SteamApp>().FirstOrDefaultAsync(x => x.AppId.Equals(appid)).ConfigureAwait(false);
            if (app != null)
            {
                _log?.Debug($"Successfully got app {app}");
                return app;
            }
        }

        // Not in the local database (new DLC, deleted app, stale database): ask the store.
        var name = await SteamStoreClient.GetNameAsync(appid).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(name))
        {
            _log?.Debug("Resolved app {appid} from the Steam store: {name}", appid, name);
            return new SteamApp { AppId = appid, Name = name };
        }

        return new SteamApp { AppId = appid, Name = null };
    }
}
