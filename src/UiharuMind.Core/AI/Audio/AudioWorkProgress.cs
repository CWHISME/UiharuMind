namespace UiharuMind.Core.AI.Audio;

/// <summary>
/// 一段音频活的进度。总量未知时 Total 为 0，界面据此用不确定进度条
/// </summary>
/// <param name="Done">已完成的份数（合成的句数、转写已处理的秒数/段数）</param>
/// <param name="Total">总份数；0 表示事先不知道总量</param>
/// <param name="Detail">给人看的补充说明，如「第 3 / 12 句」</param>
public sealed record AudioWorkProgress(int Done, int Total, string Detail);
