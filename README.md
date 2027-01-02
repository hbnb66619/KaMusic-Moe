# KaMusic-Moe · 猫娘音乐

基于 [KaMusic（Linsxyx/KugouMusic.NET）](https://github.com/Linsxyx/KugouMusic.NET) 的**非官方二改版**音乐播放器，包含安卓端与 Windows 电脑端。

> 与上游作者无关，仅供学习交流。原项目采用 MIT License，本仓库保留原 [LICENSE](LICENSE) 及版权声明。

## 二改内容

- **喵化文案**：除底部四个标签栏外，界面文案统一加上“喵~”（约 1200 处）；“我喜欢的音乐”改为“本猫喜欢的音乐”。
- **改名**：应用名改为“猫娘音乐”（图标未改）。
- **猫娘主题背景**：主界面及各页面使用猫娘壁纸作背景；播放页封面仍显示当前歌曲封面。
- **歌单弹层加高**：“添加到歌单 / 选择歌单 / 批量管理”底部弹层从自动高度改为 78% / 94% 两档，按钮不再被挡住。
- **播放页三点菜单**：播放页右上角「⋯」菜单在原有歌曲操作下方新增「联机功能喵~」（一起听房间面板）和「电视投屏播放喵~」（局域网电视投屏），没有播放歌曲时也能打开这两项；播放页工具行右侧也保留了原来的一起听按钮。
- **电视投屏播放**：手机和电视连接同一个 Wi-Fi，点「电视投屏播放喵~」会通过 SSDP/DLNA 扫描局域网里的电视/媒体渲染器，列表显示电视名称和 IP 地址；点选电视即可把当前歌曲通过 DLNA 投到电视播放，投屏期间手机本机静音并继续当遥控器（播放 / 暂停 / 切歌 / 拖动进度 / 音量同步到电视）。电视端画面（是否全屏横屏）由电视自带的投屏界面决定，App 无法强制电视横屏。
- **新版本公告**：每次更新到新版本后第一次打开软件会弹出一次「新版本公告」，显示该版本更新了什么内容；如果发布说明里只有问题修复（全部是修复 bug），公告和更新提示会直接显示「修复已知 bug」。
- **自有更新源**：安卓端和 Windows 电脑端的「检查更新」都改为读取本仓库 Releases（`hbnb66619/KaMusic-Moe`），每次打开软件检查一次，不再访问上游更新服务器；GitHub API 被限流时更新检查仍可走免限流的网页通道（`releases.atom` + `releases.<rid>.json`）。
- **多线程分段下载**：更新包默认 8 线程分段下载（安卓端与电脑端一致），可在「设置 → 更新与关于 → 更新下载线程数」用滑块调整（1–16 线程）。
- **后台电池无限制申请**：安卓端冷启动进入主界面时若尚未加入系统电池优化白名单，会弹出公告「为保证你的听歌体验，请把电池限制策略改为无限制」；点「确认」直接拉起系统的忽略电池优化授权弹窗（部分 ROM 不支持该弹窗时退回电池优化列表，再不行提示手动设置），点「取消」本次启动不再提示。
- **电脑端同步**：Windows 桌面端（`KugouAvaloniaPlayer`，Avalonia + Velopack）同步改为自有更新源与多线程下载；「更新日志」改为读取本仓库发布记录，并修复了更新日志解析正则末尾误带 `喵~` 导致分组、下载条目、对比链接全部解析失败的问题。

## 一起听

- **异地可用**：点“创建房间喵~”得到 6 位房间码，朋友输入房间码即可加入；通过公共 MQTT 服务器（`broker.emqx.io`）中转房间状态。
- **全员都能操作（可调整为仅房主）**：默认房间里每个人都可以切歌、暂停/继续、拖动进度；各自播放自己的音源，进度偏差会自动拉齐。
- **房主与房间权限**：创建房间的人是「房主」，成员列表会标出「房主 / 成员」；房间设置里有「仅房主能切歌」和「都能切歌」两个选项（仅房主可切换，默认都能切歌）。仅房主能切歌时，普通成员切歌、暂停或拖动都会被自动拉回房主的状态。房主离开后由剩余成员中 ClientId 最小者接任房主。
- **踢出成员**：房主可在成员列表点对方的「踢出喵~」，在弹窗里再点「确定踢出喵~」；被踢成员会显示「你已被房主移出房间喵~」并回到大厅。
- **掉线自动重连**：断线后 1.5～20 秒退避重连，重连后自动同步房间当前状态。
- **注意**：需要双方都安装本应用；若某首歌在某一端因版权/音源无法播放，会在下一次切歌或进度变化时自动跟上。

## 下载与安装

### 安卓端

- 前往 [Releases](../../releases) 下载 `KaMusic_*.apk`。
- 本包使用自行生成的签名（与官方版不同）：如果手机上是**官方版 KaMusic**，需要先卸载官方版再装（会清除原版数据）；后续本系列的修改版可直接覆盖升级。
- 最低要求 Android 7.0（API 24），本仓库的分支构建目标为 `android-arm64`。

### Windows 电脑端

- 前往 [Releases](../../releases) 下载 `KugouAvaloniaPlayer-win-x64-Setup.exe` 运行安装；装好后每次打开软件会自动检查更新，发现新版本会在后台用多线程下载并提示重启安装。
- `KugouAvaloniaPlayer-win-x64-Portable.zip` 为便携版，解压即可运行，但不支持自动更新。
- 桌面安装包未做代码签名，首次运行若被 SmartScreen 拦截，请点「更多信息 → 仍要运行」。
- 更新检查不调用 `api.github.com`：先读 `releases.atom` 找最新的含桌面包的 `-moe.N` 标签，再取该标签下 `releases.win-x64.json` 清单与 `*.nupkg` 更新包；「更新日志」读的是本仓库 Releases。

## 构建

环境：.NET 10 SDK、JDK 17、Android SDK（Build-Tools 36）。

```bash
dotnet build src/Apps/KaMusic.Android/KaMusic.Android.csproj -c Release -f net10.0-android \
  -p:Platform=AnyCPU -p:RuntimeIdentifiers=android-arm64 \
  -p:AndroidKeyStore=true \
  -p:AndroidSigningKeyStore=<你的签名文件.jks> -p:AndroidSigningKeyAlias=<别名> \
  -p:AndroidSigningKeyPass=<密码> -p:AndroidSigningStorePass=<密码>
```

签名文件和密码不会提交到仓库。

## 上游与致谢

- 上游项目：[Linsxyx/KugouMusic.NET](https://github.com/Linsxyx/KugouMusic.NET)（KaMusic）
- UI 框架：[Avalonia](https://github.com/AvaloniaUI/Avalonia) / Vela.Avalonia
- License: [MIT](LICENSE)
