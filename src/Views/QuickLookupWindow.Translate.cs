using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using ClassSoftwareHub.Desktop.Core.Dictionary;
using Avalonia.Interactivity;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Services.Dictionary;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class QuickLookupWindow : Window
{
    // ── 二、翻译句子 ─────────────────────────────────────────────────────

    private async void Translate_Click(object? sender, RoutedEventArgs e)
    {
        if (_transBusy) return;

        var text = (SentenceBox.Text ?? "").Trim();
        if (text.Length == 0)
        {
            ShowNote(TransNotice, "请先输入要翻译的句子。", InfoBarSeverity.Informational);
            return;
        }

        _transBusy = true;
        TranslateButton.IsEnabled = false;
        HideNote(TransNotice);
        DirectionHint.Text = LexiconFormat.HasChinese(text) ? "中 → 英" : "英 → 中";

        try
        {
            var result = await DictionaryService.LookupAsync(text, QueryModes.Sentence);

            if (result.Translation is { IsEmpty: false })
            {
                TransDirection.Text = result.Translation.DirectionLabel;
                TransProvider.Text = result.Translation.Provider;
                TransTarget.Text = result.Translation.Target;
                TransSource.Text = result.Translation.Source;
                DirectionHint.Text = result.Translation.DirectionLabel;

                TransBlock.IsVisible = true;
                ShowNote(TransNotice, result.Note, InfoBarSeverity.Informational);
            }
            else
            {
                TransBlock.IsVisible = false;
                ShowNote(TransNotice, result.Note, InfoBarSeverity.Warning, result.Error);
            }
        }
        catch (Exception ex)
        {
            AppLog.Exception("dict", ex, "翻译句子");
            ShowNote(TransNotice, "翻译时出错：" + ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _transBusy = false;
            TranslateButton.IsEnabled = true;
        }
    }

    private async void CopyTranslation_Click(object? sender, RoutedEventArgs e)
    {
        var text = TransTarget.Text ?? "";
        if (text.Length == 0) return;

        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                ShowNote(TransNotice, "复制失败：剪贴板不可用。", InfoBarSeverity.Error);
                return;
            }

            await clipboard.SetTextAsync(text);
            ShowNote(TransNotice, "已复制译文。", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            ShowNote(TransNotice, "复制失败：" + ex.Message, InfoBarSeverity.Error);
        }
    }

    // ── 公用 ─────────────────────────────────────────────────────────────

    private static void ShowNote(InfoBar bar, string note, InfoBarSeverity severity, string extra = "")
    {
        if (note.Length == 0 && extra.Length == 0) return;

        bar.Severity = severity;
        bar.Message = extra.Length > 0 ? note + "（" + extra + "）" : note;
        bar.IsVisible = true;
        bar.IsOpen = true;
    }

    private static void HideNote(InfoBar bar)
    {
        bar.IsOpen = false;
        bar.IsVisible = false;
    }
}
