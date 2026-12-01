using System.ComponentModel;
using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Factory;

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

        /// <summary>
        /// 只读字段也要出现在表单里：Getter-only 属性会被 TypeDescriptor 标为
        /// IsReadOnly，只有开启 IncludeReadOnly 才会渲染成不可编辑的文本框。
        /// </summary>
        protected override EditorBuildOptions GetEditorBuildOptions()
        {
            var options = base.GetEditorBuildOptions();
            options.IncludeReadOnly = true;
            return options;
        }

        /// <summary>
        /// 只读展示：待补交记录数量与最近 5 条。没有 setter，保存时不会被改写。
        /// </summary>
        [DisplayName("待补交记录")]
        [Description("提交失败后已存盘、等待自动补交的记录（最近 5 条）。只读展示，重启后仍会保留。")]
        [EditMultiline(7)]
        public string PendingScrobblesPreview
        {
            get
            {
                var plugin = Plugin.Instance;
                return plugin != null ? plugin.GetPendingScrobblesPreview() : "待补交记录：0 条";
            }
        }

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

        [DisplayName("艺术家别名表")]
        [Description("每行一条「库内名=Last.fm 名」，例如 优里=Yuuri。手工行优先级最高；仅 MusicBrainz 成功的解析结果会自动追加到这里（含纯繁简规范化结果）。")]
        [EditMultiline(8)]
        public string ArtistAliases { get; set; } = string.Empty;

        [DisplayName("临时别名表")]
        [Description("MusicBrainz 不可用（3 次重试失败）时自动写入的兜底解析结果，每行「库内名=提交名 | yyyy-MM-dd HH:mm」。7 小时后自动失效并重新请求 MusicBrainz；不需要的行可整行删除。临时结论永远不会写入上方别名表。")]
        [EditMultiline(6)]
        public string TempAliases { get; set; } = string.Empty;
    }
}
