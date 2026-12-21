using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using UiharuMind.Shared.Controls;

namespace UiharuMind.App.Tests.Headless;

/// <summary>
/// HoldButton：短按触发 Command（原 ThemedIconButton 的点击），长按触发 HoldCommand。
/// M1 用它替换麦克风按钮后两种手势都失效，这里把两类点击都钉住。
/// </summary>
[Collection(HeadlessCollection.Name)]
public class HoldButtonTests
{
    private sealed class CountingCommand : ICommand
    {
        public int Count { get; private set; }
        public event EventHandler? CanExecuteChanged;
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => Count++;
        public void Raise() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }

    private static (Window window, HoldButton button, CountingCommand click, CountingCommand hold) NewButton()
    {
        CountingCommand click = new();
        CountingCommand hold = new();
        HoldButton button = new()
        {
            Width = 32, Height = 32,
            Command = click,
            HoldCommand = hold,
            HoldDuration = TimeSpan.FromMilliseconds(80),
        };
        Window window = new() { Width = 200, Height = 200, Content = button };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        return (window, button, click, hold);
    }

    /// <summary>短按（按下立刻松开）触发 Click → Command，不触发 HoldCommand</summary>
    [Fact]
    public void ShortPress_FiresCommand_NotHold() => HeadlessUi.Run(() =>
    {
        var (window, button, click, hold) = NewButton();
        Point p = button.Bounds.Center;
        window.MouseDown(p, MouseButton.Left);
        window.MouseUp(p, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(1, click.Count);
        Assert.Equal(0, hold.Count);
    });

    /// <summary>长按超过阈值触发 HoldCommand，释放不再误触发短按 Command</summary>
    [Fact]
    public void LongPress_FiresHoldCommand_NotClick() => HeadlessUi.Run(() =>
    {
        var (window, button, click, hold) = NewButton();
        Point p = button.Bounds.Center;
        window.MouseDown(p, MouseButton.Left);
        var timerField = typeof(HoldButton).GetField("_timer",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(timerField?.GetValue(button)); // 按下后长按计时器应已启动

        // 无头环境下 DispatcherTimer 不自行推进，直接触发它的 Tick 等价于阈值到达
        var timer = (DispatcherTimer)timerField!.GetValue(button)!;
        var onHold = typeof(HoldButton).GetMethod("OnHoldTimer",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        onHold.Invoke(button, [timer, EventArgs.Empty]);
        window.MouseUp(p, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(1, hold.Count);
        Assert.Equal(0, click.Count);
    });
}
