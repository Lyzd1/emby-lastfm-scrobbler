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

        public override string EditorDescription => "v3.0 极简模式：别名表 → 字形决策 → 提交。";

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
        /// 只读模式提示：没有 setter，保存时不会被改写。
        /// </summary>
        [DisplayName("模式说明（只读）")]
        [Description("当前版本的匹配规则说明，不可编辑。")]
        [EditMultiline(4)]
        public string ModeNotice =>
            "Last.fm 读接口需 Pro（2026-12-01 起），当前为极简模式 v3.0：中文统一按繁体提交，" +
            "非中文原样；不再做听众择优与封面验证。Pro 恢复后可回退 v2.0.0-cover。";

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
        [Description("每行一条「库内名=提交名」，例如 藤井风=Fujii Kaze。命中则用提交名，未命中用库内原名；之后按最终名的字形决定：含假名或非中文原样，含汉字则艺术家、专辑、曲名全部转繁体。")]
        [EditMultiline(8)]
        public string ArtistAliases { get; set; } = string.Empty;
    }
}
