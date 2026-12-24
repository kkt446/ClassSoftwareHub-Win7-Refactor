using System;
using Avalonia;
using ClassSoftwareHub.Desktop.Platform;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// <see cref="ToolSidebarWindow"/> 的**窗口原语**：Win32 定位/改尺寸/取实际矩形。
///
/// <para>
/// 从 4480 行的主文件里拆出来的第一块（2026-12-11）。选它开刀的理由：
/// 这一块是**纯平台操作**，不碰任何 UI 状态、不读设置、不建控件 ——
/// 搬出去零风险，却让主文件少一层「像素/DPI/SetWindowPos 细节」的干扰。
/// </para>
///
/// <para>
/// ⚠️ 为什么用 partial 而不是独立类：这些方法要访问 <c>Position</c> / <c>ClientSize</c> /
/// <c>RenderScaling</c> / <c>Screens</c> 这些**窗口实例成员**。抽成独立类就得把窗口传进去，
/// 调用点全要改（几十处），收益却一样 —— partial 只挪代码、不动签名，是最小代价的拆法。
/// </para>
///
/// <para>
/// ⚠️ <c>Hwnd()</c> 依赖 <see cref="Backdrop.TryGetHwnd"/>，失败时返回 Zero，
/// 各方法都有 Avalonia 属性兜底分支（<c>Position</c> / <c>ClientSize</c>）——
/// 那条路径在窗口还没真正创建时会被走到，**不要删**。
/// </para>
/// </summary>
public sealed partial class ToolSidebarWindow
{
    // ── Win32 窗口操作（原版 AppWindow 的等价物；无边框窗口外框 = 客户区）──

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOREDRAW = 0x0008;
    private const uint SWP_NOACTIVATE = 0x0010;

    private IntPtr Hwnd() => Backdrop.TryGetHwnd(this);

    private void MoveWin(PixelPoint p) => MoveWin(Hwnd(), p);

    /// <summary>
    /// 动画里每帧都用它：句柄开头取一次，别每帧再走一遍平台查询。
    /// <paramref name="noRedraw"/> 只给滑动中间帧 —— 一次性的落位**必须**让它重画，
    /// 否则 Win7（靠 WM_PAINT 出图）挪完那一下会停在旧像素上。
    /// </summary>
    private void MoveWin(IntPtr hwnd, PixelPoint p, bool noRedraw = false)
    {
        if (hwnd == IntPtr.Zero) { Position = p; return; }
        var flags = SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE;
        if (noRedraw) flags |= SWP_NOREDRAW;
        _ = NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, p.X, p.Y, 0, 0, flags);
    }

    private void ResizeWin(int w, int h)
    {
        var hwnd = Hwnd();
        if (hwnd == IntPtr.Zero) { ClientSize = new Size(w / Scale(), h / Scale()); return; }
        _ = NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, w, h, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    private void MoveResizeWin(PixelPoint p, int w, int h)
    {
        var hwnd = Hwnd();
        if (hwnd == IntPtr.Zero) { Position = p; ClientSize = new Size(w / Scale(), h / Scale()); return; }
        _ = NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, p.X, p.Y, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    private PixelPoint WinPos()
    {
        try
        {
            var hwnd = Hwnd();
            if (hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(hwnd, out var r))
                return new PixelPoint(r.Left, r.Top);
        }
        catch (Exception __ex) { AppLog.Catch("ui", "ToolSidebarWindow.Native", __ex, LogLevel.Debug); }
        return Position;
    }

    private PixelSize WinSizePx()
    {
        try
        {
            var hwnd = Hwnd();
            if (hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(hwnd, out var r))
                return new PixelSize(r.Width, r.Height);
        }
        catch (Exception __ex) { AppLog.Catch("ui", "ToolSidebarWindow.Native", __ex, LogLevel.Debug); }
        return new PixelSize((int)Math.Round(ClientSize.Width * Scale()), (int)Math.Round(ClientSize.Height * Scale()));
    }

    /// <summary>主显示器工作区（物理像素）= 原版 DisplayArea.Primary.WorkArea。
    /// ⚠️ Avalonia 的 Screens 挂在窗口实例上（原版 DisplayArea 是静态 API），所以这里只能做成实例方法。</summary>
    private PixelRect WorkAreaRect()
    {
        try
        {
            return Screens.Primary?.WorkingArea ?? new PixelRect(0, 0, 1920, 1040);
        }
        catch
        {
            // 屏幕枚举不可用（极少见）：给个常见桌面大小的兜底，别让定位计算崩掉
            return new PixelRect(0, 0, 1920, 1040);
        }
    }
}
