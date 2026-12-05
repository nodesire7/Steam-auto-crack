using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using Serilog;

namespace SteamAutoCrack.Core.Utils.Network;

public sealed class DownloadProgress
{
    /// <summary>Bytes written so far.</summary>
    public long BytesReceived { get; init; }

    /// <summary>Expected total size, 0 when unknown.</summary>
    public long TotalBytes { get; init; }

    /// <summary>Current speed in bytes/second.</summary>
    public double BytesPerSecond { get; init; }

    public string Route { get; init; } = "direct";

    public double Percent => TotalBytes > 0 ? BytesReceived * 100.0 / TotalBytes : 0;
}

public sealed class DownloadOptions
{
    public long ExpectedSize { get; init; }
    public string? ExpectedSha256 { get; init; }
    public int MaxRetries { get; init; } = 4;
    public int MinSpeedKBps { get; init; } = 64;
    public int IdleTimeoutSeconds { get; init; } = 25;
    public IProgress<DownloadProgress>? Progress { get; init; }
}

/// <summary>
///     Thrown when a mirror is alive but too slow; the downloader moves on to the next mirror.
/// </summary>
public sealed class SlowMirrorException : Exception
{
    public SlowMirrorException(double bytesPerSecond)
        : base($"Speed too low ({bytesPerSecond / 1024.0:F0} KB/s)")
    {
        BytesPerSecond = bytesPerSecond;
    }

    public double BytesPerSecond { get; }
}

/// <summary>
///     Resumable downloader that walks the mirror list ordered by measured speed, aborts a route
///     when it stalls or becomes too slow, and verifies the result before it is used.
/// </summary>
public static class SafeDownloader
{
    private static readonly ILogger _log = Log.ForContext(typeof(SafeDownloader));

    public static async Task<bool> DownloadAsync(string url, string destination,
        DownloadOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new DownloadOptions();
        var maxRetries = Math.Max(1, options.MaxRetries > 0
            ? options.MaxRetries
            : Config.Config.NetworkConfigs.MaxRetries);
        var minSpeed = options.MinSpeedKBps > 0 ? options.MinSpeedKBps : ProxyPool.MinSpeedKBps;

        var candidates = ProxyPool.Candidates(url);
        if (candidates.Count == 0)
        {
            _log.Error("No download route available for {url}.", url);
            return false;
        }

        var destinationDirectory = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(destinationDirectory)) Directory.CreateDirectory(destinationDirectory);

        var partPath = destination + ".part";
        string? lastError = null;

        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            var candidate = candidates[attempt % candidates.Count];
            var route = DescribeRoute(candidate, url);

            try
            {
                _log.Information("Downloading via {route} (attempt {attempt}/{max})...", route, attempt + 1,
                    maxRetries);
                var speed = await DownloadOnceAsync(candidate, partPath, options, minSpeed, route,
                    cancellationToken).ConfigureAwait(false);

                if (!await VerifyAsync(partPath, options, cancellationToken).ConfigureAwait(false))
                {
                    TryDelete(partPath);
                    lastError = "verification failed";
                    ProxyPool.Report(route, false, 0);
                    continue;
                }

                File.Move(partPath, destination, true);
                ProxyPool.Report(route, true, speed);
                _log.Information("Download finished via {route} ({size}).", route,
                    FormatSize(new FileInfo(destination).Length));
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (SlowMirrorException ex)
            {
                lastError = ex.Message;
                _log.Warning("{route} is too slow ({speed}), switching to the next route...", route,
                    ex.Message);
                ProxyPool.Report(route, false, ex.BytesPerSecond);
            }
            catch (Exception ex)
            {
                lastError = ex.GetBaseException().Message;
                _log.Warning("{route} failed: {error}. Switching to the next route...", route, lastError);
                ProxyPool.Report(route, false, 0);
            }
        }

        _log.Error("Failed to download {url} after {max} attempt(s). Last error: {error}", url, maxRetries,
            lastError ?? "unknown");
        return false;
    }

    private static async Task<double> DownloadOnceAsync(string candidateUrl, string partPath,
        DownloadOptions options, int minSpeedKBps, string route, CancellationToken cancellationToken)
    {
        long existing = 0;
        if (File.Exists(partPath))
        {
            existing = new FileInfo(partPath).Length;
            if (options.ExpectedSize > 0 && existing > options.ExpectedSize)
            {
                TryDelete(partPath);
                existing = 0;
            }
        }

        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idleCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, options.IdleTimeoutSeconds)));

        using var request = new HttpRequestMessage(HttpMethod.Get, candidateUrl);
        if (existing > 0) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(existing, null);

        using var response = await HttpClientProvider.Client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idleCts.Token).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existing > 0)
        {
            // Our partial file is invalid, start over.
            TryDelete(partPath);
            throw new InvalidDataException("Server rejected the resume range, restarting.");
        }

        response.EnsureSuccessStatusCode();

        var isPartial = response.StatusCode == HttpStatusCode.PartialContent;
        if (existing > 0 && !isPartial)
        {
            _log.Debug("{route} does not support resume, restarting from zero.", route);
            existing = 0;
        }

        var total = options.ExpectedSize > 0
            ? options.ExpectedSize
            : (response.Content.Headers.ContentLength ?? 0) + existing;

        var mode = existing > 0 ? FileMode.Append : FileMode.Create;
        await using var fileStream = new FileStream(partPath, mode, FileAccess.Write, FileShare.None, 128 * 1024,
            true);
        await using var stream = await response.Content.ReadAsStreamAsync(idleCts.Token).ConfigureAwait(false);

        var buffer = new byte[128 * 1024];
        long received = existing;
        var totalStopwatch = Stopwatch.StartNew();
        var windowStopwatch = Stopwatch.StartNew();
        var windowBytes = 0L;
        var lastReport = TimeSpan.Zero;

        while (true)
        {
            idleCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, options.IdleTimeoutSeconds)));
            var read = await stream.ReadAsync(buffer, idleCts.Token).ConfigureAwait(false);
            if (read <= 0) break;

            await fileStream.WriteAsync(buffer.AsMemory(0, read), idleCts.Token).ConfigureAwait(false);
            received += read;
            windowBytes += read;

            var elapsed = windowStopwatch.Elapsed;
            if (elapsed.TotalSeconds >= 4)
            {
                var speed = windowBytes / elapsed.TotalSeconds;
                if (received < total || total <= 0)
                {
                    if (speed / 1024.0 < minSpeedKBps)
                        throw new SlowMirrorException(speed);
                }

                windowBytes = 0;
                windowStopwatch.Restart();
            }

            if (options.Progress != null && totalStopwatch.Elapsed - lastReport > TimeSpan.FromMilliseconds(500))
            {
                lastReport = totalStopwatch.Elapsed;
                options.Progress.Report(new DownloadProgress
                {
                    BytesReceived = received,
                    TotalBytes = total,
                    BytesPerSecond = windowStopwatch.Elapsed.TotalSeconds > 0
                        ? windowBytes / windowStopwatch.Elapsed.TotalSeconds
                        : received / Math.Max(0.001, totalStopwatch.Elapsed.TotalSeconds),
                    Route = route
                });
            }
        }

        totalStopwatch.Stop();
        var averageSpeed = received / Math.Max(0.001, totalStopwatch.Elapsed.TotalSeconds);

        if (total > 0 && received < total)
            throw new InvalidDataException($"Incomplete download: {received} of {total} bytes.");

        return averageSpeed;
    }

    private static async Task<bool> VerifyAsync(string path, DownloadOptions options,
        CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length == 0)
        {
            _log.Error("Downloaded file is missing or empty.");
            return false;
        }

        if (options.ExpectedSize > 0 && info.Length != options.ExpectedSize)
        {
            _log.Error("Downloaded file size mismatch: expected {expected}, got {actual}.",
                FormatSize(options.ExpectedSize), FormatSize(info.Length));
            return false;
        }

        if (!string.IsNullOrWhiteSpace(options.ExpectedSha256))
        {
            var actual = await ComputeSha256Async(path, cancellationToken).ConfigureAwait(false);
            if (!actual.Equals(options.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                _log.Error("SHA256 mismatch: expected {expected}, got {actual}.", options.ExpectedSha256, actual);
                return false;
            }

            _log.Debug("SHA256 verified.");
        }

        return true;
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string DescribeRoute(string candidate, string original)
    {
        if (candidate.Equals(original, StringComparison.OrdinalIgnoreCase)) return "direct";
        foreach (var prefix in ProxyPool.Endpoints.Where(e => !e.IsDirect).Select(e => e.Prefix))
            if (candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return prefix.TrimEnd('/');
        return "mirror";
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to delete {path}.", path);
        }
    }

    public static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024 / 1024:F2} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / 1024.0 / 1024:F2} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes} B";
    }
}
