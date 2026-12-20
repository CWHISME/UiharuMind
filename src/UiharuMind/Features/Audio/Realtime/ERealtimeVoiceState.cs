namespace UiharuMind.Features.Audio;

/// <summary>实时语音会话状态</summary>
public enum ERealtimeVoiceState
{
    /// <summary>会话已开，等用户开口</summary>
    Idle,

    /// <summary>用户正在说（含 VAD 静音边界后等客户端追加静音）</summary>
    Listening,

    /// <summary>判停后识别收尾中</summary>
    Transcribing,

    /// <summary>已提交，等回复首句或用户处理审批</summary>
    Thinking,

    /// <summary>正在播报回复</summary>
    Speaking,

    /// <summary>打断清理中的瞬时态</summary>
    Interrupted
}
