using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop;

/// <summary>
/// <see cref="MainWindow"/> 的**应用内网页浮层**（窗中窗）：打开官网/网页版工具，
/// 从下往上淡入，点遮罩或关闭按钮收起。
///
/// <para>
/// 从 2760 行主文件拆出的第一块（2026-12-11）。这块最值得单独看的原因是
/// **它有三层降级**：WebView2 宿主建不出来 → 退回系统浏览器；
/// 运行时缺失 → 弹「去安装 / 用浏览器打开」对话框；
/// 消息来源不可信 → 直接丢弃（<c>IsTrustedBridgeSource</c>）。
/// </para>
///
/// <para>
/// ⛔ <c>ShowWebSheet</c> 是 <c>async void</c>：里面逃逸的异常会**直接终止进程**，
/// 所以整个方法体包在 try 里（与仓库其它 async void 事件处理器同一范式）。改这里别去掉外层 try。
/// </para>
public sealed partial class MainWindow
{
    // 应用内网页浮层（官网 / 网页版）：由下往上淡入的「窗中窗」
    // ============================================================

    /// <summary>
    /// 在应用内浮层里打开一个网页（http/https）。缺 WebView2 时退化成「去安装 / 用浏览器打开」。
    ///
    /// ⚠️ 移植说明：网页宿主由 <see cref="Views.WebSheetHost"/>（子窗口 + CoreWebView2）承担，
    ///    它建不出来（没有运行时 / 建窗失败）时会**立刻退回系统浏览器**（原版没有这条，因为原版一定有控件）。
    /// </summary>
    public async void ShowWebSheet(string? url, string? title = null)
    {
        // ⛔ async void 里逃逸的异常会**直接终止进程**（不是抛给调用方）。
        //    这里整个方法体都包在 try 里：外壳转调 Async 版本，与仓库里
        //    其它 async void 事件处理器（如 DictionaryPage.WordBox_TextChanged）同一范式。
        try { await ShowWebSheetAsync(url, title); }
        catch (Exception ex) { Core.AppLog.Catch("web", "打开网页面板", ex); }
    }

    private async Task ShowWebSheetAsync(string? url, string? title)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        var href = url.Trim();

        if (!href.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            OpenExternal(href);   // ms-windows-store: 这类协议只能交给系统
            return;
        }

        if (!_runtime.IsAvailable && !_runtime.Probe())
        {
            await ShowRuntimeMissingDialogAsync(href);
            return;
        }

        _sheetUrl = href;
        if (!string.IsNullOrWhiteSpace(title))
        {
            WebSheetTitle.Text = title!;
        }
        else
        {
            try { WebSheetTitle.Text = new Uri(href).Host; } catch { WebSheetTitle.Text = "网页"; }
        }

        WebSheetRing.IsActive = true;
        WebSheet.IsVisible = true;
        PlaySheetAnimation(show: true);

        try
        {
            if (!_sheetReady)
            {
                var hwnd = TryGetHwnd();
                var host = await Views.WebSheetHost.CreateAsync(hwnd, _runtime);
                if (host is null)
                {
                    // 宿主建不出来 → 别白屏，直接用系统浏览器打开
                    CloseWebSheet();
                    OpenExternal(href);
                    return;
                }

                _sheetHost = host;
                _sheetHost.NavigationStarting += () => Dispatcher.UIThread.Post(() => WebSheetRing.IsActive = true);
                _sheetHost.NavigationCompleted += ok => Dispatcher.UIThread.Post(() =>
                {
                    WebSheetRing.IsActive = false;
                    if (!ok) WebSheetTitle.Text = "网页无法打开";
                });
                _sheetHost.TitleChanged += t => Dispatcher.UIThread.Post(() =>
                {
                    if (!string.IsNullOrWhiteSpace(t)) WebSheetTitle.Text = t;
                });
                _sheetHost.NewWindowRequested += u => Dispatcher.UIThread.Post(() =>
                {
                    if (u.StartsWith("http", StringComparison.OrdinalIgnoreCase)) _sheetHost?.Navigate(u);
                    else OpenExternal(u);
                });
                _sheetHost.WebMessageReceived += (json, source) =>
                {
                    // ⛔ 只认本家站点：浮层里的第三方页面（网盘 / 软件官网）也会执行 shim，
                    //    不校验来源等于把 setAutoStart / setTelemetry / 窗口命令交出去。
                    if (!IsTrustedBridgeSource(source))
                    {
                        Core.AppLog.Warn("bridge", "桥接消息被拒｜原因=来源不是本应用页面｜来源=" + (source ?? "未知"));
                        return;
                    }
                    _bridge.HandleWebMessage(json);
                };

                _sheetReady = true;
            }

            _sheetHost?.Navigate(href);
            RepositionSheetHost();
        }
        catch (Exception ex)
        {
            WebSheetRing.IsActive = false;
            WebSheetTitle.Text = "网页无法打开：" + ex.Message;
        }
    }

    /// <summary>
    /// 桥接消息的来源校验：只接受官网本体/子域与自有服务端点。
    /// 消息地址必须是绝对 http(s)；<c>about:blank</c>、<c>file:</c>、第三方域名一律拒绝。
    /// </summary>
    private static bool IsTrustedBridgeSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;
        return Core.ShellConfig.IsTrustedWebHost(uri.Host);
    }

    /// <summary>把网页宿主摆到 <c>SheetWeb</c> 占位块的位置（父窗口客户区坐标，物理像素）。</summary>
    private void RepositionSheetHost()
    {
        if (_sheetHost is null) return;
        try
        {
            if (!WebSheet.IsVisible) { _sheetHost.Hide(); return; }

            var p = SheetWeb.TranslatePoint(new Point(0, 0), this);
            if (p is null) return;

            var scale = GetScale();
            var size = SheetWeb.Bounds.Size;
            _sheetHost.ShowAt(
                (int)Math.Round(p.Value.X * scale),
                (int)Math.Round(p.Value.Y * scale),
                (int)Math.Round(size.Width * scale),
                (int)Math.Round(size.Height * scale),
                scale);
        }
        catch (Exception __ex) { AppLog.Catch("ui", "主窗口网页浮层", __ex, LogLevel.Debug); }
    }

    /// <summary>显示/收起浮层：位移 + 透明度一起动（由下往上淡入）。</summary>
    private void PlaySheetAnimation(bool show)
    {
        try
        {
            if (show)
            {
                WebSheetCard.Opacity = 0;
                WebSheetShift.Y = 150;
                RunAnim(WebSheetCard, Visual.OpacityProperty, 0, 1, 220, true,
                    () => { WebSheetCard.Opacity = 1; RepositionSheetHost(); });
                RunAnim(WebSheetShift, TranslateTransform.YProperty, 150, 0, 320, true, () => WebSheetShift.Y = 0);
            }
            else
            {
                RunAnim(WebSheetCard, Visual.OpacityProperty, WebSheetCard.Opacity, 0, 160, false,
                    () =>
                    {
                        WebSheetCard.Opacity = 0;
                        WebSheet.IsVisible = false;
                        _sheetHost?.Hide();
                    });
                RunAnim(WebSheetShift, TranslateTransform.YProperty, WebSheetShift.Y, 150, 190, false,
                    () => WebSheetShift.Y = 150);
            }
        }
        catch
        {
            // 动画起不来就直接落值
            WebSheetCard.Opacity = show ? 1 : 0;
            WebSheetShift.Y = show ? 0 : 150;
            WebSheet.IsVisible = show;
            if (show) RepositionSheetHost(); else _sheetHost?.Hide();
        }
    }

    /// <summary>
    /// 起一段属性补间（对应原版的 Storyboard/DoubleAnimation）。
    /// ⚠️ Avalonia 的动画跑完会**回到基准值**，所以这里一律"基准值 = 目标值"：
    ///    调用方在 done 里把基准值写成终值（相当于原版的 FillBehavior.Stop + 先写基准值）。
    /// </summary>
    private static void RunAnim(Animatable target, AvaloniaProperty prop, double from, double to, int ms,
                                bool easeOut, Action? done)
    {
        var anim = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(ms),
            Easing = easeOut ? new CubicEaseOut() : new CubicEaseIn(),
            Children =
            {
                new KeyFrame { Cue = new Cue(0d), Setters = { new Setter(prop, from) } },
                new KeyFrame { Cue = new Cue(1d), Setters = { new Setter(prop, to) } },
            }
        };

        _ = anim.RunAsync(target).ContinueWith(_ =>
        {
            try { Dispatcher.UIThread.Post(() => done?.Invoke()); } catch (Exception __ex) { AppLog.Catch("ui", "主窗口网页浮层", __ex, LogLevel.Debug); }
        });
    }

    private void CloseWebSheet() => PlaySheetAnimation(show: false);

    private void WebSheetClose_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => CloseWebSheet();

    private void WebSheetScrim_Tapped(object? sender, TappedEventArgs e) => CloseWebSheet();

    private void WebSheetExternal_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var url = _sheetUrl;
        try { url = _sheetHost?.Core?.Source ?? url; } catch (Exception __ex) { AppLog.Catch("ui", "主窗口网页浮层", __ex, LogLevel.Debug); }
        OpenExternal(url);
    }
}
