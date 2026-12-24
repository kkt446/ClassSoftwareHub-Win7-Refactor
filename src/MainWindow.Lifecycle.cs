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
using Win32TrayIcon = ClassSoftwareHub.Desktop.Services.TrayIcon;

namespace ClassSoftwareHub.Desktop;

/// <summary>
/// MainWindow 的**启动生命周期**：构造函数、启动计时探针、延迟内容加载、Shell 启动、首次激活与启动可见性看门狗、窗口越界修正。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>只在 perf 探针模式下打一条启动计时（默认零开销、零日志）。</summary>
    private static void ProbeStep(string stage, long ms)
    {
        if (PerfProbe) Platform.PortLog.Step($"启动计时: {stage} = {ms} ms");
    }

    public MainWindow()
    {
        var swCtor = System.Diagnostics.Stopwatch.StartNew();
        Platform.PortLog.Step("MainWindow: 构造函数开始");
        InitializeComponent();
        ProbeStep("InitializeComponent", swCtor.ElapsedMilliseconds);

        Title = ShellConfig.WindowTitle;

        _bridge = new BridgeService(this, _settings);
        ProbeStep("new BridgeService", swCtor.ElapsedMilliseconds);

        swCtor.Restart();
        ConfigureWindow();
        ConfigureTitleBar();
        ProbeStep("ConfigureWindow+TitleBar", swCtor.ElapsedMilliseconds);
        swCtor.Restart();
        ApplyTheme(_settings.Current.Theme);
        ApplyBackdrop(_settings.Current.Backdrop);
        ProbeStep("ApplyTheme+Backdrop", swCtor.ElapsedMilliseconds);
        Platform.PortLog.Step("MainWindow: 窗口/标题栏/主题/材质 配置完成");

        Closed += OnWindowClosed;

        // ⛔ 主窗口壳层里的 ScrollViewer 同样要摘手势识别器（崩溃根因见 ScrollGestureFix）
        swCtor.Restart();
        Platform.ScrollGestureFix.Install(this);
        ProbeStep("ScrollGestureFix.Install", swCtor.ElapsedMilliseconds);

        // 托盘图标：关窗口收托盘、开机最小化收托盘、托盘菜单（工具浮窗 / 退出）都靠它
        InitTray();
        // ⚠️ 侧边栏就是在这一步（InitTray → ToolSidebarWindow.ApplySetting）挂上去的 ——
        //    所以「侧边栏有、主界面没有」说明死在这行之后。日志停在哪一条，就是死在哪一步。
        Platform.PortLog.Step("MainWindow: 托盘 + 侧边栏就绪（侧边栏此时已可见）");

        // 全局快捷键（自上游 dv1.2.3-insider1.2 移植）：主窗口句柄在这时候已经建好了，
        // 挂上去之后由设置里的开关决定要注册哪几组。
        InitHotkeys();

        // 下载跑完（成功 / 失败）→ 弹系统通知。谁在盯着弹窗的那条不弹，交给弹窗自己收尾。
        swCtor.Restart();
        DownloadManager.Current.Finished += OnDownloadFinished;
        ProbeStep("DownloadManager.Current", swCtor.ElapsedMilliseconds);

        // ===== 原生界面 =====
        // 软件内容来自内容包（开发时读站点工程 dist/content，正式版走远端 manifest）
        //
        // ⚠️ 2026-12-06 启动提速：Content.Load() 从构造函数里挪到**首屏之后**（见下方 DeferContentLoad）。
        //    实测它要 ~100ms（读 147 个 apps 的 json + 分类/平台/镜像/文案），
        //    而首屏（WelcomePage）只在 Loaded 里读 App.Content.Apps，不阻塞窗口露脸。
        //    Load 结束会触发 Content.Changed，WelcomePage 已订阅，数字会自己刷新上屏。
        Platform.PortLog.Step("MainWindow: 内容包改为首屏后加载");

        // ⛔ 初次配置期间不建 Shell 首页：主窗口这会儿是隐形的，首页那一帧照样要占掉
        //    一整个渲染周期 —— 实测会把刚弹出来的向导窗口压成 1 秒多的空白窗。
        //    等向导收尾（App.EndOobeAndShowMainWindow）再补 StartShell()。
        if (App.ShellDeferredForOobe)
        {
            _shellPending = true;
            Platform.PortLog.Step("MainWindow: 初次配置未完成 → Shell 初始化推迟");
        }
        else
        {
            swCtor.Restart();
            NativeShell.Init();
            ProbeStep("NativeShell.Init", swCtor.ElapsedMilliseconds);
            Platform.PortLog.Step("MainWindow: 原生外壳 ShellPage.Init 完成");
        }
        swCtor.Restart();
        NativeShell.SetIcon(LoadAppIconImage());
        ProbeStep("LoadAppIconImage", swCtor.ElapsedMilliseconds);
        Platform.PortLog.Step("MainWindow: 标题栏图标已设置");

        // 后台同步内容包（远端发布过 content/manifest.json 才会真的下载；没有就继续用本机数据）
        _ = SyncContentAsync();
        // 开机自启 + 「开机最小化」：注册表里会带 --minimized，启动时收进任务栏
        _startMinimized = Environment.GetCommandLineArgs()
            .Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        // 直接开工具浮窗（可以拿它建个桌面快捷方式：ClassSoftwareHub.exe --palette）
        _startPalette = Environment.GetCommandLineArgs()
            .Any(a => a.Equals("--palette", StringComparison.OrdinalIgnoreCase));
        // 「下载完成后自动安装」装完重启回来的这一趟：同样只进托盘，不抢前台
        // （App 在启动早期吃掉 relaunch-to-tray.flag，只认一次，见 App.RelaunchToTray）。
        if (App.RelaunchToTray)
        {
            _startMinimized = true;
            Core.AppLog.Info("update", "本次由自动更新重启，主窗口只进托盘（不抢前台）");
        }
        Activated += OnFirstActivated;

        // 系统主题（跟随系统）/ 设置切换后，ActualThemeVariant 可能晚一拍才传播到位 ——
        // 深色标题栏和材质着色都要按最终结果再对一次（Win10 上尤其明显）。
        RootGrid.ActualThemeVariantChanged += (_, _) => ApplyDarkTitleBar();

        StartWindowVisibilityWatchdog();

        // 首屏之后再把内容包读进来（启动提速，见上方注释）。
        // 用 Loaded 优先级排队：等窗口这一帧画完再干活，不占首屏时间。
        DeferContentLoad();

        _ = BootAsync();
        Platform.PortLog.Step("MainWindow: 构造函数全部完成（窗口对象可用）");
    }

    /// <summary>
    /// 把 <see cref="App.Content"/> 的加载推迟到首屏之后（2026-12-06 启动提速）。
    ///
    /// <para>
    /// 原来这一步在构造函数里同步跑，实测 ~100ms（147 个 apps 的 json + 分类 / 平台 / 镜像 / 文案）。
    /// 首屏 WelcomePage 只在 <c>Loaded</c> 里读 <c>App.Content.Apps</c>，并不需要它在构造期就绪。
    /// </para>
    /// <para>
    /// ⚠️ 必须在 UI 线程上跑：<c>Content.Changed</c> 的订阅方（WelcomePage 等）会直接改控件。
    /// 所以不丢给 <c>Task.Run</c>，而是用 <see cref="DispatcherPriority.Loaded"/> 排到首帧之后 ——
    /// 窗口先露脸，紧接着这一帧空闲再读文件。
    /// </para>
    /// </summary>
    private void DeferContentLoad()
    {
        Dispatcher.UIThread.Post(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                App.Content.Load();
                ProbeStep("App.Content.Load（首屏后）", sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                Core.AppLog.Catch("content", "首屏后加载内容包", ex, Core.LogLevel.Debug);
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 补做构造时被推迟的那一步 Shell 初始化（只有初次配置那条路会推迟）。
    /// 由 <see cref="App.EndOobeAndShowMainWindow"/> 在 <c>Show()</c> 之前调 —— 窗口露脸时首页已经就位。
    /// </summary>
    public void StartShell()
    {
        if (!_shellPending) return;
        _shellPending = false;
        NativeShell.Init();
    }

    /// <summary>
    /// 补装启动可见性看门狗 —— 等初次配置的那一轮在构造时**故意没装**（主窗口本就该没显示），
    /// 向导收尾、主窗口露脸之后再把同一道兜底补上。
    /// </summary>
    public void ArmStartupVisibleWatchdog() => StartWindowVisibilityWatchdog();

    private void OnFirstActivated(object? sender, EventArgs args)
    {
        if (_firstActivated) return;
        _firstActivated = true;
        Activated -= OnFirstActivated;

        // ⚠️ 这一条是排障的**分水岭**：
        //    port.log 里如果停在「构造函数全部完成」而没有下面这条，说明窗口对象建好了、
        //    却从来没被显示过 —— 那问题就在 Avalonia 的显示环节，而不是我们的构造代码。
        Platform.PortLog.Step("MainWindow: 首次 Activated —— 窗口真的露脸了");
        App.NoteMainShown();

#if CSH_CONSOLE
        // 这一句是「主窗口到底露过脸没有」的唯一权威依据（退出那一刻窗口已被关掉，IsVisible 不作数）。
        Platform.DiagConsole.MarkMainWindowShown();
#endif

        // 窗口真正显示之后再兜一次圆角：框架在首帧还会碰一次标题栏，
        // 早于显示设的值有可能被它按回去（图标那边也发生过同样的重置）。
        ApplyWindowRounding();

        // 首帧会按系统主题重刷一次非客户区，深色标题栏也得在这之后补一次。
        ApplyDarkTitleBar();

        // 显示之后确认一下窗口真的落在屏幕里 —— 存档尺寸/位置换了机器之后可能跑到屏幕外
        EnsureWindowOnScreen();

        if (_startPalette)
        {
            // --palette：主窗口不露脸，托盘 + 工具浮窗直接摆出来
            HideToTray();
            Views.ToolPaletteWindow.ShowTool();
        }
        else if (_startMinimized)
        {
            // 「开机最小化启动」= 直接收进托盘（不占任务栏），想用的时候从托盘图标点出来
            HideToTray();
        }

        // 启动时查一次更新：**不强制**，有新版就问用户（主窗口没露脸时发系统通知）
        _ = CheckUpdateOnStartupAsync();

        // 条款正文拉一次（2026-11-01，同步自上游 1.10）：站点改完条款提交即生效，不必等下一次发版。
        // 后台跑、不挡任何界面；所有线路全失败就继续用内置那份，条款窗顶部会说明一句。
        // ⚠️ 放在首帧之后：它自己的读写都是文件与网络，但拉完要换内存里那份，
        //    在窗口还没成型时换，用户第一眼看到的是哪一版就说不清了。
        _ = Services.LegalTextSource.RefreshAsync();

        // 本次启动带着链接（csh://…，需求 1:18）：等到这里才处理 —— 首帧之前 Shell 的 Frame
        // 还没就绪，跳转会落到首页。放在更新检查之后：更新提示是"顺带问一句"，跳转是用户刚点的。
        var startupLink = App.TakeStartupLink();
        if (startupLink is { Length: > 0 }) _ = HandleAppUriAsync(startupLink);

        // 启动自检：首帧之后先记一条，5 秒后再记一条（托盘/侧边栏是异步挂上的，第二条才准）
        WriteStartupTrace("首帧显示后");
        DispatcherTimer.RunOnce(() => WriteStartupTrace("启动 5 秒后"), TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// 把窗口拉回屏幕可见区域。
    ///
    /// 为什么需要：存档尺寸 / 系统给的初始位置碰上"换了台机器、改了分辨率、多屏拔掉一个"之后，
    /// 窗口可能整个落在屏幕外面 —— 用户看到的现象就是"程序在跑，主界面不显示，只有边上的
    /// 侧边栏还露着"。这里按 Win32 实际矩形判断重叠，重叠太少就居中拉到主屏工作区。
    /// </summary>
    private void EnsureWindowOnScreen()
    {
        try
        {
            var hwnd = TryGetHwnd();
            if (hwnd == IntPtr.Zero) return;
            if (!NativeMethods.GetWindowRect(hwnd, out var r)) return;

            var screens = Screens.All;
            if (screens.Count == 0) return;

            var rect = new PixelRect(r.Left, r.Top, r.Width, r.Height);
            var needW = Math.Min(220, Math.Max(80, r.Width / 3));      // 至少露出这么宽
            var needH = Math.Min(120, Math.Max(60, r.Height / 3));     // 至少露出这么高（标题栏得够得着）

            var onScreen = false;
            // 顺便记下"窗口主要落在哪块屏上" —— 后面把位置夹回工作区时要按这块屏算，
            // 不能一律按主屏，否则副屏摆在左边/上边时会把窗口硬拽到主屏去。
            var wa = (Screens.Primary ?? screens[0]).WorkingArea;
            long bestArea = 0;
            foreach (var s in screens)
            {
                var inter = s.WorkingArea.Intersect(rect);
                if (inter.Width >= needW && inter.Height >= needH) onScreen = true;

                var area = (long)Math.Max(0, inter.Width) * Math.Max(0, inter.Height);
                if (area > 0 && area >= bestArea) { bestArea = area; wa = s.WorkingArea; }
            }

            if (!onScreen)
            {
                var w = Math.Min(r.Width, wa.Width);
                var h = Math.Min(r.Height, wa.Height);
                var x = wa.X + (wa.Width - w) / 2;
                var y = wa.Y + (wa.Height - h) / 2;

                NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h,
                    NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);

                Core.AppLog.Info("startup", $"主窗口越界修正｜原位置={r.Left},{r.Top},{r.Right},{r.Bottom}｜结果=居中｜新位置={x},{y} {w}×{h}");
                return;
            }

            // ⚠️ 窗口"露得够多"≠"整扇都够得着"。
            //    Windows 给「没自己指定位置」的窗口用的是**级联默认位置** —— 每开一次就往下、往右挪一点；
            //    窗口高度又和屏幕差不多时，右下角（往往正是"开始抽号"这类主操作按钮）会压到任务栏底下，
            //    用户看到的现象和"按钮点了没反应"一模一样。
            //    实测：窗口 (98,98)-(2064,1233)，按钮矩形 y=1198~1286，而任务栏从 y=1184 起 —— 点击全被任务栏吃掉。
            //    这里**只挪位置、不动尺寸**：右/下越界就整体左移/上移回工作区；
            //    窗口本身比工作区还大时不硬缩（尺寸有专门的夹取逻辑），顶到左上角为止。
            var nx = Math.Max(Math.Min(r.Left, wa.Right - r.Width), wa.X);
            var ny = Math.Max(Math.Min(r.Top, wa.Bottom - r.Height), wa.Y);
            if (nx == r.Left && ny == r.Top) return;

            NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, nx, ny, 0, 0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);

            Core.AppLog.Info("startup", $"主窗口越界修正｜原位置={r.Left},{r.Top},{r.Right},{r.Bottom}｜结果=回拉到工作区｜新位置={nx},{ny}");
        }
        catch (Exception __ex) { AppLog.Catch("app", "MainWindow.Lifecycle", __ex, LogLevel.Debug); }
    }
}
