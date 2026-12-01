# Emby Last.fm Scrobbler

给 Emby Server 4.9 用的 Last.fm 插件：播放音乐时上报「正在听」，听完后写入听歌记录；针对中文音乐库做了艺术家/专辑名匹配。

## 版本与能力

| 版本 | 流程 | 说明 |
|---|---|---|
| **v3.0.0（当前）** | 别名表 → 字形决策 → 提交 | 唯一流程，极简模式。Last.fm 读接口需 Pro（2026-12-01 起），不再做听众择优与封面验证。 |
| v2.0.0-cover（tag） | 完整封面择优 | MusicBrainz 别名 + Last.fm 探测 + 候选链验封面，需要 Pro。 |

回退到封面择优版：

```bash
git checkout v2.0.0-cover && dotnet build -c Release
```

## 功能（v3.0）

- **正在听（Now Playing）**：播放开始即推送，Last.fm 上显示“Scrobbling now”。
- **听歌记录（Scrobble）**：只在播放结束且进度达到阈值（默认 90%）时提交；暂停、中途切歌不记录。
- **唯一提交流程**
  1. 取 **专辑艺术家（AlbumArtist）**，取不到才退回曲目艺术家；
  2. 查**手工别名表**（一行 `库内名=提交名`）：命中用提交名，未命中用库内原名；
  3. 按**最终艺术家名**的字形决定三个字段：
     - 含假名（平假名/片假名/半角假名/々）→ 艺术家、专辑、曲名**全部原样**；
     - 含汉字 → 三处**全部转繁体**（s2t）；
     - 其它（纯拉丁等）→ 三处**全部原样**；
  4. 推送 now playing / scrobble。
- **失败补交**：提交失败的记录落盘保存，启动 30 秒后、每次成功后、以及每 10 分钟自动补交。
- **配置页**：Emby 原生 GenericEdit 表单（设置 → 高级 → 「Last.fm 记录」），手机与网页端均正常渲染；只保留凭据、开关、阈值与可编辑的艺术家别名表，并附只读模式提示。

## 安装

1. 编译（本机无 .NET SDK 时可用 Docker）：

```bash
docker run --rm -v "$PWD":/src -w /src/src mcr.microsoft.com/dotnet/sdk:8.0 \
  dotnet build -c Release
```

产物：`src/bin/Release/netstandard2.0/EmbyLastfmScrobbler.dll`

2. 复制到 Emby 插件目录：

```bash
cp src/bin/Release/netstandard2.0/EmbyLastfmScrobbler.dll <emby配置目录>/plugins/
```

3. 重启 Emby。

## 配置

打开 **仪表盘 → 设置 → 高级 →「Last.fm 记录」**，填写：

| 字段 | 说明 |
|---|---|
| API Key / API Secret | Last.fm 应用凭据（https://www.last.fm/api/account/create 免费创建） |
| Session Key | 授权后获得（见下） |
| Last.fm 用户名 | 仅用于显示 |
| 上报「正在听」 | 开关 |
| 提交听歌记录 | 开关 |
| 最短时长（秒） | 低于该时长的播放不记录 |
| 记录阈值（%） | 视为“听完”的进度，默认 90 |
| 待提交超时（分钟） | 待定状态超过该时长仍未完成则丢弃且不补交，默认 10 |
| 艺术家别名表 | 每行 `库内名=提交名`，手工维护；命中后按提交名的字形决定三个字段的简繁 |

### 获取 Session Key

1. 用 API Key + Secret 调用 `auth.getToken` 得到 token；
2. 浏览器打开 `https://www.last.fm/api/auth/?api_key=<API_KEY>&token=<TOKEN>` 并授权；
3. 用 `auth.getSession`（带 token 与签名）取得长期 `session key`，填入配置页。

## 匹配规则摘要

1. 取 `AlbumArtist`，为空退回曲目艺术家；
2. 查别名表：命中用提交名，未命中用库内原名；
3. 按最终艺术家名的字形决定三个字段：含假名 → 原样；含汉字 → 三处转繁体；其它 → 原样；
4. 记录时艺术家、专辑、曲名三处保持同一字形。

## 已知限制

- Last.fm 没有“停止正在听”的接口：暂停后已推送的 Now Playing 状态会保留到过期或被下一条记录覆盖，插件无法主动清除。
- v3.0 起 Last.fm 读接口（artist/album/track 查询）需要 Pro；插件不再调用这些接口，因此无法自动校验条目是否存在或选择有封面的候选。
- 依赖 Emby 原生播放事件（PlaybackStart / PlaybackProgress / PlaybackStopped），不依赖定时轮询。

## 构建环境

- 目标框架：`netstandard2.0`
- 引用：`MediaBrowser.Server.Core` / `MediaBrowser.Common` 4.9.1.90
- Emby 原生 UI：`Emby.Web.dll`、`Emby.Web.GenericEdit.dll`、`Emby.Web.GenericUI.dll`（运行时由 Emby 提供，不随插件分发）
- 简繁转换：内嵌 OpenCC 字表（`resources/s2t.txt`、`resources/t2s.txt`，Apache-2.0）
