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
        private readonly ScrobblerService _scrobbler;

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
            _scrobbler = new ScrobblerService(_logger, sessionManager, userDataManager, client, () => _configuration, applicationPaths, pendingStore);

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
