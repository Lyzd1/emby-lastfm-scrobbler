using System;
using System.Threading.Tasks;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Events;
using MediaBrowser.Model.GenericEdit;
using MediaBrowser.Model.Plugins.UI.Views;

namespace Emby.Plugins.Lastfm.Options
{
    /// <summary>
    /// 原生配置页视图：表单由 LastfmOptions 的属性自动生成，保存时写回插件配置。
    /// </summary>
    internal sealed class LastfmPageView : IPluginPageView
    {
        private readonly LastfmOptions _options;

        public LastfmPageView(string pluginId)
        {
            PluginId = pluginId;
            _options = BuildOptions();
            ContentData = _options;
        }

        public event EventHandler<GenericEventArgs<IPluginUIView>> UIViewInfoChanged;

        public string PluginId { get; private set; }

        public IEditableObject ContentData { get; set; }

        public UserDto User { get; set; }

        public string RedirectViewUrl { get; set; }

        public string Caption => _options.EditorTitle;

        public string SubCaption => _options.EditorDescription;

        public bool ShowSave { get; set; } = true;

        public bool ShowBack { get; set; } = false;

        public bool AllowSave { get; set; } = true;

        public bool AllowBack { get; set; } = true;

        public bool IsCommandAllowed(string commandKey) => true;

        public Task<IPluginUIView> RunCommand(string itemId, string commandId, string data)
        {
            return Task.FromResult<IPluginUIView>(null);
        }

        public Task<IPluginUIView> OnSaveCommand(string itemId, string commandId, string data)
        {
            var plugin = Plugin.Instance;
            var configuration = plugin != null ? plugin.ConfigurationInternal : null;
            if (configuration != null)
            {
                configuration.ApiKey = _options.ApiKey;
                configuration.ApiSecret = _options.ApiSecret;
                configuration.SessionKey = _options.SessionKey;
                configuration.Username = _options.Username;
                configuration.EnableNowPlaying = _options.EnableNowPlaying;
                configuration.EnableScrobbling = _options.EnableScrobbling;
                configuration.MinScrobbleSeconds = _options.MinScrobbleSeconds;
                configuration.ScrobblePercent = _options.ScrobblePercent;
                configuration.PendingTimeoutMinutes = _options.PendingTimeoutMinutes;
                configuration.ArtistAliases = _options.ArtistAliases;
                configuration.ScriptOverrides = _options.ScriptOverrides;

                plugin.UpdateConfiguration(configuration);
            }

            RaiseUIViewInfoChanged();
            return Task.FromResult<IPluginUIView>(this);
        }

        private void RaiseUIViewInfoChanged()
        {
            var handler = UIViewInfoChanged;
            if (handler != null)
            {
                handler(this, new GenericEventArgs<IPluginUIView>(this));
            }
        }

        public Task Cancel() => Task.CompletedTask;

        public void OnDialogResult(IPluginUIView dialogView, bool completedOk, object data)
        {
        }

        private static LastfmOptions BuildOptions()
        {
            var plugin = Plugin.Instance;
            var configuration = plugin != null ? plugin.ConfigurationInternal : null;
            var options = new LastfmOptions
            {
                ArtistAliases = PluginConfiguration.DefaultAliases
            };

            if (configuration != null)
            {
                options.ApiKey = configuration.ApiKey;
                options.ApiSecret = configuration.ApiSecret;
                options.SessionKey = configuration.SessionKey;
                options.Username = configuration.Username;
                options.EnableNowPlaying = configuration.EnableNowPlaying;
                options.EnableScrobbling = configuration.EnableScrobbling;
                options.MinScrobbleSeconds = configuration.MinScrobbleSeconds;
                options.ScrobblePercent = configuration.ScrobblePercent;
                if (configuration.PendingTimeoutMinutes > 0)
                {
                    options.PendingTimeoutMinutes = configuration.PendingTimeoutMinutes;
                }

                if (!string.IsNullOrWhiteSpace(configuration.ArtistAliases))
                {
                    options.ArtistAliases = configuration.ArtistAliases;
                }

                options.ScriptOverrides = configuration.ScriptOverrides;
            }

            return options;
        }
    }
}
