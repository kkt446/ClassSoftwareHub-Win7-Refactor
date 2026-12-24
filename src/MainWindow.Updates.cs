using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Win32;
using AvaloniaDialog = FluentAvalonia.UI.Controls.ContentDialog;
using Win32TrayIcon = ClassSoftwareHub.Desktop.Services.TrayIcon;

namespace ClassSoftwareHub.Desktop;

/// <summary>
/// MainWindow 的**更新检查与通知**：启动检查、发现新版本提示、下载完成/失败通知和托盘气泡。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class MainWindow
{
    private async Task CheckUpdateOnStartupAsync()
    {
        try
        {
            // 上次「静默安装」的退出码（由 UpdateService.RunInstaller 让 cmd 写下来的）。
            // 以前退出码从不被读取：安装失败时应用已经退了，用户下次启动仍是旧版本、
            // 且完全不知情 —— 这里补一句，别让更新静默失败。
            // ⚠️ 放在 AutoCheckUpdate 之前：用户关掉"自动检查更新"不代表他不关心"上次装失败了"。
            // ⚠️ 只在拿到**非 0** 退出码时才提示；读不到记录一律当没有（宁可漏报也不误报）。
            var installOutcome = Services.Updating.UpdateService.ConsumeInstallOutcome();
            if (installOutcome.HasValue && installOutcome.Value != 0)
            {
                ShowBalloon("上次更新可能没有成功",
                    $"安装程序返回了退出码 {installOutcome.Value}，本机仍是 dv{ShellConfig.ShellVersion}。\n" +
                    "可到「设置 → 检查更新」再试一次。", null);
            }

            if (!_settings.Current.AutoCheckUpdate) return;

            var service = Services.Updating.UpdateService.CreateDefault();
            if (!service.Source.IsConfigured) return;

            var channel = Services.Updating.UpdateChannels.Parse(_settings.Current.UpdateChannel);
            var result = await service.CheckAsync(channel, ShellConfig.ShellVersion);
            if (result is not { HasUpdate: true, Release: { } release }) return;

            // 记下"有新版本"：首页那颗「立即更新」靠它（自上游 1.2.0 移植）。
            // ⛔ 只存结果，不发起检查 —— 首页绝不能自己联网。
            Services.Updating.UpdateNotice.Set(release);

            // 设置里选了「发现更新后台静默下载」：不弹询问窗、不切页面，直接下。
            // 窗口在托盘里也照下 —— 这正是这个选项的用处（自上游 1.2.4 移植）。
            // ⚠️ 弹窗三态询问照旧保留：自动下载只覆盖"怎么下"，装不装仍按「安装时机」走。
            if (_settings.Current.AutoDownloadUpdate && release.Primary is not null)
            {
                Core.AppLog.Info("update", $"启动检查发现 {release.Tag}，按设置直接后台下载（不询问）");
                Services.Updating.UpdateFlow.StartBackgroundDownload(service, release);
                return;
            }

            // 这种启动方式主窗口是藏着的（--minimized / --palette / 直接收进托盘）
            // → 弹对话框没人看，改发一条系统通知，点通知再把界面叫出来
            if (!IsWindowVisible())
            {
                NotifyUpdateAvailable(release);
                return;
            }

            // 让用户自己决定；选「稍后」就安静放过，下次启动还会再问一次
            // ⚠️ 签名已变：首参 XamlRoot 去掉 → AskAsync(release, owner)；返回值由 bool 改为三态枚举
            var choice = await Services.Updating.UpdateFlow.AskAsync(release, this);
            if (choice == Services.Updating.UpdateFlow.UpdateChoice.Now)
                await Services.Updating.UpdateFlow.RunAsync(service, release, owner: this);
            else if (choice == Services.Updating.UpdateFlow.UpdateChoice.Background)
                Services.Updating.UpdateFlow.StartBackgroundDownload(service, release);
        }
        catch
        {
            // 启动时查更新失败就安静放过，别影响正常使用
        }
    }

    /// <summary>主窗口没露脸时，用系统通知提醒"有新版本"（点通知 = 打开主界面并重新走一次检查）。</summary>
    private void NotifyUpdateAvailable(Services.Updating.UpdateRelease release)
    {
        ShowBalloon($"发现新版本 {release.Tag}", "当前版本不是最新版，单击查看更新详情。",
            () => { ShowFromTray(); _ = CheckUpdateManualAsync(); });
    }

    /// <summary>
    /// 更新包下载完成：报一声，点通知打开首页看横幅（横幅上有「立即安装」）。
    ///
    /// ⚠️ 移植说明（WinUI → Avalonia）：原版这里优先走
    ///    <c>Microsoft.Windows.AppNotifications</c>（唯一能带「现在安装 / 稍后安装」按钮的通知形态），
    ///    注册失败才退回托盘气泡。Avalonia 侧没有对应设施，而本仓库系统通知本来就是**托盘气泡**
    ///    （见 <see cref="ShowBalloon"/> 注释：免安装形态下 AppNotification 要额外注册 AUMID/COM），
    ///    所以这里直接走气泡 —— 按钮语义由首页横幅承担（待装标记已在存档里，横幅会一直提醒到装上）。
    ///    ⚠️ 正因如此，**首页横幅是待装更新唯一的可见入口**（见 WelcomePage.RefreshUpdateReadyBar 注释），
    ///    下面必须先把它点亮：用户可能本来就停在首页，那种情况不会有任何导航、横幅不会自己出现。
    /// </summary>
    public void NotifyUpdateReady(string tag)
    {
        Shell.RefreshHomeUpdateBanner();

        ShowBalloon($"ClassSoftwareHub {tag} 下载完成", "安装包已通过校验，打开首页即可安装。",
            () => { ShowFromTray(); Shell.NavigateTo("home"); });
    }

    /// <summary>后台更新下载失败：报一声，别让人干等（直接走气泡，见 <see cref="NotifyUpdateReady"/>）。</summary>
    public void NotifyBackgroundDownloadFailed(string tag, string reason)
    {
        ShowBalloon($"ClassSoftwareHub {tag} 下载失败", $"{reason}\n可稍后在应用内重试。", null);
    }

    /// <summary>下载跑完的提示：完成报一声「好了」，失败也报一声（别让人以为还在下）。</summary>
    private void OnDownloadFinished(DownloadTask task)
    {
        // 进度弹窗正开着它 → 弹窗自己会弹「下载完成 / 下载失败」，不再叠加系统通知
        if (_dialogDownloadTaskIds.ContainsKey(task.Id)) return;

        // 更新包不走"下载完成"这条通知（自上游 1.2.0 移植）：
        // 它已经有一条「更新 x.y.z」任务卡片在那儿，点卡片的「安装」才是用户要做的事 ——
        // 再叠一条"下载完成，已保存到下载文件夹"只会把用户带偏。
        if (task.Kind == DownloadTaskKind.Update) return;

        if (task.State == DownloadState.Completed)
        {
            // 落点以**实际写入的路径**为准：用户可能这一条点了「下载到其他文件夹…」，
            // 也可能默认目录换了地方，写成固定值会指错位置（自上游 insider1.8 移植）。
            var folder = Path.GetDirectoryName(task.Path ?? "");
            if (string.IsNullOrEmpty(folder)) folder = DownloadService.SaveDir;
            ShowBalloon("下载完成", $"{task.FileName}\n已保存到：{folder}",
                () => { ShowFromTray(); Shell.NavigateTo("downloads"); });
        }
        else if (task.State == DownloadState.Failed)
        {
            ShowBalloon("下载失败", $"{task.Title} 下载未完成：{task.Error}",
                () => { ShowFromTray(); Shell.NavigateTo("downloads"); });
        }
    }

    /// <summary>
    /// 弹一条系统通知（托盘气泡），并记住"点它该干什么"。
    /// 不用 Windows 的 AppNotification 是因为免安装（unpackaged）下它要额外注册一套 AUMID/COM
    /// 激活器，而托盘气泡本来就在用（发现新版本那条），零依赖、装了就能用。
    /// </summary>
    private void ShowBalloon(string title, string text, Action? onClick)
    {
        _balloonAction = onClick;
        try { _tray?.ShowBalloon(title, text); }
        catch (Exception __ex) { AppLog.Catch("app", "MainWindow.Updates", __ex, LogLevel.Debug); }
    }
}
