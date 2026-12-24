using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Win32;
using AvaloniaDialog = FluentAvalonia.UI.Controls.ContentDialog;
using Win32TrayIcon = ClassSoftwareHub.Desktop.Services.TrayIcon;

namespace ClassSoftwareHub.Desktop;

/// <summary>
/// MainWindow 的**窗口外观与网页桥接**：标题栏占位、自绘标题栏区域、窗口拖动/最大化、主题与背景、网页透明/缩放。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>
    /// 把右侧标题栏占位（系统按钮宽度）报给网页。
    /// ⚠️ 移植说明：原版从 <c>AppWindow.TitleBar.RightInset/LeftInset/Height</c> 取真实值；
    ///    Avalonia 没有这套 API，这里按 <c>SystemOverlay</c> 的常见值给个近似（并与缩放对齐）。
    ///    因为网页只出现在 WebSheet 浮层里，这个值仅用于网页顶栏留白，近似即可。
    /// </summary>
    private void SendCaptionInsets()
    {
        try
        {
            var scale = GetScale();
            // 系统画三大金刚时右侧占位 ≈138；自绘模式下是「主题切换键 + 三个 46dip 方块」≈188
            var right = UseExtendedTitleBar ? 138d : 188d;
            _bridge.Send("shell.captionInset", new
            {
                value = right,
                height = ShellConfig.TitleBarHeight,
                left = 0d,
                scale
            });
        }
        catch (Exception __ex) { AppLog.Catch("app", "MainWindow.WindowChrome", __ex, LogLevel.Debug); }
    }

    private void RequestTitlebarRegions()
        => _ = ExecuteScriptAsync("window.cshShell && window.cshShell.post('titlebarUpdate');");

    // ============================================================
    // 拖动 / 最大化
    // ============================================================

    /// <summary>
    /// 网页判定「这里是空白拖动区」后调用：
    /// ReleaseCapture() 释放鼠标捕获，再 SendMessage(WM_NCLBUTTONDOWN, HTCAPTION) 把事件重定向到非客户区，
    /// 交给系统的窗口拖动机制（含贴边、双击最大化）。
    ///
    /// ⚠️ 与 PORTING.md 说的 <c>Window.BeginMoveDrag(PointerPressedEventArgs)</c> 的区别：
    ///    那条 API 需要一个指针事件参数，而本方法是从**网页桥接消息**里调用的（没有事件参数）；
    ///    原版这里本来就是 Win32 做法，且在 Win7 上完整可用，所以照搬原版实现（语义一字不差）。
    /// </summary>
    public void BeginWindowDrag()
    {
        try
        {
            var hwnd = TryGetHwnd();
            if (hwnd == IntPtr.Zero) return;
            NativeMethods.ReleaseCapture();
            NativeMethods.SendMessage(hwnd, NativeMethods.WM_NCLBUTTONDOWN, new IntPtr(NativeMethods.HTCAPTION), IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("window", "拖动主窗口", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>双击空白区：在 Maximize / Restore 间切换。</summary>
    public void ToggleWindowMaximize() => HandleWindowCommand("toggleMaximize");

    /// <summary>
    /// 网页算好的「可拖动矩形」。
    /// 默认不注册成原生 caption 区域（按规格书走网页→原生消息），
    /// 但保留开关 settings.NativeCaptionRegions 以便对比手感。
    /// </summary>
    public void ApplyTitleBarRegions(JsonObject payload)
    {
        _webCaptionRects.Clear();

        if (_settings.Current.NativeCaptionRegions)
        {
            var scale = GetScale();
            if (payload["caption"] is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (item is not JsonObject o) continue;
                    var x = Num(o, "x");
                    var y = Num(o, "y");
                    var w = Num(o, "w");
                    var h = Num(o, "h");
                    if (w < 8 || h < 8) continue;
                    _webCaptionRects.Add(new Rect(x * scale, y * scale, w * scale, h * scale));
                }
            }
        }

        ApplyCaptionRegions();
    }

    private static double Num(JsonObject o, string key)
    {
        try { return o[key]?.GetValue<double>() ?? 0; }
        catch { return 0; }
    }

    /// <summary>网页上报主题：原生跟着走（系统按钮颜色对齐）。</summary>
    public void OnWebThemeReported(string theme)
    {
        if (string.IsNullOrWhiteSpace(theme)) return;
        var normalized = theme.Trim().ToLowerInvariant();
        if (normalized is not ("light" or "dark")) return;

        _themeFromWeb = true;
        var variant = normalized == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        if (RequestedThemeVariant != variant)
        {
            // 网页驱动的主题：直接设本窗口（Window 是 TopLevel，有 RequestedThemeVariant）
            RequestedThemeVariant = variant;
            if (_settings.Current.Backdrop == "solid")
                RootGrid.Background = new SolidColorBrush(FallbackSolidColor());
            else
                ApplyBackdrop(_settings.Current.Backdrop);
            ApplyDarkTitleBar();
        }
    }


    // ============================================================
    // caption 区域（原生侧，可选）
    // ============================================================

    /// <summary>
    /// ⚠️ 移植说明：原版用 WinUI 的 <c>InputNonClientPointerSource.SetRegionRects(Caption, …)</c> 把网页上报的
    ///    拖动区注册成原生 caption；**Avalonia 没有等价 API**。这里保留字段与解析逻辑（配置开关仍能记录用户意图），
    ///    但注册动作退化为 no-op —— 拖动完全走「网页判断 + 桥接消息」的规格书路径（原版默认路径）。
    /// </summary>
    private void ApplyCaptionRegions()
    {
        // no-op（见方法注释）。保留 _webCaptionRects 供排障时查看。
    }

    // ============================================================
    // 外观：背景（亚克力 / Mica / 纯色）与主题
    // ============================================================

    /// <summary>切换背景材质（网页 / 设置页调）。</summary>
    public void SetBackdrop(string kind)
    {
        ApplyBackdrop(kind);
        _settings.Save();
    }

    /// <summary>
    /// 窗口背景：一律交给 <see cref="Backdrop.Apply"/>（Win11 云母 / Mica Alt → Win10 合成亚克力
    /// → Win8 Aero 毛玻璃 → 纯色；Win7 固定壁纸模糊，系统材质画不出来时也退纯色）。
    /// ⚠️ 不要在这里自己写 SystemBackdrop 等价逻辑，也别绕过 Backdrop 直接调 DWM。
    /// </summary>
    private void ApplyBackdrop(string kind)
    {
        // ── 自定义背景图（2026-11-27）────────────────────────────────────
        // 先把系统材质关干净（否则亚克力/云母会在图上再糊一层，图就发灰），再把图铺到底层。
        if (string.Equals(kind, "image", StringComparison.OrdinalIgnoreCase))
        {
            BackdropTheme.Apply(this, RootGrid, "solid", primaryWindow: true);
            var ok = Platform.BackdropImage.ApplyTo(RootGrid, this);
            if (!ok)
            {
                // 图没了/读不到：别把窗口留成一片白，退回亚克力并把设置修正回来
                AppLog.Warn("appearance", "背景图不可用，退回亚克力（检查设置里的图片路径）");
                _settings.Current.Backdrop = "acrylic";
                ApplyBackdrop("acrylic");
                return;
            }
            _settings.Current.Backdrop = "image";        // 别写 applied（那是 solid）
            Shell?.SetNavVeil(true);                     // 左侧导航压一层蒙版：照片不抢字
            _bridge.Send("shell.backdropChanged", new { value = "image" });
            return;
        }

        Shell?.SetNavVeil(false);                        // 非图片模式：撤掉导航蒙版，别把材质压灰

        // ⚠️ 走 BackdropTheme 而不是 Backdrop：Win10 的亚克力着色必须跟深浅色走
        //    （Backdrop 里写死 60% 白，深色下会糊成奶白雾），顺带补深色标题栏。
        //    primaryWindow: true —— 只有主窗口能接受「整窗全透明 + 清空根面板底色」，
        //    浮窗那样做在 Win10 上会整个消失（见 Backdrop.ApplyWin10Acrylic）。
        var applied = BackdropTheme.Apply(this, RootGrid, kind, primaryWindow: true);
        _settings.Current.Backdrop = applied;
        _bridge.Send("shell.backdropChanged", new { value = applied });
    }

    /// <summary>
    /// Win10 1809+ 的 <c>DWMWA_USE_IMMERSIVE_DARK_MODE</c>：深色主题下把窗口外圈
    /// 那条系统边框 / 系统绘制的部分切成深色。Win11 上也有效，Win7/8 上是空操作。
    /// </summary>
    private void ApplyDarkTitleBar()
    {
        try
        {
            var hwnd = TryGetHwnd();
            if (hwnd != IntPtr.Zero)
                WindowChrome.SetDarkMode(hwnd, RootGrid.ActualThemeVariant == ThemeVariant.Dark);
        }
        catch (Exception __ex) { AppLog.Catch("app", "MainWindow.WindowChrome", __ex, LogLevel.Debug); }
    }

    private Color FallbackSolidColor()
        => RootGrid.ActualThemeVariant == ThemeVariant.Dark
            ? Color.FromArgb(255, 32, 32, 32)
            : Color.FromArgb(255, 243, 243, 243);

    /// <summary>切换主题（网页 / 设置页调）。</summary>
    public void SetTheme(string theme)
    {
        ApplyTheme(theme, notifyWeb: true);
        _settings.Save();
    }

    private void ApplyTheme(string theme, bool notifyWeb = false)
    {
        theme = string.IsNullOrWhiteSpace(theme) ? "system" : theme.Trim().ToLowerInvariant();
        _settings.Current.Theme = theme;

        // ⚠️ 实测核验：RequestedThemeVariant 不在 StyledElement 上，只在 Application / TopLevel / ThemeVariantScope。
        //    本窗口自己是 TopLevel（Window），直接设它即可；再 Notify 一次让登记过的外部组件（侧栏/浮窗/截图窗）一起换。
        //    ⚠️ 本窗口的根必须登记成 **main 作用域**：以前所有根共用一个"当前设置"，
        //    开了「外部组件单独外观」后 Notify 会把外部组件的外观也算给主窗口 —— 浅色主界面上
        //    全是深色那套的白字，整个设置页白底白字看不清（用户截图证实）。
        RequestedThemeVariant = ThemeCompat.Map(theme);
        ThemeCompat.Apply(RootGrid);   // 登记本窗口根（幂等），后续 Notify 才会把它算进去
        ThemeCompat.Notify();

        if (_settings.Current.Backdrop == "solid")
            RootGrid.Background = new SolidColorBrush(FallbackSolidColor());
        else
            ApplyBackdrop(_settings.Current.Backdrop);   // 主题变了 → tint 颜色跟着重算

        ApplyDarkTitleBar();

        Services.ThemeBrush.Probe(RootGrid, "MainWindow.ApplyTheme(" + theme + ")");
        _bridge.Send("shell.themeChanged", new { value = theme, actual = RootGrid.ActualThemeVariant.ToString() });

        if (notifyWeb)
            _bridge.Send("shell.applyWebTheme", new { value = theme });
    }

    public void SetWebTransparent(bool transparent)
    {
        _settings.Current.WebTransparent = transparent;
        _bridge.Send("shell.webTransparent", new { value = transparent });
        _settings.Save();
    }

    public void SetTitleBarColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return;
        try { _settings.Current.TitleBarTint = hex.Trim(); } catch (Exception __ex) { AppLog.Catch("app", "MainWindow.WindowChrome", __ex, LogLevel.Debug); }
    }

    public void SetWebZoom(double zoom)
    {
        _settings.Current.WebZoom = Math.Clamp(zoom, 0.5, 3.0);
        RepositionSheetHost();
        _ = ExecuteScriptAsync(
            $"document.documentElement.style.zoom = '{_settings.Current.WebZoom.ToString(CultureInfo.InvariantCulture)}';");
        _settings.Save();
    }
}
