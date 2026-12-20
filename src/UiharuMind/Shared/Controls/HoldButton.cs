using System;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;

namespace UiharuMind.Shared.Controls;

/// <summary>
/// 指针按下计时区分短按与长按的图标按钮：短按触发 <see cref="Button.Command"/>，
/// 长按超过 <see cref="HoldDuration"/> 触发 <see cref="HoldCommand"/>。移出/失焦取消长按。
/// 不懂语音业务，只负责把两类点击分发出去。
/// </summary>
public class HoldButton : ThemedIconButton
{
    /// <summary>长按阈值</summary>
    public static readonly StyledProperty<TimeSpan> HoldDurationProperty =
        AvaloniaProperty.Register<HoldButton, TimeSpan>(nameof(HoldDuration), TimeSpan.FromMilliseconds(450));

    /// <summary>长按命令</summary>
    public static readonly StyledProperty<ICommand?> HoldCommandProperty =
        AvaloniaProperty.Register<HoldButton, ICommand?>(nameof(HoldCommand));

    /// <summary>长按阈值</summary>
    public TimeSpan HoldDuration
    {
        get => GetValue(HoldDurationProperty);
        set => SetValue(HoldDurationProperty, value);
    }

    /// <summary>长按命令</summary>
    public ICommand? HoldCommand
    {
        get => GetValue(HoldCommandProperty);
        set => SetValue(HoldCommandProperty, value);
    }

    private DispatcherTimer? _timer;
    private bool _holdFired;
    private bool _pressed;

    /// <summary>按下开始计时</summary>
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _pressed = true;
        _holdFired = false;
        _timer?.Stop();
        _timer = new DispatcherTimer { Interval = HoldDuration };
        _timer.Tick += OnHoldTimer;
        _timer.Start();
    }

    /// <summary>释放：长按已触发则吞掉短按</summary>
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        CancelTimer();
        bool wasPressed = _pressed;
        _pressed = false;
        if (_holdFired)
        {
            _holdFired = false;
            e.Handled = true;
            return;
        }
        // 短按交给基类触发 Command
        base.OnPointerReleased(e);
        _ = wasPressed;
    }

    /// <summary>指针离开控件取消长按（保留短按由基类处理）</summary>
    protected override void OnPointerExited(PointerEventArgs e)
    {
        CancelTimer();
        base.OnPointerExited(e);
    }

    private void OnHoldTimer(object? sender, EventArgs e)
    {
        CancelTimer();
        if (!_pressed) return;
        _holdFired = true;
        if (HoldCommand?.CanExecute(null) == true) HoldCommand.Execute(null);
    }

    private void CancelTimer()
    {
        if (_timer == null) return;
        _timer.Stop();
        _timer.Tick -= OnHoldTimer;
        _timer = null;
    }
}
