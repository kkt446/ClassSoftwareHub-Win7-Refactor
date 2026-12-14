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
    //  模型 / 思考参数就地切换（2026-10-18）
    // ══════════════════════════════════════════════════════

    /// <summary>回填下拉时压住 SelectionChanged，否则进页就写一遍盘。</summary>
    private bool _loadingPickers;

    private void LoadPickers()
    {
        _loadingPickers = true;
        try
        {
            AiModelStore.EnsureMigrated();
            EnsureEffortItems();

            // 只列出用户配置过的模型
            ModelPicker.Items.Clear();
            foreach (var entry in AiModelStore.All)
                ModelPicker.Items.Add(new ComboBoxItem { Content = entry.Name, Tag = entry.Id });

            var active = AiModelStore.Active;

            if (active is null)
            {
                ModelPicker.PlaceholderText = "尚未配置模型";
                ThinkToggle.IsEnabled = false;
                EffortPicker.IsEnabled = false;
                return;
            }

            ModelPicker.SelectedItem = ModelPicker.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(i => (string?)i.Tag == active.Id);

            ThinkToggle.IsChecked = active.Thinking;
            EffortPicker.SelectedIndex = active.Effort switch { "low" => 0, "max" => 2, _ => 1 };

            UpdatePickerAvailability();
        }
        finally
        {
            _loadingPickers = false;
        }
    }

    private void EnsureEffortItems()
    {
        if (EffortPicker.Items.Count > 0) return;

        EffortPicker.Items.Add(new ComboBoxItem { Content = "轻度", Tag = "low" });
        EffortPicker.Items.Add(new ComboBoxItem { Content = "标准", Tag = "high" });
        EffortPicker.Items.Add(new ComboBoxItem { Content = "最深", Tag = "max" });
    }

    /// <summary>按当前模型的能力决定哪些控件可点。<c>glm-5.3</c> 这类强制思考的模型连开关都要锁死。</summary>
    private void UpdatePickerAvailability()
    {
        var entry = AiModelStore.Active;
        if (entry is null) return;

        var profile = AiProviders.ById(entry.ProviderId).ThinkingProfile;

        ThinkToggle.IsEnabled = profile.SupportsToggle && !profile.ForcedThinking;
        EffortPicker.IsEnabled = profile.SupportsEffort && entry.Thinking;

        if (profile.ForcedThinking) ThinkToggle.IsChecked = true;

        ToolTip.SetTip(ThinkToggle, profile switch
        {
            { ForcedThinking: true } => "该模型强制思考，无法关闭",
            { SupportsToggle: false } => "该服务商没有思考开关",
            _ => "开启后模型会先思考再回答，思考过程显示在气泡上方",
        });
    }

    private void ModelPicker_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loadingPickers) return;
        if (ModelPicker.SelectedItem is not ComboBoxItem { Tag: string id }) return;

        AiModelStore.Activate(id);

        _loadingPickers = true;
        try
        {
            var entry = AiModelStore.Active;
            if (entry is not null)
            {
                ThinkToggle.IsChecked = entry.Thinking;
                EffortPicker.SelectedIndex = entry.Effort switch { "low" => 0, "max" => 2, _ => 1 };
            }

            UpdatePickerAvailability();
        }
        finally
        {
            _loadingPickers = false;
        }

        AppLog.Step("hubai", $"切换模型｜条目={AiModelStore.Active?.Name}｜模型={AiModelStore.Active?.Model}");
    }

    private void ThinkToggle_Click(object? sender, RoutedEventArgs e)
    {
        if (_loadingPickers || AiModelStore.Active is not { } entry) return;

        entry.Thinking = ThinkToggle.IsChecked == true;
        AiModelStore.SaveEntry(entry);

        UpdatePickerAvailability();
    }

    private void EffortPicker_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loadingPickers || AiModelStore.Active is not { } entry) return;
        if (EffortPicker.SelectedItem is not ComboBoxItem { Tag: string effort }) return;

        entry.Effort = effort;
        AiModelStore.SaveEntry(entry);
    }

    /// <summary>
    /// 跳到 Hub AI 设置页。
    /// 与上游一致：走 <c>App.MainWindow.Shell.NavigateTo("hubai-settings")</c>，
    /// 这个 tag 已登记在 <c>ShellPage.NavigateTag</c>（二级设置页，导航栏高亮由外层处理）。
    /// </summary>
    private void GoEnable_Click(object? sender, RoutedEventArgs e)
        => App.MainWindow?.Shell.NavigateTo("hubai-settings");

    private void HubAiSend_Click(object? sender, RoutedEventArgs e)
    {
        // 生成过程中这个按钮就是"停止"。
        // 取消归运行时管：_streamCts 在会话运行时方案下没有赋值点，点它无效，不要再用。
        if (_busy)
        {
            _runtime.Stop();
            return;
        }

        _ = SendAsync();
    }

    /// <summary>
    /// Enter 发送、Shift+Enter 换行。
    ///
    /// <para>
    /// ⚠️ 靠 <c>AcceptsReturn="False"</c> 兜底：那样 TextBox 本身就**不会**把 Enter 变成换行，
    /// 所以即使下面这段判断出岔子，最坏也只是 Shift+Enter 也发了出去，而不会变成"Enter 换行"。
    /// </para>
    /// <para>
    /// ⚠️ 移植：WinUI 的 <c>InputKeyboardSource.GetKeyStateForCurrentThread</c> 在 Avalonia 没有
    /// 对应物，直接用 <see cref="KeyEventArgs.KeyModifiers"/> 的**位与**判断 Shift
    /// （不用 <c>HasFlag</c>，理由与原版相同：标志枚举里 HasFlag 在只置了别的位时会给出误导结果）。
    /// </para>
    /// </summary>
    private void HubAiInput_KeyDown(object? sender, KeyEventArgs e)
    {
        // ↑ 键（输入框为空时）：把最后一条提问拉回输入框，进入"编辑重发"状态。
        // 对标成熟工具的做法：改完直接替换那一轮，而不是再追加一条"我说错了"。
        if (e.Key == Key.Up
            && string.IsNullOrWhiteSpace(HubAiInput.Text)
            && !_busy)
        {
            var lastUser = _runtime.Chat.Snapshot().LastOrDefault(m => m.Role == "user");
            if (lastUser is not null)
            {
                HubAiInput.Text = lastUser.Content ?? "";
                HubAiInput.SelectionStart = HubAiInput.Text.Length;

                _editingFromHistory = true;

                // 记住"改的是存档里的哪一条" —— 提交时要挂到它的父节点下（新开一支），
                // 而不是把后面整段截掉。
                _editSource = _branch.LastOrDefault(x => x.Role == "user");
                e.Handled = true;
            }
            return;
        }

        if (e.Key != Key.Enter) return;

        var shiftDown = (e.KeyModifiers & KeyModifiers.Shift) == KeyModifiers.Shift;

        if (shiftDown)
        {
            // Shift+Enter：手动在光标处插一个换行（AcceptsReturn=False 下 TextBox 不会自己插）
            e.Handled = true;

            var caret = HubAiInput.SelectionStart;
            var text = HubAiInput.Text ?? "";

            if (caret < 0 || caret > text.Length) caret = text.Length;

            HubAiInput.Text = text.Insert(caret, "\n");
            HubAiInput.SelectionStart = caret + 1;
            return;
        }

        e.Handled = true;
        if (!_busy) _ = SendAsync();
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

    /// <summary>当前正在生成的那个助手气泡（换会话/重开后重置）。</summary>
    private Bubble? _liveBubble;

    /// <summary>当前会话正在显示的那一支（根 → 叶子）。分支切换、分叉定位都靠它。</summary>
    private List<SessionEntry> _branch = new();

    /// <summary>
    /// 「下一次发送要分叉」的标记（编辑重发 / 重新生成用）。
    /// 分叉方式是"挂到某个父节点下再发"而不是截断上下文：
    /// 旧的那一支原样留在存档里，界面上用 ‹1/2› 切回来。
    /// </summary>
    private bool _forkPending;

    /// <summary>分叉要挂到哪个节点下（null = 从根开始，等于新开一支）。</summary>
    private string? _forkParentId;

    /// <summary>分叉时保留的前缀条数（父节点在分支里的下标 + 1）。</summary>
    private int _forkKeep;

    /// <summary>这次分叉要不要把输入框的文字当成一条新提问追加（重新生成时为 false）。</summary>
    private bool _forkAppendUser = true;

    /// <summary>
    /// 是否处于「编辑上一条重发」状态（↑ 键把上一条 user 消息拉回输入框）。
    /// ⭐ 提交时不再"截断那一轮"，而是以 <see cref="_editSource"/> 的父节点为新分支起点。
    /// </summary>
    private bool _editingFromHistory;

    /// <summary>「编辑重发」针对的存档节点（被拉回输入框的那条提问）。</summary>
    private SessionEntry? _editSource;

    /// <summary>最近一次采集的结果。对话时直接复用，不再重采（首屏那张卡已经采过一次）。</summary>
    private MachineSnapshot? _snapshot;

    /// <summary>
    /// 跑一轮问答。
    ///
    /// <para>
    /// 三个关键细节：
    /// <list type="number">
    ///   <item><b>节流刷新</b>：SSE 一个 token 一个回调，每次都赋 <c>TextBlock.Text</c> 会卡死，
    ///         这里按 80ms 合批。</item>
    ///   <item><b>换气泡</b>：模型可能先说话、再调工具、再说话。第二段必须换新气泡，
    ///         否则"我先看看磁盘"和最终结论会糊成一段。</item>
    ///   <item><b>贴底才跟随</b>：用户往上翻历史时不能强行拽到底。</item>
    /// </list>
    /// </para>
    /// </summary>
    /// <summary>欢迎屏的建议卡：点一下就等于替用户把这句话发出去。</summary>
    /// <summary>
    /// 侧栏的滑入 / 滑出。
    ///
    /// <para>
    /// **布局由 IsVisible 决定，动画只负责位移与透明度**。
    /// 不能用「列宽 Auto + 动画面板 Width」：折叠后 Width 与 IsVisible 的状态会不一致，
    /// Auto 列仍按残留宽度占位，两栏明明收起了，内容却被挤到偏右。
    /// 现在：收起 = 播完淡出后设 <c>false</c>（列宽立刻归 0），展开 = 先 <c>true</c> 再滑进来。
    /// </para>
    /// <para>
    /// ⚠️ 移植：WinUI 的 <c>Storyboard + DoubleAnimation + EnableDependentAnimation</c> 在 Avalonia
    /// 里用 <see cref="Transitions"/>（改属性值即开始过渡）等价实现 —— Avalonia 没有"合成动画 /
    /// 非合成动画"的区分，也就不需要 EnableDependentAnimation。
    /// </para>
    /// </summary>
    /// <param name="exitX">收起时往哪边滑：左侧栏 -20、右侧栏 +20。</param>
    private static async void AnimateSidePanel(Control panel, bool collapse, double exitX)
    {
        try
        {
        if (panel.RenderTransform is not TranslateTransform translate)
        {
            translate = new TranslateTransform();
            panel.RenderTransform = translate;
        }

        var duration = TimeSpan.FromMilliseconds(collapse ? 160 : 220);
        Easing easing = collapse ? new CubicEaseIn() : new CubicEaseOut();

        panel.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = duration,
                Easing = easing,
            },
        };

        translate.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = TranslateTransform.XProperty,
                Duration = duration,
                Easing = easing,
            },
        };

        if (collapse)
        {
            panel.Opacity = 0;
            translate.X = exitX;

            // 等过渡播完（时长与上面一致），再收起并复位
            await Task.Delay(duration);

            panel.Transitions = null;
            translate.Transitions = null;

            panel.IsVisible = false;

            // 恢复成"展开态"的初始值，下次滑入才不会从错误位置开始
            translate.X = 0;
            panel.Opacity = 1;
        }
        else
        {
            panel.IsVisible = true;
            panel.Opacity = 0;
            translate.X = exitX;

            // 延后一拍再改目标值，确保"起始值"已经生效，过渡才会真的播出来
            await Task.Delay(16);

            panel.Opacity = 1;
            translate.X = 0;
        }
        }
        catch (Exception ex)
        {
            AppLog.Catch("ui", "播放侧栏动画", ex, LogLevel.Debug);
        }
    }

    /// <summary>输入框聚焦：整块输入容器描边变强调色，模拟网页那边 `:focus-within` 的效果。</summary>
    /// <summary>联网开关：跟「思考」对等，只影响是否把搜索工具交给模型。</summary>
    private void WebToggle_Click(object? sender, RoutedEventArgs e)
    {
        App.Settings.Current.HubAiWebEnabled = WebToggle.IsChecked ?? false;
        App.Settings.Save();
    }

    /// <summary>
    /// 新消息入场：淡入 + 上浮 10px。
    /// ⚠️ 移植：WinUI 里位移/透明度是**非合成动画**，必须开 `EnableDependentAnimation`；
    ///    Avalonia 的 <see cref="Transitions"/> 没有这个区分，照常改属性值即可。
    /// </summary>
    private static void PlayEnter(Control element)
    {
        if (element.RenderTransform is not TranslateTransform transform)
        {
            transform = new TranslateTransform();
            element.RenderTransform = transform;
        }

        transform.Y = 10;
        element.Opacity = 0;

        element.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(220),
            },
        };

        transform.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = TranslateTransform.YProperty,
                Duration = TimeSpan.FromMilliseconds(260),
                Easing = new CubicEaseOut(),
            },
        };

        // 延后一拍再改目标值，确保"起始值"已经生效（元素可能刚被加进视觉树）
        Dispatcher.UIThread.Post(() =>
        {
            element.Opacity = 1;
            transform.Y = 0;
        }, DispatcherPriority.Render);
    }

    /// <summary>收起 / 展开左侧历史栏</summary>
    private void ToggleHistory_Click(object? sender, RoutedEventArgs e)
    {
        var collapse = HistoryPanel.IsVisible;

        AnimateSidePanel(HistoryPanel, collapse, exitX: -20);

        App.Settings.Current.HubAiHistoryCollapsed = collapse;
        App.Settings.Save();
    }

    private async Task SendAsync()
    {
        // ⛔ 五个调用点都是 `_ = SendAsync()` / `Post(() => _ = SendAsync())` 这种
        //    不管结果的形式。这个方法体里 AiModelStore.Active、MachineProbe.CollectAsync、
        //    LoadTools、rt.Start 全都没兜 —— 一旦抛，任务异常没人观察（日志里什么都没有），
        //    而且 _busy 会一直停 true，输入框此后再也发不出去，只能重开页面。
        //    在入口兜住，异常至少能落进日志、界面也能恢复。
        try
        {
            await SendCoreAsync();
        }
        catch (Exception ex)
        {
            AppLog.Exception("hubai", ex, "发送消息");
            AddNotice("发送失败：" + ex.Message);
        }
        finally
        {
            // 走 SetBusy 而不是直接写 _busy —— 它同时要把输入框解锁、
            // 把「停止」换回「发送」、清掉「正在思考」状态。只置 _busy=false 的话
            // 界面会停在"停止"姿态且输入框一直禁用，等于没恢复。
            SetBusy(false);
        }
    }

    private async Task SendCoreAsync()
    {
        var text = HubAiInput.Text?.Trim();
        if (string.IsNullOrEmpty(text)) return;

        // 看历史时留下的「本次对话共 N tokens」页脚要清掉 ——
        // 它属于上一段对话，留在顶部会与新消息混淆。
        foreach (var stale in HubAiMessages.Children.OfType<TextBlock>()
                     .Where(t => t.Tag as string == HistoryFooterTag).ToList())
        {
            HubAiMessages.Children.Remove(stale);
        }

        var model = AiModelStore.Active;
        if (model is null)
        {
            AddNotice("尚未添加模型。请到「设置 → Hub AI → 模型服务」添加一个。");
            return;
        }

        var cfg = model.ToConfig(SecretStore.Load(model.EffectiveSecretId));

        if (!cfg.IsUsable)
        {
            AddNotice("当前模型的配置不完整。请到「设置 → Hub AI → 模型服务」填写服务地址与模型名称。");
            return;
        }

        // 同一条会话同时只允许一条流。HubAiRuntime.Start 也会挡，但那是不声不响地 return，
        // 页面这边就会一直停在"生成中"（插进去的用户气泡永远等不到回答）。
        if (_runtime.IsRunning)
        {
            AddNotice("这一条还在生成中，请等它结束，或先点停止。");
            return;
        }

        // ⭐ 编辑重发不再"截断重写"，而是**新开一支**：旧的提问和它的回答原样留在存档里，
        //    界面上用 ‹1/2› 切回来。
        if (_editingFromHistory)
        {
            _editingFromHistory = false;
            if (_editSource is not null) ForkForEdit(_editSource);
            _editSource = null;
        }

        // 上下文按会话隔离：发送前取（或建）当前会话的运行时。
        _runtime = HubAiRuntime.For(_currentSessionId);
        BindRuntime(_runtime);
        var rt = _runtime;

        var sessionAtStart = _currentSessionId;

        // ⭐ 分叉发送：新节点挂在指定父节点下（编辑重发 = 旧提问的父节点、重新生成 = 同一个提问）。
        //    正常续聊：挂在当前分支的叶子上。⛔ 正常续聊不能传 null —— SaveBranch 里 null 等于
        //    "从根起"，续聊的新节点会与之前的存档断开，整棵树碎成一段段孤链（上游 insider 版的实际行为）。
        string? forkParentId;
        bool appendUser;

        if (_forkPending)
        {
            forkParentId = _forkParentId;
            appendUser = _forkAppendUser;
            var forkKeep = _forkKeep;

            _forkPending = false;
            _forkAppendUser = true;
            _forkParentId = null;

            // 上下文截到分叉点：旧分支的内容不能带进这一轮，否则模型会同时看到"两条并行的问题"
            var prefix = forkKeep <= 0
                ? new List<SessionEntry>()
                : _branch.Take(forkKeep).ToList();

            rt.Chat.Restore(prefix.Select(ToMessage));
        }
        else
        {
            forkParentId = CurrentLeafId(sessionAtStart);
            appendUser = true;
        }

        HubAiInput.Text = string.Empty;
        SetBusy(true);
        _lastUserText = text;

        // 重新生成时不补提问气泡 —— 那一条本来就在界面上
        if (appendUser) HubAiMessages.Children.Add(MakeBubble(text, alignRight: true));

        // 一旦开始对话，欢迎屏收起、本机状态显示出来
        WelcomePanel.IsVisible = false;
        SidePanel.IsVisible = true;

        // 这一轮的气泡：运行时有变化就往它里面刷（切走再回来也能接上）
        var bubble = NewAssistantBubble();
        _liveBubble = bubble;

        // ⚠️ 先把"这条消息属于哪段存档"钉住：下面采集本机概况是 await 的，几百毫秒里
        //    用户完全可能已经切到别的会话；等回来再读页面字段，存档就写进别人那段了。
        var sessionId = sessionAtStart;

        var snapshot = _snapshot ?? await MachineProbe.CollectAsync();
        _snapshot = snapshot;

        // 记下"这一轮开始前上下文有多少条"：收尾时多出来的部分才是这一轮新产生的节点
        var before = rt.Chat.Snapshot().Count;

        // ⛔ 不 await、不等结果 —— 交给运行时在后台跑。
        //    页面切走 / 切会话都不影响它跑完；回来重新订阅 Changed 就能看到实时内容。
        rt.Start(
            cfg,
            snapshot,
            LoadTools(),
            text,
            onCompleted: doneUsage => OnUi(() => FinishRun(rt, sessionId, forkParentId, before, bubble, doneUsage)),
            onFailed: ex => OnUi(() => FailRun(rt, sessionId, forkParentId, before, bubble, ex)),
            appendUserMessage: appendUser,
            approveTool: ApproveToolAsync);
    }

    /// <summary>
    /// 一轮问答收尾（成功 / 用户停止都走这里）。
    /// 单独抽出来是因为 <see cref="HubAiRuntime.Start"/> 是**不等待**的：try/finally 结构
    /// 不再成立，收尾动作由回调触发。
    /// <para>
    /// rt / sessionId / bubble 都是**发起时**钉住的，不能改成读页面字段：
    /// 这一轮可能在后台跑完，那时用户早已切走，读页面字段会把结果写进别的会话。
    /// </para>
    /// </summary>
    private void FinishRun(HubAiRuntime rt, string? sessionId, string? forkParentId, int before,
                           Bubble? bubble, AiUsage usage, string? emptyText = "（已停止）")
    {
        // 只有页面还停在这条运行时上，才允许动界面
        var onScreen = ReferenceEquals(rt, _runtime);

        if (onScreen)
        {
            ShowStatus(null);
            RenderSoftwareHits();
            RenderActions(rt);
            SetBusy(false);
        }

        var body = rt.LiveBody;

        if (onScreen && bubble is not null)
        {
            // 一个 token 都没收到就结束了：把"已停止"写在气泡里，别留个空胶囊
            if (string.IsNullOrWhiteSpace(body))
            {
                if (emptyText is not null) MarkdownText.Apply(bubble.Body, emptyText);
            }
            else
            {
                // ⚠️ 最后那一小段增量可能被 PaintLive 的 80ms 节流吃掉 —— 收尾补一次全量重绘
                MarkdownText.Apply(bubble.Body, body);
            }

            bubble.Box.IsVisible = true;
            FinishBubble(bubble, usage, body);

            if (ReferenceEquals(_liveBubble, bubble)) _liveBubble = null;
        }

        PersistSession(rt, sessionId, forkParentId, before, usage);
    }

    /// <summary>请求失败：先把错误写清楚，再走统一的收尾（存档它已经生成的半截内容）。</summary>
    private void FailRun(HubAiRuntime rt, string? sessionId, string? forkParentId, int before,
                         Bubble bubble, Exception ex)
    {
        AppLog.Exception("hubai", ex, $"对话请求｜会话={sessionId ?? "(新建)"}｜已有气泡={before}");

        var onScreen = ReferenceEquals(rt, _runtime);

        if (onScreen)
        {
            AddNotice("请求失败：" + ex.Message);

            // 一个字都没生成出来 → 把错误顶在气泡里，否则那个气泡是空的
            if (string.IsNullOrWhiteSpace(rt.LiveBody))
                MarkdownText.Apply(bubble.Body, ex.Message);
        }

        FinishRun(rt, sessionId, forkParentId, before, bubble, AiUsage.Empty, emptyText: null);
    }

    /// <summary>当前是否已经有一个授权框在等（同一时刻只允许一个）。</summary>
    private bool _approvalOpen;

    /// <summary>
    /// 会改动系统的工具执行前的确认框。
    /// <para>
    /// ⛔ 默认动作是**拒绝**（DefaultButton = Close，Esc / 回车都不会误放行）。
    /// ⚠️ 运行时在后台线程回调，这里必须先切回 UI 线程再弹窗。
    /// ⚠️ 移植：FA 的 ContentDialog 直接 ShowAsync()，无需 XamlRoot。
    /// </para>
    /// </summary>
    /// <returns>true = 用户允许。</returns>
    private Task<bool> ApproveToolAsync(string id, string arguments)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        OnUi(async () =>
        {
            if (_approvalOpen)
            {
                tcs.TrySetResult(false);
                return;
            }

            _approvalOpen = true;

            try
            {
                var detail = string.IsNullOrWhiteSpace(arguments) ? "（无参数）" : arguments.Trim();
                if (detail.Length > 400) detail = detail[..400] + "…";

                var content = new StackPanel { Spacing = 8 };

                content.Children.Add(new TextBlock
                {
                    Text = $"助手要执行「{id}」，这个操作会改动本机状态。",
                    TextWrapping = TextWrapping.Wrap,
                });

                content.Children.Add(new TextBlock
                {
                    Text = detail,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 12,
                    Opacity = 0.75,
                    TextWrapping = TextWrapping.Wrap,
                });

                var dialog = new ContentDialog
                {
                    Title = "允许这次操作？",
                    Content = content,
                    PrimaryButtonText = "允许",
                    CloseButtonText = "拒绝",
                    DefaultButton = ContentDialogButton.Close,
                };

                var result = await dialog.ShowAsync();
                tcs.TrySetResult(result == ContentDialogResult.Primary);
            }
            catch (Exception ex)
            {
                AppLog.Exception("hubai", ex, "工具授权对话框｜处置=异常按拒绝处理");
                tcs.TrySetResult(false);
            }
            finally
            {
                _approvalOpen = false;
            }
        });

        return tcs.Task;
    }

    /// <summary>启用的工具。总闸关着、或工具包没装，都返回空 —— 模型于是只能看着体检单回答。</summary>
    private static IReadOnlyList<ToolDefinition> LoadTools() => ActiveTools.Load();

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
