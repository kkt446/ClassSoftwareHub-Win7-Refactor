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
/// ToolSidebarWindow 的**置顶与高度策略**：置顶方式应用、全屏前台检测、顶层校验、置顶刷新与高度比例应用。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class ToolSidebarWindow
{
    /// <summary>
    /// 应用「悬浮窗置顶方式」：
    ///
    /// <para>
    /// <b>2026-12-06 重做</b>（用户反馈「置顶挡不住崩铁这类全屏游戏」）。原来三档的含义与缺陷：
    /// </para>
    /// <list type="bullet">
    ///   <item><c>startup</c> = 只置顶一次 —— 任何程序抢了层级就永久失效；</item>
    ///   <item><c>change</c> = 前台窗口变化时补 —— ⛔ <b>真 bug</b>：只在 <c>foreground != last</c> 时才补。
    ///     全屏游戏抢走顶层之后，前台一直是那个游戏、不再变化，于是**永远不补**，
    ///     表现为「一开始在上面，进游戏就没了、退出游戏也不回来」；</item>
    ///   <item><c>fast</c> = 每 50ms 硬补 —— 能盖住窗口化的游戏，但常态轮询白耗 CPU。</item>
    /// </list>
    ///
    /// <para>
    /// 现在改为：<b>定期校验「我还在不在顶层」</b>，不在就补 —— 不再依赖前台是否变化。
    /// 校验间隔 400ms（比原 fast 的 50ms 省得多，又足够快），只在侧边栏可见时才跑。
    /// 另加一个「全屏前台」判定：检测到前台是全屏窗口时改用更短的 200ms，
    /// 因为游戏更容易抢层。
    /// </para>
    ///
    /// <para>
    /// ⚠️ <b>技术边界</b>：真·独占全屏（DirectX 独占模式，游戏里画面设置选「全屏」）时，
    /// 系统把显示器交给该进程直接输出，**任何**普通窗口都盖不上去 —— 这是 OS 的设计，
    /// 不是本程序能绕过的。要能盖住，游戏需设为「无边框窗口 / 窗口化全屏」。
    /// 本改动保证：无边框窗口化时能稳定盖住，且被抢层后会自动补回来。
    /// </para>
    /// </summary>
    public static void ApplyTopmostSetting()
    {
        _topmostWatch?.Stop();
        if (_topmostWatch is null)
        {
            _topmostWatch = new DispatcherTimer();
            _topmostWatch.Tick += (_, _) => TopmostWatchTick();
        }
        // 统一 400ms 校验一次；发现前台是全屏窗口时在 Tick 里临时缩短（见 TopmostWatchTick）
        _topmostWatch.Interval = TimeSpan.FromMilliseconds(400);
        _lastTopmostForeground = NativeMethods.GetForegroundWindow();

        if (_pool.Values.Any(w => w._visible)) _topmostWatch.Start();
        BringToFront();
    }

    /// <summary>
    /// 校验并补回顶层。
    ///
    /// <para>
    /// 与旧实现的区别：不再「前台没变就直接 return」。改成**每次都检查自己还在不在顶层**，
    /// 不在就补 —— 这样游戏抢层后即使前台一直不变（一直是那个游戏），也能补回来。
    /// </para>
    /// <para>
    /// 例外：<c>startup</c> 模式仍然遵守"只置顶一次"的语义（用户明确选了这一档）。
    /// 「常用工具」浮窗的置顶由它自己的 <c>Topmost</c> 属性负责，不在这里处理。
    /// </para>
    /// </summary>
    private static void TopmostWatchTick()
    {
        try
        {
            var mode = App.Settings.Current.SidebarTopMostMode;
            if (mode == "startup") return;                  // 这一档就是"别一直补"

            var foreground = NativeMethods.GetForegroundWindow();

            // 前台换成了全屏窗口（多半是全屏游戏 / 播放器）→ 缩短校验间隔，抢层更凶。
            // 「加急」档（fast）不论前台是什么都按 120ms 跑 —— 用户选它就是明确表示"宁可多耗点也要压住"。
            var fullscreen = IsForegroundFullscreen(foreground);
            var wantInterval = mode == "fast" ? 120 : (fullscreen ? 200 : 400);
            if (_topmostWatch is { } t && Math.Abs(t.Interval.TotalMilliseconds - wantInterval) > 1)
                t.Interval = TimeSpan.FromMilliseconds(wantInterval);

            _lastTopmostForeground = foreground;

            // 只看「可见的」实例；藏在托盘时不必抢层级
            var anyVisible = false;
            foreach (var w in _pool.Values)
            {
                if (!w._visible) continue;
                anyVisible = true;
                var hwnd = w.Hwnd();
                if (hwnd == IntPtr.Zero) continue;

                // 已经在顶层且没被压下去 → 什么都不做（避免无意义的 SetWindowPos 引发重绘）
                if (IsTopmostAndOnTop(hwnd)) continue;
                NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }

            // 「常用工具」浮窗也一起守（用户开了置顶时）。它跟侧边栏是两个独立窗口，
            // 全屏游戏抢层同样会把它压下去，光靠 Avalonia 的 Topmost 属性不会自己补回来。
            var paletteHwnd = ToolPaletteWindow.VisibleTopmostHwnd;
            if (paletteHwnd != IntPtr.Zero)
            {
                anyVisible = true;
                if (!IsTopmostAndOnTop(paletteHwnd))
                    NativeMethods.SetWindowPos(paletteHwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }

            // 一个可见的都没有 → 停表，别空转
            if (!anyVisible) _topmostWatch?.Stop();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "顶层校验", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 该窗口是否「已经在置顶层，且没有被**外部**窗口压住」。
    ///
    /// <para>
    /// 判据：带 <c>WS_EX_TOPMOST</c>，并且沿 Z 序往前找不到「不属于本进程、又不是置顶」的窗口。
    /// </para>
    /// <para>
    /// ⚠️ 为什么不能只看 <c>GetWindow(GW_HWNDPREV) == 0</c>：本程序自己就有多个置顶窗口
    /// （侧边栏 + <c>SidebarHitPad</c> 命中垫 + 常用工具浮窗），它们互为前后，
    /// 那样判会永远判成"被压住"，于是每次轮询都白做一次 <c>SetWindowPos</c> ——
    /// 既费 CPU 又可能让命中垫和侧边栏的相对顺序反复抖动。所以要跳过自家窗口。
    /// </para>
    /// </summary>
    private static bool IsTopmostAndOnTop(IntPtr hwnd)
    {
        try
        {
            var exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            if ((exStyle & NativeMethods.WS_EX_TOPMOST) == 0) return false;   // 压根没置顶，直接该补

            var selfPid = (uint)Environment.ProcessId;
            var cur = NativeMethods.GetWindow(hwnd, NativeMethods.GW_HWNDPREV);
            var guard = 0;
            while (cur != IntPtr.Zero && guard++ < 64)
            {
                NativeMethods.GetWindowThreadProcessId(cur, out var pid);
                if (pid != selfPid)
                {
                    // 遇到第一个外部窗口：它也是置顶的，才说明我们被合理排队在后面；
                    // 它不是置顶的 → 我们在它上面，层级正常。
                    var otherEx = NativeMethods.GetWindowLongPtr(cur, NativeMethods.GWL_EXSTYLE).ToInt64();
                    return (otherEx & NativeMethods.WS_EX_TOPMOST) != 0;
                }
                cur = NativeMethods.GetWindow(cur, NativeMethods.GW_HWNDPREV);
            }
            return true;      // 走到头都没碰到外部窗口 → 我们就在最前
        }
        catch
        {
            return false;      // 判不出来就当作"没在顶层"，补一次总比不补好
        }
    }

    /// <summary>
    /// 前台窗口是不是"铺满整个屏幕"的窗口（全屏游戏 / 全屏播放器）。
    ///
    /// <para>
    /// 判据：其矩形覆盖所在显示器的完整区域，且不是桌面/任务栏这类系统窗口。
    /// 只用于调节校验频率，判错也不致命（最坏是频率不合适）。
    /// </para>
    /// </summary>
    private static bool IsForegroundFullscreen(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            if (!NativeMethods.GetWindowRect(hwnd, out var r)) return false;
            var screenW = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSCREEN);
            var screenH = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSCREEN);
            if (screenW <= 0 || screenH <= 0) return false;
            // 允许 2px 误差（部分全屏窗口会略微外扩）
            return r.Left <= 2 && r.Top <= 2
                && r.Right >= screenW - 2 && r.Bottom >= screenH - 2;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 「常用工具」浮窗的置顶开关变了 → 让校验循环重新决定要不要跑。
    ///
    /// <para>
    /// 之前校验表只在侧边栏可见时才启动；现在浮窗开了置顶也需要它守，
    /// 所以浮窗那边改完要来这里提一句，否则表可能停着、浮窗被压下去没人补。
    /// </para>
    /// </summary>
    public static void NotifyPaletteTopmostChanged()
    {
        try
        {
            var needed = _pool.Values.Any(w => w._visible) || ToolPaletteWindow.VisibleTopmostHwnd != IntPtr.Zero;
            if (!needed) { _topmostWatch?.Stop(); return; }

            if (_topmostWatch is null) ApplyTopmostSetting();
            else if (!_topmostWatch.IsEnabled) _topmostWatch.Start();

            BringToFront();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "同步浮窗置顶", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>把当前可见的侧边栏抬到最前；仅改层级、不激活、不挪位置。</summary>
    public static void BringToFront()
    {
        foreach (var w in _pool.Values)
        {
            if (!w._visible) continue;
            var hwnd = w.Hwnd();
            if (hwnd == IntPtr.Zero) continue;
            NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }

    private void SnapToSetting()
    {
        StopSlide();                                      // 尺寸/位置要重算：滑入半路就先停，别两条路一起挪窗口
        ApplyEdgeLayout();
        ApplySize();
        MoveToEdge();
    }

    /// <summary>
    /// 「收起时离屏幕边缘」改了：只要**重新落位**，不用重建按钮 ——
    /// 按钮的行列结构一点没变，走 <see cref="ApplySetting"/> 那条重建的路反而会把边条当前状态打断。
    ///
    /// 展开态不吃这个值（展开面板跟屏幕边的间距固定是 <see cref="ExpandedGapDip"/>），
    ///    所以展开着的边条调完看不出变化，收起后才看得出来。
    /// </summary>
    public static void ApplyCollapsedGap()
    {
        foreach (var w in _pool.Values)
        {
            try { w.SnapToSetting(); }
            catch (Exception __ex) { AppLog.Catch("ui", "ToolSidebarWindow.Topmost", __ex, LogLevel.Debug); }
        }
    }

    /// <summary>
    /// 「展开面板高度」占比改了：重新量一遍尺寸再贴边，**不重建按钮**。
    ///
    /// 走 <c>SnapToSetting</c> 那条轻路（= 算布局 + 改尺寸 + 重新贴边），不要用
    ///    <c>ApplySetting</c> —— 那是整条重建（拆按钮、重排、重新显示），只为改个高度不值当，
    ///    而且滑块是**拖动时连续触发**的，重建会一路闪。
    /// 只有展开着的实例才看得出变化；收起态的抓手尺寸与这个值无关。
    /// </summary>
    public static void ApplyHeightRatio()
    {
        foreach (var w in _pool.Values)
        {
            try
            {
                if (!w._expanded) continue;
                w.SnapToSetting();
            }
            catch (Exception __ex) { AppLog.Catch("ui", "ToolSidebarWindow.Topmost", __ex, LogLevel.Debug); }
        }
    }
}
