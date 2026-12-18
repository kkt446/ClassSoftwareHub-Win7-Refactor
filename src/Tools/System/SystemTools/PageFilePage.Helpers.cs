using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Controls;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

public sealed partial class PageFilePage : PageBase
{
    // ── 界面小工具 ───────────────────────────────────────────────────────

    private async Task<bool> ConfirmAsync(string title, string message)
    {
        if (_dialogOpen) return false;

        _dialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 460,
                },
                PrimaryButtonText = "继续",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };

            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        catch (Exception ex)
        {
            AppLog.Catch("pagefile", "显示确认框", ex);
            return false;
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private void ShowNotice(string message, InfoBarSeverity severity)
    {
        // NoticeBar 平时 Collapsed（避免那条外边距在页头下面撑出空档），用之前先放出来
        NoticeBar.IsVisible = true;
        NoticeBar.Severity = severity;
        NoticeBar.Message = message;
        NoticeBar.IsOpen = true;
    }

    // ── Hub AI ───────────────────────────────────────────────────────────

    private void HubAiEntry_Click(object? sender, RoutedEventArgs e) => AiFlyout.Toggle();

    /// <summary>
    /// 给浮层准备这一页的现场数据。
    /// <para>
    /// 分页文件是少数「改错了不会立刻报错、但会以别的症状出现」的设置，所以把每个盘的
    /// 可用空间、当前配置、待应用目标都摆给模型 —— 它才能答"这盘够不够""我该设多大"。
    /// </para>
    /// </summary>
    private PageContextDoc BuildAiContext()
    {
        var doc = new PageContextDoc(
            "虚拟内存",
            "这一页管理的是分页文件（虚拟内存），配置存在 HKLM，需要管理员授权，**重启后才生效**。" +
            "回答时按下面的实际数据说话，直接点名是哪个盘；不要给与本页无关的建议。" +
            "⚠️ 你无法替用户改设置，也不要说「已经帮你改好了」—— 改动只能由用户自己选驱动器、" +
            "改选项、再点右下角提示条的主按钮完成。");

        doc.Add("状态", new
        {
            自动管理 = _autoCurrent,
            目标自动管理 = _autoChanged ? _autoPending : (bool?)null,
            系统盘锁定 = _osLockCurrent switch
            {
                OsVolumeLock.Locked => "已锁定：分页文件只能留在系统盘",
                OsVolumeLock.Unlocked => "已解除",
                OsVolumeLock.Absent => "没有设置（等于不干预）",
                _ => "读不到",
            },
            目标系统盘锁定 = _osLockChanged ? _osLockPending : (bool?)null,
            待应用项数 = PendingCount,
            正在应用 = _busy,
            允许的最小值MB = PageFileRules.MinAllowedMb,
            当前已分配 = PageFileService.AllocatedBytes() is var b && b > 0 ? AppLog.Size(b) : "无",
        });

        doc.Add("驱动器", _drives.Select(d => new
        {
            d.Drive,
            卷标 = d.Label,
            可用MB = d.FreeMb,
            可用于分页文件MB = d.UsableMb,
            总容量MB = d.TotalMb,
            当前设置 = d.Plan.SizeText,
            当前初始大小MB = d.Plan.MinMb,
            当前最大值MB = d.Plan.MaxMb,
            当前文件大小 = d.FileText,
            待应用目标 = _pending.TryGetValue(d.Drive, out var t) ? t.SizeText : null,
        }).ToList());

        doc.Add("界面上看不到但配置里存在的驱动器",
            PageFileService.OrphanPlans().Select(p => new { p.Drive, 设置 = p.SizeText }).ToList());

        doc.Add("本页的硬规则", new
        {
            大小下限 = "16 MB",
            上限 = "不能超过该盘可用空间，否则分页文件建不出来，而系统不会报错",
            至少一个 = "不允许所有驱动器都设为「无分页文件」",
            生效时机 = "重启",
            系统盘锁定 = "系统盘锁定开着时，即使把每个盘的分页文件都设到别处，系统仍会在系统盘另建一份；" +
                        "用户说「设了不管用、C 盘还是有 pagefile」时先看这一项",
            三种设置的含义 = new
            {
                自定义大小 = "固定占用，初始值立即分配、最大值为上限",
                系统管理的大小 = "由系统按需要伸缩，注册表里写作 0 0",
                无分页文件 = "这个盘不放分页文件（注册表里整条不写，不是写 0）",
            },
        });

        doc.Add("界面怎么操作", new
        {
            选驱动器 = "点列表里的一行",
            改这一盘的设置 = "在下方三选一，选「自定义大小」时填初始与最大",
            应用 = "右下角提示条的主按钮，一次授权",
            单项取消 = "提示条清单里每行右侧的「取消」",
        });

        return doc;
    }
}
