using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using SteamAutoCrack.Core.Config;
using SteamAutoCrack.Core.Utils.Network;
using SteamAutoCrack.Properties;

namespace SteamAutoCrack.ViewModels;

internal class SettingsViewModel : INotifyPropertyChanged
{
    private bool _ForceUpdate;
    private string _speedTestStatus = string.Empty;
    private string _UpdateBtnString = Resources.UpdateDownload;

    public SettingsViewModel()
    {
        Languages = Enum.GetValues(typeof(Config.Languages)).Cast<Config.Languages>().ToList();
        RefreshProxyModes();
    }

    public bool SaveCrackConfig
    {
        get => Config.SaveCrackConfig;

        set
        {
            if (value != Config.SaveCrackConfig)
            {
                Config.SaveCrackConfig = value;
                NotifyPropertyChanged();
            }
        }
    }

    public bool EnableDebugLog
    {
        get => Config.EnableDebugLog;

        set
        {
            if (value != Config.EnableDebugLog)
            {
                Config.EnableDebugLog = value;
                NotifyPropertyChanged();
            }
        }
    }

    public bool LogToFile
    {
        get => Config.LogToFile;

        set
        {
            if (value != Config.LogToFile)
            {
                Config.LogToFile = value;
                NotifyPropertyChanged();
            }
        }
    }

    public string GoldbergVer => Config.GetGoldbergVersion();

    public string UpdateBtnString
    {
        get => _UpdateBtnString;
        set
        {
            _UpdateBtnString = value;
            NotifyPropertyChanged();
        }
    }

    public bool ForceUpdate
    {
        get => _ForceUpdate;

        set
        {
            if (value != _ForceUpdate)
            {
                _ForceUpdate = value;
                NotifyPropertyChanged();
            }
        }
    }

    public Config.Languages Language
    {
        get => Config.Language;

        set
        {
            if (value != Config.Language)
            {
                Config.Language = value;
                I18NExtension.Culture = new CultureInfo(Config.GetLanguage());
                RefreshProxyModes();
                NotifyPropertyChanged();
            }
        }
    }

    public List<Config.Languages> Languages { get; set; }

    /// <summary>
    ///     Where GitHub requests are routed: auto (fastest measured mirror), direct or custom.
    /// </summary>
    public GitHubProxyMode ProxyMode
    {
        get => Config.NetworkConfigs.GitHubProxyMode;

        set
        {
            if (value == Config.NetworkConfigs.GitHubProxyMode) return;
            Config.NetworkConfigs.GitHubProxyMode = value;
            ProxyPool.ResetConfiguration();
            NotifyPropertyChanged();
            NotifyPropertyChanged(nameof(IsCustomProxy));
        }
    }

    public bool IsCustomProxy => ProxyMode == GitHubProxyMode.Custom;

    /// <summary>
    ///     Semicolon separated mirror prefixes used in custom mode.
    /// </summary>
    public string CustomProxyPrefixes
    {
        get => Config.NetworkConfigs.CustomGitHubProxies;

        set
        {
            if (value == Config.NetworkConfigs.CustomGitHubProxies) return;
            Config.NetworkConfigs.CustomGitHubProxies = value ?? string.Empty;
            ProxyPool.ResetConfiguration();
            NotifyPropertyChanged();
        }
    }

    public bool UseSystemProxy
    {
        get => Config.NetworkConfigs.UseSystemProxy;

        set
        {
            if (value == Config.NetworkConfigs.UseSystemProxy) return;
            Config.NetworkConfigs.UseSystemProxy = value;
            HttpClientProvider.Reset();
            NotifyPropertyChanged();
        }
    }

    public List<ProxyModeOption> ProxyModes => _proxyModes;

    private List<ProxyModeOption> _proxyModes = new();

    private void RefreshProxyModes()
    {
        _proxyModes = new List<ProxyModeOption>
        {
            new(GitHubProxyMode.Auto, Localize("ProxyModeAuto")),
            new(GitHubProxyMode.Direct, Localize("ProxyModeDirect")),
            new(GitHubProxyMode.Custom, Localize("ProxyModeCustom"))
        };

        // Do not go through NotifyPropertyChanged: it would write config.json on every refresh.
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProxyModes)));
    }

    public string SpeedTestStatus
    {
        get => _speedTestStatus;
        private set
        {
            if (value == _speedTestStatus) return;
            _speedTestStatus = value;
            NotifyPropertyChanged();
        }
    }

    /// <summary>
    ///     Measures every mirror once and reports the fastest one.
    /// </summary>
    public async Task TestSpeedAsync()
    {
        SpeedTestStatus = Localize("TestingMirrors");
        try
        {
            var results = await ProxyPool.ProbeAsync().ConfigureAwait(true);
            var best = results.Where(r => r.Success && r.BytesPerSec > 0)
                .OrderByDescending(r => r.BytesPerSec)
                .FirstOrDefault();

            SpeedTestStatus = best == null
                ? Localize("NoMirrorAvailable")
                : $"{Localize("FastestRoute")}: {best.Label} ({best.KBps:F0} KB/s)";

            if (Config.SaveCrackConfig) Config.SaveConfig();
        }
        catch (Exception ex)
        {
            SpeedTestStatus = ex.Message;
        }
    }

    private static string Localize(string key)
    {
        return Resources.ResourceManager.GetString(key, new CultureInfo(Config.GetLanguage())) ?? key;
    }

    #region INPC

    public event PropertyChangedEventHandler? PropertyChanged;

    private void NotifyPropertyChanged([CallerMemberName] string propertyName = "")
    {
        if (Config.SaveCrackConfig) Config.SaveConfig();
        if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs(propertyName));
    }

    public void ReloadValue()
    {
        NotifyPropertyChanged("LogToFile");
        NotifyPropertyChanged("EnableDebugLog");
        NotifyPropertyChanged("SaveCrackConfig");
        NotifyPropertyChanged("GoldbergVer");
        NotifyPropertyChanged("UpdateBtnString");
        NotifyPropertyChanged("ForceUpdate");
        NotifyPropertyChanged(nameof(ProxyMode));
        NotifyPropertyChanged(nameof(IsCustomProxy));
        NotifyPropertyChanged(nameof(CustomProxyPrefixes));
        NotifyPropertyChanged(nameof(UseSystemProxy));
        RefreshProxyModes();
    }

    #endregion
}

/// <summary>
///     One entry of the proxy mode combo box.
/// </summary>
public sealed class ProxyModeOption
{
    public ProxyModeOption(GitHubProxyMode mode, string display)
    {
        Mode = mode;
        Display = display;
    }

    public GitHubProxyMode Mode { get; }

    public string Display { get; }
}
