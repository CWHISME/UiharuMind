using System;
using System.Collections.Generic;
using System.Reflection;
using Avalonia;
using Avalonia.VisualTree;
using LiveMarkdown.Avalonia;
using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Shared.Controls;

/// <summary>
/// 垫片：LiveMarkdown 在按下鼠标那一刻把选区作用域里的文字块存成快照，
/// 整个拖动期间不再刷新——中途新建出来的块不在快照里，拖过去选不上，松手重拖才接得上。
/// 这里替正处于按下交互中的渲染器按库的同一口径重取快照。
///
/// 2.5 起快照归 MarkdownSelectionScope 所有：renderer 的 _activeScopeBlocks 退化成转发属性，
/// scope 侧还有一份 blockIndices 索引表，换快照时必须一起重建。
/// 依赖库的私有成员：取不到就记一次警告、什么都不做（退回原行为）。上游修好后整个删掉。
/// </summary>
internal static class MarkdownSelectionSnapshotShim
{
    private const BindingFlags InstanceNonPublic = BindingFlags.Instance | BindingFlags.NonPublic;

    private static readonly PropertyInfo? RendererActiveBlocksProperty =
        typeof(MarkdownRenderer).GetProperty("_activeScopeBlocks", InstanceNonPublic);

    private static readonly FieldInfo? InteractionScopeField =
        typeof(MarkdownRenderer).GetField("interactionScope", InstanceNonPublic);

    private static readonly Type? ScopeType = InteractionScopeField?.FieldType;

    // scope 是库的内部类型，只能按运行时类型反射；AOT 若把它裁掉，IsAvailable 会变 false 自动禁用垫片
#pragma warning disable IL2080
    private static readonly PropertyInfo? ScopeActiveBlocksProperty =
        ScopeType?.GetProperty("ActiveBlocks", InstanceNonPublic);

    private static readonly FieldInfo? ScopeBlockIndicesField =
        ScopeType?.GetField("blockIndices", InstanceNonPublic);
#pragma warning restore IL2080

    internal static readonly bool IsAvailable =
        RendererActiveBlocksProperty?.PropertyType == typeof(MarkdownTextBlock[])
        && InteractionScopeField is not null
        && ScopeActiveBlocksProperty?.PropertyType == typeof(MarkdownTextBlock[])
        && ScopeBlockIndicesField?.FieldType == typeof(Dictionary<MarkdownTextBlock, int>);

    private static bool _warned;

    /// <summary>
    /// 在 <paramref name="renderers"/> 里找到正处于按下交互中的那个（快照非空：按下即取、松开即清，
    /// 包括还没拖过阈值的那一段），把它的快照换成 <paramref name="scopeRoot"/> 下此刻的全部文字块
    /// </summary>
    /// <param name="scopeRoot">选区作用域根（标了 IsSelectionScope 的那个）</param>
    /// <param name="renderers">作用域里的渲染器</param>
    public static void RefreshActive(Visual scopeRoot, IEnumerable<MarkdownRenderer> renderers)
    {
        if (!IsAvailable)
        {
            if (_warned) return;
            _warned = true;
            Log.Warning("LiveMarkdown internals changed, cross-chunk drag selection shim disabled");
            return;
        }

        try
        {
            foreach (MarkdownRenderer renderer in renderers)
            {
                // 快照非空即正处于按下交互，包括还没拖过阈值的那一段
                if (RendererActiveBlocksProperty!.GetValue(renderer) is null) continue;

                object? scope = InteractionScopeField!.GetValue(renderer);
                if (scope is null) continue;

                MarkdownTextBlock[] blocks = CollectVisibleBlocks(scopeRoot).ToArray();
                ScopeActiveBlocksProperty!.SetValue(scope, blocks);

                // 索引表跟着换：库内 ComparePositions 靠它给快照外的块兜底排序
                Dictionary<MarkdownTextBlock, int> indices = new(blocks.Length);
                for (int i = 0; i < blocks.Length; i++) indices[blocks[i]] = i;
                ScopeBlockIndicesField!.SetValue(scope, indices);
                return;
            }
        }
        catch (Exception e)
        {
            // 反射 + 活树遍历：库改实现或布局中途树突变时不能把拖选搞炸，退回库原行为
            Log.Warning($"Cross-chunk drag selection refresh failed: {e.Message}");
        }
    }

    // 同库里 GetVisibleMarkdownTextBlockDescendants：先序遍历，跳过不可见子树，收可见的文字块
    private static List<MarkdownTextBlock> CollectVisibleBlocks(Visual root)
    {
        List<MarkdownTextBlock> blocks = new();
        Collect(root, blocks);
        return blocks;
    }

    private static void Collect(Visual visual, List<MarkdownTextBlock> blocks)
    {
        if (!visual.IsEffectivelyVisible) return;
        if (visual is MarkdownTextBlock { IsVisible: true } block) blocks.Add(block);
        foreach (Visual child in visual.GetVisualChildren()) Collect(child, blocks);
    }
}
