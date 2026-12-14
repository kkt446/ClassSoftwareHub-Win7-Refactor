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
/// UninstallPage 的**卸载残留流程**：进入残留态、残留行构建、隔离区、返回/退出、清理、报告和残留菜单。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public partial class UninstallPage
{
    private void EnterLeftoverState(string appName, IReadOnlyList<LeftoverItem> items)
    {
        _leftoverAppName = appName;
        _leftoverRows.Clear();
        LeftoverListPanel.Children.Clear();

        foreach (var item in items)
        {
            var vm = BuildLeftoverRow(item);
            _leftoverRows.Add(vm);
            LeftoverListPanel.Children.Add(BuildLeftoverVisual(vm));
        }

        TitleText.Text = "卸载残留";
        SetRiskBar(leftover: true);

        // 顶栏换岗：列表那一组收起来，露出「返回列表」
        CategoryBox.IsVisible = false;
        SearchBox.IsVisible = false;
        RescanButton.IsVisible = false;
        LeftoverEntryButton.IsVisible = false;
        BackButton.IsVisible = true;

        var any = _leftoverRows.Count > 0;

        if (any)
        {
            var strong = items.Count(i => i.Evidence == LeftoverEvidence.Strong);
            var medium = items.Count(i => i.Evidence == LeftoverEvidence.Medium);
            var weak = items.Count(i => i.Evidence == LeftoverEvidence.Weak);

            CountLine.Text = $"「{appName}」已卸载 · 发现 {items.Count} 项残留";
            if (strong + medium > 0 || weak > 0)
                CountLine.Text += $"（确定 {strong} · 很可能 {medium} · 不确定 {weak}）";
        }
        else
        {
            // 主动进来：⛔ 别拼出"「」已卸载 · 发现 0 项残留"那种怪句子
            CountLine.Text = "当前没有待处理的残留项";
        }

        LeftoverEmpty.IsVisible = !any;
        LeftoverBar.IsVisible = any;

        ListHost.IsVisible = false;
        LeftoverHost.IsVisible = true;
        UpdateLeftoverBar();

        AppLog.Info("leftover", $"残留确认｜应用={appName}｜残留项={items.Count}"
            + $"｜默认勾选={_leftoverRows.Count(r => r.Check.IsChecked == true)}");
    }

    /// <summary>建一行的勾选框 + 行对象（勾选变化驱动底部统计）。</summary>
    private LeftoverRowVm BuildLeftoverRow(LeftoverItem item)
    {
        var check = new CheckBox
        {
            IsChecked = item.Selected,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
        };
        ToolTip.SetTip(check, "勾选这一项");
        check.IsCheckedChanged += (_, _) =>
        {
            item.Selected = check.IsChecked == true;
            UpdateLeftoverBar();
        };

        return new LeftoverRowVm(item, check);
    }

    private Control BuildLeftoverVisual(LeftoverRowVm vm)
    {
        var item = vm.Item;

        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2), MinHeight = 48 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(vm.Check);

        var bits = new List<string> { item.KindText };
        if (item.SizeText.Length > 0) bits.Add(item.SizeText);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 1);
        text.Margin = new Thickness(12, 0, 0, 0);
        text.Children.Add(new TextBlock
        {
            Text = item.DisplayLeaf, FontSize = 14,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
        });
        var loc = new TextBlock
        {
            Text = item.DisplayParent, FontSize = 12, Opacity = 0.6,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
        };
        ToolTip.SetTip(loc, item.DisplayPath);
        text.Children.Add(loc);
        grid.Children.Add(text);

        var meta = new TextBlock
        {
            Text = string.Join(" · ", bits), FontSize = 12, Opacity = 0.6,
            Margin = new Thickness(14, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(meta, 2);
        grid.Children.Add(meta);

        // 证据徽标：三档各一色（走动态资源，主题切换时跟着变）
        var pillHost = new Grid();
        var reason = item.Reason.Length > 0 ? item.Reason : "无可用判定依据";
        pillHost.Children.Add(MakePill("确定", "SystemFillColorSuccessBrush", item.Evidence == LeftoverEvidence.Strong, reason));
        pillHost.Children.Add(MakePill("很可能", "SystemFillColorCautionBrush", item.Evidence == LeftoverEvidence.Medium, reason));
        pillHost.Children.Add(MakePill("不确定", "TextFillColorTertiaryBrush", item.Evidence == LeftoverEvidence.Weak, reason));
        Grid.SetColumn(pillHost, 3);
        grid.Children.Add(pillHost);

        var more = new Button
        {
            Width = 32, Height = 32, Padding = new Thickness(0),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Content = new FontIcon { Glyph = "\uE712", FontSize = 14 },
        };
        ToolTip.SetTip(more, "更多操作");
        more.Click += (_, _) => ShowLeftoverMenu(more, item);
        Grid.SetColumn(more, 4);
        grid.Children.Add(more);

        return grid;
    }

    private static Border MakePill(string label, string brushKey, bool visible, string reason)
    {
        var brush = ThemeBrush.Get(null, brushKey);
        var pill = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = visible,
            BorderBrush = brush,
            Child = new TextBlock { Text = label, FontSize = 11, Foreground = brush },
        };
        ToolTip.SetTip(pill, reason);
        return pill;
    }

    /// <summary>「残留与隔离区」：**主动进入**残留界面。</summary>
    private void LeftoverEntry_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;

        // ⚠️ 已经在残留态就别再切一次（会把它重置成空态，把用户正在勾的清单冲掉）
        if (LeftoverHost.IsVisible) return;

        EnterLeftoverState("", Array.Empty<LeftoverItem>());
    }

    /// <summary>「查看隔离区」：列出历次清理留下的备份记录。⛔ 只读。</summary>
    private async void Quarantine_Click(object? sender, RoutedEventArgs e)
    {
        var entries = QuarantineStore.Scan();
        var body = new StackPanel { Spacing = 10 };

        if (entries.Count == 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = $"隔离区里还没有记录。\n\n位置：{QuarantineStore.Root}",
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        else
        {
            body.Children.Add(new TextBlock
            {
                Text = $"共 {entries.Count} 条清理记录。移除的内容均备份在这里，可随时取回。",
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
            });

            var host = new StackPanel { Spacing = 8 };
            foreach (var entry in entries) host.Children.Add(BuildQuarantineRow(entry));

            body.Children.Add(new ScrollViewer
            {
                MaxHeight = 320,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                Content = host,
            });
        }

        var dialog = new ContentDialog
        {
            Title = "隔离区",
            Content = body,
            CloseButtonText = "关闭",
        };

        try
        {
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            AppLog.Exception("quarantine", ex, "打开隔离区对话框");
        }
    }

    /// <summary>隔离区列表的一行：左＝软件名与时间，右＝打开文件夹。</summary>
    private Control BuildQuarantineRow(QuarantineEntry entry)
    {
        var row = new StackPanel { Spacing = 2 };

        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var title = new TextBlock
        {
            Text = entry.Title,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(title, 0);
        head.Children.Add(title);

        var open = new Button { Content = "打开文件夹" };
        open.Click += (_, _) =>
        {
            if (!QuarantineStore.OpenInExplorer(entry.Dir))
                _ = InfoAsync("没能打开", $"隔离区目录可能已被移走或删除：\n{entry.Dir}");
        };
        Grid.SetColumn(open, 1);
        open.Margin = new Thickness(8, 0, 0, 0);
        head.Children.Add(open);

        row.Children.Add(head);
        row.Children.Add(new TextBlock
        {
            Text = $"{entry.TimeText}　·　{entry.SubText}",
            FontSize = 12,
            Opacity = 0.6,
            TextWrapping = TextWrapping.Wrap,
        });

        return row;
    }

    /// <summary>回到应用列表状态。⛔ 什么都**没删** —— 「不用了」和「返回列表」走的是同一条路。</summary>
    private void Back_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        ExitLeftoverState();
        _ = LoadAsync();
    }

    private void ExitLeftoverState()
    {
        _leftoverRows.Clear();
        _leftoverAppName = "";

        LeftoverListPanel.Children.Clear();
        LeftoverEmpty.IsVisible = false;
        LeftoverHost.IsVisible = false;
        ListHost.IsVisible = true;

        TitleText.Text = "应用卸载";
        SetRiskBar(leftover: false);
        CategoryBox.IsVisible = true;
        SearchBox.IsVisible = true;
        RescanButton.IsVisible = true;
        LeftoverEntryButton.IsVisible = true;
        BackButton.IsVisible = false;
    }

    /// <summary>顶部那条风险提示的两个文案。⛔ 只在两个状态**之间**换，不新增控件。</summary>
    private void SetRiskBar(bool leftover)
    {
        if (leftover)
        {
            RiskBar.Title = "仅移除已勾选的项目";
            RiskBar.Message = "标注为「很可能」「不确定」的项目默认不勾选：其判定依据仅为名称或位置相似，"
                            + "不排除属于其他软件，请逐项确认后再行处理。";
        }
        else
        {
            RiskBar.Title = "此操作将删除文件与注册表项";
            RiskBar.Message = "清理卸载残留会移除文件与注册表项。被移除的内容均先行备份至隔离区，可在「隔离区」中查看并取回。";
        }
    }

    /// <summary>底部那条：已选几项、大约多少体积；主按钮的字数也跟着变。</summary>
    private void UpdateLeftoverBar()
    {
        var chosen = _leftoverRows.Where(r => r.Check.IsChecked == true).ToList();
        var size = chosen.Where(r => r.Item.SizeBytes > 0).Sum(r => r.Item.SizeBytes);

        CleanButton.Content = chosen.Count == 0 ? "清理选中" : $"清理选中 ({chosen.Count})";
        CleanButton.IsEnabled = chosen.Count > 0;

        var weakNote = chosen.Count(r => r.Item.Evidence == LeftoverEvidence.Weak);
        var text = chosen.Count == 0
            ? "未勾选任何项目"
            : $"已选 {chosen.Count} 项" + (size > 0 ? $" · 约 {HumanSize(size)}" : "");

        // 不确定的那些要额外提醒一句 —— 它们是"名字对不上"的，勾了就是用户自己的判断
        if (weakNote > 0) text += $"（其中 {weakNote} 项为「不确定」）";

        LeftoverSummary.Text = text;
    }

    private static string HumanSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1048576.0:0.#} MB",
        _ => $"{bytes / 1073741824.0:0.##} GB",
    };

    /// <summary>执行清理。⚠️ 真正的删除在后台线程上跑。</summary>
    private async void Clean_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var chosen = _leftoverRows.Where(r => r.Check.IsChecked == true).Select(r => r.Item).ToList();
        if (chosen.Count == 0) return;

        var size = chosen.Where(i => i.SizeBytes > 0).Sum(i => i.SizeBytes);

        var confirm = new ContentDialog
        {
            Title = $"确认清理 {chosen.Count} 项残留？",
            Content = BuildCleanConfirmBody(chosen.Count, size),
            PrimaryButtonText = "清理",
            CloseButtonText = "取消",
            // 不可逆操作，默认落在取消上
            DefaultButton = ContentDialogButton.Close,
        };

        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        _busy = true;
        CleanButton.IsEnabled = false;
        BackButton.IsEnabled = false;
        CleanButton.Content = "正在清理…";
        LeftoverSummary.Text = "正在清理（需要管理员权限的项目将再次弹出系统授权提示）…";

        CleanupReport report;
        try
        {
            report = await Task.Run(() => LeftoverCleaner.CleanAsync(chosen, _leftoverAppName));
        }
        catch (Exception ex)
        {
            AppLog.Exception("uninstall", ex, "清理卸载残留");
            report = null!;
        }
        finally
        {
            _busy = false;
            BackButton.IsEnabled = true;
        }

        if (report is null)
        {
            LeftoverSummary.Text = "清理过程中出错，未执行任何移除。";
            UpdateLeftoverBar();
            return;
        }

        // 汇报：清完了什么、还剩什么、后悔药在哪
        var dialog = new ContentDialog
        {
            Title = "清理完成",
            Content = BuildReportBody(report),
            PrimaryButtonText = report.QuarantineDir.Length > 0 ? "打开隔离区" : "",
            CloseButtonText = "关闭",
            DefaultButton = report.QuarantineDir.Length > 0
                ? ContentDialogButton.Primary
                : ContentDialogButton.Close,
        };

        var result = await dialog.ShowAsync();

        if (result == ContentDialogResult.Primary && report.QuarantineDir.Length > 0)
            OpenInExplorer(report.QuarantineDir);

        ExitLeftoverState();
        await LoadAsync();
    }

    /// <summary>行尾「⋯」：给残留行用的（打开所在文件夹 / 复制路径）。</summary>
    private void ShowLeftoverMenu(Control anchor, LeftoverItem item)
    {
        var flyout = new MenuFlyout();

        // 文件/文件夹才有"打开所在位置"；注册表项没有可靠的"跳过去"命令行参数。
        var openable = item.Kind == FootprintKind.Path
                       && (File.Exists(item.Path) || Directory.Exists(item.Path));

        if (openable)
        {
            var open = new MenuItem { Header = "打开所在文件夹" };
            open.Click += (_, _) => RevealInExplorer(item.Path);
            flyout.Items.Add(open);
        }

        var copy = new MenuItem { Header = "复制完整路径" };
        copy.Click += (_, _) => CopyText(item.DisplayPath);
        flyout.Items.Add(copy);

        flyout.ShowAt(anchor);
    }
}
