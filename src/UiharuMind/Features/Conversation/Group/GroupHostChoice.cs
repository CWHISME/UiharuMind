namespace UiharuMind.Features.Conversation.Group;

/// <summary>
/// 右栏主持人下拉的一项
/// </summary>
/// <summary>右栏主持人下拉的一项</summary>
/// <param name="SessionId">成员会话标识；「无」为 null</param>
/// <param name="Name">显示名</param>
public sealed record GroupHostChoice(string? SessionId, string Name);
