# KaMusic-Moe · 猫娘音乐

基于 [KaMusic（Linsxyx/KugouMusic.NET）](https://github.com/Linsxyx/KugouMusic.NET) 的**非官方安卓二改版**音乐播放器。

> 与上游作者无关，仅供学习交流。原项目采用 MIT License，本仓库保留原 [LICENSE](LICENSE) 及版权声明。

## 二改内容

- **喵化文案**：除底部四个标签栏外，界面文案统一加上“喵~”（约 1200 处）；“我喜欢的音乐”改为“本猫喜欢的音乐”。
- **改名**：应用名改为“猫娘音乐”（图标未改）。
- **猫娘主题背景**：主界面及各页面使用猫娘壁纸作背景；播放页封面仍显示当前歌曲封面。
- **歌单弹层加高**：“添加到歌单 / 选择歌单 / 批量管理”底部弹层从自动高度改为 78% / 94% 两档，按钮不再被挡住。
- **新增“一起听”**：播放页工具行（喜欢 / 评论 / 定时 / 均衡器 / 添加到歌单）右侧新增第 6 个按钮，点击弹出房间面板。

## 一起听

- **异地可用**：点“创建房间喵~”得到 6 位房间码，朋友输入房间码即可加入；通过公共 MQTT 服务器（`broker.emqx.io`）中转房间状态。
- **全员都能操作**：房间里每个人都可以切歌、暂停/继续、拖动进度；各自播放自己的音源，进度偏差会自动拉齐。
- **掉线自动重连**：断线后 1.5～20 秒退避重连，重连后自动同步房间当前状态。
- **注意**：需要双方都安装本应用；若某首歌在某一端因版权/音源无法播放，会在下一次切歌或进度变化时自动跟上。

## 下载与安装

- 前往 [Releases](../../releases) 下载 `KaMusic_*.apk`。
- 本包使用自行生成的签名（与官方版不同）：如果手机上是**官方版 KaMusic**，需要先卸载官方版再装（会清除原版数据）；后续本系列的修改版可直接覆盖升级。
- 最低要求 Android 7.0（API 24），本仓库的分支构建目标为 `android-arm64`。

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
