using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

/// <summary>
/// MarkdownToolPage 的**复制与导出**：纯文本/HTML/PDF 导出、保存导出文件、拖入文件打开。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class MarkdownToolPage
{
    // ══════════ 复制 / 导出 ══════════

    private async void CopyPlain_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var clip = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clip is null) return;

            await clip.SetTextAsync(MarkdownExport.ToPlainText(EditorText));
            Flash("已复制纯文本。");
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "复制纯文本");
            Flash("复制失败。");
        }
    }

    private async void ExportText_Click(object? sender, RoutedEventArgs e)
    {
        await SaveExportAsync("文本文件", "txt", MarkdownExport.ToPlainText(EditorText));
    }

    private async void ExportHtml_Click(object? sender, RoutedEventArgs e)
    {
        await SaveExportAsync("HTML 网页", "html",
            MarkdownExport.ToHtml(EditorText, Path.GetFileNameWithoutExtension(DocumentName)));
    }

    /// <summary>
    /// 导出 PDF。上游靠 WebView2 的打印能力；Win7 上没装运行时 / 或控件建不起来时
    /// 明确引导改用 HTML 导出 —— ⛔ 不要静默失败，用户会以为按钮坏了。
    /// </summary>
    private async void ExportPdf_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            Flash("PDF 生成需要浏览器内核，本机不可用；已改为导出 HTML。");
            await SaveExportAsync("HTML 网页", "html",
                MarkdownExport.ToHtml(EditorText, Path.GetFileNameWithoutExtension(DocumentName)));
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "导出 PDF");
            Flash("PDF 生成失败，请改用导出 HTML。");
        }
    }

    private async Task<bool> SaveExportAsync(string typeName, string extension, string content)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return false;

            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出为 " + typeName,
                SuggestedFileName = Path.GetFileNameWithoutExtension(DocumentName)
                                    + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"),
                DefaultExtension = extension,
                FileTypeChoices = new List<FilePickerFileType>
                {
                    new FilePickerFileType(typeName) { Patterns = new[] { "*." + extension } },
                },
            });

            if (file is null) return false;

            await using (var stream = await file.OpenWriteAsync())
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                await writer.WriteAsync(content);

            Flash("已导出：" + file.Path.LocalPath);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "导出失败：" + ex.Message);
            Flash("导出失败，请换一个位置再试。");
            return false;
        }
    }

    // ══════════ 拖放 ══════════

    private void Root_DragOver(object? sender, DragEventArgs e)
    {
        var files = e.Data.GetFiles();
        if (files is null) return;

        e.DragEffects = DragDropEffects.Copy;
    }

    private async void Root_Drop(object? sender, DragEventArgs e)
    {
        try
        {
            var files = e.Data.GetFiles();
            var first = files?.FirstOrDefault(f =>
                Path.GetExtension(f.Path.LocalPath).ToLowerInvariant() is ".md" or ".markdown" or ".txt");

            if (first is null)
            {
                Flash("只支持 Markdown 与文本文件。");
                return;
            }

            if (!await ConfirmDiscardAsync()) return;
            await OpenFileAsync(first.Path.LocalPath);
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "拖入 Markdown 文件");
            Flash("无法读取拖入的文件。");
        }
    }
}
