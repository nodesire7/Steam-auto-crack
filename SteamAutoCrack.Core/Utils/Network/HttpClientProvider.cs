using System.Net;
using System.Net.Http;

namespace SteamAutoCrack.Core.Utils.Network;

/// <summary>
///     Shared HTTP client used by every network component of the app.
/// </summary>
public static class HttpClientProvider
{
    public const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) " +
        "Chrome/124.0.0.0 Safari/537.36 SteamAutoCrack";

    private static readonly object Gate = new();
    private static HttpClient? _client;
    private static bool _lastUseSystemProxy;

    public static HttpClient Client
    {
        get
        {
            lock (Gate)
            {
                var useSystemProxy = Config.Config.NetworkConfigs.UseSystemProxy;
                if (_client == null || useSystemProxy != _lastUseSystemProxy)
                {
                    _client?.Dispose();
                    _client = Create(useSystemProxy);
                    _lastUseSystemProxy = useSystemProxy;
                }

                return _client;
            }
        }
    }

    /// <summary>
    ///     Drops the cached client so the next request picks up changed settings.
    /// </summary>
    public static void Reset()
    {
        lock (Gate)
        {
            _client?.Dispose();
            _client = null;
        }
    }

    private static HttpClient Create(bool useSystemProxy)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 8,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            Proxy = useSystemProxy ? HttpClient.DefaultProxy : null,
            UseProxy = useSystemProxy,
            UseCookies = true
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };

        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");
        return client;
    }
}
