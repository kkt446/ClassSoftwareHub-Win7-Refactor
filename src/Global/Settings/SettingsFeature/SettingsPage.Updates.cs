using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Controls;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Views;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services.Updating;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// SettingsPage 的**软件更新设置**：更新频道、自动检查/自动下载、安装时机和手动检查更新。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class SettingsPage
{
    // ══════════════════════════ 更新 ══════════════════════════

    private readonly UpdateService _updater = UpdateService.CreateDefault();
    private bool _updateBusy;

    private void ChannelChoice_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (ChannelCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string channel) return;
        App.Settings.Current.UpdateChannel = channel;
        App.Settings.Current.UpdateChannelSetByUser = true;
        App.Settings.Save();

        UpdateStatus.Text = channel == UpdateChannels.Insider
            ? "Insider 通道：优先收 Pre-release；正式版发出来比当前还新时，也会自动跟上。"
            : "稳定通道：只收 Latest（正式发布）的版本。";
    }

    private void AutoCheckSwitch_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.AutoCheckUpdate = AutoCheckSwitch.IsChecked == true;
        App.Settings.Save();
    }

    /// <summary>「自动下载更新」开关（自上游 1.2.4 移植）：发现更新后是否跳过询问、直接后台下载。</summary>
    private void AutoDownloadSwitch_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.AutoDownloadUpdate = AutoDownloadSwitch.IsChecked == true;
        App.Settings.Save();
    }

    /// <summary>「安装时机」下拉（自上游 1.2.4 移植）：下载完成后的安装包按它决定怎么装。</summary>
    private void InstallModeCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (InstallModeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;

        App.Settings.Current.UpdateInstallMode = UpdateInstallModes.Parse(tag);
        App.Settings.Save();
    }

    /// <summary>检查更新：查到新版先弹窗问用户要不要装（不强制）。</summary>
    private async void CheckUpdate_Click(object? sender, RoutedEventArgs e)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        CheckButton.IsEnabled = false;
        UpdateStatus.Text = "正在检查更新…";

        try
        {
            var channel = UpdateChannels.Parse(App.Settings.Current.UpdateChannel);
            var result = await _updater.CheckAsync(channel, ShellConfig.ShellVersion);

            App.Settings.Current.LastUpdateCheck = DateTimeOffset.Now.ToUnixTimeSeconds();
            App.Settings.Save();

            UpdateStatus.Text = result.Message;

            if (result is { HasUpdate: true, Release: { } release })
            {
                // 记下"有新版本"：首页那颗「立即更新」靠它（2026-10-18 自上游 1.2.0 移植）
                Services.Updating.UpdateNotice.Set(release);

                // ⛔ 这里原来会把发版正文渲染进设置卡（UpdateNotes）。上游 2026-10-26 去掉：
                //    一屏 Markdown 撑满整页、还把配图链接显示成源码，用户直接说"排版该改一改"。
                //    正文改由下面的更新对话框展示（它只挑「前言」要点，已洗干净）。
                UpdateStatus.Text = $"发现新版本 {release.Tag}，可自行选择是否安装。";

                // 先问；选「稍后」就什么都不做
                // ⚠️ 原版首参 XamlRoot 是 WinUI 的弹窗宿主；移植版 UpdateFlow 改收 owner（TopLevel）。
                var choice = await UpdateFlow.AskAsync(release, TopLevel.GetTopLevel(this));
                if (choice == UpdateFlow.UpdateChoice.Later) return;

                // 「后台下载」：不弹进度窗，下完发系统通知，装不装等用户点。
                if (choice == UpdateFlow.UpdateChoice.Background)
                {
                    if (UpdateFlow.StartBackgroundDownload(_updater, release))
                        UpdateStatus.Text = $"已转入「任务进行」页下载 {release.Tag}，可在该页查看进度并安装。";
                    else
                        UpdateStatus.Text = "已有一个更新正在后台下载，可在「任务进行」页查看。";
                    return;
                }

                if (!await UpdateFlow.RunAsync(_updater, release, owner: TopLevel.GetTopLevel(this)))
                    UpdateStatus.Text = "更新失败：可稍后重试，或前往发布页手动下载新版本。";
            }
        }
        catch (Exception ex)
        {
            UpdateStatus.Text = "检查失败：" + ex.Message;
        }
        finally
        {
            _updateBusy = false;
            CheckButton.IsEnabled = true;
        }
    }
}
