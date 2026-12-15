using System.Collections.Generic;
using System.Threading.Tasks;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

public partial class AppDataPage : Platform.PageBase
{
    // ── 清理 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 清理一批目录。
    /// ⛔ 行菜单里的「清理」和底部动作条的「清理选中」**走的是同一个方法**。
    /// </summary>
    private async Task CleanAsync(IReadOnlyList<AppDataRow> rows)
    {
        if (_busy) return;

        var work = rows.Where(r => r.CanClean && r.Entry is not null).ToList();
        if (work.Count == 0) return;

        // 占用检测：这批涉及哪几类就问哪几类，别按行重复问
        var running = work.Select(r => r.Entry!.Kind)
                          .Distinct()
                          .SelectMany(AppDataScan.RunningApps)
                          .Distinct(StringComparer.OrdinalIgnoreCase)
                          .ToList();

        var total = work.Sum(r => Math.Max(0, r.Bytes));
        var fileCount = work.Sum(r => Math.Max(0, r.Files));

        var dialog = new ContentDialog
        {
            Title = work.Count == 1 ? $"清理「{work[0].Name}」？" : $"清理选中的 {work.Count} 个目录？",
            Content = BuildConfirmBody(work, total, fileCount, running),
            PrimaryButtonText = "清理",
            CloseButtonText = "取消",
            // ⚠️ 默认落在「取消」：删的是别人的数据，别让一个回车就动手
            DefaultButton = ContentDialogButton.Close,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        _busy = true;
        RescanButton.IsEnabled = false;
        CategoryBox.IsEnabled = false;
        UpdateActionBar();                       // 让三颗按钮一起变灰

        var okCount = 0;
        var partialCount = 0;   // 删掉了一部分、但有文件被占用跳过（见下面判定）
        var failCount = 0;
        var skipped = 0;
        var freed = 0L;
        var notes = new List<string>();
        var partialNotes = new List<string>();   // 「清掉一部分」的目录名，单独一张单子（别混进失败清单）

        // 登记一条清理任务，进度与结局都回报给「任务进行」（自上游 1.8）。
        // 为什么：清一个几百 MB 的缓存目录要几十秒，用户一旦切走页面，这边就只剩一个空壳，
        // 既看不到跑到哪、也不知道有没有完成。
        var totalBytes = Math.Max(1, work.Sum(r => Math.Max(0, r.Bytes)));
        var task = Services.DownloadManager.Current.TrackCleanup(
            work.Count == 1 ? $"清理「{work[0].Name}」" : $"清理 {work.Count} 个缓存目录", totalBytes);

        // 只有清理线程在写这两个量，所以不需要 Interlocked；节流到 120ms 一次，
        // 否则一个几万文件的小目录会把绑定刷爆。
        long deletedBytes = 0;
        long lastReportTick = 0;

        // ⚠️ 用全局 UI 调度器而不是页面自己的：清理跑起来之后用户很可能切去别的页面，
        //    这一页一旦不在可视化树里，它自己的调度就不可靠了 —— 进度会停在半路，
        //    而清理其实还在后台跑。Dispatcher.UIThread 在整个进程里都在。
        void OnBytesDeleted(long n)
        {
            deletedBytes += n;

            var tick = Environment.TickCount64;
            if (tick - lastReportTick < 120) return;
            lastReportTick = tick;

            var snapshot = deletedBytes;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                Services.DownloadManager.Current.ReportCleanupProgress(task, snapshot, totalBytes));
        }

        foreach (var row in work)
        {
            row.Busy = true;
            var before = Math.Max(0, row.Bytes);

            try
            {
                // ⚠️ **串行**跑：这是秒级动作，几条并行没有意义。
                var entry = row.Entry!;
                var outcome = await Task.Run(() => AppDataScan.Clean(entry, CancellationToken.None, OnBytesDeleted));

                // 清完重新量一次，把新体积如实显示出来
                var (bytes, files) = await Task.Run(() => AppDataScan.Measure(row.MeasuredPath, CancellationToken.None));
                row.Bytes = bytes;
                row.Files = files;

                if (outcome.Ok)
                {
                    okCount++;
                    skipped += outcome.Skipped;
                    freed += before - bytes;
                    row.Status = outcome.Skipped > 0 ? $"已清空（跳过 {outcome.Skipped} 项）" : "已清空";
                }
                else if (outcome.Cleaned > 0)
                {
                    // 「删掉一部分、剩下被占用」不算失败：只要清理有实际产出，任务就不标记为未完成。
                    partialCount++;
                    skipped += outcome.Skipped;
                    freed += before - bytes;
                    row.Status = $"部分清理（跳过 {outcome.Skipped} 项）";
                    partialNotes.Add($"「{row.Name}」：{outcome.Message}");
                }
                else
                {
                    failCount++;
                    row.Status = "";
                    notes.Add($"「{row.Name}」：{outcome.Message}");
                }
            }
            catch (Exception ex)
            {
                failCount++;
                row.Status = "";
                AppLog.Fail("appdata", ex, $"清理目录｜目录={row.Name}");
                notes.Add($"「{row.Name}」：遇到错误，详情见日志。");
            }
            finally
            {
                row.Busy = false;
            }
        }

        _busy = false;
        RescanButton.IsEnabled = true;
        CategoryBox.IsEnabled = true;

        // 任务收尾：清干净或「部分清掉」都算完成（剩下那几个被占用的文件，页面结果框里会说清），
        // 只有整个目录一个文件都没删掉才算未完成。
        if (failCount == 0 && (okCount > 0 || partialCount > 0))
            Services.DownloadManager.Current.CompleteCleanup(task, freed);
        else
            Services.DownloadManager.Current.FailExternal(task,
                failCount > 0 ? $"{failCount} 个目录未能完成" : "没有可清理的内容");

        // ⛔ 走 ShowCategory 而不是就地改：清完体积变小，计数行、下拉里的数字、动作条都要跟着重算。
        ClearAllChecks();
        ShowCategory();
        RefreshCounts();

        await InfoAsync(failCount == 0 && partialCount == 0 ? "清理完成" : "部分完成",
            BuildResultBody(okCount, partialCount, failCount, freed, skipped, notes, partialNotes));
    }
}
