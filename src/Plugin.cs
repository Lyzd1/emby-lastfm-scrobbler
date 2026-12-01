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
    public class Plugin : BasePlugin, IHasPluginConfiguration, IHasUIPages, IHasWebPages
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
        private readonly ScrobblerService _scrobbler;
        private readonly object _aliasLock = new object();

        public Plugin(
            IApplicationPaths applicationPaths,
            ILogManager logManager,
            IJsonSerializer jsonSerializer,
            IHttpClient httpClient,
            ISessionManager sessionManager,
            IUserDataManager userDataManager)
        {
            Instance = this;
            _applicationPaths = applicationPaths;
            _logger = logManager.GetLogger("LastFM");
            _jsonSerializer = jsonSerializer;
            _configurationFilePath = Path.Combine(applicationPaths.PluginConfigurationsPath, ConfigurationFileName);
            _configuration = LoadConfiguration();

            var client = new LastfmClient(httpClient, jsonSerializer, _logger, () => _configuration);
            var pendingStore = new PendingScrobbleStore(_logger, applicationPaths);
            var appleNaming = new AppleMusicNaming(httpClient, jsonSerializer, _logger);
            _scrobbler = new ScrobblerService(
                _logger,
                sessionManager,
                userDataManager,
                client,
                () => _configuration,
                applicationPaths,
                pendingStore,
                appleNaming,
                PersistArtistAlias);

            _logger.Info(LogPrefix + "Plugin loaded. Now playing=" +
                         (_configuration.EnableNowPlaying ? "on" : "off") + ", scrobbling=" +
                         (_configuration.EnableScrobbling ? "on" : "off") + ".");
        }

        public static Plugin Instance { get; private set; }

        public override Guid Id => PluginGuid;

        public override string Name => "Last.fm Scrobbler";

        public override string Description => "Reports now-playing information and scrobbles to Last.fm, using Apple Music official artist names and glyph-matched album/track names.";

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

            lock (_aliasLock)
            {
                _configuration = updated;
                SaveConfiguration();
            }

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

        /// <summary>
        /// v3.1：把 Apple Music 解析结果写入永久别名表（不覆盖已有条目）。
        /// Apple 命中写「库内名=Apple 名」，未命中写「库内名=库内名」占位；
        /// 网络失败时 ScrobblerService 不会调用本方法。
        /// </summary>
        internal void PersistArtistAlias(string libraryName, string submitName)
        {
            if (string.IsNullOrWhiteSpace(libraryName) || string.IsNullOrWhiteSpace(submitName))
            {
                return;
            }

            try
            {
                lock (_aliasLock)
                {
                    var configuration = _configuration;
                    if (configuration == null)
                    {
                        return;
                    }

                    var current = configuration.ArtistAliases ?? string.Empty;
                    var aliases = ArtistNamePolicy.ParseAliases(current);
                    if (ArtistNamePolicy.FindAlias(libraryName, aliases) != null)
                    {
                        // 已有别名（手工或上次写入）：手工条目优先，不重复追加。
                        return;
                    }

                    var builder = new StringBuilder(current.TrimEnd('\r', '\n'));
                    if (builder.Length > 0)
                    {
                        builder.Append(Environment.NewLine);
                    }

                    builder.Append(libraryName.Trim()).Append('=').Append(submitName.Trim());
                    configuration.ArtistAliases = builder.ToString();
                    SaveConfiguration();
                    _logger.Info(LogPrefix + "Artist alias persisted: '" + libraryName.Trim() +
                                 "' = '" + submitName.Trim() + "'.");
                }
            }
            catch (Exception ex)
            {
                _logger.ErrorException(LogPrefix + "Could not persist the artist alias for '" + libraryName + "'.", ex);
            }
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
                // 原生 GenericEdit 页继续作为「插件设置」入口（Emby 4.10 的 /emby/UI/View 依赖它，
                // 去掉会让设置页 500）；别名表快速编辑页另开一个独立页面。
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

        /// <summary>
        /// 自带 HTML 配置页：/web/configurationpage?name=lastfm
        /// </summary>
        public IEnumerable<PluginPageInfo> GetPages()
        {
            return new[]
            {
                new PluginPageInfo
                {
                    Name = "lastfm-config",
                    DisplayName = "Last.fm 别名快编",
                    EnableInMainMenu = true,
                    MenuIcon = "music_note",
                    IsMainConfigPage = false,
                    EmbeddedResourcePath = GetType().Namespace + ".configPage.html"
                }
            };
        }

        internal PluginConfiguration ConfigurationInternal => _configuration;

        internal IJsonSerializer JsonSerializerInternal => _jsonSerializer;

        internal void Log(string message)
        {
            _logger.Info(LogPrefix + message);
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
