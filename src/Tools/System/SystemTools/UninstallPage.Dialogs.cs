using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
/// UninstallPage 的**说明与确认对话框**：卸载说明、残留说明、清理确认、报告正文和卸载确认正文。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public partial class UninstallPage
{
    private async void About_Click(object? sender, RoutedEventArgs e)
    {
        try { await About_ClickAsync(sender, e); }
        catch (Exception ex) { AppLog.Catch("uninstall", "显示卸载说明", ex); }
    }

    private async Task About_ClickAsync(object? sender, RoutedEventArgs e)
    {
        var inLeftover = LeftoverHost.IsVisible;

        var dialog = new ContentDialog
        {
            Title = inLeftover ? "残留判定说明" : "扫描范围与注意事项",
            Content = inLeftover ? BuildLeftoverAboutBody() : BuildAboutBody(),
            CloseButtonText = "关闭",
        };

        await dialog.ShowAsync();
    }

    /// <summary>残留状态下的说明：讲清判据与边界，别让人以为这是"灵媒"。</summary>
    private static Control BuildLeftoverAboutBody()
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

        Item("判定方法",
             "卸载开始前，先记录一批常见位置的第一级内容（用户数据目录、程序目录、开始菜单、"
             + "注册表中的软件项、开机自启项、文件关联等）；卸载程序退出后再记录一次，"
             + "取两次记录的差集作为本次卸载新增的内容。该判据无需预先准备任何材料。");

        Item("证据等级的含义",
             "「确定」：名称与软件名一致，或位置位于该软件的安装目录之内。"
             + "「很可能」：名称与程序文件名一致。"
             + "「不确定」：仅符合「卸载过程中新增」，而名称不符。"
             + "仅「确定」一级默认勾选，其余需自行确认。");

        Item("「不确定」档的成因",
             "痕迹嵌套于两级目录之下时（如「厂商名\\软件名」），浅层扫描只能取到外层目录，名称自然不符；"
             + "卸载程序顺带写入的其他内容同样归入此档。");

        Item("清理前的处理",
             "先行备份，再行移除：注册表项导出为标准 .reg 文件（双击即可导回），文件原样移入隔离区目录。"
             + "两者均存放于本程序数据目录的 quarantine 下，不参与自动清理，可在「隔离区」中查看并取回。");

        Item("保护范围",
             "Windows 目录、程序目录下的公共组件（Common Files、WindowsApps、系统组件目录）、"
             + "Microsoft 与组策略的注册表区域、文件关联的系统键（CLSID、TypeLib 等），"
             + "以及本程序自身的数据目录。该名单为代码内固定常量，界面勾选不改变其判定结果。");

        return panel;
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

        Item("扫描范围",
             "Windows「程序和功能」的安装记录（64 位、32 位、当前用户三处），以及本账户注册的 Microsoft Store 应用。"
             + "免安装（绿色版）软件无安装记录，不会出现在列表中。");

        Item("卸载方式",
             "调用软件自带的卸载程序；需要管理员权限时将弹出系统授权提示。"
             + "本程序仅负责发起调用，不删除文件、不修改注册表。");

        Item("分类",
             "桌面应用：传统安装包。运行库：VC++、.NET 等供其他软件依赖的组件，卸载前请确认无程序正在使用。"
             + "微软应用商店：本账户注册的商店应用。系统组件：Windows 自带的部件。");

        Item("系统组件的限制",
             "该类包含「文件资源管理器」「开始」「设置」「讲述人」等 Windows 自身部件，移除后对应系统功能将直接失效。"
             + "因此该类仅作查看：界面不提供卸载入口，后端亦拒绝执行。");

        Item("可能的失败",
             "部分软件会拒绝卸载或要求重启，此类限制来自软件自身。"
             + "卸载前请先退出该软件，并保存正在编辑的内容。");

        return panel;
    }

    /// <summary>清理确认框的正文：说清"会发生什么、后悔药在哪"。</summary>
    private static Control BuildCleanConfirmBody(int count, long size)
    {
        var panel = new StackPanel { Spacing = 8 };

        void Line(string text, double opacity)
            => panel.Children.Add(new TextBlock
            {
                Text = text, FontSize = 12, Opacity = opacity, TextWrapping = TextWrapping.Wrap,
            });

        Line($"将移除 {count} 项残留条目" + (size > 0 ? $"，合计约 {HumanSize(size)}" : "") + "。", 0.9);

        Line("移除前先行备份：注册表项导出为标准 .reg 文件，文件原样移入隔离区，"
             + "两者均位于本程序数据目录的 quarantine 下，可在「隔离区」中查看并取回。", 0.7);

        Line("仅移除已勾选的位置，不涉及任何系统目录与系统注册表项。"
             + "该限制为代码内固定常量，界面勾选不改变其判定结果。", 0.7);

        Line("清理操作不可撤销（备份仅供还原）。请先确认目标软件确已卸载完成。", 0.7);

        return panel;
    }

    /// <summary>清理结果：实际删掉什么、还剩什么、备份在哪。</summary>
    private static Control BuildReportBody(CleanupReport report)
    {
        var panel = new StackPanel { Spacing = 8 };

        void Line(string text, double opacity)
            => panel.Children.Add(new TextBlock
            {
                Text = text, FontSize = 12, Opacity = opacity, TextWrapping = TextWrapping.Wrap,
            });

        Line($"已移除 {report.RemovedTotal} 项（共提交 {report.Results.Count} 项）。", 0.9);

        var notBackedUp = report.Count(CleanStatus.RemovedNoBackup);
        if (notBackedUp > 0)
            Line($"其中 {notBackedUp} 项因体积超过备份上限（2 GB）未留存备份，已直接删除。", 0.7);

        var failed = report.Count(CleanStatus.Failed);
        if (failed > 0)
            Line($"{failed} 项移除失败，通常因被运行中的程序占用，或需重启后重试。"
                 + "相关条目仍列于本页，可稍后重新处理。", 0.7);

        var blocked = report.Count(CleanStatus.Blocked);
        if (blocked > 0)
            Line($"{blocked} 项位于受保护位置，已拒绝执行。", 0.7);

        // ⛔ 这一条必须写：报告讲的是"实际结果"，不是"我们打算做的事"
        var stillThere = report.Results.Count(r => r.Item.Selected && r.Item.StillThere);
        if (stillThere > 0)
            Line($"复扫结果：仍有 {stillThere} 项存在于原位置。", 0.7);

        if (report.QuarantineDir.Length > 0)
        {
            Line("备份位置：" + report.QuarantineDir, 0.7);
            Line("· registry-backup.reg —— 双击可导入注册表项", 0.6);
            Line("· files\\ —— 被移出的文件原样保存，剪切回原位置即可", 0.6);
        }
        else
        {
            Line("本轮隔离区未能建立，因此未留存备份。", 0.8);
        }

        return panel;
    }

    /// <summary>确认框正文：把"要动的是哪个软件"摆清楚，再说清接下来会发生什么。</summary>
    private static Control BuildConfirmBody(UninstallRow row)
    {
        var panel = new StackPanel { Spacing = 8 };

        void Line(string text, double opacity)
            => panel.Children.Add(new TextBlock
            {
                Text = text, FontSize = 12, Opacity = opacity, TextWrapping = TextWrapping.Wrap,
            });

        panel.Children.Add(new TextBlock
        {
            Text = row.Name, FontSize = 15, TextWrapping = TextWrapping.Wrap,
        });

        if (row.Version.Length > 0) Line($"版本 {row.Version}", 0.75);
        if (row.Sub.Length > 0) Line(row.Sub, 0.6);
        Line(row.CategoryText, 0.6);

        Line(row.App.IsStore
            ? "将按 Microsoft Store 应用方式移除（等同于系统「设置 → 应用」中的卸载操作）。"
            : "将调用该软件自带的卸载程序。过程中可能弹出其自身界面及系统管理员授权提示。", 0.75);

        // 运行库不是"用户主动装的应用"，卸掉多半会连累别的软件 —— 这里必须多一句
        if (row.App.Category == AppCategory.Runtime)
            Line("⚠ 该项目属于运行库：其他软件可能依赖它，移除后将导致相关软件启动失败。请确认无程序依赖后再继续。", 0.85);

        Line("卸载不可撤销，请先退出该软件并保存正在编辑的内容。", 0.75);

        return panel;
    }
}
