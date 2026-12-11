using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Services.Updating;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// <see cref="SettingsPage"/> 的**版本与安装包**：本机版本记录、历史版本回滚、
/// updates 目录的自动清理。
///
/// <para>
/// 从 2170 行主文件拆出的第一块（2026-12-11）。注意这里读的是
/// <c>VersionHistory</c>（**本机运行过哪些版本**，启动时自动记），
/// 不是仓库的 Release 列表 —— 两者语义完全不同，别混。
/// </para>
public sealed partial class SettingsPage
{
    // ── 版本记录（本机运行过的版本） ────────────────────────────

    /// <summary>本机记录：这台电脑运行过哪些版本（启动时自动记的），不是仓库的 Release 列表。</summary>
    private void LoadLocalHistory()
    {
        var records = Services.VersionHistory.Load();
        if (records.Count == 0)
        {
            LocalHistoryList.Children.Clear();
            LocalHistoryPager.IsVisible = false;
            LocalHistoryList.Children.Add(new TextBlock
            {
                Text = "本机还没有版本记录（这次启动就会记下第一条）。",
                FontSize = 12,
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        _localHistoryPage = RenderPagedList(LocalHistoryList, records, _localHistoryPage, LocalHistoryRow,
                                            LocalHistoryPager, LocalHistoryPageText,
                                            LocalHistoryPrevButton, LocalHistoryNextButton);
    }

    /// <summary>本机记录单行：版本号 + [通道] + 「当前版本」，下面一行首次／最近运行时间。</summary>
    private static StackPanel LocalHistoryRow(Services.VersionRecord record)
    {
        var current = Core.ShellConfig.ShellVersion;
        var isCurrent = string.Equals(record.Version, current, StringComparison.OrdinalIgnoreCase);
        var channel = record.Channel.Length > 0 ? $"  [{record.Channel}]" : "";

        var row = new StackPanel { Spacing = 2, Margin = new Thickness(0, 4, 0, 4) };
        row.Children.Add(new TextBlock
        {
            Text = Services.VersionHistory.Display(record) + channel + (isCurrent ? "  ·  当前版本" : ""),
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        row.Children.Add(new TextBlock
        {
            Text = $"首次运行 {record.FirstSeen:yyyy-MM-dd HH:mm} · 最近一次 {record.LastSeen:yyyy-MM-dd HH:mm}",
            FontSize = 12,
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap,
        });
        return row;
    }

    // ── 历史版本（回滚） ──────────────────────────────────────

    private void LocalHistoryPrev_Click(object? sender, RoutedEventArgs e)
    {
        _localHistoryPage--;
        LoadLocalHistory();
    }

    private void LocalHistoryNext_Click(object? sender, RoutedEventArgs e)
    {
        _localHistoryPage++;
        LoadLocalHistory();
    }

    private void HistoryPrev_Click(object? sender, RoutedEventArgs e)
    {
        _historyPage--;
        RenderHistoryPage();
    }

    private void HistoryNext_Click(object? sender, RoutedEventArgs e)
    {
        _historyPage++;
        RenderHistoryPage();
    }

    /// <summary>
    /// 画「从仓库装回旧版本」的**当前页**。翻页也走这里，用的是 <see cref="_historyReleases"/> 那份缓存，
    /// ⛔不会再打一次网络（GitHub 那步慢且易限流，点一下「下一页」就重拉一次体验很糟）。
    /// </summary>
    private void RenderHistoryPage()
    {
        var releases = _historyReleases;

        HistoryList.Children.Clear();

        if (releases is null || releases.Count == 0)
        {
            HistoryPager.IsVisible = false;
            HistoryList.Children.Add(new TextBlock
            {
                Text = _updater.Source.IsConfigured ? "没查到版本（仓库里还没发过 Release）。" : "还没配置更新仓库地址。",
                FontSize = 12,
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        _historyPage = RenderPagedList(HistoryList, releases, _historyPage, HistoryRow,
                                       HistoryPager, HistoryPageText, HistoryPrevButton, HistoryNextButton);

        // 尾注不属于数据行：正式版用户看不到预览版，说清楚免得以为列表缺斤少两。
        // ⚠️ 必须排在 RenderPagedList 之后 —— 它开头会 Clear 一次。
        if (_historyNote is { Length: > 0 })
        {
            HistoryList.Children.Add(new TextBlock
            {
                Text = _historyNote,
                FontSize = 12,
                Opacity = 0.6,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0),
            });
        }
    }

    private async void LoadHistory_Click(object? sender, RoutedEventArgs e)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        LoadHistoryButton.IsEnabled = false;
        HistoryRing.IsVisible = true;
        HistoryRing.IsActive = true;
        HistoryList.Children.Clear();
        HistoryPager.IsVisible = false;

        try
        {
            var rollbackChannel = UpdateChannels.Parse(App.Settings.Current.UpdateChannel);

            _historyNote = rollbackChannel == UpdateChannel.Stable
                ? "当前是稳定通道，只列正式版；想看 Insider 版（Beta）就先在上面把更新通道切成 Insider 再加载。"
                : null;

            _historyReleases = await _updater.GetHistoryAsync(rollbackChannel, 20);
            _historyPage = 1;                     // 重新加载＝回第一页
            RenderHistoryPage();
        }
        catch (Exception ex)
        {
            _historyReleases = null;
            _historyNote = null;
            HistoryPager.IsVisible = false;
            HistoryList.Children.Clear();
            HistoryList.Children.Add(new TextBlock
            {
                Text = "加载失败：" + ex.Message,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        finally
        {
            _updateBusy = false;
            LoadHistoryButton.IsEnabled = true;
            HistoryRing.IsActive = false;
            HistoryRing.IsVisible = false;
        }
    }

    private Control HistoryRow(UpdateRelease release)
    {
        // ⚠️ 原版 Grid 的 ColumnSpacing=12 / Padding → Avalonia 用 Margin 模拟（右列左缩进 12）。
        var row = new Grid { Margin = new Thickness(0, 6, 0, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var date = release.PublishedAt?.ToLocalTime().ToString("yyyy-MM-dd") ?? "";
        var size = release.Primary?.SizeText ?? "";
        var badge = release.Prerelease ? "Insider" : "正式版";

        var info = new StackPanel { Spacing = 2 };
        info.Children.Add(new TextBlock
        {
            Text = $"{release.Tag}   [{badge}]",
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        info.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", new[] { date, size }.Where(s => s.Length > 0)),
            FontSize = 12,
            Opacity = 0.65,
        });

        // ⚠️ 对象初始化器里 `VerticalAlignment = VerticalAlignment.Center` 会把右侧解析成
        //    Button 自己的实例属性（CS0176），这里写全限定名。
        var install = new Button { Content = "装这个", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        install.Click += async (_, _) => await RollbackAsync(release);
        ToolTip.SetTip(install, "安装这个版本（覆盖当前程序，设置和内容不会丢）");

        Grid.SetColumn(info, 0);
        Grid.SetColumn(install, 1);
        row.Children.Add(info);
        row.Children.Add(install);
        return row;
    }

    private async Task RollbackAsync(UpdateRelease release)
    {
        // ⚠️ 原版 ContentDialog.XamlRoot 是 WinUI 的弹窗宿主；FA 的 ContentDialog.ShowAsync
        //    直接收 TopLevel（与 Services.Updating.UpdateFlow 内部同一套写法）。
        var confirm = new ContentDialog
        {
            Title = "回滚到这个版本？",
            Content = $"将要安装 {release.Tag}（{(release.Prerelease ? "Insider" : "正式版")}）。\n" +
                      "会覆盖当前程序文件；你的设置和软件内容不会丢。",
            PrimaryButtonText = "安装",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        var top = TopLevel.GetTopLevel(this);
        var result = top is null ? await confirm.ShowAsync() : await confirm.ShowAsync(top);
        if (result != ContentDialogResult.Primary) return;

        await UpdateFlow.RunAsync(_updater, release, "正在安装指定版本", TopLevel.GetTopLevel(this));
    }

    // ── 安装包自动清理（updates 目录） ─────────────────────────

    /// <summary>保留数量改动：存档 + 后台立刻清一轮（不用等下次启动），列表若摊开着就跟着刷新。</summary>
    private void KeepCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)    {
        if (_loading) return;
        if (KeepCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        if (!int.TryParse(tag, out var keep)) return;

        App.Settings.Current.InstallerKeepCount = Math.Clamp(keep, 1, 10);
        App.Settings.Save();

        var target = App.Settings.Current.InstallerKeepCount;
        // 待安装的包不参与「保留 N 个」的淘汰（它在 UI 线程上读好再传，清理线程不再碰设置）
        var pending = App.Settings.Current.UpdatePendingPath ?? "";
        _ = Task.Run(() =>
        {
            try { InstallerCleanup.Clean(target, pending); }
            catch { /* 清理失败不打扰界面，下次启动会再试 */ }
        }).ContinueWith(_ =>
        {
            // ⚠️ 移植：原版 DispatcherQueue.TryEnqueue → Avalonia Dispatcher.UIThread.Post。
            Dispatcher.UIThread.Post(() =>
            {
                if (InstallerExpander.IsExpanded) RefreshInstallerList();
            });
        });
    }
}
