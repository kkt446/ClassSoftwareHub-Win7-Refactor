using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering;
using Avalonia.Styling;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// ToolSidebarWindow 的**外部点击监听与常驻钉视觉**：展开后的点外收起、前台窗口监测、钉住图标刷新和系统强调色。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class ToolSidebarWindow
{
    private void StartOutsideWatch()
    {
        if (App.Settings.Current.SidebarPinned) return;   // 钉住：不看守

        _outsideWatchArmedAt = Environment.TickCount64 + OutsideWatchGraceMs;
        _lastLeftDown = IsLeftButtonDown();               // 展开时如果正按着，别把这一下算成"点外面"
        _lastForeground = ForegroundOrZero();             // 展开这一刻的前台不算"变了"

        if (_outsideWatch is null)
        {
            _outsideWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _outsideWatch.Tick += (_, _) => CheckOutsideClick();
        }

        _outsideWatch.Stop();
        _outsideWatch.Start();
    }

    private static IntPtr ForegroundOrZero()
    {
        try { return NativeMethods.GetForegroundWindow(); }
        catch { return IntPtr.Zero; }
    }

    // ══════════════════════════════════════════════════════════════════
    //  进程内的"按下"通知
    //
    //  为什么需要：触摸输入在 Windows 上走 WM_POINTER，**不会**把 VK_LBUTTON 置成按下状态，
    //     所以 <see cref="CheckOutsideClick"/> 里那套 GetAsyncKeyState 轮询在触摸屏上永远看不到"按下"。
    //  做法：App 给每个 Window 挂一个隧道阶段的 PointerPressed 钩子（触摸/鼠标都有），
    //     按下时通知这里。点在侧边栏自己的窗口 / 它的弹层上不算，其余窗口（主界面、工具窗…）都算"别处"。
    //     别的程序 / 桌面上的触摸点击不在本进程里，仍然由 CheckOutsideClick 的"前台变了"兜底。
    // ══════════════════════════════════════════════════════════════════

    /// <summary>给一个应用窗口挂"按下就通知侧边栏"的钩子。App 在 OnFrameworkInitializationCompleted 里统一注册。</summary>
    public static void TrackWindowForOutsideClick(Window window)
    {
        try
        {
            window.AddHandler(InputElement.PointerPressedEvent,
                (_, _) => NotifyPointerPressedInApp(window),
                RoutingStrategies.Tunnel, handledEventsToo: true);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "挂载窗口鼠标按下钩子", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>应用内任意窗口收到按下：通知所有没钉住的展开面板"是不是该收了"。</summary>
    public static void NotifyPointerPressedInApp(Window source)
    {
        if (_pool.Count == 0) return;
        foreach (var w in _pool.Values)
        {
            try { w.OnAppPointerPressed(source); }
            catch (Exception ex) { Core.AppLog.Catch("sidebar", "进程内点别处处理", ex, Core.LogLevel.Debug); }
        }
    }

    private void OnAppPointerPressed(Window source)
    {
        if (!_visible || !_expanded) return;
        if (App.Settings.Current.SidebarPinned || _pressed || SuppressAutoCollapse) return;
        if (Environment.TickCount64 < _outsideWatchArmedAt) return;   // 展开那一下自己的按下不算

        if (ReferenceEquals(source, this)) return;                    // 点在面板里

        var self = Backdrop.TryGetHwnd(this);
        var other = Backdrop.TryGetHwnd(source);
        if (self != IntPtr.Zero && other != IntPtr.Zero && IsSelfOrOwnedBy(other, self)) return;  // 自己的弹层

        Log("收起展开面板｜触发=进程内点击外部｜常驻=否");
        Collapse();
    }

    private void StopOutsideWatch()
    {
        _outsideWatch?.Stop();
    }

    private static bool IsLeftButtonDown()
    {
        try { return (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0; }
        catch { return false; }
    }

    /// <summary>检测"新的按下"落在外面 → 收起（钉住 / 按住 / 有弹层 / 冷静期内都不动）。</summary>
    private void CheckOutsideClick()
    {
        try
        {
            if (!_expanded || !_visible)
            {
                StopOutsideWatch();
                return;
            }

            var down = IsLeftButtonDown();
            var freshPress = down && !_lastLeftDown;      // 这一拍刚按下去
            _lastLeftDown = down;

            // 触摸按下不置 VK_LBUTTON（WM_POINTER 路线）—— 再补一条"前台窗口变了"：
            // 本进程内的窗口按下由 TrackWindowForOutsideClick 直接通知（见 NotifyPointerPressedInApp），
            // 这里只管**别的程序 / 桌面**：新前台不属于本进程才算点了外面。
            var fg = ForegroundOrZero();
            var fgChanged = fg != IntPtr.Zero && fg != _lastForeground;
            _lastForeground = fg;

            if (!freshPress && !fgChanged) return;        // 只认真按下 / 前台真的换了；移出去、焦点在被自己抢走都不算

            // 钉住（常驻）/ 正按着边条 / 有弹层挂着（Flyout、确认框、模块库菜单…）→ 都不收
            if (App.Settings.Current.SidebarPinned || _pressed || SuppressAutoCollapse) return;

            // 冷静期：刚刚才展开（那一下的按下不算）
            if (Environment.TickCount64 < _outsideWatchArmedAt) return;

            var self = Backdrop.TryGetHwnd(this);
            if (self == IntPtr.Zero) return;

            bool outside;
            if (freshPress)
            {
                if (!NativeMethods.GetCursorPos(out var pt)) return;

                // 光标落在哪个窗口上：自己 → 点在面板里，不是"别处"；
                // 自己的弹层（owner 链能走到自己）→ 也不收；其余（主界面/桌面/别的程序）才算。
                var target = NativeMethods.WindowFromPoint(pt);
                if (target == IntPtr.Zero) return;
                outside = !IsSelfOrOwnedBy(target, self);
            }
            else
            {
                _ = NativeMethods.GetWindowThreadProcessId(fg, out var fgPid);
                outside = fgPid != (uint)Environment.ProcessId;   // 本进程的窗口另有通知钩子，这里不重复处理
            }

            if (!outside) return;

            Log($"收起展开面板｜触发={(freshPress ? "进程内点击外部" : "前台切换到其他程序（触摸兜底）")}｜常驻=否");
            Collapse();
        }
        catch (Exception ex)
        {
            // 看守本身挂了不该影响边条使用：停掉它，退回原来的 10 秒自动收起
            StopOutsideWatch();
            Log("点别处看守异常，已停用: " + ex.Message);
        }
    }

    /// <summary>窗口 <paramref name="hwnd"/> 是不是 <paramref name="owner"/> 自己，或者它 owner 链上的子窗口。</summary>
    private static bool IsSelfOrOwnedBy(IntPtr hwnd, IntPtr owner)
    {
        var w = hwnd;
        for (var depth = 0; depth < 8 && w != IntPtr.Zero; depth++)
        {
            if (w == owner) return true;
            w = NativeMethods.GetWindow(w, NativeMethods.GW_OWNER);
        }
        return false;
    }

    /// <summary>「常驻」键的样子：钉住 = 实心钉 + 主题色；松开 = 空心钉。</summary>
    private void UpdatePinVisual()
    {
        try
        {
            var pinned = App.Settings.Current.SidebarPinned;
            if (_pinIcon is not null)
            {
                _pinIcon.Glyph = pinned ? "\uE840" : "\uE718";      // Pinned / Pin
                if (pinned)
                {
                    _pinIcon.Foreground = new SolidColorBrush(AccentColor());
                }
                else
                {
                    // 松开状态**清掉本地值、跟着主题走**：写死颜色（暗色白/亮色黑）在换主题时
                    //    不会跟着重刷（ActualThemeVariantChanged 只刷面板底色），暗色下启动再切亮色
                    //    会变成「白钉子压白底」，整颗图标消失。
                    //    清掉本地值后它回到 IconElement 默认前景（主题画刷），深浅色都自动对。
                    // 移植说明：FontIcon（FluentAvalonia）继承 IconElement，ForegroundProperty 走同一个。
                    _pinIcon.ClearValue(FontIcon.ForegroundProperty);
                }
            }

            // 网格面板顶条那颗「常驻」跟着一起换样子（两套展开样式共用同一个设置）
            if (_gridPinIcon is not null)
            {
                _gridPinIcon.Glyph = pinned ? "\uE840" : "\uE718";
                if (pinned) _gridPinIcon.Foreground = new SolidColorBrush(AccentColor());
                else _gridPinIcon.ClearValue(FontIcon.ForegroundProperty);   // 回到主题画刷，深浅色都对
            }

            if (_quickPinIcon is not null)
            {
                _quickPinIcon.Glyph = pinned ? "\uE840" : "\uE718";
                if (pinned) _quickPinIcon.Foreground = new SolidColorBrush(AccentColor());
                else _quickPinIcon.ClearValue(FontIcon.ForegroundProperty);
            }

            if (PinButton is not null)
                ToolTip.SetTip(PinButton, pinned
                    ? "常驻中：展开后不会自动收起（再点一下松开）"
                    : "常驻：展开后不自动收起（手动点「收起」还是能收）");
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "常驻外观更新", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 系统强调色。原版走 WinRT UISettings.GetColorValue(Accent)；
    /// Avalonia 对应 PlatformSettings.GetColorValues()（Win 上就是系统强调色），拿不到给经典蓝兜底。
    /// </summary>
    private static Color AccentColor()
    {
        try
        {
            var v = Application.Current?.PlatformSettings?.GetColorValues();
            if (v is not null) return v.AccentColor1;
        }
        catch (Exception __ex) { AppLog.Catch("ui", "ToolSidebarWindow.OutsideWatch", __ex, LogLevel.Debug); }
        return Color.FromArgb(255, 0, 120, 212);
    }
}
