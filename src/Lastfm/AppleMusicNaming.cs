using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
#if !APPLE_NAMING_TESTS
using MediaBrowser.Common.Net;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
#endif

namespace Emby.Plugins.Lastfm
{
    /// <summary>
    /// v3.1 Apple Music（iTunes Search API）官方名解析。
    ///
    /// 纯函数部分（Normalize / IsAlbumMatch / IsArtistMatch）不依赖 Emby，可离线自测；
    /// ResolveAsync 负责三级回退，任何异常都被吞掉并返回 null（调用方据此不写别名表）。
    ///
    /// 比较规则：先 t2s 再 Normalize，简繁等价只用于比较，输出永远用 Apple 原文。
    /// </summary>
    internal sealed class AppleMusicNaming
    {
        private const string SearchEndpoint = "https://itunes.apple.com/search";
        private const string LogPrefix = "[LastFM] ";
        private const string UserAgentValue = "EmbyLastfmScrobbler/3.1.0";
        private const int TimeoutMs = 8000;
        private const int MaxAttempts = 2;
        private const int RetryDelayMs = 1000;
        private const int ResultLimit = 5;
        private const string SearchMedia = "music";

#if !APPLE_NAMING_TESTS
        private readonly IHttpClient _httpClient;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly ILogger _logger;

        public AppleMusicNaming(IHttpClient httpClient, IJsonSerializer jsonSerializer, ILogger logger)
        {
            _httpClient = httpClient;
            _jsonSerializer = jsonSerializer;
            _logger = logger;
        }

        /// <summary>
        /// 三级回退解析歌手官方名：
        /// A. entity=album，term="艺术家 专辑"，候选必须同时通过专辑名与歌手名校验；
        /// B. entity=musicArtist，term=艺术家，候选通过歌手名校验（只有唯一候选时信任
        ///    Apple 对精确名查询给出的身份结果，用于 藤井風→Fujii Kaze 这类转写官方名）；
        /// C. 都不中，返回库内名（调用方写占位）。
        /// 网络失败/超时/限流/解析失败返回 null（调用方不写表、本次用库内名继续）。
        /// </summary>
        public async Task<string> ResolveAsync(string artist, string album, CancellationToken cancellationToken)
        {
            var libraryArtist = string.IsNullOrWhiteSpace(artist) ? string.Empty : artist.Trim();
            if (libraryArtist.Length == 0)
            {
                return artist;
            }

            try
            {
                string albumArtist = null;
                if (!string.IsNullOrWhiteSpace(album))
                {
                    var albumResponse = await SearchAsync(libraryArtist + " " + album.Trim(), "album", cancellationToken)
                        .ConfigureAwait(false);
                    if (albumResponse == null)
                    {
                        return null;
                    }

                    albumArtist = FindAlbumArtist(albumResponse, libraryArtist, album);
                    if (albumArtist != null)
                    {
                        _logger?.Debug(LogPrefix + "Apple Music album match: '" + libraryArtist + "' / '" + album +
                                       "' -> artist '" + albumArtist + "'.");
                    }
                }

                var artistResponse = await SearchAsync(libraryArtist, "musicArtist", cancellationToken)
                    .ConfigureAwait(false);
                if (artistResponse == null)
                {
                    return null;
                }

                var resolved = FindArtistName(artistResponse, libraryArtist);
                var chosen = ChooseName(albumArtist, resolved, libraryArtist);
                if (chosen != null && chosen != libraryArtist)
                {
                    _logger?.Debug(LogPrefix + "Apple Music name chosen: '" + libraryArtist + "' -> '" + chosen +
                                   "' (album='" + (albumArtist ?? "-") + "', artist='" + (resolved ?? "-") + "').");
                    return chosen;
                }

                // C：Apple 明确没有匹配项 → 中文默认转繁体，其它原样（写回别名表，下次 0 请求）。
                var fallback = DefaultForUnmatched(libraryArtist);
                _logger?.Debug(LogPrefix + "Apple Music has no match for '" + libraryArtist + "'; default name '" +
                               fallback + "'.");
                return fallback;
            }
            catch (OperationCanceledException)
            {
                _logger?.Debug(LogPrefix + "Apple Music lookup cancelled for '" + libraryArtist + "'.");
                return null;
            }
            catch (Exception ex)
            {
                _logger?.ErrorException(LogPrefix + "Apple Music lookup failed for '" + libraryArtist + "'.", ex);
                return null;
            }
        }

        private async Task<AppleSearchResponse> SearchAsync(string term, string entity, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(term))
            {
                return null;
            }

            var url = BuildSearchUrl(term, entity);
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return null;
                }

                try
                {
                    var options = new HttpRequestOptions
                    {
                        Url = url,
                        TimeoutMs = TimeoutMs,
                        CancellationToken = cancellationToken,
                        UserAgent = UserAgentValue,
                        EnableHttpCompression = true,
                        LogErrors = false,
                        LogRequest = false
                    };

                    using (var response = await _httpClient.GetResponse(options).ConfigureAwait(false))
                    {
                        if (response == null)
                        {
                            _logger?.Info(LogPrefix + "Apple Music returned no response (entity=" + entity + ", attempt " +
                                          attempt + ").");
                        }
                        else if (response.StatusCode != HttpStatusCode.OK)
                        {
                            _logger?.Info(LogPrefix + "Apple Music returned HTTP " + (int)response.StatusCode +
                                          " (entity=" + entity + ", attempt " + attempt + ").");
                        }
                        else
                        {
                            var body = await ReadBodyAsync(response).ConfigureAwait(false);
                            if (!string.IsNullOrWhiteSpace(body))
                            {
                                var parsed = _jsonSerializer.DeserializeFromString<AppleSearchResponse>(body);
                                if (parsed != null)
                                {
                                    return parsed;
                                }
                            }

                            _logger?.Info(LogPrefix + "Apple Music returned an empty/unparseable body (entity=" + entity +
                                          ", attempt " + attempt + ").");
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
                catch (Exception ex)
                {
                    _logger?.Info(LogPrefix + "Apple Music request failed (entity=" + entity + ", attempt " + attempt +
                                  "): " + ex.Message);
                }

                if (attempt < MaxAttempts)
                {
                    try
                    {
                        await Task.Delay(RetryDelayMs, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return null;
                    }
                }
            }

            return null;
        }

        private static string BuildSearchUrl(string term, string entity)
        {
            var builder = new StringBuilder(SearchEndpoint.Length + term.Length * 3 + 64);
            builder.Append(SearchEndpoint);
            builder.Append("?term=").Append(Uri.EscapeDataString(term ?? string.Empty));
            builder.Append("&entity=").Append(Uri.EscapeDataString(entity ?? string.Empty));
            builder.Append("&limit=").Append(ResultLimit);
            builder.Append("&media=").Append(SearchMedia);
            return builder.ToString();
        }

        private static async Task<string> ReadBodyAsync(HttpResponseInfo response)
        {
            if (response?.Content == null)
            {
                return null;
            }

            using (var reader = new StreamReader(response.Content, Encoding.UTF8))
            {
                return await reader.ReadToEndAsync().ConfigureAwait(false);
            }
        }
#endif

        /// <summary>
        /// A 步候选筛选：专辑名与歌手名必须同时匹配，任一不满足即拒绝
        /// （已实测反例：林俊杰 Message in a Bottle 只返回 Taylor Swift）。
        /// </summary>
        internal static string FindAlbumArtist(AppleSearchResponse response, string libraryArtist, string album)
        {
            if (response?.results == null)
            {
                return null;
            }

            var albumItems = new List<AppleSearchItem>();
            foreach (var item in response.results)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.artistName) ||
                    string.IsNullOrWhiteSpace(item.collectionName))
                {
                    continue;
                }

                if (IsAlbumItem(item))
                {
                    albumItems.Add(item);
                }
            }

            // 第 1 遍：专辑名精确相等 + 歌手名精确相等（最高置信）
            foreach (var item in albumItems)
            {
                if (IsAlbumExact(item.collectionName, album) && IsArtistExact(item.artistName, libraryArtist))
                {
                    return item.artistName.Trim();
                }
            }

            // 第 2 遍：专辑名精确相等即可采信 Apple 给的歌手名。
            // 专辑名是强唯一键，可覆盖「优里 壱 -> Yuuri」这类 Apple 只用官方拉丁名的情形；
            // 不含泛化的包含匹配，避免被同专辑名的其他歌手串号。
            AppleSearchItem uniqueExact = null;
            var exactCount = 0;
            foreach (var item in albumItems)
            {
                if (IsAlbumExact(item.collectionName, album))
                {
                    exactCount++;
                    uniqueExact = item;
                }
            }

            if (exactCount == 1 && !IsStrictSubstringOfOther(uniqueExact.artistName, libraryArtist))
            {
                return uniqueExact.artistName.Trim();
            }

            // 第 3 遍：专辑名包含匹配 + 歌手名精确相等（如「Message in a Bottle (伟大的渺小)」）
            foreach (var item in albumItems)
            {
                if (IsAlbumMatch(item.collectionName, album) && IsArtistExact(item.artistName, libraryArtist))
                {
                    return item.artistName.Trim();
                }
            }

            return null;
        }

        /// <summary>
        /// B 步候选筛选：优先返回第一个歌手名匹配的候选；精确名查询只得到唯一歌手时
        /// 信任 Apple 的身份匹配（允许转写官方名，实测 藤井風 -> Fujii Kaze）。
        /// </summary>
        internal static string FindArtistName(AppleSearchResponse response, string libraryArtist)
        {
            if (response?.results == null)
            {
                return null;
            }

            var candidates = new List<AppleSearchItem>();
            foreach (var item in response.results)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.artistName))
                {
                    continue;
                }

                candidates.Add(item);
            }

            // 只接受「归一化后完全相等」的候选。容器匹配会把短名误配到更长的别人身上，
            // 实测事故：「优里」被 森谷優里 命中。跨语言官方名由 A 步（专辑名精确相等）负责。
            foreach (var candidate in candidates)
            {
                if (IsArtistExact(candidate.artistName, libraryArtist))
                {
                    return candidate.artistName.Trim();
                }
            }

            return null;
        }

        private static bool IsAlbumItem(AppleSearchItem item)
        {
            if (string.Equals(item.wrapperType, "collection", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return string.Equals(item.collectionType, "Album", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 比较键：先 t2s（简繁等价只用于比较），再小写、去掉空格/标点、去掉括号及其内容。
        /// </summary>
        public static string Normalize(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            var simplified = ChineseConverter.ToSimplified(value);
            var builder = new StringBuilder(simplified.Length);
            var depth = 0;
            foreach (var ch in simplified.ToLowerInvariant())
            {
                if (IsOpenBracket(ch))
                {
                    depth++;
                    continue;
                }

                if (IsCloseBracket(ch))
                {
                    if (depth > 0)
                    {
                        depth--;
                    }

                    continue;
                }

                if (depth == 0 && char.IsLetterOrDigit(ch))
                {
                    builder.Append(ch);
                }
            }

            return builder.ToString();
        }

        /// <summary>专辑名匹配：相等或互相包含（任一为另一的子串）。</summary>
        public static bool IsAlbumMatch(string appleAlbum, string libraryAlbum)
        {
            return IsMatch(appleAlbum, libraryAlbum);
        }

        /// <summary>歌手名匹配：相等或互相包含。仅用于"宽松提示"，不得单独用于采信。</summary>
        public static bool IsArtistMatch(string appleArtist, string libraryArtist)
        {
            return IsMatch(appleArtist, libraryArtist);
        }

        /// <summary>歌手名严格匹配：归一化后完全相等（简繁等价只用于比较）。</summary>
        public static bool IsArtistExact(string appleArtist, string libraryArtist)
        {
            return IsExact(appleArtist, libraryArtist);
        }

        /// <summary>专辑名严格匹配：归一化后完全相等。</summary>
        public static bool IsAlbumExact(string appleAlbum, string libraryAlbum)
        {
            return IsExact(appleAlbum, libraryAlbum);
        }

        /// <summary>
        /// 最终名选择（纯函数）：
        /// 1) 歌手条目给出「只差简繁」的写法（林俊杰 -> 林俊傑）时优先，这是 Apple 的规范展示名；
        /// 2) 否则用专辑条目换来的官方名（优里/壱 -> Yuuri、藤井風 -> Fujii Kaze）；
        /// 3) 否则用歌手条目的同名结果（许嵩 -> 许嵩）；
        /// 4) 都没有 -> null（调用方回退库内名）。
        /// 明确不用：歌手条目里与库内名字符完全相同的结果去覆盖专辑条目的跨语言官方名
        /// （Apple 存在「优里」「森谷優里」这类重复/无关条目）。
        /// </summary>
        /// <remarks>C 级兜底（见 DefaultForUnmatched）：都查不到时中文转繁体、假名与拉丁原样。</remarks>
        internal static string DefaultForUnmatched(string libraryArtist)
        {
            var value = (libraryArtist ?? string.Empty).Trim();
            if (value.Length == 0)
            {
                return value;
            }

            if (ChineseConverter.HasKana(value) || !ChineseConverter.HasHan(value))
            {
                return value;
            }

            var traditional = ChineseConverter.ToTraditional(value);
            return string.IsNullOrWhiteSpace(traditional) ? value : traditional;
        }

        internal static string ChooseName(string albumArtist, string exactArtist, string libraryArtist)
        {
            var library = (libraryArtist ?? string.Empty).Trim();
            var album = (albumArtist ?? string.Empty).Trim();
            var artist = (exactArtist ?? string.Empty).Trim();

            var artistDiffersOnlyByScript = artist.Length > 0
                && !string.Equals(artist, library, StringComparison.Ordinal)
                && IsExact(artist, library);

            if (artistDiffersOnlyByScript)
            {
                return artist;
            }

            if (album.Length > 0 && !IsStrictSubstringOfOther(album, library))
            {
                return album;
            }

            if (artist.Length > 0)
            {
                return artist;
            }

            return null;
        }

        /// <summary>
        /// 汉字段的"包含但不等"意味着另一个人（森谷優里 ⊃ 优里），不能采信；
        /// 跨语言情形（优里 -> Yuuri）不构成包含关系，不受此限制。
        /// </summary>
        private static bool IsStrictSubstringOfOther(string appleArtist, string libraryArtist)
        {
            var apple = Normalize(appleArtist);
            var library = Normalize(libraryArtist);
            if (apple.Length <= library.Length || library.Length == 0)
            {
                return false;
            }

            return apple.IndexOf(library, StringComparison.Ordinal) >= 0;
        }

        private static bool IsExact(string appleValue, string libraryValue)
        {
            var apple = Normalize(appleValue);
            var library = Normalize(libraryValue);
            return apple.Length > 0 && string.Equals(apple, library, StringComparison.Ordinal);
        }

        private static bool IsMatch(string appleValue, string libraryValue)
        {
            var apple = Normalize(appleValue);
            var library = Normalize(libraryValue);
            if (apple.Length == 0 || library.Length == 0)
            {
                return false;
            }

            return string.Equals(apple, library, StringComparison.Ordinal)
                || apple.IndexOf(library, StringComparison.Ordinal) >= 0
                || library.IndexOf(apple, StringComparison.Ordinal) >= 0;
        }

        private static bool IsOpenBracket(char ch)
        {
            return ch == '(' || ch == '（' || ch == '[' || ch == '【' || ch == '{' || ch == '｛';
        }

        private static bool IsCloseBracket(char ch)
        {
            return ch == ')' || ch == '）' || ch == ']' || ch == '】' || ch == '}' || ch == '｝';
        }
    }

    /// <summary>iTunes Search API 响应的最小映射（Emby 的 IJsonSerializer 按属性名填充）。</summary>
    internal sealed class AppleSearchResponse
    {
        public int resultCount { get; set; }

        public AppleSearchItem[] results { get; set; }
    }

    internal sealed class AppleSearchItem
    {
        public string wrapperType { get; set; }

        public string collectionType { get; set; }

        public string artistName { get; set; }

        public string collectionName { get; set; }
    }
}
