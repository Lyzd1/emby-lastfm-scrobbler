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

        private readonly ILogger _logger;
        private readonly ISessionManager _sessionManager;
        private readonly IUserDataManager _userDataManager;
        private readonly LastfmClient _client;
        private readonly ArtistResolver _resolver;
        private readonly Func<PluginConfiguration> _configuration;

        private readonly IJsonSerializer _jsonSerializer;
        private readonly string _scriptCachePath;
        private readonly Dictionary<string, ArtistScriptDecision> _artistScript =
            new Dictionary<string, ArtistScriptDecision>(StringComparer.Ordinal);
        private readonly object _scriptLock = new object();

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
            Func<PluginConfiguration> configuration,
            IApplicationPaths applicationPaths,
            IJsonSerializer jsonSerializer)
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

            // Emby 原生播放事件（实测可触发：PlaybackStart/Progress/Stopped）。
            // 单一路径 + 统一状态键，避免重复上报；不再使用定时轮询。
            _sessionManager.PlaybackStart += OnPlaybackStart;
            _sessionManager.PlaybackProgress += OnPlaybackProgress;
            _sessionManager.PlaybackStopped += OnPlaybackStopped;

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

                    // 进度事件只更新位置，不提交记录；是否「听完」由 PlaybackStopped 判定。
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


        /// <summary>
        /// 字形决定（按艺术家固化）：
        /// 1) 首次遇到该艺术家：先看繁体（艺术家+专辑）有没有封面；
        /// 2) 没有则看简体（艺术家+专辑）有没有封面；
        /// 3) 有封面的那一套整组采用——艺术家名、专辑名、曲名全用它，并缓存；
        /// 4) 都没有封面则仍用繁体。
        /// </summary>
        private async Task<ArtistScriptDecision> ResolveDecisionAsync(
            string libraryArtist,
            ResolvedArtist resolved,
            string album,
            CancellationToken cancellationToken)
        {
            var fallback = new ArtistScriptDecision
            {
                Script = "t",
                ArtistName = resolved != null ? resolved.Name : libraryArtist
            };

            if (resolved == null || !resolved.HasHan)
            {
                return fallback;
            }

            var key = string.IsNullOrWhiteSpace(libraryArtist) ? resolved.Name : libraryArtist.Trim();

            // 强制字形表优先于自动判断（自动判断只看当次播放的那张专辑）。
            var forced = FindScriptOverride(key);
            if (forced == "s")
            {
                return new ArtistScriptDecision { Script = "s", ArtistName = ChineseConverter.ToSimplified(resolved.Name) };
            }

            if (forced == "t")
            {
                return new ArtistScriptDecision { Script = "t", ArtistName = resolved.Name };
            }

            lock (_scriptLock)
            {
                ArtistScriptDecision cached;
                if (_artistScript.TryGetValue(key, out cached) && cached != null)
                {
                    return cached;
                }
            }

            if (string.IsNullOrWhiteSpace(album) || !ChineseConverter.HasHan(album))
            {
                return fallback;
            }

            var traditionalArtist = resolved.Name;
            var traditionalAlbum = ChineseConverter.ToTraditional(album);
            var traditionalInfo = await _client.GetAlbumInfoAsync(traditionalArtist, traditionalAlbum, cancellationToken).ConfigureAwait(false);

            ArtistScriptDecision decision;

            if (HasImage(traditionalInfo))
            {
                decision = new ArtistScriptDecision { Script = "t", ArtistName = traditionalArtist };
            }
            else
            {
                var simplifiedArtist = ChineseConverter.ToSimplified(traditionalArtist);
                var simplifiedAlbum = ChineseConverter.ToSimplified(album);
                var simplifiedInfo = await _client.GetAlbumInfoAsync(simplifiedArtist, simplifiedAlbum, cancellationToken).ConfigureAwait(false);

                decision = HasImage(simplifiedInfo)
                    ? new ArtistScriptDecision { Script = "s", ArtistName = simplifiedArtist }
                    : new ArtistScriptDecision { Script = "t", ArtistName = traditionalArtist };
            }

            lock (_scriptLock)
            {
                _artistScript[key] = decision;
                SaveScriptCache();
            }

            _logger.Info(LogPrefix + "Script decided for artist '" + key + "': " +
                         (decision.Script == "s" ? "简体" : "繁体") +
                         " (submit as '" + decision.ArtistName + "', album sample='" + album + "').");

            return decision;
        }

        /// <summary>解析「强制字形表」：每行 "艺术家=简体|繁体|s|t"。</summary>
        private string FindScriptOverride(string artist)
        {
            var text = _configuration()?.ScriptOverrides;
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.Trim();
                var separator = line.IndexOf('=');
                if (separator <= 0)
                {
                    continue;
                }

                var name = line.Substring(0, separator).Trim();
                var value = line.Substring(separator + 1).Trim();
                if (!string.Equals(name, artist, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (value == "简体" || string.Equals(value, "s", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(value, "simplified", StringComparison.OrdinalIgnoreCase))
                {
                    return "s";
                }

                if (value == "繁体" || string.Equals(value, "t", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(value, "traditional", StringComparison.OrdinalIgnoreCase))
                {
                    return "t";
                }
            }

            return null;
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
            if (string.IsNullOrEmpty(text) || !ChineseConverter.HasHan(text))
            {
                return text;
            }

            return script == "s" ? ChineseConverter.ToSimplified(text) : ChineseConverter.ToTraditional(text);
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

                var decision = await ResolveDecisionAsync(artist, resolved, album, CancellationToken.None).ConfigureAwait(false);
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

                var decision = await ResolveDecisionAsync(artist, resolved, album, CancellationToken.None).ConfigureAwait(false);
                var finalArtist = decision.ArtistName;
                var finalTrack = ApplyScript(track, decision.Script);
                var finalAlbum = ApplyScript(album, decision.Script);
                var ok = await _client.ScrobbleAsync(finalArtist, finalTrack, finalAlbum, timestamp, durationSeconds, CancellationToken.None).ConfigureAwait(false);
                if (ok)
                {
                    _logger.Info(
                        LogPrefix + "Scrobbled: artist='" + finalArtist + "' (library: '" + (artist ?? string.Empty) +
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
            _sessionManager.PlaybackStart -= OnPlaybackStart;
            _sessionManager.PlaybackProgress -= OnPlaybackProgress;
            _sessionManager.PlaybackStopped -= OnPlaybackStopped;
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

    /// <summary>
    /// 某位艺术家最终采用的字形与提交名：Script="t" 繁体 / "s" 简体。
    /// </summary>
    public sealed class ArtistScriptDecision
    {
        public string Script { get; set; }

        public string ArtistName { get; set; }
    }
}
