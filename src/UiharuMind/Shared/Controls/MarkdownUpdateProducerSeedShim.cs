using System;
using System.Reflection;
using LiveMarkdown.Avalonia;
using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Shared.Controls;

/// <summary>
/// 垫片：LiveMarkdown 3.2.0 的 <see cref="MarkdownUpdateProducer"/> 接上 MarkdownBuilder 时会
/// <c>RestartParsing</c> 清掉当前更新，把已经预解析好的种子文档再整段解析并发布一次全量更新。
/// 这里在接入渲染器前把种子更新写回 producer 的内部状态：订阅时直接回放种子（渲染器已有同一份，
/// 不会重渲染），后续追加按增量更新解析。
///
/// 依赖库的私有成员：取不到就记一次警告、退回原来的二次解析路径。上游支持从已有更新恢复后整个删掉。
/// </summary>
internal static class MarkdownUpdateProducerSeedShim
{
    private const BindingFlags InstanceNonPublic = BindingFlags.Instance | BindingFlags.NonPublic;

    private static readonly FieldInfo? CurrentUpdateField =
        ResolveField(typeof(MarkdownUpdateProducer), "currentUpdate", InstanceNonPublic);

    private static readonly FieldInfo? ForceFullUpdateField =
        ResolveField(typeof(MarkdownUpdateProducer), "forceFullUpdate", InstanceNonPublic);

    internal static readonly bool IsAvailable =
        CurrentUpdateField?.FieldType == typeof(MarkdownDocumentUpdate)
        && ForceFullUpdateField?.FieldType == typeof(bool);

    private static bool _warned;

    /// <summary>
    /// 给尚未订阅任何观察者的 producer 接上 builder 并写入种子更新
    /// </summary>
    /// <param name="producer">新建的、还没有订阅者的生产者</param>
    /// <param name="builder">正文来源</param>
    /// <param name="update">与 builder 当前版本一致的种子更新</param>
    /// <returns>写入成功返回 true；失败时调用方退回普通接法</returns>
    public static bool TrySeed(MarkdownUpdateProducer producer, ObservableStringBuilder builder,
        MarkdownDocumentUpdate update)
    {
        if (!IsAvailable)
        {
            WarnOnce("LiveMarkdown internals changed, update producer seed shim disabled");
            return false;
        }

        try
        {
            producer.MarkdownBuilder = builder;
            CurrentUpdateField!.SetValue(producer, update);
            ForceFullUpdateField!.SetValue(producer, false);
            return true;
        }
        catch (Exception e)
        {
            WarnOnce($"Update producer seed failed: {e.Message}");
            return false;
        }
    }

    private static FieldInfo? ResolveField(Type type, string name, BindingFlags flags)
    {
        try
        {
            return type.GetField(name, flags);
        }
        catch
        {
            return null;
        }
    }

    private static void WarnOnce(string message)
    {
        if (_warned) return;
        _warned = true;
        Log.Warning(message);
    }
}
