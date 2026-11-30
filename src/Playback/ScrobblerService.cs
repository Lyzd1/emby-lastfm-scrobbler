using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugins.Lastfm.Lastfm;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using System.Linq;
using MediaBrowser.Model.Entities;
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

        private readonly ILogger _logger;
        private readonly ISessionManager _sessionManager;
        private readonly IUserDataManager _userDataManager;
        private readonly LastfmClient _client;
        private readonly ArtistResolver _resolver;
        private readonly Func<PluginConfiguration> _configuration;

        private readonly ConcurrentDictionary<string, string> _albumCache =
            new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<string, PlaybackState> _states =
            new ConcurrentDictionary<string, PlaybackState>(StringComparer.Ordinal);

        private DateTime _lastPruneUtc = DateTime.MinValue;
        private bool _disposed;
        private Timer _pollTimer;

        public ScrobblerService(
            ILogger logger,
            ISessionManager sessionManager,
            IUserDataManager userDataManager,
            LastfmClient client,
            ArtistResolver resolver,
            Func<PluginConfiguration> configuration)
        {
            _logger = logger;
            _sessionManager = sessionManager;
            _userDataManager = userDataManager;
            _client = client;
            _resolver = resolver;
            _configuration = configuration;

            // 唯一数据源：直接读 Emby 的播放状态（ISessionManager.Sessions）。
            // 不再订阅 PlaybackStart/Progress/Stopped 与 UserDataSaved —— 多条路径会导致重复上报。
            _logger.Info(LogPrefix + "Playback source: Emby session polling (every 10s).");

            _pollTimer = new Timer(_ => PollSessions(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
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
                var position = ToSeconds(e.PlaybackPositionTicks ?? 0);
                var duration = GetDurationSeconds(item);

                var state = _states.GetOrAdd(key, _ => new PlaybackState());
                bool reportNowPlaying;
                string artist;
                string track;
                string album;
                int durationSeconds;
                lock (state)
                {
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

                var config = _configuration();
                var now = DateTime.UtcNow;
                var position = ToSeconds(e.PlaybackPositionTicks ?? 0);
                var duration = GetDurationSeconds(item);

                var state = _states.GetOrAdd(key, _ => new PlaybackState());
                bool shouldScrobble = false;
                lock (state)
                {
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

                    state.LastUpdateUtc = now;
                    if (state.StartedAtUnix == 0)
                    {
                        state.StartedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (long)state.PositionSeconds;
                    }

                    if (config != null && config.EnableScrobbling && !state.Scrobbled && ReachedProgressThreshold(state, config))
                    {
                        state.Scrobbled = true;
                        shouldScrobble = true;
                    }
                }

                if (shouldScrobble)
                {
                    FireScrobble(state);
                }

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
                var position = ToSeconds(e.PlaybackPositionTicks ?? 0);
                var duration = GetDurationSeconds(item);

                var state = _states.GetOrAdd(key, _ => new PlaybackState());
                bool shouldScrobble = false;
                lock (state)
                {
                    if (e.PlayedToCompletion && duration > 0)
                    {
                        position = duration;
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

                    state.LastUpdateUtc = now;
                    if (state.StartedAtUnix == 0)
                    {
                        state.StartedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (long)state.PositionSeconds;
                    }

                    if (config != null && config.EnableScrobbling && !state.Scrobbled && ReachedStopThreshold(state, config))
                    {
                        state.Scrobbled = true;
                        shouldScrobble = true;
                    }
                }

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

        private bool ReachedProgressThreshold(PlaybackState state, PluginConfiguration config)
        {
            double threshold;
            if (state.DurationSeconds > 0)
            {
                threshold = Math.Min(ToPositive(config.ScrobbleAfterSeconds, 240), state.DurationSeconds * ToPercent(config.ScrobblePercent) / 100.0);
            }
            else
            {
                threshold = ToPositive(config.ScrobbleAfterSeconds, 240);
            }

            return state.PositionSeconds >= threshold;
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
                return state.PositionSeconds >= threshold;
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
        /// <summary>
        /// 选择专辑名：简繁两个候选里，**优先有封面的条目**，都有封面时取 playcount 更高的。
        /// 实测「天外來物」繁体条目听众 19446 但没有封面，简体「天外来物」8180 却有图 —— 必须按封面优先。
        /// </summary>
        private async Task<string> ResolveAlbumAsync(string album, ResolvedArtist artist, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(album) || artist == null || !artist.HasHan || !ChineseConverter.HasHan(album))
            {
                return album;
            }

            var cacheKey = artist.Name + "|" + album;
            string cached;
            if (_albumCache.TryGetValue(cacheKey, out cached))
            {
                return cached;
            }

            var candidates = new List<string>
            {
                ChineseConverter.ToTraditional(album),
                ChineseConverter.ToSimplified(album),
                album
            };

            string best = null;
            var bestHasImage = false;
            long bestPlays = -1;

            foreach (var candidate in candidates.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.Ordinal))
            {
                var info = await _client.GetAlbumInfoAsync(artist.Name, candidate, cancellationToken).ConfigureAwait(false);
                if (info == null)
                {
                    continue;
                }

                var hasImage = info.image != null && info.image.Any(i => !string.IsNullOrWhiteSpace(i.text));
                long plays;
                long.TryParse(info.playcount, out plays);

                if (best == null
                    || (hasImage && !bestHasImage)
                    || (hasImage == bestHasImage && plays > bestPlays))
                {
                    best = string.IsNullOrWhiteSpace(info.name) ? candidate : info.name;
                    bestHasImage = hasImage;
                    bestPlays = plays;
                }
            }

            var result = best ?? album;
            _albumCache[cacheKey] = result;
            _logger.Info(LogPrefix + "Album resolved: '" + album + "' -> '" + result + "' (hasImage=" + bestHasImage + ", playcount=" + bestPlays + ").");
            return result;
        }

        private static string AdaptText(string text, ResolvedArtist artist)
        {
            if (string.IsNullOrEmpty(text) || artist == null || !artist.HasHan || !ChineseConverter.HasHan(text))
            {
                return text;
            }

            return artist.IsTraditional ? ChineseConverter.ToTraditional(text) : ChineseConverter.ToSimplified(text);
        }


        /// <summary>
        /// 播放进度保存事件（Emby 4.9 实测更可靠）：PlaybackStart / PlaybackProgress / PlaybackStop
        /// 都会走到这里，用它驱动 now playing 与 scrobble。
        /// </summary>
        private void OnUserDataSaved(object sender, UserDataSaveEventArgs e)
        {
            try
            {
                var item = e?.Item as Audio;
                if (item == null)
                {
                    return;
                }

                var config = _configuration();
                if (config == null)
                {
                    return;
                }

                var position = ToSeconds(e.UserData?.PlaybackPositionTicks ?? 0);
                var duration = GetDurationSeconds(item);
                var key = (e.User?.Id.ToString("N") ?? "-") + "|" + item.Id.ToString("N", CultureInfo.InvariantCulture);
                var state = _states.GetOrAdd(key, _ => new PlaybackState());

                bool fireNowPlaying = false;
                bool fireScrobble = false;

                lock (state)
                {
                    state.LastUpdateUtc = DateTime.UtcNow;
                    state.PositionSeconds = position;
                    state.DurationSeconds = duration;
                    state.Artist = GetArtist(item);
                    state.TrackName = item.Name;
                    state.Album = item.Album;
                    if (state.StartedAtUnix <= 0)
                    {
                        state.StartedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    }

                    _logger.Info(LogPrefix + "UserDataSaved: item='" + (item.Name ?? string.Empty) + "', reason=" + e.SaveReason +
                                 ", position=" + position.ToString("0", CultureInfo.InvariantCulture) + "s/" +
                                 duration.ToString(CultureInfo.InvariantCulture) + "s.");

                    if (e.SaveReason == UserDataSaveReason.PlaybackStart
                        && config.EnableNowPlaying
                        && !state.NowPlayingReported)
                    {
                        state.NowPlayingReported = true;
                        fireNowPlaying = true;
                    }

                    if (!state.Scrobbled && config.EnableScrobbling)
                    {
                        bool reached;
                        if (e.SaveReason == UserDataSaveReason.PlaybackFinished)
                        {
                            reached = ReachedStopThreshold(state, config);
                        }
                        else
                        {
                            reached = ReachedProgressThreshold(state, config);
                        }

                        if (reached)
                        {
                            state.Scrobbled = true;
                            fireScrobble = true;
                        }
                    }
                }

                if (fireNowPlaying)
                {
                    var artist = state.Artist;
                    var track = state.TrackName;
                    var album = state.Album;
                    _ = Task.Run(() => ReportNowPlayingAsync(artist, track, album, duration));
                }

                if (fireScrobble)
                {
                    FireScrobble(state);
                }

                PruneIfNeeded(DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "UserDataSaved handling failed.", ex);
            }
        }


        /// <summary>
        /// 轮询当前会话的播放状态，作为事件缺失时的兜底路径。
        /// 只处理音频，进度达到阈值时提交 scrobble。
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
                        _ = Task.Run(() => ReportNowPlayingAsync(a, t, al, duration));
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

        private async Task ReportNowPlayingAsync(string artist, string track, string album, int durationSeconds)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(track))
                {
                    return;
                }

                var resolved = await _resolver.ResolveAsync(artist, CancellationToken.None).ConfigureAwait(false);
                if (resolved == null)
                {
                    _logger.Error(LogPrefix + "No Last.fm artist could be resolved for now playing: artist='" + (artist ?? string.Empty) + "', track='" + track + "'.");
                    return;
                }

                var finalTrack = AdaptText(track, resolved);
                var finalAlbum = await ResolveAlbumAsync(album, resolved, CancellationToken.None).ConfigureAwait(false);
                var ok = await _client.UpdateNowPlayingAsync(resolved.Name, finalTrack, finalAlbum, durationSeconds, CancellationToken.None).ConfigureAwait(false);
                if (ok)
                {
                    _logger.Info(
                        LogPrefix + "Now playing reported: artist='" + resolved.Name + "' (library: '" + (artist ?? string.Empty) +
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
                if (string.IsNullOrWhiteSpace(track))
                {
                    return;
                }

                var resolved = await _resolver.ResolveAsync(artist, CancellationToken.None).ConfigureAwait(false);
                if (resolved == null)
                {
                    _logger.Error(LogPrefix + "No Last.fm artist could be resolved; skipping scrobble: artist='" + (artist ?? string.Empty) + "', track='" + track + "'.");
                    return;
                }

                var finalTrack = AdaptText(track, resolved);
                var finalAlbum = await ResolveAlbumAsync(album, resolved, CancellationToken.None).ConfigureAwait(false);
                var ok = await _client.ScrobbleAsync(resolved.Name, finalTrack, finalAlbum, timestamp, durationSeconds, CancellationToken.None).ConfigureAwait(false);
                if (ok)
                {
                    _logger.Info(
                        LogPrefix + "Scrobbled: artist='" + resolved.Name + "' (library: '" + (artist ?? string.Empty) +
                        "', listeners: " + resolved.Listeners.ToString(CultureInfo.InvariantCulture) + "), track='" + finalTrack +
                        "', album='" + (finalAlbum ?? string.Empty) + "', duration=" + durationSeconds.ToString(CultureInfo.InvariantCulture) +
                        "s, timestamp=" + timestamp.ToString(CultureInfo.InvariantCulture) + ".");
                }
                else
                {
                    _logger.Error(LogPrefix + "Scrobble was not accepted by Last.fm: artist='" + resolved.Name + "', track='" + track + "'.");
                }
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Scrobble submission failed: artist='" + (artist ?? string.Empty) + "', track='" + (track ?? string.Empty) + "'.", ex);
            }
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
                    _states.TryRemove(pair.Key, out removed);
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
            // 事件订阅已移除，这里只清理轮询与状态。
            if (_pollTimer != null)
            {
                _pollTimer.Dispose();
                _pollTimer = null;
            }

            _states.Clear();
        }

        private sealed class PlaybackState
        {
            public double PositionSeconds;
            public int DurationSeconds;
            public long StartedAtUnix;
            public bool NowPlayingReported;
            public bool Scrobbled;
            public DateTime LastUpdateUtc;
            public string TrackName;
            public string Album;
            public string Artist;
        }
    }
}
