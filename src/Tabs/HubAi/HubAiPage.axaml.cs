using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Services.Diagnostics;
using ClassSoftwareHub.Desktop.Services.HubAi;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// Hub AI 完整对话页。
///
/// <para>
/// ⚠️ **当前没有接模型**：<see cref="SendAsync"/> 只回一句占位。AiClient、诊断采集（硬件 / 负载 /
/// 存储 / 已装软件）都还没写，这一版只用来把形态定下来（尺寸、配色、消息流手感）。
/// </para>
/// <para>
/// 接模型时这里是唯一需要改的地方：把占位回复换成 <c>AiClient.StreamAsync</c> 的流式回调。
/// 与「软件下载」页右下浮层共用同一套逻辑，不要各写一套。
/// </para>
/// <para>
/// ⚠️ 移植说明（WinUI → Avalonia，逐条对应 PORTING.md 第 4 节）：
///   · <c>Page</c> + <c>OnNavigatedTo(NavigationEventArgs)</c> → <see cref="PageBase"/> +
///     <c>OnNavigatedTo(object?)</c>；<c>NavigationCacheMode</c> 由 ShellPage 的 Frame 缓存策略承担。
///   · <c>DispatcherQueue</c> → <see cref="Dispatcher"/>；<c>Visibility</c> → <c>IsVisible</c>。
///   · <c>RichTextBlock</c> 正文 → 一段 <see cref="StackPanel"/> + <see cref="MarkdownText.Apply"/>。
///   · <c>Storyboard/DoubleAnimation</c>（非合成动画 + EnableDependentAnimation）→ Avalonia 的
///     <see cref="Transitions"/>/<see cref="DoubleTransition"/>（等价效果：改属性值即开始过渡）。
///   · <c>ListView.RightTapped</c> → <c>ListBox.PointerPressed</c> 的右键分支 + <c>MenuFlyout.ShowAt(…, true)</c>。
///   · <c>ScrollViewer.ChangeView</c> → <c>ScrollViewer.ScrollToEnd()</c>；
///     <c>ScrollableHeight/VerticalOffset</c> → <c>ScrollBarMaximum.Y/Offset.Y</c>。
///   · <c>ToolTipService</c> → <c>ToolTip</c>；<c>Clipboard</c> → <c>TopLevel.Clipboard</c>。
///   · <c>ActualWidth</c> → <c>Bounds.Width</c>；<c>Focus(FocusState.Programmatic)</c> → <c>Focus()</c>。
/// </para>
/// </summary>
public sealed partial class HubAiPage : PageBase
{
    public HubAiPage()
    {
        InitializeComponent();

        // 气泡里的画笔是建的那一刻取的（见 BubblePalette），不会自己跟着主题变
        // ⚠️ 移植：WinUI 的 ActualThemeChanged → Avalonia 的 ActualThemeVariantChanged。
        ActualThemeVariantChanged += (_, _) => RepaintConversation();
    }

    /// <summary>
    /// 主题换了 → 按新主题重画消息流。
    /// <para>
    /// 不重画的话，在回答末尾点「切换为深色 / 浅色」之后，整段对话的字会和底色糊在一起
    /// （画笔是浅色时取的，底色已经换成深色了）。
    /// </para>
    /// <para>
    /// ⚠️ 走 <see cref="LoadSessions"/> 这条老路（重设选中项 ⇒ SelectionChanged 整段重画），
    ///    别自己再写一份渲染 —— 分支、相邻回答合并、在飞那一轮的处理都在那儿。
    /// </para>
    /// </summary>
    private void RepaintConversation()
    {
        if (!_uiReady || string.IsNullOrEmpty(_currentSessionId)) return;

        // ⚠️ LoadSessions 重设选中项之后，SelectionChanged 是**下一拍**才跑的（见 OnNavigatedTo 的注释），
        //    所以按钮要等那边重画完再补 —— 这里直接补会被随后的大重画清掉。
        _repaintSessionId = _currentSessionId;
        _repaintActions = _runtime.Chat.Session.Actions.ToList();
        _repaintAfterTheme = true;
        LoadSessions();
    }

    /// <summary>
    /// 从「软件下载」页右下浮层带过来的问题。浮层自己不做对话，把问题交到这里统一处理。
    /// ⚠️ 用完必须立刻清空，否则每次进这一页都会重发一次。
    /// </summary>
    public static string? PendingQuestion;

    /// <summary>
    /// 浮层刚问完一轮时记下的会话 id。
    /// <para>
    /// 浮层与页面共用同一个会话运行时，但本页只在首次导航时初始化，
    /// 切回来不会重载 —— 留个标记，进来时主动切到那条会话，思考过程与工具轨迹就都在了。
    /// </para>
    /// </summary>
    public static string? PendingReloadId;

    public override void OnNavigatedTo(object? parameter)
    {
        base.OnNavigatedTo(parameter);

        // 只在首次导航时初始化。切走再回来时 OnNavigatedTo 会再跑一遍，
        // 如果又去重建 ItemsSource，SelectedItem 变化会在下一拍才触发 SelectionChanged，
        // 那时 _switchingSession 已复位，会把当前对话覆盖成历史回放。
        if (!_uiReady)
        {
            _uiReady = true;

            ApplyEnabledState();
            LoadSessions();
            LoadPickers();

            WebToggle.IsChecked = App.Settings.Current.HubAiWebEnabled;

            HistoryPanel.IsVisible = !App.Settings.Current.HubAiHistoryCollapsed;
        }

        // 浮层里刚问过：切到那条会话，让完整记录（含思考过程）能直接看到。
        // ⚠️ 必须排到下一拍：第一次导航时 SessionList 的 ItemsSource 刚设好，
        //    立刻设 SelectedItem 会被随后的布局重置掉。
        if (PendingReloadId is { Length: > 0 } reloadId)
        {
            PendingReloadId = null;
            Dispatcher.UIThread.Post(() => SelectSessionById(reloadId));
        }

        // 必须在 LayoutUpdated 里量 —— OnNavigatedTo 阶段所有宽度都还是 0。
        // ⚠️ 移植：WinUI 的 ActualWidth → Avalonia 的 Bounds.Width；Visibility → IsVisible。
        void DumpLayout(object? s, EventArgs args)
        {
            HubAiMessages.LayoutUpdated -= DumpLayout;

            AppLog.Info("ui",
                $"Hub AI 页布局｜历史栏={HistoryPanel.Bounds.Width:0}dip｜侧栏={SidePanel.Bounds.Width:0}dip" +
                $"｜消息区={HubAiMessages.Bounds.Width:0}dip｜输入区={ChatInput.Bounds.Width:0}dip" +
                $"｜历史可见={HistoryPanel.IsVisible}｜侧栏可见={SidePanel.IsVisible}");
        }

        HubAiMessages.LayoutUpdated += DumpLayout;

        var pending = PendingQuestion;
        PendingQuestion = null;

        if (string.IsNullOrEmpty(pending) || !App.Settings.Current.HubAiEnabled) return;

        HubAiInput.Text = pending;

        // 页面刚构造完，控件还没真正布局好，直接发话会出现"消息进了但滚不动"，延后一拍再发
        Dispatcher.UIThread.Post(() => _ = SendAsync());
    }

    // ══════════════════════════════════════════════════════
    //  历史对话
    // ══════════════════════════════════════════════════════

    private List<ChatSession> _sessions = new();

    /// <summary>当前对话的存档 id。新建时为空，第一次回答后生成。</summary>
    private string? _currentSessionId;

    /// <summary>刷新列表时压住 <c>SelectionChanged</c>，否则每刷一次就会重载一遍当前对话。</summary>
    private bool _switchingSession;

    /// <summary>这次重画是换主题引起的：等 SelectionChanged 画完，把回答末尾的按钮补回去。</summary>
    private bool _repaintAfterTheme;

    /// <summary>
    /// 换主题重画前临时存下的按钮清单。
    /// ⚠️ 重画走的是 SelectionChanged 里的 <c>Chat.Restore</c>，它会 <c>Session.Reset()</c> 清掉这一轮的按钮 ——
    ///    不留一份，画完就没东西可补了（"点一次按钮，剩下的按钮全没了"）。
    /// </summary>
    private List<AiAction>? _repaintActions;

    /// <summary>重画要落回哪条会话；切到别的会话时这份按钮清单就作废。</summary>
    private string? _repaintSessionId;

    /// <summary>页面是否已初始化。⚠️ 与 Frame 的页面缓存配套，见 OnNavigatedTo 的注释。</summary>
    private bool _uiReady;


    /// <summary>
    /// 按总闸切换"能聊"和"去启用"两种形态。
    /// ⚠️ 每次导航都重算 —— 本页实例由 Frame 缓存，用户开关一次再回来不会重建。
    /// </summary>
    private void ApplyEnabledState()
    {
        var on = App.Settings.Current.HubAiEnabled;

        // 配置好模型之后就不该再挂"尚未配置"的横幅了
        var configured = !string.IsNullOrWhiteSpace(App.Settings.Current.HubAiBaseUrl)
                         && !string.IsNullOrWhiteSpace(App.Settings.Current.HubAiModel);

        DisabledPanel.IsVisible = !on;

        // ⚠️ 收起时不仅要 IsOpen=false，还要 IsVisible=false ——
        //    InfoBar 关掉内容后控件本身仍占一点高度，会在这里留出一条莫名其妙的空白。
        NotWiredBar.IsOpen = on && !configured;
        NotWiredBar.IsVisible = on && !configured;

        ChatScroll.IsVisible = on;
        ChatInput.IsVisible = on;

        // 首次进页才采一次。采集本身只有几百毫秒，但没必要每次切回来都重跑 ——
        // 概况不是实时监控，用户要看最新数据重开一次页面即可。
        if (on && !_snapshotLoaded)
        {
            _snapshotLoaded = true;
            LoadSnapshot();
        }
    }

    /// <summary>采集是否已经跑过（本页实例长驻，只跑一次）。</summary>
    private bool _snapshotLoaded;

    /// <summary>
    /// 读一次本机概况并填进卡片。**不经过网络、不需要模型** —— 这一块就是采集层的自检。
    /// ⚠️ 采集失败也不能让整页空着：失败项写进 Warnings，卡片照常显示能拿到的那几行。
    /// </summary>
    private async void LoadSnapshot()
    {
        SnapshotLoading.IsActive = true;
        SnapshotLoading.IsVisible = true;
        SnapshotBody.IsVisible = false;
        SnapshotStatus.Text = "正在读取";

        try
        {
            var snap = await MachineProbe.CollectAsync();
            _snapshot = snap;   // 对话时直接复用这份，不再重采
            RenderSnapshot(snap);
            RenderFindings(MachineDiagnosis.Analyze(snap));

            // 把"准备发给模型的那段文字"记进调试日志 —— 接模型前唯一能离线核对格式与长度的地方，
            // 排查"回答与本机不符"时先核对这行日志。
            var prompt = MachineDigest.ToPrompt(snap);
            AppLog.Debug("hubai", $"体检单提示词｜长度={prompt.Length} 字\n{prompt}");
        }
        catch (Exception ex)
        {
            AppLog.Exception("hubai", ex, "采集本机概况并渲染体检单");
            SnapshotLoading.IsActive = false;
            SnapshotLoading.IsVisible = false;
            SnapshotStatus.Text = "读取失败";
            SnapCpu.Text = "读取失败，详情见日志。";
            SnapshotBody.IsVisible = true;
        }
    }

    private void RenderSnapshot(MachineSnapshot s)
    {
        SnapshotLoading.IsActive = false;
        SnapshotLoading.IsVisible = false;
        SnapshotBody.IsVisible = true;

        SnapshotStatus.Text = s.Warnings.Count == 0
            ? $"读取完成 · {s.ElapsedMs} ms"
            : $"{s.Warnings.Count} 项未取到 · {s.ElapsedMs} ms";

        // CPU：型号 · 线程数 · 主频 · 当前占用（占用的 -1 表示本次没取到，不显示成 0%）
        var cpu = s.CpuName.Length == 0 ? "未取到" : s.CpuName;
        if (s.CpuName.Length > 0)
        {
            cpu += $" · {s.CpuThreads} 线程";

            // ⚠️ 型号串里常常已经带「@ 2.60GHz」（如 i7-9750H），再拼一次就变成
            //    「… @ 2.60GHz · 2.6 GHz」，重复且显得没做功课。
            if (s.CpuMhz > 0 && !s.CpuName.Contains("GHz", StringComparison.OrdinalIgnoreCase))
                cpu += $" · {s.CpuMhz / 1000.0:0.0} GHz";

            if (s.CpuLoadPercent >= 0) cpu += $" · 当前 {s.CpuLoadPercent:0}%";
        }
        SnapCpu.Text = cpu;

        SnapMemory.Text = s.MemoryTotalMb == 0
            ? "未取到"
            : $"{Size(s.MemoryTotalMb)} 总计 · 可用 {Size(s.MemoryFreeMb)} · 占用 {s.MemoryLoadPercent}%";

        SnapOs.Text = s.OsName.Length == 0
            ? "未取到"
            : s.OsBuild > 0
                ? $"{s.OsName} · 构建 {s.OsBuild}" + (s.OsDisplayVersion.Length > 0 ? $" · {s.OsDisplayVersion}" : "")
                : s.OsName;

        // 磁盘：这台机器上挂了好几个盘/U 盘很常见，全列出来会顶出单行。
        // 只报前两块 + 总量，够判断"是不是快满了"。
        if (s.Disks.Count == 0)
        {
            SnapDisk.Text = "未取到";
        }
        else
        {
            var shown = s.Disks.Take(2).Select(d =>
                $"{d.Drive} {Size(d.TotalMb)} 可用 {Size(d.FreeMb)}（{d.UsedPercent}% 已用）");
            SnapDisk.Text = string.Join(" · ", shown)
                + (s.Disks.Count > 2 ? $" · 等 {s.Disks.Count} 块" : "");
        }

        var top = s.TopProcesses.Count == 0
            ? ""
            : " · 占用前三：" + string.Join("、", s.TopProcesses.Take(3).Select(p => $"{p.Name} {p.WorkingSetMb} MB"));
        SnapProcess.Text = $"{s.ProcessCount} 个{top}";

        SnapStartup.Text = $"{s.StartupCount} 项";
        SnapApps.Text = s.InstalledAppCount > 0
            ? $"{s.InstalledAppCount} 款"
            : "未取到";
    }

    /// <summary>MB 转人话。小于 1 GB 就报 MB，别显示「0.8 GB」这种不直观的数。</summary>
    private static string Size(long mb)
        => mb >= 1024 ? $"{mb / 1024.0:0.#} GB" : $"{mb} MB";

    /// <summary>
    /// 渲染本地规则结论（<see cref="MachineDiagnosis"/>）。
    /// ⚠️ 级别只靠字形 + 颜色区分，**不给每条加边框卡片** —— 一次 3~5 条，加边框会变成一堵色块墙。
    /// </summary>
    private void RenderFindings(IReadOnlyList<HealthFinding> findings)
    {
        FindingsPanel.Children.Clear();

        foreach (var f in findings)
        {
            var (glyph, brushKey) = f.Level switch
            {
                HealthLevel.Warn => ("\uE7BA", "SystemFillColorCautionBrush"),
                HealthLevel.Good => ("\uE930", "SystemFillColorSuccessBrush"),
                _ => ("\uE946", "TextFillColorSecondaryBrush"),
            };

            var icon = new FontIcon
            {
                Glyph = glyph,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0),
            };
            if (LookupBrush(brushKey) is { } brush) icon.Foreground = brush;

            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            head.Children.Add(icon);
            head.Children.Add(new TextBlock
            {
                Text = f.Title,
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            });

            // 说明文字缩进 21px = 图标宽 13 + 间距 8，让标题和正文左边缘对齐
            var detail = new TextBlock
            {
                Text = f.Detail,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 20,
                Opacity = 0.75,
                Margin = new Thickness(21, 3, 0, 0),
            };

            var row = new StackPanel();
            row.Children.Add(head);
            row.Children.Add(detail);
            FindingsPanel.Children.Add(row);
        }
    }

    /// <summary>
    /// 按元素所在树取资源画刷。
    /// ⚠️ 原版查 <c>Application.Current.Resources.TryGetValue</c>；Avalonia 侧改走
    ///    <c>TryGetResource(key, theme, out …)</c>（带主题变体，才会跟着窗口深浅色走）。
    /// </summary>
    private Brush? LookupBrush(string key)
    {
        try
        {
            var variant = this.ActualThemeVariant;

            if (this.TryGetResource(key, variant, out var value) && value is Brush brush)
                return brush;

            if (Application.Current?.TryGetResource(key, variant, out var appValue) == true
                && appValue is Brush appBrush)
                return appBrush;

            return null;
        }
        catch (Exception ex)
        {
            AppLog.Exception("hubai", ex, $"取主题画刷｜键={key}");
            return null;
        }
    }


    // ══════════════════════════════════════════════════════
    //  对话（真实调用）
    // ══════════════════════════════════════════════════════

    // 「每会话一个运行时」：上下文与生成状态归 HubAiRuntime 持有，
    // 切会话 / 切页都不会覆盖正在生成的上下文。
    private HubAiRuntime _runtime = HubAiRuntime.For(null);

    /// <summary>当前会话的对话上下文（= <see cref="_runtime"/>.Chat）。</summary>
    private AiChatService Chat => _runtime.Chat;
    private bool _busy;

    /// <summary>当前绑定的运行时对应的会话 id 变化时，重新订阅。</summary>
    private void BindRuntime(HubAiRuntime runtime)
    {
        if (ReferenceEquals(_runtime, runtime)) return;

        _runtime.Changed -= OnRuntimeChanged;
        _runtime.ToolDone -= OnToolDone;

        _runtime = runtime;

        _runtime.Changed += OnRuntimeChanged;
        _runtime.ToolDone += OnToolDone;
    }

    /// <summary>
    /// 一个工具调完：进「深度思考」折叠块，与思考段落排在同一条时间线上。
    /// ⛔ 改成会话运行时那一版最容易漏的通路 —— 漏了界面上只剩思考，"已读取 xxx" 的痕迹整段消失。
    /// </summary>
    private void OnToolDone(string note) => OnUi(() =>
    {
        if (_liveBubble is null) return;
        AddToolStep(_liveBubble, note);
        ScrollToBottom();
    });

    /// <summary>运行时内容有变化 → 节流刷新当前气泡。全量重绘而非增量 append（切走再回来没有增量）。</summary>
    private void OnRuntimeChanged() => OnUi(() => PaintLive(force: false));

    /// <summary>上一次真正重绘的时刻（TickCount64），用来做 80ms 节流。</summary>
    private long _lastPaint;

    /// <summary>
    /// 把运行时的当前快照画到正在生成的那个气泡上。
    /// ⚠️ 80ms 节流：每个增量都做一次全量 Markdown 解析 + 贴底滚动会拖慢主线程；
    ///    收尾时 FinishRun 会再全量重绘一次，最后一段不会丢。
    /// </summary>
    private void PaintLive(bool force)
    {
        if (_liveBubble is null) return;

        var body = _runtime.LiveBody;
        var reasoning = _runtime.LiveReasoning;

        if (body.Length > 0 || reasoning.Length > 0 || _runtime.LiveStatus is not null)
        {
            _liveBubble.Box.IsVisible = true;

            if (!_liveBubble.EnterPlayed)
            {
                _liveBubble.EnterPlayed = true;
                PlayEnter(_liveBubble.Box);
            }
        }

        var now = Environment.TickCount64;
        if (!force && now - _lastPaint < 80) return;
        _lastPaint = now;

        if (reasoning.Length > 0) EnsureThinkBlock(_liveBubble, reasoning);
        if (body.Length > 0) MarkdownText.Apply(_liveBubble.Body, body);

        ShowStatus(_runtime.LiveStatus);
        ScrollToBottom();
    }


    /// <summary>一个 AI 气泡的三块内容：思考过程（可折叠）、正文、外框。</summary>
    /// <summary>
    /// 一个 AI 回合。
    ///
    /// <para>
    /// AI 内容不用聊天气泡：没有底色、边框，直接铺在页面上；
    /// 用户消息保留气泡（右对齐），两类信息易区分。
    /// </para>
    /// <para>
    /// 「已完成」= 一个回合的全程：第一段思考 → 调用工具 → 继续思考 → 出正文。
    /// 状态行默认收起，点开能看到每一步；每段「深度思考」还能再展开。
    /// </para>
    /// <para>
    /// ⚠️ 移植：WinUI 的 <c>RichTextBlock Body</c> → Avalonia 的 <see cref="StackPanel"/>，
    /// 正文由 <see cref="MarkdownText.Apply"/> 往里面塞 TextBlock（见 Core/MarkdownText.cs）。
    /// </para>
    /// </summary>
    private sealed class Bubble
    {
        public Border Box = null!;
        public TextBlock Status = null!;      // 「思考中」/「已完成 3m26s」
        public StackPanel Steps = null!;      // 思考段 + 工具条目
        public StackPanel Body = null!;       // 正文（MarkdownText.Apply 的目标）
        public StackPanel MetaActions = null!;
        public TextBlock MetaText = null!;     // 末尾元数据行（模型 · token · 参考价）

        /// <summary>折叠块标题的箭头图标（展开 / 收起状态切换）。</summary>
        public FontIcon? ThinkChevron;

        /// <summary>折叠块的标题文字（有工具调用时改成「深度思考 · N 次工具调用」）。</summary>
        public TextBlock? ThinkCaption;

        /// <summary>折叠块的内容容器：思考段落与工具调用行按发生顺序排。</summary>
        public StackPanel? ThinkBody;

        /// <summary>**当前这一段**思考的文字块（工具调用之后就换新的一段）。</summary>
        public TextBlock? ThinkText;

        /// <summary>这一回合调了几次工具。</summary>
        public int ToolSteps;

        public readonly StringBuilder ThinkBuffer = new();

        public readonly Stopwatch Clock = Stopwatch.StartNew();

        /// <summary>入场动画只播一次（首个 token 到达、气泡真正可见的那一刻）。</summary>
        public bool EnterPlayed;

        public bool IsEmpty => Body.Children.Count == 0 && ThinkBuffer.Length == 0;
    }

}
