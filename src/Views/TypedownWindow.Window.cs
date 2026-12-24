using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class TypedownWindow
{
    // ── 窗口 ────────────────────────────────────────────────────

    private string DocumentTitle =>
        string.IsNullOrEmpty(_filePath) ? "未命名" : Path.GetFileNameWithoutExtension(_filePath);

    private void UpdateTitle()
    {
        var name = string.IsNullOrEmpty(_filePath) ? "未命名" : Path.GetFileName(_filePath);
        var dirty = _bridge?.IsDirty == true ? " •" : "";
        var title = $"{name}{dirty} — Markdown 文档";

        TitleText.Text = title;
        Title = title;

        FileStatusText.Text = name + (_bridge?.IsDirty == true ? " · 未保存" : "");
    }

    private void UpdateStatus()
    {
        if (_bridge is null) return;

        var text = _bridge.Markdown;
        var lines = text.Length == 0 ? 0 : text.Split('\n').Length;

        var chars = 0;
        foreach (var ch in text)
            if (!char.IsWhiteSpace(ch)) chars++;

        StatusText.Text = $"{lines} 行 · {chars} 字";
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_webClosing || _allowClose || _bridge?.IsDirty != true || _confirming) return;

        // 先拦下来，问完再决定要不要真的关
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

            // 点「关闭」返回 None ＝ 撤销这次关闭，什么都不做。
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

    private void CloseWeb(string reason)
    {
        var web = _web;
        _web = null;
        _bridge = null;

        if (web is null) return;
        try { web.Dispose(); } catch (Exception __ex) { AppLog.Catch("ui", "Typedown 窗口", __ex, LogLevel.Debug); }
        AppLog.Step("markdown", $"网页编辑器已释放（{reason}）");
    }

    // 尺寸与定位照本地 MarkdownWindow 的惯例。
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
            var h = Math.Clamp(780, MinHeight, Math.Max(MinHeight, maxH));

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
            AppLog.Catch("markdown", "定位新版写作窗口", ex, Core.LogLevel.Debug);
        }
    }

    private void CaptionClose_Click(object? sender, RoutedEventArgs e)
    {
        try { Close(); } catch (Exception __ex) { AppLog.Catch("ui", "Typedown 窗口", __ex, LogLevel.Debug); }
    }

    /// <summary>窗口布局变了，子窗口跟着 Host 边框重摆（物理像素）。</summary>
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
        if (_web is null || !_web.IsReady) return;

        try
        {
            // Host 边框相对窗口客户的坐标 + 窗口在屏幕上的位置，换算成物理像素给子窗口。
            var origin = Host.TranslatePoint(new Point(0, 0), this);
            if (origin is not { } p) return;

            var scale = RenderScaling > 0 ? RenderScaling : 1.0;
            var px = Position;
            var x = px.X + (int)Math.Round(p.X * scale);
            var y = px.Y + (int)Math.Round(p.Y * scale);
            var w = (int)Math.Round(Host.Bounds.Width * scale);
            var h = (int)Math.Round(Host.Bounds.Height * scale);

            _web.ShowAt(x, y, w, h, scale);
        }
        catch { /* 摆不上去就当作没显示 */ }
    }
}
