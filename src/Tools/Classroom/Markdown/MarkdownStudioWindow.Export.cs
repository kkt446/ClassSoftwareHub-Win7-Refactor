using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class MarkdownStudioWindow : Window
{
    // ── 导出 ────────────────────────────────────────────────────

    private async void ExportText_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var target = await PickSaveAsync("导出文本", "纯文本", "txt");
            if (string.IsNullOrEmpty(target)) return;

            await File.WriteAllTextAsync(target, MarkdownExport.ToPlainText(EditorText));
        }
        catch (Exception ex) { AppLog.Warn("markdown", "导出文本失败：" + ex.Message); }
    }

    private async void ExportHtml_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var target = await PickSaveAsync("导出 HTML", "网页", "html");
            if (string.IsNullOrEmpty(target)) return;

            var title = string.IsNullOrEmpty(_filePath) ? "未命名" : Path.GetFileNameWithoutExtension(_filePath);
            await File.WriteAllTextAsync(target, MarkdownExport.ToHtml(EditorText, title));
        }
        catch (Exception ex) { AppLog.Warn("markdown", "导出 HTML 失败：" + ex.Message); }
    }

    private async void ExportPdf_Click(object? sender, RoutedEventArgs e)
    {
        // 与旧写作窗同款降级（Win7 的 WebView2 打印通路不可靠）：PDF 退化为 HTML。
        try
        {
            var target = await PickSaveAsync("导出 PDF", "PDF 文档", "html");
            if (string.IsNullOrEmpty(target)) return;

            var title = string.IsNullOrEmpty(_filePath) ? "未命名" : Path.GetFileNameWithoutExtension(_filePath);
            await File.WriteAllTextAsync(target, MarkdownExport.ToHtml(EditorText, title));
            FileStatusText.Text = "已导出 HTML（PDF 需要打印内核，本机不可用）";
        }
        catch (Exception ex) { AppLog.Warn("markdown", "导出 PDF 失败：" + ex.Message); }
    }

    private async Task<string?> PickSaveAsync(string title, string typeName, string ext)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return null;

        var file = await top.StorageProvider.SaveFilePickerAsync(
            new Avalonia.Platform.Storage.FilePickerSaveOptions
            {
                Title = title,
                SuggestedFileName = string.IsNullOrEmpty(_filePath) ? "未命名" : Path.GetFileNameWithoutExtension(_filePath),
                DefaultExtension = ext,
                FileTypeChoices = new[]
                {
                    new Avalonia.Platform.Storage.FilePickerFileType(typeName)
                        { Patterns = new[] { $"*.{ext}" } },
                },
            });
        return file?.Path.LocalPath;
    }

    private void Editor_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.S && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            _ = SaveAsync(false);
        }
    }
}
