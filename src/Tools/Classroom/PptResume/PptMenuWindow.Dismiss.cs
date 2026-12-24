using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class PptMenuWindow : Window
{
    // ══════════════════════════════════════════════════════════════════
    //  收起
    // ══════════════════════════════════════════════════════════════════

    private void OnDeactivated(object? sender, EventArgs e)
    {
        // 假失焦：前台其实还是自己（Win7 上 Topmost 小窗偶尔会收到这种），不收起
        if (ForegroundIsMe()) return;
        Dismiss(fromItem: false);
    }

    /// <summary>
    /// 收起菜单。<paramref name="fromItem"/> = 用户点了某一项（那条路自己会切前台、发按键），
    /// false = 点空白处 / 按 Esc / 失焦 —— 这时要把前台还给放映窗口。
    /// </summary>
    private void Dismiss(bool fromItem)
    {
        if (!_visible || _closing) return;
        _closing = true;

        try
        {
            CloseSubmenu();
            StopWatchdog();
            Hide();
        }
        catch (Exception ex)
        {
            AppLog.Catch("pptmenu", "收起长按菜单", ex, LogLevel.Debug);
        }

        _visible = false;
        PptMenu.IsOpen = false;
        _closing = false;

        if (fromItem) return;

        // 无论是点窗外还是按 Esc 收的，接下来那一下抬起都别再补动作
        PptMenu.MarkDismissed();

        // 点空白处关掉的：把前台还给放映窗口，不然 PowerPoint 一直是被盖住的状态，
        // 下一次触摸就会被我们的钩子判成「前台不是放映窗口」而整个丢掉。
        try { PptTouch.RestoreSlideshowForeground(); }
        catch (Exception ex) { AppLog.Catch("pptmenu", "把前台还给放映窗口", ex, LogLevel.Debug); }
    }

    /// <summary>
    /// 兜底：菜单开着一分钟还没收，就自己收掉。
    ///
    /// <para>
    /// 本窗口是**置顶**的 —— 万一它因为任何原因没能正常关闭，那张卡片会一直盖在
    /// PowerPoint 上面，放映整个点不动。宁肯菜单意外消失一次，也不能让屏幕被一张浮窗挡住。
    /// （<see cref="PptMenu.IsBlocking"/> 里那条 60 秒上限是同一思路的第二道保险。）
    /// </para>
    /// </summary>
    private void ArmWatchdog()
    {
        if (_watchdog is not null) return;

        _watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _watchdog.Tick += (_, _) =>
        {
            // 菜单已经正常收起来了，定时器可以撤了
            if (!_visible) { DisarmWatchdog(); return; }

            if (unchecked(Environment.TickCount64 - PptMenu.OpenedTick) < 60_000) return;

            AppLog.Warning("pptmenu", "菜单开了 60 秒没收，强制收起");
            Dismiss(fromItem: false);
            DisarmWatchdog();
        };
        _watchdog.Start();
    }

    private void StopWatchdog() => DisarmWatchdog();

    private void DisarmWatchdog()
    {
        if (_watchdog is null) return;
        try { _watchdog.Stop(); } catch (Exception __ex) { AppLog.Catch("ppt", "PptMenuWindow.Dismiss", __ex, LogLevel.Debug); }
        _watchdog = null;
    }

    private bool ForegroundIsMe()
    {
        try
        {
            var hwnd = Backdrop.TryGetHwnd(this);
            if (hwnd == IntPtr.Zero) return false;
            var fg = NativeMethods.GetForegroundWindow();
            if (fg == IntPtr.Zero) return true;      // 问不到就当是自己，宁可不收
            return fg == hwnd;
        }
        catch { return false; }
    }

    /// <summary>
    /// 把前台抢过来（跟 FlyoutChrome / TrayMenuWindow 同一套：裸 SetForegroundWindow 会被
    /// 前台锁静默拒绝，跟前台线程 AttachThreadInput 搭桥后再设一次）。
    /// </summary>
    private void EnsureForeground()
    {
        try
        {
            var hwnd = Backdrop.TryGetHwnd(this);
            if (hwnd == IntPtr.Zero) return;

            if (NativeMethods.GetForegroundWindow() == hwnd) return;

            _ = NativeMethods.SetForegroundWindow(hwnd);
            if (NativeMethods.GetForegroundWindow() == hwnd) return;

            var fg = NativeMethods.GetForegroundWindow();
            var fgThread = fg != IntPtr.Zero ? NativeMethods.GetWindowThreadProcessId(fg, out _) : 0;
            var myThread = NativeMethods.GetCurrentThreadId();
            if (fgThread != 0 && fgThread != myThread)
            {
                _ = NativeMethods.AttachThreadInput(myThread, fgThread, true);
                _ = NativeMethods.SetForegroundWindow(hwnd);
                _ = NativeMethods.AttachThreadInput(myThread, fgThread, false);
            }
        }
        catch (Exception ex)
        {
            AppLog.Catch("pptmenu", "长按菜单抢前台", ex, LogLevel.Debug);
        }
    }

    // ══════════════════════════════════════════════════════════════════
    //  键盘
    // ══════════════════════════════════════════════════════════════════

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                // 有子菜单先收子菜单，再按一次才收整张菜单（和系统菜单一致）
                if (_submenuOpen)
                {
                    CloseSubmenu();
                    ApplyLayout();
                    PositionAtAnchor();
                }
                else
                {
                    Dismiss(fromItem: false);
                }
                break;

            case Key.Down:
                e.Handled = true;
                MoveSelection(1);
                break;

            case Key.Up:
                e.Handled = true;
                MoveSelection(-1);
                break;

            case Key.Enter:
            case Key.Space:
                if (_selected?.Tag is PptMenuItem picked)
                {
                    e.Handled = true;
                    OnItem(picked);
                }
                break;
        }
    }

    /// <summary>当前高亮行。鼠标移进哪行、上下键走到哪行都归这里，同一时刻只亮一行。</summary>
    private void Select(Button? button)
    {
        if (ReferenceEquals(button, _selected)) return;

        if (_selected is not null) _selected.Classes.Remove("pptSelected");
        _selected = button;
        if (_selected is not null) _selected.Classes.Add("pptSelected");
    }

    private void MoveSelection(int delta)
    {
        // 子菜单展开时，方向键只在子菜单里走（和系统菜单的口径一致）
        var list = _submenuOpen && _subButtons.Count > 0 ? _subButtons : _mainButtons;
        if (list.Count == 0) return;

        var index = _selected is null ? -1 : list.IndexOf(_selected);
        var next = index < 0
            ? (delta > 0 ? 0 : list.Count - 1)
            : (index + delta + list.Count) % list.Count;

        Select(list[next]);
    }
}
