using System;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.Input;
using UiharuMind.Core.AI.Character;
using UiharuMind.Core.AI.Chat;
using UiharuMind.Shared.Services;
using UiharuMind.Shared.Utils;
using UiharuMind.Features.Conversation.Turn;

namespace UiharuMind.Features.Conversation.Group;

/// <summary>
/// 「已退出」区的一项：会话留着，可点开看、可加回
/// </summary>
/// <summary>「已退出」区的一项：会话留着，可点开看、可加回</summary>
public sealed partial class GroupFormerMemberItem
{
    private readonly ChatSessionMeta _meta;
    private readonly CharacterData _character;
    private readonly Action<CharacterData> _rejoin;

    /// <summary>
    /// 构造
    /// </summary>
    /// <param name="meta">退群成员会话的元数据</param>
    /// <param name="rejoin">加回（走加人弹窗，预先勾上他）</param>
    public GroupFormerMemberItem(ChatSessionMeta meta, Action<CharacterData> rejoin)
    {
        _meta = meta;
        _character = SessionManager.CharacterOf(meta);
        _rejoin = rejoin;
    }

    /// <summary>显示名</summary>
    public string Name => _character.CharacterName;

    /// <summary>头像</summary>
    public Bitmap? Icon => IconUtils.GetCharacterBitmapOrDefault(_character);

    /// <summary>打开他的会话：看他在群里时收到什么、说过什么</summary>
    [RelayCommand]
    private void Open() => SubSessionWindowOpener.Open(_meta.SessionId);

    /// <summary>加回</summary>
    [RelayCommand]
    private void Rejoin() => _rejoin(_character);
}
