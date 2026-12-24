using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Styling;
using ClassSoftwareHub.Desktop.Platform;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Core;

/// <summary>
/// 自绘窗口框架 —— 把窗口的原生标题栏/边框「吃掉」，让应用内那条 48px 标题栏真正成为窗口顶边，
/// <b>同时完整保留系统的拖拽缩放</b>。
///
/// <para>
/// ── 为什么不能照搬 <see cref="WindowChrome.MakeBorderless"/> ───────────────────
/// 那条路是把窗口样式换成 <c>WS_POPUP</c>（WS_CAPTION / WS_THICKFRAME 全拆掉）。
/// 结果是窗口"干净"了，但系统从此不当它是个正常窗口：<b>缩放边、Aero 吸附、
/// Win + 方向键、任务栏右键菜单、系统阴影会一起消失</b>。浮窗（音量条那种）无所谓，
/// 主窗口不行 —— 这正是 <see cref="WindowChrome"/> 里那段警告的由来。
/// </para>
///
/// <para>
/// ── 这里走的是另一条路：只改消息，不改样式 ────────────────────────────────
/// <list type="number">
///   <item>
///     <b>WM_NCCALCSIZE</b> → 返回 0，声明「非客户区是 0 像素」。
///     系统于是不再绘制标题栏与边框，客户区自动铺满整个窗口。
///     但窗口<b>仍然是</b>一个带 WS_THICKFRAME 的正常窗口。
///   </item>
///   <item>
///     <b>WM_NCHITTEST</b> → 系统问「鼠标这一点算什么」，我们在窗口四周 6px 内回答
///     HTLEFT / HTRIGHT / HTTOP…，在标题栏回答 HTCAPTION。
///     缩放与拖动<b>依然是系统自己做的</b>（还是 DefWindowProc 那套 modal loop），
///     所以手感、光标形状、吸附行为与原生窗口一模一样。
///   </item>
/// </list>
/// </para>
///
/// <para>
/// ── 三个必须自己补的坑 ────────────────────────────────────────────────
/// <list type="bullet">
///   <item>
///     <b>① Win7 最大化会溢出屏幕。</b>
///     Win10+ 的最大化矩形就等于工作区，直接返回 0 没问题；
///     Win7 的最大化矩形是「工作区 + 一圈边框厚度」（左右各多 8px 左右），照抄就会盖住任务栏。
///     所以最大化时用 <c>GetMonitorInfo</c> 的 rcWork 覆写客户区矩形。
///   </item>
///   <item>
///     <b>② 标题栏上的按钮得从拖动区里挖掉。</b>
///     整条标题栏返回 HTCAPTION 会把按钮的点击一起吞掉（系统只认拖动），
///     所以由 <see cref="InteractiveRegions"/> 报上按钮矩形，命中的地方照常返回 HTCLIENT，
///     让 Avalonia 收到点击。
///   </item>
///   <item>
///     <b>③ 关掉 DWM 合成的 Win7 上，缩放时还会冒出原生边框。</b>
///     只返回 0 不够 —— 系统会在缩放途中用主题引擎补画非客户区。
///     对策是三件事一起上：吞掉 <c>WM_NCPAINT / WM_NCUAHDRAWCAPTION / WM_NCUAHDRAWFRAME</c>
///     与 <c>WM_NCACTIVATE</c>；剥掉窗口类的 <c>CS_HREDRAW|CS_VREDRAW</c>（缩放不再整窗重画）；
///     再把 <c>WM_ERASEBKGND</c> 改成"只填新暴露的条带"。
///   </item>
/// </list>
/// </para>
///
/// <para>
/// ⚠️ 实测说明：开发机是 Win11，Win7 分支靠 <c>--simulate-win7</c> 走
/// （见 <see cref="OsInfo.SimulateWin7"/>）。上面第 ① 条只在真 Win7 上才会真正改变结果 ——
/// 在 Win11 上它是无害的空转（rcWork 与最大化矩形本来就相同）。
/// </para>
///
/// <para>
/// ⚠️ 为什么用 <c>Win32Properties.AddWndProcHookCallback</c> 而不是自己 SetWindowLong 替换 WndProc：
/// Avalonia 的 <c>WindowImpl.WndProcMessageHandler</c> 把 hook 放在<b>最前面</b>调用，
/// <c>handled = true</c> 就完全接管、绕过它自己的消息处理（已核对 11.2.8 源码）。
/// 而 Avalonia 自己<b>从不处理</b> WM_NCHITTEST（一律走 DefWindowProc），
/// 所以这个 hook 与框架不会打架。
/// </para>
/// </summary>
public sealed partial class SelfDrawnFrame
{
    private readonly Window _window;

    /// <summary>⚠️ 必须留字段：委托一旦被 GC，原生回调就指向野指针，下一步直接崩。</summary>
    private readonly Win32Properties.CustomWndProcHookCallback _hook;

    private bool _attached;

    /// <summary>可缩放边框的宽度（dip）。太窄点不中，太宽会吃掉内容边缘的点击。</summary>
    public double ResizeBorder { get; set; } = 6;

    /// <summary>标题栏高度（dip）。这一段返回 HTCAPTION，交给系统做原生拖动。</summary>
    public double TitleBarHeight { get; set; } = 48;

    /// <summary>
    /// 要不要报四周的缩放命中。<b>不可缩放的窗口必须设 false</b>
    /// （比如内置工具窗口：它没有 <c>WS_THICKFRAME</c>，报了 HTLEFT 系统也无从下手，
    /// 白让鼠标在边上变成双向箭头、还抢掉内容边缘的点击）。
    /// </summary>
    public bool ResizeEnabled { get; set; } = true;

    /// <summary>
    /// 排障开关：设 true 立刻退回原生边框（消息照收，但一律不接管）。用来现场对比"是不是这套改动引起的"。
    /// </summary>
    public bool Suspended { get; set; }

    /// <summary>
    /// 给 <see cref="EraseColorProvider"/> 用的现成实现：从控件树里解析出「这个窗口的底色」。
    ///
    /// <para>
    /// 顺序：先按 FluentAvalonia / 原版的几个常用"页面底色"资源键找，
    /// 找不到再退回控件自己的 <see cref="Border.Background"/>。
    /// 只接受**完全不透明**的纯色 —— 半透明的填上去等于没填（底下的残影照样透出来）。
    /// </para>
    /// </summary>
    public static Func<Color?> EraseColorFrom(Control root)
    {
        return () =>
        {
            try
            {
                // ⚠️⚠️ 必须把 ActualThemeVariant 传给 TryFindResource（2026-10-02 真机反馈定论）。
                //    不带变体的重载走 ThemeVariant.Default，**不查 ThemeDictionaries** ——
                //    深色模式下会取回浅色那套（#F9F9F9 近白），于是窗口关掉/别的窗口移走时
                //    露出来的区域就被这条擦除填成近白 →「所有窗口关闭闪一下白」「浮窗拖快了留白边」。
                //    和 PopupSurfaceFix 深色下拉白边是同一类坑（那里已经踩过一次）。
                ThemeVariant variant;
                try { variant = root.ActualThemeVariant; }
                catch { variant = ThemeVariant.Dark; }

                foreach (var key in new[]
                         {
                             "SolidBackgroundFillColorBaseBrush",
                             "ApplicationPageBackgroundThemeBrush",
                             "LayerFillColorDefaultBrush",
                         })
                {
                    if (!root.TryFindResource(key, variant, out var value)) continue;
                    if (value is ISolidColorBrush brushed && brushed.Color.A == 0xFF)
                    {
                        // 只记第一条：真机上「关闭窗口还闪不闪白」就看这行 ——
                        // 深色模式应当是 #1C1C1C / #202020 一类的深色；若打出浅色值说明变体又没传对。
                        if (!_eraseColorLogged)
                        {
                            _eraseColorLogged = true;
                            PortLog.Step($"擦除底色: {brushed.Color}（主题 {variant}）—— "
                                         + "窗口关闭/浮窗移走时露出的区域先填这个色，再由渲染接手");
                        }
                        return brushed.Color;
                    }
                }

                // 资源取不到就退回控件自己那层底 —— Control 基类上有 Background 的只有
                // Panel / Border / TemplatedControl 这几支，逐个试一遍即可。
                var own = root switch
                {
                    Panel panel => panel.Background,
                    Border border => border.Background,
                    TemplatedControl templated => templated.Background,
                    _ => null,
                };
                if (own is ISolidColorBrush solid && solid.Color.A == 0xFF) return solid.Color;
            }
            catch
            {
                // 控件树正在重建时可能取不到资源 —— 返回 null 让调用方走默认重画
            }

            return null;
        };
    }

    /// <summary>
    /// 标题栏里<b>不能</b>当拖动区的矩形（dip，窗口坐标）—— 按钮、输入框、下拉框之类的交互件。
    /// 每次命中检测时回调一次（标题栏控件不多，开销可忽略；换来的好处是不用维护缓存/失效通知）。
    /// </summary>
    public Func<IReadOnlyList<Rect>>? InteractiveRegions { get; set; }

    /// <summary>
    /// 擦背景用的颜色（窗口自身的底色）。返回 null 就退回"什么都不填"，交给 Avalonia 自己重画。
    ///
    /// <para>
    /// 为什么要给这个：窗口类注册时背景刷是 <c>NULL</c>（实测），系统**不会**替我们擦背景。
    /// 缩放时新暴露出来的那一条带如果不主动填色，就会留上一帧的残影（在无 DWM 合成的
    /// Win7 上表现为一条黑/白边，看着就像"原生边框又冒出来了"）。
    /// 这里只填 <c>GetUpdateRect</c> 报出来的那一块，**不做整窗擦除** —— 整窗擦会闪。
    /// </para>
    /// </summary>
    public Func<Color?>? EraseColorProvider { get; set; }

    /// <summary>窗口第一次收到消息时剥掉窗口类的 <c>CS_HREDRAW|CS_VREDRAW</c>（见 <see cref="StripFullWindowErase"/>）。</summary>
    private bool _classStyleStripped;

    /// <summary>
    /// 现在是不是处在系统的「改大小 / 移动」模态循环里（见 <see cref="NativeMethodsEx.WM_ENTERSIZEMOVE"/>）。
    ///
    /// <para>
    /// 拖拽期间系统每移动一像素就改一次尺寸，<c>Resized</c> / <c>PositionChanged</c> 会密集触发。
    /// 应用层看到 <c>true</c> 就应该只做"必须跟着走"的最小工作 ——
    /// 发网页脚本、重算浮层落点这类重活攒到 <see cref="SizeMoveFinished"/> 再一次性做完。
    /// 这正是用户报的「拖拽调整大小卡卡的」的解法。
    /// </para>
    /// </summary>
    public bool InSizeMove { get; private set; }

    /// <summary>拖拽缩放 / 移动的模态循环结束（鼠标松开）。攒下的重活挂这里做一次。</summary>
    public event EventHandler? SizeMoveFinished;

    private SelfDrawnFrame(Window window)
    {
        _window = window;
        _hook = OnWndProc;
    }

    /// <summary>给窗口挂上自绘框架。</summary>
    /// <exception cref="PlatformNotSupportedException">
    /// 平台后端不是 Win32 时抛出 —— <c>Win32Properties.AddWndProcHookCallback</c> 在非 Win32 后端上
    /// 是**静默不做任何事**的，不主动炸出来的话，调用方会以为挂上了、实际什么都拦不到。
    /// </exception>
    public static SelfDrawnFrame Attach(Window window)
    {
        if (window is null) throw new ArgumentNullException(nameof(window));

        // 防静默失败：Avalonia 的 AddWndProcHookCallback 只在 PlatformImpl 实现
        // IWin32OptionsTopLevelImpl 时才真的订阅，否则直接 return —— 一点提示都没有。
        var impl = window.PlatformImpl;
        if (impl is null)
            throw new InvalidOperationException("窗口的 PlatformImpl 尚未建立，此时挂 WndProc 钩子不会生效。");

        var implName = impl.GetType().FullName ?? impl.GetType().Name;
        if (implName.IndexOf("Win32", StringComparison.Ordinal) < 0)
            throw new PlatformNotSupportedException($"自绘窗口框架只支持 Win32 后端，当前是 {implName}。");

        var frame = new SelfDrawnFrame(window);
        Win32Properties.AddWndProcHookCallback(window, frame._hook);
        frame._attached = true;
        return frame;
    }

    /// <summary>摘掉钩子（窗口关闭时用不着，但留着方便排障时热切换）。</summary>
    public void Detach()
    {
        if (!_attached) return;
        _attached = false;
        try { Win32Properties.RemoveWndProcHookCallback(_window, _hook); } catch (Exception __ex) { AppLog.Catch("core", "SelfDrawnFrame", __ex, LogLevel.Debug); }
    }

    /// <summary>
    /// 显示之后补一次「非客户区重算 + 整窗重画」。
    ///
    /// <para>
    /// ⚠️ 2026-11-01（真机反馈「学科工具窗口有黑边，拖动一下才消失」）：
    /// 窗口第一次 <c>Show()</c> 时，Avalonia 的渲染 surface 是按"还没被 WM_NCCALCSIZE 吃掉边框"
    /// 的客户区尺寸分配的；等我们回 0 之后客户区变大了那一圈（原来给边框留的位置）没人画，
    /// 在无 DWM 合成的 Win7 上就是一条黑边 —— 拖动窗口触发一次重排才补上。
    /// 这里主动让系统重算一次非客户区（<c>SWP_FRAMECHANGED</c>）并标脏整个客户区，
    /// 让 Avalonia 在正确尺寸上重画一帧。
    /// </para>
    ///
    /// <para>在 <see cref="Window.Show()"/> / 切到该窗口之后调用一次即可；重复调用无副作用。</para>
    /// </summary>
    public void RefreshFrame(string why)
    {
        if (!_attached || Suspended) return;

        try
        {
            var hwnd = Backdrop.TryGetHwnd(_window);
            if (hwnd == IntPtr.Zero) return;

            DisableDwmNonClientRendering(hwnd);

            // SWP_FRAMECHANGED：告诉系统"框架变了，重新算一次非客户区"—— 会重新发 WM_NCCALCSIZE，
            // 这正是把 Avalonia surface 尺寸纠正回来的那一下。
            _ = NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
                | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE
                | NativeMethods.SWP_FRAMECHANGED);

            _fullRepaintPending = true;
            _lastFullRepaintMs = Environment.TickCount64;

            // ⚠️⚠️ bErase 必须是 **true**（2026-11-02 第 N 轮「学科工具首次打开有黑边，拖一下才正常」）。
            //    bErase=false 只把窗口标脏、不发 WM_ERASEBKGND —— 而「整窗填底色」恰恰只在
            //    WM_ERASEBKGND 里做（见 OnEraseBackground），于是 _fullRepaintPending 永远等不到
            //    那次擦除，Avalonia 的 surface 又没内容可重画 → 那一圈就一直是黑的，
            //    只有用户自己拖一下窗口（走 WM_EXITSIZEMOVE → RequestFullRepaint）才会补上。
            //    这条路径专门用于"显示之后补一次"，闪一下无所谓（窗口刚出来），所以用 true。
            _ = NativeMethodsEx.InvalidateRect(hwnd, IntPtr.Zero, true);

            PortLog.Step($"窗口框架: 显示后重算非客户区并整窗补画（{why}）");
        }
        catch
        {
            // 补画失败最多维持"拖动一下才正常"，不影响功能
        }
    }

    /// <summary>
    /// 让 Avalonia 按**当前客户区**重建一次渲染表面 —— 手段是"1 像素抖动"。
    ///
    /// <para>
    /// ⚠️ 为什么光靠 <see cref="RefreshFrame"/> 不够（2026-11-02 学科工具二次反馈）：
    /// <c>SWP_FRAMECHANGED</c> 只让系统重算非客户区，**尺寸没变**，系统就不会发 <c>WM_SIZE</c>；
    /// 而 Avalonia 的 <c>WindowImpl</c> 正是在 <c>WM_SIZE</c> 里更新 surface 尺寸的 ——
    /// 少了这一条，surface 还是按"被吃掉边框之前"的客户区分配，四周那一圈永远没人画。
    /// 用户手动拖动窗口之所以能修好，就是因为它产生了真实的尺寸变化。
    /// </para>
    ///
    /// <para>
    /// 这里把窗口高度 +1 再改回来（<c>SWP_NOMOVE|SWP_NOZORDER|SWP_NOACTIVATE</c>，不动位置、不抢焦点），
    /// 制造两次真实的 <c>WM_SIZE</c>。1px 的变化肉眼不可见，但足够让 surface 跟上。
    /// ⚠️ 最大化时直接跳过：改尺寸会把它踢出最大化状态。
    /// </para>
    /// </summary>
    public void NudgeSurface(string why)
    {
        if (!_attached || Suspended) return;

        try
        {
            var hwnd = Backdrop.TryGetHwnd(_window);
            if (hwnd == IntPtr.Zero) return;

            // 最大化（以及 Win7 的"贴边最大化"）时不许抖 —— 会退出最大化
            if (NativeMethods.IsZoomed(hwnd)) return;

            if (!NativeMethods.GetWindowRect(hwnd, out var r)) return;
            var w = r.Right - r.Left;
            var h = r.Bottom - r.Top;
            if (w <= 0 || h <= 0) return;

            const uint flags = NativeMethods.SWP_NOMOVE
                               | NativeMethods.SWP_NOZORDER
                               | NativeMethods.SWP_NOACTIVATE;

            _ = NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, w, h + 1, flags);
            _ = NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, w, h, flags);

            PortLog.Step($"窗口框架: 尺寸抖动 1px 以重建渲染表面（{why}）");
        }
        catch
        {
            // 抖不动就维持原样：最坏还是"拖动一下才正常"
        }
    }


    /// <summary>擦除底色的一次性日志开关（避免每次擦背景都刷日志）。</summary>
    private static bool _eraseColorLogged;

    /// <summary>
    /// 「整窗补画」待办：<see cref="RequestFullRepaint"/> 置上，下一次 <c>WM_ERASEBKGND</c>
    /// 就把整个客户区（而不是只把脏矩形）填成底色。
    /// </summary>
    private bool _fullRepaintPending;

    /// <summary>上一次整窗补画的时间（TickCount64，ms）—— 尺寸连续变化时节流。</summary>
    private long _lastFullRepaintMs;

    /// <summary>
    /// 进入系统「改大小 / 移动」模态循环时的窗口尺寸。
    ///
    /// ⚠️ 2026-10-04（第 17 轮「拖动位置有残影」）：用来区分**缩放**和**纯移动** ——
    ///    <c>WM_EXITSIZEMOVE</c> 这两种情况都会来，但只有缩放才需要整窗补画
    ///    （纯移动时补画 = 多一次"整窗变底色再重画"，就是残影来源）。
    /// </summary>
    private (int W, int H) _sizeAtEnter;

    /// <summary>当前窗口尺寸（物理像素）；取不到返回 (0,0)。</summary>
    private static (int W, int H) CurrentSize(IntPtr hWnd)
    {
        try
        {
            if (NativeMethods.GetWindowRect(hWnd, out var r)) return (r.Width, r.Height);
        }
        catch
        {
            // 拿不到就当没变化：顶多少补画一次，不影响功能
        }

        return (0, 0);
    }

    /// <summary>
    /// 请求一次「整窗补画」：标脏整个客户区，下一次 <c>WM_ERASEBKGND</c> 会连整窗一起填底色。
    ///
    /// <para>
    /// ⚠️ 2026-10-03（用户第 16 轮「常用工具窗口时不时出现黑边」）：
    /// 窗口类的 <c>CS_HREDRAW|CS_VREDRAW</c> 被 <see cref="StripFullWindowErase"/> 剥掉了
    /// （缩放时不再整窗重画、闪得少），代价是**尺寸变化后新暴露的那块没人负责**：
    /// 系统不标脏、不产生 WM_ERASEBKGND，Avalonia 也只重画它自己那块 surface ——
    /// 在没有 DWM 合成的 Win7 上，剩下的部分就一直是黑的（有合成时看不出来）。
    /// 所以在尺寸稳定下来之后主动标一次脏，配合 <see cref="OnEraseBackground"/> 的整窗擦。
    /// </para>
    ///
    /// <para>
    /// <c>bErase=false</c>：只标脏不擦背景，避免"拖完窗口先闪一下底色再重画"。
    /// </para>
    /// </summary>
    private void RequestFullRepaint(IntPtr hWnd, string why)
    {
        try
        {
            var now = Environment.TickCount64;
            if (now - _lastFullRepaintMs < 300) return;      // 连发的尺寸变化只处理最后那次
            _lastFullRepaintMs = now;

            _fullRepaintPending = true;
            _ = NativeMethodsEx.InvalidateRect(hWnd, IntPtr.Zero, false);

            PortLog.Step($"整窗补画: {why} → 已标脏整个客户区（防止无合成系统上留黑边）");
        }
        catch
        {
            // 标脏失败不影响可用性：最坏就是维持现状（有 DWM 的系统本来也没这个毛病）
        }
    }

}
