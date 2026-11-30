using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;

namespace Emby.Plugins.Lastfm
{
    /// <summary>
    /// 简繁转换：使用内嵌的 OpenCC 字表（s2t.txt 简→繁、t2s.txt 繁→简，每行两个字符）。
    /// 只替换汉字，英文/日文假名/韩文/数字保持原样。
    /// </summary>
    internal static class ChineseConverter
    {
        private static readonly Lazy<Dictionary<char, char>> SimplifiedToTraditional =
            new Lazy<Dictionary<char, char>>(() => Load("s2t.txt"));

        private static readonly Lazy<Dictionary<char, char>> TraditionalToSimplified =
            new Lazy<Dictionary<char, char>>(() => Load("t2s.txt"));

        /// <summary>文本是否包含汉字。</summary>
        public static bool HasHan(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            foreach (var ch in text)
            {
                if (ch >= '\u4e00' && ch <= '\u9fff')
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>是否包含繁体字（以 OpenCC 繁→简表为判据）。</summary>
        public static bool IsTraditional(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            var map = TraditionalToSimplified.Value;
            foreach (var ch in text)
            {
                if (map.ContainsKey(ch))
                {
                    return true;
                }
            }

            return false;
        }

        public static string ToTraditional(string text)
        {
            return Convert(text, SimplifiedToTraditional.Value);
        }

        public static string ToSimplified(string text)
        {
            return Convert(text, TraditionalToSimplified.Value);
        }

        private static string Convert(string text, Dictionary<char, char> map)
        {
            if (string.IsNullOrEmpty(text) || map.Count == 0)
            {
                return text;
            }

            StringBuilder builder = null;
            for (var i = 0; i < text.Length; i++)
            {
                char mapped;
                if (map.TryGetValue(text[i], out mapped))
                {
                    if (builder == null)
                    {
                        builder = new StringBuilder(text.Length);
                        builder.Append(text, 0, i);
                    }

                    builder.Append(mapped);
                }
                else if (builder != null)
                {
                    builder.Append(text[i]);
                }
            }

            return builder == null ? text : builder.ToString();
        }

        private static Dictionary<char, char> Load(string resourceName)
        {
            var map = new Dictionary<char, char>();
            try
            {
                var assembly = typeof(ChineseConverter).GetTypeInfo().Assembly;
                using (var stream = assembly.GetManifestResourceStream(resourceName))
                {
                    if (stream == null)
                    {
                        return map;
                    }

                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            line = line.Trim();
                            if (line.Length >= 2)
                            {
                                map[line[0]] = line[1];
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
                // 资源缺失时降级为“不转换”，绝不抛给调用方。
            }

            return map;
        }
    }
}
