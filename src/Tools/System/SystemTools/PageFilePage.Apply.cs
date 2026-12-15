using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ClassSoftwareHub.Desktop.Controls;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

public sealed partial class PageFilePage : PageBase
{
    // ── 应用 ─────────────────────────────────────────────────────────────

    /// <summary>
    /// 提交时用的完整配置：界面上每个盘的当前选择，**加上界面上看不到的盘**。
    /// <para>
    /// ⚠️ 后半句是关键：<c>PagingFiles</c> 是整体覆盖写的。如果某台机器配了一个当前没挂上的盘
    /// （U 盘位、没分配盘符的卷），不带回去就等于替用户删掉了那一行配置。
    /// </para>
    /// </summary>
    private List<PageFilePlan> BuildTargetPlans()
    {
        var plans = _drives
            .Select(d => _pending.TryGetValue(d.Drive, out var plan) ? plan : d.Plan)
            .ToList();

        plans.AddRange(PageFileService.OrphanPlans());

        return plans;
    }

    private async Task ApplyPendingAsync()
    {
        if (_busy || PendingCount == 0) return;
        if (_dialogOpen) return;

        var plans = BuildTargetPlans();

        // 这次动没动分页文件本身。只改「系统盘锁定」时不校验、也不写 PagingFiles
        var plansChanged = _autoChanged || _pending.Count > 0;

        // 与服务层同一套校验：越界的大小写进去之后，Windows 不会报错，只是这个盘实际没有分页文件
        if (plansChanged && !_autoPending)
        {
            if (PageFileRules.ValidateAll(plans) is { } none)
            {
                ShowNotice(none, InfoBarSeverity.Warning);
                return;
            }

            foreach (var plan in plans)
            {
                var free = _drives.FirstOrDefault(d => d.Drive == plan.Drive)?.UsableMb ?? 0;
                if (PageFileRules.Validate(plan, free) is { } error)
                {
                    ShowNotice($"{plan.Drive} {error}", InfoBarSeverity.Warning);
                    return;
                }
            }
        }

        var summaryParts = new List<string>();

        if (plansChanged)
        {
            summaryParts.Add(_autoPending
                ? "改为由系统自动管理所有驱动器的分页文件大小。"
                : string.Join("\n", plans
                    .Where(p => p.Mode != PageFileMode.None)
                    .Select(p => $"{p.Drive}  {p.SizeText}")));
        }

        if (_osLockChanged)
            summaryParts.Add(_osLockPending ? "允许系统在系统盘保留分页文件。" : "解除系统盘的分页文件锁定。");

        var summary = string.Join("\n", summaryParts);

        if (!await ConfirmAsync("应用虚拟内存设置",
                $"{summary}\n\n需要一次管理员授权。改动在重启之后生效。"))
            return;

        _busy = true;
        PendingBar.IsVisible = false;

        try
        {
            var result = await PageFileService.ApplyAsync(
                _autoPending, plans, plansChanged, _osLockChanged ? _osLockPending : null);

            if (!result.Ok)
            {
                ShowNotice(result.Error ?? "应用失败。", InfoBarSeverity.Warning);
                _failedMode = true;
                return;
            }

            _pending.Clear();
            _autoCurrent = _autoPending;
            _autoChanged = false;

            Reload();
            ShowNotice("已应用，重启后生效。", InfoBarSeverity.Success);
        }
        finally
        {
            // ⚠️ 这里**只**放开忙碌标记与刷新提示条，不重读。
            //    重读会把 _pending 清空 —— 而失败分支特意保留了队列好让用户直接重试。
            _busy = false;
            UpdatePendingUi();
        }
    }
}
