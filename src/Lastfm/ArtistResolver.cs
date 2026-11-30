using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;

namespace Emby.Plugins.Lastfm.Lastfm
{
    /// <summary>
    /// A resolved Last.fm artist.
    /// </summary>
    internal sealed class ResolvedArtist
    {
        public ResolvedArtist(string name, long listeners)
        {
            Name = name;
            Listeners = listeners;
            HasHan = ChineseConverter.HasHan(name);
            IsTraditional = ChineseConverter.IsTraditional(name);
        }

        public string Name { get; }

        public long Listeners { get; }

        /// <summary>最终名是否包含汉字（决定专辑名/曲名是否跟随转换）。</summary>
        public bool HasHan { get; }

        /// <summary>最终名是否繁体（决定专辑名/曲名转繁还是转简）。</summary>
        public bool IsTraditional { get; }
    }

    /// <summary>
    /// Persistent cache entry. Property names follow the file format required by
    /// the specification: <c>selected_name</c>, <c>listeners</c>, <c>resolved_at</c>.
    /// </summary>
    public sealed class CachedArtistResolution
    {
        public string selected_name { get; set; }

        public long listeners { get; set; }

        public long resolved_at { get; set; }
    }

    /// <summary>
    /// Maps library artist names to canonical Last.fm names.
    ///
    /// Candidate order: raw name, manual alias, tolerant artist.search results.
    /// Every candidate is looked up via artist.getinfo(autocorrect=1) and the
    /// result with the highest listener count wins.
    /// </summary>
    internal sealed class ArtistResolver
    {
        private const int CacheTtlSeconds = 30 * 24 * 60 * 60;
        private const int SearchLimit = 10;
        private const string LogPrefix = "[LastFM] ";
        private const string CacheFileName = "EmbyLastfmArtistCache.json";

        private readonly ILogger _logger;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly LastfmClient _client;
        private readonly Func<PluginConfiguration> _configuration;
        private readonly Action<string, string> _onAliasLearned;

        private readonly ConcurrentDictionary<string, CachedArtistResolution> _cache =
            new ConcurrentDictionary<string, CachedArtistResolution>(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates =
            new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);

        private readonly object _cacheWriteLock = new object();
        private readonly string _cacheFilePath;

        public ArtistResolver(
            IApplicationPaths applicationPaths,
            ILogger logger,
            IJsonSerializer jsonSerializer,
            LastfmClient client,
            Func<PluginConfiguration> configuration,
            Action<string, string> onAliasLearned = null)
        {
            _onAliasLearned = onAliasLearned;
            _logger = logger;
            _jsonSerializer = jsonSerializer;
            _client = client;
            _configuration = configuration;
            _cacheFilePath = Path.Combine(applicationPaths.PluginConfigurationsPath, CacheFileName);
            LoadCache();
        }

        /// <summary>
        /// Resolves the Last.fm artist for a library artist name. Returns null when
        /// Last.fm has no usable record for the artist.
        /// </summary>
        public async Task<ResolvedArtist> ResolveAsync(string rawArtist, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(rawArtist))
            {
                return null;
            }

            var key = rawArtist.Trim();

            ResolvedArtist cached;
            if (TryGetCached(key, out cached))
            {
                return cached;
            }

            var gate = _gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (TryGetCached(key, out cached))
                {
                    return cached;
                }

                var resolved = await ResolveCoreAsync(key, cancellationToken).ConfigureAwait(false);
                if (resolved != null)
                {
                    _cache[key] = new CachedArtistResolution
                    {
                        selected_name = resolved.Name,
                        listeners = resolved.Listeners,
                        resolved_at = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    };
                    SaveCache();
                }

                return resolved;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Artist resolution failed for '" + key + "'.", ex);
                return null;
            }
            finally
            {
                gate.Release();
            }
        }

        private async Task<ResolvedArtist> ResolveCoreAsync(string rawArtist, CancellationToken cancellationToken)
        {
            var aliases = BuildAliasTable();

            // 1) 手工别名优先（优里→Yuuri、藤井风→Fujii Kaze、아이유→IU…），别名不做繁简转换。
            var aliasTarget = FindAlias(rawArtist, aliases);
            if (!string.IsNullOrWhiteSpace(aliasTarget))
            {
                var aliasInfo = await _client.GetArtistInfoAsync(aliasTarget, cancellationToken).ConfigureAwait(false);
                var aliasName = aliasInfo != null && !string.IsNullOrWhiteSpace(aliasInfo.name)
                    ? aliasInfo.name.Trim()
                    : aliasTarget.Trim();

                _logger.Info(LogPrefix + "Artist resolved by alias: '" + rawArtist + "' -> '" + aliasName + "'.");
                return new ResolvedArtist(aliasName, ParseListeners(aliasInfo?.stats?.listeners));
            }

            // 2) 非中文（英文/日文/韩文）直接校验原名。
            if (!ChineseConverter.HasHan(rawArtist))
            {
                var plainInfo = await _client.GetArtistInfoAsync(rawArtist, cancellationToken).ConfigureAwait(false);
                if (plainInfo == null || string.IsNullOrWhiteSpace(plainInfo.name))
                {
                    _logger.Info(LogPrefix + "No Last.fm record found for artist '" + rawArtist + "'.");
                    return null;
                }

                var plainName = plainInfo.name.Trim();
                _logger.Info(LogPrefix + "Artist resolved: '" + rawArtist + "' -> '" + plainName + "'.");
                return new ResolvedArtist(plainName, ParseListeners(plainInfo.stats?.listeners));
            }

            // 3) 中文歌手：默认使用繁体条目（Last.fm 上繁体条目普遍更完整、听众更多）。
            var traditional = ChineseConverter.ToTraditional(rawArtist);
            var traditionalInfo = await _client.GetArtistInfoAsync(traditional, cancellationToken).ConfigureAwait(false);
            if (traditionalInfo != null && !string.IsNullOrWhiteSpace(traditionalInfo.name))
            {
                var name = traditionalInfo.name.Trim();
                _logger.Info(LogPrefix + "Artist resolved (traditional): '" + rawArtist + "' -> '" + name + "'.");

                // 跨语言/特殊写法（不是单纯繁简差异）时，自动学习到别名表。
                if (_onAliasLearned != null
                    && !string.Equals(name, ChineseConverter.ToTraditional(rawArtist), StringComparison.OrdinalIgnoreCase))
                {
                    _onAliasLearned(rawArtist, name);
                }

                return new ResolvedArtist(name, ParseListeners(traditionalInfo.stats?.listeners));
            }

            // 3.5) 繁体条目查不到时，用 artist.search 找近名候选（Last.fm 可能用罗马字/英文登记）。
            try
            {
                var searchResults = await _client.SearchArtistsAsync(rawArtist, SearchLimit, cancellationToken).ConfigureAwait(false);
                foreach (var match in searchResults)
                {
                    if (match == null || string.IsNullOrWhiteSpace(match.name) || !IsAcceptable(rawArtist, match.name))
                    {
                        continue;
                    }

                    var searchInfo = await _client.GetArtistInfoAsync(match.name, cancellationToken).ConfigureAwait(false);
                    if (searchInfo == null || string.IsNullOrWhiteSpace(searchInfo.name))
                    {
                        continue;
                    }

                    var searchName = searchInfo.name.Trim();
                    _logger.Info(LogPrefix + "Artist resolved by search: '" + rawArtist + "' -> '" + searchName + "'.");

                    if (_onAliasLearned != null
                        && !string.Equals(searchName, ChineseConverter.ToTraditional(rawArtist), StringComparison.OrdinalIgnoreCase))
                    {
                        _onAliasLearned(rawArtist, searchName);
                    }

                    return new ResolvedArtist(searchName, ParseListeners(searchInfo.stats?.listeners));
                }
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "artist.search fallback failed for '" + rawArtist + "'.", ex);
            }

            // 4) 繁体条目不存在时退回简体，避免凭空创建新条目。
            var simplified = ChineseConverter.ToSimplified(rawArtist);
            var simplifiedInfo = await _client.GetArtistInfoAsync(simplified, cancellationToken).ConfigureAwait(false);
            if (simplifiedInfo != null && !string.IsNullOrWhiteSpace(simplifiedInfo.name))
            {
                var name = simplifiedInfo.name.Trim();
                _logger.Info(LogPrefix + "繁体条目不存在，退回简体: '" + rawArtist + "' -> '" + name + "'.");
                return new ResolvedArtist(name, ParseListeners(simplifiedInfo.stats?.listeners));
            }

            _logger.Info(LogPrefix + "No Last.fm record found for artist '" + rawArtist + "' (tried traditional and simplified).");
            return null;
        }

        private static string FindAlias(string rawArtist, Dictionary<string, string> aliases)
        {
            string direct;
            if (aliases.TryGetValue(rawArtist, out direct))
            {
                return direct;
            }

            var normalizedRaw = Normalize(rawArtist);
            foreach (var pair in aliases)
            {
                if (string.Equals(Normalize(pair.Key), normalizedRaw, StringComparison.Ordinal))
                {
                    return pair.Value;
                }
            }

            return null;
        }

        private static string FormatEvaluations(List<ResolvedArtist> evaluations)
        {
            var builder = new StringBuilder();
            for (var i = 0; i < evaluations.Count; i++)
            {
                if (i > 0)
                {
                    builder.Append(" | ");
                }

                builder.Append(evaluations[i].Name);
                builder.Append('=');
                builder.Append(evaluations[i].Listeners.ToString(CultureInfo.InvariantCulture));
            }

            return builder.ToString();
        }

        private static void AddCandidate(List<string> candidates, HashSet<string> seen, string name)
        {
            var trimmed = name?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
            {
                candidates.Add(trimmed);
            }
        }

        private Dictionary<string, string> BuildAliasTable()
        {
            var table = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var text = _configuration()?.ArtistAliases;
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

        private static long ParseListeners(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return 0;
            }

            long parsed;
            return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) ? parsed : 0;
        }

        /// <summary>
        /// Case-insensitive comparison that ignores whitespace, punctuation and
        /// parenthesised content. No traditional/simplified conversion is done.
        /// </summary>
        internal static string Normalize(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            var stripped = StripParenthesised(value);
            var builder = new StringBuilder(stripped.Length);
            foreach (var ch in stripped.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(ch))
                {
                    builder.Append(ch);
                }
            }

            return builder.ToString();
        }

        /// <summary>
        /// Keeps artist.search hits that are the same name, contain each other, or
        /// are at most one edit apart. This prevents unrelated artists that share a
        /// substring (for example 李浩瑋 vs 李荣浩) from being accepted.
        /// </summary>
        internal static bool IsAcceptable(string original, string candidate)
        {
            var a = Normalize(original);
            var b = Normalize(candidate);
            if (a.Length == 0 || b.Length == 0)
            {
                return false;
            }

            if (string.Equals(a, b, StringComparison.Ordinal) ||
                a.IndexOf(b, StringComparison.Ordinal) >= 0 ||
                b.IndexOf(a, StringComparison.Ordinal) >= 0)
            {
                return true;
            }

            return LevenshteinDistance(a, b) <= 1;
        }

        private static string StripParenthesised(string value)
        {
            var builder = new StringBuilder(value.Length);
            var depth = 0;
            foreach (var ch in value)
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

                if (depth == 0)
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

        private static int LevenshteinDistance(string a, string b)
        {
            var previous = new int[b.Length + 1];
            var current = new int[b.Length + 1];

            for (var j = 0; j <= b.Length; j++)
            {
                previous[j] = j;
            }

            for (var i = 1; i <= a.Length; i++)
            {
                current[0] = i;
                for (var j = 1; j <= b.Length; j++)
                {
                    var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
                }

                var swap = previous;
                previous = current;
                current = swap;
            }

            return previous[b.Length];
        }

        private bool TryGetCached(string key, out ResolvedArtist result)
        {
            result = null;
            CachedArtistResolution entry;
            if (!_cache.TryGetValue(key, out entry) || entry == null || string.IsNullOrWhiteSpace(entry.selected_name))
            {
                return false;
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (entry.resolved_at > now + 300 || now - entry.resolved_at > CacheTtlSeconds)
            {
                CachedArtistResolution removed;
                _cache.TryRemove(key, out removed);
                return false;
            }

            result = new ResolvedArtist(entry.selected_name, entry.listeners);
            return true;
        }

        private void LoadCache()
        {
            try
            {
                if (!File.Exists(_cacheFilePath))
                {
                    return;
                }

                var json = File.ReadAllText(_cacheFilePath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return;
                }

                var loaded = _jsonSerializer.DeserializeFromString<Dictionary<string, CachedArtistResolution>>(json);
                if (loaded == null)
                {
                    return;
                }

                foreach (var pair in loaded)
                {
                    if (!string.IsNullOrWhiteSpace(pair.Key) && pair.Value != null)
                    {
                        _cache[pair.Key] = pair.Value;
                    }
                }

                _logger.Info(LogPrefix + "Loaded " + _cache.Count.ToString(CultureInfo.InvariantCulture) + " cached artist resolution(s).");
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Could not load the artist cache from " + _cacheFilePath + ".", ex);
            }
        }

        private void SaveCache()
        {
            lock (_cacheWriteLock)
            {
                try
                {
                    var directory = Path.GetDirectoryName(_cacheFilePath);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    var snapshot = new Dictionary<string, CachedArtistResolution>(_cache, StringComparer.Ordinal);
                    var json = _jsonSerializer.SerializeToString(snapshot);
                    File.WriteAllText(_cacheFilePath, json, Encoding.UTF8);
                }
                catch (Exception ex)
                {
                    _logger.ErrorException(LogPrefix + "Could not save the artist cache to " + _cacheFilePath + ".", ex);
                }
            }
        }
    }
}
