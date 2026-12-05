using System.ComponentModel;

namespace SteamAutoCrack.Core.Config;

/// <summary>
///     How GitHub related requests (release info, emulator archive, ...) are routed.
/// </summary>
public enum GitHubProxyMode
{
    /// <summary>
    ///     Probe direct connection and every known proxy, then keep using the fastest one.
    /// </summary>
    [Description("Auto (speed based)")]
    Auto,

    /// <summary>
    ///     Always connect to GitHub directly.
    /// </summary>
    [Description("Direct")]
    Direct,

    /// <summary>
    ///     Only use the prefixes listed in <see cref="NetworkConfigs.CustomGitHubProxies" />.
    /// </summary>
    [Description("Custom")]
    Custom
}

/// <summary>
///     Network / mirror related settings. Persisted in config.json under "NetworkConfigs".
/// </summary>
public class NetworkConfigs
{
    /// <summary>
    ///     How GitHub requests are routed.
    /// </summary>
    public GitHubProxyMode GitHubProxyMode { get; set; } = DefaultConfig.GitHubProxyMode;

    /// <summary>
    ///     Semicolon separated proxy prefixes used when <see cref="GitHubProxyMode" /> is Custom.
    ///     A prefix is prepended to the original GitHub URL, e.g. "https://ghfast.top/".
    /// </summary>
    public string CustomGitHubProxies { get; set; } = DefaultConfig.CustomGitHubProxies;

    /// <summary>
    ///     While downloading, switch to the next mirror when the speed stays below this value.
    /// </summary>
    public int MinDownloadSpeedKBps { get; set; } = DefaultConfig.MinDownloadSpeedKBps;

    /// <summary>
    ///     Time budget of the speed test that ranks the mirrors, in milliseconds.
    /// </summary>
    public int SpeedTestTimeoutMs { get; set; } = DefaultConfig.SpeedTestTimeoutMs;

    /// <summary>
    ///     How many times a single download is retried (each retry uses the next mirror).
    /// </summary>
    public int MaxRetries { get; set; } = DefaultConfig.MaxRetries;

    /// <summary>
    ///     Use the Windows system proxy (e.g. a local VPN/accelerator) as well.
    /// </summary>
    public bool UseSystemProxy { get; set; } = DefaultConfig.UseSystemProxy;

    public static class DefaultConfig
    {
        public static readonly GitHubProxyMode GitHubProxyMode = GitHubProxyMode.Auto;
        public static readonly string CustomGitHubProxies = string.Empty;
        public static readonly int MinDownloadSpeedKBps = 64;
        public static readonly int SpeedTestTimeoutMs = 8000;
        public static readonly int MaxRetries = 4;
        public static readonly bool UseSystemProxy = true;
    }

    public void ResettoDefault()
    {
        GitHubProxyMode = DefaultConfig.GitHubProxyMode;
        CustomGitHubProxies = DefaultConfig.CustomGitHubProxies;
        MinDownloadSpeedKBps = DefaultConfig.MinDownloadSpeedKBps;
        SpeedTestTimeoutMs = DefaultConfig.SpeedTestTimeoutMs;
        MaxRetries = DefaultConfig.MaxRetries;
        UseSystemProxy = DefaultConfig.UseSystemProxy;
    }
}
