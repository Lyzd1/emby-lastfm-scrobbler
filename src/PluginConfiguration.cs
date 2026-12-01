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
        /// Multi-line alias table, "<c>library artist=Last.fm artist</c>" per line.
        /// </summary>
        public string ArtistAliases { get; set; } = string.Empty;

        /// <summary>
        /// 临时别名表：当次 MusicBrainz 不可用时的兜底结论，每行
        /// "<库内名>=<提交名> | <yyyy-MM-dd HH:mm 过期时间(本地时间)>"
        /// </summary>
        public string TempAliases { get; set; } = string.Empty;
    }
}
