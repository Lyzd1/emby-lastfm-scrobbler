using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.Plugins.Lastfm
{
    /// <summary>
    /// v3.1 唯一流程的纯函数实现：别名表 → Apple Music（回调注入）→ 库内名，
    /// 再按最终歌手名的字形决定专辑/曲名用简体还是繁体。
    ///
    /// 歌手名永远用 Apple 原文（或别名表原文），不参与字形转换；
    /// 专辑、曲名跟随歌手字形：
    ///   - 含假名（平假名/片假名/半角假名/々）→ 原样（"n"）；
    ///   - 含汉字且为繁体 → 转繁体（"t"）；
    ///   - 含汉字且为简体 → 转简体（"s"）；
    ///   - 其它（纯拉丁等）→ 原样（"n"）。
    ///
    /// 全部为纯函数，Apple 解析通过委托注入，便于离线自测。
    /// </summary>
    internal static class ArtistNamePolicy
    {
        internal sealed class ResolvedNames
        {
            public string Artist { get; set; }

            public string Album { get; set; }

            public string Track { get; set; }

            /// <summary>是否需要把 <see cref="LibraryArtist"/> = <see cref="AliasValue"/> 写入永久别名表。</summary>
            public bool PersistAlias { get; set; }

            /// <summary>库内艺术家名（别名表的键）。</summary>
            public string LibraryArtist { get; set; }

            /// <summary>最终艺术家名（别名表的值），Apple 命中时为 Apple 原文。</summary>
            public string AliasValue { get; set; }
        }

        /// <summary>解析别名表文本（忽略空行与 # 注释，按第一个 = 切分）。</summary>
        public static Dictionary<string, string> ParseAliases(string text)
        {
            var table = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(text))
            {
                return table;
            }

            foreach (var rawLine in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                {
                    continue;
                }

                var separator = line.IndexOf('=');
                if (separator <= 0)
                {
                    continue;
                }

                var libraryName = line.Substring(0, separator).Trim();
                var submitName = line.Substring(separator + 1).Trim();
                if (libraryName.Length > 0 && submitName.Length > 0)
                {
                    table[libraryName] = submitName;
                }
            }

            return table;
        }

        /// <summary>同步回退：只走「别名表 → 库内名」，供无网络的场景和自测使用。</summary>
        public static ResolvedNames Resolve(string libraryArtist, string album, string track, string aliasText)
        {
            return Resolve(libraryArtist, album, track, ParseAliases(aliasText));
        }

        public static ResolvedNames Resolve(
            string libraryArtist,
            string album,
            string track,
            IDictionary<string, string> aliases)
        {
            var artist = Clean(libraryArtist);
            var alias = FindAlias(artist, aliases);
            var finalArtist = string.IsNullOrWhiteSpace(alias) ? artist : alias.Trim();
            return ApplyScript(finalArtist, album, track);
        }

        /// <summary>
        /// v3.1 完整流程：
        /// 1) 别名表命中 → 用提交名（原样）；
        /// 2) 未命中 → 调用注入的 Apple 解析器（返回 null 表示网络失败，用库内名且不写表；
        ///    返回库内名表示 Apple 未命中，写占位；返回其它值表示命中，写映射）；
        /// 3) 按最终歌手名的字形转换专辑/曲名。
        /// </summary>
        public static async Task<ResolvedNames> ResolveAsync(
            string libraryArtist,
            string album,
            string track,
            IDictionary<string, string> aliases,
            Func<string, string, CancellationToken, Task<string>> appleResolver,
            CancellationToken cancellationToken)
        {
            var artist = Clean(libraryArtist);
            var alias = FindAlias(artist, aliases);
            if (!string.IsNullOrWhiteSpace(alias))
            {
                return ApplyScript(alias.Trim(), album, track);
            }

            string appleName;
            try
            {
                appleName = appleResolver == null || artist.Length == 0
                    ? null
                    : await appleResolver(artist, album, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // AppleMusicNaming 自己已吞掉异常；这里再兜一层，绝不阻塞播放。
                appleName = null;
            }

            if (appleName == null)
            {
                // 网络失败/超时/限流：用库内原名，本次不写表，下次重试。
                return ApplyScript(artist, album, track);
            }

            var finalArtist = string.IsNullOrWhiteSpace(appleName) ? artist : appleName.Trim();
            var names = ApplyScript(finalArtist, album, track);
            names.PersistAlias = true;
            names.LibraryArtist = artist;
            names.AliasValue = finalArtist;
            return names;
        }

        /// <summary>按最终歌手名生成三个字段的最终值（艺术家本身不改写）。</summary>
        public static ResolvedNames ApplyScript(string artist, string album, string track)
        {
            var script = DecideAlbumScript(artist);
            return new ResolvedNames
            {
                Artist = artist,
                Album = Convert(album, script),
                Track = Convert(track, script)
            };
        }

        /// <summary>
        /// 专辑/曲名该用哪种字形：
        /// "t" 繁体（s2t）、"s" 简体（t2s）、"n" 原样（假名、拉丁或空）。
        /// 歌手名本身永远不改写，只决定专辑/曲名的转换方向。
        /// </summary>
        public static string DecideAlbumScript(string artistName)
        {
            if (string.IsNullOrWhiteSpace(artistName))
            {
                return "n";
            }

            if (ChineseConverter.HasKana(artistName))
            {
                return "n";
            }

            if (!ChineseConverter.HasHan(artistName))
            {
                return "n";
            }

            return ChineseConverter.IsTraditional(artistName) ? "t" : "s";
        }

        /// <summary>查找别名：先精确（忽略大小写），再忽略空白/标点/括号内容后的归一化匹配。</summary>
        public static string FindAlias(string artist, IDictionary<string, string> aliases)
        {
            if (aliases == null || aliases.Count == 0 || string.IsNullOrWhiteSpace(artist))
            {
                return null;
            }

            string direct;
            if (aliases.TryGetValue(artist, out direct))
            {
                return direct;
            }

            var normalized = AppleMusicNaming.Normalize(artist);
            if (normalized.Length == 0)
            {
                return null;
            }

            foreach (var pair in aliases)
            {
                if (!string.IsNullOrEmpty(pair.Value)
                    && string.Equals(AppleMusicNaming.Normalize(pair.Key), normalized, StringComparison.Ordinal))
                {
                    return pair.Value;
                }
            }

            return null;
        }

        private static string Convert(string value, string script)
        {
            if (string.IsNullOrEmpty(value))
            {
                return value;
            }

            if (string.Equals(script, "t", StringComparison.Ordinal))
            {
                return ChineseConverter.ToTraditional(value);
            }

            if (string.Equals(script, "s", StringComparison.Ordinal))
            {
                return ChineseConverter.ToSimplified(value);
            }

            return value;
        }

        private static string Clean(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
        }
    }
}
