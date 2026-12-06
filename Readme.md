# Steam Game Automatic Cracker

<div align=center><center><img width = '150' height ='150' src ="SteamAutoCrack/SteamAutoCrack.ico"/></center></div>

[中文](Readme.zh-CN.md)

![GitHub all releases](https://img.shields.io/github/downloads/SteamAutoCracks/Steam-auto-crack/total?color=brightgreen&label=Total%20downloads)
![GitHub release (latest by date)](https://img.shields.io/github/downloads/SteamAutoCracks/Steam-auto-crack/latest/total?color=green&label=Latest%20version%20downloads&link=https://github.com/oureveryday/Steam-auto-crack/releases)
![GitHub Repo stars](https://img.shields.io/github/stars/SteamAutoCracks/Steam-auto-crack?color=yellow&label=Stars)

Automatic Crack Games With SteamStub and Steam API.  
Latest Version 3.0 Using .Net 10.0.  
[Latest Release](https://github.com/SteamAutoCracks/Steam-auto-crack/releases)  
[Wiki](https://github.com/SteamAutoCracks/Steam-auto-crack/wiki)  
[Official Discord](https://discord.gg/BZQtrBSUnd)  
[Official Telegram](https://t.me/SteamAutoCrack)

* Github: <https://github.com/SteamAutoCracks/Steam-auto-crack>
* Gitlab: <https://gitlab.com/steamautocracks/Steam-auto-crack>

* If you like this project, you can just give this project a star or donate me. (Donation methods are at the bottom)

## Functions

* Fully automatic crack Steam DRM Only Game.
* Automatic unpack SteamStub packed exe and backup.
* Automatic Apply Goldberg Steam Emulator.
* Automatic Update Goldberg Steam Emulator.
* Automatic Generate Crack Only File and pack with zip File.
* Automatic Restore Crack.

## Changes in this repository

A maintenance fork focused on networking, downloads and DLC metadata:

* **GitHub mirror pool with speed based routing.** Public mirrors are probed in parallel for
  reachability and then measured one by one; the fastest route is cached for 12 hours. Downloads
  resume, fail over to the next mirror when the speed drops below the threshold, and are verified by
  size and SHA256. Configurable through `NetworkConfigs` in `config.json`
  (`GitHubProxyMode`: 0 auto / 1 direct / 2 custom, `CustomGitHubProxies`, `MinDownloadSpeedKBps`,
  `SpeedTestTimeoutMs`, `MaxRetries`, `UseSystemProxy`) or from the settings window.
* **No dependency on api.github.com.** The latest release tag is read from the
  `/releases/latest` redirect and the asset is verified with a HEAD request, so an API rate limit
  (HTTP 403 on shared IPs) no longer breaks the emulator update. Release information is cached on disk.
* **DLC metadata fixes.** Invalid entries in Steam's DLC list no longer abort the whole DLC
  section, DLC names fall back from the app list database to the Steam store (and a 30 day cache),
  and the Steam store is used automatically when SteamKit cannot connect or no Web API key is set.
* **Single file packaging fix.** The `SteamAPICheckBypass` DLLs are bundled into the single file
  (`IncludeAllContentForSelfExtract`), which fixes the `SteamAPICheckBypass.dll` not found error
  during unpacking.
* **Single file path fix.** The single file build resolved `config.json`, `Goldberg` and `TEMP` inside the
  temporary extraction folder, so settings were never persisted and the emulator was reported missing.
  Paths now resolve against the real executable directory.
* **Settings crash fix.** A missing `LangKeys` resource key threw a `XamlParseException` that terminated the
  process when the settings window was opened. The keys were added and a global unhandled exception handler
  now logs and shows a message instead of exiting.
* **API key persistence.** The Steam Web API key is saved as you type and the binding is committed on shutdown.
* **Complete speed test.** "Test mirror speed" now measures and lists every reachable mirror instead of the top 5.
* **Complete DLC list.** DLC ids now come from Steam's appinfo `listofdlc` merged with the store
  `appdetails` list, so delisted packs are no longer missing (e.g. 12 of 14 for app 1408610 before).
* **SteamKit failures degrade gracefully.** A connection timeout no longer skips the whole config;
  DLCs are still generated from appinfo / the store.
* **CLI fix.** `--debug`, `--force` and `--path` crashed with System.CommandLine 2.x; fixed.

### Build

```powershell
.\build.ps1                  # dist\SteamAutoCrack-framework.zip + dist\SteamAutoCrack-standalone.zip
.\build.ps1 -Mode framework  # small build, requires .NET 10 Desktop Runtime
.\build.ps1 -Mode standalone # self contained build, no runtime required
```

## Dependencies

* <https://github.com/atom0s/Steamless>
* <https://github.com/Detanup01/gbe_fork>
* <https://github.com/SteamAutoCracks/Steam-API-Check-Bypass>

## Build

* Build with Visual Studio 2022.

## Usage

* Download from [Github Releases](https://github.com/SteamAutoCracks/Steam-auto-crack/releases).

## Bugs

If You Have Any Bugs, Please Submit a Issue On Github.  
cs.rin.ru thread: <https://cs.rin.ru/forum/viewtopic.php?f=29&t=110605>

## Donate

Bitcoin: bc1qk39k55wxwx8yj4w35qu4vh3x4nhn90kq2mempn  
Bitcoin Cash: qzlc8qv59y5lssm9rct2rq5puznqpv9s4qhvhw3k7j  
Ethereum: 0xCBEF4582Fd0d049F3eBB7552027848f54C99cb38  
Stellar: GCMQOHLH6I6QZKCFXWS6VKTDHABFK5KA3CQIZW5JL6GBQYSDCFF5VL2E  
