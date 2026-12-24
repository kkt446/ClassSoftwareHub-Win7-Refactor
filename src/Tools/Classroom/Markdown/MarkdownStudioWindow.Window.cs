using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class MarkdownStudioWindow : Window
{
    // ── 窗口 ────────────────────────────────────────────────────

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_webClosing || _allowClose || !_dirty || _confirming) return;

        e.Cancel = true;
        _confirming = true;

        try
        {
            var dialog = new FluentAvalonia.UI.Controls.ContentDialog
            {
                Title = "尚未保存",
                Content = "文档有未保存的改动。",
                PrimaryButtonText = "保存",
                SecondaryButtonText = "不保存",
                CloseButtonText = "关闭",
                DefaultButton = FluentAvalonia.UI.Controls.ContentDialogButton.Primary,
            };

            var result = await dialog.ShowAsync();
            if (result == FluentAvalonia.UI.Controls.ContentDialogResult.None) return;
            if (result == FluentAvalonia.UI.Controls.ContentDialogResult.Primary && !await SaveAsync(false)) return;

            _allowClose = true;
            _webClosing = true;
            Close();
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "关闭窗口前确认未保存修改");
        }
        finally
        {
            _confirming = false;
        }
    }

    private void ClosePreview()
    {
        var web = _preview;
        _preview = null;
        _core = null;
        _previewReady = false;

        if (web is null) return;

        try { web.Dispose(); } catch (Exception __ex) { AppLog.Catch("app", "MarkdownStudioWindow.Window", __ex, LogLevel.Debug); }
        AppLog.Step("markdown", "工作台预览已释放");
    }

    private void SizeToDefault()
    {
        try
        {
            var work = Screens.Primary?.WorkingArea;
            if (work is null) return;

            var scale = RenderScaling > 0 ? RenderScaling : 1.0;
            var maxW = work.Value.Width / scale - 40;
            var maxH = work.Value.Height / scale - 60;

            var w = Math.Clamp(1080, MinWidth, Math.Max(MinWidth, maxW));
            var h = Math.Clamp(800, MinHeight, Math.Max(MinHeight, maxH));

            ClientSize = new Size(w, h);
        }
        catch (Exception ex)
        {
            AppLog.Catch("markdown", "设置窗口尺寸", ex);
        }
    }

    private void CenterOnScreen()
    {
        try
        {
            var work = Screens.Primary?.WorkingArea;
            if (work is null) return;

            var scale = RenderScaling > 0 ? RenderScaling : 1.0;
            var pw = (int)Math.Round(ClientSize.Width * scale);
            var ph = (int)Math.Round(ClientSize.Height * scale);

            Position = new PixelPoint(
                work.Value.X + Math.Max(0, (work.Value.Width - pw) / 2),
                work.Value.Y + Math.Max(0, (work.Value.Height - ph) / 2));
        }
        catch (Exception ex)
        {
            AppLog.Catch("markdown", "定位工作台窗口", ex, Core.LogLevel.Debug);
        }
    }

    private void CaptionClose_Click(object? sender, RoutedEventArgs e)
    {
        try { Close(); } catch (Exception __ex) { AppLog.Catch("app", "MarkdownStudioWindow.Window", __ex, LogLevel.Debug); }
    }

    /// <summary>窗口布局变了，预览子窗口跟着 PreviewHost 边框重摆（物理像素）。</summary>
    protected override void OnResized(WindowResizedEventArgs e)
    {
        base.OnResized(e);
        Reposition();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Reposition();
    }

    private void Reposition()
    {
        if (_preview is null || !_preview.IsReady) return;
        if (!PreviewHost.IsVisible) { _preview.Hide(); return; }

        try
        {
            var origin = PreviewHost.TranslatePoint(new Point(0, 0), this);
            if (origin is not { } p) return;

            var scale = RenderScaling > 0 ? RenderScaling : 1.0;
            var px = Position;
            var x = px.X + (int)Math.Round(p.X * scale);
            var y = px.Y + (int)Math.Round(p.Y * scale);
            var w = (int)Math.Round(PreviewHost.Bounds.Width * scale);
            var h = (int)Math.Round(PreviewHost.Bounds.Height * scale);

            _preview.ShowAt(x, y, w, h, scale);
        }
        catch { /* 摆不上去就当作没显示 */ }
    }
}
