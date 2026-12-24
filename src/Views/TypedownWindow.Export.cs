using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class TypedownWindow : Window
{
    // ── 导出 ────────────────────────────────────────────────────

    private async void ExportHtml_Click(object? sender, RoutedEventArgs e)
    {
        if (_bridge is null) return;

        try
        {
            var html = MarkdownExport.ToHtml(_bridge.Markdown, DocumentTitle);

            var target = await PickSaveAsync("导出 HTML", DocumentTitle, "网页", "html");
            if (string.IsNullOrEmpty(target)) return;

            await File.WriteAllTextAsync(target, html);
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "导出 HTML 失败：" + ex.Message);
        }
    }

    private async void ExportText_Click(object? sender, RoutedEventArgs e)
    {
        if (_bridge is null) return;

        try
        {
            var target = await PickSaveAsync("导出文本", DocumentTitle, "纯文本", "txt");
            if (string.IsNullOrEmpty(target)) return;

            await File.WriteAllTextAsync(target, _bridge.Markdown);
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "导出文本失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 导出 PDF（本机为 HTML）。2026-12 对齐上游 dv1.2.5 Typedown 的「导出 PDF」入口
    /// （上游 TypedownWindow.xaml.cs:430-470 走 WebView2 PrintToPdfAsync）。
    /// ⚠️ Win7 平台差异：打印通路不可靠（运行时止于 109、打印到文件依赖系统打印栈）→
    /// 与旧写作页 / 工作台同一降级：导出 HTML 并在状态栏写明，⛔ 不要静默失败。
    /// </summary>
    private async void ExportPdf_Click(object? sender, RoutedEventArgs e)
    {
        if (_bridge is null) return;

        try
        {
            var html = MarkdownExport.ToHtml(_bridge.Markdown, DocumentTitle);

            var target = await PickSaveAsync("导出 PDF（本机为 HTML）", DocumentTitle, "HTML 网页", "html");
            if (string.IsNullOrEmpty(target)) return;

            await File.WriteAllTextAsync(target, html);

            try { FileStatusText.Text = "已导出 HTML（PDF 需要打印内核，本机不可用）"; } catch (Exception __ex) { AppLog.Catch("ui", "TypedownWindow.Export", __ex, LogLevel.Debug); }
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "导出 PDF 失败：" + ex.Message);
        }
    }
    /// <summary>保存位置选择（本地惯例：TopLevel.StorageProvider.SaveFilePickerAsync）。</summary>
    private async Task<string?> PickSaveAsync(string title, string suggestedName, string typeName, string ext)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return null;

        var file = await top.StorageProvider.SaveFilePickerAsync(
            new Avalonia.Platform.Storage.FilePickerSaveOptions
            {
                Title = title,
                SuggestedFileName = suggestedName,
                DefaultExtension = ext,
                FileTypeChoices = new[]
                {
                    new Avalonia.Platform.Storage.FilePickerFileType(typeName)
                        { Patterns = new[] { $"*.{ext}" } },
                },
            });
        return file?.Path.LocalPath;
    }

}
