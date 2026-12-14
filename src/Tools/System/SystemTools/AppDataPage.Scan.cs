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
/// AppDataPage 的**扫描与体积统计**：取消扫描、后台扫描、逐个目录统计体积和按大小排序。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public partial class AppDataPage
{
    private void CancelScan()
    {
        var cts = _cts;
        _cts = null;
        if (cts is null) return;

        try
        {
            cts.Cancel();
        }
        catch (Exception ex)
        {
            AppLog.Exception("appdata", ex, "取消 AppData 统计");
        }
    }

    // ── 扫描 ──────────────────────────────────────────────────────────

    private async void Rescan_Click(object? sender, RoutedEventArgs e)
    {
        try { await ScanAsync(); }
        catch (Exception ex) { AppLog.Catch("appdata", "重新扫描 AppData", ex); }
    }

    private async Task ScanAsync()
    {
        if (_busy) return;

        CancelScan();
        var cts = new CancellationTokenSource();
        _cts = cts;

        _ready = false;
        _measuring = true;

        LoadingPanel.IsVisible = true;
        EmptyPanel.IsVisible = false;
        CleanBar.IsVisible = false;
        EntryListPanel.Children.Clear();
        _visuals.Clear();
        CountLine.Text = "正在读取目录结构…";

        // ── 阶段 A：只读目录结构（秒出）──
        List<AppDataFolder> folders;
        List<AppDataEntry> clean;

        try
        {
            (folders, clean) = await Task.Run(() =>
            {
                var f = AppDataScan.TopFolders().ToList();
                var c = AppDataScan.FindCleanable().ToList();
                return (f, c);
            }, cts.Token);
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested) return;
            AppLog.Fail("appdata", ex, "读取 AppData 目录结构");
            _measuring = false;
            ShowEmpty("读取目录结构失败，详情见日志。");
            return;
        }

        if (cts.IsCancellationRequested) return;

        _foldersLocal.Clear();
        _foldersLocal.AddRange(folders.Where(f => f.Zone == AppDataZone.Local).Select(AppDataRow.FromFolder));
        _foldersRoaming.Clear();
        _foldersRoaming.AddRange(folders.Where(f => f.Zone == AppDataZone.Roaming).Select(AppDataRow.FromFolder));
        _clean.Clear();
        _clean.AddRange(clean.Select(AppDataRow.FromEntry));

        _ready = true;
        FillCategories();
        ShowCategory();
        LoadingPanel.IsVisible = false;

        AppLog.Info("appdata",
            $"目录结构读取完成｜本地一级目录={_foldersLocal.Count}｜漫游一级目录={_foldersRoaming.Count}"
            + $"｜可清理项={_clean.Count}");

        // ── 阶段 B：后台逐个统计体积 ──
        var queue = new List<AppDataRow>(_foldersLocal.Count + _foldersRoaming.Count + _clean.Count);
        queue.AddRange(_foldersLocal);
        queue.AddRange(_foldersRoaming);
        queue.AddRange(_clean);

        await MeasureAllAsync(queue, cts);

        if (cts.IsCancellationRequested) return;

        _measuring = false;
        ShowCategory();
    }

    private async Task MeasureAllAsync(List<AppDataRow> queue, CancellationTokenSource cts)
    {
        foreach (var row in queue)
        {
            if (cts.IsCancellationRequested) return;

            var path = row.MeasuredPath;
            (long Bytes, int Files) measured;

            try
            {
                measured = await Task.Run(() => AppDataScan.Measure(path, cts.Token), cts.Token);
            }
            catch (Exception ex)
            {
                if (cts.IsCancellationRequested) return;
                AppLog.Exception("appdata", ex, $"统计目录体积｜路径={path}");
                continue;
            }

            if (cts.IsCancellationRequested) return;

            row.Bytes = measured.Bytes;
            row.Files = measured.Files;
            RefreshRowVisual(row);
            RefreshCounts();
            // 体积一到位这一行才「能清」，所以动作条也要跟着重算。
            UpdateActionBar();
        }

        if (cts.IsCancellationRequested) return;

        // 统计完按体积重排一次 —— "谁在占地方"这个问题的答案本来就要按体积看
        SortBySize(_foldersLocal);
        SortBySize(_foldersRoaming);
        SortBySize(_clean);

        var biggest = _foldersLocal.FirstOrDefault();
        if (biggest is not null && biggest.Bytes > 0)
            AppLog.Info("appdata",
                $"体积统计完成｜最大本地目录={biggest.Name}｜体积={AppLog.Size(biggest.Bytes)}");
    }

    private static void SortBySize(List<AppDataRow> rows)
    {
        rows.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
    }
}
