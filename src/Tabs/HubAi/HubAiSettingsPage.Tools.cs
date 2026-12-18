using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Services.HubAi;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

public sealed partial class HubAiSettingsPage : PageBase
{
    // ══════════════════════════════════════════════════════
    //  工具包（可选安装）
    // ══════════════════════════════════════════════════════

    private bool _installingToolPack;

    private void RefreshToolState()
    {
        var pack = ToolPackStore.Load();

        if (pack is not null)
        {
            ToolPackState.Text = $"已安装 v{pack.Version} · {pack.Tools.Count} 个工具";
            ToolPackRemoveBtn.IsEnabled = true;
            return;
        }

        ToolPackState.Text = ToolPackStore.IsInstalled ? "工具包已损坏，请重新下载" : "未安装";
        ToolPackRemoveBtn.IsEnabled = ToolPackStore.IsInstalled;
    }

    private async void ToolsToggle_Toggled(object? sender, RoutedEventArgs e)
    {
        try { await ToolsToggle_ToggledAsync(sender, e); }
        catch (Exception ex) { AppLog.Catch("hubai", "切换 AI 工具", ex); }
    }

    private async Task ToolsToggle_ToggledAsync(object? sender, RoutedEventArgs e)
    {
        if (_loading || _installingToolPack) return;

        if (ToolsToggle.IsChecked != true)
        {
            App.Settings.Current.HubAiToolsEnabled = false;
            App.Settings.Save();
            AppLog.Step("hubai", "AI 工具｜状态=已关闭｜影响=工具定义不再交给模型");
            return;
        }

        if (ToolPackStore.Load() is not null)
        {
            App.Settings.Current.HubAiToolsEnabled = true;
            App.Settings.Save();
            return;
        }

        await InstallToolPackAsync(fromToggle: true);
    }

    private async void UpdateToolPack_Click(object? sender, RoutedEventArgs e)
    {
        try { await InstallToolPackAsync(fromToggle: false); }
        catch (Exception ex) { AppLog.Catch("hubai", "更新工具包", ex); }
    }

    private void RemoveToolPack_Click(object? sender, RoutedEventArgs e)
    {
        ToolPackStore.Remove();

        App.Settings.Current.HubAiToolsEnabled = false;
        App.Settings.Save();

        _loading = true;
        try { ToolsToggle.IsChecked = false; }
        finally { _loading = false; }

        RefreshToolState();
        ShowToolResult(true, "工具包已移除，相应能力不再可用。");
    }

    private async Task InstallToolPackAsync(bool fromToggle)
    {
        if (_installingToolPack) return;
        _installingToolPack = true;

        ToolPackRing.IsActive = true;
        ToolPackUpdateBtn.IsEnabled = false;
        ToolPackState.Text = "正在下载";

        try
        {
            var result = await ToolPackInstaller.InstallAsync();
            ShowToolResult(result.Ok, result.Message);
            RefreshToolState();

            if (result.Ok)
            {
                App.Settings.Current.HubAiToolsEnabled = true;
                App.Settings.Save();

                _loading = true;
                try { ToolsToggle.IsChecked = true; }
                finally { _loading = false; }
            }
            else if (fromToggle)
            {
                _loading = true;
                try { ToolsToggle.IsChecked = false; }
                finally { _loading = false; }

                App.Settings.Current.HubAiToolsEnabled = false;
                App.Settings.Save();
            }
        }
        catch (Exception ex)
        {
            AppLog.Exception("hubai", ex, "安装工具包｜入口=设置页");
            ShowToolResult(false, "下载失败，详情见日志。");

            if (fromToggle)
            {
                _loading = true;
                try { ToolsToggle.IsChecked = false; }
                finally { _loading = false; }
            }
        }
        finally
        {
            _installingToolPack = false;
            ToolPackRing.IsActive = false;
            ToolPackUpdateBtn.IsEnabled = true;
            RefreshToolState();
        }
    }

    private void ShowToolResult(bool ok, string message)
    {
        ToolBar.Severity = ok ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        ToolBar.Title = ok ? "工具包已就绪" : "工具包获取失败";
        ToolBar.Message = message;
        ToolBar.IsOpen = true;
    }
}
