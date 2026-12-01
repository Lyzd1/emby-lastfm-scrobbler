using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Logging;

namespace Emby.Plugins.Lastfm.Lastfm
{
    /// <summary>
    /// A resolved Last.fm artist.
    /// </summary>
    internal sealed class ResolvedArtist
    {
        public ResolvedArtist(
            string name,
            long listeners,
            IReadOnlyList<ArtistProbe> alternatives = null,
            bool highConfidence = false,
            bool allowPermanentAlias = false)
        {
            Name = name;
            Listeners = listeners;
            Alternatives = alternatives ?? Array.Empty<ArtistProbe>();
            HighConfidence = highConfidence;
            AllowPermanentAlias = allowPermanentAlias;
            HasHan = ChineseConverter.HasHan(name);
            IsTraditional = ChineseConverter.IsTraditional(name);
        }

        public string Name { get; }

        public long Listeners { get; }

        /// <summary>
        /// 本次解析经 ArtistSelector.Order 排序后的完整候选链（首选在最前）。
        /// 手工别名 / 临时别名 / 非汉字直解析路径为空数组。
        /// </summary>
        public IReadOnlyList<ArtistProbe> Alternatives { get; }

        /// <summary>
        /// 本次是否走高置信路径（artist.getinfo 返回词条的 listeners >= 10000）。
        /// 高置信路径下 Alternatives 已按 listeners 降序排列（首条为 getinfo 词条），
        /// Planner 不再排序；否则为 ArtistSelector.Order 的结果。
        /// </summary>
        public bool HighConfidence { get; }

        /// <summary>
        /// 是否允许在专辑封面验证通过后写永久别名表。MB 不可用退回的临时结论、
        /// 手工别名 / 临时别名命中均为 false（不得提升进永久表）。
        /// </summary>
        public bool AllowPermanentAlias { get; }

        /// <summary>最终名是否包含汉字（决定专辑名/曲名是否跟随转换）。</summary>
        public bool HasHan { get; }

        /// <summary>最终名是否繁体（决定专辑名/曲名转繁还是转简）。</summary>
        public bool IsTraditional { get; }
    }

    /// <summary>
    /// Maps library artist names to canonical Last.fm names.
    ///
    /// 解析顺序：
    /// 1) 手工别名表（最高优先级，永不自动覆盖）；
    /// 2) 7 小时临时别名表（仅 MB 不可用时的兜底结论，命中不发任何请求）；
    /// 3) Last.fm artist.getinfo(库内名, autocorrect=1)：
    ///    - 失败（403 / 网络 / 无响应）→ 直接返回 null，不写任何表，调用方按库内原名提交；
    ///    - 成功且 listeners >= HighConfidenceListeners → 高置信路径：
    ///      先用返回词条验封面，其余候选（MB aliases + 简/繁）按 listeners 降序；
    ///    - 成功但词条冷门 → MB 路径：候选按「同语种 + 有封面 → 有封面 → listeners」排序；
    /// 4) MB 路径候选全失败走旧链路（繁体 → artist.search → 简体）。
    ///
    /// 硬约束：
    /// - 403 / 网络失败绝不写任何表；
    /// - 永久别名表只由 ScrobblerService 在专辑封面验证之后写入（通过封面或
    ///   「全无封面 → 同语种繁体」结论），Resolver 自身不再写永久表；
    /// - MB 请求 3 次重试失败后的结论只写 7 小时临时表。
    /// 所有网络失败都不会抛到播放链路。
    /// </summary>
    internal sealed class ArtistResolver
    {
        /// <summary>
        /// 词条是否「冷门 / 空壳」的分水岭：artist.getinfo 返回词条的 listeners
        /// 达到该值才走高置信路径（直接采用 getinfo 词条、其余候选按人数降序）；
        /// 低于该值说明可能是空壳/同名冷门条目，退回 MB + 同语种优先的完整解析。
        /// </summary>
        private const int HighConfidenceListeners = 10000;

        private const int SearchLimit = 10;
        private const int MaxCandidates = 8;
        private const int MaxProbeConcurrency = 3;
        private const int MinProbeJitterMs = 250;
        private const int MaxProbeJitterMs = 350;
        private const string LogPrefix = "[LastFM] ";

        private static readonly Random JitterRandom = new Random();

        private readonly ILogger _logger;
        private readonly LastfmClient _client;
        private readonly MusicBrainzClient _musicBrainz;
        private readonly Func<PluginConfiguration> _configuration;
        private readonly TempAliasStore _tempAliases;

        public ArtistResolver(
            ILogger logger,
            LastfmClient client,
            MusicBrainzClient musicBrainz,
            Func<PluginConfiguration> configuration,
            Action saveConfiguration)
        {
            _logger = logger;
            _client = client;
            _musicBrainz = musicBrainz;
            _configuration = configuration;
            _tempAliases = new TempAliasStore(configuration, saveConfiguration, logger);
        }

        /// <summary>
        /// Resolves the Last.fm artist for a library artist name. Returns null when
        /// Last.fm has no usable record for the artist.
        /// <paramref name="mbid"/> 可选：拿不到就不传，走「无 mbid 模式」。
        /// </summary>
        public async Task<ResolvedArtist> ResolveAsync(string rawArtist, CancellationToken cancellationToken, string mbid = null)
        {
            if (string.IsNullOrWhiteSpace(rawArtist))
            {
                return null;
            }

            var key = rawArtist.Trim();

            try
            {
                return await ResolveInternalAsync(key, mbid, cancellationToken).ConfigureAwait(false);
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
        }

        private async Task<ResolvedArtist> ResolveInternalAsync(string key, string mbid, CancellationToken cancellationToken)
        {
            // 1) 手工别名：优先级最高，永久结论。
            var aliasTarget = FindAlias(key, BuildAliasTable());
            if (!string.IsNullOrWhiteSpace(aliasTarget))
            {
                return await ResolveManualAliasAsync(key, aliasTarget, cancellationToken).ConfigureAwait(false);
            }

            // 2) 临时别名：命中且未过期直接返回，不发任何请求。临时行到期或被手删后，
            //    下一次播放会重新请求 MusicBrainz。
            string tempName;
            if (_tempAliases.TryGet(key, out tempName))
            {
                if (string.Equals(tempName, key, StringComparison.OrdinalIgnoreCase))
                {
                    // 占位行：上次 Last.fm 不可用，本次仍按库内原名原样提交，不发请求。
                    _logger.Info(LogPrefix + "Resolve '" + key + "': temp placeholder (last.fm unavailable), " +
                                 "submitting library name as-is (ttl " + TempAliasStore.TtlHours + "h).");
                    return null;
                }

                _logger.Info(LogPrefix + "Resolve '" + key + "' (mbid=" + DisplayMbid(mbid) + "): temp alias -> '" +
                             tempName + "' (ttl " + TempAliasStore.TtlHours + "h).");
                return new ResolvedArtist(tempName, 0);
            }

            // 3) 未命中任何别名：完整解析一次（只有 MB 成功才允许写永久别名表）。
            return await ResolveCoreAsync(key, mbid, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>清理临时别名表中的过期行（启动时与配置页加载时调用）。</summary>
        public void PruneTempAliases()
        {
            _tempAliases.PruneExpired();
        }

        private async Task<ResolvedArtist> ResolveCoreAsync(string rawArtist, string mbid, CancellationToken cancellationToken)
        {
            // 第一步：Last.fm artist.getinfo(库内名, autocorrect=1)。
            // 这是「艺术家词条是否存在」的探针：
            // - 失败（403 Pro Required / 网络 / 无响应）→ 直接返回 null，绝不落 MB 分支、
            //   不写任何表（含字形缓存由调用方保证）；调用方按库内原名原样提交。
            // - 成功 → 用返回词条的 listeners 决定走高置信路径还是 MB 路径。
            var firstInfo = await _client.GetArtistInfoAsync(rawArtist, cancellationToken).ConfigureAwait(false);
            if (firstInfo == null || string.IsNullOrWhiteSpace(firstInfo.name))
            {
                // 与 MB 失败同机制：把「本次不可用」缓存 7 小时（库内名=库内名 作占位），
                // 期间同歌手零请求、用库内原名原样提交；到期后再重新探测。
                _tempAliases.Set(rawArtist, rawArtist);
                _logger.Info(LogPrefix + "Probe '" + rawArtist +
                             "' failed (403/network): temp placeholder cached for " +
                             TempAliasStore.TtlHours + "h, submitting library name as-is.");
                return null;
            }

            var firstEntry = firstInfo.name.Trim();
            var firstListeners = ParseListeners(firstInfo.stats?.listeners);
            var highConfidence = firstListeners >= HighConfidenceListeners;
            var firstProbe = new ArtistProbe(
                rawArtist,
                firstEntry,
                firstListeners,
                ParseListeners(firstInfo.stats?.playcount),
                HasImage(firstInfo));

            _logger.Info(LogPrefix + "Probe '" + rawArtist + "' -> '" + firstEntry + "' listeners=" +
                         firstListeners.ToString(CultureInfo.InvariantCulture) +
                         (highConfidence ? " (high-confidence path)" : " (cold entry): MB path"));

            // 只有「汉字名」与「拉丁名」参与多候选探测；
            // 假名 / 韩文 / 西里尔等 getinfo 的结果就是最终名，省掉 MB 与多个请求。
            var scriptClass = ArtistScriptClassifier.Classify(rawArtist);
            if (scriptClass != ArtistScriptClass.Han && scriptClass != ArtistScriptClass.Latin)
            {
                _logger.Info(LogPrefix + "Resolve '" + rawArtist + "' (" + scriptClass + "): direct -> '" +
                             firstEntry + "' (skip candidate probing).");
                return new ResolvedArtist(firstEntry, firstListeners, new[] { firstProbe }, highConfidence, true);
            }

            if (highConfidence)
            {
                return await ResolveHighConfidenceAsync(rawArtist, mbid, firstEntry, firstProbe, cancellationToken)
                    .ConfigureAwait(false);
            }

            return await ResolveMbidPathAsync(rawArtist, mbid, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// 高置信路径：getinfo 词条 listeners >= 10000。
        /// 候选链 = [getinfo 词条] + MB aliases + 简/繁（去重），
        /// 其余候选按 listeners 降序（不区分语种，拉丁/英文候选同样参与）；
        /// Planner 会先用首条词条验专辑封面，没封面再按此顺序逐个试。
        /// </summary>
        private async Task<ResolvedArtist> ResolveHighConfidenceAsync(
            string rawArtist,
            string mbid,
            string firstEntry,
            ArtistProbe firstProbe,
            CancellationToken cancellationToken)
        {
            MusicBrainzArtist mbArtist = null;
            if (!string.IsNullOrWhiteSpace(mbid))
            {
                // 高置信路径下 MB 只是补充候选；失败不影响本次解析。
                mbArtist = await _musicBrainz.GetArtistAliasesAsync(mbid, cancellationToken).ConfigureAwait(false);
            }

            var candidates = BuildCandidates(rawArtist, mbArtist);
            candidates.RemoveAll(c => string.Equals(c, firstEntry, StringComparison.Ordinal));

            var probes = await ProbeCandidatesAsync(candidates, cancellationToken).ConfigureAwait(false);

            var ordered = new List<ArtistProbe>(probes.Count + 1) { firstProbe };
            var seen = new HashSet<string>(StringComparer.Ordinal) { firstEntry };
            foreach (var probe in ArtistSelector.OrderByListeners(probes))
            {
                if (probe != null && !string.IsNullOrWhiteSpace(probe.Name) && seen.Add(probe.Name))
                {
                    ordered.Add(probe);
                }
            }

            LogResolve(rawArtist, mbid, ordered, firstEntry, "high-confidence");
            return new ResolvedArtist(firstEntry, firstProbe.Listeners, ordered, true, true);
        }

        /// <summary>
        /// MB 路径：getinfo 词条冷门（listeners &lt; 10000）。
        /// 保持原有行为：简/繁 + MB aliases 并发探测 → Order（同语种优势）→ 旧链路兜底。
        /// 永久别名由 ScrobblerService 在封面验证后写入；本方法只负责临时别名。
        /// </summary>
        private async Task<ResolvedArtist> ResolveMbidPathAsync(
            string rawArtist,
            string mbid,
            CancellationToken cancellationToken)
        {
            var hasMbid = !string.IsNullOrWhiteSpace(mbid);

            // MB 别名候选（可选）：拿不到就只探测简/繁 + 库内名。
            MusicBrainzArtist mbArtist = null;
            var mbUnavailable = false;
            if (hasMbid)
            {
                mbArtist = await _musicBrainz.GetArtistAliasesAsync(mbid, cancellationToken).ConfigureAwait(false);
                if (mbArtist == null)
                {
                    mbUnavailable = true;
                }
            }

            var candidates = BuildCandidates(rawArtist, mbArtist);
            var probes = await ProbeCandidatesAsync(candidates, cancellationToken).ConfigureAwait(false);

            var ordered = ArtistSelector.Order(rawArtist, probes);
            var selected = ArtistSelector.Select(rawArtist, probes, out var reason);
            if (selected != null)
            {
                if (mbUnavailable)
                {
                    // MB 不可用：候选探测结论只能进临时表，绝不写永久别名表。
                    _tempAliases.Set(rawArtist, selected.Name);
                    LogMbUnavailable(rawArtist);
                    _logger.Info(LogPrefix + "Temp alias remembered (MB unavailable): '" + rawArtist + "' -> '" +
                                 selected.Name + "' (ttl " + TempAliasStore.TtlHours + "h).");
                    LogResolve(rawArtist, mbid, probes, selected.Name, reason + ", temp alias");
                    return new ResolvedArtist(selected.Name, selected.Listeners, ordered, false, false);
                }

                if (mbArtist != null)
                {
                    // MB 成功：清掉可能残留的过期临时行。
                    _tempAliases.Remove(rawArtist);
                }

                LogResolve(rawArtist, mbid, probes, selected.Name, reason);
                // 把 Order 后的完整候选链交给 ScrobblerService 逐候选试专辑封面。
                return new ResolvedArtist(selected.Name, selected.Listeners, ordered, false, true);
            }

            // 4) 候选全失败 → 旧链路（繁体 → artist.search → 简体）。
            var legacy = await ResolveLegacyAsync(rawArtist, cancellationToken).ConfigureAwait(false);
            if (legacy == null)
            {
                LogResolve(rawArtist, mbid, probes, null, "none");
                if (mbUnavailable)
                {
                    LogMbUnavailable(rawArtist);
                }

                return null;
            }

            if (mbUnavailable)
            {
                // MB 3 次重试仍失败：旧链路结论只写 7 小时临时表，下次（过期后）重新请求 MB。
                _tempAliases.Set(rawArtist, legacy.Name);
                LogResolve(rawArtist, mbid, probes, legacy.Name, "temp alias");
                _logger.Info(LogPrefix + "MB unavailable for '" + rawArtist + "' after " +
                             MusicBrainzClient.MaxAttempts.ToString(CultureInfo.InvariantCulture) +
                             " attempts; temp alias -> " + legacy.Name + " (ttl " +
                             TempAliasStore.TtlHours.ToString(CultureInfo.InvariantCulture) + "h)");
                return new ResolvedArtist(legacy.Name, legacy.Listeners, legacy.Alternatives, false, false);
            }

            if (mbArtist != null)
            {
                _tempAliases.Remove(rawArtist);
            }

            LogResolve(rawArtist, mbid, probes, legacy.Name, "legacy");
            return new ResolvedArtist(legacy.Name, legacy.Listeners, legacy.Alternatives, false, true);
        }

        private async Task<ResolvedArtist> ResolveManualAliasAsync(string rawArtist, string aliasTarget, CancellationToken cancellationToken)
        {
            var aliasInfo = await _client.GetArtistInfoAsync(aliasTarget, cancellationToken).ConfigureAwait(false);
            var aliasName = aliasInfo != null && !string.IsNullOrWhiteSpace(aliasInfo.name)
                ? aliasInfo.name.Trim()
                : aliasTarget.Trim();

            _logger.Info(LogPrefix + "Resolve '" + rawArtist + "': manual alias -> '" + aliasName + "'.");
            return new ResolvedArtist(aliasName, ParseListeners(aliasInfo?.stats?.listeners));
        }

        /// <summary>旧链路：繁体 → artist.search → 简体。</summary>
        private async Task<ResolvedArtist> ResolveLegacyAsync(string rawArtist, CancellationToken cancellationToken)
        {
            var traditional = ChineseConverter.ToTraditional(rawArtist);
            var traditionalInfo = await _client.GetArtistInfoAsync(traditional, cancellationToken).ConfigureAwait(false);
            if (traditionalInfo != null && !string.IsNullOrWhiteSpace(traditionalInfo.name))
            {
                var name = traditionalInfo.name.Trim();
                _logger.Info(LogPrefix + "Artist resolved (traditional): '" + rawArtist + "' -> '" + name + "'.");
                return new ResolvedArtist(name, ParseListeners(traditionalInfo.stats?.listeners));
            }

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
                    return new ResolvedArtist(searchName, ParseListeners(searchInfo.stats?.listeners));
                }
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "artist.search fallback failed for '" + rawArtist + "'.", ex);
            }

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

        private static List<string> BuildCandidates(string rawArtist, MusicBrainzArtist mbArtist)
        {
            var candidates = new List<string>(MaxCandidates);
            var seen = new HashSet<string>(StringComparer.Ordinal);

            AddCandidate(candidates, seen, rawArtist);
            AddCandidate(candidates, seen, ChineseConverter.ToTraditional(rawArtist));
            AddCandidate(candidates, seen, ChineseConverter.ToSimplified(rawArtist));

            if (mbArtist != null)
            {
                AddCandidate(candidates, seen, mbArtist.Name);
                if (mbArtist.Aliases != null)
                {
                    foreach (var alias in mbArtist.Aliases)
                    {
                        AddCandidate(candidates, seen, alias);
                    }
                }
            }

            if (candidates.Count > MaxCandidates)
            {
                candidates.RemoveRange(MaxCandidates, candidates.Count - MaxCandidates);
            }

            return candidates;
        }

        /// <summary>
        /// 并发探测候选：并发上限 3，每个请求前抖动 250~350ms，
        /// artist.getinfo 使用 autocorrect=0（避免 Last.fm 自行纠正到别的名字）。
        /// </summary>
        private async Task<IReadOnlyList<ArtistProbe>> ProbeCandidatesAsync(List<string> candidates, CancellationToken cancellationToken)
        {
            if (candidates.Count == 0)
            {
                return Array.Empty<ArtistProbe>();
            }

            var results = new ArtistProbe[candidates.Count];
            using (var semaphore = new SemaphoreSlim(MaxProbeConcurrency, MaxProbeConcurrency))
            {
                var tasks = new Task[candidates.Count];
                for (var i = 0; i < candidates.Count; i++)
                {
                    var index = i;
                    var candidate = candidates[i];
                    tasks[i] = ProbeOneAsync(candidate, index, results, semaphore, cancellationToken);
                }

                try
                {
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 取消时沿用已经拿到的结果。
                }
            }

            var probes = new List<ArtistProbe>(results.Length);
            foreach (var probe in results)
            {
                if (probe != null)
                {
                    probes.Add(probe);
                }
            }

            return probes;
        }

        private async Task ProbeOneAsync(
            string candidate,
            int index,
            ArtistProbe[] results,
            SemaphoreSlim semaphore,
            CancellationToken cancellationToken)
        {
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var jitter = NextJitterMs();
                if (jitter > 0)
                {
                    await Task.Delay(jitter, cancellationToken).ConfigureAwait(false);
                }

                var info = await _client.GetArtistInfoAsync(candidate, cancellationToken, false).ConfigureAwait(false);
                if (info == null || string.IsNullOrWhiteSpace(info.name))
                {
                    return;
                }

                results[index] = new ArtistProbe(
                    candidate,
                    info.name.Trim(),
                    ParseListeners(info.stats?.listeners),
                    ParseListeners(info.stats?.playcount),
                    HasImage(info));
            }
            catch (OperationCanceledException)
            {
                // 忽略：取消不记录结果。
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Candidate probe failed for '" + candidate + "'.", ex);
            }
            finally
            {
                semaphore.Release();
            }
        }

        private static int NextJitterMs()
        {
            lock (JitterRandom)
            {
                return JitterRandom.Next(MinProbeJitterMs, MaxProbeJitterMs + 1);
            }
        }

        private void LogResolve(string rawArtist, string mbid, IReadOnlyList<ArtistProbe> probes, string selectedName, string reason)
        {
            var builder = new StringBuilder();
            builder.Append("Resolve '").Append(rawArtist).Append("' (mbid=").Append(DisplayMbid(mbid)).Append("): candidates=[");
            for (var i = 0; i < probes.Count; i++)
            {
                if (i > 0)
                {
                    builder.Append(", ");
                }

                builder.Append(probes[i].Name);
                builder.Append(':');
                builder.Append(probes[i].Listeners.ToString(CultureInfo.InvariantCulture));
                builder.Append(probes[i].HasImage ? "/img" : "/noimg");
            }

            // 别名写入由 ScrobblerService 在专辑封面验证后另行记录。
            builder.Append("] -> ").Append(selectedName ?? "none").Append(" (").Append(reason).Append(')');
            _logger.Info(LogPrefix + builder.ToString());
        }

        private void LogMbUnavailable(string rawArtist)
        {
            _logger.Info(LogPrefix + "MB unavailable for '" + rawArtist + "' after " +
                         MusicBrainzClient.MaxAttempts.ToString(CultureInfo.InvariantCulture) + " attempts.");
        }

        private static string DisplayMbid(string mbid)
        {
            return string.IsNullOrWhiteSpace(mbid) ? "-" : mbid.Trim();
        }

        private static bool HasImage(LastfmArtistInfo info)
        {
            return info?.image != null && info.image.Any(i => i != null && !string.IsNullOrWhiteSpace(i.text));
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
    }
}
