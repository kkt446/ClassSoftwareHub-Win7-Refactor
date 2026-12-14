using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Win32;
using AvaloniaDialog = FluentAvalonia.UI.Controls.ContentDialog;
// ⚠️ TrayIcon 撞名：Avalonia.Controls.TrayIcon 与 Services.TrayIcon 同时在 using 区（CS0104）。
//    本工程托盘用的是自研 Services.TrayIcon（Shell_TrayAddMessage 那套），用别名消歧义。
using Win32TrayIcon = ClassSoftwareHub.Desktop.Services.TrayIcon;

namespace ClassSoftwareHub.Desktop;

/// <summary>
/// 主窗口。对应 WinUI 原版 <c>MainWindow.xaml(.cs)</c>（1867 行）。
///
/// ⚠️ 移植要点（逐条，详见交付总结）：
///   · 无边框 / 自定义标题栏：原版 <c>ExtendsContentIntoTitleBar = true</c> + <c>SetTitleBar</c>；
///     Avalonia 用 <c>ExtendClientAreaToDecorationsHint</c> + <c>ExtendClientAreaChromeHints</c> +
///     <c>ExtendClientAreaTitleBarHeightHint</c>（见 <see cref="ConfigureTitleBar"/> 的选择理由）。
///   · 窗口材质：一律 <c>Platform.Backdrop.Apply</c>（自动分级降级到 Win7 的 Aero 毛玻璃 / 纯色）。
///   · 主题：一律 <c>Platform.ThemeCompat.Apply/Notify</c>。
///   · 网页浮层（WebSheet）：Avalonia 没有 WebView2 控件 → 见 <c>Views/WebSheetHost</c>。
/// </summary>
public sealed partial class MainWindow : Window
{
    /// <summary>
    /// 网页浮层的进场/退场位移（对应原版 XAML 里的 &lt;TranslateTransform x:Name="WebSheetShift"&gt;）。
    /// Avalonia 的 x:Name 字段生成器不给属性元素里的 Transform 生成字段，
    /// 这里改成从 RenderTransform 手动取，语义与原版一致。
    /// </summary>
    private TranslateTransform WebSheetShift =>
        (TranslateTransform)((Avalonia.Controls.Border)WebSheetCard).RenderTransform!;

    // 从容器解析接缝（架构第 2 步的第一个真实消费方）：优先拿注入的 ISettingsStore，
    // 容器尚未就绪时退回 App.Settings —— 两者本就是同一实例（组合根有 ReferenceEquals 自守卫兜底），
    // 所以无论走哪条，行为一字不变。字段类型从具体 SettingsStore 收成接缝 ISettingsStore，
    // 正是"依赖抽象而非实现"的第一处落地。
    private readonly ISettingsStore _settings =
        (App.Container?.GetService(typeof(ISettingsStore)) as ISettingsStore) ?? App.Settings;
    private readonly BridgeService _bridge;
    private readonly WebViewRuntimeService _runtime = App.WebRuntime;

    private bool _themeFromWeb;
    private bool _firstActivated;

    /// <summary>Shell 初始化被推迟到初次配置结束（见构造函数里的说明）。</summary>
    private bool _shellPending;

    /// <summary>可见性看门狗是不是已经装过（初次配置那条路会在向导结束后才装）。</summary>
    private bool _visibleWatchdogStarted;

    private readonly bool _startMinimized;
    private readonly bool _startPalette;

    private Win32TrayIcon? _tray;
    private Win32TrayIcon? _trayTools;      // 第二个托盘图标：常用工具（左键直接开工具窗口）

    /// <summary>全局快捷键（自上游 dv1.2.3-insider1.2 移植）。主窗口关闭时随窗口一起释放。</summary>
    private Services.HotkeyService? _hotkeys;
    private bool _exitRequested;
    private bool _finishing;                 // FinishExit 防重入（ExitApp / OnWindowClosed 两条路都会走到）

    /// <summary>
    /// 「托盘不可用」时用户点了几次关闭。第一次拦成最小化并说明原因，第二次放行退出 ——
    /// 托盘挂了还死拦着，用户就只能去任务管理器了。
    /// </summary>
    private int _trayUnavailableCloses;

    /// <summary>
    /// 主窗口是不是**我们自己**收进托盘的（点 × / 托盘菜单 / 启动参数 --minimized、--palette）。
    ///
    /// 存在的意义是给「可见性看门狗」一个"别多管闲事"的开关：
    /// 用户故意收起来的窗口，看门狗绝不能自作主张再弹出来。
    /// </summary>
    private bool _hiddenToTray;

    /// <summary>可见性看门狗的命中次数 —— 只用来限制日志刷屏。</summary>
    private int _visibleWatchdogHits;

    /// <summary>托盘气泡被点的时候要干什么（不同的通知点进去该去不同的地方）。</summary>
    private Action? _balloonAction;

    /// <summary>当前正开着的下载进度弹窗（同时只有一个）。</summary>
    private ContentDialog? _downloadDialog;

    /// <summary>
    /// 由下载弹窗负责报结果的任务 id 集合。
    /// ⚠️ 不能只存一个字段：两次下载前后脚触发时，后一条会把前一条的 id 覆盖掉，
    ///    前一条跑完就既没有弹窗报结果、又被这条记录挡掉系统通知（审计 P2 #28）。
    /// 下载线程会读它（Finished 事件），所以用并发容器。
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _dialogDownloadTaskIds = new(StringComparer.Ordinal);

    /// <summary>网页上报的「可拖动矩形」（物理像素），仅在开启原生 caption 区域时使用。</summary>
    private readonly List<Rect> _webCaptionRects = new();

    // ── 网页浮层宿主（CoreWebView2 子窗口） ──
    private Views.WebSheetHost? _sheetHost;

    /// <summary>
    /// 窗口几何变化（含拖拽期间的合并帧）做完重活之后触发：
    /// 工具宿主页（Pages/ToolHostPage）用它重摆自己的网页子窗口。
    /// </summary>
    internal event Action? ToolHostGeometryChanged;
    private bool _sheetReady;
    private string _sheetUrl = "";

    /// <summary>
    /// 启动计时是否打点：只有带 <c>--perf-probe</c> 启动才开（2026-12-06）。
    ///
    /// <para>
    /// ⚠️ 为什么不常开：<see cref="Core.AppLog"/> 每写一行都 <c>Flush()</c> 落盘（为了强杀 / 崩溃后
    /// 还能读到那一行）。启动链上原本已有十几条打点，再加十来条计时探针实测会把首屏拖慢 ~400ms ——
    /// 探针本身成了瓶颈，测出来的数字就没意义了。所以探针只在测量时开。
    /// </para>
    /// </summary>
    private static readonly bool PerfProbe =
        Environment.GetCommandLineArgs().Any(a => a.Equals("--perf-probe", StringComparison.OrdinalIgnoreCase));


    /// <summary>
    /// 启动后台同步内容：从站点仓库把软件数据拖到本地缓存
    /// （%LOCALAPPDATA%\ClassSoftwareHub\content）。
    ///
    /// ⚠️ 安装包不再自带内容包之后，这条路是**新装机器拿到清单的唯一途径**，所以：
    ///   · 全程置 <see cref="Core.ContentStore.IsSyncing"/>，界面据此显示"正在获取软件清单…"，
    ///     而不是让用户对着"清单为空"发懵；
    ///   · 同步完 <c>Load()</c> 会触发 <c>Changed</c>，停在本页的用户也会立刻看到列表。
    /// </summary>
    private async Task SyncContentAsync()
    {
        App.Content.SetSyncing(true);
        try
        {
            var before = App.Content.SourceKind;
            var result = await Services.ContentUpdater.SyncAsync();

            if (!result.Updated && before == "cache") return;

            // 有更新（或本来还没拿到内容）→ 重新读一遍，内容源切到本地缓存
            var oldSource = App.Content.Source;
            var oldCount = App.Content.Apps.Count;
            App.Content.Load();

            var changed = App.Content.Source != oldSource || App.Content.Apps.Count != oldCount;
            if (changed)
                Core.AppLog.Info("content", $"内容源切换｜结果={result.Message}｜{oldSource} → {App.Content.Source}");
        }
        catch
        {
            // 内容同步失败不打扰用户：界面上有"重新获取"入口
        }
        finally
        {
            App.Content.SetSyncing(false);
        }
    }

    /// <summary>原生外壳（首页卡片等要从这里跳导航）。</summary>
    public Pages.ShellPage Shell => NativeShell;

    // ============================================================
    // 窗口 & 标题栏
    // ============================================================

    private bool _iconApplied;

    /// <summary>图标文件：优先用内嵌的 AppIcon.ico（多尺寸），取不到就退回 exe 自己。</summary>
    private static string IconPath()
    {
        var ico = EmbeddedAssets.ExtractToCache("AppIcon.ico", "AppIcon.ico");
        if (!string.IsNullOrEmpty(ico) && File.Exists(ico)) return ico;
        return Environment.ProcessPath ?? "";
    }

    /// <summary>「常用工具」托盘图标用的图标：扳手那个（跟主界面图标区分开）。</summary>
    private static string ToolIconPath()
    {
        var ico = EmbeddedAssets.ExtractToCache("ToolIcon.ico", "ToolIcon.ico");
        if (!string.IsNullOrEmpty(ico) && File.Exists(ico)) return ico;
        return IconPath();
    }

    /// <summary>把内嵌的 512 图标读成 Avalonia 位图（标题栏小图标 / 加载图用）。</summary>
    private static Bitmap? LoadBitmapFromCache(string embeddedName, string outName)
    {
        try
        {
            var path = EmbeddedAssets.ExtractToCache(embeddedName, outName);
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            return new Bitmap(path);
        }
        catch { return null; }
    }

    private static Bitmap? LoadAppIconImage() => LoadBitmapFromCache("AppIcon-512.png", "AppIcon-512.png");

    /// <summary>
    /// 打窗口图标。除了 Avalonia 的 <c>Icon</c> 之外再补一发老式的 WM_SETICON ——
    /// 有的环境下只设 Avalonia 图标不生效，任务栏 / Alt-Tab 就一直是系统默认图标。
    /// </summary>
    /// <summary>WM_SETICON 挂上的原生图标句柄；窗口不接管所有权，替换与关窗时须 DestroyIcon。</summary>
    private IntPtr _hIconBig;
    private IntPtr _hIconSmall;

    private void ApplyWindowIcon(IntPtr hwnd)
    {
        var icon = IconPath();
        if (icon.Length == 0) return;

        try
        {
            if (File.Exists(icon)) Icon = new WindowIcon(icon);
        }
        catch { }

        try
        {
            var big = NativeMethods.LoadImage(IntPtr.Zero, icon, NativeMethods.IMAGE_ICON, 32, 32, NativeMethods.LR_LOADFROMFILE);
            var small = NativeMethods.LoadImage(IntPtr.Zero, icon, NativeMethods.IMAGE_ICON, 16, 16, NativeMethods.LR_LOADFROMFILE);
            if (big != IntPtr.Zero) NativeMethods.SendMessage(hwnd, NativeMethods.WM_SETICON, NativeMethods.ICON_BIG, big);
            if (small != IntPtr.Zero) NativeMethods.SendMessage(hwnd, NativeMethods.WM_SETICON, NativeMethods.ICON_SMALL, small);
            NativeMethods.DestroyIcon(_hIconBig);
            NativeMethods.DestroyIcon(_hIconSmall);
            _hIconBig = big;
            _hIconSmall = small;
        }
        catch { }
    }

    private void ConfigureWindow()
    {
        // 给进程一个显式的任务栏身份：任务栏按这个 id 取图标，
        // 避免 Windows 拿旧缓存（上次那个"只有 256 一张图、缩不来"的 ico）继续显示通用图标。
        try { NativeMethods.SetCurrentProcessExplicitAppUserModelID("c1201y.ClassSoftwareHub.Desktop"); }
        catch { /* 设不上不影响使用 */ }

        // 自启项自愈：Run 值不会自己跟着 exe 走。换安装位置、升级、跑过构建产物之后，
        // 它就指向一条已经不存在的路径 —— 开机时「什么都没启动」，但界面上开关还是开着的。
        // ⚠️ 只在开着自启时校正；关着就一个字都别动。
        if (_settings.Current.AutoStart) ApplyAutoStart();

        var hwnd = TryGetHwnd();
        if (hwnd != IntPtr.Zero)
        {
            try { ApplyWindowIcon(hwnd); } catch { }

            // 窗口显示之后再补一次：有的环境下窗口一显示图标会被系统重置回默认
            Activated += (_, _) =>
            {
                if (_iconApplied) return;
                _iconApplied = true;
                try { ApplyWindowIcon(hwnd); } catch { }
            };
        }

        try
        {
            CanResize = true;

            // ⛔ 主窗口**固定不置顶**（2026-12-05 用户要求）：教室场景里置顶的是常用工具浮窗与侧边栏，
            //    主窗口一置顶就把课件挡了；而且这个开关被误开后，用户只看到"主界面压在所有窗口上"，
            //    很难联想到是设置里那一项。设置页的「窗口始终置于最前」已随之删除。
            //    ⇒ 别改回 `_settings.Current.AlwaysOnTop`；浮窗各自按 PaletteOnTop / SidebarTopMostMode 走。
            Topmost = false;

            // ⚠️ 存档尺寸必须**按当前屏幕夹一次**：存档里那对 1280×655 是上一台机器/上一个分辨率
            //    留下的，换台机器（或换了缩放）之后可能比现在的屏幕还大，窗口就会长到屏幕外面去，
            //    用户看到的现象正是"程序在跑，主界面不显示"（实测反馈）。
            //    上下限都按屏幕算：屏幕本身就矮（老投影机 1024×768）时，下限要让步，否则窗口永远装不下。
            var primary = Screens.Primary;
            var work = primary?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);
            var scale = primary?.Scaling ?? 1.0;
            if (scale <= 0) scale = 1.0;

            var workW = (int)(work.Width / scale);
            var workH = (int)(work.Height / scale);

            var maxW = Math.Max(640, workW - 40);          // 留 40dip 余量，别贴着边
            var maxH = Math.Max(480, workH - 60);
            var minW = Math.Min(900, maxW);
            var minH = Math.Min(600, maxH);

            MinWidth = minW;
            MinHeight = minH;

            // 记住大小=关：构造期就按工作区大小，别先摆成上次的窗口尺寸再最大化（那就是"抽两下"）
            if (_settings.Current.RememberWindowBounds)
            {
                Width = Math.Clamp(_settings.Current.WindowWidth, minW, maxW);
                Height = Math.Clamp(_settings.Current.WindowHeight, minH, maxH);
            }
            else
            {
                Width = maxW;
                Height = maxH;
            }

            // 夹完之后把真正生效的尺寸写回去，免得下次启动又拿旧的超大值来夹
            if (_settings.Current.WindowWidth != (int)Width || _settings.Current.WindowHeight != (int)Height)
            {
                _settings.Current.WindowWidth = (int)Width;
                _settings.Current.WindowHeight = (int)Height;
                try { _settings.Save(); } catch { }
            }

            // 位置 / 大小 / 最大化：恢复上次的，并按屏幕夹一趟
            LoadWindowBounds();

            // 拖动 / 缩放时**防抖**落盘（每次移动都写文件太费）
            PositionChanged += (_, _) => ScheduleBoundsSave();
            SizeChanged += (_, _) => ScheduleBoundsSave();
        }
        catch { }

        Opened += (_, _) => EnsureStartMaximized();

        Closing += (_, _) =>
        {
            Core.AppLog.Info("exit", "主窗 Closing｜阶段=保存窗口状态");
            SaveWindowState();
        };

        // 点右上角 × 默认收进托盘（可在设置 / 内置工具页关掉）
        Closing += (_, args) =>
        {
            Core.AppLog.Info("exit", $"主窗 Closing｜exitRequested={_exitRequested}"
                + $"｜closeToTray={_settings.Current.CloseToTray}｜trayReady={_tray?.IsReady}"
                + $"｜trayErr={_tray?.LastError}");

            // 这一支是"真的要走"（托盘退出 / 用户关掉了「收进托盘」）。
            // ⚠️ 必须打上全局退出标记：工具浮窗与 Q 群反馈窗的 Closing 会把关闭拦成"收起来"，
            //    而 desktop.Shutdown() 撞上被取消的关闭就会中止整条退出流程 ——
            //    结果就是"窗口都关了、托盘也摘了、进程却一直不走"（实测确认）。
            if (_exitRequested || !_settings.Current.CloseToTray)
            {
                App.IsExiting = true;
                Core.AppLog.Info("exit", "主窗 Closing｜裁决=放行｜原因=已请求退出或未启用收起托盘");
                return;
            }

            if (_tray?.IsReady != true)
            {
                // 用户要的是「收进托盘」，但托盘根本没挂上 —— 直接退出等于把程序弄没了，
                // 用户只会觉得"点一下 × 程序就崩了"（实机反馈）。
                // 托盘挂不上最常见的原因是 UIPI：explorer.exe 以管理员身份运行（High），
                // 本进程是普通权限（Medium），NIM_ADD 直接被拒（err=5），与程序代码无关。
                //   · 第一次点 × ：最小化 + 说明一次（窗口还在，点桌面图标也能唤回）
                //   · 再点一次 × ：放行退出 —— 不能让人没有退出路径
                if (_trayUnavailableCloses++ == 0)
                {
                    args.Cancel = true;
                    Core.AppLog.Info("exit", "主窗 Closing｜裁决=取消关闭｜原因=托盘不可用（第 1 次）｜处置=最小化并提示");
                    try { WindowState = WindowState.Minimized; } catch { }
                    ShowTrayUnavailableOnce();
                    return;
                }

                App.IsExiting = true;
                Core.AppLog.Info("exit", "主窗 Closing｜裁决=放行｜原因=托盘不可用（第 2 次）");
                return;
            }

            args.Cancel = true;
            Core.AppLog.Info("exit", "主窗 Closing｜裁决=取消关闭｜处置=收进托盘");
            HideToTray();
            ShowTrayHideHintOnce();
        };

        Resized += (_, _) => OnWindowGeometryChanged();
        PositionChanged += (_, _) => OnWindowGeometryChanged();

        // 最小化 = 用户看不见窗口了 → 把内存还给系统（教学机 8G）。
        // ⚠️ 不要挪到切页时做 —— 那条路会把 GC 卡在用户正要滚动的瞬间（见 Services/MemoryTrimmer.cs）。
        //    可见时的回收由 MemoryTrimmer 自己的巡检线程负责（水位 + 停手）。
        // ⚠️ 移植说明：原版挂 <c>AppWindow.Changed</c>（<c>args.DidPresenterChange &amp;&amp; IsMinimized()</c>）；
        //    Avalonia 没有那个回调，等价做法是监听窗口的 <c>WindowState</c> 属性变化。
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState == WindowState.Minimized)
                Services.MemoryTrimmer.TrimLater(2500);
        };

        // 让内存回收知道"用户此刻看不看得见窗口"：
        //   藏进托盘 / 最小化 → 立刻收（不等水位、不等停手，这是最该收的时候）；
        //   看得见            → 走"水位 + 停手"那条路（见 Services/MemoryTrimmer.cs）。
        Services.MemoryTrimmer.IsIdle = () => !IsWindowVisible() || IsMinimized();

        // 可见时也得能收 —— 后台巡检线程就是那条路唯一的触发点（
        // 起因：用户一直可见地乱点也能把占用顶到半个 G，而原来只在最小化时收）。
        // ⚠️ 必须**注完 IsIdle 再起**，否则头几轮巡检会按"看得见"判、空转。
        Services.MemoryTrimmer.StartWatch();
    }

    /// <summary>窗口大小 / 位置 / 最大化状态变了：重算网页落点、圆角、标题栏几何。</summary>
    /// <remarks>
    /// ⚠️ 性能：拖拽改大小时系统每动一像素就改一次尺寸，<c>Resized</c> 与
    ///    <c>PositionChanged</c> 会**各**触发一次，这个方法原来每次都要发一遍网页脚本
    ///    （<c>ExecuteScriptAsync</c> 是跨进程往返，最贵的一项），于是拖起来一顿一顿的。
    ///    现在分两级：
    ///      · 「跟着窗口走」的极廉价项（圆角、最大化图标）立刻做；
    ///      · 重活（网页脚本 / 浮层落点）在**拖拽结束后**或**本帧末尾**合并成一次。
    /// </remarks>
    private void OnWindowGeometryChanged()
    {
        ApplyWindowRounding();               // 最大化 / 还原 → 圆角跟着切换（最大化必须直角）
        NativeShell.UpdateCaptionGlyphs();    // 自绘模式下「最大化 / 向下还原」两个图标跟着切

        // 拖拽进行中：重活全部攒着，等松手（WM_EXITSIZEMOVE）一次做完
        if (_frame?.InSizeMove == true)
        {
            _heavyGeometryPending = true;
            return;
        }

        QueueHeavyGeometryWork();
    }

    /// <summary>拖拽期间被推迟的重活还欠着没做。</summary>
    private bool _heavyGeometryPending;

    /// <summary>本帧的重活已经排过队（同一帧里 Resized + PositionChanged 会各来一次，合并掉）。</summary>
    private bool _heavyGeometryQueued;

    /// <summary>
    /// 把"重活"合并到本帧末尾做一次：
    /// <see cref="SendCaptionInsets"/>（推网页状态）、<see cref="RequestTitlebarRegions"/>（跑网页 JS）、
    /// <see cref="RepositionSheetHost"/>（挪网页宿主子窗口）。
    /// </summary>
    private void QueueHeavyGeometryWork()
    {
        if (_heavyGeometryQueued) return;
        _heavyGeometryQueued = true;

        Dispatcher.UIThread.Post(() =>
        {
            _heavyGeometryQueued = false;
            RunHeavyGeometryWork();
        }, DispatcherPriority.Background);
    }

    /// <summary>一次把攒下的重活做完（拖拽结束时也直接调它，不再等下帧）。</summary>
    private void RunHeavyGeometryWork()
    {
        _heavyGeometryPending = false;
        try
        {
            SendCaptionInsets();
            RequestTitlebarRegions();
            RepositionSheetHost();
            ToolHostGeometryChanged?.Invoke();
        }
        catch
        {
            // 网页还没起来 / 宿主子窗口没建好，都不该影响窗口拖动
        }
    }

    /// <summary>
    /// 混合标题栏：应用内那条 48px 就是标题栏；三个窗口按钮由系统画（新系统）或我们自己画（Win7）。
    ///
    /// ⚠️⚠️ 标题栏方案的选择与理由（对应任务「适配点 1」）：
    ///   【Win10/11 首选】用 Avalonia 的客户区扩展还原原版观感：
    ///       ExtendClientAreaToDecorationsHint = true
    ///       ExtendClientAreaChromeHints      = PreferSystemChrome（系统三大金刚按钮由系统画）
    ///       ExtendClientAreaTitleBarHeightHint = ShellConfig.TitleBarHeight（48）
    ///   【Win7】自己接管窗口非客户区（见 <see cref="Core.SelfDrawnFrame"/>）：
    ///       理由：客户区扩展在 Win7 上要拿到「系统绘制的三大金刚按钮」得靠 DWM 的
    ///       DwmExtendFrameIntoClientArea，而教室机常见 DWM 合成关闭；一旦拿不到，用户就会得到
    ///       一个**没有最小化/最大化/关闭按钮**的窗口 —— 那比多一条原生标题栏严重得多。
    ///       做法：**一个字节的窗口样式都不改**（WS_CAPTION / WS_THICKFRAME 全留着），
    ///       只在消息层 WM_NCCALCSIZE 声明「非客户区 0 像素」、WM_NCHITTEST 自己报边缘与标题栏命中。
    ///       于是原生边框消失、48px 的应用内标题栏真正顶到窗口上沿，而
    ///       **拖拽缩放、Aero 吸附、双击最大化、任务栏右键菜单仍然由系统执行**。
    ///   ⚠️ 无论哪条路，应用内 48px 的 <c>TitleBarArea</c> 结构都保持与原版一致；拖动统一走
    ///      <see cref="BeginWindowDrag"/>（ReleaseCapture + WM_NCLBUTTONDOWN/HTCAPTION，原版同款，
    ///      Win7 完整可用），双击走 <see cref="ToggleWindowMaximize"/>。
    /// </summary>
    private static readonly bool UseExtendedTitleBar = !OsInfo.IsWindows7;


    private double GetScale() => RenderScaling > 0 ? RenderScaling : 1.0;

    private IntPtr TryGetHwnd() => Backdrop.TryGetHwnd(this);

    /// <summary>
    /// 启动自检：把「这台机器上程序到底长什么样」一次性写进 <c>startup.log</c>。
    ///
    /// 为什么要有这个：装机环境千差万别（尤其 Win7），远端排障来回问十句不如一份日志。
    /// 一次记录就能回答"主窗口到底显示没有 / 托盘挂上没有 / 侧边栏在哪 / 显示器怎么摆的"，
    /// 这几项恰好是"点了没反应、界面不显示、托盘没图标"这类症状的分水岭。
    /// </summary>
    private void WriteStartupTrace(string stage)
    {
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"===== 启动自检（{stage}） {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} =====");
            sb.AppendLine("系统: " + Platform.OsInfo.Describe()
                          + $" | DWM合成={(Platform.OsInfo.IsDwmCompositionEnabled ? "开" : "关")}"
                          + $" | 窗口缩放={(RenderScaling * 100):0}%");

            var screens = Screens.All;
            sb.AppendLine($"显示器: {screens.Count} 台");
            foreach (var s in screens)
                sb.AppendLine($"   · 边界=({s.Bounds.X},{s.Bounds.Y})-({s.Bounds.Right},{s.Bounds.Bottom})"
                              + $" 工作区=({s.WorkingArea.X},{s.WorkingArea.Y})-({s.WorkingArea.Right},{s.WorkingArea.Bottom})"
                              + $" 缩放={s.Scaling * 100:0}% 主屏={s.IsPrimary}");

            var hwnd = TryGetHwnd();
            var onScreen = "?";
            var rect = "(拿不到矩形)";
            if (hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(hwnd, out var r))
            {
                rect = $"({r.Left},{r.Top})-({r.Right},{r.Bottom})";
                var box = new PixelRect(r.Left, r.Top, r.Width, r.Height);
                foreach (var s in screens)
                {
                    var inter = s.WorkingArea.Intersect(box);
                    if (inter.Width > 40 && inter.Height > 40) { onScreen = "是"; break; }
                    onScreen = "否（界面会看不见）";
                }
            }
            sb.AppendLine($"主窗口: 可见={IsVisible} 状态={WindowState} 矩形={rect} 在屏幕内={onScreen} hwnd={hwnd}");

            sb.AppendLine($"托盘图标: 主界面={_tray?.IsReady} 常用工具={_trayTools?.IsReady}"
                          + "（false = 没挂上，此时点 × 直接退出、不会把用户困在后台）");

            var sbr = Views.ToolSidebarWindow.CurrentRect;
            sb.AppendLine($"工具侧边栏: 矩形={(sbr is null ? "(没显示)" : $"({sbr.Value.X},{sbr.Value.Y})-({sbr.Value.Right},{sbr.Value.Bottom})")}"
                          + $" 设置=开:{_settings.Current.SidebarEnabled} 边:{_settings.Current.SidebarEdge} 模式:{_settings.Current.SidebarMode}");

            sb.AppendLine($"设置: 材质={_settings.Current.Backdrop} 主题={_settings.Current.Theme}"
                          + $" 关窗收托盘={_settings.Current.CloseToTray} 开机最小化启动={_startMinimized}");
            sb.AppendLine();

            var path = Path.Combine(Services.SettingsStore.Dir, "startup.log");
            Directory.CreateDirectory(Services.SettingsStore.Dir);
            File.AppendAllText(path, sb.ToString());
        }
        catch { }
    }

    /// <summary>是否是当前可见的窗口（托盘"显示/收起"切换用）。</summary>
    private bool IsWindowVisible()
    {
        try { return NativeMethods.IsWindowVisible(TryGetHwnd()); }
        catch { return IsVisible; }
    }

    /// <summary>
    /// 窗口此刻是不是最小化状态（托盘隐藏走的另一条路，见 <see cref="HideToTray"/>）。
    /// ⚠️ 移植说明：原版判 <c>AppWindow.Presenter is OverlappedPresenter { State: Minimized }</c>；
    ///    Avalonia 没有 presenter 那套，等价判据是 <see cref="Window.WindowState"/>。
    /// </summary>
    private bool IsMinimized() => WindowState == WindowState.Minimized;


    // ============================================================
    // 启动 / WebView2 初始化
    // ============================================================

    private Task BootAsync()
    {
        // 原生界面完全不依赖 WebView2 —— 所以缺了也照常进主界面。
        // 只有应用内网页浮层（WebSheet）需要它，那边会给「去安装 / 用浏览器打开」的兜底。
        _runtime.Probe();

        // 记一笔"这台电脑运行过的版本"（更新页的「历史版本」读的就是这份记录）
        Services.VersionHistory.Record();

        // 原生界面优先：启动时不加载任何网页。
        return Task.CompletedTask;
    }

    // ============================================================
    // 桥接动作
    // ============================================================

    public void HandleWindowCommand(string action)
    {
        switch (action)
        {
            case "minimize":
                WindowState = WindowState.Minimized;
                break;
            case "maximize":
                WindowState = WindowState.Maximized;
                break;
            case "restore":
                WindowState = WindowState.Normal;
                break;
            case "toggleMaximize":
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                break;
            case "close":
                Close();
                break;
        }
        _bridge.Send("shell.state", BuildStatePayload());
    }


    /// <summary>托盘菜单「检查更新」：查到新版就走更新流程，没有就明确说一声。</summary>
    private async Task CheckUpdateManualAsync()
    {
        try
        {
            var service = Services.Updating.UpdateService.CreateDefault();
            if (!service.Source.IsConfigured) return;

            var channel = Services.Updating.UpdateChannels.Parse(_settings.Current.UpdateChannel);
            var result = await service.CheckAsync(channel, ShellConfig.ShellVersion);

            if (result is { HasUpdate: true, Release: { } release })
            {
                // 记下"有新版本"：首页那颗「立即更新」靠它（自上游 1.2.0 移植）
                Services.Updating.UpdateNotice.Set(release);

                // 一样先问，绝不替用户做主（返回值是三态：Later / Now / Background）
                var choice = await Services.Updating.UpdateFlow.AskAsync(release, this);
                if (choice == Services.Updating.UpdateFlow.UpdateChoice.Now)
                    await Services.Updating.UpdateFlow.RunAsync(service, release, owner: this);
                else if (choice == Services.Updating.UpdateFlow.UpdateChoice.Background)
                    Services.Updating.UpdateFlow.StartBackgroundDownload(service, release);
                return;
            }

            // 已经是最新：清掉首页那颗「发现新版本」入口
            Services.Updating.UpdateNotice.Clear();

            await new AvaloniaDialog
            {
                Title = "当前已是最新版本",
                Content = $"当前：dv{ShellConfig.ShellVersion}\n通道：{Services.Updating.UpdateChannels.ToDisplay(channel)}",
                CloseButtonText = "确定",
            }.ShowAsync(this);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("update", "检查更新", ex);
        }
    }

    /// <summary>把自启项写进注册表 Run；开着「开机最小化」时附带 --minimized 参数。</summary>
    private void ApplyAutoStart()
    {
        try
        {
            const string runKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
            const string valueName = "ClassSoftwareHubDesktop";
            using var key = Registry.CurrentUser.OpenSubKey(runKey, writable: true);
            if (key is null) return;

            if (_settings.Current.AutoStart)
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) return;

                // ⛔ 跑的是构建产物（路径含 \bin\）时，别把自启指到 bin 下 ——
                //    那个目录随时会被清理/重建（重新编译就没了），指过去就是
                //    「开机时什么都没启动」、界面上开关却还开着。装了正式版就让自启走正式版。
                if (exe.Contains(@"\bin\", StringComparison.OrdinalIgnoreCase))
                {
                    var installed = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Programs", "ClassSoftwareHub", "ClassSoftwareHub.exe");
                    if (System.IO.File.Exists(installed)) exe = installed;
                }

                var cmd = _settings.Current.MinimizeOnStart ? $"\"{exe}\" --minimized" : $"\"{exe}\"";

                // 值没变就别写：避免每次启动都碰注册表（时间戳变了，排查问题时会误导）
                var current = key.GetValue(valueName) as string;
                if (!string.Equals(current, cmd, StringComparison.OrdinalIgnoreCase))
                {
                    key.SetValue(valueName, cmd);
                    AppLog.Info("startup",
                        $"开机自启项校正｜原值={(string.IsNullOrEmpty(current) ? "(无)" : current)}｜新值={cmd}");
                }
            }
            else if (key.GetValue(valueName) is not null)
            {
                key.DeleteValue(valueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("startupitem", "设置开机自启", ex);
        }
    }


    /// <summary>
    /// 真的要退出应用（不是"收进托盘"）。
    ///
    /// ⚠️ public：<c>Services/Updating/UpdateFlow.ExitAppNow()</c> 走静默安装**必须**从
    ///    更新流程里调到它 —— 直接 <c>desktop.Shutdown()</c> 会被本窗的关闭逻辑当成"用户点了 ×"、
    ///    只把窗口藏起来，进程不退 → 安装程序查到 Mutex 占用 → 静默模式自动取消（这就是
    ///    「1.2 无法更新到 1.3」的根因）。
    /// </summary>
    public void ExitApp()
    {
        try { Services.VirtualKeyboard.VirtualKeyboardService.Stop(); } catch { }
        Core.AppLog.Info("exit", "退出流程开始｜触发=ExitApp()");
        _exitRequested = true;
        // 让工具浮窗 / Q 群反馈窗的 Closing 放行（它们默认是"关掉 = 收起来"）。
        // ⚠️ 实测：程序化的 Window.Close() 与 desktop.Shutdown() **都不保证**触发
        //    Avalonia 的 Closing（取决于关闭路径），所以真正保证退干净的是 FinishExit() 里的显式关窗；
        //    这个标记是防御性的 —— 万一某条路径让程序化关闭也走 Closing，它保证那两个窗不会被自己的 args.Cancel 拦下。
        App.IsExiting = true;
        try { _settings.Save(); } catch { }
        try { _sheetHost?.Dispose(); } catch { }
        _sheetHost = null;
        try { _tray?.Dispose(); } catch { }
        _tray = null;
        try { _trayTools?.Dispose(); } catch { }
        _trayTools = null;

        // 同上：全局快捷键必须显式注销，否则退出后那几个组合键仍被算作占用
        try { _hotkeys?.Dispose(); } catch { }
        _hotkeys = null;

        FinishExit();
    }

    /// <summary>
    /// 退出流程的后半段：摘钩子 → 关掉所有自家窗口 → <c>desktop.Shutdown()</c> → 1.5 秒硬退兜底。
    /// 两个入口共用：<see cref="ExitApp"/>（托盘「退出」/ 更新安装器要接管），
    /// 以及 <see cref="OnWindowClosed"/>（用户点了 × 且没开「关闭时收进托盘」）。
    /// </summary>
    private void FinishExit()
    {
        // 防重入：ExitApp 与 OnWindowClosed 两条路都可能走到这儿。
        if (_finishing) return;
        _finishing = true;

        // ① 先摘钩子 / 还原注册表（虚拟键盘）。必须在任何硬退兜底之前 —— 硬退会跳过清理，
        //    把"系统键盘不自动弹"这种脏状态留在用户机器上。

        // ② 显式关掉我们自己建的每一个窗口，再请应用退出。
        //    ⛔ 不能只依赖 desktop.Shutdown()，实测它会漏窗口：
        //       没关掉的窗口把消息循环撑住，结果就是「主界面没了、托盘图标也没了，
        //       进程却一直挂在任务管理器里」—— 正是用户反馈的"点了退出，任务管理器里还有残留"。
        Core.AppLog.Info("exit", "退出流程｜步骤=显式关闭全部自建窗口");
        try { Views.ToolPaletteWindow.CloseForExit(); } catch { }
        try { Views.QqFeedbackGuideWindow.CloseForExit(); } catch { }
        try { Views.ToolSidebarWindow.CloseForExit(); } catch { }
        try { Views.MessageWindow.CloseForExit(); } catch { }   // 桌面留言悬浮窗（可拖动、置顶，同样会撑住消息循环）
        try { Views.LogDetailWindow.CloseForExit(); } catch { }
        try { Views.SubjectToolsWindow.CloseForExit(); } catch { }   // 学科工具独立窗口（1.3） // 日志详细视图（独立窗口，开发者排障用）
        try { Views.FileSearchWindow.CloseForExit(); } catch { }     // 文件快搜浮窗（1.4）
        try { PptResumeService.Current.Shutdown(); } catch { }          // 课件续页（卡片 + 面板 + 引擎）
        try { Views.QuickLookupWindow.CloseForExit(); } catch { }    // 查阅单词浮窗（1.8）
        try { Views.HashCheckWindow.CloseForExit(); } catch { }      // 哈希校验浮窗（1.8）
        try { Views.ImageColorWindow.CloseForExit(); } catch { }     // 图片取色浮窗（1.10）
        try { Views.PptMenuWindow.CloseForExit(); } catch { }        // PPT 触控长按菜单（1.10）
        try { Views.TypedownWindow.CloseForExit(); } catch { }       // Typedown 网页编辑器（自上游 insider1.4 移植）
        try { Views.MarkdownStudioWindow.CloseForExit(); } catch { } // Markdown 工作台（自上游 insider1.4 移植）

        // 兜底扫一遍：其它自建窗口（贴纸 / 音量 / 截图 / 虚拟键盘…）一并收掉，
        // 谁家窗口忘了自己关，这里统一兜住。App.IsExiting 已经置位，拦关闭的窗口会放行。
        try
        {
            if (Application.Current?.ApplicationLifetime
                is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            {
                foreach (var w in desktop.Windows.ToList())
                {
                    try { w.Close(); } catch { }
                }
            }
        }
        catch { }

        Core.AppLog.Info("exit", "退出流程｜步骤=全部窗口已请求关闭");

        try
        {
            if (Application.Current?.ApplicationLifetime
                is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime d2)
                d2.Shutdown();
            else
                Environment.Exit(0);
        }
        catch { Environment.Exit(0); }
        Core.AppLog.Info("exit", "退出流程｜步骤=Shutdown() 已返回｜判据=此后进程仍存在即消息循环未退出");

        // ③ 最后一道保险：desktop.Shutdown() 偶尔仍会让消息循环卡住不退。
        //    1.5 秒还没走就硬退 —— 走到这里该做的清理都已做完（设置已存、托盘已摘、键盘钩子已还原），硬退是安全的。
        new System.Threading.Thread(() =>
        {
            System.Threading.Thread.Sleep(1500);
            Core.AppLog.Info("exit", "退出流程｜步骤=强制退出兜底｜等待=1.5 秒｜说明=消息循环未退出");
            Environment.Exit(0);
        })
        { IsBackground = true, Name = "csh-exit-watchdog" }.Start();
    }

    private async Task ExecuteScriptAsync(string script)
    {
        try
        {
            if (_sheetHost is { IsReady: true } host)
                await host.ExecuteScriptAsync(script);
        }
        catch { }
    }

    // ============================================================
    // 给网页的信息
    // ============================================================

    public object BuildInfoPayload() => new
    {
        appName = ShellConfig.AppName,
        appVersion = ShellConfig.ShellVersion,
        // ⚠️ 站点外壳脚本按 "winui3" 分支（它不懂 Avalonia）；移植版刻意保留这个值，避免网页侧行为变化。
        shell = "winui3",
        shellVersion = ShellConfig.ShellVersion,
        siteVersionTarget = ShellConfig.SiteVersionTarget,
        os = OsInfo.Describe(),
        osBuild = OsInfo.Version.Build,
        isWin11 = OsInfo.IsWindows11,
        webView2 = _runtime.Version ?? string.Empty,
        theme = _settings.Current.Theme,
        actualTheme = RootGrid.ActualThemeVariant.ToString(),
        backdrop = _settings.Current.Backdrop,
        alwaysOnTop = false,   // 主窗口固定不置顶（2026-12-05），字段保留是因为站点外壳脚本还在读
        autoStart = _settings.Current.AutoStart,
        telemetryEnabled = _settings.Current.TelemetryEnabled,
        webTransparent = _settings.Current.WebTransparent,
        zoom = _settings.Current.WebZoom,
        titleBarHeight = ShellConfig.TitleBarHeight,
        themeFromWeb = _themeFromWeb,
        siteUrl = ShellConfig.SiteUrl
    };

    public object BuildStatePayload() => new
    {
        theme = _settings.Current.Theme,
        actualTheme = RootGrid.ActualThemeVariant.ToString(),
        backdrop = _settings.Current.Backdrop,
        alwaysOnTop = false,   // 主窗口固定不置顶（2026-12-05），字段保留是因为站点外壳脚本还在读
        autoStart = _settings.Current.AutoStart,
        telemetryEnabled = _settings.Current.TelemetryEnabled,
        webTransparent = _settings.Current.WebTransparent,
        zoom = _settings.Current.WebZoom,
        isMaximized = WindowState == WindowState.Maximized,
        navigated = _sheetHost is { IsReady: true },
    };

    /// <summary>
    /// 启动最大化：Opened 后补一次，下一个 UI 轮次再确认一次
    /// （Show 之后框架会用 Width/Height 覆盖一次状态，只补一次有时会被吃掉）。
    /// </summary>
    private void EnsureStartMaximized()
    {
        if (!_startMaximized) return;
        try
        {
            if (WindowState != WindowState.Maximized) WindowState = WindowState.Maximized;

            // Avalonia 的 WindowState 会在 Show 之后被 Width/Height 覆盖一次（这就是"看着不全屏"的原因）。
            // 这里再用 Win32 的 SW_MAXIMIZE 兜一次：HWND 级别最大化，谁也覆盖不掉。
            var hwnd = Platform.Backdrop.TryGetHwnd(this);
            if (hwnd != IntPtr.Zero)
            {
                Platform.NativeMethods.ShowWindow(hwnd, 3 /*SW_MAXIMIZE*/);
                Core.AppLog.Info("window", "启动最大化｜SW_MAXIMIZE 已下发｜状态=" + WindowState);
            }

            // 下一轮再确认一次（框架补尺寸是异步的），确认完只记日志，不再反复 Maximize
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    var h = Platform.Backdrop.TryGetHwnd(this);
                    if (h != IntPtr.Zero && !Platform.NativeMethods.IsZoomed(h))
                        Platform.NativeMethods.ShowWindow(h, 3);
                    Core.AppLog.Info("window", "启动最大化｜补正完成｜状态=" + WindowState + "｜zoomed=" + (h != IntPtr.Zero && Platform.NativeMethods.IsZoomed(h)));
                }
                catch { }
            }, Avalonia.Threading.DispatcherPriority.Loaded);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("window", "启动最大化补正", ex, Core.LogLevel.Debug);
        }
    }

}
