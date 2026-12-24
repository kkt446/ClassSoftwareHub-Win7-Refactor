using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Platform;

/// <summary>
/// 窗口背景材质。对应 WinUI 原版的 <c>Services/BackdropHost.cs</c>（原版用
/// <c>MicaBackdrop</c> / <c>DesktopAcrylicBackdrop</c>）。
///
/// ⛔ Win7 既没有 Mica 也没有 Acrylic，所以这里做**分级降级**，视觉意图保持一致：
///
///   Win11 22000+          → Mica / Mica Alt （DwmSetWindowAttribute：DWMSBT_MAINWINDOW、DWMSBT_TABBEDWINDOW）
///   Win10 1803+           → 亚克力          （Avalonia 合成背板 AcrylicBlur；Win10 没有 DWM 材质属性）
///   Win10 1507–1709       → 壁纸模糊底色    （既无 Mica 也无合成亚克力，17134 之前两条都没有）
///   Win8 / 8.1            → Aero 毛玻璃     （DwmEnableBlurBehindWindow + DwmExtendFrameIntoClientArea）
///   Win7                  → 壁纸模糊底色    （见 <see cref="FrostedGlass"/>，不透明）
///   远程会话              → 壁纸模糊底色    （DWM 不画材质，但桌面画面是本地合成的、壁纸清晰可读）
///   画不出材质的其它环境   → 纯色底          （虚拟显卡 / 透明效果被关，见 OsInfo.DwmMaterialsAvailable）
///
/// ⚠️ 壁纸模糊底色的使用范围（2026-11-04 定稿）：
///    **Win7、Win10 1803 以下、远程会话** —— 这三类环境本来就拿不到任何系统材质，
///    用不透明的「壁纸模糊 + 主题色罩」保住"有材质"的观感，比整窗死色好看。
///    Win10 1803+ 与 Win11 一律上系统原生材质；只有虚拟显卡、系统「透明效果」被关这类
///    「明明有能力却画不出来」的环境才退纯色 —— 在那里磨砂会被当成「Win7 的假亚克力」，
///    比没有材质更难解释清楚。
///
/// ⚠️ Win7 不参与上面任何一级系统材质：
///    没有 DWM 材质；Avalonia 11.2.8 在 Win7 上也没有透明窗口能力，因此改用不透明的
///    壁纸模糊底色近似磨砂效果。
///
/// ⚠️ **Win7 不参与「Aero 毛玻璃」这一级**（2026-10-15 收窄，原先含 Win7）。
///    根因：Avalonia 11.2.8 在 Win7 上**没有透明窗口能力** —— <c>WindowImpl</c> 既没有
///    <c>WS_EX_LAYERED</c> / <c>UpdateLayeredWindow</c>，<c>SetLegacyTransparency</c>
///    （<c>DwmEnableBlurBehindWindow</c>）又显式要求 Win8+，且
///    <c>IsSupported(Transparent) = !UseRedirectionBitmap || Version &gt;= Win8</c>
///    在 Win7（<c>UseRedirectionBitmap</c> 恒为 true）下为 false
///    → 实际 <c>TransparencyLevel</c> 落到 <c>None</c>。
///    于是这一级的 <c>Background = Transparent</c> 根本透明不了，窗口底被交给
///    <c>TransparencyBackgroundFallback</c>（默认**白色**）。叠加本级的
///    <c>DwmExtendFrameIntoClientArea</c>（把玻璃铺满整个客户区），DWM 接管了玻璃框架之后
///    <c>SetWindowRgn</c> 的圆角裁剪会被无视 —— 两者合起来就是用户报的
///    「Win7 开 Aero 时圆角有白边/白角」；当时关掉 Aero 会落到纯色分支，反而一切正常。
///    现在 Win7 一律在更前面就转壁纸模糊，压根进不到这一级。
///    详细判定见 <see cref="Apply"/> 里 Aero 分支前的注释。
///
/// ⚠️ 与原版一致的两条纪律：
///   ① 上了材质就把根元素背景置空，让材质透上来；
///   ② 完全不支持时**必须退纯色**，绝不能留透明根（否则露出来的是黑底）。
/// </summary>
public static partial class Backdrop
{
    /// <summary>SetWindowCompositionAttribute —— Win7 上没这个导出，必须动态解析。</summary>
    private delegate int SetWindowCompositionAttributeDelegate(IntPtr hwnd, ref NativeMethods.WINDOWCOMPOSITIONATTRIBDATA data);

    private static SetWindowCompositionAttributeDelegate? _setComposition;
    private static bool _compositionProbed;

    /// <summary>
    /// 给窗口上背景，返回**要写回设置**的 kind：<c>mica</c> / <c>acrylic</c> / <c>blur</c> / <c>solid</c>。
    /// ⚠️ 返回值会被调用方写回设置（MainWindow.ApplyBackdrop），因此不得返回词汇表以外的值；
    ///    系统材质画不出来而退纯色、或 Win7 退壁纸模糊时，仍**沿用传入的 kind** —— 否则
    ///    一次远程连接、一次虚拟机启动就会把用户的材质偏好永久改成纯色。
    /// </summary>
    /// <param name="win">目标窗口。</param>
    /// <param name="root">根面板；退纯色时用它刷底色，可空。</param>
    /// <param name="prefer">"mica" / "acrylic" / "solid"；不传则读设置。</param>
    /// <param name="primaryWindow">
    /// 是不是主窗口。**默认 false（按浮窗处理）是安全的那个方向** —— 见 <see cref="ApplyWin10Acrylic"/>：
    /// Win10 上只有主窗口能接受「整窗全透明 + 清空根面板底色」，浮窗那样做一旦合成背板没画出来
    /// 就是一片全透明，用户看到的是「悬浮窗不见了」。
    /// </param>
    public static string Apply(Window win, Panel? root = null, string? prefer = null, bool primaryWindow = false)
    {
        var kind = string.IsNullOrWhiteSpace(prefer) ? SettingBackdrop() : prefer!;
        kind = string.IsNullOrWhiteSpace(kind) ? "acrylic" : kind.Trim().ToLowerInvariant();

        var hwnd = TryGetHwnd(win);
        if (hwnd == IntPtr.Zero)
        {
            Solid(win, root);
            return "solid";
        }

        try
        {
            if (kind == "solid")
            {
                Solid(win, root);
                return "solid";
            }

            // ── Win7：壁纸模糊底色 ─────────────────────────────────────────
            // Win7 没有 DWM 材质，Avalonia 11.2.8 在它上面也拿不到透明窗口，所以这里用不透明的
            // 「壁纸模糊 + 主题色罩」近似磨砂，零运行开销。
            if (OsInfo.IsWindows7) return Frosted(win, root, hwnd, kind);

            // ── Win10 1507–1709（build < 17134）：壁纸模糊底色 ─────────────
            // Mica 要 22000、合成亚克力要 17134，这一段系统两条都没有。既然任何系统材质都上不去，
            // 就不要再落纯色 —— 壁纸模糊至少保留「有材质」的观感，与远程会话同一处理。
            // ⚠️ 只认 Win10：Win8 走下面的 Aero 分支（IsWindows10OrLater 为假），不受影响。
            if (OsInfo.IsWindows10OrLater && !OsInfo.SupportsAcrylicBlur)
                return Frosted(win, root, hwnd, kind);

            // ── Win11：Mica ────────────────────────────────────────────────
            if (kind == "mica" && OsInfo.SupportsMica)
            {
                // 系统材质画不出来的环境 → 远程会话走壁纸模糊，其余退纯色，见 OsInfo.DwmMaterialsAvailable
                if (!OsInfo.DwmMaterialsAvailable)
                    return SystemMaterialUnavailable(win, root, hwnd, "mica");

                // 先把 Ava 的平台透明提示打开，DWM 材质才透得上来。
                // ⛔ Win11 必须只声明 Transparent：声明 AcrylicBlur 会让 Avalonia 上
                //    合成背板（WinUiComposition 的 host backdrop brush + 高斯模糊），
                //    那是另一条与 DWM 背板并行的链路 —— 两条背板同时挂着时 DWM 会叠在
                //    合成面下面（2026-10-30 实测：整窗发灰、标题区发黑）；而在拿不到材质的
                //    机器上合成面直接渲染成黑色（2026-11-01 实测）。
                EnableAvaloniaTransparency(win,
                    WindowTransparencyLevel.Transparent,
                    WindowTransparencyLevel.None);
                var v = NativeMethods.DWMSBT_MAINWINDOW;   // MicaKind.Base（不用 BaseAlt，深色下偏色发脏）
                if (NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_SYSTEMBACKDROP_TYPE, ref v, sizeof(int)) == 0)
                {
                    win.Background = Brushes.Transparent;
                    if (root is not null) root.Background = null;
                    return "mica";
                }
                kind = "acrylic";                          // 云母失败 → 退亚克力
            }

            // Win7/8/10 没有 Mica：云母请求按亚克力走，而不是直接落纯色。
            // ⛔ 以前只在 kind=="acrylic" 时才进亚克力分支，于是 Win10 上「选云母 = 纯色」
            //    （OOBE 默认就是云母，一进来主窗口就没有材质）。Win10 1803+ 的系统亚克力
            //    （Avalonia 合成背板 / AccentPolicy）就在下面这条分支里，必须让它接得住。
            if (kind == "mica") kind = "acrylic";

            // ── Acrylic ───────────────────────────────────────────────────
            if (kind == "acrylic" && OsInfo.SupportsAcrylicBlur)
            {
                // ⚠️ Win11 的「亚克力」**只能用 DWMSBT_TRANSIENTWINDOW(3)**，这一点在 2026-11-06 用
                //    用户真机反馈纠正过：
                //    · 4 = DWMSBT_TABBEDWINDOW 是 **Mica Alt**，本质仍是云母（壁纸取色 + 浓一档的色调），
                //      不采样窗口背后的内容，也带不出亚克力的颗粒感。此前为了让兜底色「好看」而选了 4，
                //      实机观感就是用户报的「亚克力看起来像 Mica Alt，本质上还是云母」。
                //    · 3 = DWMSBT_TRANSIENTWINDOW 才是 DWM 的 Acrylic：实时模糊窗口背后的画面（含其它窗口），
                //      并叠噪点与主题色，与云母一眼可区分。给它喂主窗口确实属于「编外用法定窗口」，
                //      但它是 22000+ 上唯一能产生真亚克力的系统背板；窗口类型上 DWM 不校验。
                //    · 旧注释里「3 会让整窗发灰、兜底 #D3D3D3 / #545454」那条结论是在**虚拟显卡云桌面**
                //      上测的（本文件此前的"本机"）。那种机器上任何系统背板都只会画兜底色 ——
                //      现在由 <see cref="OsInfo.DwmMaterialsAvailable"/> 在更前面就挡住了（见下方判定），
                //      真机（硬件显卡 + 透明效果开启）上 3 是能画出模糊的。
                //    ⛔ 仍然不要在 Win11 上碰 ACCENT_ENABLE_ACRYLICBLURBEHIND：它**返回成功但没有模糊**，
                //      窗口会变成一块透明/发黑的脏玻璃（2026-10-29 实测）。Win10 没有
                //      DWMWA_SYSTEMBACKDROP_TYPE，那台机器才用 AccentPolicy（ApplyWin10Acrylic）。
                if (OsInfo.SupportsMica)
                {
                    // 系统材质画不出来的环境 → 远程会话走壁纸模糊，其余退纯色。
                    // 判定依据见 OsInfo.DwmMaterialsAvailable：这类机器上系统背板只会露出兜底设计色、
                    // 合成亚克力会整窗发黑，两条都比替代方案更难看。
                    if (!OsInfo.DwmMaterialsAvailable)
                        return SystemMaterialUnavailable(win, root, hwnd, "acrylic");

                    EnableAvaloniaTransparency(win,
                        WindowTransparencyLevel.Transparent,
                        WindowTransparencyLevel.None);

                    // 首选真亚克力；DWM 不认（22000 早期版本 / 精简系统）才退 Mica Alt → 云母，
                    // 至少是块正常材质，别落进「透明无模糊」。
                    // ⚠️ 三个分支都返回 "acrylic"：返回值会被 MainWindow 写回设置，退云母时若返回
                    //    "mica"，「这台机器上选一次亚克力」就会被永久改成云母，环境好转后也不再尝试。
                    var picked = TrySetDwmBackdrop(hwnd,
                        NativeMethods.DWMSBT_TRANSIENTWINDOW,
                        NativeMethods.DWMSBT_TABBEDWINDOW,
                        NativeMethods.DWMSBT_MAINWINDOW);
                    if (picked != 0)
                    {
                        win.Background = Brushes.Transparent;
                        if (root is not null) root.Background = null;
                        Core.AppLog.Info("backdrop", "亚克力材质｜DWM 背板类型="
                            + DwmBackdropName(picked) + $"({picked})"
                            + (picked == NativeMethods.DWMSBT_TRANSIENTWINDOW ? "" : "｜真亚克力不可用，已退近邻材质"));
                        return "acrylic";
                    }
                    Core.AppLog.Info("backdrop", "亚克力材质｜DWM 拒绝了全部背板类型（3/4/2）→ 继续走下方降级");
                }
                else
                {
                    return ApplyWin10Acrylic(win, root, hwnd, primaryWindow);
                }
            }

            // ── Win8 / 8.1：Aero 毛玻璃 ───────────────────────────────────
            // ⚠️ 只允许 Win8/8.1 走这条路（2026-10-15 从 `IsWindows7 || IsWindows8` 收窄）。
            //    两个硬约束：
            //    ① `DWM_BLURBEHIND` 是 Vista 时代的 API，Win10/11 上客户区会直接渲染成**纯黑**
            //       （实测 2026-10-01 云桌面）；设置里的 blur 在 Win10+ 一律转投 acrylic → mica → solid 级联。
            //    ② **Win7 必须排除**：Avalonia 11.2.8 在 Win7 上拿不到透明窗口
            //       （WindowImpl 无 WS_EX_LAYERED/UpdateLayeredWindow；SetLegacyTransparency 要求 Win8+；
            //        IsSupported(Transparent) 在 UseRedirectionBitmap=true 的 Win7 上为 false
            //        → TransparencyLevel 恒为 None）。
            //       这条分支依赖「窗口底透明」：`Background = Transparent` 在 Win7 上透明不了，
            //       窗口底会落到 TransparencyBackgroundFallback（默认白）；同时
            //       DwmExtendFrameIntoClientArea(-1,-1,-1,-1) 把玻璃铺满整个客户区，
            //       DWM 接管玻璃框架后 SetWindowRgn 的圆角裁剪被无视（日志"裁剪成功"、像素纹丝不动）。
            //       → 深色界面下圆角月牙一圈白，即用户报的「Win7 开 Aero 圆角有白边」。
            //       Win7 落到下面的 Solid 分支后：底色是不透明成品色、窗口没有玻璃框架，
            //       区域裁剪正常生效 → 圆角干净。Win7 上毛玻璃本来也无收益（内容不透明，玻璃在底下看不见）。
            var aeroAllowed = OsInfo.IsWindows8;

            if (aeroAllowed && OsInfo.IsDwmCompositionEnabled && TryApplyAeroBlur(hwnd))
            {
                EnableAvaloniaTransparency(win,
                    WindowTransparencyLevel.Blur,
                    WindowTransparencyLevel.Transparent,
                    WindowTransparencyLevel.None);
                win.Background = Brushes.Transparent;
                if (root is not null) root.Background = null;
                return "blur";
            }
            if (!aeroAllowed && kind == "blur")
            {
                // Win10+ 的 blur 请求：按 acrylic 处理（走上面的级联），避免落进 Aero 黑屏分支
                if (OsInfo.SupportsAcrylicBlur)
                {
                    if (OsInfo.SupportsMica)
                    {
                        if (!OsInfo.DwmMaterialsAvailable)
                            return SystemMaterialUnavailable(win, root, hwnd, "acrylic");

                        EnableAvaloniaTransparency(win,
                            WindowTransparencyLevel.Transparent,
                            WindowTransparencyLevel.None);

                        // Win11 不认 AccentPolicy 的模糊，按 DWM 亚克力上（类型选择同上方亚克力分支：
                        // 3 才是真亚克力，4 是 Mica Alt）
                        var picked = TrySetDwmBackdrop(hwnd,
                            NativeMethods.DWMSBT_TRANSIENTWINDOW,
                            NativeMethods.DWMSBT_TABBEDWINDOW,
                            NativeMethods.DWMSBT_MAINWINDOW);
                        if (picked != 0)
                        {
                            win.Background = Brushes.Transparent;
                            if (root is not null) root.Background = null;
                            return "acrylic";
                        }
                    }
                    else
                    {
                        return ApplyWin10Acrylic(win, root, hwnd, primaryWindow);
                    }
                }
                Solid(win, root);
                return "solid";
            }

            Solid(win, root);
            return "solid";
        }
        catch
        {
            // 同理不返回 solid：异常不该改写用户的材质偏好，只是这次没画出来。
            Solid(win, root);
            return kind;
        }
    }

    // ══════════════════════════════════════════════════════════════════
    //  各系统的具体实现
    // ══════════════════════════════════════════════════════════════════

    /// <summary>
    /// Win10 亚克力：只走 Avalonia 的合成背板（WinUI 合成窗口 + <c>BlurEffect.Acrylic</c>）。
    ///
    /// <list type="number">
    ///   <item><b>合成背板</b> —— 依据 Avalonia 11.2.8 <c>WindowImpl.SetTransparencyAcrylicBlur</c>：
    ///         <c>SetUseHostBackdropBrush(true)</c>（Win11 专属，Win10 上是空操作）
    ///         + <c>SetLegacyTransparency(false)</c> + 合成面 <c>SetBlur(Acrylic)</c>；
    ///         <c>WinUiCompositionShared.MinAcrylicVersion = 10.0.15063</c>。
    ///         是否兑现由 <see cref="ScheduleAcrylicVerify"/> 在窗口显示后复核。</item>
    ///   <item><b>浮窗</b> → 半透明实色底（<see cref="Translucent"/>，0xE6）：合不合成都不至于整窗消失。</item>
    ///   <item><b>拿不到合成面 / 系统材质画不出来</b> → 纯色（<see cref="SolidFallback"/>）。
    ///         ⛔ 2026-11-03 起不再退壁纸模糊 —— 磨砂底只留给 Win7。</item>
    /// </list>
    ///
    /// <para>
    /// ⛔ 不走 <c>AccentPolicy</c>：合成模式下窗口是 <c>WS_EX_NOREDIRECTIONBITMAP</c>，
    /// AccentPolicy 对它不生效，只会把窗口搞成「透明但没材质」的脏底；
    /// 就算退回重定向表面，本项目自绘边框处理过 <c>WM_NCCALCSIZE</c>，
    /// <c>ACCENT_ENABLE_ACRYLICBLURBEHIND</c> 同样会"返回成功但没有模糊"。
    /// 这正是「Win10 亚克力看着像白纸贴在清晰壁纸上」的来源，别再启用它。
    /// </para>
    /// </summary>
    private static string ApplyWin10Acrylic(Window win, Panel? root, IntPtr hwnd, bool primaryWindow)
    {
        // 虚拟显卡 / 远程会话 / 透明效果关闭：合成背板同样画不出来（Win11 上是整窗发黑），
        // AccentPolicy 在这类机器上也没模糊 —— 远程会话走壁纸模糊，其余退纯色，别去赌。
        if (!OsInfo.DwmMaterialsAvailable)
            return SystemMaterialUnavailable(win, root, hwnd, "acrylic");

        // ⛔ 无 D3D11 的教室机不要再进「透明裸奔」：Avalonia 的 WinUIComposition 合成背板
        //    只能架在 ANGLE + D3D11 上，缺 D3D11 时 AcrylicBlur 永远兑现不了。此时若仍声明
        //    透明、清掉根底色，窗口要白等约 1.1 秒的复核才退回纯色。直接走安全分支。
        if (!GpuInfo.IsD3D11Available)
            return SystemMaterialUnavailable(win, root, hwnd, "acrylic");

        // ⛔⛔ 浮窗不走合成背板（2026-11-03，用户报「Win10 开亚克力后悬浮窗不可见」）。
        //
        //    Win10 这条路的做法是：窗口背景设成**完全透明** + 把根面板底色**清成 null**，
        //    整个窗口的可见性全部押在 Avalonia 的 WinUI 合成背板上（BlurEffect.Acrylic）。
        //    主窗口押得起 —— 它下面还有卡片层、列表项、页面背景兜着，背板就算没画出来也看得见内容。
        //    浮窗押不起 —— 根面板（如 FileSearchWindow 的 Root）往往就是**整窗唯一的底色来源**，
        //    清掉之后窗口只剩内容里那些自带背景的零散子元素。
        //
        //    更要命的是复核判据：ScheduleAcrylicVerify 看到 ActualTransparencyLevel == AcrylicBlur
        //    就认定"已兑现"、不再兜底。可那只是"平台接受了 hint"，不代表真的画出了东西 ——
        //    Win10 上 WinUiComposition 依赖 ANGLE + D3D11，缺一样就是"窗口透明、要啥没啥"。
        //    本机是 Win11 26200（走 DWM 背板），所以这条路复现不出来。
        //
        //    结论：浮窗按 Translucent 给一层**实色半透明底**（0xE6，≈90% 不透明）——
        //    合成背板真工作时它盖在上面几乎看不出来，不工作时窗口照样清晰可见。
        //    牺牲的是模糊（Win10 的亚克力本来就不稳，见类注释里几次实测），换的是"窗口别消失"。
        if (!primaryWindow)
        {
            var fallback = Translucent(win, root, hwnd, "acrylic");
            PortLog.Step($"材质: acrylic 浮窗不走合成背板 → {fallback}"
                         + "（合成背板只被平台接受不代表真画得出来，全透明窗口会整窗消失）");
            return fallback;
        }

        EnableAvaloniaTransparency(win,
            WindowTransparencyLevel.AcrylicBlur,
            WindowTransparencyLevel.Transparent,
            WindowTransparencyLevel.None);

        win.Background = Brushes.Transparent;
        if (root is not null) root.Background = null;

        // ⛔ 这里**绝不能**紧接着读 ActualTransparencyLevel 判定成败（2026-11-03）。
        //    主窗口的材质是在构造函数里下的，那时 Avalonia 的 WinUiComposition 还没连上
        //    （要等窗口真正显示、渲染初始化），SetTransparencyAcrylicBlur 必然失败，
        //    读到的还是旧值 → 判定"没兑现" → 下面把提示降成 Transparent →
        //    刚声明的 AcrylicBlur 被自己撤掉。最终窗口是"透明但没有任何材质"：
        //    壁纸细节原样透上来，只剩内容区那层 50% 白纱 —— 就是用户截图里的
        //    「竹叶清晰可见、整窗发白泛蓝、一点模糊都没有」。
        //    改成窗口显示后再复核，见 ScheduleAcrylicVerify。
        ScheduleAcrylicVerify(win, root, hwnd);
        return "acrylic";
    }

    /// <summary>已排队等待复核的窗口句柄，避免同一窗口重复排队。</summary>
    private static readonly System.Collections.Generic.HashSet<IntPtr> PendingVerify = new();

    /// <summary>
    /// 透明级别的**显示后复核**通用调度。
    ///
    /// <para>
    /// <c>TransparencyLevelHint</c> 是"意图"，<c>ActualTransparencyLevel</c> 才是平台兑现的结果，
    /// 且兑现是**异步**的：构造期读到的一定是旧值，必须等 <c>Opened</c>（或已显示后排到 UI 队列）
    /// 再判。这里统一实现「8 次 × 140ms 复核 + 首次未兑现时强制重建透明管线」的机器，
    /// Acrylic 与 Translucent 共用，差异（目标级别、重建声明、兑现/兜底处置）交给回调。
    /// </para>
    /// </summary>
    /// <param name="expected">兑现时应达到的透明级别。</param>
    /// <param name="onRebuild">首次未兑现时重新声明提示级别、恢复背景（UI 线程）。</param>
    /// <param name="onVerified">兑现后的处置（UI 线程）。</param>
    /// <param name="onFailed">逐次重试仍不兑现后的兜底（UI 线程）。</param>
    private static void ScheduleTransparencyVerify(
        Window win, IntPtr hwnd, string label,
        WindowTransparencyLevel expected,
        Action onRebuild,
        Action onVerified,
        Action onFailed)
    {
        // 同一窗口可能连续 Apply 多次（构造 / 主题 / 设置页），排队一次就够。
        if (!PendingVerify.Add(hwnd)) return;

        // 首次复核失败不立刻退回：透明管线（合成面 / Win32 层）是异步建立的，
        // 真机上窗口显示后往往还要再等一两百毫秒。逐次重试后再定论。
        const int MaxAttempts = 8;
        var attempt = 0;

        void Check()
        {
            try
            {
                if (win.IsVisible == false) { PendingVerify.Remove(hwnd); return; }

                var actual = win.ActualTransparencyLevel;
                if (actual == expected)
                {
                    PendingVerify.Remove(hwnd);
                    PortLog.Step($"背景材质: {label} → 已兑现（实际 {actual}，"
                                 + $"第 {attempt + 1} 次复核，"
                                 + $"D3D11={(GpuInfo.IsD3D11Available ? "可用" : "不可用")}）");
                    onVerified();
                    return;
                }

                if (attempt == 0) onRebuild();

                if (attempt++ < MaxAttempts)
                {
                    // 每 140ms 再看一眼，总计约 1.1s。窗口关闭时下面那步会自行退出。
                    var timer = new Avalonia.Threading.DispatcherTimer
                    {
                        Interval = TimeSpan.FromMilliseconds(140)
                    };
                    timer.Tick += (_, _) =>
                    {
                        try { timer.Stop(); } catch (Exception __ex) { AppLog.Catch("ui", "背景材质", __ex, LogLevel.Debug); }
                        Check();
                    };
                    timer.Start();
                    return;
                }

                PendingVerify.Remove(hwnd);
                PortLog.Step($"背景材质: {label} → 复核 {attempt} 次仍未兑现（实际 {actual}，"
                             + $"D3D11={(GpuInfo.IsD3D11Available ? "可用" : "不可用")}）");
                onFailed();
            }
            catch (Exception ex)
            {
                PendingVerify.Remove(hwnd);
                Core.AppLog.Catch("backdrop", $"复核 {label} 材质生效情况", ex, Core.LogLevel.Debug);
            }
        }

        void OnOpened(object? sender, EventArgs e)
        {
            try { win.Opened -= OnOpened; } catch (Exception __ex) { AppLog.Catch("ui", "背景材质", __ex, LogLevel.Debug); }
            Avalonia.Threading.Dispatcher.UIThread.Post(
                Check, Avalonia.Threading.DispatcherPriority.Background);
        }

        try
        {
            if (win.IsVisible)
                Avalonia.Threading.Dispatcher.UIThread.Post(
                    Check, Avalonia.Threading.DispatcherPriority.Background);
            else
                win.Opened += OnOpened;
        }
        catch (Exception __ex) { AppLog.Catch("ui", "背景材质", __ex, LogLevel.Debug); }
    }

    /// <summary>
    /// Win10 合成亚克力的**显示后复核**。
    ///
    /// <para>
    /// 合成面（WinUiComposition + <c>BlurEffect.Acrylic</c>）要等窗口显示之后才存在，
    /// 构造期读到的一定是旧值。兑现了就保持透明；没兑现就强制重建一次透明管线再判，
    /// 仍不行则退纯色（不透明成品色，远好过"透明裸奔"那层清晰的壁纸）。
    /// ⚠️ 不走 <c>AccentPolicy</c>：窗口是 <c>WS_EX_NOREDIRECTIONBITMAP</c> 且自绘边框
    /// 处理过 <c>WM_NCCALCSIZE</c>，会让它"返回成功但没有模糊"。
    /// </para>
    /// </summary>
    private static void ScheduleAcrylicVerify(Window win, Panel? root, IntPtr hwnd)
    {
        ScheduleTransparencyVerify(win, hwnd, "acrylic 合成背板",
            WindowTransparencyLevel.AcrylicBlur,
            onRebuild: () =>
            {
                // 平台在显示前那次声明失败了，提示值没变的话它不会重新评估 ——
                // 先把提示降到 None 再升回去，强制 Win32 端重建透明管线。
                EnableAvaloniaTransparency(win, WindowTransparencyLevel.None);
                EnableAvaloniaTransparency(win,
                    WindowTransparencyLevel.AcrylicBlur,
                    WindowTransparencyLevel.Transparent,
                    WindowTransparencyLevel.None);
                win.Background = Brushes.Transparent;
                if (root is not null) root.Background = null;
            },
            onVerified: () =>
            {
                // 兑现后保持透明：ApplyWin10Acrylic 已把 Background/root 设好，无需再动。
            },
            onFailed: () =>
            {
                PortLog.Step("背景材质: acrylic → 合成背板不可用；"
                    + "Avalonia 的 WinUIComposition 只能架在 ANGLE 上 → 纯色");
                // 兜底：远程会话走壁纸模糊，其余退纯色（收掉透明意图由两者内部完成，
                // 否则平台之后真兑现了亚克力，会和这层底叠在一起）。
                SystemMaterialUnavailable(win, root, hwnd, "acrylic");
            });
    }

    /// <summary>
    /// 按顺序把 <c>DWMWA_SYSTEMBACKDROP_TYPE</c> 设成列表里第一个 DWM 接受的类型，
    /// 返回被接受的那个（<c>DWMSBT_*</c>）；全被拒绝返回 0。
    /// </summary>
    /// <remarks>
    /// DWM 对不认识的枚举值返回 <c>E_INVALIDARG</c>，这是判断「这台系统的 build 到底支持到哪一档」
    /// 的唯一可靠办法 —— 只能靠试。注意：返回成功只代表 DWM 收下了，不代表画得出来
    /// （虚拟显卡会照收、然后只画兜底色），那种情况由 <see cref="OsInfo.DwmMaterialsAvailable"/> 先挡。
    /// </remarks>
    private static int TrySetDwmBackdrop(IntPtr hwnd, params int[] types)
    {
        foreach (var type in types)
        {
            try
            {
                var v = type;
                if (NativeMethods.DwmSetWindowAttribute(
                        hwnd, NativeMethods.DWMWA_SYSTEMBACKDROP_TYPE, ref v, sizeof(int)) == 0)
                    return type;
            }
            catch { /* 下一个 */ }
        }
        return 0;
    }

    /// <summary>背板类型的可读名，只用于日志。</summary>
    private static string DwmBackdropName(int type) => type switch
    {
        2 => "Mica",
        3 => "Acrylic",
        4 => "MicaAlt",
        _ => "Unknown",
    };

    /// <summary>Win7 的「毛玻璃」：blur-behind + 玻璃边框延伸。</summary>
    private static bool TryApplyAeroBlur(IntPtr hwnd)
    {
        try
        {
            var bb = new NativeMethods.DWM_BLURBEHIND
            {
                dwFlags = NativeMethods.DWM_BB_ENABLE,
                fEnable = true,
                hRgnBlur = IntPtr.Zero,          // 整个窗口
                fTransitionOnMaximized = true
            };
            var hr = NativeMethods.DwmEnableBlurBehindWindow(hwnd, ref bb);
            if (hr != 0) return false;

            // 玻璃边框铺满，模糊才盖住整个客户区
            var margins = new NativeMethods.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            NativeMethods.DwmExtendFrameIntoClientArea(hwnd, ref margins);
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Avalonia 侧需要声明「我允许平台给我透明/模糊」，否则窗口会被强制刷成不透明底，
    /// DWM 的材质就被盖住了。声明失败不算致命，照常继续。
    ///
    /// ⚠️ 列表**按优先级**尝试，平台会取第一个它能兑现的级别 —— 所以列表内容决定 Avalonia 自己
    ///    走哪条实现：
    ///    · DWM 背板（Win11 Mica / 亚克力）：<b>只能给 Transparent</b>。给 AcrylicBlur 会让 Avalonia
    ///      自己去调 AccentPolicy，Win11 上那是"返回成功但没有模糊"的脏玻璃，还会把刚设好的
    ///      DWM 背板盖掉（2026-10-30 实测：选亚克力整窗发灰、顶部标题区发黑）。
    ///    · Win10 亚克力：给 AcrylicBlur（Avalonia 在 Win10 上走 WinUI 合成背板），
    ///      再读 <see cref="Window.ActualTransparencyLevel"/> 确认平台真的兑现了。
    ///    · Win8 Aero：给 Blur。
    /// </summary>
    private static void EnableAvaloniaTransparency(Window win, params WindowTransparencyLevel[] levels)
    {
        try
        {
            win.TransparencyLevelHint = levels;

            // 真机排障凭证：Win10 亚克力"有没有真上"就看这一行 ——
            // 实际级别不是 AcrylicBlur 时窗口没有材质，代码会退纯色/AccentPolicy。
            PortLog.Step($"透明级别: 提示 [{string.Join(",", levels)}] → 实际 {win.ActualTransparencyLevel}");
        }
        catch { /* 平台不支持时忽略 */ }
    }

    /// <summary>
    /// Win11 浮窗专用：把窗口底色与透明回退色都压成**全透**。
    ///
    /// <para>
    /// ── 为什么需要（2026-10-15 实测 Win11 26200）────────────────────────
    /// 无边框浮窗（WS_POPUP + WS_EX_NOREDIRECTIONBITMAP）的内容由 DWM 直接合成、
    /// **没有重定向表面，DWM 无视 SetWindowRgn**（应用日志"裁剪成功"、像素纹丝不动）——
    /// 区域裁剪在这类窗口上是死路。同时 Avalonia 的实际透明级别落到 None 时会把
    /// <c>TransparencyBackgroundFallback</c>（白）刷成窗口底色，面板圆角与窗口矩形
    /// 之间的月牙缝就漏出一条白边。
    /// </para>
    ///
    /// <para>
    /// 解法 = 圆角改由**内容自身的 alpha** 完成：底色全透后月牙 alpha=0，
    /// DWM 合成时直接露出桌面，配合面板自己的 CornerRadius 得到干净的圆角。
    /// 只该在 Win11+ 上调（Win7/10 靠区域裁剪，底色要保住成品色防白闪）。
    /// </para>
    /// </summary>
    public static void EnablePerPixelCorners(Window win)
    {
        try
        {
            win.Background = Brushes.Transparent;
            win.TransparencyBackgroundFallback = Brushes.Transparent;
        }
        catch { /* 属性设不上就算了：顶多月牙还是白的，不影响功能 */ }

        // accent 毛玻璃（若生效）会把整个窗口矩形垫上 60% 白的雾 —— 面板虽是实色看不见它，
        // 四角月牙却会透出奶白。Win11 浮窗的面板全是实色，毛玻璃毫无收益，直接关掉，
        // 月牙才是干净的「透出桌面」。
        try
        {
            var hwnd = TryGetHwnd(win);
            var fn = hwnd != IntPtr.Zero ? GetSetComposition() : null;
            if (fn is null) return;
            var policy = new NativeMethods.ACCENTPOLICY
            {
                AccentState = NativeMethods.ACCENT_DISABLED,
                AccentFlags = 0,
                GradientColor = 0,
                AnimationId = 0
            };
            var size = Marshal.SizeOf<NativeMethods.ACCENTPOLICY>();
            var ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(policy, ptr, false);
                var data = new NativeMethods.WINDOWCOMPOSITIONATTRIBDATA
                {
                    Attribute = NativeMethods.WCA_ACCENT_POLICY,
                    Data = ptr,
                    SizeOfData = size
                };
                fn(hwnd, ref data);
            }
            finally { Marshal.FreeHGlobal(ptr); }
        }
        catch { /* 关不掉顶多月牙带雾，不影响功能 */ }
    }

}
