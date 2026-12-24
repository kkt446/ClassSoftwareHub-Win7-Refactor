using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.SlideSync;
using ClassSoftwareHub.Desktop.Views;

namespace ClassSoftwareHub.Desktop.SlideSync.Ui
{
    /// <summary>
    /// 「课件续页」的侧边栏悬浮卡（Avalonia 控件实现，替代 Win32 GDI 的 <see cref="NativeOverlayCard"/>）。
    ///
    /// 定位：贴着 CSH 自带的 <see cref="ToolSidebarWindow"/> 长出来的一栏，位置关系与 VolumeWindow 相同
    /// （<see cref="EdgeGeometry.BesideAnchor"/> + 显隐时 HoldSidebar/ReleaseSidebar），但**不用** FlyoutChrome：
    /// 本卡需要「可点击但不抢焦点」—— FlyoutChrome 的 PointerEntered→Activate 会在鼠标掠过时抢走全屏放映的
    /// 键盘焦点。因此窗口壳自己搭：
    ///   · SystemDecorations=None、ShowInTaskbar=false、Topmost=true、ShowActivated=false；
    ///   · Show 之后补 WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW，并在构造期用
    ///     <c>Win32Properties.AddWndProcHookCallback</c> 拦截 WM_MOUSEACTIVATE → MA_NOACTIVATE；
    ///   · 隐藏走 Avalonia 的 Hide()（不走裸 ShowWindow，否则 Avalonia 侧仍以为可见，下次 Show 会被跳过）；
    ///   · 底色用不透明成品色（深 #202020 / 浅 #FCFCFC，与 FlyoutChrome.ApplyMaterial 一致）+ 圆角 8；
    ///   · 尺寸/位置一律用 <see cref="NativeMethods.SetWindowPos"/> 按物理像素设置（与 EdgeGeometry 的像素计算一致）。
    ///
    /// 不自动因鼠标离开而收：放映时卡片要一直显示。收起只有显式 HidePanel() / CloseRequested；
    /// 无人操作时由 sink 调 <see cref="SetCompact"/> 收成窄条（只显示大页码 + 进度条），点窄条内部切回展开
    /// 并触发 <see cref="ExpandRequested"/>（不会触发 JumpRequested）。
    /// </summary>
    public sealed partial class SidebarResumePanel : Window
    {
        // ── 尺寸（dip）───────────────────────────────────────────────────────
        private const double PanelWidthDip = 280;
        private const double CompactWidthDip = 176;
        private const double MinPanelHeightDip = 96;
        private const double CompactMinHeightDip = 64;
        private const double CornerRadiusDip = 8;
        private const int MaxHistoryRows = 6;

        // ── Win32 ────────────────────────────────────────────────────────────
        private const uint WmMouseActivate = 0x0021;
        private const int MaNoActivate = 3;
        private const uint SWP_NOREDRAW = 0x0008;

        private enum PanelMode
        {
            None,
            History,
            Files,
            SameName,
        }

        // 必须留字段：委托一旦被 GC，原生回调就指向野指针（同 Core/SelfDrawnFrame）。
        private readonly Win32Properties.CustomWndProcHookCallback _wndProcHook;

        // ── 窗口壳 / 动画 ────────────────────────────────────────────────────
        private IntPtr _hwnd;
        private RoundedCorners? _corners;
        private DispatcherTimer? _slideTimer;
        private DispatcherTimer? _slideWatchdog;
        private int _slideEpoch;
        private bool _slideRunning;
        private bool _visible;
        private string _lastEdge = "right";
        private PixelSize _sizePx;
        private PixelRect? _lastPlaced;

        // ── 卡片数据 ─────────────────────────────────────────────────────────
        private CardAppearance _look = new CardAppearance();
        private CardState? _state;
        private bool _showPanelButton = true;
        private bool _compact;
        private string _statusText = "";
        private string _lastEngineStatus = "";

        // ── 子面板状态 ───────────────────────────────────────────────────────
        private PanelMode _panel = PanelMode.None;
        private CardFileItem? _panelFile;
        private string _panelFileKey = "";
        private bool _historyFromFiles;
        private string _sameNameKey = "";
        private string _fileFilter = "";
        private int _filePage;
        private string _historySig = "";
        private string _filesSig = "";
        private string _sameNameSig = "";

        // ══════════════════════════════════════════════════════════════════
        //  公开 API
        // ══════════════════════════════════════════════════════════════════

        /// <summary>「从第 N 页接着讲」/「从开头开始」/ 整卡点击跳页。</summary>
        public event Action? JumpRequested;

        /// <summary>历史 / 文件 / 同名候选面板里点某条 → 文件路径 + 要跳到的页。</summary>
        public event Action<string, int>? HistoryJumpRequested;

        /// <summary>课前预备态「打开并接着讲」→ 要打开的课件路径 + 上次停下的页。</summary>
        public event Action<string, int>? OpenDeckRequested;

        /// <summary>齿轮 → 打开控制面板。</summary>
        public event Action? PanelRequested;

        /// <summary>权限不一致时的「切换到课件窗口」。</summary>
        public event Action? SwitchToSuiteRequested;

        /// <summary>右上角收起 → 请 sink 收卡片（sink 未接时本卡自行 HidePanel）。</summary>
        public event Action? CloseRequested;

        /// <summary>卡片内任意按下（含开关子面板、点击按钮、滚动）触发一次，给 sink 的自动隐藏计时器续期用。</summary>
        public event Action? Activity;

        /// <summary>紧凑窄条被点击、本卡已自行切回展开态后触发。</summary>
        public event Action? ExpandRequested;

        /// <summary>卡片现在是否显示在屏幕上。</summary>
        public bool IsPanelVisible => _visible;

        public SidebarResumePanel()
        {
            InitializeComponent();
            ShowActivated = false;

            _wndProcHook = OnWndProc;
            try
            {
                // 必须在 Show 之前挂：WM_MOUSEACTIVATE 要在第一次点击时就拦住，否则会抢走放映焦点。
                Win32Properties.AddWndProcHookCallback(this, _wndProcHook);
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "挂载侧栏续页卡窗口钩子", ex, LogLevel.Debug);
            }

            try { ThemeCompat.Apply(Root, external: true); }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡应用主题", ex, LogLevel.Debug); }

            ConfigureEvents();
            ApplyThemeColors();
        }

        /// <summary>外观 + 初始状态配置（sink 建卡后调一次）。</summary>
        public void Configure(CardAppearance look, CardState? initial, bool showPanelButton = true)
        {
            if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => Configure(look, initial, showPanelButton)); return; }

            _look = look ?? new CardAppearance();
            _showPanelButton = showPanelButton;
            if (initial != null)
            {
                _state = initial;
                _lastEngineStatus = initial.Status ?? "";
                _statusText = _lastEngineStatus;
                NormalizePanels(initial);
            }
            ApplyThemeColors();
            Render();
        }

        /// <summary>只换外观（ClassIsland 换主题 / 设置页改颜色时）。</summary>
        public void SetAppearance(CardAppearance look)
        {
            if (look == null) return;
            if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => SetAppearance(look)); return; }
            _look = look;
            Render();
        }

        /// <summary>推一帧完整状态。sink 保证在 UI 线程调用；非 UI 线程也不抛，自动 Post 回 UI 线程。</summary>
        public void Update(CardState state)
        {
            if (state == null) return;
            if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => Update(state)); return; }
            try
            {
                // 状态行只由 SetStatus（服务层 / 引擎状态变化时）驱动 —— 等价于旧卡里 statusText 的语义：
                // Update 只换整帧数据，不覆盖临时状态（「正在跳转…」这类）。
                _state = state;
                NormalizePanels(state);
                Render();
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "更新侧栏续页卡", ex, LogLevel.Debug);
            }
        }

        /// <summary>临时状态行（「正在跳转…」「打不开课件」这类），不覆盖整帧数据。</summary>
        public void SetStatus(string text)
        {
            if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => SetStatus(text)); return; }
            _statusText = text ?? "";
            Render();
        }

        /// <summary>控制右上角齿轮显隐。</summary>
        public void SetShowPanelButton(bool on)
        {
            if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => SetShowPanelButton(on)); return; }
            _showPanelButton = on;
            Render();
        }

        /// <summary>
        /// 在侧边栏旁显示；已经显示则不重播滑入，只按当前侧边栏位置/尺寸重新定位
        /// （换边、缩放、侧边栏展开高度变化都靠这里跟上）。
        /// </summary>
        public void ShowBesideSidebar()
        {
            if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(ShowBesideSidebar); return; }
            try
            {
                ApplyThemeColors();

                if (_visible && IsVisible)
                {
                    Render();
                    Reposition(force: true);
                    RaiseTopmost();
                    return;
                }

                Render();
                var m = ComputeMetrics();
                var edge = EdgeNow();
                var anchor = AnchorFor(edge, m.Work);
                var (start, final) = EdgeGeometry.BesideAnchor(edge, anchor, m.Work, m.W, m.H, m.Scale);

                StopSlide();
                _lastEdge = edge;
                _sizePx = new PixelSize(m.W, m.H);
                _lastPlaced = new PixelRect(final.X, final.Y, m.W, m.H);

                if (!IsVisible)
                {
                    // 首次/隐藏后显示：先把尺寸、起点按 DIP 摆好再 Show（避免默认尺寸闪一帧）。
                    try
                    {
                        Width = m.W / m.Scale;
                        Height = m.H / m.Scale;
                        Position = start;
                    }
                    catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); }
                    Show();
                }

                _hwnd = Backdrop.TryGetHwnd(this);
                ApplyNoActivateStyles();

                var hwnd = EnsureHwnd();
                if (hwnd != IntPtr.Zero)
                {
                    try { WindowChrome.RemoveBorder(hwnd, rounded: true, dark: IsDarkTheme()); }
                    catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡去边框", ex, LogLevel.Debug); }
                    ApplyNoActivateStyles();
                    try { _corners ??= RoundedCorners.Attach(this, CornerRadiusDip, force: true); }
                    catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); }
                    _corners?.Refresh();
                }

                RaiseTopmost();
                MoveResizePx(start, m.W, m.H);
                _corners?.Refresh();

                _visible = true;
                try { VolumeFlyoutGroup.HoldSidebar(); } catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); }
                SlideTo(start, final, 220, easeIn: false, done: null);
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "显示侧栏续页卡", ex);
                try { if (IsVisible) Hide(); } catch (Exception ex2) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex2, LogLevel.Debug); }
                _visible = false;
                try { VolumeFlyoutGroup.ReleaseSidebar(); } catch (Exception ex2) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex2, LogLevel.Debug); }
            }
        }

        /// <summary>
        /// 隐藏本卡（只隐藏自己 + ReleaseSidebar，不强制收起侧边栏；侧边栏收起由 sink 的轮询决定）。
        /// 同时复位子面板与紧凑态，下次显示是完整卡片。
        /// </summary>
        public void HidePanel()
        {
            if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(HidePanel); return; }
            if (!_visible)
            {
                if (!_slideRunning)
                {
                    try { if (IsVisible) Hide(); } catch (Exception ex2) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex2, LogLevel.Debug); }
                }
                return;
            }

            _visible = false;
            StopSlide();
            _compact = false;
            ResetPanels();
            _lastPlaced = null;

            try
            {
                var hwnd = EnsureHwnd();
                if (hwnd == IntPtr.Zero || !IsVisible)
                {
                    FinishHide();
                    return;
                }

                var from = CurrentPositionPx();
                var size = _sizePx;
                if (size.Width <= 0 || size.Height <= 0)
                {
                    try { if (NativeMethods.GetWindowRect(hwnd, out var r)) size = new PixelSize(r.Width, r.Height); } catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); }
                }
                var edge = string.IsNullOrEmpty(_lastEdge) ? EdgeNow() : _lastEdge;
                var to = EdgeGeometry.FullyOut(from, edge, EdgeGeometry.Thickness(edge, size.Width, size.Height));
                SlideTo(from, to, 150, easeIn: true, done: FinishHide);
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "隐藏侧栏续页卡", ex, LogLevel.Debug);
                FinishHide();
            }
        }

        /// <summary>
        /// 紧凑窄条（无人操作自动收起）：只显示大页码 + 进度条，点窄条自行切回展开并触发
        /// <see cref="ExpandRequested"/>；compact 状态下点击绝不触发 JumpRequested。
        /// </summary>
        public void SetCompact(bool compact)
        {
            if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => SetCompact(compact)); return; }
            if (_compact == compact) return;
            _compact = compact;
            if (compact) ResetPanels();
            Render();
        }

        // ══════════════════════════════════════════════════════════════════
        //  窗口壳 / 生命周期
        // ══════════════════════════════════════════════════════════════════

        private void ConfigureEvents()
        {
            try
            {
                // 任意按下都算一次活动（含按钮、子面板、空白处）。隧道阶段 + handledEventsToo：
                // Button 会把事件标 handled，普通冒泡订阅收不到。
                Root.AddHandler(InputElement.PointerPressedEvent,
                    new EventHandler<PointerPressedEventArgs>((_, _) => RaiseActivity()),
                    RoutingStrategies.Tunnel, handledEventsToo: true);
                Root.PointerWheelChanged += (_, _) => RaiseActivity();
                Root.Tapped += Root_Tapped;
                Root.ActualThemeVariantChanged += (_, _) => OnThemeVariantChanged();
                Closed += (_, _) =>
                {
                    _visible = false;
                    StopSlide();
                    _hwnd = IntPtr.Zero;
                    try { VolumeFlyoutGroup.ReleaseSidebar(); } catch (Exception ex2) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex2, LogLevel.Debug); }
                };
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "初始化侧栏续页卡事件", ex, LogLevel.Debug);
            }
        }

        /// <summary>
        /// 拦截 WM_MOUSEACTIVATE：返回 MA_NOACTIVATE，点卡片不把全屏放映的键盘焦点抢走。
        /// （钩子在 Avalonia 的 WndProc 之前调用，handled=true 完全接管这条消息。）
        /// </summary>
        private IntPtr OnWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WmMouseActivate)
            {
                handled = true;
                return new IntPtr(MaNoActivate);
            }
            return IntPtr.Zero;
        }

        /// <summary>WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW：不抢焦点、不进 Alt+Tab。每次 Show 之后都要补（Avalonia 会重写扩展样式）。</summary>
        private void ApplyNoActivateStyles()
        {
            var hwnd = EnsureHwnd();
            if (hwnd == IntPtr.Zero) return;
            try
            {
                var ex = NativeMethodsEx.GetWindowLongPtr(hwnd, NativeMethodsEx.GWL_EXSTYLE).ToInt64();
                ex |= (long)NativeMethods.WS_EX_NOACTIVATE | (long)NativeMethods.WS_EX_TOOLWINDOW;
                ex &= ~(long)NativeMethods.WS_EX_APPWINDOW;
                NativeMethodsEx.SetWindowLongPtr(hwnd, NativeMethodsEx.GWL_EXSTYLE, new IntPtr(ex));
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "设置侧栏续页卡窗口样式", ex, LogLevel.Debug);
            }
        }

        private void RaiseTopmost()
        {
            var hwnd = EnsureHwnd();
            if (hwnd == IntPtr.Zero) return;
            try
            {
                NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); }
        }

        private void FinishHide()
        {
            try { if (IsVisible) Hide(); } catch (Exception ex2) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex2, LogLevel.Debug); }
            _lastPlaced = null;
            try { VolumeFlyoutGroup.ReleaseSidebar(); } catch (Exception ex2) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex2, LogLevel.Debug); }
        }

        private void OnThemeVariantChanged()
        {
            try
            {
                ApplyThemeColors();
                Render();
                if (_visible)
                {
                    var hwnd = EnsureHwnd();
                    if (hwnd != IntPtr.Zero)
                    {
                        try { WindowChrome.RemoveBorder(hwnd, rounded: true, dark: IsDarkTheme()); } catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); }
                        ApplyNoActivateStyles();
                        RaiseTopmost();
                        _corners?.Refresh();
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "侧栏续页卡主题切换", ex, LogLevel.Debug);
            }
        }

        private void ApplyThemeColors()
        {
            try
            {
                var dark = IsDarkTheme();
                var color = dark
                    ? Color.FromRgb(0x20, 0x20, 0x20)   // 与 FlyoutChrome.ApplyMaterial / ToolSidebarWindow.ApplyPanelBrush 逐字一致
                    : Color.FromRgb(0xFC, 0xFC, 0xFC);
                var brush = new SolidColorBrush(color);
                Background = brush;
                Panel.Background = brush;
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); }
        }

        private bool IsDarkTheme()
        {
            try
            {
                var v = Root.ActualThemeVariant;
                if (v == ThemeVariant.Dark) return true;
                if (v == ThemeVariant.Light) return false;
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); }
            try { return ThemeBrush.IsDark(this); } catch { return false; }
        }

        private IntPtr EnsureHwnd()
        {
            if (_hwnd != IntPtr.Zero) return _hwnd;
            try { _hwnd = Backdrop.TryGetHwnd(this); } catch { _hwnd = IntPtr.Zero; }
            return _hwnd;
        }

        private double Scale()
        {
            try { return RenderScaling > 0 ? RenderScaling : 1.0; } catch { return 1.0; }
        }

        private PixelRect WorkArea()
        {
            try
            {
                var s = Screens.Primary;
                if (s != null)
                {
                    var wa = s.WorkingArea;
                    if (wa.Width > 0 && wa.Height > 0) return wa;
                }
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); }
            return new PixelRect(0, 0, 1920, 1040);
        }

        private static string EdgeNow()
        {
            try
            {
                var e = ToolSidebarWindow.CurrentEdge;
                if (e is "left" or "top" or "bottom" or "right") return e;
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); }
            return "right";
        }

        private static PixelRect AnchorFor(string edge, PixelRect work)
        {
            try { return ToolSidebarWindow.CurrentRect ?? EdgeGeometry.EdgeBar(edge, work); }
            catch { return EdgeGeometry.EdgeBar(edge, work); }
        }

        private PixelPoint CurrentPositionPx()
        {
            var hwnd = EnsureHwnd();
            if (hwnd != IntPtr.Zero)
            {
                try { if (NativeMethods.GetWindowRect(hwnd, out var r)) return new PixelPoint(r.Left, r.Top); } catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); }
            }
            try { return Position; } catch { return default; }
        }

        /// <summary>按物理像素设置位置与尺寸（不激活、不改 Z 序；置顶由 RaiseTopmost 单独补）。</summary>
        private void MoveResizePx(PixelPoint p, int w, int h)
        {
            var hwnd = EnsureHwnd();
            if (hwnd != IntPtr.Zero)
            {
                try
                {
                    NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, p.X, p.Y, w, h,
                        NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
                    return;
                }
                catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); }
            }
            try
            {
                var scale = Scale();
                Position = p;
                Width = w / scale;
                Height = h / scale;
            }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); }
        }

        private void RaiseActivity()
        {
            var h = Activity;
            if (h == null) return;
            try { h(); }
            catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡 Activity", ex, LogLevel.Debug); }
        }

        // ── 尺寸 / 定位 ──────────────────────────────────────────────────────

        /// <summary>按当前内容实测高度（dip）；宽度固定（展开 280 / 窄条 176）。</summary>
        private Size MeasureDip()
        {
            var widthDip = _compact ? CompactWidthDip : PanelWidthDip;
            double h;
            try
            {
                Panel.InvalidateMeasure();
                Panel.Measure(new Size(widthDip, double.PositiveInfinity));
                h = Panel.DesiredSize.Height;
            }
            catch
            {
                h = _compact ? 72 : 180;
            }
            if (!(h > 0)) h = _compact ? 72 : 180;
            h = Math.Ceiling(h);
            var min = _compact ? CompactMinHeightDip : MinPanelHeightDip;
            if (h < min) h = min;
            return new Size(widthDip, h);
        }

        private (int W, int H, PixelRect Work, double Scale) ComputeMetrics()
        {
            var scale = Scale();
            var dip = MeasureDip();
            var work = WorkArea();
            var w = Math.Max(1, (int)Math.Round(dip.Width * scale));
            var h = Math.Max(1, (int)Math.Round(dip.Height * scale));
            if (work.Height > 0 && h > work.Height) h = work.Height;
            return (w, h, work, scale);
        }

        /// <summary>按当前锚点与尺寸重排（已显示时）；尺寸/位置都没变就不动窗口。返回是否真的挪了。</summary>
        private bool Reposition(bool force = false)
        {
            if (!_visible || !IsVisible) return false;
            try
            {
                var m = ComputeMetrics();
                var edge = EdgeNow();
                var anchor = AnchorFor(edge, m.Work);
                var (_, final) = EdgeGeometry.BesideAnchor(edge, anchor, m.Work, m.W, m.H, m.Scale);
                var rect = new PixelRect(final.X, final.Y, m.W, m.H);

                if (!force && _sizePx.Width == m.W && _sizePx.Height == m.H
                    && _lastPlaced == rect && string.Equals(_lastEdge, edge, StringComparison.Ordinal))
                    return false;

                if (_slideRunning) StopSlide();
                _lastEdge = edge;
                _sizePx = new PixelSize(m.W, m.H);
                _lastPlaced = rect;
                MoveResizePx(final, m.W, m.H);
                _corners?.Refresh();
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Catch("ui", "重排侧栏续页卡", ex, LogLevel.Debug);
                return false;
            }
        }

        // ── 滑入 / 滑出（与 FlyoutSlider 同一套按帧 SetWindowPos；只用 Platform.NativeMethods）──

        private void StopSlide()
        {
            _slideEpoch++;
            try { _slideTimer?.Stop(); } catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); }
            try { _slideWatchdog?.Stop(); } catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); }
            _slideTimer = null;
            _slideWatchdog = null;
            _slideRunning = false;
        }

        private void SlideTo(PixelPoint from, PixelPoint to, double ms, bool easeIn, Action? done)
        {
            StopSlide();
            _slideRunning = true;
            var epoch = ++_slideEpoch;
            var hwnd = EnsureHwnd();
            var sw = Stopwatch.StartNew();
            DispatcherTimer? timer = null;

            void Finish()
            {
                if (epoch != _slideEpoch) return;
                try { timer?.Stop(); } catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); }
                try { _slideWatchdog?.Stop(); } catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); }
                _slideTimer = null;
                _slideWatchdog = null;
                _slideRunning = false;
                if (hwnd != IntPtr.Zero)
                {
                    try
                    {
                        NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, to.X, to.Y, 0, 0,
                            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | SWP_NOREDRAW | NativeMethods.SWP_NOACTIVATE);
                    }
                    catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); }
                }
                try { done?.Invoke(); }
                catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡滑动收尾", ex, LogLevel.Debug); }
            }

            if (hwnd == IntPtr.Zero || ms <= 0 || from == to)
            {
                Finish();
                return;
            }

            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(8) };
            timer.Tick += (_, _) =>
            {
                if (epoch != _slideEpoch) { try { timer?.Stop(); } catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); } return; }
                var t = Math.Clamp(sw.Elapsed.TotalMilliseconds / ms, 0, 1);
                var e = easeIn ? t * t * t : 1 - Math.Pow(1 - t, 3);
                try
                {
                    NativeMethods.SetWindowPos(hwnd, IntPtr.Zero,
                        (int)Math.Round(from.X + (to.X - from.X) * e),
                        (int)Math.Round(from.Y + (to.Y - from.Y) * e),
                        0, 0,
                        NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | SWP_NOREDRAW | NativeMethods.SWP_NOACTIVATE);
                }
                catch (Exception ex) { AppLog.Catch("ui", "侧栏续页卡窗口操作", ex, LogLevel.Debug); }
                if (t >= 1) Finish();
            };
            _slideTimer = timer;
            timer.Start();

            // 计时器万一停摆：到点直接落位收尾，绝不卡在半路。
            var wd = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms + 400) };
            wd.Tick += (_, _) =>
            {
                wd.Stop();
                if (epoch == _slideEpoch) Finish();
            };
            _slideWatchdog = wd;
            wd.Start();
        }


    }
}
