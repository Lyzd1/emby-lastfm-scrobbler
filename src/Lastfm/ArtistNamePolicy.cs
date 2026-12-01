using System;
using System.Collections.Generic;
using System.Text;

namespace Emby.Plugins.Lastfm
{
    /// <summary>
    /// v3.0 唯一流程的纯函数实现：别名表 → 字形决策 → 三个字段的最终提交值。
    ///
    /// 1) 先查手工别名表（一行 "库内名=提交名"），命中用提交名，未命中用库内原名；
    /// 2) 按「最终艺术家名」的字形决定三个字段：
    ///    - 含假名（平假名/片假名/半角假名/々）→ 艺术家、专辑、曲名全部原样；
    ///    - 含汉字 → 三处全部转繁体（s2t）；
    ///    - 其它（纯拉丁等）→ 三处全部原样。
    ///
    /// 全部为纯函数，不依赖 Emby 类型，便于自测。
    /// </summary>
    internal static class ArtistNamePolicy
    {
        internal sealed class ResolvedNames
        {
            public string Artist { get; set; }

            public string Album { get; set; }

            public string Track { get; set; }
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
                var lastfmName = line.Substring(separator + 1).Trim();
                if (libraryName.Length > 0 && lastfmName.Length > 0)
                {
                    table[libraryName] = lastfmName;
                }
            }

            return table;
        }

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
            var artist = string.IsNullOrWhiteSpace(libraryArtist) ? string.Empty : libraryArtist.Trim();
            var alias = FindAlias(artist, aliases);
            var finalArtist = string.IsNullOrWhiteSpace(alias) ? artist : alias.Trim();

            // 假名优先于汉字：日文名（如 遥か）含汉字也不做中文简繁转换。
            if (ChineseConverter.HasKana(finalArtist))
            {
                return Passthrough(finalArtist, album, track);
            }

            if (ChineseConverter.HasHan(finalArtist))
            {
                return new ResolvedNames
                {
                    Artist = ChineseConverter.ToTraditional(finalArtist),
                    Album = ChineseConverter.ToTraditional(album),
                    Track = ChineseConverter.ToTraditional(track)
                };
            }

            return Passthrough(finalArtist, album, track);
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

            var normalized = Normalize(artist);
            if (normalized.Length == 0)
            {
                return null;
            }

            foreach (var pair in aliases)
            {
                if (!string.IsNullOrEmpty(pair.Value)
                    && string.Equals(Normalize(pair.Key), normalized, StringComparison.Ordinal))
                {
                    return pair.Value;
                }
            }

            return null;
        }

        private static ResolvedNames Passthrough(string artist, string album, string track)
        {
            return new ResolvedNames
            {
                Artist = artist,
                Album = album,
                Track = track
            };
        }

        /// <summary>忽略大小写、空白、标点与括号内容后的比较键（不做简繁转换）。</summary>
        internal static string Normalize(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            var builder = new StringBuilder(value.Length);
            var depth = 0;
            foreach (var ch in value.ToLowerInvariant())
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

        private static bool IsOpenBracket(char ch)
        {
            return ch == '(' || ch == '（' || ch == '[' || ch == '【' || ch == '{' || ch == '｛';
        }

        private static bool IsCloseBracket(char ch)
        {
            return ch == ')' || ch == '）' || ch == ']' || ch == '】' || ch == '}' || ch == '｝';
        }
    }
}
