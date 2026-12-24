using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Platform;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Core;

public sealed partial class SelfDrawnFrame
{
    // ============================================================
    // WndProc
    // ============================================================

    private IntPtr OnWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (Suspended) return IntPtr.Zero;

        // 窗口类样式只剥一次 —— 它影响的是整个类，每次消息都查一遍纯属浪费。
        if (!_classStyleStripped)
        {
            _classStyleStripped = true;
            StripFullWindowErase(hWnd);
            DisableDwmNonClientRendering(hWnd);
        }

        switch (msg)
        {
            case NativeMethodsEx.WM_NCCALCSIZE:
                // wParam == FALSE（0）是"给定窗口矩形算客户区"的老式调用，交给系统。
                // 只有 wParam == TRUE（1）这次才是我们要接管的。
                if (wParam == IntPtr.Zero) return IntPtr.Zero;

                ConfineMaximizedToWorkArea(hWnd, lParam);
                handled = true;
                return IntPtr.Zero;      // ← 客户区 = 传进来的窗口矩形（即整窗铺满）

            case NativeMethodsEx.WM_NCHITTEST:
                return OnHitTest(hWnd, lParam, ref handled);

            // ── 拖拽缩放进行中：只做最省的事，重活等 WM_EXITSIZEMOVE ──
            // 不接管这两条消息（系统还要靠它跑模态循环），只是记个状态给应用层用。
            case NativeMethodsEx.WM_ENTERSIZEMOVE:
                InSizeMove = true;
                _sizeAtEnter = CurrentSize(hWnd);      // 记下进入时的尺寸（用来分辨"缩放"还是"纯移动"）
                break;

            case NativeMethodsEx.WM_EXITSIZEMOVE:
                InSizeMove = false;
                try { SizeMoveFinished?.Invoke(this, EventArgs.Empty); } catch (Exception __ex) { AppLog.Catch("core", "SelfDrawnFrame.WndProc", __ex, LogLevel.Debug); }

                // ⚠️ 2026-10-03（用户第 16 轮「常用工具窗口会时不时出现黑边」）：
                //    调完大小补一次整窗重画。窗口类的 CS_HREDRAW|CS_VREDRAW 被我们剥掉了
                //    （缩放时不再整窗重画，也正因如此"新暴露的那块"没人管），
                //    在没有 DWM 合成的 Win7 上就表现为窗口边上一圈黑 —— 见 OnEraseBackground。
                //
                // ⚠️⚠️ 2026-10-04（用户第 17 轮「拖动位置是会有残影」）：但**只有尺寸真变过才补**。
                //    这一条原来是无条件执行的，而 WM_EXITSIZEMOVE 在"只拖动位置、不改大小"时
                //    同样会来 —— 于是每次拖完窗口，整个客户区先被填成底色、再等 Avalonia 重画，
                //    中间那一帧就是用户看到的**残影/闪一下**。
                //    缩放场景仍然需要它（那正是黑边的来源，不能一起删掉），所以按尺寸是否变化分流。
                if (CurrentSize(hWnd) != _sizeAtEnter)
                {
                    RequestFullRepaint(hWnd, "尺寸调整结束");
                }
                else
                {
                    PortLog.Step("拖动结束: 尺寸没变（纯移动）→ 不整窗补画，避免残影");
                }
                break;

            case NativeMethodsEx.WM_SIZE:
                // 系统模态缩放循环里每帧都会来一次，别整窗重画（会闪）；非拖动的尺寸变化
                // （程序化改尺寸、最大化/还原）结束不了 WM_EXITSIZEMOVE，就从这里补。
                if (!InSizeMove) RequestFullRepaint(hWnd, "窗口尺寸变化");
                break;

            // ── 主题 / 合成状态变化：DWM 与主题引擎会借机重读非客户区策略 ──
            // 2026-10-03（用户第 16 轮「还是偶尔冒出原生小按钮」）：这两个时机各重申一次。
            // ⚠️ 2026-11-07 收敛：DisableDwmNonClientRendering 已按窗口幂等（只设一次），
            //    这里显式清标志让策略在主题/合成切换后重申一次，既消除"设一次后 DWM 重置就没人管"
            //    的回归风险，又不回到 WM_NCACTIVATE 每帧都设的日志刷屏老路。
            case NativeMethodsEx.WM_THEMECHANGED:
            case NativeMethodsEx.WM_DWMCOMPOSITIONCHANGED:
                _dwmPolicyApplied = false;
                DisableDwmNonClientRendering(hWnd);
                break;

            // ── 非客户区绘制的抑制 ──────────────────────────────────────
            // 2026-10-02 追加。光靠 WM_NCCALCSIZE 返回 0，在 DWM 合成开着的 Win10/11 上
            // 已经足够；但**关了 DWM 合成的 Win7 经典主题**下，系统会在缩放过程中用主题引擎
            // 补画那圈边框 —— 现象就是"拖动边缘改大小时，原生边框又冒出来一条"。
            // 这几条把"画非客户区"的请求全部回绝，主题引擎就没有下手的地方了。
            case NativeMethodsEx.WM_NCPAINT:
            case NativeMethodsEx.WM_NCUAHDRAWCAPTION:
            case NativeMethodsEx.WM_NCUAHDRAWFRAME:
                handled = true;
                return IntPtr.Zero;

            case NativeMethodsEx.WM_NCACTIVATE:
                // 返回 TRUE = "非客户区我已经处理过了"，阻止 DefWindowProc 顺手重画边框。
                // 我们整条标题栏都是应用内画的，系统那圈本来就没内容可画。
                // ⚠️ 2026-10-03（用户第 14 轮「还会出原生小按钮」）：顺手把 DWM 的非客户区
                //    渲染策略**再申一遍** —— 激活态切换是 DWM 重置/重读 NC 策略的时机，
                //    只在挂载时设一次的话，被重置后就再也没人管了（真机「有时候冒出来」的形状）。
                DisableDwmNonClientRendering(hWnd);
                handled = true;
                return new IntPtr(1);

            case NativeMethodsEx.WM_ERASEBKGND:
                return OnEraseBackground(hWnd, wParam, ref handled);
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// 剥掉 Avalonia 给窗口类注册的 <c>CS_HREDRAW | CS_VREDRAW</c>。
    ///
    /// <para>
    /// 实测（2026-10-02 读本进程窗口类的 <c>GCL_STYLE</c>）：Avalonia 的窗口类样式是
    /// <c>0x0023 = CS_VREDRAW | CS_HREDRAW | CS_OWNDC</c>，背景刷是 <c>NULL</c>。
    /// 这两个 CS_*REDRAW 的语义是"窗口宽/高只要变一个像素就**整窗失效**"——
    /// 缩放时每一步都要把整个窗口重画一遍，于是肉眼看到的就是边缘一条跟着抖的杂边。
    /// </para>
    ///
    /// <para>
    /// 剥掉之后，系统只会把**新暴露出来的那一条带**标为无效，
    /// 旧内容原样留在屏幕上（"resize 时保留旧帧"），再配合 <see cref="OnEraseBackground"/>
    /// 给新条带填上窗口底色，缩放过程中就不会再出现任何杂边或闪烁。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 改的是**整个窗口类**（<c>GCL_STYLE</c> 没有"单窗口"版本）。Avalonia 给每个
    /// TopLevel 都注册了独立的类（类名带随机 GUID），所以这里不会误伤别的窗口。
    /// </para>
    /// </summary>
    private static void StripFullWindowErase(IntPtr hWnd)
    {
        try
        {
            var style = NativeMethodsEx.GetClassStyle(hWnd);
            var stripped = style & ~(uint)(NativeMethodsEx.CS_HREDRAW | NativeMethodsEx.CS_VREDRAW);
            if (stripped == style) return;

            NativeMethodsEx.SetClassStyle(hWnd, stripped);
            PortLog.Step($"窗口类样式: 0x{style:X4} → 0x{stripped:X4}（已剥掉 CS_HREDRAW|CS_VREDRAW，"
                         + "缩放时不再整窗重画）");
        }
        catch
        {
            // 拿不到就维持原样：顶多缩放时边缘闪一下，不影响功能
        }
    }

    /// <summary>
    /// 本窗口是否已设置过 DWM 非客户区策略。挂在 SelfDrawnFrame 实例上，而非按 hWnd 的静态集合：
    /// 窗口销毁后系统可能把同一个 HWND 值分配给新窗口，静态集合会误判成"已设置"而永久跳过；
    /// 每个窗口对应一个实例，窗口重建时状态自然重置。
    /// </summary>
    private bool _dwmPolicyApplied;

    /// <summary>
    /// 让 DWM 别再画这个窗口的非客户区（标题栏 + 边框）。
    ///
    /// <para>
    /// ── 为什么必须有这一步（2026-10-02 真机反馈「关闭按钮出现两个」）──────────────
    /// 非客户区在 Windows 上有**两条**绘制通道：
    /// <list type="number">
    ///   <item>GDI / 主题引擎（uxtheme）—— 走 <c>WM_NCPAINT</c>、<c>WM_NCUAHDRAW*</c>，
    ///         这两条我们在 <see cref="OnWndProc"/> 里已经全部回绝了；</item>
    ///   <item><b>DWM 合成</b> —— 开 Aero 的 Win7 / Vista 上，玻璃边框与那三个标题栏按钮
    ///         是 DWM 按窗口样式自己合成上去的，**根本不经过 WM_NCPAINT**。</item>
    /// </list>
    /// 只堵第 1 条，就会出现"原生标题栏明明没了、右上角却还有个小 ×"——
    /// 它和应用内自绘的 × 挨在一起，看起来就是两个关闭按钮。
    /// <c>DWMNCRP_DISABLED</c> 把第 2 条也关掉。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 只动"渲染策略"，**不动任何窗口样式**：缩放边、Aero 吸附、双击最大化、
    ///    任务栏右键菜单全部照旧。比拆 <c>WS_CAPTION</c> 安全得多。
    /// ⚠️ Win10/11 上这个属性已经废弃（可能返回 E_INVALIDARG），失败无所谓，
    ///    那两个系统本来也没有这个毛病 —— 失败也记一条日志，方便真机上对账。
    /// </para>
    /// </summary>
    private void DisableDwmNonClientRendering(IntPtr hWnd)
    {
        // ⚠️ 这里在 WM_NCACTIVATE 的热路径上（每次切焦点都走一遍）。策略设置本身与
        //    PortLog.Step 一样按窗口幂等：只做一次，避免反复 P/Invoke 与同步写盘卡 UI（审计 P2 #23）。
        if (_dwmPolicyApplied) return;

        try
        {
            var policy = NativeMethodsEx.DWMNCRP_DISABLED;
            var hr = NativeMethods.DwmSetWindowAttribute(
                hWnd, NativeMethodsEx.DWMWA_NCRENDERING_POLICY, ref policy, sizeof(int));

            // ⛔ 只有真的成功才置位。原来无条件 `_dwmPolicyApplied = true` ——
            //    而 Win7 恰好是这个属性**唯一真正生效**的系统（Aero 开着时 DWM 会自己画
            //    标题栏按钮，跟自绘框架叠成两个关闭按钮）。在 Win7 上如果第一次调用因为
            //    任何原因失败（窗口还没建好、DWM 刚切换合成状态），标志位被误置成"已应用"，
            //    之后就再也不会重试 —— 正好把这台机器上的毛病永久留下。
            //    失败时不置位，等下一次 WM_NCACTIVATE / WM_DWMCOMPOSITIONCHANGED 再试一次。
            if (hr == 0) _dwmPolicyApplied = true;

            PortLog.Step(hr == 0
                ? "窗口框架: 已要求 DWM 不绘制非客户区（DWMNCRP_DISABLED）—— 原生标题栏按钮不会再冒出来"
                : $"窗口框架: DWM 非客户区策略设置返回 0x{hr:X8}（该系统不支持/已废弃，属正常；下次事件重试）");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // 拿不到 dwmapi（Win7 精简版 / 经典主题没装 DWM 模块）也不影响功能：
            // GDI 那一路已经被回绝了。**不置位**，DWM 恢复可用时还能再试。
            PortLog.Step("窗口框架: 无 dwmapi（" + ex.GetType().Name + "），跳过 DWM 非客户区策略");
        }
        catch (Exception ex)
        {
            PortLog.Step("窗口框架: 设置 DWM 非客户区策略失败（" + ex.GetType().Name + "），下次事件重试");
        }
    }

    /// <summary>
    /// 只擦「这次真正需要重画的那块」。整窗擦除是缩放的闪烁/杂边根源，这里坚决不做。
    /// </summary>
    private IntPtr OnEraseBackground(IntPtr hWnd, IntPtr hdc, ref bool handled)
    {
        try
        {
            var color = EraseColorProvider?.Invoke();
            if (color is null || color.Value.A == 0)
                return IntPtr.Zero;      // 没颜色 → 什么都不做，交给 Avalonia 正常重画

            // ⚠️ 2026-10-03（第 16 轮「黑边」）：两种情况下**按整个客户区**擦，而不是只擦脏矩形 ——
            //    ① 刚刚尺寸变过（RequestFullRepaint 置了待办）：新暴露的区域最可能带残影；
            //    ② GetUpdateRect 报不出脏矩形：按 Windows 的惯例，这时 WM_ERASEBKGND 的意思就是
            //       "整个客户区都要擦"。以前这里是直接吃掉消息不擦 —— 无合成系统上就留下了黑边。
            //    擦完 Avalonia 会照常把自己的 surface 画上来，不会出现"窗口变成一整块底色"。
            var full = _fullRepaintPending;
            _fullRepaintPending = false;

            var rect = default(NativeMethods.RECT);
            var hasRect = NativeMethodsEx.GetUpdateRect(hWnd, out rect, false);
            if (full || !hasRect || rect.Right <= rect.Left || rect.Bottom <= rect.Top)
            {
                if (!NativeMethodsEx.GetClientRect(hWnd, out rect)) return IntPtr.Zero;
                if (rect.Right <= rect.Left || rect.Bottom <= rect.Top)
                {
                    handled = true;
                    return new IntPtr(1);
                }
            }

            var brush = NativeMethodsEx.CreateSolidBrush(
                NativeMethodsEx.ToColorRef(color.Value.R, color.Value.G, color.Value.B));
            if (brush == IntPtr.Zero) return IntPtr.Zero;

            try
            {
                _ = NativeMethodsEx.FillRect(hdc, ref rect, brush);
            }
            finally
            {
                _ = NativeMethods.DeleteObject(brush);
            }

            handled = true;
            return new IntPtr(1);
        }
        catch
        {
            // 擦背景失败不是什么大事：交回默认路径，让 Avalonia 自己重画
            return IntPtr.Zero;
        }
    }
}
