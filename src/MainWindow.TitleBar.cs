using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop;

/// <summary>
/// <see cref="MainWindow"/> 的**标题栏与无边框**：扩展标题栏（Win10+）与
/// 自绘框架（Win7）两条路线，以及标题栏区域的命中测试。
///
/// <para>
/// 从 2760 行主文件拆出的第二块（2026-12-11）。这块是**双平台分叉**的集中地：
/// <c>UseExtendedTitleBar</c> 为真走系统扩展标题栏，为假走 <see cref="SelfDrawnFrame"/> 自绘。
/// 两条路线的圆角、拖拽、按钮命中都各有一套，改动时务必两边都过一遍 ——
/// 只在 Win10 上验证过的改动，到 Win7 教室机上往往就是「窗口拖不动」或「按钮点不到」。
/// </para>
///
/// <para>
/// ⚠️ <c>ApplyWindowRounding</c> 必须在窗口装饰定下来**之后**调（那一步会把圆角偏好按回 Default），
/// 顺序在 <c>ConfigureTitleBar</c> 里已经排好，别调换。
/// </para>
public sealed partial class MainWindow
{
    /// <summary>自绘窗口框架（只在 Win7 路线上非 null；见 <see cref="AttachSelfDrawnFrame"/>）。</summary>
    private SelfDrawnFrame? _frame;

    private void ConfigureTitleBar()
    {
        if (!UseExtendedTitleBar)
        {
            AttachSelfDrawnFrame();
            ApplyWindowRounding();   // ⚠️ 必须在窗口装饰定下来之后（那一步会把圆角偏好按回 Default）
            return;
        }

        try
        {
            ExtendClientAreaToDecorationsHint = true;
            // 注意：左侧属性名与右侧类型同名，必须全限定类型，否则被实例属性遮蔽（CS0176）
            ExtendClientAreaChromeHints = Avalonia.Platform.ExtendClientAreaChromeHints.PreferSystemChrome;
            ExtendClientAreaTitleBarHeightHint = ShellConfig.TitleBarHeight;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("chrome", "定制主窗标题栏（保持系统默认）", ex, Core.LogLevel.Debug);
        }

        ApplyWindowRounding();   // ⚠️ 必须在扩展客户区之后 —— 那一步会把圆角偏好按回 Default(直角)
        AttachCaptionHitTest();  // 扩展客户区不会自动给出 HTCAPTION，标题栏拖动得自己补
    }

    /// <summary>
    /// 标题栏右侧留给**系统绘制的三大金刚**的宽度（dip）。
    /// 与 ShellPage 里 <c>TitleBarActions</c> 的右边距（<c>Margin="0,0,170,0"</c>）同值 ——
    /// 改一处必须改两处，否则要么点按钮变成拖窗口，要么按钮左边多出一条拖不动的死区。
    /// </summary>
    private const double SystemCaptionZoneWidth = 170;

    /// <summary>
    /// Windows 10/11（扩展客户区路线）的标题栏命中测试。
    ///
    /// <para>
    /// ⚠️（用户报告「Win10 以上拖不动窗口，Win7 可以」）两条路线的拖动能力原来并不一致。
    ///    Win7 的 <see cref="Core.SelfDrawnFrame"/> 会把标题栏报成 <c>HTCAPTION</c>，系统自己去跑移动循环；
    ///    Win10/11 走 Avalonia 的扩展客户区，而 Avalonia 不处理 <c>WM_NCHITTEST</c>
    ///    （实测整条标题栏一律 <c>HTCLIENT=1</c>，只有四周缩放带是 HTLEFT/…），
    ///    于是**没有任何地方产生 HTCAPTION** —— 鼠标压在标题栏上拖，系统根本不会进入移动循环。
    /// </para>
    ///
    /// <para>
    /// 这一层补的正是它：先让 DefWindowProc 算（缩放边照旧），它报 HTCLIENT 时才在
    /// 「标题栏高度内、且不在交互控件 / 系统三大金刚上」报 HTCAPTION。
    /// 报了之后拖动、拖到顶部最大化、贴边吸附、双击最大化由系统提供，与 Win7 那条路线同一套机制。
    /// </para>
    /// </summary>
    private void AttachCaptionHitTest()
    {
        try
        {
            if (PlatformImpl is null)
            {
                // 构造期平台实现还没建：等窗口真正显示出来再补挂（只补这一次）
                Opened += (_, _) =>
                {
                    try { AttachCaptionHitTest(); }
                    catch (Exception ex) { Core.AppLog.Catch("chrome", "挂载标题栏命中测试", ex, Core.LogLevel.Debug); }
                };
                return;
            }

            var implName = PlatformImpl.GetType().FullName ?? "";
            if (implName.IndexOf("Win32", StringComparison.Ordinal) < 0)
            {
                Platform.PortLog.Step("MainWindow: 非 Win32 后端，跳过标题栏命中测试（" + implName + "）");
                return;
            }

            Win32Properties.AddWndProcHookCallback(this, OnCaptionHitTest);
            Platform.PortLog.Step("MainWindow: 已接管标题栏命中测试（HTCAPTION，右侧 " +
                                  SystemCaptionZoneWidth + "dip 系统按钮区除外）");
        }
        catch (Exception ex)
        {
            // 挂不上不影响其它功能：最坏就是标题栏拖不动（和修复前一样）
            Core.AppLog.Catch("chrome", "挂载标题栏命中测试", ex, Core.LogLevel.Debug);
            Platform.PortLog.Step("MainWindow: 标题栏命中测试挂载失败 - " + ex.Message);
        }
    }

    private IntPtr OnCaptionHitTest(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != NativeMethods.WM_NCHITTEST) return IntPtr.Zero;

        if (!NativeMethods.GetWindowRect(hWnd, out var wr)) return IntPtr.Zero;

        // lParam 是屏幕坐标，高低 16 位各一个有符号 short
        var sx = unchecked((short)(long)lParam);
        var sy = unchecked((short)(((long)lParam >> 16) & 0xFFFF));
        var x = sx - wr.Left;
        var y = sy - wr.Top;

        var scale = RenderScaling;
        if (scale <= 0) scale = 1;

        var titlePx = (int)Math.Round(ShellConfig.TitleBarHeight * scale);
        var sysZonePx = (int)Math.Round(SystemCaptionZoneWidth * scale);

        // ── ⓪ 交互控件优先于一切，且必须排在 DefWindowProc 之前 ──
        // ⚠️ 老写法是「先问 DefWindowProc，非 HTCLIENT 一律 handled=true; return sys」。
        //    注释里「实测整条标题栏一律 HTCLIENT」只是开发机（Win11 + 默认主题）的结论：
        //    Win10 1809 / 21H2、经典配色下 DefWindowProc 仍按 WS_CAPTION 老格子报
        //    HTCAPTION / HTMINBUTTON / HTMAXBUTTON / HTCLOSE，于是下面这段控件判定
        //    根本执行不到 —— 搜索框、主题键、返回键点不动，点一下反而去拖窗口。
        //    与 Win7 的 SelfDrawnFrame 同源，两条路线必须一起按「控件优先」处理。
        // 三大金刚区（右侧 sysZonePx）由应用自绘，也要显式声明 HTCLIENT，
        // 不能 handled=false 放回去，否则 DWM 会在那个位置画出原生按钮。
        if (y >= 0 && y < titlePx && x < wr.Width - sysZonePx &&
            IsOverTitleBarControl(x / scale, y / scale))
        {
            return CaptionHitClient(ref handled);
        }

        // ── ① 再听系统的：只照传缩放类 / 中性命中 ──
        var sys = NativeMethodsShell.DefWindowProc(hWnd, NativeMethods.WM_NCHITTEST, IntPtr.Zero, lParam);
        var code = sys.ToInt32();
        if (code != NativeMethodsEx.HTCLIENT && NativeMethodsEx.IsPassthroughHit(code))
        {
            handled = true;
            return sys;
        }

        // 被拦下的陈旧命中：后面凡是「不归我们管」的分支都必须显式返回 HTCLIENT。
        // 若沿用原来的 `return IntPtr.Zero`（handled=false），Avalonia 的默认路径会
        // 再问一次 DefWindowProc，把刚拦下的 HTCAPTION / HTCLOSE 原样带回来。
        var stale = code != NativeMethodsEx.HTCLIENT;

        if (y < 0 || y >= titlePx) return stale ? CaptionHitClient(ref handled) : IntPtr.Zero;
        if (x >= wr.Width - sysZonePx) return stale ? CaptionHitClient(ref handled) : IntPtr.Zero;

        // 顶边留给缩放：扩展客户区之后 DefWindowProc 不再上报顶部缩放带（实测顶端整条报 HTCLIENT），
        // 不补的话顶边既拖不动大小、又变成拖窗口 —— 与原生窗口（顶 10px 报 HTTOP）不一致。
        // 与 Win7 路线一致：缩放带宽度 6dip，且排在交互控件之后（控件优先）。
        var bandPx = (int)Math.Round(6 * scale);
        if (bandPx < 1) bandPx = 1;
        if (y < bandPx)
        {
            handled = true;
            if (x < bandPx) return new IntPtr(NativeMethodsEx.HTTOPLEFT);
            if (x >= wr.Width - bandPx) return new IntPtr(NativeMethodsEx.HTTOPRIGHT);
            return new IntPtr(NativeMethodsEx.HTTOP);
        }

        // ② 标题栏空白处照旧交给系统的拖动循环（吸附 / 双击最大化 / 右键菜单）。
        //    即便 DefWindowProc 在这里报的是 HTCAPTION，也不照传：由我们按 48dip 的
        //    实际标题栏高度重新确认，避免旧 caption 高度把下半截按钮区也算成拖动区。
        handled = true;
        return new IntPtr(NativeMethods.HTCAPTION);
    }

    /// <summary>显式声明「这里是普通客户区」，阻止系统 / DWM 按旧样式画原生标题栏按钮。</summary>
    private static IntPtr CaptionHitClient(ref bool handled)
    {
        handled = true;
        return new IntPtr(NativeMethodsEx.HTCLIENT);
    }

    private bool IsOverTitleBarControl(double xDip, double yDip)
    {
        try
        {
            var pt = new Point(xDip, yDip);
            foreach (var r in TitleBarInteractiveRegions())
            {
                if (r.Width > 0 && r.Height > 0 && r.Contains(pt)) return true;
            }
        }
        catch
        {
            // 控件树正在重建时取不到坐标：按"不在控件上"处理，最坏是这一下拖动了窗口
        }
        return false;
    }

    /// <summary>
    /// Win7 路线：自己接管窗口的非客户区 —— 原生标题栏/边框不再绘制，
    /// 应用内那条 48px 标题栏成为真正的窗口顶边，但**系统缩放与吸附原样保留**。
    ///
    /// ⚠️ 为什么可以放心大胆地挂：这条路**完全没有碰窗口样式**。万一挂载失败（后端异常等），
    ///    窗口就是一个普普通通带原生标题栏的窗口 —— 退回原生样式是「完整可用」的，
    ///    不会出现"既没有原生按钮、又没有自绘按钮"的空窗（这正是原注释担心的那种情况）。
    /// </summary>
    private void AttachSelfDrawnFrame()
    {
        try
        {
            ExtendClientAreaToDecorationsHint = false;

            _frame = SelfDrawnFrame.Attach(this);
            _frame.ResizeBorder = 6;                              // 四周 6dip 的可拖拽缩放带
            _frame.TitleBarHeight = ShellConfig.TitleBarHeight;   // 48dip 以内返回 HTCAPTION
            _frame.InteractiveRegions = TitleBarInteractiveRegions;

            // 缩放时"新暴露的那条带"要填成页面底色 —— Avalonia 的窗口类背景刷是 NULL（实测），
            // 不填就会留上一帧的残影，在无 DWM 合成的机器上看着就像"原生边框又冒出来了"。
            // 颜色每次擦的时候现取，换主题自动生效。
            _frame.EraseColorProvider = SelfDrawnFrame.EraseColorFrom(RootGrid);

            // 拖拽缩放结束（鼠标松开）→ 把拖拽期间攒下的重活一次做完，界面立刻收敛到正确状态。
            // 这就是"拖起来顺滑、松手后图标/网页落点立刻对齐"的来源。
            _frame.SizeMoveFinished += (_, _) =>
            {
                if (_heavyGeometryPending) RunHeavyGeometryWork();
            };

            // 系统不再提供三大金刚了，改由应用内标题栏自己画
            NativeShell.UseSelfDrawnCaption();

            Platform.PortLog.Step("MainWindow: 已接管非客户区（自绘标题栏 48dip，系统缩放/吸附保留）");
        }
        catch (Exception ex)
        {
            _frame = null;
            Core.AppLog.Catch("window", "挂载主窗自绘框架（已退回原生标题栏）", ex, Core.LogLevel.Debug);
            Platform.PortLog.Step("MainWindow: 自绘窗口框架挂载失败，退回原生标题栏 - " + ex.Message);
        }
    }

    /// <summary>
    /// 标题栏里「点了不该拖动窗口」的区域（dip，窗口坐标）。
    /// <see cref="SelfDrawnFrame"/> 用它把按钮从 HTCAPTION 区域里挖出来 ——
    /// 不挖的话，点主题切换键/最小化键会被系统当成拖窗口，点击直接丢失。
    /// </summary>
    private IReadOnlyList<Rect> TitleBarInteractiveRegions()
    {
        var list = new List<Rect>(4);

        foreach (var control in NativeShell.CaptionInteractiveControls)
        {
            try
            {
                if (!control.IsVisible || control.Bounds.Width <= 0 || control.Bounds.Height <= 0) continue;

                var origin = control.TranslatePoint(new Point(0, 0), this);
                if (origin is null) continue;

                list.Add(new Rect(origin.Value.X, origin.Value.Y,
                                  control.Bounds.Width, control.Bounds.Height));
            }
            catch
            {
                // 控件树正在重建时可能取不到坐标：跳过这一个就行，顶多那一下点不动
            }
        }

        return list;
    }

    /// <summary>
    /// 主窗口四角圆角（Win 11 原生观感）。
    ///
    /// 为什么得手动兜：一旦扩展进标题栏，窗口圆角偏好就留在 Default —— 实测 Win 11 上就是**直角**，
    /// 和系统别处的窗口并排看很出戏。显式写 ROUND 即可复原（见 WindowChrome.SetRounded 的实测记录）。
    ///
    /// ⚠️ 最大化时反而要写 DONOTROUND：贴边的窗口不该削角，万一某个版本认了 ROUND，
    ///    屏幕四角就会露出底下的桌面 —— 全屏时钟当初踩的就是这个坑。
    /// </summary>
    private void ApplyWindowRounding()
    {
        try
        {
            var hwnd = TryGetHwnd();
            if (hwnd == IntPtr.Zero) return;
            WindowChrome.SetRounded(hwnd, WindowState != WindowState.Maximized);
        }
        catch (Exception __ex) { AppLog.Catch("app", "MainWindow.TitleBar", __ex, LogLevel.Debug); }
    }
}
