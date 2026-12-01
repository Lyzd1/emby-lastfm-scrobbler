using System;
using System.Collections.Generic;

namespace Emby.Plugins.Lastfm.Lastfm
{
    /// <summary>
    /// 艺术家名的语种归类：汉字 / 假名 / 拉丁 / 其它。
    /// 仅用于「同语种优先」择优，不参与简繁转换。
    /// </summary>
    public enum ArtistScriptClass
    {
        Han,
        Kana,
        Latin,
        Other
    }

    /// <summary>
    /// 单个候选经 Last.fm artist.getinfo(autocorrect=0) 探测后的结果。
    /// </summary>
    public sealed class ArtistProbe
    {
        public ArtistProbe(string requestedName, string name, long listeners, long playcount, bool hasImage)
        {
            RequestedName = requestedName;
            Name = name;
            Listeners = listeners;
            Playcount = playcount;
            HasImage = hasImage;
        }

        /// <summary>探测时使用的候选名。</summary>
        public string RequestedName { get; }

        /// <summary>Last.fm 返回的规范名。</summary>
        public string Name { get; }

        public long Listeners { get; }

        public long Playcount { get; }

        public bool HasImage { get; }
    }

    /// <summary>
    /// 艺术家名的语种归类（纯函数，便于单独自测）。
    /// </summary>
    public static class ArtistScriptClassifier
    {
        public static ArtistScriptClass Classify(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return ArtistScriptClass.Other;
            }

            // 假名优先：日文名同时含汉字和假名时按假名归类。
            if (ChineseConverter.HasKana(name))
            {
                return ArtistScriptClass.Kana;
            }

            if (ChineseConverter.HasHan(name))
            {
                return ArtistScriptClass.Han;
            }

            var hasLetter = false;
            foreach (var ch in name)
            {
                if (!char.IsLetter(ch))
                {
                    continue;
                }

                hasLetter = true;
                if (!IsLatinLetter(ch))
                {
                    return ArtistScriptClass.Other;
                }
            }

            return hasLetter ? ArtistScriptClass.Latin : ArtistScriptClass.Other;
        }

        private static bool IsLatinLetter(char ch)
        {
            return (ch >= 'A' && ch <= 'Z')
                || (ch >= 'a' && ch <= 'z')
                || (ch >= 'À' && ch <= 'ɏ')      // Latin-1 补充 + 扩展
                || (ch >= 'Ａ' && ch <= 'Ｚ')      // 全角大写
                || (ch >= 'ａ' && ch <= 'ｚ');     // 全角小写
        }
    }

    /// <summary>
    /// 择优规则（纯函数）：
    /// 1) 有封面的候选里优先与库内名同语种；
    /// 2) 同语种没有封面则所有有封面里取 listeners 最大；
    /// 3) 都没有封面则取 listeners 最大（并列取 playcount 大）。
    /// </summary>
    public static class ArtistSelector
    {
        /// <summary>
        /// 按三层规则返回完整候选顺序（不会包含探测失败的 null 候选）：
        /// 1) 有图且与库内名同语种；2) 其余有图；3) 其余。
        /// 每层内按 listeners 降序、playcount 降序，仍并列时保留传入顺序。
        /// </summary>
        public static IReadOnlyList<ArtistProbe> Order(string libraryName, IReadOnlyList<ArtistProbe> probes)
        {
            if (probes == null || probes.Count == 0)
            {
                return Array.Empty<ArtistProbe>();
            }

            var libraryClass = ArtistScriptClassifier.Classify(libraryName);
            var entries = new List<OrderEntry>(probes.Count);
            for (var i = 0; i < probes.Count; i++)
            {
                var probe = probes[i];
                if (probe == null)
                {
                    continue;
                }

                var tier = probe.HasImage
                    ? (ArtistScriptClassifier.Classify(probe.Name) == libraryClass ? 0 : 1)
                    : 2;
                entries.Add(new OrderEntry(probe, tier, i));
            }

            entries.Sort(CompareEntries);

            var ordered = new List<ArtistProbe>(entries.Count);
            foreach (var entry in entries)
            {
                ordered.Add(entry.Probe);
            }

            return ordered;
        }

        /// <summary>
        /// 高置信路径的候选排序：纯按 listeners 降序（playcount 兜底，再并列时保留传入顺序），
        /// <b>不区分语种</b>，拉丁/英文候选同样参与。
        /// </summary>
        public static IReadOnlyList<ArtistProbe> OrderByListeners(IReadOnlyList<ArtistProbe> probes)
        {
            if (probes == null || probes.Count == 0)
            {
                return Array.Empty<ArtistProbe>();
            }

            var entries = new List<OrderEntry>(probes.Count);
            for (var i = 0; i < probes.Count; i++)
            {
                var probe = probes[i];
                if (probe != null)
                {
                    entries.Add(new OrderEntry(probe, 0, i));
                }
            }

            // Tier 全部为 0，CompareEntries 退化成 listeners → playcount → 传入顺序。
            entries.Sort(CompareEntries);

            var ordered = new List<ArtistProbe>(entries.Count);
            foreach (var entry in entries)
            {
                ordered.Add(entry.Probe);
            }

            return ordered;
        }

        public static ArtistProbe Select(string libraryName, IReadOnlyList<ArtistProbe> probes, out string reason)
        {
            reason = "none";
            var ordered = Order(libraryName, probes);
            if (ordered.Count == 0)
            {
                return null;
            }

            var best = ordered[0];
            if (!best.HasImage)
            {
                reason = "listeners";
            }
            else if (ArtistScriptClassifier.Classify(best.Name) == ArtistScriptClassifier.Classify(libraryName))
            {
                reason = "same-script, hasImage";
            }
            else
            {
                reason = "hasImage";
            }

            return best;
        }

        private static int CompareEntries(OrderEntry a, OrderEntry b)
        {
            if (a.Tier != b.Tier)
            {
                return a.Tier < b.Tier ? -1 : 1;
            }

            if (a.Probe.Listeners != b.Probe.Listeners)
            {
                return a.Probe.Listeners > b.Probe.Listeners ? -1 : 1;
            }

            if (a.Probe.Playcount != b.Probe.Playcount)
            {
                return a.Probe.Playcount > b.Probe.Playcount ? -1 : 1;
            }

            if (a.Index != b.Index)
            {
                return a.Index < b.Index ? -1 : 1;
            }

            return 0;
        }

        private sealed class OrderEntry
        {
            public OrderEntry(ArtistProbe probe, int tier, int index)
            {
                Probe = probe;
                Tier = tier;
                Index = index;
            }

            public ArtistProbe Probe { get; }

            public int Tier { get; }

            public int Index { get; }
        }
    }
}
