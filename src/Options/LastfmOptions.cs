using System.ComponentModel;
using Emby.Web.GenericEdit;
using MediaBrowser.Model.Attributes;

namespace Emby.Plugins.Lastfm.Options
{
    /// <summary>
    /// 原生配置页（Emby GenericEdit）：由服务端生成表单，客户端原生渲染，
    /// 手机/网页都不会出现页面叠加问题。
    /// </summary>
    public class LastfmOptions : EditableOptionsBase
    {
        public override string EditorTitle => "Last.fm 记录";

        public override string EditorDescription => "播放时向 Last.fm 上报「正在听」，听完后提交记录；中文歌手自动使用繁体条目。";

        [DisplayName("API Key")]
        [Description("Last.fm 应用的 API Key。")]
        public string ApiKey { get; set; } = string.Empty;

        [DisplayName("API Secret")]
        [Description("Last.fm 应用的 API Secret（用于接口签名）。")]
        [IsPassword]
        public string ApiSecret { get; set; } = string.Empty;

        [DisplayName("Session Key")]
        [Description("授权后获得的长期会话密钥（auth.getSession 结果）。")]
        [IsPassword]
        public string SessionKey { get; set; } = string.Empty;

        [DisplayName("Last.fm 用户名")]
        public string Username { get; set; } = string.Empty;

        [DisplayName("上报「正在听」")]
        [Description("播放开始时把当前曲目推送到 Last.fm。")]
        public bool EnableNowPlaying { get; set; } = true;

        [DisplayName("提交听歌记录")]
        [Description("一首歌播放结束后写入 Last.fm 记录。")]
        public bool EnableScrobbling { get; set; } = true;

        [DisplayName("最短时长（秒）")]
        [Description("播放时间短于该值不记录。")]
        [MinValue(10)]
        [MaxValue(600)]
        public int MinScrobbleSeconds { get; set; } = 30;

        [DisplayName("记录阈值（%）")]
        [Description("播放进度达到该百分比才视为「听完」，默认 90%。")]
        [MinValue(50)]
        [MaxValue(100)]
        public int ScrobblePercent { get; set; } = 90;

        [DisplayName("待提交超时（分钟）")]
        [Description("播放状态超过该分钟数仍未完成提交，则直接丢弃且不补交，默认 10 分钟。")]
        [MinValue(1)]
        [MaxValue(120)]
        public int PendingTimeoutMinutes { get; set; } = 10;

        [DisplayName("强制字形表")]
        [Description("每行一条「艺术家=简体」或「艺术家=繁体」，用于覆盖自动判断（自动判断只看当次播放的那张专辑）。")]
        [EditMultiline(6)]
        public string ScriptOverrides { get; set; } = string.Empty;

        [DisplayName("艺术家别名表")]
        [Description("每行一条「库内名=Last.fm 名」，例如 优里=Yuuri。中文名默认自动转繁体；跨语言别名解析成功后会自动追加到这里。")]
        [EditMultiline(8)]
        public string ArtistAliases { get; set; } = string.Empty;
    }
}
