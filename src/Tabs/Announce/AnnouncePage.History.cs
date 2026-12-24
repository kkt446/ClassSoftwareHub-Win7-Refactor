using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

public sealed partial class AnnouncePage
{
    /// <summary>
    /// 喊话记录（对齐上游 dv1.2.5-insider1.1 表2-1）：结果放在弹窗里看，页面卡片只留一句说明 + 一个按钮
    /// （全应用规约：卡片只放固定内容，结果用弹窗）。支持清空。
    /// ⚠️ 移植：WinUI ContentDialog（XamlRoot / RequestedTheme）→ FluentAvalonia ContentDialog，
    /// 宿主走 <c>ShowAsync(top)</c>（本仓库既有写法）；主题改由 <c>RequestedThemeVariant</c> 落在宿主上不可设，
    /// 沿用本地其它页面的口径：直接以页面所在树为主题。
    /// </summary>
    private async void ShowHistory_Click(object? sender, RoutedEventArgs e)
    {
        try { await ShowHistoryAsync(); }
        catch (Exception ex) { AppLog.Catch("announce", "查看喊话记录", ex); }
    }

    private async Task ShowHistoryAsync()
    {
        var records = AnnounceHistory.Load();

        var dialog = new ContentDialog
        {
            Title = "喊话记录",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
        };

        var host = new StackPanel { Spacing = 10, MinWidth = 380, MaxWidth = 520 };

        if (records.Count == 0)
        {
            host.Children.Add(new TextBlock
            {
                Text = "还没有收到过喊话。",
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeBrush.Get(this, "TextFillColorSecondaryBrush"),
            });
        }
        else
        {
            var listHost = new StackPanel { Spacing = 12 };

            foreach (var record in records)
            {
                var row = new StackPanel { Spacing = 2 };

                var head = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
                head.Children.Add(new TextBlock
                {
                    Text = record.TimeText,
                    FontSize = 11.5,
                    Foreground = ThemeBrush.Get(this, "TextFillColorSecondaryBrush"),
                });

                if (!string.IsNullOrEmpty(record.From))
                {
                    head.Children.Add(new TextBlock
                    {
                        Text = record.From,
                        FontSize = 11.5,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = ThemeBrush.Get(this, "TextFillColorPrimaryBrush"),
                    });
                }

                if (!string.IsNullOrEmpty(record.Channel))
                {
                    head.Children.Add(new TextBlock
                    {
                        Text = record.Channel,
                        FontSize = 11.5,
                        Opacity = 0.6,
                        Foreground = ThemeBrush.Get(this, "TextFillColorSecondaryBrush"),
                    });
                }

                row.Children.Add(head);
                row.Children.Add(new TextBlock
                {
                    Text = record.Text,
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = ThemeBrush.Get(this, "TextFillColorPrimaryBrush"),
                });

                listHost.Children.Add(row);
            }

            host.Children.Add(new ScrollViewer
            {
                MaxHeight = 420,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                Content = listHost,
            });

            // 清空：二次确认后清掉（与「全部清空」登记同口径）
            dialog.SecondaryButtonText = "清空";
            dialog.DefaultButton = ContentDialogButton.Close;
        }

        dialog.Content = host;

        var top = TopLevel.GetTopLevel(this);
        var result = top is null ? await dialog.ShowAsync() : await dialog.ShowAsync(top);

        if (records.Count > 0 && result == ContentDialogResult.Secondary)
        {
            var confirm = new ContentDialog
            {
                Title = "清空喊话记录",
                Content = new TextBlock
                {
                    Text = "清空后无法恢复，确定要清空全部喊话记录吗？",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "清空",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };

            var confirmed = top is null ? await confirm.ShowAsync() : await confirm.ShowAsync(top);
            if (confirmed != ContentDialogResult.Primary) return;

            AnnounceHistory.Clear();
            // 清空在接收页操作，SendResult 在发送页不可见；记录已清空，下次打开即空列表，不再另弹提示
        }
    }
}
