using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Emby.Plugins.Lastfm.Lastfm
{
    /// <summary>
    /// 字形决定的纯逻辑结果：最终字形、提交用艺术家名、专辑探测用名、命中来源。
    /// </summary>
    public sealed class ArtistScriptChoice
    {
        public ArtistScriptChoice(string script, string artistName, string albumForm, string reason, int candidateIndex)
        {
            Script = script;
            ArtistName = artistName;
            AlbumForm = albumForm;
            Reason = reason;
            CandidateIndex = candidateIndex;
        }

        /// <summary>"t" 繁体 / "s" 简体 / "n" 原样不转换。</summary>
        public string Script { get; }

        public string ArtistName { get; }

        /// <summary>album.getInfo 实际使用的专辑名（已经按候选字形转换）。</summary>
        public string AlbumForm { get; }

        /// <summary>例如 "candidate:繁体" / "default:t"。</summary>
        public string Reason { get; }

        /// <summary>命中的候选下标；-1 表示所有候选无封面后的默认兜底。</summary>
        public int CandidateIndex { get; }
    }

    /// <summary>
    /// 字形决定的纯函数实现（不依赖 Last.fm / Emby），便于离线自测：
    /// 按候选顺序逐个探测专辑封面，命中即锁定该候选的字形；全部无封面默认繁体。
    /// </summary>
    public static class ArtistScriptPlanner
    {
        public const int MaxCandidates = 8;

        /// <summary>
        /// <paramref name="listenersFirst"/> 为 true 表示高置信路径（候选链已由 Resolver
        /// 按 listeners 降序排好，首条就是 getinfo 词条）；Planner 本身不排序，只按传入
        /// 顺序逐个试封面。为 false 表示 MB 路径（候选链已是 ArtistSelector.Order 结果）。
        /// 全部没封面时：高置信路径取「同语种候选中 listeners 最高那条」的繁体写法，
        /// MB 路径保持原有行为（沿用 resolvedName）。
        /// <paramref name="hasAlbumImage"/> 负责判断「(艺术家, 专辑) 组合是否有封面」；
        /// 抛异常等同返回 false（网络失败按“该候选无封面”继续下一个）。
        /// </summary>
        public static async Task<ArtistScriptChoice> PlanAsync(
            string resolvedName,
            string album,
            IReadOnlyList<ArtistProbe> candidates,
            bool listenersFirst,
            Func<string, string, Task<bool>> hasAlbumImage)
        {
            var list = candidates;
            if (list == null || list.Count == 0)
            {
                list = new[] { new ArtistProbe(resolvedName, resolvedName, 0, 0, false) };
            }

            var limit = Math.Min(list.Count, MaxCandidates);
            for (var i = 0; i < limit; i++)
            {
                var candidate = list[i];
                if (candidate == null || string.IsNullOrWhiteSpace(candidate.Name))
                {
                    continue;
                }

                var form = ArtistScriptClassifier.Classify(candidate.Name);
                string script;
                string albumForm;
                if (form == ArtistScriptClass.Latin || form == ArtistScriptClass.Kana)
                {
                    // 拉丁 / 假名候选：专辑与曲名保持原样，不转任何字形。
                    script = "n";
                    albumForm = album;
                }
                else
                {
                    script = ChineseConverter.IsTraditional(candidate.Name) ? "t" : "s";
                    albumForm = ConvertAlbum(album, script);
                }

                if (await HasImageAsync(hasAlbumImage, candidate.Name, albumForm).ConfigureAwait(false))
                {
                    // 候选名本身就是 Last.fm 上的合法名字，不要再套一次单字转换：
                    // 優里 --ToTraditional--> 優裏（单字表里 里=裏），会落到不存在的词条。
                    return new ArtistScriptChoice(
                        script,
                        candidate.Name,
                        albumForm,
                        "candidate:" + ScriptLabel(script),
                        i);
                }
            }

            // 兜底：全部候选都没封面时按繁体提交专辑/曲名。
            // 高置信路径取「同语种候选中 listeners 最高的那条」的繁体写法
            // （候选链已是 listeners 降序，找到第一条同语种即可）；没有同语种候选
            // 时退回 resolved 名的繁体写法。
            // MB 路径保持原有行为：艺术家名沿用 Last.fm 返回的合法名字，不做单字繁转，
            // 避免「優里 → 優裏」这种把名字转坏、落到不存在词条的坑。
            var fallbackArtist = listenersFirst
                ? TraditionalFallback(resolvedName, list)
                : resolvedName;
            return new ArtistScriptChoice(
                "t",
                fallbackArtist,
                ConvertAlbum(album, "t"),
                "default:t",
                -1);
        }

        /// <summary>
        /// 高置信路径的「同语种繁体」兜底：在同语种候选中取 listeners 最高者
        /// （输入已按 listeners 降序）转繁体；都没有则用 resolvedName 的繁体。
        /// 含假名的日文名不套简繁表。
        /// </summary>
        private static string TraditionalFallback(string resolvedName, IReadOnlyList<ArtistProbe> candidates)
        {
            var scriptClass = ArtistScriptClassifier.Classify(resolvedName);
            if (candidates != null)
            {
                for (var i = 0; i < candidates.Count; i++)
                {
                    var candidate = candidates[i];
                    if (candidate == null || string.IsNullOrWhiteSpace(candidate.Name))
                    {
                        continue;
                    }

                    if (ArtistScriptClassifier.Classify(candidate.Name) != scriptClass)
                    {
                        continue;
                    }

                    return ChineseConverter.HasKana(candidate.Name)
                        ? candidate.Name
                        : ChineseConverter.ToTraditional(candidate.Name);
                }
            }

            if (string.IsNullOrEmpty(resolvedName) || ChineseConverter.HasKana(resolvedName))
            {
                return resolvedName;
            }

            return ChineseConverter.ToTraditional(resolvedName);
        }

        /// <summary>专辑名含假名或无汉字时保持原样，只对纯汉字专辑做简繁转换。</summary>
        private static string ConvertAlbum(string album, string script)
        {
            if (string.IsNullOrWhiteSpace(album) || !ChineseConverter.HasHan(album) || ChineseConverter.HasKana(album))
            {
                return album;
            }

            return script == "s" ? ChineseConverter.ToSimplified(album) : ChineseConverter.ToTraditional(album);
        }

        private static async Task<bool> HasImageAsync(
            Func<string, string, Task<bool>> hasAlbumImage,
            string artist,
            string album)
        {
            if (hasAlbumImage == null)
            {
                return false;
            }

            try
            {
                return await hasAlbumImage(artist, album).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 任何 Last.fm 失败都按“该候选无封面”处理，继续下一个。
                return false;
            }
        }

        public static string ScriptLabel(string script)
        {
            if (script == "s")
            {
                return "简体";
            }

            return script == "t" ? "繁体" : "原样(不转换)";
        }

        /// <summary>
        /// 按字形转换文本：无汉字原样；含假名即日文原样；"n" 原样。
        /// </summary>
        public static string ApplyScript(string text, string script)
        {
            if (string.IsNullOrEmpty(text) || !ChineseConverter.HasHan(text))
            {
                return text;
            }

            if (script == "n" || ChineseConverter.HasKana(text))
            {
                return text;
            }

            return script == "s" ? ChineseConverter.ToSimplified(text) : ChineseConverter.ToTraditional(text);
        }
    }
}
