using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class TypedownWindow : Window
{
    // ── 查找替换（浮层在宿主，匹配在编辑器） ────────────────────

    private void Find_Click(object? sender, RoutedEventArgs e)
    {
        FindBar.IsVisible = true;
        FindBox.Focus();
        FindBox.SelectAll();
        _bridge?.Send("SearchOpenChange", new { open = 1 });
    }

    private void FindClose_Click(object? sender, RoutedEventArgs e)
    {
        FindBar.IsVisible = false;
        _bridge?.Send("SearchOpenChange", new { open = 0 });
        FocusEditor();
    }

    private void FindBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            StepSearch("next");
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            FindClose_Click(sender, e);
            e.Handled = true;
        }
    }

    private void FindNext_Click(object? sender, RoutedEventArgs e) => StepSearch("next");

    private void FindPrev_Click(object? sender, RoutedEventArgs e) => StepSearch("prev");

    private void StepSearch(string action)
    {
        if (_bridge is null) return;

        PushSearch();
        _bridge.Send("Find", new { action });
    }

    /// <summary>把查找词与选项推给编辑器。选项先固定为默认：区分大小写 / 整词 / 正则都不开。</summary>
    private void PushSearch()
    {
        _bridge?.Send("Search", new
        {
            value = FindBox.Text,
            opt = new
            {
                searchIsCaseSensitive = false,
                searchIsWholeWord = false,
                searchIsRegexp = false,
            },
        });
    }

    private void Replace_Click(object? sender, RoutedEventArgs e) => DoReplace(true);

    private void ReplaceAll_Click(object? sender, RoutedEventArgs e) => DoReplace(false);

    private void DoReplace(bool single)
    {
        if (_bridge is null || string.IsNullOrEmpty(FindBox.Text)) return;

        _bridge.Send("Replace", new
        {
            searchValue = FindBox.Text,
            value = ReplaceBox.Text,
            opt = new
            {
                isSingle = single,
                searchIsCaseSensitive = false,
                searchIsWholeWord = false,
                searchIsRegexp = false,
            },
        });
    }

    private void FocusEditor()
    {
        try
        {
            _ = _web?.Core?.ExecuteScriptAsync(
                "document.querySelector('.muya-editor')?.focus()");
        }
        catch (Exception __ex) { AppLog.Catch("ui", "TypedownWindow.Find", __ex, LogLevel.Debug); }
    }

    // ── 复制 ────────────────────────────────────────────────────

    private async void CopyPlain_Click(object? sender, RoutedEventArgs e)
    {
        if (_bridge is null) return;

        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null) return;
            await clipboard.SetTextAsync(_bridge.Markdown);
        }
        catch (Exception ex)
        {
            AppLog.Warn("markdown", "复制纯文本失败：" + ex.Message);
        }
    }
}
