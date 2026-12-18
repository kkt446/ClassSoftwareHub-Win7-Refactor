using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

public sealed partial class LogViewerPage : PageBase
{
    // ── 文件说明弹窗 ────────────────────────────────────────

    /// <summary>
    /// 「说明」弹窗：讲清当前会话里的每个文件是干嘛的。
    /// ⚠️ 只列磁盘上**真实存在**的文件 —— 讲一堆不存在的文件反而让人困惑。
    /// ContentDialog 至少给一个关闭钮（§D-⑫）。
    /// </summary>
    private async void FilesHelp_Click(object? sender, RoutedEventArgs e)
    {
        try { await FilesHelp_ClickAsync(sender, e); }
        catch (Exception ex) { AppLog.Catch("log", "显示日志文件说明", ex); }
    }

    private async Task FilesHelp_ClickAsync(object? sender, RoutedEventArgs e)
    {
        var host = new StackPanel { Spacing = 12 };
        var session = SessionBox.SelectedItem as LogSession;

        host.Children.Add(new TextBlock
        {
            Text = session switch
            {
                { IsCurrent: true } => "日志按「启动一次 = 一个文件夹」保存。下面这些是本次运行的文件。",
                { IsLegacy: true } => "这是升级之前那批「一个模块一个文件」的旧日志，原样归档在这儿。",
                null => "本机还没有产生任何日志文件。",
                _ => $"这是 {session.Started:yyyy-MM-dd HH:mm:ss} 那次运行留下的文件。",
            },
            TextWrapping = TextWrapping.Wrap,
            Foreground = LogReader.BrushOf(LogLevel.Info, this),
        });

        var items = (FileBox.ItemsSource as IEnumerable<LogFile>)?.ToList() ?? new List<LogFile>();
        foreach (var f in items)
        {
            var d = LogReader.Describe(f.Name);
            host.Children.Add(new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"{f.Name}　{d.Short}",
                        // ⚠️ 原版 Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
                        //    （WinUI 样式键，FA 里没有）→ 内联 FontSize/FontWeight（与其它页面同一手法）。
                        FontSize = 14,
                        FontWeight = Avalonia.Media.FontWeight.SemiBold,
                    },
                    new TextBlock
                    {
                        Text = d.Long,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = LogReader.BrushOf(LogLevel.Info, this),
                    },
                },
            });
        }

        host.Children.Add(new TextBlock
        {
            Text = "每个文件夹是一次运行，可在「设置 → 存储 → 本地日志」里按天保留或单独删除。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = LogReader.BrushOf(LogLevel.Info, this),
        });

        var dialog = new ContentDialog
        {
            // ⚠️ 原版带 XamlRoot = XamlRoot；FA 的 ContentDialog 收 TopLevel（与本仓库其它弹窗同一写法）。
            Title = "这些日志文件是干什么的",
            Content = new ScrollViewer
            {
                MaxHeight = 460,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = host,
            },
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
        };

        var top = TopLevel.GetTopLevel(this);
        if (top is null) await dialog.ShowAsync();
        else await dialog.ShowAsync(top);
    }

    private void Say(string message) => StatusText.Text = message;
}
