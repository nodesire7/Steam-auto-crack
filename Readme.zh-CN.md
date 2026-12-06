# Steam游戏自动破解器

<div align=center><center><img width = '150' height ='150' src ="SteamAutoCrack/SteamAutoCrack.ico"/></center></div>

[English](Readme.md)

![GitHub all releases](https://img.shields.io/github/downloads/SteamAutoCracks/Steam-auto-crack/total?color=brightgreen&label=总下载量)
![GitHub release (latest by date)](https://img.shields.io/github/downloads/SteamAutoCracks/Steam-auto-crack/latest/total?color=green&label=最新版本下载量&link=https://github.com/oureveryday/Steam-auto-crack/releases)
![GitHub Repo stars](https://img.shields.io/github/stars/SteamAutoCracks/Steam-auto-crack?color=yellow&label=星星)

使用 SteamStub 和 Steam API 自动破解游戏。  
最新版本3.0使用 .Net 10.0。  
[最新发布](https://github.com/SteamAutoCracks/Steam-auto-crack/releases)  
[维基](https://github.com/SteamAutoCracks/Steam-auto-crack/wiki)  
[官方 Disrord](https://discord.gg/BZQtrBSUnd)  
[官方 Telegram](https://t.me/SteamAutoCrack)

* Github: <https://github.com/SteamAutoCracks/Steam-auto-crack>
* Gitlab: <https://gitlab.com/steamautocracks/Steam-auto-crack>

* 如果你喜欢这个项目，你可以给这个项目一个星星或者捐赠我。（捐赠方式在底部）

## 功能

* 全自动破解仅 Steam DRM 游戏。
* 自动解包 SteamStub 打包的exe并备份。
* 自动应用 Goldberg Steam 模拟器。
* 自动更新 Goldberg Steam 模拟器。
* 自动生成仅破解文件并打包成zip文件。
* 自动恢复破解。

## 本仓库改动（GBT 修改版）

在原版基础上修复了联网、下载与 DLC 相关的问题。

### GitHub 代理（按速度自动选择）

* 内置一批公共 GitHub 加速前缀，启动时并发探测、再逐条测速，按实测速度选最快线路，结果缓存 12 小时。
* 下载支持断点续传、低速自动切换、大小与 SHA256 校验；线路失败会换下一条重试，而不是直接报错。
* 设置窗口新增「GitHub 代理」区域，可一键「测速并保存」。
* `config.json` 新增 `NetworkConfigs`：

| 字段 | 说明 | 默认 |
| --- | --- | --- |
| `GitHubProxyMode` | `0` 自动测速 / `1` 直连 / `2` 仅用自定义代理 | `0` |
| `CustomGitHubProxies` | 自定义前缀，多个用 `;` 分隔，如 `https://ghfast.top/;https://gh-proxy.com/` | 空 |
| `MinDownloadSpeedKBps` | 下载速度低于该值就自动换线路 | `64` |
| `SpeedTestTimeoutMs` | 单条线路测速超时（毫秒） | `8000` |
| `MaxRetries` | 单个文件最大尝试次数 | `4` |
| `UseSystemProxy` | 是否使用系统代理（VPN / 加速器） | `true` |

### 不再依赖 api.github.com

* 获取 Goldberg 最新版本改为读取 `github.com/<owner>/<repo>/releases/latest` 的 302 跳转来确定 tag，
  再用 HEAD 请求确认资源存在与大小，**完全不消耗 API 配额**；只有配置了 `GitHubToken` 时才用 API 取 sha256。
* 即使 API 返回 403（同一出口 IP 被限流）也能正常更新——这正是旧版 `EMUUpdater` 报
  `Failed to fetch GitHub release, status code: "Forbidden"` 的原因。
* 更新信息缓存到 `TEMP\network\releases.json`，断网时仍可使用上次结果。

### DLC 信息修复

* 旧版只要 Steam 返回的 DLC 列表里出现一个异常值（空格、空项），`Convert.ToUInt32` 就会抛异常，
  整个 DLC 生成被跳过，`configs.app.ini` 里一条 DLC 都没有；现在逐项 `TryParse`，非法值跳过并继续。
* DLC 名称按顺序解析：本地 Steam 应用列表数据库 → Steam 商店 `appdetails` → 本地缓存（30 天），
  新 DLC 或国区 DLC 不会再变成空名字/错误名字。
* 数据库里查不到的 AppID 会自动去商店补全，并发受限并带重试，遇到 429/5xx 按 `Retry-After` 退避。
* SteamKit 连不上 Steam 时，自动改用商店接口获取 DLC 列表，不再整段放弃。
* 没有 Steam Web API Key 时也会生成 DLC（旧版把 DLC 生成放在"拿到成就 schema"之后，没 key 就没有 DLC）。

### 其他修复

* 单文件发布时把 `SteamAPICheckBypass` 一起打包（`IncludeAllContentForSelfExtract`），
  修复 `Could not find file ...\SteamAPICheckBypass\SteamAPICheckBypass.dll` 导致解包失败的问题。
  运行时如果仍然找不到，会给出明确提示而不是泛化的 `Failed to unpack`。
* 命令行 `--debug` / `--force` / `--path` 参数在 System.CommandLine 2.x 下会抛
  `Names and aliases cannot contain whitespace`，已修复。
* 单文件版此前把 `config.json` / `Goldberg` / `TEMP` 读写到**临时解包目录**，导致设置从不落盘（Steam Web API Key
  保存不了）、Goldberg 被判定缺失；现在按 exe 所在目录解析路径，日志也改为绝对路径。
* 设置窗口缺少 `LangKeys` 资源键时会抛 `XamlParseException` 直接结束进程，已补齐；并加入全局未处理异常兜底
  （弹窗提示 + 写入 error.log，不再直接退出）。
* Steam Web API Key 现在**输入即保存**，关闭窗口时还会再提交一次绑定，强制结束进程也不会丢。
* 「测速并保存」改为测完**所有**可达镜像并逐条列出速度/延迟/失败原因（启动时的自动预热仍只测前 5 条以保证速度）。
* DLC 列表改为以 **Steam appinfo 的 `listofdlc`** 为准（再与商店 `appdetails` 合并去重）：商店页面只列仍在售的 DLC，
  已下架的会缺失（例如《荒野的召唤：垂钓者》商店只返回 12 个、实际 14 个），现在能生成完整列表。
* SteamKit 连接超时/失败不再让整份配置生成被跳过，会继续用商店与 appinfo 生成 DLC 段落。
* Goldberg 版本文件缺失时不再抛异常，显示 `N/A`。
* 更新失败时保留现有 Goldberg 并继续破解，不会因为"更新不了"而中断流程。

### 编译

```powershell
.\build.ps1                  # dist\SteamAutoCrack-framework.zip + dist\SteamAutoCrack-standalone.zip
.\build.ps1 -Mode framework  # 仅小体积版本（需要 .NET 10 Desktop Runtime）
.\build.ps1 -Mode standalone # 自包含版本（体积大，无需安装运行时）
```

也可以用 Visual Studio 2022 直接编译 `SteamAutoCrack.sln`（平台选择 x86）。

## 依赖

* <https://github.com/atom0s/Steamless>
* <https://github.com/Detanup01/gbe_fork>
* <https://github.com/SteamAutoCracks/Steam-API-Check-Bypass>

## 编译

* 使用Visual Studio 2022编译。

## 使用

* 从[Github Releases](https://github.com/SteamAutoCracks/Steam-auto-crack/releases)下载。

## 错误

如果你遇到bug，请在Github上提交 issue。  
cs.rin.ru 论坛: <https://cs.rin.ru/forum/viewtopic.php?f=29&t=110605>

## 捐赠

比特币: bc1qk39k55wxwx8yj4w35qu4vh3x4nhn90kq2mempn  
比特币现金: qzlc8qv59y5lssm9rct2rq5puznqpv9s4qhvhw3k7j  
以太坊: 0xCBEF4582Fd0d049F3eBB7552027848f54C99cb38  
恒星: GCMQOHLH6I6QZKCFXWS6VKTDHABFK5KA3CQIZW5JL6GBQYSDCFF5VL2E