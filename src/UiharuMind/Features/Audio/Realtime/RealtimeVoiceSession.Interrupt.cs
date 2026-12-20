using System;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.Core.Core.SimpleLog;

namespace UiharuMind.Features.Audio;

internal sealed partial class RealtimeVoiceSession
{
    /// <summary>手动打断：按固定顺序清理——过期 → 静音 → 停合成 → 取消 Agent 轮 → 回听</summary>
    public async Task RequestInterruptAsync()
    {
        if (_state is not (ERealtimeVoiceState.Thinking or ERealtimeVoiceState.Speaking)) return;
        int gen = Volatile.Read(ref _generation);
        if (gen != _generation) return;
        try
        {
            Interlocked.Increment(ref _generation); // 1. 先让在途回调过期
            SetState(ERealtimeVoiceState.Interrupted); // 2. 瞬时态

            _turnCts?.Cancel(); // 3. 停合成/播放/读句
            _output?.Clear();
            _inTurn = false; // 4. 清话轮与判停
            _commitPending = false;
            _turnBuffer.Reset();

            await _binding.InterruptTurnAsync().ConfigureAwait(false); // 5. 取消仍在跑的 Agent 轮
            await Task.Delay(_settings.ResumeListeningDelayMs).ConfigureAwait(false); // 6. 回听保护窗
            SetState(ERealtimeVoiceState.Idle); // 7. 按钮打断不携带候选段
        }
        catch (Exception e)
        {
            Log.Warning($"Realtime interrupt failed: {e.Message}");
            if (gen == Volatile.Read(ref _generation)) SetState(ERealtimeVoiceState.Idle);
        }
    }
}
