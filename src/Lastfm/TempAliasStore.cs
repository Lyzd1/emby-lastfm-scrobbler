using System;
using System.Collections.Generic;
using System.Globalization;
using MediaBrowser.Model.Logging;

namespace Emby.Plugins.Lastfm.Lastfm
{
    /// <summary>
    /// 7 小时临时别名表，直接解析/改写配置项 <see cref="PluginConfiguration.TempAliases"/> 的文本。
    ///
    /// 每行格式：<c>&lt;库内名&gt;=&lt;提交名&gt; | &lt;yyyy-MM-dd HH:mm 过期时间(本地时间)&gt;</c>
    /// 空行与 <c>#</c> 开头的注释行忽略；过期时间解析失败视为已过期。
    ///
    /// 只在 MusicBrainz 请求失败时由 ArtistResolver 写入，绝不写入永久别名表。
    /// 所有异常都被吞掉，不抛到播放链路。
    /// </summary>
    internal sealed class TempAliasStore
    {
        internal const int TtlHours = 7;
        internal const string ExpiryFormat = "yyyy-MM-dd HH:mm";

        private static readonly TimeSpan Ttl = TimeSpan.FromHours(TtlHours);

        private readonly Func<PluginConfiguration> _configuration;
        private readonly Action _saveConfiguration;
        private readonly ILogger _logger;
        private readonly object _lock = new object();

        public TempAliasStore(
            Func<PluginConfiguration> configuration,
            Action saveConfiguration,
            ILogger logger)
        {
            _configuration = configuration;
            _saveConfiguration = saveConfiguration;
            _logger = logger;
        }

        /// <summary>命中且未过期时返回别名。命中不发起任何网络请求。</summary>
        public bool TryGet(string key, out string name)
        {
            return TryGet(key, DateTime.Now, out name);
        }

        internal bool TryGet(string key, DateTime now, out string name)
        {
            name = null;
            if (string.IsNullOrWhiteSpace(key))
            {
                return false;
            }

            try
            {
                lock (_lock)
                {
                    return TryGetInText(ReadText(), key.Trim(), now, out name);
                }
            }
            catch (Exception ex)
            {
                _logger?.ErrorException("[LastFM] Could not read temp aliases.", ex);
                name = null;
                return false;
            }
        }

        /// <summary>写入配置文本并立即保存，TTL 7 小时；写前先清理过期行。</summary>
        public void Set(string key, string name)
        {
            Set(key, name, DateTime.Now);
        }

        internal void Set(string key, string name, DateTime now)
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(name))
            {
                return;
            }

            try
            {
                lock (_lock)
                {
                    var pruned = PruneExpiredText(ReadText(), now);
                    var updated = Upsert(pruned, key.Trim(), name.Trim(), now.Add(Ttl));
                    WriteText(updated);
                }
            }
            catch (Exception ex)
            {
                _logger?.ErrorException("[LastFM] Could not save temp alias '" + key + "'.", ex);
            }
        }

        /// <summary>删除某个 key 的临时行（MB 恢复、写入永久别名后调用）。</summary>
        public void Remove(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return;
            }

            try
            {
                lock (_lock)
                {
                    var text = ReadText();
                    var updated = RemoveLine(text, key.Trim());
                    if (!string.Equals(text, updated, StringComparison.Ordinal))
                    {
                        WriteText(updated);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.ErrorException("[LastFM] Could not remove temp alias '" + key + "'.", ex);
            }
        }

        /// <summary>删除所有已过期/无法解析的行；有其他改动时保存。</summary>
        public void PruneExpired()
        {
            PruneExpired(DateTime.Now);
        }

        internal void PruneExpired(DateTime now)
        {
            try
            {
                lock (_lock)
                {
                    var text = ReadText();
                    var updated = PruneExpiredText(text, now);
                    if (!string.Equals(text, updated, StringComparison.Ordinal))
                    {
                        WriteText(updated);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.ErrorException("[LastFM] Could not prune temp aliases.", ex);
            }
        }

        /// <summary>
        /// 在文本中查找未过期的 key（不区分大小写）。纯函数，便于自测。
        /// </summary>
        internal static bool TryGetInText(string text, string key, DateTime now, out string name)
        {
            name = null;
            if (string.IsNullOrWhiteSpace(key))
            {
                return false;
            }

            var wanted = key.Trim();
            foreach (var rawLine in SplitLines(text))
            {
                string lineKey;
                string lineName;
                DateTime expires;
                if (!TryParseLine(rawLine, out lineKey, out lineName, out expires))
                {
                    continue;
                }

                if (!string.Equals(lineKey, wanted, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (expires > now)
                {
                    name = lineName;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 写入/替换一行（同 key 不区分大小写），返回新文本。纯函数。
        /// </summary>
        internal static string Upsert(string text, string key, string name, DateTime expires)
        {
            var formatted = FormatLine(key, name, expires);
            var result = new List<string>();
            var replaced = false;

            foreach (var rawLine in SplitLines(text))
            {
                string lineKey;
                string lineName;
                DateTime lineExpires;
                if (TryParseLine(rawLine, out lineKey, out lineName, out lineExpires) &&
                    string.Equals(lineKey, key, StringComparison.OrdinalIgnoreCase))
                {
                    if (!replaced)
                    {
                        // 保留原行的 key 写法（只更新提交名与过期时间），
                        // 避免自动写入改写用户手写的 key 大小写。
                        result.Add(FormatLine(lineKey, name, expires));
                        replaced = true;
                    }

                    // 同 key 的重复行全部丢弃。
                    continue;
                }

                result.Add(rawLine.Trim());
            }

            if (!replaced)
            {
                result.Add(formatted);
            }

            return string.Join("\n", result);
        }

        /// <summary>删除某个 key 的所有行，返回新文本。纯函数。</summary>
        internal static string RemoveLine(string text, string key)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return NormalizeText(text);
            }

            var result = new List<string>();
            foreach (var rawLine in SplitLines(text))
            {
                string lineKey;
                string lineName;
                DateTime lineExpires;
                if (TryParseLine(rawLine, out lineKey, out lineName, out lineExpires) &&
                    string.Equals(lineKey, key.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                result.Add(rawLine.Trim());
            }

            return string.Join("\n", result);
        }

        /// <summary>
        /// 删除已过期或格式不合法（缺少 key/名字/过期时间）的行，保留注释行。纯函数。
        /// </summary>
        internal static string PruneExpiredText(string text, DateTime now)
        {
            var result = new List<string>();
            foreach (var rawLine in SplitLines(text))
            {
                var line = rawLine.Trim();
                if (IsComment(line))
                {
                    result.Add(line);
                    continue;
                }

                string lineKey;
                string lineName;
                DateTime expires;
                if (TryParseLine(line, out lineKey, out lineName, out expires) && expires > now)
                {
                    result.Add(line);
                }
            }

            return string.Join("\n", result);
        }

        internal static string FormatLine(string key, string name, DateTime expires)
        {
            return key.Trim() + "=" + name.Trim() + " | " +
                   expires.ToString(ExpiryFormat, CultureInfo.InvariantCulture);
        }

        private string ReadText()
        {
            var configuration = _configuration?.Invoke();
            return configuration?.TempAliases ?? string.Empty;
        }

        /// <summary>调用方需持有 _lock。</summary>
        private void WriteText(string text)
        {
            var configuration = _configuration?.Invoke();
            if (configuration == null)
            {
                return;
            }

            var current = configuration.TempAliases ?? string.Empty;
            if (string.Equals(current, text, StringComparison.Ordinal))
            {
                return;
            }

            configuration.TempAliases = text;
            _saveConfiguration?.Invoke();
        }

        private static string NormalizeText(string text)
        {
            var result = new List<string>();
            foreach (var rawLine in SplitLines(text))
            {
                result.Add(rawLine.Trim());
            }

            return string.Join("\n", result);
        }

        private static IEnumerable<string> SplitLines(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return Array.Empty<string>();
            }

            return text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static bool IsComment(string line)
        {
            return line.StartsWith("#", StringComparison.Ordinal);
        }

        /// <summary>
        /// 解析一行：返回 false 表示该行不是别名行（注释 / 空行 / 缺 key 或名字）。
        /// 过期时间缺失或无法解析时返回 true 且 expires = DateTime.MinValue（视为已过期）。
        /// </summary>
        private static bool TryParseLine(string rawLine, out string key, out string name, out DateTime expires)
        {
            key = null;
            name = null;
            expires = DateTime.MinValue;

            var line = rawLine?.Trim();
            if (string.IsNullOrEmpty(line) || IsComment(line))
            {
                return false;
            }

            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                return false;
            }

            key = line.Substring(0, separator).Trim();
            if (key.Length == 0)
            {
                return false;
            }

            var rest = line.Substring(separator + 1);
            var pipe = rest.IndexOf('|');
            var namePart = pipe >= 0 ? rest.Substring(0, pipe) : rest;
            name = namePart.Trim();
            if (name.Length == 0)
            {
                return false;
            }

            if (pipe >= 0)
            {
                DateTime parsed;
                if (DateTime.TryParseExact(
                        rest.Substring(pipe + 1).Trim(),
                        ExpiryFormat,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out parsed))
                {
                    expires = parsed;
                }
            }

            return true;
        }
    }
}
