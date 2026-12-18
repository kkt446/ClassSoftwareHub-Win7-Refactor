using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Controls;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data.Tweaks;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Views;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

public sealed partial class SystemTweaksPage : PageBase
{
    // ── 界面小工具 ────────────────────────────────────────────────────────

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
                PrimaryButtonText = "应用这项",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };

            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        catch (Exception ex)
        {
            AppLog.Catch("tweaks", "显示确认框", ex);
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

    /// <summary>弹出提问浮层。浮层是公共控件，别在这一页另写一套动画与发送逻辑。</summary>
    private void HubAiEntry_Click(object? sender, RoutedEventArgs e) => AiFlyout.Toggle();

    /// <summary>
    /// 给浮层准备这一页的现场数据（上游 2026-10-31 二版）。
    /// <para>
    /// 这份数据不只是"列清单"，而是让模型**不必再问、也不必自己筛**：
    /// 已开启 / 已停用 / 待应用三份名单直接给出 —— 几十项让它自己从全表里筛，既慢又容易漏；
    /// 每项附「本机是否适用」，免得它在 Win10 上推荐一个 Win11 才有的开关；
    /// 「本页不做哪些」写明 —— 问「能不能关 UAC」时能直接答"这里没有"，而不是瞎猜。
    /// </para>
    /// </summary>
    private PageContextDoc BuildAiContext()
    {
        var build = SystemInfo.OsBuild();
        var all = TweakCatalog.All;

        var on = all.Where(TweakStore.IsOn).ToList();
        var unavailable = all.Where(t => !TweakRules.IsApplicable(t, build)).ToList();

        var doc = new PageContextDoc(
            "系统优化",
            "这一页把当前用户（HKCU）的界面与使用习惯设置收成一份清单，写入不需要管理员权限、不弹 UAC。" +
            "提问的人通常想知道：这一项具体改了什么、开了会不会影响上课 / 投影 / 打印、为什么拨了没反应。" +
            "回答时以「全部条目」里的项名、分组、注册表路径与当前值为准，直接点名是哪一项、在哪一组；" +
            "不要给「清理磁盘」「更新驱动」这类与本页无关的泛泛建议。" +
            "另有一条硬约束：你无法替用户改设置 —— 写入只能由他自己拨开关、再点右下角提示条的主按钮完成，" +
            "所以不要说你「已经帮你打开了」，要告诉他去点哪一项。" +
            "说话用大白话：UAC、CLSID 这类术语只供你自己判断，用户很可能不知道它们是什么；" +
            "被问到「为什么没有某项」时，用一句「会动到系统安全与系统服务，这一页不提供」说清即可，不要罗列术语。");

        doc.Add("状态", new
        {
            系统build = build,
            系统版本 = build >= TweakCatalog.Win11Build ? "Windows 11" : "Windows 10",
            本页条目总数 = all.Count,
            已启用的项数 = on.Count,
            本机不适用的项数 = unavailable.Count,
            待应用项数 = _pending.Count,
            正在应用 = _busy,
        });

        // 三份名单：模型一眼看到"现在开着什么""哪些点不动""哪些还没写进去"
        doc.Add("当前已启用", on.Select(t => new { t.Id, t.Header, 分组 = t.Group }).ToList());

        doc.Add("本机不适用（界面上整卡置灰、点不动）", unavailable.Select(t => new
        {
            t.Id,
            t.Header,
            原因 = t.MinBuild > 0
                ? $"需要 Windows 11 及以上（build ≥ {t.MinBuild}），本机 {build}"
                : $"仅 Windows 10 有效（build ≤ {t.MaxBuild}），本机 {build}",
        }).ToList());

        doc.Add("已排队待应用（拨了但还没写入注册表）", _pending.Select(kv => new
        {
            Id = kv.Key,
            项名 = all.FirstOrDefault(t => t.Id == kv.Key)?.Header ?? kv.Key,
            目标值 = kv.Value,
            写入后 = all.FirstOrDefault(t => t.Id == kv.Key) is { } d
                ? (kv.Value == d.OnValue ? "开" : kv.Value == d.OffValue ? "关" : $"第 {kv.Value} 档")
                : "",
        }).ToList());

        doc.Add("全部条目", all.Select(t => new
        {
            t.Id,
            t.Header,
            分组 = t.Group,
            说明 = t.Description,
            注册表 = t.FullPath,
            当前值 = TweakStore.EffectiveValue(t),
            当前是否开启 = TweakStore.IsOn(t),
            开 = t.OnValue,
            关 = t.OffValue,
            可选档位 = t.IsChoice
                ? t.Choices.Select(c => new { 文字 = c.Label, 值 = c.Value }).ToList()
                : null,
            待应用的目标值 = _pending.TryGetValue(t.Id, out var target) ? target : (int?)null,
            需要刷新 = t.Refresh switch
            {
                TweakRefresh.Tray => "任务栏（写完发 TraySettings 通知）",
                TweakRefresh.Desktop => "桌面（写完发刷新通知）",
                _ => "不需要",
            },
            改前需二次确认 = t.Risk == TweakRisk.Caution,
            本机是否适用 = TweakRules.IsApplicable(t, build),
        }).ToList());

        doc.Add("本页不做的事（被问到就这样答，不要自己推测能不能改）", new[]
        {
            "UAC、SmartScreen、Defender 等安全设置 —— 改错会让程序打不开，本页一律不提供",
            "系统服务（SysMain、搜索索引、打印后台）—— 停了机器变慢且很难联想到是优化工具所为",
            "Windows 更新策略 —— 教室机不更新比更新更麻烦",
            "右键菜单禁用项 —— 靠删 CLSID 实现，影响面大且难还原",
            "IE / Edge / WinRAR 等具体软件的设置 —— 装了才有意义，不属于系统层",
            "机器级设置（休眠、快速启动、分页文件）—— 在「系统功能」页，那里才提权",
        });

        doc.Add("界面怎么操作", new
        {
            拨开关或改下拉框 = "只排队，不立即写入注册表",
            应用更改 = "页面右下角提示条的主按钮，一次写入全部待应用项",
            单项取消 = "提示条的任务清单里，每行右侧有「取消」",
            提示被收起后 = "页面顶部出现「待应用 N 项」按钮，点它把提示叫回来",
            提示条的位置 = "右下角浮出，不随页面滚动",
        });

        return doc;
    }
}
