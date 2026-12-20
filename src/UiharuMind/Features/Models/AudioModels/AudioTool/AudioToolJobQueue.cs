using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UiharuMind.Generated;
using UiharuMind.Shared.Services;

namespace UiharuMind.Features.Models.AudioModels.AudioTool;

/// <summary>
/// 音频后台活的队列：一次跑一单，单与单互不取消。串行是给本地引擎留的——换模型要重启服务，
/// 并行会互相踢掉。取消只由数据层的 Stop 触发，跟页签、窗口都不挂钩
/// </summary>
internal sealed class AudioToolJobQueue
{
    private readonly Queue<Job> _pending = new();
    private readonly IMessageService _messages;
    private CancellationTokenSource? _running;
    private bool _pumping;
    private bool _isWorking;

    private sealed record Job(Func<CancellationToken, Task> Work, LangKey Failure, TaskCompletionSource Done);

    public AudioToolJobQueue(IMessageService messages)
    {
        _messages = messages;
    }

    /// <summary>在途状态变了</summary>
    public event Action? StateChanged;

    /// <summary>还有活在排队或在跑</summary>
    public bool IsWorking
    {
        get => _isWorking;
        private set
        {
            if (_isWorking == value) return;
            _isWorking = value;
            StateChanged?.Invoke();
        }
    }

    /// <summary>入队，等这单跑完（含排队）</summary>
    public async Task RunAsync(Func<CancellationToken, Task> work, LangKey failure)
    {
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending.Enqueue(new Job(work, failure, done));
        IsWorking = true;
        _ = PumpAsync();
        await done.Task;
    }

    /// <summary>取消在跑的、丢掉排队的；这是唯一的取消入口</summary>
    public void CancelAll()
    {
        while (_pending.Count > 0) _pending.Dequeue().Done.TrySetResult();
        _running?.Cancel();
    }

    private async Task PumpAsync()
    {
        if (_pumping) return; //已有一单在跑，它跑完接着放下一单
        _pumping = true;
        try
        {
            while (_pending.Count > 0)
            {
                Job job = _pending.Dequeue();
                using CancellationTokenSource source = new();
                _running = source;
                try
                {
                    await job.Work(source.Token);
                    job.Done.TrySetResult();
                }
                catch (OperationCanceledException)
                {
                    job.Done.TrySetResult();
                }
                catch (Exception e)
                {
                    job.Done.TrySetResult();
                    _messages.ShowNotification(Loc.Text(job.Failure, e.Message), severity: MessageSeverity.Error);
                }
                finally
                {
                    _running = null;
                }
            }
        }
        finally
        {
            _pumping = false;
            IsWorking = false;
        }
    }
}
