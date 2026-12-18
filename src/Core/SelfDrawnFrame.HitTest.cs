using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop.Core;

public sealed partial class SelfDrawnFrame
{
    /// <summary>上一次 WM_NCCALCSIZE 时是否是最大化状态（-1 = 还没记录过）。只用来抑制重复日志。</summary>
    private int _lastNcMaximized = -1;

    /// <summary>
    /// 最大化时把客户区矩形改成显示器工作区。
    ///
    /// <para>
    /// 为什么必须做：窗口最大化时系统给的矩形是「工作区 + 一圈不可见边框」
    /// （Win7 上是为了那圈看得见的边框、Win10/11 上是为了 Aero Snap 的拖拽热区）。
    /// 我们返回 0 之后客户区就等于那个矩形，于是内容比工作区大一圈 ——
    /// 任务栏被盖住、右/下边缘的内容被切掉。
    /// </para>
    /// </summary>
    private void ConfineMaximizedToWorkArea(IntPtr hWnd, IntPtr lParam)
    {
        try
        {
            var zoomed = NativeMethods.IsZoomed(hWnd);

            // 状态切换时记一条 —— 真机上"最大化后内容盖住任务栏"就靠它定位：
            // 日志里 zoomed 若是 False，说明这个判据在该系统上不可靠，得换判据。
            if (_lastNcMaximized != (zoomed ? 1 : 0))
            {
                _lastNcMaximized = zoomed ? 1 : 0;
                PortLog.Step("NCCALCSIZE: 最大化状态=" + (zoomed ? "是（客户区修正为显示器工作区）" : "否"));
            }

            if (!zoomed) return;

            var mon = NativeMethodsEx.MonitorFromWindow(hWnd, NativeMethodsEx.MONITOR_DEFAULTTONEAREST);
            if (mon == IntPtr.Zero) return;

            var mi = new NativeMethodsEx.MONITORINFO
            {
                cbSize = Marshal.SizeOf<NativeMethodsEx.MONITORINFO>()
            };
            if (!NativeMethodsEx.GetMonitorInfo(mon, ref mi)) return;

            // rgrc[0]（本次要算的客户区矩形）就在 lParam 的头 16 字节：left/top/right/bottom
            Marshal.WriteInt32(lParam, 0, mi.rcWork.Left);
            Marshal.WriteInt32(lParam, 4, mi.rcWork.Top);
            Marshal.WriteInt32(lParam, 8, mi.rcWork.Right);
            Marshal.WriteInt32(lParam, 12, mi.rcWork.Bottom);
        }
        catch
        {
            // 拿不到显示器信息就维持原样：顶多多溢出十几像素，不影响可用性
        }
    }

    private IntPtr OnHitTest(IntPtr hWnd, IntPtr lParam, ref bool handled)
    {
        if (!NativeMethods.GetWindowRect(hWnd, out var wr))
        {
            // 矩形都拿不到就别瞎猜，交回默认路径
            return IntPtr.Zero;
        }

        // WM_NCHITTEST 的 lParam 是**屏幕坐标**，高低 16 位各一个有符号短整型
        var sx = unchecked((short)(long)lParam);
        var sy = unchecked((short)(((long)lParam >> 16) & 0xFFFF));

        var x = sx - wr.Left;      // 转成窗口内坐标（物理像素）
        var y = sy - wr.Top;

        var scale = _window.RenderScaling;
        if (scale <= 0) scale = 1;

        var w = wr.Width;
        var h = wr.Height;

        // ── ⓪ 交互控件（三大金刚 / 返回 / 主题切换）优先于一切 ──
        // ⚠️ 2026-10-03（用户第 16 轮「最小化/最大化/关闭有时候点了没反应」）：
        //    这一条以前排在**缩放带之后**，而三大金刚是贴着窗口右缘的 ——
        //    ResizeBorder=6dip 的缩放带正好盖住关闭键最右边那一条，
        //    用户按 Windows 的习惯点右上角**最角落**，落点就在缩放带上 → 变成"拖窗口大小"，
        //    表现出来就是"点了没反应"（而且光标会变成缩放箭头）。
        //    真 Windows 的标题栏按钮也是这个优先级：角落属于关闭键，不属于缩放边。
        //
        // ⚠️⚠️ 2026-10-04（用户第 17 轮「关闭按钮出现原生的问题还没解决」）——**真根因在这里**：
        //    原来这一行写的是 `return IntPtr.Zero;`，而**没有把 handled 置 true**。
        //    Avalonia 的钩子在 handled=false 时不会截断这次消息，它自己又不处理 WM_NCHITTEST，
        //    于是下一步落到 DefWindowProc —— 那个函数**看不到我们"客户区为 0"的声明**，
        //    仍按 WS_CAPTION 的老格子算：鼠标悬在右上角就回 HTCLOSE / HTMAXBUTTON。
        //    系统拿到这个命中码，就认为"这里有一个原生按钮"，于是 DWM/主题引擎在那儿
        //    画出一个小 ×（就是用户看到的"两个关闭按钮叠在一起"），并且弹"关闭"提示。
        //    （注释过去写"让 DefWindowProc 报它默认的 HTCLIENT"——那个假设本身是错的。）
        //    现在显式返回 HTCLIENT 并置 handled=true：系统认定那里是普通客户区，
        //    既不画原生按钮，Avalonia 也照常收到点击。
        if (IsInteractive(x, y, scale)) return Hit(NativeMethodsEx.HTCLIENT, ref handled);

        // ── ⓪′ 再听系统的：只照传缩放类 / 中性命中 ──
        // ⚠️ 这一层以前排在**最前面**（`if (sys != HTCLIENT) return sys;`），
        //    Win7 路线保留了 WS_CAPTION，DefWindowProc 按系统 caption 高度（96dpi 下
        //    大致 y ∈ [4,27]）算命中，与 WM_NCCALCSIZE 声明的 0 像素非客户区无关。
        //    于是 48dip 标题栏里凡是落在上半部的按钮，点下去都被系统当成拖窗口，
        //    上面的 ⓪ 判定等于永远执行不到。现在 ⓪ 提前，且这里只放行缩放类命中。
        var sys = NativeMethodsShell.DefWindowProc(hWnd, NativeMethodsEx.WM_NCHITTEST, IntPtr.Zero, lParam);
        var code = sys.ToInt32();
        var stale = false;
        if (code != NativeMethodsEx.HTCLIENT)
        {
            if (NativeMethodsEx.IsPassthroughHit(code))
            {
                handled = true;
                return sys;
            }

            stale = true;   // 陈旧命中：落在自绘逻辑之外的区域时必须显式声明 HTCLIENT
            switch (code)
            {
                // HTCAPTION 每次鼠标经过标题栏都会命中，不记日志（会刷屏）。
                case NativeMethods.HTCAPTION:
                    break;
                case NativeMethodsEx.HTSYSMENU:
                case NativeMethodsEx.HTMINBUTTON:
                case NativeMethodsEx.HTMAXBUTTON:
                case NativeMethodsEx.HTCLOSE:
                case NativeMethodsEx.HTHELP:
                    // 节流日志：真机「金刚点了没反应 / 原生小按钮复发」取证。
                    // 注意 HTSYSMENU 是 3；旧代码写成 13 其实是 HTTOPLEFT（缩放带），
                    // 既漏了系统菜单，又把左上角缩放命中误记成按钮命中。
                    LogInterceptedButtonHit(hWnd, code, lParam);
                    break;
            }
        }

        // ── ① 四周边缘 → 交给系统的缩放循环（最大化时系统本来也不让拖，就别报）──
        if (ResizeEnabled && !IsMaximized(hWnd))
        {
            var b = (int)Math.Round(ResizeBorder * scale);
            if (b < 1) b = 1;

            var onLeft = x < b;
            var onRight = x >= w - b;
            var onTop = y < b;
            var onBottom = y >= h - b;

            if (onTop && onLeft) return Hit(NativeMethodsEx.HTTOPLEFT, ref handled);
            if (onTop && onRight) return Hit(NativeMethodsEx.HTTOPRIGHT, ref handled);
            if (onBottom && onLeft) return Hit(NativeMethodsEx.HTBOTTOMLEFT, ref handled);
            if (onBottom && onRight) return Hit(NativeMethodsEx.HTBOTTOMRIGHT, ref handled);
            if (onLeft) return Hit(NativeMethodsEx.HTLEFT, ref handled);
            if (onRight) return Hit(NativeMethodsEx.HTRIGHT, ref handled);
            if (onTop) return Hit(NativeMethodsEx.HTTOP, ref handled);
            if (onBottom) return Hit(NativeMethodsEx.HTBOTTOM, ref handled);
        }

        // ── ② 标题栏 → 交给系统的拖动循环 ──
        // 这一条是"自绘标题栏还保留原生手感"的全部秘密：返回 HTCAPTION 之后，
        // 拖到屏幕边缘吸附半屏、拖到顶部最大化、双击最大化、右键弹系统菜单，
        // 全部由系统按它自己的规则处理，不需要我们写一行代码。
        var titlePx = (int)Math.Round(TitleBarHeight * scale);
        if (y < titlePx && !IsInteractive(x, y, scale))
        {
            return Hit(NativeMethods.HTCAPTION, ref handled);
        }

        // 其余都算客户区。若这一下是刚拦下的陈旧命中，必须显式返回 HTCLIENT 并置
        // handled=true：沿用 `return IntPtr.Zero` 时 Avalonia 的默认路径会再问一次
        // DefWindowProc，把 HTCAPTION / HTCLOSE 原样带回来（等于没拦）。
        return stale ? Hit(NativeMethodsEx.HTCLIENT, ref handled) : IntPtr.Zero;
    }

    private static IntPtr Hit(int value, ref bool handled)
    {
        handled = true;
        return new IntPtr(value);
    }

    /// <summary>上一次「系统报原生按钮命中」日志的时间（TickCount64，ms）。500ms 节流防刷屏。</summary>
    private static long _lastButtonHitLogMs;

    /// <summary>真机取证：系统在什么坐标把自绘按钮区当成原生标题栏按钮（第 14 轮「金刚没反应/原生小按钮」）。</summary>
    private static void LogInterceptedButtonHit(IntPtr hWnd, int code, IntPtr lParam)
    {
        try
        {
            var now = Environment.TickCount64;
            if (now - _lastButtonHitLogMs < 500) return;
            _lastButtonHitLogMs = now;

            var sx = unchecked((short)(long)lParam);
            var sy = unchecked((short)(((long)lParam >> 16) & 0xFFFF));
            PortLog.Step($"NCHITTEST: 系统报原生按钮命中 code={code} 屏幕=({sx},{sy}) —— 已拦下交给自绘逻辑");
        }
        catch
        {
            // 日志失败不影响命中
        }
    }

    private bool IsMaximized(IntPtr hWnd)
    {
        try
        {
            return _window.WindowState == WindowState.Maximized || NativeMethods.IsZoomed(hWnd);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>鼠标是不是落在标题栏的交互控件上（按钮等）。命中就让它走 HTCLIENT，Avalonia 才收得到点击。</summary>
    private bool IsInteractive(int x, int y, double scale)
    {
        if (InteractiveRegions is null) return false;

        try
        {
            foreach (var r in InteractiveRegions())
            {
                if (r.Width <= 0 || r.Height <= 0) continue;

                var left = r.X * scale;
                var top = r.Y * scale;
                var right = left + r.Width * scale;
                var bottom = top + r.Height * scale;

                // 往外放宽 4px：让按钮贴边的那几个像素也好点，不至于被当成拖动/缩放
                if (x >= left - 4 && x <= right + 4 && y >= top - 4 && y <= bottom + 4)
                    return true;
            }
        }
        catch
        {
            // 控件树正在重建时可能取不到坐标 —— 当"不是交互区"处理即可
        }

        return false;
    }
}
