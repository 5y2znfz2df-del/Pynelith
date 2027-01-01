using System;

namespace Pynelith.Island.Services.Blob
{
    /// <summary>融球状态类型。数值越小优先级越低，仲裁时取最大值。</summary>
    public enum BlobKind
    {
        Plugin = 0,
        Notification = 1,
        Performance = 2,
        Siri = 3,
        Microphone = 4,
        Camera = 5,
        ScreenRecording = 6,
    }

    /// <summary>小球色调。具体颜色由视图层映射，状态模型不依赖 WPF。</summary>
    public enum BlobTone
    {
        Red,
        Amber,
        Yellow,
        Blue,
        Violet,
        Green,
        Critical,
    }

    /// <summary>小球内部图标。</summary>
    public enum BlobGlyph
    {
        Microphone,
        Camera,
        RecordDot,
        Warning,
        Bell,
        Wave,
        Check,
        Cross,
    }

    /// <summary>小球从主岛的哪个方位分离出来。</summary>
    public enum BlobAnchor
    {
        Right,
        Left,
        TopRight,
        BottomRight,
    }

    /// <summary>
    /// 一个可展示的融球状态。不可变，视图按它切换颜色 / 图标 / 呼吸节奏。
    /// </summary>
    public sealed class BlobState
    {
        public BlobState(
            BlobKind kind,
            BlobTone tone,
            BlobGlyph glyph,
            string hint,
            BlobAnchor anchor = BlobAnchor.Right,
            TimeSpan? lifetime = null)
        {
            Kind = kind;
            Tone = tone;
            Glyph = glyph;
            Hint = hint ?? string.Empty;
            Anchor = anchor;
            Lifetime = lifetime;
        }

        public BlobKind Kind { get; }

        public BlobTone Tone { get; }

        public BlobGlyph Glyph { get; }

        /// <summary>悬停预览标题，例如「正在录屏」。</summary>
        public string Title
        {
            get
            {
                switch (Kind)
                {
                    case BlobKind.Microphone:
                        return "麦克风被占用";
                    case BlobKind.Camera:
                        return "摄像头被占用";
                    case BlobKind.ScreenRecording:
                        return "正在录屏";
                    case BlobKind.Performance:
                        return "性能告警";
                    case BlobKind.Notification:
                        return "新通知";
                    case BlobKind.Siri:
                        return "AI 助手";
                    case BlobKind.Plugin:
                        return "插件反馈";
                    default:
                        return "状态提醒";
                }
            }
        }

        /// <summary>悬停预览文案，例如「正在录屏」。</summary>
        public string Hint { get; }

        public BlobAnchor Anchor { get; }

        /// <summary>自动回收时间；为 null 表示跟随外部状态持续展示。</summary>
        public TimeSpan? Lifetime { get; }

        /// <summary>仲裁优先级：录屏 &gt; 摄像头 &gt; 麦克风 &gt; Siri &gt; 性能 &gt; 通知 &gt; 插件。</summary>
        public int Priority => (int)Kind * 100;

        /// <summary>一次性脉冲（插件动作反馈、通知提醒），展示完自动回收。</summary>
        public bool IsEphemeral => Lifetime.HasValue;

        public bool SameAs(BlobState other)
        {
            return other != null
                && other.Kind == Kind
                && other.Tone == Tone
                && other.Glyph == Glyph
                && string.Equals(other.Hint, Hint, StringComparison.Ordinal)
                && other.Anchor == Anchor;
        }
    }
}
