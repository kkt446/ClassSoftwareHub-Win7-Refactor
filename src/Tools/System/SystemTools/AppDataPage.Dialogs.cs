using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Controls;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// AppDataPage 的**确认与说明对话框**：清理确认正文、结果正文、信息弹窗、关于页和说明正文。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public partial class AppDataPage
{
    private static Control BuildConfirmBody(
        IReadOnlyList<AppDataRow> rows, long total, int fileCount, IReadOnlyList<string> running)
    {
        var panel = new StackPanel { Spacing = 12 };

        panel.Children.Add(new TextBlock
        {
            Text = rows.Count == 1
                ? $"将清空这个目录的内容（{AppLog.Size(total)}，{fileCount:N0} 个文件），目录本身保留："
                : $"将清空以下 {rows.Count} 个目录的内容（合计 {AppLog.Size(total)}，{fileCount:N0} 个文件），"
                  + "目录本身保留：",
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
        });

        // 清单单独给一块小字底 —— 确认框的意义就是让人看清到底动的是哪儿。
        var lines = rows.Count == 1
            ? rows[0].MeasuredPath
            : string.Join("\n", rows.Take(10).Select(r => $"{r.Name}    {AppLog.Size(Math.Max(0, r.Bytes))}"))
              + (rows.Count > 10 ? $"\n…… 还有 {rows.Count - 10} 个" : "");

        var pathBlock = new TextBlock
        {
            Text = lines, FontSize = 12, TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"),
        };
        var pathBorder = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8, 10, 8),
            Background = ThemeBrush.Get(null, "CardBackgroundFillColorSecondaryBrush"),
            Child = new ScrollViewer
            {
                MaxHeight = 190,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                Content = pathBlock,
            },
        };
        panel.Children.Add(pathBorder);

        // ⚠️ 这条**必须**是醒目的警示色，不能是灰小字：永久删除，没有回收站兜底。
        panel.Children.Add(new TextBlock
        {
            Text = "\uE7BA  内容是永久删除、不进回收站，删掉就找不回来了。\n"
                 + "以上都是缓存文件，程序下次要用会自己重新生成。不会碰配置和账号数据，目录本身也会保留。",
            FontSize = 12, TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeBrush.Get(null, "SystemFillColorCautionBrush"),
        });

        if (running.Count > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"检测到 {string.Join("、", running)} 正在运行 —— 先关掉它再清理会更彻底，"
                     + "否则被占用的文件会被跳过。",
                FontSize = 12, TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeBrush.Get(null, "SystemFillColorCautionBrush"),
            });
        }

        return panel;
    }

    /// <summary>
    /// 清理结果的收尾说明。
    /// ⚠️ 讲的必须是**实际结果**，不是"我们打算做的事"。
    /// </summary>
    private static string BuildResultBody(
        int okCount, int partialCount, int failCount, long freed, int skipped,
        IReadOnlyList<string> notes, IReadOnlyList<string> partialNotes)
    {
        var sb = new StringBuilder();

        var cleared = okCount + partialCount;
        if (cleared == 0)
            sb.Append("没有目录被清空。");
        else
            sb.Append(cleared == 1
                ? $"已清理 1 个目录，释放约 {AppLog.Size(freed)}。"
                : $"已清理 {cleared} 个目录，合计释放约 {AppLog.Size(freed)}。");

        // 被占用的文件单独说：这不是出错，是程序正在用它们，关掉之后还能再清一次。
        if (partialCount > 0)
        {
            sb.Append($"\n其中 {partialCount} 个目录有文件正被程序占用，只清掉了能删的部分"
                      + $"（共跳过 {skipped} 项）—— 关掉相关程序后可以再清一次：");
            foreach (var note in partialNotes.Take(5)) sb.Append("\n· " + note);
            if (partialNotes.Count > 5) sb.Append($"\n· …… 还有 {partialNotes.Count - 5} 条");
        }
        else if (skipped > 0)
            sb.Append($"\n有 {skipped} 项正被程序占用，已跳过 —— 关掉相关程序后可以再清一次。");

        if (failCount > 0)
        {
            sb.Append($"\n有 {failCount} 个目录没能清掉：");
            foreach (var note in notes.Take(5)) sb.Append("\n· " + note);
            if (notes.Count > 5) sb.Append($"\n· …… 还有 {notes.Count - 5} 条");
        }

        sb.Append("\n这些是缓存文件，程序下次要用会自己重新生成。");
        return sb.ToString();
    }

    private async Task InfoAsync(string title, string body)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = body, FontSize = 13, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "关闭",
        };
        await dialog.ShowAsync();
    }

    // ── 说明 ──────────────────────────────────────────────────────────

    private async void About_Click(object? sender, RoutedEventArgs e)
    {
        try { await About_ClickAsync(sender, e); }
        catch (Exception ex) { AppLog.Catch("appdata", "显示 AppData 说明", ex); }
    }

    private async Task About_ClickAsync(object? sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = "AppData 管理：能做什么、不能做什么",
            Content = BuildAboutBody(),
            CloseButtonText = "关闭",
        };
        await dialog.ShowAsync();
    }

    private static Control BuildAboutBody()
    {
        var panel = new StackPanel { Spacing = 14 };

        void Item(string title, string body)
        {
            var block = new StackPanel { Spacing = 4 };
            block.Children.Add(new TextBlock { Text = title, FontSize = 13 });
            block.Children.Add(new TextBlock
            {
                Text = body, FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(block);
        }

        Item("只读体检",
             $"扫的是 {AppDataScan.LocalRoot} 和 {AppDataScan.RoamingRoot} 下面的一级目录，"
             + "只列体积排行。这一层没有清理入口 —— 它的用处是回答「到底是谁在占地方」。");

        Item("可清理的只有这几类",
             "系统临时文件、浏览器缓存、商店应用缓存、开发工具缓存、图形着色器缓存。"
             + "判据是「删了应用自己会重建，最坏也只是下次访问重新下载」。"
             + "够不上这个判据的目录，一律不会出现在清理列表里。");

        Item("删除是永久的",
             "清理不进回收站，是直接把文件删掉 —— 所以按下去之前请看清路径。"
             + "之所以敢这么删：这一层清的全是缓存，程序下次要用会自己重新生成。"
             + "目录本身会保留（是清空内容，不是删掉目录）。");

        Item("绝不碰的东西",
             "一级目录永远不会被整目录删除，所以有些目录看着挺大也不会出现在清理列表里 —— 这是故意的。"
             + "典型例子：Programs 是程序安装本体，Tencent / QQ 里是聊天记录，"
             + "*\\Settings 和 *.db 是配置与账号数据。这些东西删掉不可恢复，不属于缓存，不提供清理入口。");

        Item("为什么有些清不掉",
             "正被程序占用的文件删不动，会被跳过，并且如实告诉你跳过了几项。"
             + "关掉相关程序（比如浏览器）再清理，能清得更干净。");

        Item("批量选择",
             "「可清理」分类下每一行都带复选框，底部动作条可以一次处理多项。"
             + "「全选」只勾选体积已经统计完的项 —— 还在统计的暂时不能清，按钮上的数字里也就不含它们。"
             + "切换分类会清空勾选：跨分类保留勾选，只会让人记不清自己到底勾了哪一类。");

        Item("复制路径与搜索",
             "行尾「⋯」里可以复制完整路径，也可以调起系统默认浏览器在 Bing 上检索它。"
             + "检索词就是这一项的完整路径原样，不附加任何后缀 —— 由整条路径反查具体软件，"
             + "比只拿一段目录名去搜准得多。"
             + "两者都只读，不修改本机任何内容，任何一行都可以用。");

        Item("体积是怎么算的",
             "逐个文件累加得到，读不到的个别文件会跳过，所以数字可能略微偏小；"
             + "正被独占的文件统计不到，属于正常现象。");

        return panel;
    }
}
