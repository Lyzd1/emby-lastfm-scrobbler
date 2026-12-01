using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugins.Lastfm.Lastfm;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Logging;

namespace Emby.Plugins.Lastfm.Playback
{
    /// <summary>
    /// Listens to Emby playback events and forwards "now playing" updates and
    /// scrobbles to Last.fm. Every handler is exception-safe.
    /// </summary>
    internal sealed class ScrobblerService : IDisposable
    {
        private const string LogPrefix = "[LastFM] ";
        private const long TicksPerSecond = TimeSpan.TicksPerSecond;
        private static readonly TimeSpan StateLifetime = TimeSpan.FromHours(6);
        private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

        // Feishin 播放中不上报进度，Emby 约 60 秒后合成一次「空闲停止」。
        // 状态建立后这个窗口内、且位置未达阈值的停止视为合成，先不提交也不销毁。
        private static readonly TimeSpan SpuriousIdleStopWindow = TimeSpan.FromSeconds(90);
        private static readonly TimeSpan PendingSweepInterval = TimeSpan.FromSeconds(30);
        private const int DefaultPendingTimeoutMinutes = 10;

        // 待补交队列：启动 30 秒后补交一次，此后每 10 分钟兜底一次；
        // 每次正常 scrobble 成功后也会轻量触发一次。
        private static readonly TimeSpan FlushStartDelay = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan FlushInterval = TimeSpan.FromMinutes(10);
        private const int FlushBatchSize = 20;

        private readonly ILogger _logger;
        private readonly ISessionManager _sessionManager;
        private readonly IUserDataManager _userDataManager;
        private readonly LastfmClient _client;
        private readonly Func<PluginConfiguration> _configuration;
        private readonly PendingScrobbleStore _pendingStore;
        private readonly AppleMusicNaming _appleNaming;
        private readonly Action<string, string> _persistAlias;
        private readonly SemaphoreSlim _flushGate = new SemaphoreSlim(1, 1);

        // 主索引：sessionId|itemId（保持原有键格式）。
        private readonly ConcurrentDictionary<string, PlaybackState> _states =
            new ConcurrentDictionary<string, PlaybackState>(StringComparer.Ordinal);

        // 附加索引：PlaySessionId -> state。Feishin 结束上报时 Item 可能为 null，
        // 只能靠 PlaySessionId 把这条结束事件接回开始时的状态。
        private readonly ConcurrentDictionary<string, PlaybackState> _statesByPlaySession =
            new ConcurrentDictionary<string, PlaybackState>(StringComparer.Ordinal);

        private DateTime _lastPruneUtc = DateTime.MinValue;
        private bool _disposed;
        private Timer _pollTimer;
        private Timer _flushStartTimer;
        private Timer _flushTimer;

        public ScrobblerService(
            ILogger logger,
            ISessionManager sessionManager,
            IUserDataManager userDataManager,
            LastfmClient client,
            Func<PluginConfiguration> configuration,
            IApplicationPaths applicationPaths,
            PendingScrobbleStore pendingStore,
            AppleMusicNaming appleNaming,
            Action<string, string> persistAlias)
        {
            _logger = logger;
            _sessionManager = sessionManager;
            _userDataManager = userDataManager;
            _client = client;
            _configuration = configuration;
            _pendingStore = pendingStore;
            _appleNaming = appleNaming;
            _persistAlias = persistAlias;

            // v3.0 起不再使用旧的字形/候选缓存：启动时若存在直接删除。
            DeleteLegacyScriptCache(applicationPaths);

            // Emby 原生播放事件（实测可触发：PlaybackStart/Progress/Stopped）。
            // 单一路径 + 统一状态键，避免重复上报；不再使用定时轮询。
            _sessionManager.PlaybackStart += OnPlaybackStart;
            _sessionManager.PlaybackProgress += OnPlaybackProgress;
            _sessionManager.PlaybackStopped += OnPlaybackStopped;

            // 每 30 秒清理一次超时未完成的待提交状态（只丢弃，不补交）。
            _pollTimer = new Timer(_ => SweepPendingTimeouts(), null, PendingSweepInterval, PendingSweepInterval);

            // 待补交队列：启动 30 秒后一次 + 每 10 分钟兜底一次。
            _flushStartTimer = new Timer(_ => TriggerFlush(), null, FlushStartDelay, Timeout.InfiniteTimeSpan);
            _flushTimer = new Timer(_ => TriggerFlush(), null, FlushInterval, FlushInterval);

            _logger.Info(LogPrefix + "Playback source: Emby session events (PlaybackStart/Progress/Stopped).");
        }

        private void OnPlaybackStart(object sender, PlaybackProgressEventArgs e)
        {
            try
            {
                var item = e?.Item as Audio;
                if (item == null)
                {
                    return;
                }

                var key = GetStateKey(e, item);
                if (key == null)
                {
                    return;
                }

                var config = _configuration();
                var now = DateTime.UtcNow;
                var duration = GetDurationSeconds(item);
                var position = NormalizePosition(ToSeconds(e.PlaybackPositionTicks ?? 0), duration);
                var itemId = item.Id.ToString("N", CultureInfo.InvariantCulture);

                // 下一首顶掉上一首：上一首不会再收到可靠的结束报告，
                // 这里按「已听够阈值」结算一次（未达阈值则留给超时清理）。
                ScrobblePreviousForSession(e, itemId, config);

                var state = _states.GetOrAdd(key, _ => new PlaybackState());
                bool reportNowPlaying;
                string artist;
                string track;
                string album;
                int durationSeconds;
                lock (state)
                {
                    // 同一首从头重播会带来新的 PlaySessionId，允许再记一次。
                    var isNewPlaySession = !string.IsNullOrWhiteSpace(e.PlaySessionId)
                        && !string.IsNullOrWhiteSpace(state.PlaySessionId)
                        && !string.Equals(state.PlaySessionId, e.PlaySessionId, StringComparison.Ordinal);
                    if (isNewPlaySession)
                    {
                        state.Scrobbled = false;
                        state.NowPlayingReported = false;
                        state.StartedAtUnix = 0;
                        state.PositionSeconds = 0;
                        state.Paused = false;
                        state.CreatedUtc = now;
                    }

                    if (state.CreatedUtc == DateTime.MinValue)
                    {
                        state.CreatedUtc = now;
                    }

                    state.StateKey = key;
                    state.SessionId = GetSessionId(e);
                    state.DeviceId = e.DeviceId;
                    state.ItemId = itemId;
                    if (!string.IsNullOrWhiteSpace(e.PlaySessionId))
                    {
                        state.PlaySessionId = e.PlaySessionId;
                    }

                    state.PositionSeconds = Math.Max(state.PositionSeconds, position);
                    state.DurationSeconds = duration;
                    state.TrackName = item.Name;
                    state.Album = item.Album;
                    state.Artist = GetArtist(item);

                    state.LastUpdateUtc = now;
                    if (state.StartedAtUnix == 0)
                    {
                        state.StartedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (long)state.PositionSeconds;
                    }

                    reportNowPlaying = config != null && config.EnableNowPlaying && !state.NowPlayingReported;
                    if (reportNowPlaying)
                    {
                        state.NowPlayingReported = true;
                    }

                    artist = state.Artist;
                    track = state.TrackName;
                    album = state.Album;
                    durationSeconds = state.DurationSeconds;
                }

                RegisterPlaySession(state, e.PlaySessionId);

                if (reportNowPlaying)
                {
                    _ = Task.Run(() => ReportNowPlayingAsync(artist, track, album, durationSeconds));
                }

                PruneIfNeeded(now);
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Unhandled error in the PlaybackStart handler.", ex);
            }
        }

        private void OnPlaybackProgress(object sender, PlaybackProgressEventArgs e)
        {
            try
            {
                var item = e?.Item as Audio;
                if (item == null)
                {
                    return;
                }

                var key = GetStateKey(e, item);
                if (key == null)
                {
                    return;
                }

                var now = DateTime.UtcNow;
                var duration = GetDurationSeconds(item);
                var position = NormalizePosition(ToSeconds(e.PlaybackPositionTicks ?? 0), duration);
                var itemId = item.Id.ToString("N", CultureInfo.InvariantCulture);
                var pauseFlagPresent = TryGetPausedFlag(e, out var paused);

                var state = _states.GetOrAdd(key, _ => new PlaybackState());
                lock (state)
                {
                    if (state.CreatedUtc == DateTime.MinValue)
                    {
                        state.CreatedUtc = now;
                    }

                    state.StateKey = key;
                    state.SessionId = GetSessionId(e);
                    state.DeviceId = e.DeviceId;
                    state.ItemId = itemId;
                    if (!string.IsNullOrWhiteSpace(e.PlaySessionId))
                    {
                        state.PlaySessionId = e.PlaySessionId;
                    }

                    state.PositionSeconds = Math.Max(state.PositionSeconds, position);
                    if (duration > 0)
                    {
                        state.DurationSeconds = duration;
                    }

                    state.TrackName = item.Name;
                    state.Album = item.Album;
                    if (string.IsNullOrWhiteSpace(state.Artist))
                    {
                        state.Artist = GetArtist(item);
                    }

                    if (pauseFlagPresent)
                    {
                        state.Paused = paused;
                    }

                    state.LastUpdateUtc = now;
                    if (state.StartedAtUnix == 0)
                    {
                        state.StartedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (long)state.PositionSeconds;
                    }

                    // 进度事件只更新位置（含暂停/恢复标记），不提交记录；
                    // 是否「听完」由 PlaybackStopped 或下一首 PlaybackStart 判定。
                }

                RegisterPlaySession(state, e.PlaySessionId);

                PruneIfNeeded(now);
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Unhandled error in the PlaybackProgress handler.", ex);
            }
        }

        private void OnPlaybackStopped(object sender, PlaybackStopEventArgs e)
        {
            try
            {
                var now = DateTime.UtcNow;
                var item = e?.Item as Audio;

                string key;
                PlaybackState state;
                if (item != null)
                {
                    key = GetStateKey(e, item);
                    if (key == null)
                    {
                        return;
                    }

                    state = _states.GetOrAdd(key, _ => new PlaybackState());
                }
                else
                {
                    // Feishin 真正播完时经常上报一条 Item 为 null、但 PlaySessionId
                    // 与开始时相同的结束事件，只能靠 PlaySessionId 找回缓存曲目。
                    state = FindStateByPlaySession(e?.PlaySessionId, null);
                    if (state == null)
                    {
                        return;
                    }

                    key = state.StateKey;
                }

                var config = _configuration();
                var duration = item != null ? GetDurationSeconds(item) : 0;
                var knownDuration = duration > 0 ? duration : state.DurationSeconds;
                var position = NormalizePosition(ToSeconds(e?.PlaybackPositionTicks ?? 0), knownDuration);
                var itemId = item != null ? item.Id.ToString("N", CultureInfo.InvariantCulture) : null;
                var pauseFlagPresent = TryGetPausedFlag(e, out var paused);

                if (item == null)
                {
                    _logger.Info(LogPrefix + "Resolved stop by PlaySessionId: track='" + (state.TrackName ?? string.Empty) +
                                 "', position=" + position.ToString("0.###", CultureInfo.InvariantCulture) +
                                 "s, playSessionId=" + (e?.PlaySessionId ?? string.Empty) + ".");
                }

                bool shouldScrobble = false;
                lock (state)
                {
                    if (state.CreatedUtc == DateTime.MinValue)
                    {
                        state.CreatedUtc = now;
                    }

                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        state.StateKey = key;
                    }

                    if (!string.IsNullOrWhiteSpace(e?.PlaySessionId))
                    {
                        state.PlaySessionId = e.PlaySessionId;
                    }

                    if (string.IsNullOrWhiteSpace(state.SessionId))
                    {
                        state.SessionId = GetSessionId(e);
                    }

                    if (string.IsNullOrWhiteSpace(state.DeviceId))
                    {
                        state.DeviceId = e?.DeviceId;
                    }

                    if (itemId != null)
                    {
                        state.ItemId = itemId;
                    }

                    // 位置为 0 的结束报告（常见于手动停止）沿用已知的最后位置。
                    if (position <= 0 && state.PositionSeconds > 0)
                    {
                        position = state.PositionSeconds;
                    }

                    if (e != null && e.PlayedToCompletion && state.DurationSeconds > 0)
                    {
                        position = state.DurationSeconds;
                    }

                    state.PositionSeconds = Math.Max(state.PositionSeconds, position);
                    if (duration > 0)
                    {
                        state.DurationSeconds = duration;
                    }

                    if (item != null)
                    {
                        state.TrackName = item.Name;
                        state.Album = item.Album;
                        if (string.IsNullOrWhiteSpace(state.Artist))
                        {
                            state.Artist = GetArtist(item);
                        }
                    }

                    if (pauseFlagPresent)
                    {
                        state.Paused = paused;
                    }

                    state.LastUpdateUtc = now;
                    if (state.StartedAtUnix == 0)
                    {
                        state.StartedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (long)state.PositionSeconds;
                    }

                    if (config != null && config.EnableScrobbling && !state.Scrobbled && state.PositionSeconds > 0)
                    {
                        if (ReachedStopThreshold(state, config))
                        {
                            state.Scrobbled = true;
                            shouldScrobble = true;
                        }
                        else if (IsSpuriousIdleStop(state, now))
                        {
                            // Emby 约 60 秒后合成的「空闲停止」：用户其实还在听。
                            // 不提交、不销毁状态，等后续 Unpause / 真实结束 / 下一首。
                            _logger.Info(LogPrefix + "Deferred spurious idle stop: track='" + (state.TrackName ?? string.Empty) +
                                         "', position=" + state.PositionSeconds.ToString("0.###", CultureInfo.InvariantCulture) +
                                         "s, elapsed=" + (now - state.CreatedUtc).TotalSeconds.ToString("0", CultureInfo.InvariantCulture) +
                                         "s.");
                        }
                    }
                }

                RegisterPlaySession(state, e?.PlaySessionId);

                if (shouldScrobble)
                {
                    FireScrobble(state);
                }

                PruneIfNeeded(now);
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Unhandled error in the PlaybackStopped handler.", ex);
            }
        }

        /// <summary>
        /// Feishin 不上报播放进度，Emby 约 60 秒后补一条「空闲停止」：
        /// 位置合法、非零、在状态建立 90 秒内、且明显没到结尾，视为合成事件。
        /// </summary>
        private static bool IsSpuriousIdleStop(PlaybackState state, DateTime now)
        {
            if (state.PositionSeconds <= 0)
            {
                return false;
            }

            var elapsed = now - state.CreatedUtc;
            if (elapsed < TimeSpan.Zero || elapsed > SpuriousIdleStopWindow)
            {
                return false;
            }

            // 无时长信息时保守地先等待。
            if (state.DurationSeconds <= 0)
            {
                return true;
            }

            return state.PositionSeconds < state.DurationSeconds * 0.9;
        }

        /// <summary>
        /// 微秒 bug：Feishin 偶尔把毫秒再乘 1000 上报（如 231133333 ms）。
        /// 若原始秒数远超时长且除以 1000 后落在合理区间，则纠正。
        /// </summary>
        private double NormalizePosition(double position, int durationSeconds)
        {
            if (position <= 0 || durationSeconds <= 0 || position <= durationSeconds * 10.0)
            {
                return position;
            }

            var normalized = position / 1000.0;
            if (normalized < 0 || normalized > durationSeconds * 1.5)
            {
                return position;
            }

            _logger.Info(LogPrefix + "Position unit corrected: raw=" +
                         position.ToString("0.###", CultureInfo.InvariantCulture) + "s, normalized=" +
                         normalized.ToString("0.###", CultureInfo.InvariantCulture) + "s, duration=" +
                         durationSeconds.ToString(CultureInfo.InvariantCulture) + "s.");
            return normalized;
        }

        /// <summary>下一首开始播放时，结算同一会话中上一首尚未提交且已达阈值的状态。</summary>
        private void ScrobblePreviousForSession(PlaybackProgressEventArgs e, string currentItemId, PluginConfiguration config)
        {
            if (config == null || !config.EnableScrobbling)
            {
                return;
            }

            var groupKey = GetSessionId(e);
            var deviceId = e?.DeviceId;
            if (string.IsNullOrWhiteSpace(groupKey) && string.IsNullOrWhiteSpace(deviceId))
            {
                return;
            }

            foreach (var pair in _states)
            {
                var state = pair.Value;
                if (state == null || state.Scrobbled)
                {
                    continue;
                }

                if (string.Equals(state.ItemId, currentItemId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var sameSession = !string.IsNullOrWhiteSpace(groupKey)
                    && !string.IsNullOrWhiteSpace(state.SessionId)
                    && string.Equals(state.SessionId, groupKey, StringComparison.OrdinalIgnoreCase);
                var sameDevice = !string.IsNullOrWhiteSpace(deviceId)
                    && !string.IsNullOrWhiteSpace(state.DeviceId)
                    && string.Equals(state.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase);
                if (!sameSession && !sameDevice)
                {
                    continue;
                }

                var fire = false;
                lock (state)
                {
                    if (!state.Scrobbled && state.StartedAtUnix > 0 && ReachedStopThreshold(state, config))
                    {
                        state.Scrobbled = true;
                        fire = true;
                    }
                }

                if (fire)
                {
                    FireScrobble(state);
                }
            }
        }

        /// <summary>每 30 秒扫描一次：超过 PendingTimeoutMinutes 仍未提交的状态直接丢弃。</summary>
        private void SweepPendingTimeouts()
        {
            try
            {
                if (_disposed)
                {
                    return;
                }

                var config = _configuration();
                var minutes = config != null && config.PendingTimeoutMinutes > 0
                    ? config.PendingTimeoutMinutes
                    : DefaultPendingTimeoutMinutes;
                var cutoff = DateTime.UtcNow.AddMinutes(-minutes);

                foreach (var pair in _states)
                {
                    var state = pair.Value;
                    if (state == null || state.Scrobbled || state.StartedAtUnix <= 0)
                    {
                        continue;
                    }

                    if (state.LastUpdateUtc > cutoff)
                    {
                        continue;
                    }

                    PlaybackState removed;
                    if (!_states.TryRemove(pair.Key, out removed))
                    {
                        continue;
                    }

                    RemoveFromPlaySessionIndex(state);

                    double position;
                    string track;
                    lock (state)
                    {
                        position = state.PositionSeconds;
                        track = state.TrackName;
                    }

                    _logger.Info(LogPrefix + "Pending scrobble cancelled after timeout: track='" + (track ?? string.Empty) +
                                 "', position=" + position.ToString("0.###", CultureInfo.InvariantCulture) +
                                 "s, idle=" + (DateTime.UtcNow - state.LastUpdateUtc).TotalMinutes.ToString("0.0", CultureInfo.InvariantCulture) +
                                 "min.");
                }
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Pending timeout sweep failed.", ex);
            }
        }

        private bool ReachedStopThreshold(PlaybackState state, PluginConfiguration config)
        {
            var minimum = ToPositive(config.MinScrobbleSeconds, 30);
            if (state.PositionSeconds < minimum)
            {
                return false;
            }

            if (state.DurationSeconds > 0)
            {
                var threshold = Math.Max(minimum, state.DurationSeconds * ToPercent(config.ScrobblePercent) / 100.0);
                if (state.PositionSeconds >= threshold)
                {
                    return true;
                }

                // 播到结尾 5 秒以内一律算听完（处理客户端时长尾差）。
                return state.PositionSeconds >= state.DurationSeconds - 5;
            }

            return true;
        }

        private static double ToPositive(int value, int fallback)
        {
            return value > 0 ? value : fallback;
        }

        private static double ToPercent(int value)
        {
            return value > 0 ? Math.Min(value, 100) : 50;
        }

        /// <summary>
        /// v3.1 唯一流程：别名表 → Apple Music 官方名（三级回退）→ 字形决策 → 三个最终字段。
        /// Apple 命中/未中都会写永久别名表；网络失败不写表，本次用库内名继续。
        /// </summary>
        private async Task<ArtistNamePolicy.ResolvedNames> ResolveNamesAsync(
            string artist,
            string album,
            string track,
            CancellationToken cancellationToken)
        {
            var aliases = ArtistNamePolicy.ParseAliases(_configuration()?.ArtistAliases);

            ArtistNamePolicy.ResolvedNames names;
            try
            {
                names = await ArtistNamePolicy.ResolveAsync(
                    artist,
                    album,
                    track,
                    aliases,
                    _appleNaming == null
                        ? null
                        : (Func<string, string, CancellationToken, Task<string>>)((a, al, ct) =>
                            _appleNaming.ResolveAsync(a, al, ct)),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 解析层已吞异常；这里再兜底，确保本次播放用库内名继续。
                _logger.ErrorException(LogPrefix + "Artist name resolution failed; using library names.", ex);
                names = ArtistNamePolicy.ApplyScript(artist, album, track);
            }

            if (names.PersistAlias && _persistAlias != null)
            {
                try
                {
                    _persistAlias(names.LibraryArtist, names.AliasValue);
                }
                catch (Exception ex)
                {
                    _logger.ErrorException(LogPrefix + "Failed to persist the artist alias.", ex);
                }
            }

            return names;
        }

        /// <summary>v3.0 不再使用旧的字形/候选缓存：启动时若存在直接删除，绝不抛出。</summary>
        private void DeleteLegacyScriptCache(IApplicationPaths applicationPaths)
        {
            try
            {
                if (applicationPaths == null || string.IsNullOrWhiteSpace(applicationPaths.PluginConfigurationsPath))
                {
                    return;
                }

                var path = Path.Combine(applicationPaths.PluginConfigurationsPath, "EmbyLastfmArtistScript.json");
                if (File.Exists(path))
                {
                    File.Delete(path);
                    _logger.Info(LogPrefix + "Removed legacy artist script cache: " + path);
                }
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Failed to remove legacy artist script cache.", ex);
            }
        }

        private async Task ReportNowPlayingAsync(string artist, string track, string album, int durationSeconds)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(track))
                {
                    return;
                }

                var names = await ResolveNamesAsync(artist, album, track, CancellationToken.None).ConfigureAwait(false);
                var ok = await _client.UpdateNowPlayingAsync(names.Artist, names.Track, names.Album, durationSeconds, CancellationToken.None).ConfigureAwait(false);
                if (ok)
                {
                    _logger.Info(
                        LogPrefix + "Now playing reported: artist='" + names.Artist + "' (library: '" + (artist ?? string.Empty) +
                        "'), track='" + names.Track + "', album='" + (names.Album ?? string.Empty) +
                        "', duration=" + durationSeconds.ToString(CultureInfo.InvariantCulture) + "s.");
                }
                else
                {
                    _logger.Error(LogPrefix + "Now playing was not accepted by Last.fm: artist='" + names.Artist + "', track='" + names.Track + "'.");
                }
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Now playing submission failed: artist='" + (artist ?? string.Empty) + "', track='" + (track ?? string.Empty) + "'.", ex);
            }
        }

        private void FireScrobble(PlaybackState state)
        {
            string artist;
            string track;
            string album;
            int duration;
            long timestamp;
            lock (state)
            {
                artist = state.Artist;
                track = state.TrackName;
                album = state.Album;
                duration = state.DurationSeconds;
                timestamp = state.StartedAtUnix > 0 ? state.StartedAtUnix : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            }

            _ = Task.Run(() => ScrobbleAsync(artist, track, album, duration, timestamp));
        }

        private async Task ScrobbleAsync(string artist, string track, string album, int durationSeconds, long timestamp)
        {
            try
            {
                var result = await TrySubmitScrobbleAsync(artist, track, album, durationSeconds, timestamp, CancellationToken.None).ConfigureAwait(false);
                if (result == ScrobbleSubmitResult.Success)
                {
                    // 网络恢复了：顺手把一个积压的补交轮次带上。
                    TriggerFlush();
                    return;
                }

                if (result == ScrobbleSubmitResult.Rejected)
                {
                    // 已播完但提交失败（常见于 Emby host 冷却期）：落盘等待补交。
                    var pending = new PendingScrobble
                    {
                        Artist = artist,
                        Track = track,
                        Album = album,
                        Timestamp = timestamp,
                        Duration = durationSeconds,
                        Attempts = 0,
                        AddedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    };
                    _pendingStore?.Add(pending);
                    _logger.Info(LogPrefix + "Scrobble queued for retry: artist=" + (artist ?? string.Empty) +
                                 ", track=" + (track ?? string.Empty) +
                                 ", timestamp=" + timestamp.ToString(CultureInfo.InvariantCulture) + ".");
                }
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Scrobble submission failed: artist='" + (artist ?? string.Empty) + "', track='" + (track ?? string.Empty) + "'.", ex);
            }
        }

        /// <summary>
        /// 按 v3.1 流程（别名表 → Apple 官方名 → 字形决策）处理后提交一条记录；
        /// 只有被 Last.fm 拒绝才值得进补交队列。
        /// </summary>
        private async Task<ScrobbleSubmitResult> TrySubmitScrobbleAsync(
            string artist,
            string track,
            string album,
            int durationSeconds,
            long timestamp,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(track))
            {
                return ScrobbleSubmitResult.Skipped;
            }

            var names = await ResolveNamesAsync(artist, album, track, cancellationToken).ConfigureAwait(false);
            var ok = await _client.ScrobbleAsync(names.Artist, names.Track, names.Album, timestamp, durationSeconds, cancellationToken).ConfigureAwait(false);
            if (ok)
            {
                _logger.Info(
                    LogPrefix + "Scrobbled: artist='" + names.Artist + "' (library: '" + (artist ?? string.Empty) +
                    "'), track='" + names.Track + "', album='" + (names.Album ?? string.Empty) +
                    "', duration=" + durationSeconds.ToString(CultureInfo.InvariantCulture) +
                    "s, timestamp=" + timestamp.ToString(CultureInfo.InvariantCulture) + ".");
                return ScrobbleSubmitResult.Success;
            }

            _logger.Error(LogPrefix + "Scrobble was not accepted by Last.fm: artist='" + names.Artist + "', track='" + names.Track + "'.");
            return ScrobbleSubmitResult.Rejected;
        }

        /// <summary>三个入口（启动、成功后、定时器）共用的补交触发，绝不抛出。</summary>
        private void TriggerFlush()
        {
            if (_disposed || _pendingStore == null)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await FlushPendingAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // FlushPendingAsync 内部已记录；这里只保证任务不把异常抛到线程池。
                }
            });
        }

        /// <summary>
        /// 补交一轮：按 timestamp 升序，单轮最多 20 条。成功即删除；
        /// 失败则 attempts+1 并停止本轮（说明网络还没恢复）。队列为空不发任何请求。
        /// </summary>
        public async Task FlushPendingAsync(CancellationToken cancellationToken)
        {
            if (_disposed || _pendingStore == null)
            {
                return;
            }

            // 并发补交无意义且会重复提交同一批记录：拿不到锁直接跳过本轮。
            if (!await _flushGate.WaitAsync(0).ConfigureAwait(false))
            {
                return;
            }

            try
            {
                var snapshot = _pendingStore.Snapshot();
                if (snapshot == null || snapshot.Count == 0)
                {
                    return;
                }

                var batch = new List<PendingScrobble>();
                foreach (var item in snapshot)
                {
                    if (item != null)
                    {
                        batch.Add(item);
                    }
                }

                batch.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
                var limit = Math.Min(batch.Count, FlushBatchSize);
                var succeeded = 0;

                for (var i = 0; i < limit; i++)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    var item = batch[i];
                    if (string.IsNullOrWhiteSpace(item.Track))
                    {
                        // 永远提交不了的记录，直接清掉。
                        _pendingStore.Remove(item);
                        continue;
                    }

                    ScrobbleSubmitResult result;
                    try
                    {
                        // 队列里存的是库内原名；重新走 v3.1 的别名/Apple/字形流程保持一致。
                        result = await TrySubmitScrobbleAsync(
                            item.Artist,
                            item.Track,
                            item.Album,
                            item.Duration,
                            item.Timestamp,
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.ErrorException(LogPrefix + "Pending scrobble re-submission threw: artist='" +
                                               (item.Artist ?? string.Empty) + "', track='" + (item.Track ?? string.Empty) + "'.", ex);
                        _pendingStore.UpdateAttempts(item, item.Attempts + 1);
                        break;
                    }

                    if (result == ScrobbleSubmitResult.Success)
                    {
                        _pendingStore.Remove(item);
                        succeeded++;
                        continue;
                    }

                    // 解析失败或被拒绝都算本轮失败：网络大概率还没恢复，停止等下一轮。
                    _pendingStore.UpdateAttempts(item, item.Attempts + 1);
                    _logger.Info(LogPrefix + "Pending scrobble retry failed (attempt " +
                                 (item.Attempts + 1).ToString(CultureInfo.InvariantCulture) + "): artist='" +
                                 (item.Artist ?? string.Empty) + "', track='" + (item.Track ?? string.Empty) +
                                 "', timestamp=" + item.Timestamp.ToString(CultureInfo.InvariantCulture) +
                                 "; stopping this round.");
                    break;
                }

                if (succeeded > 0)
                {
                    var remaining = _pendingStore.Snapshot();
                    _logger.Info(LogPrefix + "Pending scrobbles flushed: succeeded=" +
                                 succeeded.ToString(CultureInfo.InvariantCulture) + ", remaining=" +
                                 (remaining == null ? 0 : remaining.Count).ToString(CultureInfo.InvariantCulture) + ".");
                }
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Pending scrobble flush failed.", ex);
            }
            finally
            {
                _flushGate.Release();
            }
        }

        private enum ScrobbleSubmitResult
        {
            Success,
            Rejected,
            Skipped
        }

        private static string GetArtist(Audio item)
        {
            if (item.AlbumArtists != null)
            {
                foreach (var name in item.AlbumArtists)
                {
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        return name.Trim();
                    }
                }
            }

            if (item.Artists != null)
            {
                foreach (var name in item.Artists)
                {
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        return name.Trim();
                    }
                }
            }

            return null;
        }

        private static int GetDurationSeconds(Audio item)
        {
            var ticks = item.RunTimeTicks ?? 0;
            if (ticks <= 0)
            {
                return 0;
            }

            return (int)Math.Round(ticks / (double)TicksPerSecond);
        }

        private static double ToSeconds(long ticks)
        {
            return ticks <= 0 ? 0 : ticks / (double)TicksPerSecond;
        }

        private static string GetStateKey(PlaybackProgressEventArgs e, Audio item)
        {
            var sessionId = e.Session?.Id;
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                sessionId = e.DeviceId;
            }

            if (string.IsNullOrWhiteSpace(sessionId))
            {
                sessionId = e.PlaySessionId;
            }

            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return null;
            }

            return sessionId + "|" + item.Id.ToString("N", CultureInfo.InvariantCulture);
        }

        private static string GetSessionId(PlaybackProgressEventArgs e)
        {
            var sessionId = e?.Session?.Id;
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                sessionId = e?.DeviceId;
            }

            return string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
        }

        /// <summary>
        /// 反射读取事件参数上可能存在的暂停标记（属性名包含 "Paused" 的 bool），
        /// 不存在或读取失败时返回 false，绝不抛异常。
        /// </summary>
        private static bool TryGetPausedFlag(object args, out bool paused)
        {
            paused = false;
            if (args == null)
            {
                return false;
            }

            try
            {
                foreach (var property in args.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (property.PropertyType != typeof(bool) || property.GetIndexParameters().Length != 0)
                    {
                        continue;
                    }

                    if (property.Name.IndexOf("Paused", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    var value = property.GetValue(args, null);
                    if (value is bool flag)
                    {
                        paused = flag;
                        return true;
                    }
                }
            }
            catch
            {
                // 反射失败视为事件没有暂停标记。
            }

            return false;
        }

        private void RegisterPlaySession(PlaybackState state, string playSessionId)
        {
            if (state == null || string.IsNullOrWhiteSpace(playSessionId))
            {
                return;
            }

            _statesByPlaySession[playSessionId] = state;
        }

        /// <summary>PlaySessionId 形如 "&lt;clientId&gt;-&lt;itemId&gt;"，取出客户端部分。</summary>
        private static string GetPlaySessionClientPart(string playSessionId)
        {
            if (string.IsNullOrWhiteSpace(playSessionId))
            {
                return null;
            }

            var separator = playSessionId.LastIndexOf('-');
            return separator > 0 ? playSessionId.Substring(0, separator) : playSessionId;
        }

        /// <summary>
        /// 按 PlaySessionId 找状态：先精确匹配；再退化到「客户端前缀相同（且 itemId 相同时）」，
        /// 以兼容事件里只带客户端部分的情况。
        /// </summary>
        private PlaybackState FindStateByPlaySession(string playSessionId, string itemId)
        {
            if (string.IsNullOrWhiteSpace(playSessionId))
            {
                return null;
            }

            PlaybackState exact;
            if (_statesByPlaySession.TryGetValue(playSessionId, out exact) && exact != null)
            {
                return exact;
            }

            var clientPart = GetPlaySessionClientPart(playSessionId);
            PlaybackState best = null;
            foreach (var pair in _statesByPlaySession)
            {
                var candidate = pair.Value;
                if (candidate == null)
                {
                    continue;
                }

                if (!string.Equals(GetPlaySessionClientPart(pair.Key), clientPart, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(itemId)
                    && !string.Equals(candidate.ItemId, itemId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (best == null || candidate.LastUpdateUtc > best.LastUpdateUtc)
                {
                    best = candidate;
                }
            }

            return best;
        }

        private void RemoveFromPlaySessionIndex(PlaybackState state)
        {
            if (state == null)
            {
                return;
            }

            foreach (var pair in _statesByPlaySession)
            {
                if (ReferenceEquals(pair.Value, state))
                {
                    PlaybackState removed;
                    _statesByPlaySession.TryRemove(pair.Key, out removed);
                }
            }
        }

        private void PruneIfNeeded(DateTime now)
        {
            if (now - _lastPruneUtc < PruneInterval)
            {
                return;
            }

            _lastPruneUtc = now;
            var cutoff = now - StateLifetime;
            foreach (var pair in _states)
            {
                if (pair.Value.LastUpdateUtc < cutoff)
                {
                    PlaybackState removed;
                    if (_states.TryRemove(pair.Key, out removed))
                    {
                        RemoveFromPlaySessionIndex(removed);
                    }
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _sessionManager.PlaybackStart -= OnPlaybackStart;
            _sessionManager.PlaybackProgress -= OnPlaybackProgress;
            _sessionManager.PlaybackStopped -= OnPlaybackStopped;
            if (_pollTimer != null)
            {
                _pollTimer.Dispose();
                _pollTimer = null;
            }

            if (_flushStartTimer != null)
            {
                _flushStartTimer.Dispose();
                _flushStartTimer = null;
            }

            if (_flushTimer != null)
            {
                _flushTimer.Dispose();
                _flushTimer = null;
            }

            _states.Clear();
            _statesByPlaySession.Clear();
        }

        private sealed class PlaybackState
        {
            public double PositionSeconds;
            public int DurationSeconds;
            public long StartedAtUnix;
            public DateTime CreatedUtc;
            public DateTime LastUpdateUtc;
            public bool NowPlayingReported;
            public bool Scrobbled;
            public bool Paused;
            public string TrackName;
            public string Album;
            public string Artist;
            public string StateKey;
            public string SessionId;
            public string DeviceId;
            public string ItemId;
            public string PlaySessionId;
        }
    }
}
