/****************************************************************************
 * Copyright (c) 2024 CWHISME
 *
 * UiharuMind v0.0.1
 *
 * https://wangjiaying.top
 * https://github.com/CWHISME/UiharuMind
 *
 * Latest Update: 2024.10.07
 ****************************************************************************/

using System;
using System.Collections.Generic;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.Threading;
using Markdig;
using Markdig.Syntax;
using LiveMarkdown.Avalonia;
using TextMateSharp.Grammars;
using UiharuMind.Core.AI.Execution.Files;
using UiharuMind.Core.Core.SimpleLog;
using UiharuMind.Shared.Services;
using UiharuMind.Shared.Utils;

namespace UiharuMind.Shared.Controls;

public partial class SimpleMarkdownViewer : UserControl
{
    /// <summary>
    /// 纯文本档：用一块纯文本代替 markdown 渲染。它是<b>用户偏好</b>，不该按
    /// "是否生成完毕"来切——正在看的恰恰是正在生成的那一条，延后渲染最难受的就是它。
    /// 勾上时渲染器一次都不会启动（见 <see cref="Realize"/>）。
    /// </summary>
    public static readonly StyledProperty<bool> IsPlaintextProperty =
        AvaloniaProperty.Register<SimpleMarkdownViewer, bool>(nameof(IsPlaintext));

    public static readonly StyledProperty<string> MarkdownTextProperty =
        AvaloniaProperty.Register<SimpleMarkdownViewer, string>(nameof(MarkdownText));

    public bool? IsPlaintext
    {
        get => GetValue(IsPlaintextProperty);
        set => SetValue(IsPlaintextProperty, value);
    }

    public string MarkdownText
    {
        get => GetValue(MarkdownTextProperty);
        set => SetValue(MarkdownTextProperty, value);
    }

    /// <summary>
    /// 排队等待启用渲染器的控件。全场一个队列，每帧只放行一个——
    /// 切一次会话会同时冒出一窗气泡，一次性全建就是那一下明显的冻结
    /// </summary>
    private static readonly Queue<SimpleMarkdownViewer> PendingRealize = new();

    private static bool _pumpScheduled;

    private bool _isPlaintextCache = true;
    private bool _isRealized; //渲染器是否已接上内容
    private bool _builderAttached; //渲染器的增量解析器是否已接上 _markdownBuilder
    private MarkdownDocumentUpdate? _seededUpdate; //预解析出的种子更新，接解析器时喂回 producer 免得二次解析
    private bool _seedFailed; //预解析失败：渲染器注定空白，继续显示纯文本而不是空白
    private bool _isQueued; //已在 PendingRealize 里排队
    private bool _viewportSeen; //收到过视口通知(没有的话由兜底直接放行)
    private Rect _lastViewport; //最近一次视口矩形(自身坐标系);切档时据此判断"现在看得见吗"

    private ObservableStringBuilder _markdownBuilder = new ObservableStringBuilder();
    private string _plainText = ""; //原文：纯文本块显示它；渲染器拿的是转义过的那份
    private MarkdownPathMapper? _pathMapper; //会话的正文地址口径，见 MarkdownPaths
    private Style? _pathImageStyle; //把本地图片加载器换成按会话映射的那份

    /// <summary>渲染器是否已接上内容（不再是纯文本占位）</summary>
    internal bool IsMarkdownRealized => _isRealized;

    /// <summary>
    /// 渲染器启用时是否立刻接上增量解析器。静态正文（分段预览的各段）设为 false：
    /// 预解析已经把文档交给渲染器，再接解析器会让它整段重新解析并发布一次全量更新
    /// </summary>
    internal bool AttachBuilderOnRealize { get; set; } = true;

    /// <summary>内部的 markdown 渲染器</summary>
    internal MarkdownRenderer Renderer => MarkdownTextRender;

    /// 纯文本块此刻是否顶在前面:纯文本档，或 markdown 档但渲染器还没接上，或预解析已失败
    private bool IsPlainTextShown => _isPlaintextCache || !_isRealized || _seedFailed;

    /// 此刻是否落在视口里。收到过视口通知才作数——没通知时那份矩形是空的，
    /// 而"没通知"要走的是兜底那条路，不是判定成看不见
    private bool IsInViewport => _viewportSeen && _lastViewport.Intersects(new Rect(Bounds.Size));

    /// 出队时是否该直接丢掉：排队期间滚走了就不必再转，真滚回去时视口通知会重新排队。
    /// 带上 Bounds 是因为没量到几何时视口矩形必然不相交，那时不该当成"看不见"
    private bool ShouldSkipRealize => _viewportSeen && Bounds.Height > 0 && !IsInViewport;

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        UpdateCodeBlockTheme();
        // 主题订阅跟着上下树走,不能放构造里:应用对象永生,构造里订阅就再也摘不掉,
        // 每个建过的气泡连同它的卡片、条目与整个会话视图模型都被挂住(切会话、滚远重建都在漏)
        if (Application.Current != null) Application.Current.ActualThemeVariantChanged += OnThemeChanged;
        EffectiveViewportChanged += OnEffectiveViewportChanged;

        // 兜底:没有滚动容器的宿主(帮助页之类)可能一次视口通知都收不到,
        // 那样 markdown 档会永远停在纯文本上。等布局跑过一轮还没动静就直接排队
        Dispatcher.UIThread.Post(() =>
        {
            if (!_viewportSeen) RequestRealize();
        }, DispatcherPriority.Background);
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        base.OnUnloaded(e);
        if (Application.Current != null) Application.Current.ActualThemeVariantChanged -= OnThemeChanged;
        EffectiveViewportChanged -= OnEffectiveViewportChanged;
    }

    /// <summary>
    /// 进入视口才启用 markdown 渲染。<b>这是切会话时那一下卡顿的正解</b>：
    /// 历史开窗有 20 条，屏幕上通常只看得见三五条，其余的视觉树建了也没人看。
    ///
    /// 判据是"看得见看不见"而不是"生成完没完"——用户盯着的那几条恰恰最先转。
    /// </summary>
    private void OnEffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        _viewportSeen = true;
        _lastViewport = e.EffectiveViewport;

        if (_isRealized || _isPlaintextCache) return;
        // 视口矩形与自身相交即视为看得见。纯文本块此刻已经把高度撑出来了,
        // 所以这个判断落在真实几何上,不是在一堆零高度的空壳上猜
        if (IsInViewport) RequestRealize();
    }

    private void RequestRealize()
    {
        if (_isRealized || _isQueued || _isPlaintextCache) return;
        _isQueued = true;
        PendingRealize.Enqueue(this);
        SchedulePump();
    }

    private static void SchedulePump()
    {
        if (_pumpScheduled) return;
        _pumpScheduled = true;
        Dispatcher.UIThread.Post(Pump, DispatcherPriority.Background);
    }

    /// 一帧只真正启用一个:剩下的排到下一帧,滚动与输入因此始终有机会插进来
    private static void Pump()
    {
        _pumpScheduled = false;
        while (PendingRealize.Count > 0)
        {
            SimpleMarkdownViewer viewer = PendingRealize.Dequeue();
            viewer._isQueued = false;
            if (viewer.ShouldSkipRealize) continue;
            if (viewer.Realize()) break; //真干了活就让出这一帧;跳过的不算数,继续找下一个
        }

        if (PendingRealize.Count > 0) SchedulePump();
    }

    /// <summary>
    /// 把累积的正文交给渲染器。<b>接上之前渲染器一个视觉对象都不会建</b>——
    /// 这也是纯文本档真正省下的东西
    /// </summary>
    /// <returns>真的启用了返回 true；已启用或已切回纯文本档则返回 false</returns>
    private bool Realize()
    {
        if (_isRealized || _isPlaintextCache) return false;
        _isRealized = true;
        SeedDocumentUpdate();
        if (AttachBuilderOnRealize && _seededUpdate != null) AttachBuilder(useSeed: true);
        ApplyDisplayMode();
        return true;
    }

    private void AttachBuilder(bool useSeed)
    {
        if (_builderAttached) return;
        _builderAttached = true;
        if (useSeed && _seededUpdate is { } seed && seed.Version == _markdownBuilder.Version)
        {
            MarkdownUpdateProducer producer = new();
            if (MarkdownUpdateProducerSeedShim.TrySeed(producer, _markdownBuilder, seed))
            {
                MarkdownTextRender.UpdateProducer = producer;
                return;
            }
        }

        MarkdownTextRender.MarkdownBuilder = _markdownBuilder;
    }

    /// <summary>
    /// 立刻转成 markdown，既不等视口通知也不排队。<b>"看得见吗"由调用方判断</b>——
    /// 列表刚建出来时气泡还没 <c>Loaded</c>，没订阅视口通知也就不会进 <see cref="PendingRealize"/>，
    /// 走队列的话这一屏必然是先显示原文再变 markdown
    /// </summary>
    /// <returns>真的转了返回 true；已转过或处于纯文本档则返回 false</returns>
    public bool RealizeNow()
    {
        return Realize();
    }

    /// <summary>
    /// 接 builder 之前先同步塞一份已解析好的文档，让第一帧的高度就是最终高度。
    ///
    /// 只接 <c>MarkdownBuilder</c> 的话，渲染器要等 <c>MarkdownUpdateProducer</c>
    /// 异步排完才建出视觉树（库文档：<i>coordinates ... asynchronous document updates</i>），
    /// 那期间 <c>Extent</c> 一直在长——表现就是气泡从底部一格一格闪出来、滚动条长度跟着变。
    /// 版本号取自 builder 的快照，随后 producer 发布的更新才对得上同一条版本线。
    /// </summary>
    private void SeedDocumentUpdate()
    {
        _seededUpdate = null;
        try
        {
            ObservableStringBuilderSnapshot snapshot = _markdownBuilder.CaptureSnapshot();
            if (string.IsNullOrEmpty(snapshot.Text)) return;

            MarkdownDocument document = Markdown.Parse(snapshot.Text, MarkdownUpdateProducer.DefaultPipeline);
            MarkdownDocumentUpdate update = new MarkdownDocumentUpdate.Full(document, snapshot.Version);
            _seededUpdate = update;
            MarkdownTextRender.DocumentUpdate = update;
        }
        catch (Exception e)
        {
            // 预解析只为让第一帧高度就对,失败了让 builder 那条路照常兜住。
            // 但渲染器那条路对同一份坏输入一样会失败（库里吞掉、不发布），所以这里再立一个
            // 降级 flag：继续显示纯文本原文，而不是藏起原文又给出空白渲染器
            _seededUpdate = null;
            _seedFailed = true;
            Log.Warning($"Markdown pre-parse failed: {e.Message}");
        }
    }

    /// 正文里的简写与相对路径按会话解析（ADR 0080）：图片经哨兵基准 + 自家加载器，链接在点击时解析
    private void ApplyPathResolver(AgentPathResolver? resolver)
    {
        _pathMapper = resolver == null ? null : MarkdownPathMapper.Create(resolver);
        MarkdownTextRender.ImageBasePath = _pathMapper?.ImageBasePath;

        if (_pathImageStyle != null) Styles.Remove(_pathImageStyle);
        _pathImageStyle = null;
        if (_pathMapper == null) return;

        _pathImageStyle = new Style(x => x.OfType<Image>().Class("Link"))
        {
            Setters = { new Setter(AsyncImageLoader.HandlersProperty, MarkdownPathImageLoaderHandler.HandlersFor(_pathMapper)) },
        };
        Styles.Add(_pathImageStyle);
    }

    private void ApplyDisplayMode()
    {
        bool plain = IsPlainTextShown;
        PlainTextBlock.IsVisible = plain;
        MarkdownTextRender.IsVisible = !plain;
        if (plain) PlainTextBlock.Text = _plainText;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MarkdownTextProperty)
        {
            ForceSetText(change.GetNewValue<string>());
        }
        else if (change.Property == MarkdownPaths.ResolverProperty)
        {
            ApplyPathResolver(change.GetNewValue<AgentPathResolver?>());
        }
        else if (change.Property == IsPlaintextProperty)
        {
            _isPlaintextCache = change.GetNewValue<bool>();
            ApplyDisplayMode();
            // 用户当场取消纯文本档:看得见的那几条要立刻转,而切档本身不会再来一次视口通知。
            // 必须带上"看得见"这个条件——构造时绑定就会把本属性置为 false,
            // 不带条件的话一窗气泡会在那一刻全部排队,视口延迟就白做了
            if (!_isPlaintextCache && !_isRealized && IsInViewport) RequestRealize();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var maxWidth = Math.Clamp(availableSize.Width - 30, 0, int.MaxValue);
        MarkdownTextRender.MaxWidth = Math.Clamp(maxWidth - 1, 0, int.MaxValue);
        MainPanel.MaxWidth = maxWidth;
        return base.MeasureOverride(availableSize);
    }

    public SimpleMarkdownViewer()
    {
        InitializeComponent();

        IsPlaintext = true;
        // var currentTheme = Application.Current.ActualThemeVariant;
        // var fontFamily = currentTheme.<FontFamily>("FontFamily");
        // FontManager.Current.DefaultFontFamily
        // MarkdownTextBlock.Container.AddFontFamily(new FontFamily(
        //     new Uri("avares://UiharuMind/Assets/Fonts"),
        //     "#Dream Han Sans CN"));
        // MarkdownTextBlock.Container.AddFontFamily(new FontFamily(
        //     new Uri("avares://UiharuMind/Assets/Fonts"),
        //     "#JetBrains Mono"));
        // MarkdownTextBlock.StylesheetLoad += OnStylesheetLoad;
        // MarkdownTextBlock.Container.AddFontFamily(PlainTextBlock.FontFamily);
        // MarkdownTextBlock.AddHandler(
        //     MarkdownRenderer.LinkCommandProperty,
        //     new EventHandler<LinkClickedEventArgs>(OnLinkClick),
        //     handledEventsToo: true);

        // _stopwatch.Start();
        // _scrollViewerAutoScrollHolder =
        //     new ScrollViewerAutoScrollHolder((ScrollViewer)this.LogicalChildren[0].LogicalChildren[0]);

        // 链接点击此前全仓一处未接,于是回复里的链接与图片一律点不动。
        // agent 产出的图表正是以 markdown 图片进对话的(见 ADR 0019),这条不接它就打不开
        MarkdownTextRender.LinkClick += OnLinkClick;
    }

    /// <summary>
    /// 相对链接（<c>../xxx.md</c>、相对路径图片）的解析基目录。null 时相对链接不解析——
    /// 聊天场景没有「文件所在目录」可言；文本文件窗打开 md 时给出文件目录，
    /// 预览里的相对链接与图片因此能点开。
    /// </summary>
    public string? LinkBaseDirectory { get; set; }



    /// <summary>
    /// 链接点击：本地图片走自家贴图窗口，其余交给系统。
    ///
    /// 图片单独一档是因为它是 agent 产出的主要形态——用贴图窗口打开可以钉在屏幕上对着看，
    /// 而系统默认程序会把焦点整个抢走。
    /// </summary>
    private void OnLinkClick(object? sender, LinkClickedEventArgs e)
    {
        Uri? href = e.HRef;
        try
        {
            if (href == null) return;

            if (href.IsAbsoluteUri)
            {
                if (!href.IsFile)
                {
                    TopLevel.GetTopLevel(this)?.Launcher.LaunchUriAsync(href);
                    return;
                }

                OpenLocalFile(_pathMapper?.MapLocalPath(href.LocalPath) ?? href.LocalPath);
                return;
            }

            string raw = href.OriginalString;

            // 裸绝对路径（没带 file:// 的 /Users/…、~/…、C:\…）：.NET 把它解析成相对 Uri，
            // 但语义是本地文件——不依赖基目录，聊天场景也照样点得开
            if (IsRootedLocalPath(raw))
            {
                OpenLocalFile(ExpandHome(MarkdownPathMapper.StripAnchor(raw)));
                return;
            }

            // 会话里的简写与工作区相对路径(ADR 0080)
            if (_pathMapper != null)
            {
                if (_pathMapper.ResolveLink(raw) is { } resolved) OpenLocalFile(resolved);
                else Log.Warning($"Skip unresolvable link: {raw}");
                return;
            }

            // 相对链接（如 ../maps/x.md#锚点）：聊天场景没有基目录，没有可解析的参照系，跳过；
            // 文本文件窗给出文件目录后，基于它解析——相对 Uri 直接访问 IsFile 会抛
            // "not supported for a relative URI"，所以先看 IsAbsoluteUri。
            if (string.IsNullOrEmpty(LinkBaseDirectory))
            {
                Log.Warning($"Skip relative link without base directory: {raw}");
                return;
            }

            string full = Path.GetFullPath(Path.Combine(LinkBaseDirectory, MarkdownPathMapper.StripAnchor(raw)));
            OpenLocalFile(full);
        }
        catch (Exception ex)
        {
            //坏链接、缺文件、解码失败都不该把一次点击变成崩溃
            Log.Warning($"Open link failed '{href?.OriginalString}': {ex.Message}");
        }
    }

    /// <summary>本地路径统一入口：分流收在 <see cref="FileOpener"/>（文本进编辑窗、图片走贴图窗、其余系统）</summary>
    private void OpenLocalFile(string path)
    {
        FileOpener.Open(path);
    }

    /// <summary>不带 scheme 的裸本地绝对路径：/…、~/…、盘符 C:\… 或 C:/…。带 scheme 的早已分流，到不了这里</summary>
    private static bool IsRootedLocalPath(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        if (s[0] is '/' or '~') return true;
        return s.Length >= 2 && char.IsAsciiLetter(s[0]) && s[1] == ':';
    }

    /// <summary>展开 ~ 为用户主目录（Path.GetFullPath 不展开波浪号）</summary>
    private static string ExpandHome(string s)
    {
        if (s == "~") return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (s.StartsWith("~/", StringComparison.Ordinal))
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), s[2..]);
        return s;
    }

    public void ForceSetText(string raw)
    {
        raw ??= "";
        _plainText = raw;
        // 喂给渲染器的是防误吞那一份(行首 [名字]: 会被当链接引用定义整行吞掉),纯文本块显示原文
        string text = MarkdownDefinitionGuard.Escape(raw);

        // 以 _markdownBuilder 的实际内容为准,不另外维护一份镜像字符串——
        // 该控件有 ForceSetText 与 AppendText 两个写入口,任何镜像状态都要求两处同步维护,
        // 漏一处就会静默失效(曾表现为新会话清不掉上一次的内容)。_plainText 只给纯文本块显示,不参与增量判断
        string current = _markdownBuilder.ToString();
        if (text == current)
        {
            if (IsPlainTextShown) PlainTextBlock.Text = raw;
            return;
        }

        // 传入累积全文时只追加增量:LiveMarkdown 的 ObservableStringBuilder 本就是为
        // 增量追加设计的,每次 Clear + Append 全文会让它在每个 token 上重解析整篇
        // 并重建视觉树,成本随长度二次增长。
        if (text.Length > current.Length && text.StartsWith(current, StringComparison.Ordinal))
        {
            _markdownBuilder.Append(text[current.Length..]);
        }
        else
        {
            _markdownBuilder.Clear();
            _markdownBuilder.Append(text);
        }

        // 全量换了内容：之前的种子结论作废，按未知重判（与 Realize 之前的状态一致）。
        // 新内容若同样解析不动，渲染器依旧空白——与修前行为相同，没有更差
        _seededUpdate = null;
        _seedFailed = false;
        if (_isRealized) AttachBuilder(useSeed: false);
        ApplyDisplayMode();
    }

    public void AppendText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        // 已渲染的静态段第一次收到追加才接增量解析器（聊天场景在 Realize 时已经接上了）
        if (_isRealized) AttachBuilder(useSeed: true);
        // 增量追加平时不转义（零成本 raw 拼）。delta 里出现 ]: 才可能是链接定义行，
        // 那种罕见情况走全量转义：正确性由 Escape 的全文上下文保证
        if (text.Contains("]:", StringComparison.Ordinal))
        {
            ForceSetText(_plainText + text);
            return;
        }

        _markdownBuilder.Append(text);
        _plainText += text;
        if (IsPlainTextShown) PlainTextBlock.Text = _plainText;
    }

    public void Clear()
    {
        ForceSetText("");
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        UpdateCodeBlockTheme();
    }

    private void UpdateCodeBlockTheme()
    {
        MarkdownTextRender.CodeBlockColorTheme = ApplicationThemeManager.IsDarkTheme()
            ? ThemeName.DarkPlus
            : ThemeName.LightPlus;
    }
}