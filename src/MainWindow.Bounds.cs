using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop;

/// <summary>
/// <see cref="MainWindow"/> 的**窗口位置与尺寸持久化**：记住上次的窗口框、
/// 启动时恢复、关窗时落盘。
///
/// <para>
/// 从 2760 行主文件拆出的第三块（2026-12-11）。这块的硬规则：
/// <b>最大化时不写尺寸与位置</b> —— 否则会把「最大化时的窗口框」存成下一次的普通尺寸，
/// 用户下次还原就得到一个跟屏幕一样大的「普通窗口」。
/// </para>
/// <para>
/// ⚠️ 落盘有防抖（<c>ScheduleBoundsSave</c>）：拖动窗口时几何事件触发极频繁，
/// 每次都写盘会让拖动卡顿。真正落盘在停手后、以及关窗时（<c>OnWindowClosed</c>）。
/// </para>
public sealed partial class MainWindow
{
    /// <summary>
    /// 记住窗口大小 / 位置 / 是否最大化（自上游 1.2.0 移植）。
    /// ⚠️ 最大化时不写尺寸与位置 —— 那会把"最大化时的窗口框"存成下一次的普通尺寸。
    /// </summary>
    private void SaveWindowState()
    {
        try
        {
            _settings.Current.WindowMaximized = WindowState == WindowState.Maximized;
            if (WindowState == WindowState.Maximized) return;

            _settings.Current.WindowWidth = (int)Width;
            _settings.Current.WindowHeight = (int)Height;

            // 位置（屏幕坐标，dip）。
            var pos = Position;
            _settings.Current.WindowLeft = pos.X;
            _settings.Current.WindowTop = pos.Y;

            _settings.Save();
        }
        catch (Exception __ex) { AppLog.Catch("ui", "主窗口边界", __ex, LogLevel.Debug); }
    }

    /// <summary>窗口随时在动，别每拖一帧都落一次盘（1.2 秒防抖，与上游一致）。</summary>
    private Avalonia.Threading.DispatcherTimer? _boundsSaveTimer;

    private void ScheduleBoundsSave()
    {
        try
        {
            if (_boundsSaveTimer is null)
            {
                _boundsSaveTimer = new Avalonia.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(1200),
                };
                _boundsSaveTimer.Tick += (_, _) =>
                {
                    _boundsSaveTimer?.Stop();
                    SaveWindowState();
                };
            }

            _boundsSaveTimer.Stop();
            _boundsSaveTimer.Start();
        }
        catch { /* 记不住窗口位置不影响使用 */ }
    }

    /// <summary>
    /// 恢复上次的窗口位置/大小/最大化，并按**当前屏幕**夹一趟（自上游 1.2.0 移植）。
    /// ⛔ 不夹的话，换回一台更小的机器时窗口会落到屏幕外 —— 用户看到的就是"程序在跑，主界面不显示"。
    /// </summary>
    /// <summary>启动要最大化：Show 之后还要补一次状态。</summary>
    private bool _startMaximized;

    private void LoadWindowBounds()
    {
        try
        {
            // 2026-11-28（用户：先大后小）＋「记住上次窗口大小（默认开）」：
            //   记住 → 还原上次的尺寸/位置/最大化状态，但**第一帧就摆好**，不让框架事后覆盖造成跳动；
            //   不记住 → 直接按工作区大小最大化。
            var primary = Screens.Primary;
            var work = primary?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);
            var scale = primary?.Scaling ?? 1.0;
            if (scale <= 0) scale = 1.0;

            var w = (int)(work.Width / scale);
            var h = (int)(work.Height / scale);

            if (!_settings.Current.RememberWindowBounds)
            {
                if (w > 0 && h > 0)
                {
                    if (MinWidth > w) MinWidth = w;
                    if (MinHeight > h) MinHeight = h;
                    Width = w;
                    Height = h;
                }

                _startMaximized = true;
                WindowState = WindowState.Maximized;
                Core.AppLog.Info("window", "启动窗口｜记住大小=关｜状态=最大化｜工作区=" + w + "x" + h);
                return;
            }

            // 记住：先用老逻辑摆位置/尺寸（此时尚未 Show，不会闪），再按上次状态定最大化
            LoadWindowBoundsLegacy();

            if (_settings.Current.WindowMaximized && w > 0 && h > 0)
            {
                // 第一帧就按工作区大小，避免"先窗口态再最大化"的视觉跳变
                if (MinWidth > w) MinWidth = w;
                if (MinHeight > h) MinHeight = h;
                Width = w;
                Height = h;
                _startMaximized = true;
            }

            Core.AppLog.Info("window", "启动窗口｜记住大小=开｜尺寸=" + (int)Width + "x" + (int)Height
                + "｜上次最大化=" + _settings.Current.WindowMaximized);
            return;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("window", "恢复窗口位置", ex);
        }
    }

    /// <summary>老实现：按上次尺寸/位置还原（现在启动不走这条，留着给"记住窗口大小"的开关用）。</summary>
    private void LoadWindowBoundsLegacy()
    {
        try
        {
            var s = _settings.Current;
            var primary = Screens.Primary;
            var work = primary?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);
            var scale = primary?.Scaling ?? 1.0;
            if (scale <= 0) scale = 1.0;

            var workX = (int)(work.X / scale);
            var workY = (int)(work.Y / scale);
            var workW = (int)(work.Width / scale);
            var workH = (int)(work.Height / scale);

            if (s.WindowLeft != int.MinValue && s.WindowTop != int.MinValue)
            {
                // 位置也得在屏幕里有交集才算数，否则不恢复位置（让系统自己居中）
                var visible =
                    s.WindowLeft + (int)Width > workX + 60 &&
                    s.WindowLeft < workX + workW - 60 &&
                    s.WindowTop + (int)Height > workY + 60 &&
                    s.WindowTop < workY + workH - 60;

                if (visible)
                    Position = new PixelPoint(s.WindowLeft, s.WindowTop);
                else
                {
                    Core.AppLog.Info("window", "恢复窗口位置｜结果=跳过｜原因=上次位置不在当前显示器工作区内｜处置=居中显示");
                    s.WindowLeft = int.MinValue;
                    s.WindowTop = int.MinValue;
                }
            }

            if (s.WindowMaximized) WindowState = WindowState.Maximized;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("window", "恢复窗口位置", ex);
        }
    }

    private void OnWindowClosed(object? sender, EventArgs args)
    {
        Core.AppLog.Info("exit", $"主窗口已关闭｜exitRequested={_exitRequested}");
        DownloadManager.Current.Finished -= OnDownloadFinished;
        try { _settings.Save(); } catch (Exception __ex) { AppLog.Catch("ui", "主窗口边界", __ex, LogLevel.Debug); }
        try { _sheetHost?.Dispose(); } catch (Exception __ex) { AppLog.Catch("ui", "主窗口边界", __ex, LogLevel.Debug); }
        _sheetHost = null;
        try { _tray?.Dispose(); } catch (Exception __ex) { AppLog.Catch("ui", "主窗口边界", __ex, LogLevel.Debug); }
        _tray = null;
        try { _trayTools?.Dispose(); } catch (Exception __ex) { AppLog.Catch("ui", "主窗口边界", __ex, LogLevel.Debug); }
        _trayTools = null;

        // 全局快捷键必须显式注销：窗口关了但热键还挂着，那些组合键会被系统一直算作已占用
        try { _hotkeys?.Dispose(); } catch (Exception __ex) { AppLog.Catch("ui", "主窗口边界", __ex, LogLevel.Debug); }
        _hotkeys = null;

        NativeMethods.DestroyIcon(_hIconBig);
        NativeMethods.DestroyIcon(_hIconSmall);
        _hIconBig = IntPtr.Zero;
        _hIconSmall = IntPtr.Zero;

        // 走到这儿说明主窗口是**真的关掉了**（"收进托盘"那条路在 Closing 里被 cancel，压根到不了 Closed）
        // → 应用就该退出了。
        // ⛔ Avalonia 也是"主窗关了不等于进程退"：侧边栏 / 工具浮窗还活着，消息循环就被撑住，
        //    进程会一直挂在任务管理器里。实测：把「关闭时收进托盘」关掉后点 ×
        //    （= 任务栏右键「关闭窗口」）必现残留。所以这里自己把剩下的窗口收掉并请应用退出。
        //    已经由 ExitApp 发起时（_exitRequested 已是 true）不重复走 —— 那条路自己会收尾。
        if (!_exitRequested)
        {
            _exitRequested = true;
            App.IsExiting = true;
            FinishExit();
        }
    }
}
