using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// <see cref="SettingsPage"/> 的**存储与缓存**：会话日志（logs，按启动时间分目录）、
/// 素材缓存（cache，按版本分目录）、以及"清除缓存"。
///
/// <para>
/// 从 2170 行主文件拆出的第二块（2026-12-11）。这两类目录的布局由
/// <c>LogHome</c> / <c>CacheHome</c> 定，这里只负责列出与清理 ——
/// 别在这块里自己拼路径，否则和那两个类定的结构会漂移。
/// </para>
/// <para>
/// ⚠️ "清除缓存"只清 <c>cache\\</c>，**不碰** <c>logs\\</c> 和用户数据（台账、设置）。
/// 日志有独立的"保留天数"策略管，两者不是一回事。
/// </para>
public sealed partial class SettingsPage
{
    // ── 会话日志（logs 目录，按启动时间分目录，见 LogHome） ─────────────────────────

    /// <summary>「日志保留天数」下拉的索引：3/7/15/30 天 + 永不删除（0）。</summary>
    private static int LogKeepIndex(int days) => days switch
    {
        3 => 0,
        15 => 2,
        30 => 3,
        0 => 4,     // 永不删除
        _ => 1,     // 7 天（默认；存档里的怪值也落这里）
    };

    /// <summary>保留天数改动：存档 + 后台立刻清一轮（不用等下次启动），列表摊开着就跟着刷新。</summary>
    private void LogKeepCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (LogKeepCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        if (!int.TryParse(tag, out var days)) return;

        App.Settings.Current.LogKeepDays = days <= 0 ? 0 : days;
        App.Settings.Save();

        var target = App.Settings.Current.LogKeepDays;
        _ = Task.Run(() =>
        {
            try { Services.LogHome.Clean(target); }
            catch { /* 清理失败不打扰界面，下次启动会再试 */ }
        }).ContinueWith(_ =>
        {
            // ⚠️ 移植：原版 DispatcherQueue.TryEnqueue → Avalonia Dispatcher.UIThread.Post。
            Dispatcher.UIThread.Post(() =>
            {
                if (LogExpander.IsExpanded) RefreshLogList();
            });
        });
    }

    private void LogPrev_Click(object? sender, RoutedEventArgs e)
    {
        _logPage--;
        RefreshLogList();
    }

    private void LogNext_Click(object? sender, RoutedEventArgs e)
    {
        _logPage++;
        RefreshLogList();
    }

    private void OpenLogDir_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Services.LogHome.Root);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Services.LogHome.Root}\"") { UseShellExecute = true });
        }
        catch { /* 打不开就算了，本来只是给个方便 */ }
    }

    private void RefreshLogList()
    {
        var items = Services.LogHome.Scan();
        var (bytes, files) = Services.LogHome.Measure();

        LogDirText.Text = $"存放位置：{Services.LogHome.Root}";
        LogSummaryText.Text = items.Count == 0
            ? "还没有日志目录（应用启动时会自动建立）。"
            : $"共 {items.Count} 次运行 · {FormatSize(bytes)} · {files} 个文件";

        _logPage = RenderPagedList(LogList, items, _logPage, BuildLogRow,
                                   LogPager, LogPageText, LogPrevButton, LogNextButton);
    }

    /// <summary>单行：左边会话名 + 占用/时间，右边「打开」「删除」（当前正在运行的那次不给删）。</summary>
    private StackPanel BuildLogRow(Services.LogSessionInfo s)
    {
        var title = s.IsLegacy
            ? "升级前的历史日志"
            : $"{s.StartedLocal:yyyy-MM-dd HH:mm:ss} 那次运行";

        var meta = $"{FormatSize(s.Bytes)}　·　{s.FileCount} 个文件"
                   + (s.IsLegacy ? "　·　旧版按模块分的日志，已归档" : "")
                   + (s.IsCurrent ? "　·　当前正在运行" : "");

        return BuildStorageRow(title, meta, s.FullPath, s.IsCurrent,
                               "在文件资源管理器中打开这次运行的日志目录。",
                               "当前正在运行的那份日志，不能删除。",
                               "删掉这次运行留下的全部日志。",
                               () => DeleteLogSessionAsync(s));
    }

    private async Task DeleteLogSessionAsync(Services.LogSessionInfo s)
    {
        var confirm = new ContentDialog
        {
            Title = "删除日志",
            Content = $"删除「{s.StartedLocal:yyyy-MM-dd HH:mm:ss}」这次运行的日志？\n\n"
                      + $"{FormatSize(s.Bytes)}、{s.FileCount} 个文件，删掉就找不回来了。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        // ⚠️ 原版带 XamlRoot；FA 的 ContentDialog 收 TopLevel（与本页其它确认框同一写法）。
        var top = TopLevel.GetTopLevel(this);
        var result = top is null ? await confirm.ShowAsync() : await confirm.ShowAsync(top);
        if (result != ContentDialogResult.Primary) return;

        Services.LogHome.TryDelete(s.Name);
        RefreshLogList();
    }

    // ── 素材缓存（cache 目录，按版本分目录，见 CacheHome） ─────────────────────────

    /// <summary>保留数量改动：存档 + 后台立刻清一轮（不用等下次启动），列表摊开着就跟着刷新。</summary>
    private void CacheKeepCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (CacheKeepCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        if (!int.TryParse(tag, out var keep)) return;

        App.Settings.Current.CacheKeepCount = Math.Clamp(keep, 1, 10);
        App.Settings.Save();

        var target = App.Settings.Current.CacheKeepCount;
        _ = Task.Run(() =>
        {
            try { Services.CacheHome.Clean(target); }
            catch { /* 清理失败不打扰界面，下次启动会再试 */ }
        }).ContinueWith(_ =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (CacheExpander.IsExpanded) RefreshCacheList();
            });
        });
    }

    private void CachePrev_Click(object? sender, RoutedEventArgs e)
    {
        _cachePage--;
        RefreshCacheList();
    }

    private void CacheNext_Click(object? sender, RoutedEventArgs e)
    {
        _cachePage++;
        RefreshCacheList();
    }

    private void OpenCacheDir_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Services.CacheHome.Root);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Services.CacheHome.Root}\"") { UseShellExecute = true });
        }
        catch { /* 打不开就算了，本来只是给个方便 */ }
    }

    // ── 清除缓存（自上游 dv1.2.4 移植）────────────────────────

    /// <summary>一键清除：删掉全部旧版本缓存目录（当前正在用的保留），先确认再后台执行。</summary>
    private async void ClearCache_Click(object? sender, RoutedEventArgs e)
    {
        // ⛔ async void 漏出去的异常没人接：Release 下被全局兜底吞掉（用户看到对话框
        //    一直不关、什么也没发生），DEBUG 下直接带走进程。
        //    这个方法里 CacheHome.Scan() 要遍历磁盘目录 —— 教室机上有受管权限、
        //    有杀软占用，UnauthorizedAccessException / IOException 都不是罕见情况，
        //    而且它们发生在第一行，连后面的 try 都碰不到。整段兜住。
        try
        {
            await ClearCacheCoreAsync();
        }
        catch (Exception ex)
        {
            AppLog.Exception("cache", ex, "清除旧版本缓存");
            try { await ShowCacheMessageAsync("清除缓存失败", ex.Message, "关闭"); }
            catch { /* 连提示都弹不出来就只能记日志了 */ }
        }
    }

    private async Task ClearCacheCoreAsync()
    {
        var stale = Services.CacheHome.Scan().Where(x => !x.IsCurrent).ToList();

        if (stale.Count == 0)
        {
            await ShowCacheMessageAsync("清除缓存",
                "没有可以清除的旧版本缓存。\n\n当前正在使用的那个缓存目录会被保留。", "关闭");
            return;
        }

        var bytes = stale.Sum(x => x.Bytes);
        var confirm = new ContentDialog
        {
            Title = "清除缓存",
            Content = $"将删除 {stale.Count} 个旧版本缓存目录，释放约 {FormatSize(bytes)}。\n\n"
                    + "当前正在使用的缓存目录会保留（里面的素材正被界面读取）；"
                    + "素材在下次用到时会自动重新解包，不影响设置与任何数据。",
            PrimaryButtonText = "清除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        // ⚠️ 原版带 XamlRoot；FA 的 ContentDialog 收 TopLevel（与本页其它确认框同一写法）。
        var top = TopLevel.GetTopLevel(this);
        var result = top is null ? await confirm.ShowAsync() : await confirm.ShowAsync(top);
        if (result != ContentDialogResult.Primary) return;

        var cleared = await Task.Run(() => Services.CacheHome.ClearAll());
        RefreshCacheList();

        var message = cleared.Removed == 0
            ? $"没有删除任何目录：{cleared.Failed} 个缓存目录正被占用，下次启动时会自动清理。"
            : $"已删除 {cleared.Removed} 个缓存目录，释放 {FormatSize(cleared.FreedBytes)}。";
        if (cleared.Removed > 0 && cleared.Failed > 0)
            message += $"\n另有 {cleared.Failed} 个目录正被占用，下次启动时会自动清理。";

        await ShowCacheMessageAsync("清除缓存", message, "关闭");
    }

    /// <summary>清除缓存的结果提示（上游 InfoBar/ContentDialog 的本地等价物：与页内其它弹窗同一套 ContentDialog）。</summary>
    private async Task ShowCacheMessageAsync(string title, string message, string closeText)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = closeText,
        };
        var top = TopLevel.GetTopLevel(this);
        if (top is null) await dialog.ShowAsync();
        else await dialog.ShowAsync(top);
    }

    private void RefreshCacheList()
    {
        var items = Services.CacheHome.Scan();
        var (bytes, files) = Services.CacheHome.Measure();

        CacheDirText.Text = $"存放位置：{Services.CacheHome.Root}";
        CacheSummaryText.Text = items.Count == 0
            ? "还没有版本缓存目录（用到素材时会自动建立）。"
            : $"共 {items.Count} 个版本目录 · {FormatSize(bytes)} · {files} 个文件";

        _cachePage = RenderPagedList(CacheList, items, _cachePage, BuildCacheRow,
                                     CachePager, CachePageText, CachePrevButton, CacheNextButton);
    }

    /// <summary>单行：左边目录名 + 占用/时间，右边「打开」「删除」（当前正在用的那个不给删）。</summary>
    private StackPanel BuildCacheRow(Services.CacheInstanceInfo inst)
    {
        var meta = $"{FormatSize(inst.Bytes)}　·　{inst.FileCount} 个文件　·　建立于 {inst.CreatedLocal:yyyy-MM-dd HH:mm}"
                   + (inst.IsCurrent ? "　·　当前正在使用" : "");

        return BuildStorageRow(inst.Name, meta, inst.FullPath, inst.IsCurrent,
                               "在文件资源管理器中打开这个缓存目录。",
                               "当前正在使用的版本目录，不能删除。",
                               "删掉这个版本的素材缓存；素材在下次用到时会自动重新解包。",
                               () => DeleteCacheInstanceAsync(inst));
    }

    private async Task DeleteCacheInstanceAsync(Services.CacheInstanceInfo inst)
    {
        var confirm = new ContentDialog
        {
            Title = "删除缓存目录",
            Content = $"删除 {inst.Name}？\n\n里面的素材在下次用到时会自动重新解包，不影响设置与任何数据。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        var top = TopLevel.GetTopLevel(this);
        var result = top is null ? await confirm.ShowAsync() : await confirm.ShowAsync(top);
        if (result != ContentDialogResult.Primary) return;

        Services.CacheHome.TryDelete(inst.Name);
        RefreshCacheList();
    }

    /// <summary>
    /// 「本地缓存」与「本地日志」的行长得一模一样（左边两行字，右边打开/删除），差别只有文案与
    /// 删除回调 ⇒ 抽成一份，别写两遍。
    /// ⚠️ 用 Grid 排「左伸缩 + 右动作」：Avalonia 的 Grid **没有 ColumnSpacing**，
    ///    右列的 12 用左列的右 Margin 模拟（与 HistoryRow / BuildInstallerRow 同一手法）。
    /// </summary>
    private static StackPanel BuildStorageRow(
        string title, string meta, string fullPath, bool isCurrent,
        string openTip, string currentDeleteTip, string deleteTip,
        Func<Task> delete)
    {
        var name = new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        var sub = new TextBlock { Text = meta, FontSize = 12, Opacity = 0.65, TextWrapping = TextWrapping.Wrap };

        var open = new Button { Content = "打开" };
        ToolTip.SetTip(open, openTip);
        open.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{fullPath}\"") { UseShellExecute = true }); }
            catch { /* 打不开就算了 */ }
        };

        var del = new Button { Content = "删除" };
        if (isCurrent)
        {
            del.IsEnabled = false;
            ToolTip.SetTip(del, currentDeleteTip);
        }
        else
        {
            ToolTip.SetTip(del, deleteTip);
            del.Click += async (_, _) => await delete();
        }

        var actions = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        actions.Children.Add(open);
        actions.Children.Add(del);

        var left = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 12, 0) };
        left.Children.Add(name);
        left.Children.Add(sub);

        var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(left, 0);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(left);
        grid.Children.Add(actions);

        var host = new StackPanel { Spacing = 0 };
        host.Children.Add(grid);
        return host;
    }
}
