using MediaBrowser.Model.Plugins;

namespace Emby.Plugins.Lastfm
{
    /// <summary>
    /// Configuration for the Last.fm scrobbler plugin.
    /// </summary>
    public class PluginConfiguration : BasePluginConfiguration
    {
        public string ApiKey { get; set; } = string.Empty;

        public string ApiSecret { get; set; } = string.Empty;

        public string SessionKey { get; set; } = string.Empty;

        public string Username { get; set; } = string.Empty;

        public bool EnableNowPlaying { get; set; } = true;

        public bool EnableScrobbling { get; set; } = true;

        public int MinScrobbleSeconds { get; set; } = 30;

        public int ScrobblePercent { get; set; } = 90;

        /// <summary>
        /// 待提交状态超过该分钟数仍未完成，则直接丢弃（不补交）。默认 10 分钟。
        /// </summary>
        public int PendingTimeoutMinutes { get; set; } = 10;

        /// <summary>
        /// Multi-line alias table, "<c>library artist=submit artist</c>" per line.
        /// 命中则直接用提交名；未命中时查询 Apple Music 官方名并写回本表
        /// （未命中写占位，网络失败不写）。专辑/曲名按最终歌手名的字形转换。
        /// </summary>
        public string ArtistAliases { get; set; } = string.Empty;
    }
}
