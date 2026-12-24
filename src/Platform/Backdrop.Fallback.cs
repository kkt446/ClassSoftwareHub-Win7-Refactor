using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Platform;

public static partial class Backdrop
{
    /// <summary>
    /// 系统材质画不出来时的统一出口：**远程会话用壁纸模糊，其余退纯色**。
    ///
    /// <para>
    /// 远程桌面 / 远程协助 / 云桌面里 DWM 不绘制系统材质（窗口会变成一块死色），
    /// 但这类会话的桌面画面是本地合成的、壁纸清晰可读，所以壁纸模糊底在这里效果接近真材质，
    /// 比整窗纯色好看且不突兀。其余原因（虚拟显卡、系统「透明效果」被关）没有这个前提，
    /// 一律退纯色。
    /// </para>
    /// </summary>
    private static string SystemMaterialUnavailable(Window win, Panel? root, IntPtr hwnd, string kind)
    {
        if (OsInfo.IsRemoteSession) return Frosted(win, root, hwnd, kind);
        return SolidFallback(win, root, kind);
    }

    /// <summary>
    /// 系统材质画不出来时的最终兜底：**纯色**。
    ///
    /// <para>只有 <see cref="SystemMaterialUnavailable"/> 的非远程会话分支会走到这里。
    /// 远程会话、虚拟显卡、系统「透明效果」被关这几种环境下 DWM 不绘制材质，
    /// 再往上挂背板只会得到「透明但无材质」的脏玻璃（清晰壁纸直接透上来），
    /// 因此这里老实退回不透明成品色，并把原因写进两本日志。</para>
    ///
    /// <para>
    /// ⚠️ 返回值刻意是**传入的 kind**，不是 <c>"solid"</c>：调用方会把它写回设置
    /// （见 MainWindow.ApplyBackdrop），返回 solid 等于「在远程桌面里开一次应用，
    /// 用户的材质偏好就被永久改成纯色」。保持原 kind 才能让环境恢复后自动变回材质。
    /// </para>
    /// </summary>
    private static string SolidFallback(Window win, Panel? root, string kind)
    {
        // 先把透明意图收掉：窗口若还挂着 Transparent，不透明底色会变成「半透明的纯色」——
        // 而且平台之后真兑现了材质，会和这层底叠在一起。
        EnableAvaloniaTransparency(win, WindowTransparencyLevel.None);
        Solid(win, root);

        var why = $"（{OsInfo.DescribeDwmMaterials()}，"
                  + $"D3D11={(GpuInfo.IsD3D11Available ? "可用" : "不可用")}）";
        Core.AppLog.Info("backdrop", $"材质降级｜目标={kind}｜实际=纯色｜原因=系统材质不可用"
            + $"｜判据={OsInfo.DescribeDwmMaterials()}｜D3D11={(GpuInfo.IsD3D11Available ? "可用" : "不可用")}");
        return kind;
    }

    /// <summary>
    /// 壁纸模糊底色：给**拿不到任何系统材质**的系统与会话兜底。
    ///
    /// <para>
    /// Win7 上 DWM 不给模糊，真透明只会让背后的桌面清晰地透上来 —— 观感是「透」而不是「材质」。
    /// 这里改用 <see cref="FrostedGlass"/> 生成的不透明位图（壁纸缩小重采样 + 主题色罩）作为窗口底色：
    /// 一次静态绘制，与纯色底同一量级，没有计时器、抓屏和逐帧重算。
    /// </para>
    /// <para>
    /// 服务对象：**Win7、Win10 1507–1709、远程会话**。前两者系统本身没有材质能力；
    /// 远程会话里 DWM 不绘制材质，但桌面画面是本地合成的、壁纸清晰可读，磨砂底效果接近真材质。
    /// Win10 1803+ / Win11 有能力上原生材质，不走这里；只有虚拟显卡、系统「透明效果」被关
    /// 这类「有能力却画不出来」的环境才退纯色，见 <see cref="SystemMaterialUnavailable"/>。
    /// </para>
    /// <para>
    /// 不修改 <see cref="Window.TransparencyLevelHint"/>：主窗口圆角依赖既有的合成/区域裁剪路径，
    /// 动它会改变窗口的合成方式。底色位图本身不透明，透明通道留着也不影响观感。
    /// </para>
    /// 壁纸不可用（纯色桌面 / 文件丢失）时退回 <see cref="Translucent"/>。
    /// </summary>
    private static string Frosted(Window win, Panel? root, IntPtr hwnd, string kind)
    {
        var dark = win.ActualThemeVariant == ThemeVariant.Dark;

        // ⛔ 不能同步解码：MainWindow 在构造期（UI 线程、首帧之前）调到这里，
        //    4K 壁纸的解码 + 两次重采样会卡住首帧。先铺不透明成品色占位，
        //    解码完成后回到 UI 线程替换画刷并刷新。
        Solid(win, root);

        FrostedGlass.TryCreateAsync(dark, brush =>
        {
            if (brush is null)
            {
                // 壁纸不可用（纯色桌面 / 文件丢失）→ 半透明底（其内部同样是延后复核）。
                Translucent(win, root, hwnd, kind);
                return;
            }

            try
            {
                win.Background = brush;
                // 透明拿不到时露出来的是这一层，必须是不透明的成品色
                win.TransparencyBackgroundFallback = new SolidColorBrush(dark
                    ? Color.FromArgb(255, 32, 32, 32)
                    : Color.FromArgb(255, 243, 243, 243));
                if (root is not null) root.Background = null;
                // 换画刷后主动标脏重绘（Background 变更本身也会触发失效，这里确保立刻刷新一帧）
                try { win.InvalidateVisual(); } catch (Exception __ex) { AppLog.Catch("ui", "背景材质降级", __ex, LogLevel.Debug); }
            }
            catch
            {
                Solid(win, root);
            }
        });

        // 同一条也写进 app.log：这是「为什么没有云母/亚克力」的唯一答案，
        // 以前只在 port.log 里，用户交上来的主日志看不出来。
        Core.AppLog.Info("backdrop", $"材质降级｜目标={kind}｜实际=壁纸模糊底色（异步生成）｜原因=系统材质不可用"
            + $"｜判据={OsInfo.DescribeDwmMaterials()}｜D3D11={(GpuInfo.IsD3D11Available ? "可用" : "不可用")}");
        return kind;
    }

    /// <summary>
    /// 半透明实色底：**真透明窗口 + 半透明设计色罩**。
    ///
    /// <para>两处调用点：</para>
    /// <list type="bullet">
    ///   <item>Win7 壁纸不可用（纯色桌面 / 壁纸文件丢失）—— 没有壁纸可模糊，让桌面真的透上来；</item>
    ///   <item>Win10 浮窗 —— 合成背板对浮窗不可依赖（清空根底色后合成面没画出来就是整窗消失）。</item>
    /// </list>
    ///
    /// <para>
    /// ⚠️ 罩子必须自己给：内容层的 Fluent 画笔本身就是半透明的，没有底色会糊成一片、字都看不清。
    /// 连透明都拿不到时退回纯色。
    /// </para>
    /// </summary>
    private static string Translucent(Window win, Panel? root, IntPtr hwnd, string kind)
    {
        var none = NativeMethods.DWMSBT_NONE;
        NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_SYSTEMBACKDROP_TYPE, ref none, sizeof(int));

        EnableAvaloniaTransparency(win,
            WindowTransparencyLevel.Transparent,
            WindowTransparencyLevel.None);

        // ⛔ 不能紧接着读 ActualTransparencyLevel 判成败：构造期透明级别还没异步生效，
        //    Win7 / 浮窗必然读到旧值被误判成失败而落纯色。首帧先铺不透明成品色占位，
        //    等窗口显示后由共用复核回调换成半透明罩（与 Acrylic 同一套延后复核）。
        Solid(win, root);

        ScheduleTransparencyVerify(win, hwnd, $"{kind} 半透明底",
            WindowTransparencyLevel.Transparent,
            onRebuild: () =>
            {
                // 提示值没变时平台不会重新评估，先降到 None 再升回去强制重建透明管线。
                EnableAvaloniaTransparency(win, WindowTransparencyLevel.None);
                EnableAvaloniaTransparency(win,
                    WindowTransparencyLevel.Transparent,
                    WindowTransparencyLevel.None);
            },
            onVerified: () => ApplyTranslucentBrush(win, root, kind),
            onFailed: () =>
            {
                // 连透明都拿不到 → 老实退纯色，别留一块"透明无底"的脏玻璃。
                Solid(win, root);
                PortLog.Step($"材质: {kind} 半透明底 → 透明级别未兑现，保持纯色");
            });

        return kind;
    }

    /// <summary>复核兑现后，在 UI 线程把窗口底色换成半透明罩。</summary>
    private static void ApplyTranslucentBrush(Window win, Panel? root, string kind)
    {
        try
        {
            // 透明度定在 0xE6：没有模糊时，背后的桌面/窗口是**清晰**透上来的，罩子一薄就成重影
            // （实测 0xB0 后面窗口的文件名肉眼可读），一厚就退回纯色、看不出材质（实测 0xF7）。
            // 0xE6 在本机壁纸上只剩一层淡色晕，观感与同机任务栏（同样只有透明、没有模糊）一致。
            var dark = win.ActualThemeVariant == ThemeVariant.Dark;
            win.Background = new SolidColorBrush(dark
                ? Color.FromArgb(0xE6, 32, 32, 32)
                : Color.FromArgb(0xE6, 243, 243, 243));
            // 透明拿不到时露出来的是这一层，必须是不透明的成品色（默认白）
            win.TransparencyBackgroundFallback = new SolidColorBrush(dark
                ? Color.FromArgb(255, 32, 32, 32)
                : Color.FromArgb(255, 243, 243, 243));
            if (root is not null) root.Background = null;
            PortLog.Step($"材质: {kind} → 半透明底色（透明级别显示后复核已兑现）");
        }
        catch (Exception __ex) { AppLog.Catch("ui", "背景材质降级", __ex, LogLevel.Debug); }
    }

    /// <summary>纯色兜底：与原版同一套色值（深 32,32,32 / 浅 243,243,243）。</summary>
    private static void Solid(Window win, Panel? root)
    {
        try
        {
            var dark = win.ActualThemeVariant == ThemeVariant.Dark;
            var brush = new SolidColorBrush(dark
                ? Color.FromArgb(255, 32, 32, 32)
                : Color.FromArgb(255, 243, 243, 243));

            win.Background = brush;

            // ⚠️ 2026-10-15：回退底色一并刷成品色。
            //    窗口的实际 TransparencyLevel 拿不到透明时（Win7 恒为 None），窗口底由
            //    TransparencyBackgroundFallback 决定，而它默认是**白色** ——
            //    圆角月牙、被内容盖不到的边缘都会露这一层白，即用户报的"白角白边"。
            //    刷成品色后即便兜底层露出来，也是与面板同色，观感上不再是白。
            //    本来就不透明的窗口（用户选 solid / 材质全失败）设它没有任何副作用。
            win.TransparencyBackgroundFallback = brush;

            if (root is not null) root.Background = brush;
        }
        catch (Exception __ex) { AppLog.Catch("ui", "背景材质降级", __ex, LogLevel.Debug); }
    }

    /// <summary>读设置里主窗口选的那个背景（读不到按亚克力）。</summary>
    private static string SettingBackdrop()
    {
        try
        {
            var b = App.Settings.Current.Backdrop;
            return string.IsNullOrWhiteSpace(b) ? "acrylic" : b;
        }
        catch { return "acrylic"; }
    }

    /// <summary>拿原生 HWND。</summary>
    public static IntPtr TryGetHwnd(Window win)
    {
        try
        {
            var handle = win.TryGetPlatformHandle();
            return handle?.Handle ?? IntPtr.Zero;
        }
        catch { return IntPtr.Zero; }
    }

    /// <summary>动态解析 SetWindowCompositionAttribute —— Win7 上 user32 里没有这个导出。</summary>
    private static SetWindowCompositionAttributeDelegate? GetSetComposition()
    {
        if (_compositionProbed) return _setComposition;
        _compositionProbed = true;

        try
        {
            var user32 = LoadLibrary("user32.dll");
            if (user32 == IntPtr.Zero) return null;

            var addr = GetProcAddress(user32, "SetWindowCompositionAttribute");
            if (addr == IntPtr.Zero) return null;

            _setComposition = Marshal.GetDelegateForFunctionPointer<SetWindowCompositionAttributeDelegate>(addr);
        }
        catch
        {
            _setComposition = null;
        }

        return _setComposition;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string lpFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true, BestFitMapping = false)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);
}
