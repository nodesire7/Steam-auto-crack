using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using Serilog;
using SteamAutoCrack.Core.Config;

namespace SteamAutoCrack.Core.Utils.Network;

/// <summary>
///     A single route to GitHub: either a direct connection (empty prefix) or a mirror prefix
///     such as "https://ghfast.top/" which is prepended to the original URL.
/// </summary>
public sealed class ProxyEndpoint
{
    public ProxyEndpoint(string prefix)
    {
        Prefix = prefix;
    }

    /// <summary>
    ///     Mirror prefix including the trailing '/', empty string for the direct connection.
    /// </summary>
    public string Prefix { get; }

    public bool IsDirect => Prefix.Length == 0;

    public string Label => IsDirect ? "direct" : Prefix.TrimEnd('/');

    /// <summary>
    ///     Exponentially weighted download speed in bytes/second, 0 when never measured.
    /// </summary>
    public double SpeedBytesPerSec { get; set; }

    public double LatencyMs { get; set; } = -1;

    public int Successes { get; set; }

    public int Failures { get; set; }

    /// <summary>
    ///     Last time this endpoint produced a working response (UTC).
    /// </summary>
    public DateTime LastSuccessUtc { get; set; } = DateTime.MinValue;

    public DateTime LastFailureUtc { get; set; } = DateTime.MinValue;

    public double MeasuredAtUnix { get; set; }

    [JsonIgnore]
    public double SuccessRate
    {
        get
        {
            var total = Successes + Failures;
            return total == 0 ? 0.5 : (double)Successes / total;
        }
    }

    /// <summary>
    ///     Higher is better. Measured speed dominates, reliability and recency refine the order.
    /// </summary>
    [JsonIgnore]
    public double Score
    {
        get
        {
            if (SpeedBytesPerSec <= 0) return 0;
            var score = SpeedBytesPerSec * (0.35 + 0.65 * SuccessRate);
            var ageHours = (DateTime.UtcNow - DateTime.UnixEpoch).TotalHours - MeasuredAtUnix / 3600.0;
            if (ageHours > 24) score *= 0.9;
            return score;
        }
    }

    public override string ToString()
    {
        return $"{Label} ({SpeedBytesPerSec / 1024.0:F0} KB/s, latency {LatencyMs:F0} ms, {Successes} ok / {Failures} fail)";
    }
}

public sealed class ProxyProbeResult
{
    public string Label { get; init; } = "direct";
    public bool Success { get; init; }
    public double BytesPerSec { get; init; }
    public double LatencyMs { get; init; }
    public string? Error { get; init; }

    public double KBps => BytesPerSec / 1024.0;
}

/// <summary>
///     Keeps the list of GitHub mirrors, measures them and hands out candidates ordered by
///     measured speed. Results are cached on disk so a slow probe is not repeated on every run.
/// </summary>
public static class ProxyPool
{
    private const string StatsFile = "proxy_stats.json";
    private const string ProbeUrl = "https://github.com/SteamAutoCracks/Steam-auto-crack/releases/download/3.5.1.0/SteamAutoCrack.zip";
    private const int ProbeBytes = 512 * 1024;
    private const int QuickProbeBytes = 8 * 1024;

    /// <summary>
    ///     Well known public GitHub mirrors. Order is only a hint; every one of them is measured.
    /// </summary>
    private static readonly string[] BuiltinProxies =
    {
        "https://ghfast.top/",
        "https://gh-proxy.com/",
        "https://ghproxy.net/",
        "https://gh.llkk.cc/",
        "https://github.moeyy.xyz/",
        "https://ghfile.geekertao.top/",
        "https://ghproxy.cc/",
        "https://gh.h233.eu.org/",
        "https://ghproxy.cfd/",
        "https://gh.94ish.me/"
    };

    private static readonly ILogger _log = Log.ForContext(typeof(ProxyPool));
    private static readonly object Gate = new();
    private static readonly List<ProxyEndpoint> _endpoints = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static bool _initialized;
    private static DateTime _lastProbeUtc = DateTime.MinValue;
    private static bool _probedThisSession;
    private static ProxyEndpoint? _best;

    public static string StatsPath => Path.Combine(Config.Config.TempPath, "network", StatsFile);

    /// <summary>
    ///     Prefix of the fastest measured route ("direct" means no prefix).
    /// </summary>
    public static string BestLabel => _best?.Label ?? "direct";

    /// <summary>
    ///     Human readable summary of the current route, used in logs and the UI.
    /// </summary>
    public static string BestSummary
    {
        get
        {
            var best = _best;
            if (best == null) return "auto";
            return best.IsDirect
                ? $"direct ({best.SpeedBytesPerSec / 1024.0:F0} KB/s)"
                : $"{best.Label} ({best.SpeedBytesPerSec / 1024.0:F0} KB/s)";
        }
    }

    public static IReadOnlyList<ProxyEndpoint> Endpoints
    {
        get
        {
            EnsureInitialized();
            lock (Gate) return _endpoints.ToArray();
        }
    }

    public static void EnsureInitialized()
    {
        if (_initialized) return;
        lock (Gate)
        {
            if (_initialized) return;
            _initialized = true;
            LoadStats();
        }
    }

    /// <summary>
    ///     Rebuilds the endpoint list after the user changed the proxy mode or the custom prefixes.
    /// </summary>
    public static void ResetConfiguration()
    {
        lock (Gate)
        {
            _initialized = false;
            _probedThisSession = false;
            _best = null;
            _endpoints.Clear();
        }
    }

    /// <summary>
    ///     Shorthand for the configured minimum download speed.
    /// </summary>
    public static int MinSpeedKBps
    {
        get
        {
            var value = Config.Config.NetworkConfigs.MinDownloadSpeedKBps;
            return value <= 0 ? 64 : value;
        }
    }

    /// <summary>
    ///     Resolves a URL into an ordered candidate list. Non GitHub URLs are returned untouched.
    /// </summary>
    public static IReadOnlyList<string> Candidates(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return Array.Empty<string>();
        if (!IsGitHubUrl(url)) return new[] { url };

        EnsureInitialized();

        var mode = Config.Config.NetworkConfigs.GitHubProxyMode;
        if (mode == GitHubProxyMode.Direct) return new[] { url };

        List<ProxyEndpoint> ordered;
        lock (Gate)
        {
            ordered = _endpoints.ToList();
        }

        if (mode == GitHubProxyMode.Custom)
        {
            // Only the user supplied prefixes, in the configured order.
            var custom = ParseCustomProxies();
            if (custom.Count == 0) return new[] { url };
            ordered = custom.Select(p => new ProxyEndpoint(p)).ToList();
            if (ordered.Count == 0) return new[] { url };
        }
        else
        {
            ordered = ordered
                .OrderByDescending(e => e.Score > 0)
                .ThenByDescending(e => e.Score)
                .ToList();
        }

        var result = new List<string>(ordered.Count + 1);
        foreach (var endpoint in ordered)
            result.Add(endpoint.IsDirect ? url : endpoint.Prefix + url);

        // Always keep the direct connection as the last resort unless custom mode is used.
        if (mode == GitHubProxyMode.Auto && result.All(u => u != url)) result.Add(url);

        return result;
    }

    public static List<string> ParseCustomProxies()
    {
        var raw = Config.Config.NetworkConfigs.CustomGitHubProxies;
        if (string.IsNullOrWhiteSpace(raw)) return new List<string>();

        return raw.Split(new[] { ';', '\n', '\r', ',' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .Select(NormalizePrefix)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string NormalizePrefix(string prefix)
    {
        prefix = prefix.Trim();
        if (prefix.Equals("direct", StringComparison.OrdinalIgnoreCase)) return string.Empty;
        if (!prefix.Contains("://")) prefix = "https://" + prefix;
        if (!prefix.EndsWith('/')) prefix += "/";
        return prefix;
    }

    public static bool IsGitHubUrl(string url)
    {
        return url.Contains("github.com", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("githubassets.com", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("api.github.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Measures every known endpoint in parallel and reorders them. Cheap when the cached
    ///     measurement is younger than 12 hours and <paramref name="force" /> is false.
    /// </summary>
    public static async Task WarmupAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        EnsureInitialized();

        if (!force && _probedThisSession) return;
        if (!force && _lastProbeUtc != DateTime.MinValue &&
            DateTime.UtcNow - _lastProbeUtc < TimeSpan.FromHours(12))
        {
            _probedThisSession = true;
            return;
        }

        try
        {
            await ProbeAsync(false, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _log.Debug("Mirror speed test cancelled.");
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Mirror speed test failed, falling back to the default order.");
        }
    }

    /// <summary>
    ///     Runs the speed test and returns one result per endpoint (also non working ones).
    ///     Phase 1 checks reachability of every mirror in parallel with a tiny range request; phase 2
    ///     measures the throughput of the reachable mirrors one after another, because measuring them
    ///     in parallel would split the available bandwidth and rank them wrongly.
    /// </summary>
    public static async Task<IReadOnlyList<ProxyProbeResult>> ProbeAsync(bool thorough = false,
        CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        var perEndpointTimeout = Math.Max(2000, Config.Config.NetworkConfigs.SpeedTestTimeoutMs);
        _log.Information("Testing {count} GitHub mirror(s) to pick the fastest route...", _endpoints.Count);

        // Phase 1: reachability and latency, 64 KB per mirror, all at once.
        var quick = await Task.WhenAll(_endpoints.Select(e =>
            QuickProbeAsync(e, QuickTimeoutFor(e, perEndpointTimeout), cancellationToken))).ConfigureAwait(false);

        var results = quick.Select(q => q.Result).ToDictionary(r => r.Label, r => r);
        var alive = quick.Where(q => q.Alive).OrderBy(q => q.Result.LatencyMs).ToList();
        // The automatic warm up only measures the most promising routes to keep startup fast;
        // the "test speed" button measures every reachable mirror.
        if (!thorough) alive = alive.Take(5).ToList();

        // Phase 2: sequential throughput measurement with an overall budget.
        var budget = Stopwatch.StartNew();
        var totalBudget = TimeSpan.FromSeconds(thorough
            ? Math.Max(90, perEndpointTimeout * 6)
            : Math.Max(30, perEndpointTimeout * 4));
        foreach (var item in alive)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = totalBudget - budget.Elapsed;
            if (remaining < TimeSpan.FromMilliseconds(1200)) break;

            var measured = await MeasureAsync(item.Endpoint,
                (int)Math.Min(Math.Max(15000, perEndpointTimeout), remaining.TotalMilliseconds), cancellationToken).ConfigureAwait(false);
            if (measured.Success) results[measured.Label] = measured;
        }

        var ordered = results.Values.ToList();

        lock (Gate)
        {
            _best = _endpoints
                .Where(e => e.SpeedBytesPerSec > 0)
                .OrderByDescending(e => e.Score)
                .FirstOrDefault();
            _lastProbeUtc = DateTime.UtcNow;
            _probedThisSession = true;
        }

        SaveStats();

        foreach (var result in ordered.OrderByDescending(r => r.BytesPerSec).ThenBy(r => r.LatencyMs))
        {
            if (result.Success && result.BytesPerSec > 0)
                _log.Information("  {label,-32} {speed,8:F0} KB/s  latency {latency,5:F0} ms",
                    result.Label, result.KBps, result.LatencyMs);
            else if (result.Success)
                _log.Information("  {label,-32} reachable, latency {latency,5:F0} ms (not measured)",
                    result.Label, result.LatencyMs);
            else
                _log.Information("  {label,-32} unavailable ({error})", result.Label, result.Error);
        }

        if (_best != null) _log.Information("Fastest route selected: {route}", BestSummary);

        return ordered;
    }

    private sealed record QuickProbe(ProxyEndpoint Endpoint, ProxyProbeResult Result, bool Alive);

    /// <summary>
    ///     A route that just failed several times still gets a short re-check, so it is not written
    ///     off forever, while the first run pays the full timeout for every known dead mirror.
    /// </summary>
    private static int QuickTimeoutFor(ProxyEndpoint endpoint, int perEndpointTimeout)
    {
        var timeout = Math.Max(10000, perEndpointTimeout);
        var recentlyFailed = endpoint.Failures >= 2 &&
                             DateTime.UtcNow - endpoint.LastFailureUtc < TimeSpan.FromHours(24);
        return recentlyFailed ? Math.Min(3500, timeout) : timeout;
    }

    /// <summary>
    ///     Cheap "is this mirror usable" check: 64 KB range request, measures latency and a rough speed.
    /// </summary>
    private static async Task<QuickProbe> QuickProbeAsync(ProxyEndpoint endpoint, int timeoutMs,
        CancellationToken cancellationToken)
    {
        var url = endpoint.IsDirect ? ProbeUrl : endpoint.Prefix + ProbeUrl;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeoutMs);
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, QuickProbeBytes - 1);
            using var response = await HttpClientProvider.Client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.PartialContent)
                return new QuickProbe(endpoint, Fail(endpoint, $"HTTP {(int)response.StatusCode}", stopwatch), false);

            var latency = stopwatch.Elapsed.TotalMilliseconds;
            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);

            var buffer = new byte[32 * 1024];
            long total = 0;
            var readStopwatch = Stopwatch.StartNew();
            while (total < QuickProbeBytes)
            {
                var read = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                if (read <= 0) break;
                total += read;
            }

            readStopwatch.Stop();
            if (total < 2 * 1024) return new QuickProbe(endpoint, Fail(endpoint, "too little data", stopwatch), false);

            // A 8 KB transfer is latency bound and would report nonsense throughput, so only the
            // reachability and the latency are recorded here. The real speed is measured later.
            RecordLatency(endpoint, latency);
            return new QuickProbe(endpoint, new ProxyProbeResult
            {
                Label = endpoint.Label, Success = true, BytesPerSec = 0, LatencyMs = latency
            }, true);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new QuickProbe(endpoint, Fail(endpoint, "timeout", stopwatch), false);
        }
        catch (Exception ex)
        {
            return new QuickProbe(endpoint, Fail(endpoint, ex.GetBaseException().Message, stopwatch), false);
        }
    }

    /// <summary>
    ///     Accurate throughput measurement of a single mirror (up to 512 KB, alone on the wire).
    /// </summary>
    private static async Task<ProxyProbeResult> MeasureAsync(ProxyEndpoint endpoint, int timeoutMs,
        CancellationToken cancellationToken)
    {
        var url = endpoint.IsDirect ? ProbeUrl : endpoint.Prefix + ProbeUrl;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeoutMs);
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, ProbeBytes - 1);
            using var response = await HttpClientProvider.Client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.PartialContent)
                return Fail(endpoint, $"HTTP {(int)response.StatusCode}", stopwatch);

            var latency = stopwatch.Elapsed.TotalMilliseconds;
            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);

            var buffer = new byte[64 * 1024];
            long total = 0;
            var readStopwatch = Stopwatch.StartNew();
            while (total < ProbeBytes)
            {
                var read = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                if (read <= 0) break;
                total += read;
            }

            readStopwatch.Stop();
            if (total < 128 * 1024) return Fail(endpoint, "too little data", stopwatch);

            var speed = total / Math.Max(0.001, readStopwatch.Elapsed.TotalSeconds);
            Record(endpoint, true, speed, latency);
            return new ProxyProbeResult
            {
                Label = endpoint.Label, Success = true, BytesPerSec = speed, LatencyMs = latency
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A mirror that is alive but cannot deliver 512 KB in time is still usable at low speed.
            return Fail(endpoint, "timeout", stopwatch);
        }
        catch (Exception ex)
        {
            return Fail(endpoint, ex.GetBaseException().Message, stopwatch);
        }
    }
    private static ProxyProbeResult Fail(ProxyEndpoint endpoint, string error, Stopwatch stopwatch)
    {
        // A failed probe only lowers the reliability score; the measured speed of a route that
        // worked before is kept, a single timeout does not prove that the mirror became slow.
        lock (Gate)
        {
            endpoint.Failures++;
            endpoint.LastFailureUtc = DateTime.UtcNow;
        }

        return new ProxyProbeResult
        {
            Label = endpoint.Label, Success = false, BytesPerSec = 0, LatencyMs = stopwatch.Elapsed.TotalMilliseconds,
            Error = error
        };
    }

    /// <summary>
    ///     Called after every real download so the ordering improves while the app is used.
    /// </summary>
    public static void Report(string label, bool success, double bytesPerSec, double latencyMs = 0)
    {
        EnsureInitialized();
        ProxyEndpoint? endpoint;
        lock (Gate)
        {
            endpoint = _endpoints.FirstOrDefault(e => e.Label.Equals(label, StringComparison.OrdinalIgnoreCase));
        }

        if (endpoint == null) return;
        Record(endpoint, success, bytesPerSec, latencyMs);
        SaveStats();
    }

    /// <summary>
    ///     Records a successful round trip without touching the measured throughput.
    /// </summary>
    private static void RecordLatency(ProxyEndpoint endpoint, double latencyMs)
    {
        lock (Gate)
        {
            endpoint.Successes++;
            endpoint.LastSuccessUtc = DateTime.UtcNow;
            if (latencyMs > 0)
                endpoint.LatencyMs = endpoint.LatencyMs < 0
                    ? latencyMs
                    : endpoint.LatencyMs * 0.6 + latencyMs * 0.4;
        }
    }
    private static void Record(ProxyEndpoint endpoint, bool success, double bytesPerSec, double latencyMs)
    {
        lock (Gate)
        {
            if (success)
            {
                endpoint.Successes++;
                endpoint.LastSuccessUtc = DateTime.UtcNow;
                endpoint.SpeedBytesPerSec = endpoint.SpeedBytesPerSec <= 0
                    ? bytesPerSec
                    : endpoint.SpeedBytesPerSec * 0.6 + bytesPerSec * 0.4;
                if (latencyMs > 0)
                    endpoint.LatencyMs = endpoint.LatencyMs < 0
                        ? latencyMs
                        : endpoint.LatencyMs * 0.6 + latencyMs * 0.4;
                endpoint.MeasuredAtUnix = (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;
            }
            else
            {
                endpoint.Failures++;
                endpoint.LastFailureUtc = DateTime.UtcNow;
                endpoint.SpeedBytesPerSec *= 0.5;
            }

            var best = _endpoints.Where(e => e.SpeedBytesPerSec > 0)
                .OrderByDescending(e => e.Score).FirstOrDefault();
            if (best != null) _best = best;
        }
    }

    private static void LoadStats()
    {
        _endpoints.Clear();

        var mode = Config.Config.NetworkConfigs.GitHubProxyMode;
        var prefixes = new List<string> { string.Empty };
        if (mode == GitHubProxyMode.Custom)
        {
            prefixes.AddRange(ParseCustomProxies());
        }
        else
        {
            prefixes.AddRange(BuiltinProxies.Select(NormalizePrefix));
            // Custom entries are still useful in auto mode when the built-in list does not work.
            foreach (var custom in ParseCustomProxies())
                if (!prefixes.Contains(custom, StringComparer.OrdinalIgnoreCase))
                    prefixes.Add(custom);
        }

        foreach (var prefix in prefixes.Distinct(StringComparer.OrdinalIgnoreCase))
            _endpoints.Add(new ProxyEndpoint(prefix));

        try
        {
            if (!File.Exists(StatsPath)) return;
            var stored = JsonSerializer.Deserialize<StoredStats>(File.ReadAllText(StatsPath));
            if (stored == null) return;

            _lastProbeUtc = DateTime.UnixEpoch.AddSeconds(stored.ProbedAtUnix);
            foreach (var item in stored.Endpoints)
            {
                var endpoint = _endpoints.FirstOrDefault(e =>
                    e.Label.Equals(item.Label, StringComparison.OrdinalIgnoreCase));
                if (endpoint == null) continue;
                endpoint.SpeedBytesPerSec = item.SpeedBytesPerSec;
                endpoint.LatencyMs = item.LatencyMs;
                endpoint.Successes = item.Successes;
                endpoint.Failures = item.Failures;
                endpoint.MeasuredAtUnix = item.MeasuredAtUnix;
            }

            _best = _endpoints.Where(e => e.SpeedBytesPerSec > 0)
                .OrderByDescending(e => e.Score).FirstOrDefault();
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Failed to read cached mirror statistics.");
        }
    }

    private static void SaveStats()
    {
        try
        {
            var directory = Path.GetDirectoryName(StatsPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var stored = new StoredStats
            {
                ProbedAtUnix = (_lastProbeUtc == DateTime.MinValue ? DateTime.UtcNow : _lastProbeUtc)
                    .Subtract(DateTime.UnixEpoch).TotalSeconds,
                Endpoints = _endpoints.Select(e => new StoredEndpoint
                {
                    Label = e.Label,
                    SpeedBytesPerSec = e.SpeedBytesPerSec,
                    LatencyMs = e.LatencyMs,
                    Successes = e.Successes,
                    Failures = e.Failures,
                    MeasuredAtUnix = e.MeasuredAtUnix
                }).ToList()
            };

            File.WriteAllText(StatsPath, JsonSerializer.Serialize(stored, JsonOptions));
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Failed to cache mirror statistics.");
        }
    }

    private sealed class StoredStats
    {
        public double ProbedAtUnix { get; set; }
        public List<StoredEndpoint> Endpoints { get; set; } = new();
    }

    private sealed class StoredEndpoint
    {
        public string Label { get; set; } = string.Empty;
        public double SpeedBytesPerSec { get; set; }
        public double LatencyMs { get; set; }
        public int Successes { get; set; }
        public int Failures { get; set; }
        public double MeasuredAtUnix { get; set; }
    }
}
