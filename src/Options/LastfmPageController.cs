using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Plugins.UI;
using MediaBrowser.Model.Plugins.UI.Views;

namespace Emby.Plugins.Lastfm.Options
{
    /// <summary>
    /// 注册「Last.fm 记录」页面到仪表盘主菜单（设置 → 高级区域）。
    /// </summary>
    internal sealed class LastfmPageController : IPluginUIPageController
    {
        public LastfmPageController(string pluginId)
        {
            PluginId = pluginId;
        }

        public string PluginId { get; }

        public PluginPageInfo PageInfo => new PluginPageInfo
        {
            Name = "lastfm",
            DisplayName = "Last.fm 记录",
            EmbeddedResourcePath = "configPage.html",
            EnableInMainMenu = true,
            MenuIcon = "music_note",
            IsMainConfigPage = true
        };

        public Task Initialize(CancellationToken token) => Task.CompletedTask;

        public Task<IPluginUIView> CreateDefaultPageView()
        {
            IPluginUIView view = new LastfmPageView(PluginId);
            return Task.FromResult(view);
        }
    }
}
