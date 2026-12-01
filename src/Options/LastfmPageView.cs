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
        private LastfmOptions _options;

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
            if (plugin != null)
            {
                // 浏览器提交的表单内容在 data 里；必须用它覆盖页面打开时的快照，
                // 否则保存等于把旧值再写一遍（删掉的别名会“复活”）。
                var applied = TryApplyPostedData(plugin, data);
                plugin.Log("Save command received: dataLength=" +
                           (data == null ? 0 : data.Length) +
                           ", optionsAliasesLength=" +
                           (_options.ArtistAliases == null ? 0 : _options.ArtistAliases.Length) +
                           ", postedDataApplied=" + applied);
            }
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
                configuration.TempAliases = _options.TempAliases;

                plugin.UpdateConfiguration(configuration);
            }

            RaiseUIViewInfoChanged();
            return Task.FromResult<IPluginUIView>(this);
        }

        /// <summary>
        /// 用浏览器提交的表单内容覆盖内存快照。Emby 原生页保存时把编辑后的对象
        /// 序列化在 data 里，若忽略它，写回的就是页面加载时的旧值。
        /// </summary>
        private bool TryApplyPostedData(Plugin plugin, string data)
        {
            if (string.IsNullOrWhiteSpace(data) ||
                data.IndexOf("\"ArtistAliases\"", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return false;
            }

            try
            {
                var posted = plugin.JsonSerializerInternal.DeserializeFromString<LastfmOptions>(data);
                if (posted == null)
                {
                    return false;
                }

                _options = posted;
                ContentData = _options;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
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

            // 展示前先清掉临时别名表里的过期行，配置页不会残留失效条目。
            plugin?.PruneTempAliases();

            var configuration = plugin != null ? plugin.ConfigurationInternal : null;
            var options = new LastfmOptions();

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

                // 空字符串就是用户的最终选择（例如清空后做对照实验），不得回填默认值。
                options.ArtistAliases = configuration.ArtistAliases ?? string.Empty;

                options.TempAliases = configuration.TempAliases ?? string.Empty;
            }

            return options;
        }
    }
}
