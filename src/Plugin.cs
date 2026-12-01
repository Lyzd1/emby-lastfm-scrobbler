using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Emby.Plugins.Lastfm.Lastfm;
using Emby.Plugins.Lastfm.Options;
using Emby.Plugins.Lastfm.Playback;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Plugins.UI;
using MediaBrowser.Model.Serialization;

namespace Emby.Plugins.Lastfm
{
    /// <summary>
    /// Emby 4.9 plugin entry point: loads the configuration, wires the playback
    /// listener and exposes the dashboard configuration page.
    /// </summary>
    public class Plugin : BasePlugin, IHasPluginConfiguration, IHasUIPages
    {
        public static readonly Guid PluginGuid = new Guid("7c4b2f43-9d61-4f0e-8a51-3e9d2c6b7a10");

        private const string ConfigurationFileName = "EmbyLastfmScrobbler.json";
        private const string PageResourceName = "configPage.html";
        private const string LogPrefix = "[LastFM] ";

        private readonly IApplicationPaths _applicationPaths;
        private readonly ILogger _logger;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly string _configurationFilePath;

        private PluginConfiguration _configuration;
        private ScrobblerService _scrobbler;
        private readonly ArtistResolver _resolver;
        private readonly PendingScrobbleStore _pendingStore;
        private readonly object _aliasLock = new object();

        public Plugin(
            IApplicationPaths applicationPaths,
            ILogManager logManager,
            IJsonSerializer jsonSerializer,
            IHttpClient httpClient,
            ISessionManager sessionManager,
            IUserDataManager userDataManager,
            ILibraryManager libraryManager)
        {
            Instance = this;
            _applicationPaths = applicationPaths;
            _logger = logManager.GetLogger("LastFM");
            _jsonSerializer = jsonSerializer;
            _configurationFilePath = Path.Combine(applicationPaths.PluginConfigurationsPath, ConfigurationFileName);
            _configuration = LoadConfiguration();

            var client = new LastfmClient(httpClient, jsonSerializer, _logger, () => _configuration);
            var musicBrainz = new MusicBrainzClient(httpClient, jsonSerializer, _logger);
            _resolver = new ArtistResolver(_logger, client, musicBrainz, () => _configuration, SaveConfiguration);
            _pendingStore = new PendingScrobbleStore(_logger, applicationPaths);
            _scrobbler = new ScrobblerService(_logger, sessionManager, userDataManager, client, _resolver, () => _configuration, applicationPaths, jsonSerializer, libraryManager, _pendingStore, ConfirmAliasAfterCover);

            // 启动时先清掉临时别名表里的过期行，避免配置页残留失效条目。
            _resolver.PruneTempAliases();

            _logger.Info(LogPrefix + "Plugin loaded. Now playing=" +
                         (_configuration.EnableNowPlaying ? "on" : "off") + ", scrobbling=" +
                         (_configuration.EnableScrobbling ? "on" : "off") + ".");
        }

        public static Plugin Instance { get; private set; }

        public override Guid Id => PluginGuid;

        public override string Name => "Last.fm Scrobbler";

        public override string Description => "Reports now-playing information and scrobbles to Last.fm, with Last.fm artist-name resolution for the Emby music library.";

        public Type ConfigurationType => typeof(PluginConfiguration);

        public BasePluginConfiguration Configuration => _configuration;

        public event Action<PluginConfiguration> ConfigurationUpdated;

        internal ScrobblerService Scrobbler => _scrobbler;

        public void UpdateConfiguration(BasePluginConfiguration configuration)
        {
            var updated = configuration as PluginConfiguration;
            if (updated == null)
            {
                _logger.Error(LogPrefix + "Rejected an unexpected configuration type: " + (configuration?.GetType().FullName ?? "null") + ".");
                return;
            }

            _configuration = updated;
            SaveConfiguration();

            var handler = ConfigurationUpdated;
            if (handler != null)
            {
                try
                {
                    handler(updated);
                }
                catch (Exception ex)
                {
                    _logger.ErrorException(LogPrefix + "A configuration-updated handler failed.", ex);
                }
            }

            _logger.Info(LogPrefix + "Configuration updated.");
        }

        public void SetStartupInfo(Action<string> directoryCreateFn)
        {
            if (directoryCreateFn != null)
            {
                directoryCreateFn(_applicationPaths.PluginConfigurationsPath);
            }
        }

        private IReadOnlyCollection<IPluginUIPageController> _uiPages;

        /// <summary>
        /// 原生 UI 页面（Emby GenericEdit）：配置表单由服务端生成，
        /// 手机端与网页端都不会出现页面叠加，也不需要 HTML 资源。
        /// </summary>
        public IReadOnlyCollection<IPluginUIPageController> UIPageControllers
        {
            get
            {
                if (_uiPages == null)
                {
                    _uiPages = new List<IPluginUIPageController>
                    {
                        new LastfmPageController(Id.ToString())
                    };
                }

                return _uiPages;
            }
        }

        internal PluginConfiguration ConfigurationInternal => _configuration;

        /// <summary>清理临时别名表过期行（配置页加载前调用）。</summary>
        internal void PruneTempAliases()
        {
            try
            {
                _resolver?.PruneTempAliases();
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Failed to prune temp aliases.", ex);
            }
        }

        internal IJsonSerializer JsonSerializerInternal => _jsonSerializer;

        internal void Log(string message)
        {
            _logger.Info(LogPrefix + message);
        }

        /// <summary>
        /// 配置页只读展示：待补交记录总数 + 最近 5 条（时间 + 歌手 + 曲名）。
        /// 读取失败时返回 0 条文本，绝不抛出。
        /// </summary>
        internal string GetPendingScrobblesPreview()
        {
            try
            {
                var items = _pendingStore?.Snapshot();
                var count = items == null ? 0 : items.Count;
                var builder = new StringBuilder();
                builder.Append("待补交记录：").Append(count).Append(" 条");

                if (items != null && count > 0)
                {
                    var shown = 0;
                    for (var i = items.Count - 1; i >= 0 && shown < 5; i--)
                    {
                        var item = items[i];
                        if (item == null)
                        {
                            continue;
                        }

                        builder.Append('\n')
                            .Append(FormatPendingTime(item.AddedAt))
                            .Append("  ")
                            .Append(item.Artist ?? string.Empty)
                            .Append(" - ")
                            .Append(item.Track ?? string.Empty);
                        shown++;
                    }
                }

                return builder.ToString();
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Failed to build pending scrobble preview.", ex);
                return "待补交记录：0 条";
            }
        }

        private static string FormatPendingTime(long addedAtUnix)
        {
            if (addedAtUnix <= 0)
            {
                return "-";
            }

            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(addedAtUnix)
                    .ToLocalTime()
                    .ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            }
            catch
            {
                return "-";
            }
        }

        /// <summary>
        /// 专辑封面验证通过（或「全无封面 → 同语种繁体」兜底）后，才把结论写进永久别名表。
        /// 规则：
        /// - 已有同名手工行且值不同 → 不动，返回 false；
        /// - 已有自动行（值等于本次 resolvedName）→ 更新成最终提交名；
        /// - 没有该 key → 追加。
        /// 只在 ScrobblerService 完成封面验证后调用，403/网络失败不会走到这里。
        /// </summary>
        private bool ConfirmAliasAfterCover(string libraryName, string resolvedName, string finalArtist, string reason)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(libraryName) || string.IsNullOrWhiteSpace(finalArtist))
                {
                    return false;
                }

                var library = libraryName.Trim();
                var expected = string.IsNullOrWhiteSpace(resolvedName) ? finalArtist.Trim() : resolvedName.Trim();
                var target = finalArtist.Trim();

                lock (_aliasLock)
                {
                    var aliases = _configuration.ArtistAliases ?? string.Empty;
                    var lines = new List<string>(aliases.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
                    for (var i = 0; i < lines.Count; i++)
                    {
                        var trimmed = lines[i].Trim();
                        if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        var separator = trimmed.IndexOf('=');
                        if (separator <= 0)
                        {
                            continue;
                        }

                        var key = trimmed.Substring(0, separator).Trim();
                        var value = trimmed.Substring(separator + 1).Trim();
                        if (!string.Equals(key, library, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (string.Equals(value, target, StringComparison.OrdinalIgnoreCase))
                        {
                            // 已经是这个结论：不重复写盘。
                            return false;
                        }

                        if (string.Equals(value, expected, StringComparison.OrdinalIgnoreCase))
                        {
                            // 自动写入的行：对齐到最终提交名（薛之謙 → 薛之谦）。
                            lines[i] = library + "=" + target;
                            _configuration.ArtistAliases = string.Join("\n", lines);
                            SaveConfiguration();
                            _logger.Info(LogPrefix + "Alias realigned after cover: " + library + "=" + target +
                                         " (was " + expected + ", reason=" + (reason ?? "unknown") + ")");
                            return true;
                        }

                        // 该 key 存在但不是本次解析结果：说明是手工行，绝不覆盖。
                        return false;
                    }

                    // 名字相同也要记一行（Aimer=Aimer）：别名表是「已确认」的长期结论，
                    // 不记的话每次播放都会重新跑一遍候选探测。
                    _configuration.ArtistAliases = aliases.TrimEnd() + "\n" + library + "=" + target;
                    SaveConfiguration();
                    _logger.Info(LogPrefix + "Learned artist alias after cover: " + library + "=" + target +
                                 " (reason=" + (reason ?? "unknown") + ")");
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Failed to confirm artist alias.", ex);
                return false;
            }
        }

        private PluginConfiguration LoadConfiguration()
        {
            try
            {
                if (File.Exists(_configurationFilePath))
                {
                    var json = File.ReadAllText(_configurationFilePath, Encoding.UTF8);
                    if (!string.IsNullOrWhiteSpace(json))
                    {
                        var loaded = _jsonSerializer.DeserializeFromString<PluginConfiguration>(json);
                        if (loaded != null)
                        {
                            if (string.IsNullOrWhiteSpace(loaded.ApiKey))
                            {
                                loaded.ApiKey = new PluginConfiguration().ApiKey;
                            }

                            if (loaded.ArtistAliases == null)
                            {
                                // 缺字段时给空表，不再注入内置别名：空表就是用户的最终选择。
                                loaded.ArtistAliases = string.Empty;
                            }

                            if (loaded.TempAliases == null)
                            {
                                loaded.TempAliases = string.Empty;
                            }

                            return loaded;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Could not load the configuration from " + _configurationFilePath + "; using defaults.", ex);
            }

            return new PluginConfiguration();
        }

        private void SaveConfiguration()
        {
            try
            {
                var directory = Path.GetDirectoryName(_configurationFilePath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var json = _jsonSerializer.SerializeToString(_configuration);
                File.WriteAllText(_configurationFilePath, json, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Could not save the configuration to " + _configurationFilePath + ".", ex);
            }
        }
    }
}
