using System;
using System.Collections.Generic;
using System.Reflection;
using Avalonia;
using Avalonia.Threading;
using LiveMarkdown.Avalonia;
using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Shared.Controls;

/// <summary>
/// 垫片：LiveMarkdown 3.x 的选区作用域把作用域内所有文字块记在 <c>registeredBlocks</c> 里，
/// 每次文档更新末尾的 <c>ReleaseRemovedContent</c> 都要对表里每个块做一次全树 <c>ContainsContent</c> 查找。
/// 分段预览把几十个渲染器挂在同一个作用域下，每个新段渲染时表里已攒着前面所有段的块，
/// 单段渲染成本随已渲染段数平方增长（实测 30 段、16 万字：最后几段每段要好几秒）。
///
/// 这里在分段文档更新前把表清空：被移除的块在脱离可视树时本来就会自行释放作用域（<c>OnDetachedFromVisualTree</c>），
/// 表只是文档增量更新时的兜底清理；清空后兜底只覆盖本次更新的段，退化成线性成本。
/// 依赖库的私有成员：取不到就记一次警告、什么都不做。上游优化掉这张表后整个删掉。
/// </summary>
internal static class MarkdownSelectionScopeRegistryShim
{
    private const BindingFlags InstanceNonPublic = BindingFlags.Instance | BindingFlags.NonPublic;

    private static readonly Type? ScopeType = ResolveScopeType();

    // scope 是库的内部类型，只能按运行时类型反射；AOT 若把它裁掉，IsAvailable 会变 false 自动禁用垫片
#pragma warning disable IL2080
    private static readonly FieldInfo? StatePropertyField =
        ResolveField(ScopeType, "StateProperty", BindingFlags.Static | BindingFlags.NonPublic);

    private static readonly FieldInfo? RegisteredBlocksField =
        ResolveField(ScopeType, "registeredBlocks", InstanceNonPublic);
#pragma warning restore IL2080

    internal static readonly bool IsAvailable =
        typeof(AvaloniaProperty).IsAssignableFrom(StatePropertyField?.FieldType)
        && RegisteredBlocksField?.FieldType == typeof(HashSet<MarkdownTextBlock>);

    private static bool _warned;
    private static bool _failed;

    /// <summary>
    /// 清空 <paramref name="scopeRoot"/> 上选区作用域的文字块登记表
    /// </summary>
    /// <param name="scopeRoot">选区作用域根（标了 IsSelectionScope 的那个）</param>
    public static void Trim(Visual scopeRoot)
    {
        if (!IsAvailable)
        {
            WarnOnce("LiveMarkdown internals changed, selection scope registry shim disabled");
            return;
        }

        // 只在界面线程上动库的集合；后台误调直接放弃，下次界面线程更新还会再清
        if (!Dispatcher.UIThread.CheckAccess()) return;

        try
        {
            AvaloniaProperty stateProperty = (AvaloniaProperty)StatePropertyField!.GetValue(null)!;
            object? scope = scopeRoot.GetValue(stateProperty);
            if (scope is null) return;

            ((HashSet<MarkdownTextBlock>)RegisteredBlocksField!.GetValue(scope)!).Clear();
        }
        catch (Exception e)
        {
            if (_failed) return;
            _failed = true;
            Log.Warning($"Selection scope registry trim failed: {e.Message}");
        }
    }

    private static Type? ResolveScopeType()
    {
        try
        {
            return typeof(MarkdownRenderer).Assembly.GetType("LiveMarkdown.Avalonia.MarkdownSelectionScope");
        }
        catch
        {
            return null;
        }
    }

    private static FieldInfo? ResolveField(Type? type, string name, BindingFlags flags)
    {
        try
        {
            return type?.GetField(name, flags);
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
