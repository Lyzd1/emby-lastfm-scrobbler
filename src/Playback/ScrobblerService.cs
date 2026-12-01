using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugins.Lastfm.Lastfm;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using System.Linq;
using System.Reflection;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;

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
        private readonly ArtistResolver _resolver;
        private readonly Func<PluginConfiguration> _configuration;
        private readonly Func<string, string, string, string, bool> _onAliasConfirmed;
        private readonly ILibraryManager _libraryManager;
        private readonly PendingScrobbleStore _pendingStore;
        private readonly SemaphoreSlim _flushGate = new SemaphoreSlim(1, 1);

        private readonly IJsonSerializer _jsonSerializer;
        private readonly string _scriptCachePath;
        private readonly Dictionary<string, ArtistScriptDecision> _artistScript =
            new Dictionary<string, ArtistScriptDecision>(StringComparer.Ordinal);
        private readonly object _scriptLock = new object();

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
            ArtistResolver resolver,
            Func<PluginConfiguration> configuration,
            IApplicationPaths applicationPaths,
            IJsonSerializer jsonSerializer,
            ILibraryManager libraryManager,
            PendingScrobbleStore pendingStore,
            Func<string, string, string, string, bool> onAliasConfirmed = null)
        {
            _jsonSerializer = jsonSerializer;
            _scriptCachePath = Path.Combine(applicationPaths.PluginConfigurationsPath, "EmbyLastfmArtistScript.json");
            LoadScriptCache();
            _logger = logger;
            _sessionManager = sessionManager;
            _userDataManager = userDataManager;
            _client = client;
            _resolver = resolver;
            _configuration = configuration;
            _onAliasConfirmed = onAliasConfirmed;
            _libraryManager = libraryManager;
            _pendingStore = pendingStore;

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
                string mbid;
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
                    var itemMbid = GetMusicBrainzArtistId(item);
                    if (itemMbid != null)
                    {
                        state.MusicBrainzArtistId = itemMbid;
                    }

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
                    mbid = state.MusicBrainzArtistId;
                    durationSeconds = state.DurationSeconds;
                }

                RegisterPlaySession(state, e.PlaySessionId);

                if (reportNowPlaying)
                {
                    _ = Task.Run(() => ReportNowPlayingAsync(artist, track, album, durationSeconds, mbid));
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

                    var itemMbid = GetMusicBrainzArtistId(item);
                    if (itemMbid != null)
                    {
                        state.MusicBrainzArtistId = itemMbid;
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

                        var itemMbid = GetMusicBrainzArtistId(item);
                        if (itemMbid != null)
                        {
                            state.MusicBrainzArtistId = itemMbid;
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
        /// 专辑名与曲名跟随艺术家字形：繁体艺术家→转繁体，简体艺术家→转简体；
        /// 艺术家名不含汉字（如 Yuuri / IU）时原样返回。
        /// </summary>
        private void PollSessions()
        {
            try
            {
                if (_disposed)
                {
                    return;
                }

                var config = _configuration();
                var sessions = _sessionManager?.Sessions;
                if (config == null || sessions == null)
                {
                    return;
                }

                var active = new HashSet<string>(StringComparer.Ordinal);

                foreach (var session in sessions)
                {
                    var dto = session?.NowPlayingItem;
                    if (dto == null || !string.Equals(dto.MediaType, "Audio", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var key = (session.Id ?? "-") + "|" + (dto.Id ?? "-");
                    active.Add(key);

                    var position = ToSeconds(session.PlayState != null ? session.PlayState.PositionTicks ?? 0 : 0);
                    var duration = (int)Math.Round((dto.RunTimeTicks ?? 0) / (double)TicksPerSecond);
                    var artist = FirstNonEmpty(dto.AlbumArtist, dto.Artists != null && dto.Artists.Length > 0 ? dto.Artists[0] : null);

                    var state = _states.GetOrAdd(key, _ => new PlaybackState());
                    bool fireNowPlaying = false;
                    bool fireScrobble = false;

                    lock (state)
                    {
                        // 同一首歌从头重播：位置明显回退时重置上报状态，允许再记一次。
                        if (state.PositionSeconds > 10 && position < 10)
                        {
                            state.Scrobbled = false;
                            state.NowPlayingReported = false;
                            state.StartedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        }

                        state.LastUpdateUtc = DateTime.UtcNow;
                        state.PositionSeconds = position;
                        state.DurationSeconds = duration;
                        state.Artist = artist;
                        state.TrackName = dto.Name;
                        state.Album = dto.Album;
                        if (state.StartedAtUnix <= 0)
                        {
                            state.StartedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        }

                        if (config.EnableNowPlaying && !state.NowPlayingReported)
                        {
                            state.NowPlayingReported = true;
                            fireNowPlaying = true;
                            _logger.Info(LogPrefix + "Poll detected playback start: item='" + (dto.Name ?? string.Empty) +
                                         "', artist='" + (artist ?? string.Empty) + "', position=" +
                                         position.ToString("0", CultureInfo.InvariantCulture) + "s/" + duration.ToString(CultureInfo.InvariantCulture) + "s.");
                        }

                        // 只在播放结束（会话不再上报该曲目）时记录；
                        // 播到一半暂停/切走不落记录，符合“听完一首才算”的预期。
                    }

                    if (fireNowPlaying)
                    {
                        var a = state.Artist;
                        var t = state.TrackName;
                        var al = state.Album;
                        var mb = state.MusicBrainzArtistId;
                        _ = Task.Run(() => ReportNowPlayingAsync(a, t, al, duration, mb));
                    }

                    if (fireScrobble)
                    {
                        FireScrobble(state);
                    }
                }

                // 播放结束（会话不再上报该曲目）：用最后上报的位置判断是否 scrobble。
                foreach (var pair in _states)
                {
                    if (active.Contains(pair.Key))
                    {
                        continue;
                    }

                    var state = pair.Value;
                    if (state.LastUpdateUtc < DateTime.UtcNow.AddMinutes(-10))
                    {
                        continue;
                    }

                    var fire = false;
                    lock (state)
                    {
                        if (!state.Scrobbled && state.StartedAtUnix > 0 && config.EnableScrobbling && ReachedStopThreshold(state, config))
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

                PruneIfNeeded(DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Session polling failed.", ex);
            }
        }


        private static string FirstNonEmpty(params string[] values)
        {
            if (values == null)
            {
                return null;
            }

            foreach (var value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }

            return null;
        }


        /// <summary>
        /// 字形决定（按艺术家固化）：
        /// 0) 艺术家名不含汉字、或含假名 → 原样提交，不做简繁转换；
        /// 1) 强制字形表最高优先级；
        /// 2) 按候选链（Order 后的 Alternatives）逐个用「候选名 + 对应字形专辑」探测封面，
        ///    命中即锁定该候选的艺术家名与字形，并缓存；
        /// 3) 所有候选都没有封面 → 默认繁体。
        /// 拉丁艺术家完全不会走到简繁转换/专辑探测。
        /// </summary>
        private async Task<ArtistScriptDecision> ResolveDecisionAsync(
            string libraryArtist,
            ResolvedArtist resolved,
            string album,
            CancellationToken cancellationToken)
        {
            var fallback = new ArtistScriptDecision
            {
                // "n" = 不转换：艺术家无汉字（日文/拉丁等）时不应套用中文简繁表，
                // 否则日文新字体（遥）会被转成旧字体（遙），落到 Last.fm 上没有封面的空词条。
                Script = "n",
                ArtistName = resolved != null ? resolved.Name : libraryArtist,
                Reason = "passthrough"
            };

            if (resolved == null || !resolved.HasHan)
            {
                return fallback;
            }

            if (ChineseConverter.HasKana(resolved.Name))
            {
                return fallback;
            }

            var key = string.IsNullOrWhiteSpace(libraryArtist) ? resolved.Name : libraryArtist.Trim();

            lock (_scriptLock)
            {
                ArtistScriptDecision cached;
                if (_artistScript.TryGetValue(key, out cached) && cached != null)
                {
                    // 旧缓存里的艺术家名可能和字形不一致（如艺术家繁体、专辑简体），统一到同一字形。
                    var alignedCached = AlignArtistName(cached, resolved.Name, resolved.Alternatives);
                    NotifyScriptDecided(key, resolved.Name, alignedCached, resolved.AllowPermanentAlias);
                    return alignedCached;
                }
            }

            var choice = await ArtistScriptPlanner.PlanAsync(
                resolved.Name,
                album,
                resolved.Alternatives,
                resolved.HighConfidence,
                (artist, albumForm) => HasAlbumCoverAsync(artist, albumForm, cancellationToken)).ConfigureAwait(false);

            var decision = new ArtistScriptDecision
            {
                Script = choice.Script,
                ArtistName = choice.ArtistName,
                Reason = choice.Reason
            };

            decision = AlignArtistName(decision, resolved.Name, resolved.Alternatives);
            NotifyScriptDecided(key, resolved.Name, decision, resolved.AllowPermanentAlias);

            lock (_scriptLock)
            {
                _artistScript[key] = decision;
                SaveScriptCache();
            }

            var source = choice.CandidateIndex >= 0
                ? "candidate[" + choice.CandidateIndex.ToString(CultureInfo.InvariantCulture) + "]"
                : "default";
            _logger.Info(LogPrefix + "Script decided for '" + key + "': " +
                         ArtistScriptPlanner.ScriptLabel(decision.Script) +
                         " (submit artist='" + decision.ArtistName + "', album sample='" + (album ?? string.Empty) +
                         "', source=" + source + ").");

            return decision;
        }

        /// <summary>探测专辑封面；Last.fm 调用失败由客户端吞掉并返回 null，等同无封面。</summary>
        private async Task<bool> HasAlbumCoverAsync(string artist, string albumForm, CancellationToken cancellationToken)
        {
            var info = await _client.GetAlbumInfoAsync(artist, albumForm, cancellationToken).ConfigureAwait(false);
            return HasImage(info);
        }

        /// <summary>
        /// 让艺术家名与字形决定保持一致：决定为简体就把艺术家名转简体，
        /// 为繁体就转繁体，避免出现「艺术家繁体 + 专辑简体」这种混搭。
        /// </summary>
        private static ArtistScriptDecision AlignArtistName(
            ArtistScriptDecision decision,
            string resolvedName,
            IReadOnlyList<ArtistProbe> known)
        {
            if (decision == null || string.IsNullOrEmpty(resolvedName))
            {
                return decision;
            }

            if (decision.Script != "s" && decision.Script != "t")
            {
                return decision;
            }

            var aligned = ApplyScript(resolvedName, decision.Script);
            if (string.Equals(aligned, decision.ArtistName, StringComparison.Ordinal))
            {
                return decision;
            }

            // 单字简繁表会把名字转坏（里→裏，優里→優裏），转出来的名字如果不在
            // 已知候选里，说明 Last.fm 上并不存在，必须保留原名。
            if (!IsKnownName(aligned, known))
            {
                return decision;
            }

            return new ArtistScriptDecision { Script = decision.Script, ArtistName = aligned, Reason = decision.Reason };
        }

        private static bool IsKnownName(string name, IReadOnlyList<ArtistProbe> known)
        {
            if (known == null || known.Count == 0)
            {
                return false;
            }

            for (var i = 0; i < known.Count; i++)
            {
                var probe = known[i];
                if (probe != null && string.Equals(probe.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 解析不可用时的兜底：艺术家、专辑、曲名全部按库内原样提交，不做任何转换。
        /// 目的是「宁可不规范化，也不丢记录」。
        /// </summary>
        private ArtistScriptDecision FallbackDecision(string artist, string track, string context)
        {
            _logger.Info(LogPrefix + "Artist resolution unavailable; submitting library names as-is (" + context +
                         "): artist='" + (artist ?? string.Empty) + "', track='" + (track ?? string.Empty) + "'.");
            return new ArtistScriptDecision
            {
                Script = "n",
                ArtistName = string.IsNullOrWhiteSpace(artist) ? string.Empty : artist.Trim(),
                Reason = "fallback:unresolved"
            };
        }

        /// <summary>
        /// 字形决定后（已经过专辑封面验证，或「全无封面 → 同语种繁体」兜底）才写永久别名表，
        /// 让表里存的就是最终提交名（薛之謙 → 薛之谦）。
        /// <paramref name="allowAliasWrite"/> 为 false 时（手工别名 / 临时别名命中 /
        /// MB 不可用临时结论）绝不提升进永久表。
        /// </summary>
        private void NotifyScriptDecided(
            string libraryArtist,
            string resolvedName,
            ArtistScriptDecision decision,
            bool allowAliasWrite)
        {
            if (!allowAliasWrite || _onAliasConfirmed == null || decision == null ||
                string.IsNullOrWhiteSpace(decision.ArtistName))
            {
                return;
            }

            try
            {
                var written = _onAliasConfirmed(
                    libraryArtist,
                    resolvedName,
                    decision.ArtistName,
                    decision.Reason ?? "unknown");
                if (written)
                {
                    _logger.Info(LogPrefix + "Resolve '" + (libraryArtist ?? string.Empty) + "' -> '" +
                                 decision.ArtistName + "' cover ok " +
                                 "[alias written, reason=" + (decision.Reason ?? "unknown") + "].");
                }
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Alias write after cover verification failed for '" +
                                       (libraryArtist ?? string.Empty) + "'.", ex);
            }
        }


        private static bool HasImage(LastfmAlbumInfo info)
        {
            return info != null && info.image != null && info.image.Any(i => !string.IsNullOrWhiteSpace(i.text));
        }

        private void LoadScriptCache()
        {
            try
            {
                if (!File.Exists(_scriptCachePath))
                {
                    return;
                }

                var json = File.ReadAllText(_scriptCachePath);
                var loaded = _jsonSerializer.DeserializeFromString<Dictionary<string, ArtistScriptDecision>>(json);
                if (loaded == null)
                {
                    return;
                }

                lock (_scriptLock)
                {
                    foreach (var pair in loaded)
                    {
                        if (pair.Value != null)
                        {
                            _artistScript[pair.Key] = pair.Value;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Failed to load artist script cache.", ex);
            }
        }

        private void SaveScriptCache()
        {
            try
            {
                File.WriteAllText(_scriptCachePath, _jsonSerializer.SerializeToString(_artistScript));
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Failed to save artist script cache.", ex);
            }
        }

        private static string ApplyScript(string text, string script)
        {
            // "n"：该艺术家/该曲目按原样提交；含假名即日文，同样不套中文简繁表。
            return ArtistScriptPlanner.ApplyScript(text, script);
        }

        private async Task ReportNowPlayingAsync(string artist, string track, string album, int durationSeconds, string mbid)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(track))
                {
                    return;
                }

                var resolved = await _resolver.ResolveAsync(artist, CancellationToken.None, mbid).ConfigureAwait(false);
                var decision = resolved != null
                    ? await ResolveDecisionAsync(artist, resolved, album, CancellationToken.None).ConfigureAwait(false)
                    : FallbackDecision(artist, track, "now playing");
                var finalArtist = decision.ArtistName;
                var finalTrack = ApplyScript(track, decision.Script);
                var finalAlbum = ApplyScript(album, decision.Script);
                var ok = await _client.UpdateNowPlayingAsync(finalArtist, finalTrack, finalAlbum, durationSeconds, CancellationToken.None).ConfigureAwait(false);
                if (ok)
                {
                    _logger.Info(
                        LogPrefix + "Now playing reported: artist='" + finalArtist + "' (library: '" + (artist ?? string.Empty) +
                        "', listeners: " + resolved.Listeners.ToString(CultureInfo.InvariantCulture) + "), track='" + finalTrack +
                        "', album='" + (finalAlbum ?? string.Empty) + "', duration=" + durationSeconds.ToString(CultureInfo.InvariantCulture) + "s.");
                }
                else
                {
                    _logger.Error(LogPrefix + "Now playing was not accepted by Last.fm: artist='" + resolved.Name + "', track='" + track + "'.");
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
            string mbid;
            lock (state)
            {
                artist = state.Artist;
                track = state.TrackName;
                album = state.Album;
                duration = state.DurationSeconds;
                timestamp = state.StartedAtUnix > 0 ? state.StartedAtUnix : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                mbid = state.MusicBrainzArtistId;
            }

            _ = Task.Run(() => ScrobbleAsync(artist, track, album, duration, timestamp, mbid));
        }

        private async Task ScrobbleAsync(string artist, string track, string album, int durationSeconds, long timestamp, string mbid)
        {
            try
            {
                var result = await TrySubmitScrobbleAsync(artist, track, album, durationSeconds, timestamp, mbid, CancellationToken.None).ConfigureAwait(false);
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
        /// 解析艺术家/字形后提交一条记录。不吞异常（由调用方包裹），
        /// 但把「解析不到 / Last.fm 拒绝」区分开：只有被拒绝才值得进补交队列。
        /// </summary>
        private async Task<ScrobbleSubmitResult> TrySubmitScrobbleAsync(
            string artist,
            string track,
            string album,
            int durationSeconds,
            long timestamp,
            string mbid,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(track))
            {
                return ScrobbleSubmitResult.Skipped;
            }

            var resolved = await _resolver.ResolveAsync(artist, cancellationToken, mbid).ConfigureAwait(false);
            // 解析失败（网络不可用、读接口被限）不能丢记录：退回用库内原名原样提交。
            var decision = resolved != null
                ? await ResolveDecisionAsync(artist, resolved, album, cancellationToken).ConfigureAwait(false)
                : FallbackDecision(artist, track, "scrobble");
            var finalArtist = decision.ArtistName;
            var finalTrack = ApplyScript(track, decision.Script);
            var finalAlbum = ApplyScript(album, decision.Script);
            var ok = await _client.ScrobbleAsync(finalArtist, finalTrack, finalAlbum, timestamp, durationSeconds, cancellationToken).ConfigureAwait(false);
            if (ok)
            {
                _logger.Info(
                    LogPrefix + "Scrobbled: artist='" + finalArtist + "' (library: '" + (artist ?? string.Empty) +
                    "', listeners: " + resolved.Listeners.ToString(CultureInfo.InvariantCulture) + "), track='" + finalTrack +
                    "', album='" + (finalAlbum ?? string.Empty) + "', duration=" + durationSeconds.ToString(CultureInfo.InvariantCulture) +
                    "s, timestamp=" + timestamp.ToString(CultureInfo.InvariantCulture) + ".");
                return ScrobbleSubmitResult.Success;
            }

            _logger.Error(LogPrefix + "Scrobble was not accepted by Last.fm: artist='" + resolved.Name + "', track='" + track + "'.");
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
                        // 队列里存的是库内原名；重新走解析/字形流程保持一致。
                        result = await TrySubmitScrobbleAsync(
                            item.Artist,
                            item.Track,
                            item.Album,
                            item.Duration,
                            item.Timestamp,
                            null,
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

        private static readonly string[] MusicBrainzArtistKeys =
        {
            "MusicBrainzArtist",
            "MusicBrainzAlbumArtist",
            "MusicBrainzArtistId"
        };

        /// <summary>
        /// 从 Audio item 的 ProviderIds 取 MusicBrainz artist id。
        /// 拿不到就返回 null，交由 ArtistResolver 走「无 mbid 模式」，不影响上报。
        /// </summary>
        private string GetMusicBrainzArtistId(Audio item)
        {
            try
            {
                var fromItem = GetMusicBrainzArtistIdFromItem(item);
                if (!string.IsNullOrWhiteSpace(fromItem))
                {
                    return fromItem;
                }

                // 曲目对象的 ProviderIds 往往是空的（MBID 落在 MusicArtist 实体上），
                // 因此再按专辑艺术家名去艺术家实体里取一次。
                return GetMusicBrainzArtistIdFromArtistEntity(item);
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Failed to resolve MusicBrainz artist id.", ex);
                return null;
            }
        }

        private string GetMusicBrainzArtistIdFromArtistEntity(Audio item)
        {
            if (_libraryManager == null || item == null)
            {
                return null;
            }

            var names = new List<string>();
            if (item.AlbumArtists != null)
            {
                names.AddRange(item.AlbumArtists);
            }

            if (item.Artists != null)
            {
                names.AddRange(item.Artists);
            }

            foreach (var name in names)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var wanted = name.Trim();
                var query = new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { "MusicArtist" },
                    Recursive = true,
                    SearchTerm = wanted
                };

                var artist = _libraryManager.GetItemList(query)
                    .FirstOrDefault(i => i != null && string.Equals(i.Name, wanted, StringComparison.OrdinalIgnoreCase));
                var mbid = artist != null ? GetMusicBrainzArtistIdFromIds(artist.ProviderIds) : null;
                if (!string.IsNullOrWhiteSpace(mbid))
                {
                    return mbid;
                }
            }

            return null;
        }

        private static string GetMusicBrainzArtistIdFromItem(Audio item)
        {
            return GetMusicBrainzArtistIdFromIds(item?.ProviderIds);
        }

        private static string GetMusicBrainzArtistIdFromIds(IDictionary<string, string> ids)
        {
            try
            {
                if (ids == null || ids.Count == 0)
                {
                    return null;
                }

                foreach (var key in MusicBrainzArtistKeys)
                {
                    string value;
                    if (ids.TryGetValue(key, out value) && !string.IsNullOrWhiteSpace(value))
                    {
                        return value.Trim();
                    }
                }

                // Emby 不同导入器的大小写可能不一致，再按不区分大小写兜底一次。
                foreach (var pair in ids)
                {
                    if (pair.Key != null
                        && pair.Key.IndexOf("musicbrainzartist", StringComparison.OrdinalIgnoreCase) >= 0
                        && !string.IsNullOrWhiteSpace(pair.Value))
                    {
                        return pair.Value.Trim();
                    }
                }
            }
            catch
            {
                // 反射/字典异常一律视为拿不到 mbid。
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
            public string MusicBrainzArtistId;
        }
    }

    /// <summary>
    /// 某位艺术家最终采用的字形与提交名：Script="t" 繁体 / "s" 简体 / "n" 原样不转换。
    /// </summary>
    public sealed class ArtistScriptDecision
    {
        public string Script { get; set; }

        public string ArtistName { get; set; }

        /// <summary>
        /// 决定来源（如 "candidate:繁体" / "default:t" / "override:s"）。
        /// 老缓存没有该字段时为 null，不影响读取。
        /// </summary>
        public string Reason { get; set; }
    }
}
