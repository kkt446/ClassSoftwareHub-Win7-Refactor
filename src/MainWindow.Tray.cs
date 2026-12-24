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
/// MainWindow 的**托盘与窗口显隐**：托盘图标、最小化到托盘、托盘菜单、从托盘恢复。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class MainWindow
{
    private void InitTray()
    {
        try
        {
            var swTray = System.Diagnostics.Stopwatch.StartNew();
            // 托盘图标一：主界面（左键 = 主窗口显示/收起）
            _tray = new Win32TrayIcon(IconPath());
            _tray.LeftClick += ToggleMainWindow;
            _tray.CommandInvoked += OnTrayCommand;
            _tray.BalloonClicked += OnBalloonClicked;
            _tray.MenuItems.Add(new TrayMenuItem { Text = "打开主界面", Command = "show", IsDefault = true, Glyph = "\uE80F" });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "常用工具", Command = "palette", Glyph = "\uE71D" });

            // 自上游 dv1.2.3-insider1.3 移植：把侧边栏里最常用的几件直接搬到托盘 ——
            // 讲台上不必先开主界面再点。
            _tray.MenuItems.Add(new TrayMenuItem { Text = "Markdown 写作", Command = "tool-markdown", Glyph = "\uE70F" });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "文件快搜", Command = "file-search", Glyph = "\uE721" });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "截屏贴图", Command = "screenshot", Glyph = "\uE722" });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "自由视角", Command = "free-view", Glyph = "\uE890" });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "放大镜", Command = "mag", Glyph = "\uE8A3" });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "二维码分享", Command = "tool-qrcode", Glyph = "\uE72D" });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "打开悬浮窗", Command = "sidebar", Glyph = "\uE8A0" });
            _tray.MenuItems.Add(new TrayMenuItem { Separator = true });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "检查更新", Command = "update", Glyph = "\uE72C" });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "重启应用", Command = "restart", Glyph = "\uE777" });
            _tray.MenuItems.Add(new TrayMenuItem { Separator = true });
            _tray.MenuItems.Add(new TrayMenuItem { Text = "退出", Command = "exit", Glyph = "\uE7E8" });

            if (!_tray.Setup(ShellConfig.WindowTitle))
                Core.AppLog.Warn("tray", "托盘挂载｜结果=失败｜影响=关闭主窗将直接退出（不再收进托盘）");

            // 托盘图标二：常用工具（左键 = 直接开工具窗口，不用先进主界面）—— 学校电脑是触屏，少点几下
            _trayTools = new Win32TrayIcon(ToolIconPath());
            _trayTools.LeftClick += () => Views.ToolPaletteWindow.TogglePalette();
            _trayTools.CommandInvoked += OnTrayCommand;
            _trayTools.MenuItems.Add(new TrayMenuItem { Text = "打开常用工具", Command = "palette", IsDefault = true, Glyph = "\uE71D" });
            _trayTools.MenuItems.Add(new TrayMenuItem { Text = "打开主界面", Command = "show", Glyph = "\uE80F" });
            _trayTools.MenuItems.Add(new TrayMenuItem { Text = "打开悬浮窗", Command = "sidebar", Glyph = "\uE8A0" });
            _trayTools.MenuItems.Add(new TrayMenuItem { Separator = true });
            _trayTools.MenuItems.Add(new TrayMenuItem { Text = "退出", Command = "exit", Glyph = "\uE7E8" });

            if (!_trayTools.Setup("常用工具"))
                Core.AppLog.Warn("tray", "托盘挂载｜结果=失败｜项=常用工具图标｜影响=只能从主界面打开常用工具");

            // 屏幕右边那条工具侧边栏（全屏放 PPT 时也够得着工具）
            // ⛔ 初次配置期间先不摆：向导是那时唯一的窗口，侧边栏压上来会抢镜；
            //    向导收尾时 WelcomeWindow.ApplySettings 会按用户刚选的值把它摆出来。
            ProbeStep("两个托盘图标 Setup 完成", swTray.ElapsedMilliseconds);

            //
            // ⛔⛔ 2026-12-10：**这里试过把侧边栏推迟到首帧之后再建，已回退。**
            //    动机是对的：它确实占掉构造函数 1.5~1.7 秒（建的是第二个完整顶层窗口）。
            //    但实测三次，推迟后「主窗口首帧」只提前了约 1 秒，而**侧边栏自己晚出现 5.5 秒**——
            //    因为首帧之后 UI 线程立刻被更新检查 / 条款拉取 / 内容同步 / 希沃探测占满，
            //    250ms 的定时器回调排不进去（试过 Background 优先级，更糟，6.3 秒）。
            //    净效果是"主界面早一秒，侧边栏晚五秒"，整体体验更差，所以退回原位：
            //    侧边栏跟主窗口一起在首帧前就绪，用户打开就是完整的。
            //    ⚠️ 真要再优化这一段，必须先解决"首帧后 UI 线程被启动任务占满"这个前提，
            //       而不是单独把侧边栏往后挪。
            if (!App.ShellDeferredForOobe)
            {
                var swSidebar = System.Diagnostics.Stopwatch.StartNew();
                Views.ToolSidebarWindow.ApplySetting();
                ProbeStep("侧边栏 ApplySetting", swSidebar.ElapsedMilliseconds);
            }

            // 记着"上一次在用的窗口"（点了侧边栏之后前台就变成我们自己了，"关前台应用"得知道原本是谁）
            Services.TeachingActions.StartFocusWatcher();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("tray", "初始化托盘", ex);
        }
    }

    /// <summary>通知被点开：按"这条通知是关于什么的"分流（更新 / 下载完成 / 下载失败）。</summary>
    private void OnBalloonClicked()
    {
        var action = _balloonAction;
        _balloonAction = null;

        if (action is not null)
        {
            try { action(); } catch (Exception __ex) { AppLog.Catch("ui", "主窗口托盘", __ex, LogLevel.Debug); }
            return;
        }

        // 没登记动作的（老路子）：把界面调出来 + 同时查一次更新
        ShowFromTray();
        _ = CheckUpdateManualAsync();
    }

    private void OnTrayCommand(string command)
    {
        switch (command)
        {
            case "show":
                ShowFromTray();
                break;
            case "palette":
                Views.ToolPaletteWindow.ShowTool();
                break;
            case "file-search":
                Views.FileSearchWindow.ShowWindow();
                break;

            // 自上游 dv1.2.3-insider1.3 移植：讲台上最常用的几件直接放托盘，不必先开主界面
            case "tool-markdown":
                Views.MarkdownWindow.Show();
                break;
            case "tool-qrcode":
                Views.QrShareWindow.Show();
                break;
            case "free-view":
                Views.FreeViewWindow.Show();
                break;
            case "screenshot":
                Views.SnipOverlayWindow.Begin(240);
                break;
            case "mag":
                // 动作型模块统一走 TeachingActions；失败时把原因摆到托盘气泡里
                {
                    var why = Services.TeachingActions.Run("mag");
                    if (why is { Length: > 0 }) _tray?.ShowBalloon("放大镜", why);
                }
                break;

            case "sidebar":
                Views.ToolSidebarWindow.ShowSidebar();
                break;
            case "update":
                ShowFromTray();
                _ = CheckUpdateManualAsync();
                break;
            case "restart":
                RestartApp();
                break;
            case "exit":
                ExitApp();
                break;
        }
    }

    /// <summary>左键点托盘图标：主窗口显示/收起来回切。</summary>
    public void ToggleMainWindow()
    {
        try
        {
            if (IsWindowVisible()) HideToTray();
            else ShowFromTray();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("tray", "托盘菜单切换窗口", ex);
        }
    }

    /// <summary>
    /// 窗口可见性看门狗：主窗口"本该看得见、系统侧却是隐藏状态"时，把它拉回来。
    ///
    /// 为什么需要（实机日志证实）：
    ///   出问题的那个实例，枚举它的顶层窗口是这样的 ——
    ///       · 可见 40x220   标题=「工具侧边栏」
    ///       · 隐藏 2480x1135 标题=「ClassSoftwareHub」   ← 主窗口是"隐藏"的
    ///   也就是说，用户看到的「主界面不显示、只有侧边栏可用」，
    ///   本质就是**主窗口停在隐藏状态**，而侧边栏是另一个顶层窗口、照样露着。
    ///
    /// ⚠️ 判据必须问 Win32（<see cref="Platform.WindowProbe.IsShown"/>），
    ///    不能看 Avalonia 的 <c>IsVisible</c> —— 外部 ShowWindow(SW_HIDE) 时它是不会更新的。
    ///
    /// 纪律：用户/启动参数**故意**收起来的窗口（<see cref="_hiddenToTray"/>、--minimized、--palette）
    /// 绝对不去碰。本看门狗只负责"没道理地不见了"这一种情况。
    /// </summary>
    private void StartWindowVisibilityWatchdog()
    {
        if (_visibleWatchdogStarted) return;
        if (_startMinimized || _startPalette) return;   // 这两种模式一开始就是故意不收脸的
        if (_shellPending) return;                       // 等向导那一轮：主窗口本就该没显示，装了会把它当场亮出来

        _visibleWatchdogStarted = true;

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) =>
        {
            try
            {
                if (_exitRequested || _hiddenToTray) return;     // 是我们自己收的 → 别多管闲事

                var hwnd = TryGetHwnd();
                if (hwnd == IntPtr.Zero) return;                 // 窗口还没建出来 → 交给 App 的启动看门狗

                if (!Platform.WindowProbe.IsShown(hwnd))
                {
                    // 只记前几次：真修不好时会每 5 秒命中一次，别把 port.log 刷爆
                    if (_visibleWatchdogHits++ < 3)
                        Platform.PortLog.Step("可见性看门狗: 主窗口在系统侧处于隐藏状态 → 强制拉出来");
                    ShowFromTray();
                }
            }
            catch { /* 看门狗自己绝不能把程序带崩 */ }
        };
        timer.Start();
    }

    /// <summary>主窗口藏进托盘（任务栏上不留最小化按钮）。</summary>
    public void HideToTray()
    {
        _hiddenToTray = true;
        try { Hide(); } catch (Exception __ex) { AppLog.Catch("ui", "主窗口托盘", __ex, LogLevel.Debug); }
        try { _sheetHost?.Hide(); } catch (Exception __ex) { AppLog.Catch("ui", "主窗口托盘", __ex, LogLevel.Debug); }
        // 藏起来没人看的时候把内存还给系统（教学机 8G，不能白白占着）
        Services.MemoryTrimmer.TrimLater(1200);
    }

    /// <summary>
    /// 第一次「点 × 收进托盘」时提示一次（只提示一次，之后不再打扰）。
    ///
    /// 用户场景：关掉窗口后以为程序退了，去点桌面图标毫无反应，
    /// 托盘图标又不一定在看得见的地方 —— 只能去任务管理器。这条提示把"程序还在后台"
    /// 与"两条回来的路"一次讲清，点气泡本身也直接叫回窗口。
    /// </summary>
    private void ShowTrayHideHintOnce()
    {
        if (_settings.Current.TrayHideHintShown) return;

        _settings.Current.TrayHideHintShown = true;
        try { _settings.Save(); } catch (Exception __ex) { AppLog.Catch("ui", "主窗口托盘", __ex, LogLevel.Debug); }

        ShowBalloon("程序仍在后台运行",
            "点「×」是把窗口收进托盘，程序并没有退出。点托盘图标或桌面图标都可以重新打开主界面。",
            () => ShowFromTray());
    }

    /// <summary>
    /// 托盘挂不上时，第一次点关闭说明一次（每次运行只弹一次）。
    ///
    /// 不说清楚，用户看到的就是"点了 × 程序直接没了"，反复重装也找不到原因 ——
    /// 实机环境（explorer 是管理员权限、本程序是普通权限）就卡在这里。
    /// </summary>
    private static bool _trayUnavailableHintShown;

    private void ShowTrayUnavailableOnce()
    {
        if (_trayUnavailableHintShown) return;
        _trayUnavailableHintShown = true;

        var detail = _tray?.LastError == 5
            ? "最常见原因：资源管理器（explorer.exe）以管理员身份运行，完整性级别比本程序高，"
              + "系统因此拒绝了托盘注册。\n\n"
              + "解决办法（任选其一）：\n"
              + "  · 右键本程序 →「以管理员身份运行」；\n"
              + "  · 把资源管理器恢复成普通权限后，重新启动本程序。"
            : "系统拒绝了托盘图标的注册（错误详见 app.log 里 [tray] 开头的行）。";

        App.WarnUserVisible("托盘图标没能挂上，窗口关不到托盘里。\n\n" + detail
            + "\n\n这次已改为最小化，程序仍在运行；再点一次关闭才会真正退出。");
    }

    /// <summary>
    /// 由 App 启动时置位；弹出后记下 LastChangelogVersion，避免下次重复弹。
    /// </summary>
    public bool PendingChangelog { get; set; }

    /// <summary>
    /// 真正把主界面显示给用户时调一次：升级后首次打开界面就弹更新日志窗，并记下「已看到该版本」。
    /// 普通启动在 Opened 事件里调；静默 / 自动更新后的托盘启动，等用户从托盘唤回时（ShowFromTray）再调。
    /// </summary>
    public void FlushPendingChangelogNow()
    {
        if (!PendingChangelog) return;
        PendingChangelog = false;

        try
        {
            _settings.Current.LastChangelogVersion = ShellConfig.ShellVersion;
            _settings.Save();
        }
        catch { /* 记不下就下次再弹，不影响本次 */ }

        // 让主界面先把首帧画出来，再把更新日志窗叠上去（否则两个窗口同时抢前台）。
        Dispatcher.UIThread.Post(() =>
        {
            try { Views.ChangelogWindow.Show(); }
            catch (Exception ex) { Core.AppLog.Catch("changelog", "弹出更新日志", ex); }
        }, Avalonia.Threading.DispatcherPriority.Background);
    }
    /// <summary>从托盘把主窗口叫回来。</summary>
    public void ShowFromTray()
    {
        try
        {
            // 静默 / 自动更新后的托盘启动：用户第一次把主界面唤出来时，再补弹更新日志
            FlushPendingChangelogNow();
            _hiddenToTray = false;

            // 2026-11-28（用户：从侧栏「打开应用」叫主窗口会先抖一下）：
            //   以前是 Show() 先按窗口态露一帧，再用 SW_RESTORE 拉回来、之后才最大化 —— 那一帧就是抖动。
            //   现在**在 Show 之前**就把状态定成最大化，系统直接以最大化的形态创建显示。
            var wantMax = _settings.Current.WindowMaximized || !_settings.Current.RememberWindowBounds;
            if (wantMax && WindowState != WindowState.Maximized) WindowState = WindowState.Maximized;

            Show();
            if (!wantMax && WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();

            var hwnd = TryGetHwnd();
            if (hwnd != IntPtr.Zero)
            {
                // ⚠️⚠️ 只靠 Avalonia 的 Show() **救不回被外部/异常路径隐藏的窗口**：
                //     Avalonia 自己以为窗口已经显示，于是 Show() 变成空操作，系统侧那道
                //     「隐藏」状态就永远是隐藏的。
                //
                //     实机就是这个状态：用户双击 → 旧实例确实收到了唤醒请求 →
                //     也确实调了 ShowFromTray → 界面照样不出现。本机也复现出同样结果：
                //     看门狗每 5 秒都检测到"隐藏"，调 ShowFromTray 却拉不回来。
                //
                //     所以这里必须再压一道 Win32，把**系统侧**的状态硬掰回来。
                //     SW_RESTORE 对"隐藏"和"最小化"两种情况都管用（激活并显示、必要时还原尺寸）。
                // 要最大化就直接 SW_MAXIMIZE（SW_RESTORE 会先还原成窗口态，又是一次抖动）
                NativeMethods.ShowWindow(hwnd, wantMax ? 3 /*SW_MAXIMIZE*/ : NativeMethods.SW_RESTORE);
                NativeMethods.SetForegroundWindow(hwnd);
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("tray", "托盘菜单显示主窗口", ex);
        }
    }

    /// <summary>
    /// 工具浮窗里的「详细设置」：把主界面叫出来，并直接跳到对应的工具页
    /// （浮窗太小，放不下那些自定义项 —— 但用户想细调时得有条路进去）。
    /// </summary>
    public void OpenToolSettings(Type pageType)
    {
        try
        {
            ShowFromTray();
            Shell.NavigateToTool(pageType);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("palette", "从浮窗打开工具设置", ex);
        }
    }

}
