# Emby Last.fm Scrobbler

给 Emby Server 4.9 用的 Last.fm 插件：播放音乐时上报「正在听」，听完后写入听歌记录；针对中文音乐库做了艺术家/专辑名匹配。

## 功能

- **正在听（Now Playing）**：播放开始即推送，Last.fm 上显示“Scrobbling now”。
- **听歌记录（Scrobble）**：只在播放结束且进度达到阈值（默认 90%）时提交；暂停、中途切歌不记录。
- **艺术家名解析**
  - 优先使用 **专辑艺术家（AlbumArtist）**，取不到才退回曲目艺术家；
  - 中文歌手**默认转繁体**（林俊杰 → 林俊傑、陈婧霏 → 陳婧霏），因为 Last.fm 上繁体条目通常更完整；
  - 跨语言别名优先（优里 → Yuuri、藤井风 → Fujii Kaze、아이유 → IU、우기 → YUQI）；
  - 繁体条目不存在时自动退回简体，避免创建空条目；
  - 不做解析结果缓存：命中别名表直接用，没命中就完整解析一次并写入别名表。
- **专辑名解析**：跟随歌手字形，并在简/繁两个条目中**优先选择有封面的那个**（都有封面再比播放量）。
- **别名表自动学习**：只有 **MusicBrainz 成功**的解析结果才写入永久别名表；MB 三次重试仍失败时，退回旧链路/候选探测得到的结论只写入配置页可见、7 小时失效的**临时别名表**，到期或被手删后下一次播放重新请求 MB。
- **配置页**：Emby 原生 GenericEdit 表单（设置 → 高级 → 「Last.fm 记录」），手机与网页端均正常渲染。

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
| 强制字形表 | 每行 `艺术家=简体` 或 `艺术家=繁体` |
| 艺术家别名表 | 每行 `库内名=Last.fm名`（永久结论，仅 MB 成功时自动写入） |
| 临时别名表 | 每行 `库内名=提交名 \| yyyy-MM-dd HH:mm`；MB 不可用时自动写入，7 小时失效，可整行删除 |

### 获取 Session Key

1. 用 API Key + Secret 调用 `auth.getToken` 得到 token；
2. 浏览器打开 `https://www.last.fm/api/auth/?api_key=<API_KEY>&token=<TOKEN>` 并授权；
3. 用 `auth.getSession`（带 token 与签名）取得长期 `session key`，填入配置页。

## 匹配规则摘要

1. 取 `AlbumArtist`，为空退回曲目艺术家；
2. 命中别名表 → 直接使用；
3. 含汉字 → 转繁体后用 `artist.getInfo` 校验，不存在则退回简体；
4. 曲名跟随歌手字形；专辑名在简繁候选中优先选有封面者；
5. 记录时艺术家、专辑、曲名三处保持一致。

## 已知限制

- Last.fm 没有“停止正在听”的接口：暂停后已推送的 Now Playing 状态会保留到过期或被下一条记录覆盖，插件无法主动清除。
- 专辑封面取决于 Last.fm 上该条目的图片：部分条目本身没有上传封面（简繁两条都无图时无法显示）。
- 依赖 Emby 会话状态（每 10 秒轮询一次），不依赖客户端事件，因此任何客户端都能工作。

## 构建环境

- 目标框架：`netstandard2.0`
- 引用：`MediaBrowser.Server.Core` / `MediaBrowser.Common` 4.9.1.90
- Emby 原生 UI：`Emby.Web.dll`、`Emby.Web.GenericEdit.dll`、`Emby.Web.GenericUI.dll`（运行时由 Emby 提供，不随插件分发）
- 简繁转换：内嵌 OpenCC 字表（`resources/s2t.txt`、`resources/t2s.txt`，Apache-2.0）
