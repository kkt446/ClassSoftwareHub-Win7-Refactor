using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop.Pages;

public sealed partial class DictionaryPage : PageBase
{
    private void Remember(string word)
    {
        if (word.Length == 0) return;

        var history = App.Settings.Current.DictionaryHistory;
        history.RemoveAll(w => string.Equals(w, word, StringComparison.OrdinalIgnoreCase));
        history.Insert(0, word);

        while (history.Count > HistoryLimit) history.RemoveAt(history.Count - 1);

        App.Settings.Save();
        RenderHistory();
    }

    private void RenderHistory()
    {
        var history = App.Settings.Current.DictionaryHistory;

        HistoryPanel.Children.Clear();
        foreach (var word in history)
        {
            // 老存档里可能还有整句，一条长句能把整块撑开 —— 超过 18 个字就截断显示
            var label = word.Length > 18 ? word[..18] + "…" : word;

            var item = new Button
            {
                Content = label,
                FontSize = 13,
                Padding = new Thickness(0, 2, 0, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = ThemeBrush.Get(this, "AccentTextFillColorPrimaryBrush"),
                Tag = word,
            };
            ToolTip.SetTip(item, word);

            var captured = word;
            item.Click += (_, _) => _ = SearchWordAsync(captured);
            HistoryPanel.Children.Add(item);
        }

        HistoryBlock.IsVisible = history.Count > 0;
    }

    /// <summary>清空最近查询。不弹确认 —— 这里存的是"查过哪些词"，丢了没有代价，多一次确认反而烦。</summary>
    private void ClearHistory_Click(object? sender, RoutedEventArgs e)
    {
        App.Settings.Current.DictionaryHistory.Clear();
        App.Settings.Save();
        RenderHistory();
    }

    private void RenderSamples()
    {
        SamplePanel.Children.Clear();
        foreach (var word in Samples)
        {
            var chip = new Button
            {
                Content = word,
                FontSize = 12.5,
                Padding = new Thickness(12, 5, 12, 5),
                CornerRadius = new CornerRadius(14)
            };

            var captured = word;
            chip.Click += (_, _) => _ = SearchWordAsync(captured);
            SamplePanel.Children.Add(chip);
        }
    }
}
