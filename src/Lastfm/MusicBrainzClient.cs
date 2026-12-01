using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;

namespace Emby.Plugins.Lastfm.Lastfm
{
    /// <summary>
    /// MusicBrainz artist 查询结果：规范名 + 全部别名。
    /// </summary>
    internal sealed class MusicBrainzArtist
    {
        public string Name { get; set; }

        public List<string> Aliases { get; set; }
    }

    /// <summary>
    /// MusicBrainz Web Service 客户端。只查询 artist/{mbid}?inc=aliases。
    /// 所有失败都被吞掉并返回 null，调用方降级；绝不抛到播放链路。
    /// </summary>
    internal sealed class MusicBrainzClient
    {
        private const string BaseUrl = "https://musicbrainz.org/ws/2/artist/";

        // 一次解析最多发送 3 次请求（首次 + 2 次重试），退避按 1s/2s/4s 阶梯递增。
        internal const int MaxAttempts = 3;
        private const int TimeoutMs = 10000;
        private const string LogPrefix = "[LastFM] ";

        // MB 要求 1 req/s：全进程并发 1、两次请求开始间隔 >= 1.1s。
        private static readonly TimeSpan MinRequestInterval = TimeSpan.FromMilliseconds(1100);
        private static readonly SemaphoreSlim RateGate = new SemaphoreSlim(1, 1);
        private static readonly object ClockLock = new object();
        private static DateTime _lastRequestUtc = DateTime.MinValue;

        private static readonly TimeSpan[] Backoff =
        {
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(4)
        };

        private readonly IHttpClient _httpClient;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly ILogger _logger;

        public MusicBrainzClient(IHttpClient httpClient, IJsonSerializer jsonSerializer, ILogger logger)
        {
            _httpClient = httpClient;
            _jsonSerializer = jsonSerializer;
            _logger = logger;
        }

        /// <summary>
        /// 查询 MBID 的规范名与别名。失败（含 3 次仍失败）返回 null。
        /// </summary>
        public async Task<MusicBrainzArtist> GetArtistAliasesAsync(string mbid, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(mbid))
            {
                return null;
            }

            var id = mbid.Trim();
            var lastReason = "unknown";

            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return null;
                }

                var result = await TryQueryOnceAsync(id, cancellationToken).ConfigureAwait(false);
                if (result.Success)
                {
                    _logger.Info(LogPrefix + "MB query ok for '" + id + "' (attempt " +
                                 attempt.ToString(CultureInfo.InvariantCulture) + "): '" + result.Artist.Name +
                                 "', aliases=" + (result.Artist.Aliases == null ? 0 : result.Artist.Aliases.Count).ToString(CultureInfo.InvariantCulture) + ".");
                    return result.Artist;
                }

                lastReason = result.Reason;
                if (!result.Retryable)
                {
                    _logger.Error(LogPrefix + "MB query failed for '" + id + "': " + lastReason + ".");
                    return null;
                }

                if (attempt >= MaxAttempts)
                {
                    break;
                }

                var delay = Backoff[Math.Min(attempt - 1, Backoff.Length - 1)];
                _logger.Info(LogPrefix + "MB query for '" + id + "' failed (" + lastReason + "); retry " +
                             attempt.ToString(CultureInfo.InvariantCulture) + "/" +
                             (MaxAttempts - 1).ToString(CultureInfo.InvariantCulture) + " in " +
                             delay.TotalSeconds.ToString("0", CultureInfo.InvariantCulture) + "s.");
                try
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
            }

            _logger.Error(LogPrefix + "MB query failed for '" + id + "' after " +
                          MaxAttempts.ToString(CultureInfo.InvariantCulture) + " attempts: " + lastReason + ".");
            return null;
        }

        private async Task<MbQueryResult> TryQueryOnceAsync(string mbid, CancellationToken cancellationToken)
        {
            await RateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await WaitForRateLimitAsync(cancellationToken).ConfigureAwait(false);
                MarkRequestStarted();

                var url = BaseUrl + Uri.EscapeDataString(mbid) + "?inc=aliases&fmt=json";
                var options = new HttpRequestOptions
                {
                    Url = url,
                    UserAgent = "EmbyLastfmScrobbler/1.0 ( https://github.com/ )",
                    TimeoutMs = TimeoutMs,
                    CancellationToken = cancellationToken,
                    EnableHttpCompression = true,
                    LogErrors = false,
                    LogRequest = false
                };

                using (var response = await _httpClient.SendAsync(options, "GET").ConfigureAwait(false))
                {
                    if (response == null)
                    {
                        return MbQueryResult.Fail("no response", false);
                    }

                    if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
                    {
                        return MbQueryResult.Fail("HTTP 503", true);
                    }

                    if (response.StatusCode != HttpStatusCode.OK)
                    {
                        return MbQueryResult.Fail("HTTP " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture), false);
                    }

                    var body = await ReadBodyAsync(response).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(body))
                    {
                        return MbQueryResult.Fail("empty body", false);
                    }

                    MusicBrainzResponse parsed;
                    try
                    {
                        parsed = _jsonSerializer.DeserializeFromString<MusicBrainzResponse>(body);
                    }
                    catch (Exception ex)
                    {
                        return MbQueryResult.Fail("parse error: " + ex.Message, false);
                    }

                    if (parsed == null)
                    {
                        return MbQueryResult.Fail("unparseable response", false);
                    }

                    if (!string.IsNullOrWhiteSpace(parsed.error))
                    {
                        return MbQueryResult.Fail("error field: " + parsed.error, true);
                    }

                    if (string.IsNullOrWhiteSpace(parsed.name))
                    {
                        return MbQueryResult.Fail("response has no artist name", false);
                    }

                    var aliases = new List<string>();
                    if (parsed.aliases != null)
                    {
                        foreach (var alias in parsed.aliases)
                        {
                            if (alias != null && !string.IsNullOrWhiteSpace(alias.name))
                            {
                                aliases.Add(alias.name.Trim());
                            }
                        }
                    }

                    return MbQueryResult.Ok(new MusicBrainzArtist
                    {
                        Name = parsed.name.Trim(),
                        Aliases = aliases
                    });
                }
            }
            catch (OperationCanceledException)
            {
                return MbQueryResult.Fail("cancelled", false);
            }
            catch (Exception ex)
            {
                return MbQueryResult.Fail("request failed: " + ex.Message, false);
            }
            finally
            {
                RateGate.Release();
            }
        }

        private static async Task WaitForRateLimitAsync(CancellationToken cancellationToken)
        {
            TimeSpan wait;
            lock (ClockLock)
            {
                wait = MinRequestInterval - (DateTime.UtcNow - _lastRequestUtc);
            }

            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            }
        }

        private static void MarkRequestStarted()
        {
            lock (ClockLock)
            {
                _lastRequestUtc = DateTime.UtcNow;
            }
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

        private sealed class MbQueryResult
        {
            public bool Success { get; private set; }

            public bool Retryable { get; private set; }

            public string Reason { get; private set; }

            public MusicBrainzArtist Artist { get; private set; }

            public static MbQueryResult Ok(MusicBrainzArtist artist)
            {
                return new MbQueryResult { Success = true, Artist = artist };
            }

            public static MbQueryResult Fail(string reason, bool retryable)
            {
                return new MbQueryResult { Success = false, Reason = reason, Retryable = retryable };
            }
        }
    }

    /// <summary>MusicBrainz JSON 响应（只取需要的字段）。</summary>
    public sealed class MusicBrainzResponse
    {
        public string name { get; set; }

        public MusicBrainzAlias[] aliases { get; set; }

        public string error { get; set; }
    }

    public sealed class MusicBrainzAlias
    {
        public string name { get; set; }
    }
}
