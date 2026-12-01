using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;

namespace Emby.Plugins.Lastfm.Lastfm
{
    /// <summary>
    /// Thin Last.fm 2.0 web service client. All failures are logged and
    /// swallowed so that playback is never interrupted.
    /// </summary>
    internal sealed class LastfmClient
    {
        private const string ApiBaseUrl = "https://ws.audioscrobbler.com/2.0/";
        private const int TimeoutMs = 15000;
        private const int MaxAttempts = 3;
        private const string LogPrefix = "[LastFM] ";

        private readonly IHttpClient _httpClient;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly ILogger _logger;
        private readonly Func<PluginConfiguration> _configuration;

        public LastfmClient(IHttpClient httpClient, IJsonSerializer jsonSerializer, ILogger logger, Func<PluginConfiguration> configuration)
        {
            _httpClient = httpClient;
            _jsonSerializer = jsonSerializer;
            _logger = logger;
            _configuration = configuration;
        }

        public async Task<LastfmArtistInfo> GetArtistInfoAsync(string artist, CancellationToken cancellationToken, bool autocorrect = true)
        {
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["artist"] = artist,
                ["autocorrect"] = autocorrect ? "1" : "0"
            };

            var response = await SendReadAsync("artist.getinfo", parameters, cancellationToken).ConfigureAwait(false);
            return response?.artist;
        }

        public async Task<LastfmAlbumInfo> GetAlbumInfoAsync(string artist, string album, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(album))
            {
                return null;
            }

            var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["artist"] = artist,
                ["album"] = album
            };

            var response = await SendReadAsync("album.getinfo", parameters, cancellationToken).ConfigureAwait(false);
            return response?.album;
        }

        public async Task<LastfmArtistSearchItem[]> SearchArtistsAsync(string artist, int limit, CancellationToken cancellationToken)
        {
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["artist"] = artist,
                ["limit"] = limit.ToString(CultureInfo.InvariantCulture)
            };

            var response = await SendReadAsync("artist.search", parameters, cancellationToken).ConfigureAwait(false);
            var matches = response?.results?.artistmatches?.artist;
            return matches ?? Array.Empty<LastfmArtistSearchItem>();
        }

        public Task<bool> UpdateNowPlayingAsync(string artist, string track, string album, int durationSeconds, CancellationToken cancellationToken)
        {
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["artist"] = artist,
                ["track"] = track
            };

            if (!string.IsNullOrWhiteSpace(album))
            {
                parameters["album"] = album;
            }

            if (durationSeconds > 0)
            {
                parameters["duration"] = durationSeconds.ToString(CultureInfo.InvariantCulture);
            }

            return SendWriteAsync("track.updateNowPlaying", parameters, cancellationToken);
        }

        public Task<bool> ScrobbleAsync(string artist, string track, string album, long timestamp, int durationSeconds, CancellationToken cancellationToken)
        {
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["artist"] = artist,
                ["track"] = track,
                ["timestamp"] = timestamp.ToString(CultureInfo.InvariantCulture)
            };

            if (!string.IsNullOrWhiteSpace(album))
            {
                parameters["album"] = album;
            }

            if (durationSeconds > 0)
            {
                parameters["duration"] = durationSeconds.ToString(CultureInfo.InvariantCulture);
            }

            return SendWriteAsync("track.scrobble", parameters, cancellationToken);
        }

        private async Task<LastfmApiResponse> SendReadAsync(string method, IDictionary<string, string> parameters, CancellationToken cancellationToken)
        {
            var config = _configuration();
            if (config == null || string.IsNullOrWhiteSpace(config.ApiKey))
            {
                _logger.Error(LogPrefix + "Last.fm API key is not configured; skipping " + method + ".");
                return null;
            }

            var query = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("method", method),
                new KeyValuePair<string, string>("api_key", config.ApiKey),
                new KeyValuePair<string, string>("format", "json")
            };
            query.AddRange(parameters.Select(p => new KeyValuePair<string, string>(p.Key, p.Value)));

            var url = ApiBaseUrl + "?" + string.Join("&", query.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value ?? string.Empty)));

            var options = new HttpRequestOptions
            {
                Url = url,
                TimeoutMs = TimeoutMs,
                CancellationToken = cancellationToken,
                EnableHttpCompression = true,
                LogErrors = false,
                LogRequest = false
            };

            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                try
                {
                    using (var response = await _httpClient.SendAsync(options, "GET").ConfigureAwait(false))
                    {
                        var body = await ReadBodyAsync(response).ConfigureAwait(false);
                        // API 层错误（返回 error 字段）不重试，直接返回 null。
                        return InterpretResponse(response, body, method);
                    }
                }
                catch (OperationCanceledException)
                {
                    _logger.Debug(LogPrefix + method + " was cancelled.");
                    return null;
                }
                catch (Exception ex)
                {
                    if (attempt >= MaxAttempts || cancellationToken.IsCancellationRequested)
                    {
                        _logger.ErrorException(LogPrefix + "Last.fm request '" + method + "' failed after " +
                                               attempt.ToString(CultureInfo.InvariantCulture) + " attempt(s).", ex);
                        return null;
                    }

                    _logger.Info(LogPrefix + "Last.fm request '" + method + "' attempt " +
                                 attempt.ToString(CultureInfo.InvariantCulture) + " failed (" + ex.Message +
                                 "); retrying in " + BackoffReadMs(attempt).ToString(CultureInfo.InvariantCulture) + "ms.");
                    await Task.Delay(BackoffReadMs(attempt), cancellationToken).ConfigureAwait(false);
                }
            }

            return null;
        }

        private async Task<bool> SendWriteAsync(string method, IDictionary<string, string> parameters, CancellationToken cancellationToken)
        {
            var config = _configuration();
            if (config == null ||
                string.IsNullOrWhiteSpace(config.ApiKey) ||
                string.IsNullOrWhiteSpace(config.ApiSecret) ||
                string.IsNullOrWhiteSpace(config.SessionKey))
            {
                _logger.Error(LogPrefix + "ApiKey/ApiSecret/SessionKey are not fully configured; skipping " + method + ".");
                return false;
            }

            var form = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["method"] = method,
                ["api_key"] = config.ApiKey,
                ["sk"] = config.SessionKey
            };

            foreach (var pair in parameters)
            {
                form[pair.Key] = pair.Value;
            }

            form["api_sig"] = ComputeSignature(form, config.ApiSecret);
            form["format"] = "json";

            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                try
                {
                    using (var content = new FormUrlEncodedContent(form.Select(p => new KeyValuePair<string, string>(p.Key, p.Value ?? string.Empty))))
                    {
                        var options = new HttpRequestOptions
                        {
                            Url = ApiBaseUrl,
                            RequestHttpContent = content,
                            TimeoutMs = TimeoutMs,
                            CancellationToken = cancellationToken,
                            EnableHttpCompression = true,
                            LogErrors = false,
                            LogRequest = false
                        };

                        using (var response = await _httpClient.SendAsync(options, "POST").ConfigureAwait(false))
                        {
                            var body = await ReadBodyAsync(response).ConfigureAwait(false);
                            var parsed = InterpretResponse(response, body, method);
                            return parsed != null;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    _logger.Debug(LogPrefix + method + " was cancelled.");
                    return false;
                }
                catch (Exception ex)
                {
                    if (attempt >= MaxAttempts || cancellationToken.IsCancellationRequested)
                    {
                        _logger.ErrorException(LogPrefix + "Last.fm request '" + method + "' failed after " +
                                               attempt.ToString(CultureInfo.InvariantCulture) + " attempt(s).", ex);
                        return false;
                    }

                    _logger.Info(LogPrefix + "Last.fm request '" + method + "' attempt " +
                                 attempt.ToString(CultureInfo.InvariantCulture) + " failed (" + ex.Message +
                                 "); retrying in " + BackoffWriteMs(attempt).ToString(CultureInfo.InvariantCulture) + "ms.");
                    await Task.Delay(BackoffWriteMs(attempt), cancellationToken).ConfigureAwait(false);
                }
            }

            return false;
        }

        /// <summary>读接口（getinfo/search）的退避：1s、2s。</summary>
        private static int BackoffReadMs(int attempt)
        {
            return attempt <= 1 ? 1000 : 2000;
        }

        /// <summary>
        /// 写接口（now playing/scrobble）的退避：2s、5s。
        /// Emby 某次超时后会把 host 标记为失败并在数秒内直接取消新请求，
        /// 1s/2s 的重试会白白撞在冷却期上。
        /// </summary>
        private static int BackoffWriteMs(int attempt)
        {
            return attempt <= 1 ? 2000 : 5000;
        }

        private LastfmApiResponse InterpretResponse(HttpResponseInfo response, string body, string method)
        {
            if (response == null)
            {
                _logger.Error(LogPrefix + "Last.fm request '" + method + "' returned no response.");
                return null;
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                _logger.Error(LogPrefix + "Last.fm request '" + method + "' returned HTTP " + (int)response.StatusCode + ".");
                return null;
            }

            if (string.IsNullOrWhiteSpace(body))
            {
                _logger.Error(LogPrefix + "Last.fm request '" + method + "' returned an empty body.");
                return null;
            }

            LastfmApiResponse parsed;
            try
            {
                parsed = _jsonSerializer.DeserializeFromString<LastfmApiResponse>(body);
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Could not parse the Last.fm response for '" + method + "'.", ex);
                return null;
            }

            if (parsed == null)
            {
                _logger.Error(LogPrefix + "Could not parse the Last.fm response for '" + method + "'.");
                return null;
            }

            if (parsed.error.HasValue)
            {
                _logger.Error(LogPrefix + "Last.fm '" + method + "' error " + parsed.error.Value.ToString(CultureInfo.InvariantCulture) + ": " + (parsed.message ?? "unknown error"));
                return null;
            }

            return parsed;
        }

        private static async Task<string> ReadBodyAsync(HttpResponseInfo response)
        {
            if (response?.Content == null)
            {
                return null;
            }

            using (var reader = new StreamReader(response.Content, Encoding.UTF8))
            {
                return await reader.ReadToEndAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Last.fm signature: MD5 of the alphabetically sorted name+value pairs
        /// (excluding <c>format</c> and <c>api_sig</c>) followed by the API secret.
        /// </summary>
        internal static string ComputeSignature(IDictionary<string, string> parameters, string apiSecret)
        {
            var builder = new StringBuilder();
            foreach (var pair in parameters
                .Where(p => !string.Equals(p.Key, "format", StringComparison.Ordinal) &&
                            !string.Equals(p.Key, "api_sig", StringComparison.Ordinal))
                .OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                builder.Append(pair.Key);
                builder.Append(pair.Value ?? string.Empty);
            }

            builder.Append(apiSecret ?? string.Empty);

            using (var md5 = MD5.Create())
            {
                var hash = md5.ComputeHash(Encoding.UTF8.GetBytes(builder.ToString()));
                var hex = new StringBuilder(hash.Length * 2);
                foreach (var b in hash)
                {
                    hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                }

                return hex.ToString();
            }
        }
    }
}
