# Emby Last.fm Scrobbler

给 Emby Server 4.9 用的 Last.fm 插件：播放音乐时上报「正在听」，听完后写入听歌记录；针对中文音乐库做了艺术家/专辑名匹配。

## 版本与能力

| 版本 | 流程 | 说明 |
|---|---|---|
| **v3.1.0（当前）** | 别名表 → Apple Music 官方名（三级回退）→ 字形决策 → 提交 | 歌手名以 Apple Music（iTunes Search API）官方名为准；专辑/曲名跟随歌手字形（繁体→s2t、简体→t2s、拉丁/假名→原样）。 |
| v3.0.0-simple（tag） | 别名表 → 字形决策 → 提交 | 极简离线版，中文统一转繁。 |
| v2.0.0-cover（tag） | 完整封面择优 | MusicBrainz 别名 + Last.fm 探测 + 候选链验封面，需要 Pro。 |

回退到封面择优版：

```bash
git checkout v2.0.0-cover && dotnet build -c Release
```

## 功能（v3.1）

- **正在听（Now Playing）**：播放开始即推送，Last.fm 上显示“Scrobbling now”。
- **听歌记录（Scrobble）**：只在播放结束且进度达到阈值（默认 90%）时提交；暂停、中途切歌不记录。
- **唯一提交流程**
  1. 取 **专辑艺术家（AlbumArtist）**，取不到才退回曲目艺术家；
  2. 查**别名表**（一行 `库内名=提交名`）：命中直接用提交名，不再改写；
  3. 未命中时查询 **Apple Music（iTunes Search API）**，三级回退：
     - A. `entity=album`，`term="艺术家 专辑"`，候选必须**同时**通过专辑名与歌手名校验；
     - B. `entity=musicArtist`，`term=艺术家`，候选通过歌手名校验；
     - C. 都不中 → 用库内原名；
     - A/B 命中或 C 未中都会写回永久别名表（未中写占位），网络失败不写表；
  4. **歌手名用 Apple 原文**；专辑/曲名按最终歌手名的字形转换：
     - 含假名或纯拉丁 → 原样；
     - 含汉字且为繁体 → 转繁体（s2t）；
     - 含汉字且为简体 → 转简体（t2s）；
  5. 推送 now playing / scrobble。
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
| 艺术家别名表 | 每行 `库内名=提交名`；手工维护，未命中时自动查询 Apple Music 并写回（含占位） |

### 获取 Session Key

1. 用 API Key + Secret 调用 `auth.getToken` 得到 token；
2. 浏览器打开 `https://www.last.fm/api/auth/?api_key=<API_KEY>&token=<TOKEN>` 并授权；
3. 用 `auth.getSession`（带 token 与签名）取得长期 `session key`，填入配置页。

## 匹配规则摘要

1. 取 `AlbumArtist`，为空退回曲目艺术家；
2. 查别名表：命中直接用提交名；
3. 未命中查 Apple Music：A（专辑+歌手双校验）→ B（歌手校验）→ C（库内名）；
4. 歌手名用 Apple 原文；专辑/曲名跟随歌手字形：假名/拉丁原样，繁体 s2t，简体 t2s；
5. 命中与未中都写永久别名表（未中写占位），网络失败不写表、本次用库内名继续。

## 已知限制

- Last.fm 没有“停止正在听”的接口：暂停后已推送的 Now Playing 状态会保留到过期或被下一条记录覆盖，插件无法主动清除。
- Last.fm 读接口（artist/album/track 查询）自 2026-12-01 起需要 Pro；v3.1 改由 Apple Music iTunes Search API 解析官方名。
- 依赖 Emby 原生播放事件（PlaybackStart / PlaybackProgress / PlaybackStopped），不依赖定时轮询。

## 构建环境

- 目标框架：`netstandard2.0`
- 引用：`MediaBrowser.Server.Core` / `MediaBrowser.Common` 4.9.1.90
- Emby 原生 UI：`Emby.Web.dll`、`Emby.Web.GenericEdit.dll`、`Emby.Web.GenericUI.dll`（运行时由 Emby 提供，不随插件分发）
- 简繁转换：内嵌 OpenCC 字表（`resources/s2t.txt`、`resources/t2s.txt`，Apache-2.0）
