using MediaBrowser.Model.Plugins;

namespace Emby.Plugins.Lastfm
{
    /// <summary>
    /// Configuration for the Last.fm scrobbler plugin.
    /// </summary>
    public class PluginConfiguration : BasePluginConfiguration
    {
        /// <summary>
        /// Default artist alias table applied when a fresh configuration is created.
        /// Format: one "library name=Last.fm name" mapping per line.
        /// </summary>
        public const string DefaultAliases =
            "优里=Yuuri\n" +
            "藤井风=Fujii Kaze\n" +
            "아이유=IU\n" +
            "우기=YUQI\n" +
            "JJ Lin (林俊杰)=林俊杰";

        public string ApiKey { get; set; } = string.Empty;

        public string ApiSecret { get; set; } = string.Empty;

        public string SessionKey { get; set; } = string.Empty;

        public string Username { get; set; } = string.Empty;

        public bool EnableNowPlaying { get; set; } = true;

        public bool EnableScrobbling { get; set; } = true;

        public int MinScrobbleSeconds { get; set; } = 30;

        public int ScrobblePercent { get; set; } = 90;

        public int ScrobbleAfterSeconds { get; set; } = 240;

        /// <summary>
        /// 待提交状态超过该分钟数仍未完成，则直接丢弃（不补交）。默认 10 分钟。
        /// </summary>
        public int PendingTimeoutMinutes { get; set; } = 10;

        /// <summary>
        /// Multi-line alias table, "<c>library artist=Last.fm artist</c>" per line.
        /// </summary>
        public string ArtistAliases { get; set; } = DefaultAliases;

        /// <summary>
        /// 强制字形表：每行 "<艺术家>=简体" 或 "<艺术家>=繁体"，优先级高于自动判断。
        /// </summary>
        public string ScriptOverrides { get; set; } = string.Empty;
    }
}
