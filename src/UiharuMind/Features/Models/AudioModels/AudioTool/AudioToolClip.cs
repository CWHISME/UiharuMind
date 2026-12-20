using CommunityToolkit.Mvvm.ComponentModel;

namespace UiharuMind.Features.Models.AudioModels.AudioTool;

/// <summary>
/// 合成页的一条结果：每次「开始合成」新增一条，最新在最前。按条目试听、另存，
/// 各条互不覆盖；结果是预览文件，用户另存才成资产
/// </summary>
public sealed partial class AudioToolClip : ObservableObject
{
    [ObservableProperty] private string _path = "";
    [ObservableProperty] private string _durationText = "";
    [ObservableProperty] private string _sourceText = ""; //这条对应的输入文字，用来认「能不能直接存」
    [ObservableProperty] private bool _isPlaying;

    /// <summary>序号，从 1 起，越新越大；列表里按它区分同名结果</summary>
    public int Index { get; init; }

    public string DisplayName => $"#{Index}";
}
