/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 ****************************************************************************/

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System;
using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using UiharuMind.Shared.Controls;
using UiharuMind.Shared.Diagnostics;
using UiharuMind.Shared.Shell;
using UiharuMind.Shared.Utils;
using UiharuMind.Features.Audio;
using UiharuMind.Core.Core;
using Microsoft.Extensions.DependencyInjection;

namespace UiharuMind.Features.Conversation;

/// <summary>
/// 通用会话组件(以 ChatView 为模板):头部/消息流/composer 三段式,
/// 经 HeaderExtra / ComposerTop / ComposerTools / EmptyContent 四个内容槽由宿主页定制。
/// 绑定契约为 ConversationViewModel;特型条目模板由宿主页资源提供。
/// </summary>
public partial class ConversationView : UserControl
{
    public static readonly StyledProperty<object?> HeaderExtraProperty =
        AvaloniaProperty.Register<ConversationView, object?>(nameof(HeaderExtra));

    public static readonly StyledProperty<object?> ComposerTopProperty =
        AvaloniaProperty.Register<ConversationView, object?>(nameof(ComposerTop));

    public static readonly StyledProperty<object?> ComposerToolsProperty =
        AvaloniaProperty.Register<ConversationView, object?>(nameof(ComposerTools));

    public static readonly StyledProperty<object?> EmptyContentProperty =
        AvaloniaProperty.Register<ConversationView, object?>(nameof(EmptyContent));

    /// <summary>头部右侧动作区内容</summary>
    public object? HeaderExtra
    {
        get => GetValue(HeaderExtraProperty);
        set => SetValue(HeaderExtraProperty, value);
    }

    /// <summary>输入框上方内容(如附件 chips)</summary>
    public object? ComposerTop
    {
        get => GetValue(ComposerTopProperty);
        set => SetValue(ComposerTopProperty, value);
    }

    /// <summary>composer 工具行内容(模式/权限/附件按钮等)</summary>
    public object? ComposerTools
    {
        get => GetValue(ComposerToolsProperty);
        set => SetValue(ComposerToolsProperty, value);
    }

    /// <summary>消息为空时的引导内容</summary>
    public object? EmptyContent
    {
        get => GetValue(EmptyContentProperty);
        set => SetValue(EmptyContentProperty, value);
    }

    /// <summary>离顶多少像素以内算"滚到顶了"。留一点余量,让续窗在用户撞到顶之前就开始</summary>
    private const double EarlierLoadThreshold = 32.0;

    private readonly ScrollViewerAutoScrollHolder _autoScrollHolder;
    private readonly ConversationCardViewport _cardViewport;
    private readonly ConversationSearchJump _searchJump;
    private readonly ConversationLatestNavigator _latest;
    private bool _isCardSweepScheduled; //已排了一次视口清扫,合并同一帧内的多次滚动通知
    private ConversationViewModel? _scheduledRealize; //已为哪个实例排了一次“刚画了新条目”的转档
    private ConversationViewModel? _viewModel;
    private readonly ViewerThumbDrag _thumbDrag;
    private bool _isLoadingEarlier; //正在续一窗更早的消息(防抖)
    private TextBoxDictationTarget? _dictationTarget;
    private ComposerDictationViewData? _dictation;

    public ConversationView()
    {
        long ctorBegin = global::UiharuMind.Core.Core.Diagnostics.StartupPhaseProbe.Begin();
        InitializeComponent();
        _autoScrollHolder = new ScrollViewerAutoScrollHolder(Viewer);
        _cardViewport = new ConversationCardViewport(Viewer, MessageList);
        _searchJump = new ConversationSearchJump(Viewer, MessageList, _cardViewport, _autoScrollHolder,
            PrependKeepingViewport, SearchPanelInset, () => _viewModel?.LoadLaterMessages() == true);
        _latest = new ConversationLatestNavigator(Viewer, JumpToLatestButton, _autoScrollHolder, ScrollToBottom,
            ScheduleCardSweep);
        Viewer.ScrollChanged += OnViewerScrollChanged;
        _thumbDrag = new ViewerThumbDrag(Viewer, PageEarlierWhileDragging, TryScheduleLoadEarlier);
        // 探针关着时连事件都不挂:布局回调是每次布局都会跑的路径,不该为一个默认关闭的诊断付钱
        if (StreamPerfProbe.IsEnabled) Viewer.LayoutUpdated += OnViewerLayoutUpdated;
        DataContextChanged += OnDataContextChanged;
        InputBox.PastingFromClipboard += OnPastingFromClipboard;
        // 整块会话区域都接受文件拖放(不只是输入区):消息流、空白、头部都能放手,
        // 统一进附件盘/输入框。非文件拖放(文本等)仍交给子控件自己处理,见 OnDragOver
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);

        // 点名补全:↑↓ 与 Esc 没有对应的 KeyBinding,走路由事件即可。
        // 回车与 Tab 则相反——它们绑在输入框的 KeyBindings 上,而 Avalonia 由
        // KeyboardDevice.ProcessRawEvent 沿视觉父链在 raise 路由事件之前就处理掉 KeyBindings,
        // 因此那两个键是在 SendMessage/InputExtra 命令入口改道的,不在这里。
        // 发送是 Ctrl+Enter(KeyBinding),裸回车在补全关闭时落回 TextBox 默认换行,
        // 补全开着时由下面的回车分支兜底采纳候选
        ComposerBorder.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
        SkillPicker.PointerReleased += OnSkillPickerPointerReleased;
        InputBox.PropertyChanged += OnInputBoxPropertyChanged; //@ 补全要知道光标在哪
        // Ctrl/⌘+F 打开会话内搜索。隧道阶段拦:焦点在输入框里时也得认
        AddHandler(KeyDownEvent, OnViewKeyDown, RoutingStrategies.Tunnel);
        global::UiharuMind.Core.Core.Diagnostics.StartupPhaseProbe.End("page/conversationview-ctor", ctorBegin);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachDictation();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachDictation();
        base.OnDetachedFromVisualTree(e);
    }

    // 输入框就是听写的去向：按钮与按住说话都往这里填。无头测试没有服务容器，按钮就不出现
    private void AttachDictation()
    {
        if (_dictation != null || App.Services?.GetService<IDictationService>() is not { } service) return;
        _dictationTarget = new TextBoxDictationTarget(InputBox, service);
        _dictation = new ComposerDictationViewData(service, _dictationTarget, () => SettingConfig.Current);
        DictationButton.Content = _dictation;
        DictationButton.IsVisible = true;
    }

    private void DetachDictation()
    {
        _dictation?.Dispose();
        _dictationTarget?.Dispose();
        _dictation = null;
        _dictationTarget = null;
        DictationButton.Content = null;
        DictationButton.IsVisible = false;
    }

    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.F || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0) return;
        if (DataContext is not ConversationViewModel vm) return;

        vm.Search.Open();
        e.Handled = true;
    }

    /// <summary>
    /// 上下文面板打开：草稿估算与上限区间都在这一刻现算。
    ///
    /// 草稿只在打开时数一次（跟着打字实时数就是整段全文重算）；下限则要按此刻的占用算——
    /// 面板可能开了很久，占用早不是打开那一刻的数了
    /// </summary>
    private void OnUsageFlyoutOpened(object? sender, EventArgs e)
    {
        if (DataContext is not ConversationViewModel vm) return;
        vm.Usage.CountDraft(vm.InputText);
        vm.Budget.Refresh();
    }

    // 搜索栏浮在消息流上,跳到的卡要落在它下沿以下
    private double SearchPanelInset() =>
        SearchPanel.IsVisible ? SearchPanel.TranslatePoint(new Point(0, SearchPanel.Bounds.Height), Viewer)?.Y ?? 0 : 0;

    private void OnSearchJumpRequested(Core.AI.Chat.Search.SessionSearchHit hit)
    {
        if (_viewModel is not { IsSessionLoading: false } vm) return;
        _ = _searchJump.JumpAsync(vm.SearchNavigator, hit, x => ReferenceEquals(_viewModel?.SearchNavigator, x));
    }

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not ConversationViewModel vm || !vm.Palette.IsPickerOpen) return;

        switch (e.Key)
        {
            case Key.Down:
                vm.Palette.MoveSelection(1);
                break;
            case Key.Up:
                vm.Palette.MoveSelection(-1);
                break;
            case Key.Escape:
                vm.Palette.Dismiss();
                break;
            case Key.Enter:
                if (!vm.AcceptCandidate()) return;
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OnSkillPickerPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        // 选中在 PointerPressed 阶段已经落到 SelectedIndex,这里直接采纳
        if (DataContext is ConversationViewModel vm) vm.AcceptCandidate();
    }

    /// <summary>采纳补全后把焦点与光标交还输入框（落在补进去的那段之后），否则用户得自己点一下才能接着写</summary>
    private void OnCandidateAccepted(int caret)
    {
        InputBox.Focus();
        InputBox.CaretIndex = Math.Clamp(caret, 0, InputBox.Text?.Length ?? 0);
    }

    private void OnInputBoxPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBox.CaretIndexProperty && DataContext is ConversationViewModel vm)
        {
            vm.OnComposerCaretChanged(InputBox.CaretIndex);
        }
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel != null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.Palette.CandidateAccepted -= OnCandidateAccepted;
            _viewModel.Search.JumpRequested -= OnSearchJumpRequested;
            _viewModel.ReturnedToLatest -= OnReturnedToLatest;
            _viewModel.SearchRevealRequested -= OnSearchRevealRequested;
            _viewModel.Items.CollectionChanged -= OnItemsChanged;
            _viewModel.IsStuckToBottomSource = null;
        }

        _viewModel = DataContext as ConversationViewModel;
        _latest.Bind(_viewModel);
        if (_viewModel != null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.Palette.CandidateAccepted += OnCandidateAccepted;
            _viewModel.Search.JumpRequested += OnSearchJumpRequested;
            _viewModel.ReturnedToLatest += OnReturnedToLatest;
            _viewModel.SearchRevealRequested += OnSearchRevealRequested;
            _viewModel.Items.CollectionChanged += OnItemsChanged;
            // 滚动状态只有本视图知道,而运行期裁剪要靠它决定能不能裁(见 ConversationItemWindowTrimmer)
            _viewModel.IsStuckToBottomSource = () => _autoScrollHolder.IsStuckToBottom;

            // 换会话就恢复跟底。Viewer 与跟底状态是全局唯一那一份,上一个会话里"用户上滚过"
            // 这件事不该跟着传给下一个——空态尤其:它没有内容可贴底,也就没有那次
            // AnchorToBottom 帮它恢复,而首轮回复要靠跟底才跟得上
            _autoScrollHolder.Resume();

            // 切回一个缓存实例(后台跑着的那些)是**不走加载的**:IsSessionLoading 一次都不翻,
            // 于是下面那个处理器收不到通知,贴底与实体化整个丢掉——而 Viewer 与跟底状态
            // 是全局唯一那一份,还留着上一个会话的 offset。这里补上
            if (_viewModel is { IsSessionLoading: false } cached && cached.Items.Count > 0) ScheduleSettle(cached);
        }
    }

    /// <summary>
    /// 首启补一次贴底与实体化。
    ///
    /// 会话是在 <c>ConversationPageDataBase</c> 的构造里就即发即忘启动加载的，视图晚于它创建，
    /// 所以首次打开时 <c>IsSessionLoading</c> 那次翻转很可能<b>没人在听</b>——
    /// <see cref="OnViewModelPropertyChanged"/> 收不到，那一次的贴底与同步实体化就整个丢了，
    /// 表现为第一次打开先显示原文再变 markdown、之后切换都正常。
    /// </summary>
    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        if (_viewModel is not { IsSessionLoading: false } vm || vm.Items.Count == 0) return;

        SettleNow(vm);
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // 会话构建完成后恢复跟底。不能在集合 Reset 时恢复——
        // 清空布局把 Offset 钳回去的事件可能晚于 Reset 到达,会把刚恢复的跟随再关掉;
        // 构建完成之后只剩内容增长事件,跟随不会再被误关
        if (e.PropertyName == nameof(ConversationViewModel.IsSessionLoading) &&
            _viewModel is { IsSessionLoading: false } vm)
        {
            SettleNow(vm);
        }

        if (e.PropertyName == nameof(ConversationViewModel.HasLaterMessages)) _latest.OnDetachedChanged();
    }

    /// <summary>
    /// 条目集合变了（历史追加、实时流、对账补画、整窗重放都走这里）。
    ///
    /// 这几条路都不经过落位：不翻 <c>IsSessionLoading</c>、也不换 DataContext，于是「贴底 +
    /// 视口内当场转 markdown」一次都不跑。不补的话新气泡停在纯文本档，靠全局队列每帧放行一个
    /// —— 看着就是先原文再 markdown，一次补六七条时还一帧一格地往上长。
    ///
    /// 合并成一次（同一批可能连着变好几次）并排到 <see cref="DispatcherPriority.Normal"/>：
    /// 它高于 Render，中间不会先画出一帧原文（与 <see cref="ScheduleSettle"/> 同一套理由）。
    /// </summary>
    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_viewModel is not { } vm) return;
        // 已为这个实例排过就不再排；换了实例则各自排各自的一份，旧的落到执行时自己退让
        if (ReferenceEquals(_scheduledRealize, vm)) return;
        _scheduledRealize = vm;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_scheduledRealize, vm)) _scheduledRealize = null;
            if (!ReferenceEquals(_viewModel, vm)) return; //轮到时已经换会话了,这一份属于旧的实例
            if (vm.Items.Count == 0) return;

            // 新容器的几何要等一次布局才算得出来，否则“在不在视口里”会判成不在，
            // 新气泡就永远轮不到当场转档
            Viewer.UpdateLayout();
            // 跟底的时候要先把新内容带进视口：自动跟底排在 Loaded，低于本回调的 Normal，
            // 此刻 Offset 还是旧的——一补六七条时只有紧接旧末尾那一条在视口内，剩下几条
            // 都要等贴底之后那次 Background 清扫，一帧一格地闪。
            // 不跟底就不动 Offset：用户正上滚读旧消息，不该被抽回底部
            if (_autoScrollHolder.IsStuckToBottom)
            {
                ScrollToBottom();
                Viewer.UpdateLayout(); //贴底后视口换了内容,让新的几何落地
            }

            _cardViewport.RealizeVisible();
        }, DispatcherPriority.Normal);
    }

    private void OnJumpToLatestClick(object? sender, RoutedEventArgs e) => _latest.JumpToLatest();

    /// <summary>从旧消息那段回到了最新：条目整窗换成了末尾首屏，与切回会话同一套落位</summary>
    private void OnReturnedToLatest()
    {
        if (_viewModel is { } vm) ScheduleSettle(vm);
    }

    /// <summary>
    /// 换 DataContext 之后再落位。
    ///
    /// <b>不能在 <c>DataContextChanged</c> 里当场做。</b>那一刻 <c>MessageList.ItemsSource</c>
    /// 还是上一个会话的集合——Avalonia 把本控件的 <c>DataContextChanged</c> 排在子控件绑定
    /// 更新<b>之前</b>（实测：事件里读到的是 null，赋值语句返回后才是新集合）。当场贴底就是
    /// 贴在旧内容上，等绑定落地、列表整体重建，offset 成了陈旧值，看着就是「从底部闪上来又弹回去」。
    ///
    /// 优先级取 <see cref="DispatcherPriority.Normal"/>(8)：它是个新的派发任务，绑定必已落地；
    /// 而它<b>高于</b> <see cref="DispatcherPriority.Render"/>(4)，中间不会渲染出错的一帧。
    /// 换成 <c>Loaded</c>(1) 或 <c>Background</c>(-2) 都低于 Render，那才会先画错一帧再纠正
    /// （<see cref="AnchorToBottom"/> 注释里记的就是这个坑）。
    /// </summary>
    /// <param name="vm">已就绪的视图模型</param>
    private void ScheduleSettle(ConversationViewModel vm)
    {
        long queuedAt = global::UiharuMind.Core.Core.Diagnostics.StartupPhaseProbe.Begin();
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_viewModel, vm)) return;

            global::UiharuMind.Core.Core.Diagnostics.StartupPhaseProbe.End("conversation/settle-delay", queuedAt);
            SettleNow(vm);
        }, DispatcherPriority.Normal);
    }

    /// <summary>
    /// 让消息列表就位：同步贴到底并把可见那一屏转完，恢复自动跟底，再把不足一屏的部分补上。
    ///
    /// 三个调用点（首启、加载完成、切回缓存实例）此前各写一份，而<b>第三个当初漏了</b>——
    /// 收敛成一处，下一次加一个入口就不会再漏。切回缓存实例那一路必须经
    /// <see cref="ScheduleSettle"/> 进来，不能直接调本方法。
    /// </summary>
    /// <param name="vm">已就绪的视图模型</param>
    private void SettleNow(ConversationViewModel vm)
    {
        // 从跨会话搜索点进来的:照常落位,再打开会话内搜索跳过去(搜不到也已经落好了位)
        bool hasReveal = vm.HasPendingSearchReveal;
        // 切回一个停在旧消息那段的缓存实例:滚回上次跳到的那条,而不是贴到这一小段的底部
        if (!hasReveal && vm is { HasLaterMessages: true, SearchNavigator.Anchor: { } anchor })
        {
            _ = _searchJump.JumpAsync(vm.SearchNavigator, anchor, x => ReferenceEquals(_viewModel?.SearchNavigator, x));
            return;
        }

        long settleBegin = global::UiharuMind.Core.Core.Diagnostics.StartupPhaseProbe.Begin();
        AnchorToBottom();
        _autoScrollHolder.Resume();
        global::UiharuMind.Core.Core.Diagnostics.StartupPhaseProbe.End($"conversation/settle:items={vm.Items.Count}", settleBegin);
        ScheduleViewportTopUp(vm);
        if (hasReveal) ConsumeSearchReveal(vm);
    }

    /// <summary>
    /// 跨会话搜索要跳进本实例。装载中的由装载完成那次落位接手；已就位的排到绑定落地之后再取——
    /// 刚换绑过来的话那次落位也已经排上了，它先到就由它取走（先落位再跳），这里取空
    /// </summary>
    private void OnSearchRevealRequested()
    {
        if (_viewModel is not { IsSessionLoading: false } vm) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_viewModel, vm)) ConsumeSearchReveal(vm);
        }, DispatcherPriority.Normal);
    }

    // 取走待跳的那条并交给会话内搜索;两个入口(落位、已就位时的通知)谁先到谁取,后到的取空
    private static void ConsumeSearchReveal(ConversationViewModel vm)
    {
        if (vm.TakeSearchReveal() is { } reveal) _ = vm.Search.OpenAtAsync(reveal);
    }

    /// <summary>
    /// 贴底之后把不足一屏的部分补上。
    ///
    /// 切会话的冻结压倒性地在布局上（见 <see cref="AnchorToBottom"/> 的实测），所以关键路径上
    /// 只给一屏：加载路径给首屏（<c>HistoryWindow.FirstScreenSize</c>），切回缓存实例则由运行期裁剪
    /// 压到首屏量级（<c>ConversationItemWindowTrimmer.DefaultBackgroundMaxItems</c>）。
    /// 两条路径欠下的都在这里还——用户已经看见内容了，这段布局落在他读第一屏的时间里。
    /// 排到 Background 而不是当场做：当场做等于没分批
    /// </summary>
    private void ScheduleViewportTopUp(ConversationViewModel vm)
    {
        const int maxTopUpPasses = 4;

        Dispatcher.UIThread.Post(() =>
        {
            // 期间可能已经换了会话:那份补齐属于旧的视图模型,别插到新会话的列表上。
            // 不能用 _isLoadingEarlier 挡在派发之前——那样会连着把下一个会话的补齐也吞掉
            if (!ReferenceEquals(_viewModel, vm)) return;

            long topUpBegin = global::UiharuMind.Core.Core.Diagnostics.StartupPhaseProbe.Begin();
            int topUpPasses = 0;
            for (int pass = 0; pass < maxTopUpPasses; pass++)
            {
                topUpPasses++;
                // 已够一屏就能滚:剩下的交给"滚到顶自动续窗",不用在这里多插一次布局
                if (Viewer.Extent.Height > Viewer.Viewport.Height) break;

                // 与"滚到顶自动续窗"互斥:补齐期间来的滚动不该再续一窗(标志由补偿路径解锁)
                _isLoadingEarlier = true;
                // 先还首屏那笔账,不够一屏再按窗续。续窗这一路是必须的兜底:
                // 运行期裁剪之后首屏账已经清零(SetStart),而裁到不足一屏就滚不动,
                // 滚不动则 OnViewerScrollChanged 那条自动续窗永远不触发——更早的消息就再也回不来了
                if (!PrependKeepingViewport(() => vm.FillFirstWindow() || vm.LoadEarlierMessages())) break;
            }

            global::UiharuMind.Core.Core.Diagnostics.StartupPhaseProbe.End($"conversation/topup:passes={topUpPasses},items={MessageList.ItemCount}", topUpBegin);
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// 滚到顶自动续一窗更早的消息。取代原先那个「加载更早」按钮——要用户自己去点才回得去，
    /// 是长会话里最难用的一处。
    /// </summary>
    private void OnViewerScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        // 只有视口真的挪过才值得清扫。流式期间每来一段正文都会抬高 extent 并发一次本事件,
        // 而那不改变任何卡片与视口的距离——跟底那一路 offset 会跟着动,照样清扫（ADR 0041）
        if (e.OffsetDelta.Y != 0 || e.ViewportDelta.Y != 0) ScheduleCardSweep();
        _latest.UpdateButton();

        // extent 增长是"内容变多要贴底",不是"用户滚到顶"。初始贴底时 AnchorToBottom 第一次
        // UpdateLayout 会让 extent 首度长高,此刻 Offset 还在顶部(0),若不当心会把这一窗续掉,
        // 表现为首屏 5 条贴完底后进度条又涨成 10 条
        if (e.ExtentDelta.Y > 0) return;
        TryScheduleLoadEarlier();
        _latest.TryLoadLater();
    }

    /// <summary>
    /// 按住滑块停在顶部时连续往前翻：每次续一窗、<b>不补偿 Offset</b>，视口直接落到新一窗的开头。
    ///
    /// 不能沿用滚轮那条补偿路径。补偿把 Offset 补成「前插高度」，而滑块位置是 Offset 占可滚范围的比例——
    /// 前插那段越高，滑块就被推得越靠下；Thumb 却保留着按下时的抓点，指针得先追上滑块被推开的那段距离
    /// 才能接着拖。实测一次前插就把滑块从顶部推到轨道六成处，连续两三次指针撞到屏幕顶，再也拖不动，
    /// 看着就是「进度条跑到底下、只能滚轮」。不补偿则 Offset 留在顶部、滑块留在指针下面；
    /// 拖动本来就是在快速掠过内容，视口这一跳不突兀。松手后回到补偿那一路（见 <see cref="TryScheduleLoadEarlier"/>）
    /// </summary>
    private void PageEarlierWhileDragging()
    {
        if (_isLoadingEarlier || !CanLoadEarlierAtTop(out ConversationViewModel? vm)) return;
        if (!vm.LoadEarlierMessages()) return;

        // 当场排版并清扫:新一窗就在视口里要转 markdown,被挤下去的那些也该收成占位——
        // Offset 没动,不会有滚动通知替我们排清扫
        Viewer.UpdateLayout();
        _cardViewport.Sweep();
    }

    private void TryScheduleLoadEarlier()
    {
        if (_isLoadingEarlier || _thumbDrag.IsDragging || !CanLoadEarlierAtTop(out ConversationViewModel? vm)) return;

        // 不在滚动回调里当场做:前插要跟一次同步 UpdateLayout 才能算补偿量,
        // 而在 ScrollChanged 里同步跑整棵树的布局是自找麻烦。
        // 排到 Loaded 去做,整段落在同一个派发任务里——中间不会渲染出一帧错位的视口
        _isLoadingEarlier = true;
        Dispatcher.UIThread.Post(() => PrependKeepingViewport(vm.LoadEarlierMessages), DispatcherPriority.Loaded);
    }

    /// <summary>此刻停在顶部、且还有更早的历史可续</summary>
    private bool CanLoadEarlierAtTop([NotNullWhen(true)] out ConversationViewModel? vm)
    {
        vm = DataContext as ConversationViewModel;
        if (vm is not { HasEarlierMessages: true, IsSessionLoading: false }) return false;
        // 内容还没多到能滚就不续:此时 Offset 恒为 0,不判这一条会一路把整段历史续完
        if (Viewer.Extent.Height <= Viewer.Viewport.Height) return false;
        return Viewer.Offset.Y <= EarlierLoadThreshold;
    }

    /// <summary>
    /// 同步贴到底，并把可见那一屏的 markdown 一并转完。
    ///
    /// 两件事都必须同步做完再交出去：交给 <c>Loaded</c> 去贴底的话，布局与渲染的优先级
    /// 都高于它，中间必然先画出一帧顶部视口；而贴底后视口内那几条若留给逐帧放行的队列，
    /// 高度会一格一格长高，内容看着从底部闪出来。
    ///
    /// 转 markdown 会改高度、改高度会换掉视口内容，所以要迭代到稳定；
    /// <c>MaxSettlePasses</c> 是保险，防止病态内容把这里拖成死循环
    /// </summary>
    private void AnchorToBottom()
    {
        const int maxSettlePasses = 4;

        long anchorBegin = global::UiharuMind.Core.Core.Diagnostics.StartupPhaseProbe.Begin();

        // 这一段的开销压倒性地来自布局:实测两轮共 274ms,其中 231ms 是四次 UpdateLayout,
        // 实体化连 markdown 解析只占 43ms(解析本身仅 14ms)。试过把每轮的两次布局并成一次,
        // 三次实测 258/277/258ms —— 没有收益,因为钱都在"加了一窗条目之后的第一次布局"上,
        // 后续几次的 measure 缓存大多有效。而且那样会在高度变化后用过时的 extent 贴底。
        int passes = 0;

        for (int pass = 0; pass < maxSettlePasses; pass++)
        {
            passes++;
            Viewer.UpdateLayout(); //拿到真实高度
            ScrollToBottom();
            Viewer.UpdateLayout(); //贴底后视口换了内容,让新的几何落地
            if (!_cardViewport.RealizeVisible()) break;
        }

        ScrollToBottom();
        ScheduleCardSweep(); //贴底之后上面那些在 settle 过程中转过的卡片已经滚远了
        global::UiharuMind.Core.Core.Diagnostics.StartupPhaseProbe.End($"conversation/anchor:passes={passes},items={MessageList.ItemCount}", anchorBegin);
    }

    /// <summary>
    /// 安排一次视口清扫。合并成一个后台任务：一次滚动会连发好几个 <c>ScrollChanged</c>，
    /// 而清扫读的是几何，一帧读一次就够；放到 <c>Background</c> 也顺带避开了
    /// 「在滚动回调里当场动布局」那类麻烦。
    /// </summary>
    private void ScheduleCardSweep()
    {
        if (_isCardSweepScheduled) return;
        _isCardSweepScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            _isCardSweepScheduled = false;
            _cardViewport.Sweep();
        }, DispatcherPriority.Background);
    }

    private void ScrollToBottom()
    {
        Viewer.Offset = new Vector(Viewer.Offset.X,
            Math.Max(0, Viewer.Extent.Height - Viewer.Viewport.Height));
    }

    /// <summary>
    /// 前插一段历史，并按前插高度补偿 Offset 以保持视口内容不动。
    /// 跟底时同一个补偿量正好把视口留在底部，所以续窗与首屏补齐共用这一条路径
    /// </summary>
    /// <param name="prepend">真正做前插的动作（续更早 / 补齐首屏），什么都没插时返回 false</param>
    /// <returns>真的插了并补偿过返回 true（调用方据此决定要不要再补一轮）</returns>
    private bool PrependKeepingViewport(Func<bool> prepend)
    {
        try
        {
            double extentBefore = Viewer.Extent.Height;
            double offsetBefore = Viewer.Offset.Y;
            if (!prepend()) return false; //没插进东西就不必为补偿跑一次全量布局
            Viewer.UpdateLayout();
            Viewer.Offset = new Vector(Viewer.Offset.X, offsetBefore + Viewer.Extent.Height - extentBefore);
            return true;
        }
        finally
        {
            // 防抖:补偿之后 Offset 通常已经离开顶部,但新的一窗不足一屏高时它仍在顶部——
            // 再排一轮才解锁,免得一次滚动手势连锁把整段历史续完
            Dispatcher.UIThread.Post(() => _isLoadingEarlier = false, DispatcherPriority.Background);
        }
    }

    private void OnViewerLayoutUpdated(object? sender, EventArgs e)
    {
        StreamPerfProbe.ReportLayoutUpdated(_viewModel?.Items.Count ?? 0);
    }

    private async void OnPastingFromClipboard(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ConversationViewModel vm) return;

        // 剪贴板含图片:以内存字节加入附件,并拦截默认文本粘贴。
        // 取剪贴板图是"产出"语义,这张整屏级的位图归本方法所有,转成字节后当场释放——
        // 附件盘只吃字节,不留位图,所以没人会再用它
        using Bitmap? bitmap = await App.Clipboard.GetImageFromClipboard();
        if (bitmap == null) return;

        vm.Tray.AddAttachmentBytes(bitmap.BitmapToBytes());
        e.Handled = true;
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        // 只在文件拖放时介入:文本/URI 等拖放交由子控件(如输入框)自己决定,
        // 根控件把 effects 统一设成 None 会覆盖掉它们的处理。非文件拖放顺带收起残留在高亮
        bool isFile = e.DataTransfer.Formats.Any(f => f == DataFormat.File);
        DropOverlay.IsVisible = isFile;
        if (!isFile) return;
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        // DragLeave 是冒泡路由事件:指针在根内部跨过子控件边界也会冒泡上来,不能见着就收。
        // 只有指针真的离开整个会话区(位置超出本控件 bounds)才收起蒙版,否则内部移动会反复闪烁
        Point p = e.GetPosition(this);
        if (p.X < 0 || p.Y < 0 || p.X > Bounds.Width || p.Y > Bounds.Height)
            DropOverlay.IsVisible = false;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        DropOverlay.IsVisible = false;
        if (!e.DataTransfer.Formats.Any(f => f == DataFormat.File)) return;
        if (DataContext is not ConversationViewModel vm) return;

        foreach (var item in e.DataTransfer.Items)
        {
            if (item.TryGetRaw(DataFormat.File) is IStorageItem storageItem)
            {
                string? path = storageItem.TryGetLocalPath();
                if (string.IsNullOrEmpty(path)) continue;

                // 目录:不进附件盘(附件盘只收文件,目录没有可预览/可读取的内容),
                // 直接把路径文本附加到输入框,由用户自己决定何时发给谁
                if (Directory.Exists(path))
                {
                    vm.InputText = string.IsNullOrWhiteSpace(vm.InputText)
                        ? path
                        : $"{vm.InputText}\n{path}";
                    continue;
                }

                vm.Tray.AddAttachmentPath(path);
            }
        }

        e.Handled = true;
    }
}
