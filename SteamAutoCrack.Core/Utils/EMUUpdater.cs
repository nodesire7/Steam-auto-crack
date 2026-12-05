using System.IO;
using Serilog;
using SharpCompress.Archives;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Common;
using SharpCompress.Readers;
using SteamAutoCrack.Core.Utils.Network;

namespace SteamAutoCrack.Core.Utils
{
    /// <summary>
    ///     Downloads the Goldberg emulator archive. All network access goes through the mirror pool:
    ///     the fastest route is measured once and then used for both the release lookup and the
    ///     archive download, with automatic fail over when a route stalls.
    /// </summary>
    public class EMUUpdater
    {
        private const string GoldbergOwner = "Detanup01";
        private const string GoldbergRepo = "gbe_fork";
        private const string GoldbergAssetName = "emu-win-release-vs26.7z";

        public static bool Downloading;
        private readonly ILogger _log;

        /// <summary>
        ///     GitHub API Token for authentication (optional, avoids the anonymous API rate limit).
        /// </summary>
        public string? GitHubToken { get; set; }

        private bool _bInited;
        private string _currentVersion = string.Empty;
        private string _latestVersion = string.Empty;
        private string _downloadUrl = string.Empty;
        private long _expectedSize;
        private string _expectedSha256 = string.Empty;

        public EMUUpdater(string? gitHubToken = null)
        {
            _log = Log.ForContext<EMUUpdater>();
            GitHubToken = gitHubToken ?? Config.Config.GitHubToken;
        }

        public async Task Init()
        {
            _currentVersion = GetCurrentGoldbergVersion();

            // Ranking the mirrors costs a few seconds and is cached for 12 hours.
            await ProxyPool.WarmupAsync().ConfigureAwait(false);

            var release = await GitHubReleaseClient.GetLatestAsync(GoldbergOwner, GoldbergRepo, GitHubToken,
                new[] { GoldbergAssetName }).ConfigureAwait(false);

            if (release == null)
            {
                _log.Warning("Could not get the latest Goldberg release information. " +
                             "The download will be skipped and the existing emulator is kept.");
                _bInited = false;
                return;
            }

            _latestVersion = release.Tag;
            var asset = release.GetAsset(GoldbergAssetName);
            if (asset == null || string.IsNullOrWhiteSpace(asset.Url))
            {
                _log.Error("The release {tag} does not contain the asset {asset}.", release.Tag, GoldbergAssetName);
                _bInited = false;
                return;
            }

            _downloadUrl = asset.Url;
            _expectedSize = asset.Size;
            _expectedSha256 = asset.Sha256 ?? string.Empty;
            _bInited = true;
        }

        /// <summary>
        ///     Current emulator version, as written by the previous update.
        /// </summary>
        public string CurrentVersion => _currentVersion;

        /// <summary>
        ///     Latest emulator version known after <see cref="Init" />.
        /// </summary>
        public string LatestVersion => _latestVersion;

        public async Task<bool> Download(bool force = false)
        {
            if (Downloading)
            {
                _log.Information("Already downloading the Goldberg emulator...");
                return false;
            }

            if (!_bInited)
            {
                // A missing update is not fatal: the bundled/current emulator still works.
                if (Directory.Exists(Config.Config.GoldbergPath) && !force)
                {
                    _log.Warning("Update information unavailable, keeping the current Goldberg emulator ({version}).",
                        string.IsNullOrEmpty(_currentVersion) ? "unknown" : _currentVersion);
                    return true;
                }

                _log.Error("EMUUpdater is not initialized and no emulator is installed, cannot download.");
                return false;
            }

            Downloading = true;
            try
            {
                _log.Information("Goldberg version: current: {Current}; latest: {Latest}",
                    string.IsNullOrEmpty(_currentVersion) ? "None" : _currentVersion, _latestVersion);

                if (!force && _currentVersion.Equals(_latestVersion, StringComparison.OrdinalIgnoreCase))
                {
                    _log.Information("Goldberg emulator is already up to date.");
                    return true;
                }

                if (!Directory.Exists(Config.Config.TempPath))
                    Directory.CreateDirectory(Config.Config.TempPath);

                var tempArchiveFile = Path.Combine(Config.Config.TempPath, "Goldberg.7z");

                _log.Information("Downloading Goldberg {version} ({size})...", _latestVersion,
                    _expectedSize > 0 ? SafeDownloader.FormatSize(_expectedSize) : "unknown size");

                var downloaded = await SafeDownloader.DownloadAsync(_downloadUrl, tempArchiveFile,
                    new DownloadOptions
                    {
                        ExpectedSize = _expectedSize,
                        ExpectedSha256 = _expectedSha256,
                        MaxRetries = Math.Max(2, Config.Config.NetworkConfigs.MaxRetries),
                        MinSpeedKBps = ProxyPool.MinSpeedKBps
                    }).ConfigureAwait(false);

                if (!downloaded)
                {
                    _log.Error("Failed to download the Goldberg emulator. The current version is kept.");
                    return false;
                }

                _log.Information("Extracting the Goldberg emulator...");
                await SafeExtractAndDeploy(tempArchiveFile).ConfigureAwait(false);

                var versionFile = Path.Combine(Config.Config.GoldbergPath, "version");
                await File.WriteAllTextAsync(versionFile, _latestVersion).ConfigureAwait(false);
                var oldCommitFile = Path.Combine(Config.Config.GoldbergPath, "commit_id");
                if (File.Exists(oldCommitFile))
                    try
                    {
                        File.Delete(oldCommitFile);
                    }
                    catch
                    {
                        // ignored
                    }

                _log.Information("Goldberg emulator updated to {Version}.", _latestVersion);
                return true;
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Error while updating the Goldberg emulator.");
                return false;
            }
            finally
            {
                Downloading = false;
            }
        }

        private async Task SafeExtractAndDeploy(string archivePath)
        {
            await Task.Run(() =>
            {
                var stagingDir = Path.Combine(Config.Config.TempPath,
                    "Goldberg_Staging_" + Guid.NewGuid().ToString("N")[..8]);
                try
                {
                    if (Directory.Exists(stagingDir))
                        Directory.Delete(stagingDir, true);
                    Directory.CreateDirectory(stagingDir);

                    using (var archive = SevenZipArchive.OpenArchive(archivePath, ReaderOptions.ForFilePath))
                    {
                        archive.WriteToDirectory(stagingDir, new ExtractionOptions
                        {
                            ExtractFullPath = true,
                            Overwrite = true
                        });
                    }

                    var sourceDir = Directory.Exists(Path.Combine(stagingDir, "release"))
                        ? Path.Combine(stagingDir, "release")
                        : stagingDir;

                    var requiredFiles = new[]
                    {
                        Path.Combine(sourceDir, "regular", "x64", "steam_api64.dll"),
                        Path.Combine(sourceDir, "regular", "x86", "steam_api.dll")
                    };

                    foreach (var file in requiredFiles)
                        if (!File.Exists(file))
                            throw new FileNotFoundException(
                                $"Verification failed: essential emulator file '{Path.GetFileName(file)}' not found in the extracted archive.");

                    if (!Directory.Exists(Config.Config.GoldbergPath))
                        Directory.CreateDirectory(Config.Config.GoldbergPath);

                    CopyDirectory(new DirectoryInfo(sourceDir), new DirectoryInfo(Config.Config.GoldbergPath));
                }
                finally
                {
                    if (Directory.Exists(stagingDir))
                        try
                        {
                            Directory.Delete(stagingDir, true);
                        }
                        catch
                        {
                            // ignored
                        }
                }
            }).ConfigureAwait(false);
        }

        private static void CopyDirectory(DirectoryInfo source, DirectoryInfo target)
        {
            Directory.CreateDirectory(target.FullName);

            foreach (var fi in source.GetFiles()) fi.CopyTo(Path.Combine(target.FullName, fi.Name), true);

            foreach (var diSourceSubDir in source.GetDirectories())
            {
                if (diSourceSubDir.Name.Equals("release", StringComparison.OrdinalIgnoreCase))
                    continue;

                var nextTargetSubDir = target.CreateSubdirectory(diSourceSubDir.Name);
                CopyDirectory(diSourceSubDir, nextTargetSubDir);
            }
        }

        private string GetCurrentGoldbergVersion()
        {
            try
            {
                var path = Path.Combine(Config.Config.GoldbergPath, "version");
                if (!File.Exists(path)) path = Path.Combine(Config.Config.GoldbergPath, "commit_id");
                return File.Exists(path) ? File.ReadLines(path).FirstOrDefault() ?? string.Empty : string.Empty;
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Failed to read the current Goldberg version.");
                return string.Empty;
            }
        }
    }
}
