/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using System.Collections.Concurrent;

namespace UiharuMind.Core.AI.Execution.Assembly;

/// <summary>
/// 同一档配了多个模型时怎么取：<b>优先挑空闲的，全忙才依次取</b>（ADR 0111 及后续修订）。
///
/// 起因很具体：主代理一轮里连着派出几个子代理，它们全落在设置页配的那一个模型上，
/// 而供应商的并发额度就那么几条——于是几个子代理互相排队，看起来就是「一委派就卡」。
/// 单纯依次取不够：一个慢子代理还占着 A 时，第二趟照样轮到 A，照样排队。
/// 所以先扫一遍候选，挑第一个「钉得住且此刻没在忙」的；一条空闲的都没有，才退回依次取。
///
/// 游标<b>按档各一份</b>（通用 / 整理 / 探索 / 评审 / 设计互不干扰）且进程内共享：同一档的两次派活，
/// 无论来自哪个会话、哪条线程，都接着上一次往下取（<see cref="Interlocked"/> 保证只推进一次）。
/// 忙闲判据只改变「从游标起点起挑哪一条」，<b>不改变推进张数</b>——一次派活仍是一张票。
///
/// 取用时跳过<b>钉不住的</b>（判据由调用方给，见 <c>LlmModelPinProbe.Pin</c>）：
/// 本地模型没起来、名字已不在模型库里都属此列。全都钉不住才返回 null，交回调用方回落派活者/全局模型。
///
/// 忙闲判据也由调用方给（<c>ISubAgentModelBusyProbe</c>，见 <c>SubAgentModelChooser</c>）：
/// 这里只认「名字在忙集合里」这一个信号，不看负载数值，也不猜谁快要跑完。
/// </summary>
internal static class SubAgentModelRotation
{
    private static readonly ConcurrentDictionary<ESubAgentType, Cursor> Cursors = new();

    /// <summary>
    /// 从游标起点起，取第一条钉得住且空闲的模型名；全忙则退回第一条钉得住的。
    /// </summary>
    /// <param name="type">子代理档，游标按它分开</param>
    /// <param name="candidates">配置的模型名，按用户配置的顺序</param>
    /// <param name="usable">判据：给一个模型名，钉得住就返回规范化后的名字，否则 null</param>
    /// <param name="busy">此刻忙着的模型名；为 null 表示没有人在忙（退化为纯依次取）</param>
    /// <returns>选中的模型名；没有候选、或全都不钉不住时为 null（跟随派活者/全局）</returns>
    internal static string? Next(ESubAgentType type, IReadOnlyList<string> candidates, Func<string, string?> usable,
        IReadOnlySet<string>? busy = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(usable);
        if (candidates.Count == 0) return null;

        int start = Cursors.GetOrAdd(type, static _ => new Cursor()).Advance(candidates.Count);
        string? firstUsable = null; //全忙时的退路：轮转本该选中的那一条
        for (int offset = 0; offset < candidates.Count; offset++)
        {
            string name = candidates[(start + offset) % candidates.Count];
            if (usable(name) is not { } picked) continue;
            firstUsable ??= picked;
            // 忙集合里是规范化后的模型名，用 picked 比（usable 可能做了 trim）
            if (busy is null || !busy.Contains(picked)) return picked;
        }

        // 能钉住的都在忙 → 退回轮转起点那条，而不是 null（null 会错误地跟随主代理）
        return firstUsable;
    }

    /// <summary>把游标复位到各自的第一条。给测试用：进程内状态不该跨用例泄漏</summary>
    internal static void Reset() => Cursors.Clear();

    /// <summary>一档的游标。取号用 <see cref="Interlocked"/> 递增，负溢出按无符号取模</summary>
    private sealed class Cursor
    {
        private int _ticket = -1; //从 -1 起，第一次推进正好落在 0（配置里的第一条）

        public int Advance(int count)
        {
            int ticket = Interlocked.Increment(ref _ticket);
            return (int)((uint)ticket % (uint)count);
        }
    }
}
