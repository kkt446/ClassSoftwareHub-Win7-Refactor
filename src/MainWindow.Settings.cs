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
/// MainWindow 的**窗口设置与快捷键**：置顶/遥测/开机启动/最小化/托盘设置、快捷键初始化与分发。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>
    /// 主窗口置顶开关（Web 壳的 <c>shell.setAlwaysOnTop</c> 还在调）。
    ///
    /// <para>
    /// ⚠️ 2026-12-05：主窗口**不再允许置顶**，这里只保留接口与存档字段（旧存档 / 旧 Web 壳不会因为找不到方法而报错），
    /// 实际的 <c>Topmost</c> 恒为 <c>false</c>。要置顶的是常用工具浮窗（<c>PaletteOnTop</c>）与侧边栏
    /// （<c>SidebarTopMostMode</c>），不是主界面。
    /// </para>
    /// </summary>
    public void SetAlwaysOnTop(bool value)
    {
        if (value)
            Core.AppLog.Info("window", "主窗口置顶请求被忽略｜原因=主界面固定不置顶（置顶的是常用工具浮窗与侧边栏）");

        _settings.Current.AlwaysOnTop = false;
        Topmost = false;
        _settings.Save();
        _bridge.Send("shell.state", BuildStatePayload());
    }

    public void SetTelemetryEnabled(bool value)
    {
        _settings.Current.TelemetryEnabled = value;
        _settings.Current.TelemetryAsked = true;
        _settings.Save();
    }

    public void SetAutoStart(bool value)
    {
        _settings.Current.AutoStart = value;
        ApplyAutoStart();
        _settings.Save();
        _bridge.Send("shell.state", BuildStatePayload());
    }

    /// <summary>开机最小化启动（依赖开机自启：不打开自启时不会被用到）。</summary>
    public void SetMinimizeOnStart(bool value)
    {
        _settings.Current.MinimizeOnStart = value;
        ApplyAutoStart();
        _settings.Save();
        _bridge.Send("shell.state", BuildStatePayload());
    }

    /// <summary>点关闭时收进托盘（true）/ 直接退出（false）。</summary>
    public void SetCloseToTray(bool value)
    {
        _settings.Current.CloseToTray = value;
        _settings.Save();
    }

    /// <summary>工具浮窗是否始终置顶。</summary>
    public void SetPaletteOnTop(bool value)
    {
        _settings.Current.PaletteOnTop = value;
        _settings.Save();
        Views.ToolPaletteWindow.ApplyOnTopSetting();
    }

    // ============================================================
    // 托盘图标：主窗口藏起来、工具浮窗、退出都从这儿走
    // ============================================================

    /// <summary>
    /// 全局快捷键（自上游 dv1.2.3-insider1.2 移植）。
    /// 主窗口句柄建好后挂一次，之后设置改了调 <see cref="ApplyHotkeys"/> 重新注册。
    /// </summary>
    private void InitHotkeys()
    {
        try
        {
            _hotkeys = new Services.HotkeyService(this, OnHotkey);
            ApplyHotkeys();
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("hotkey", ex, "初始化全局快捷键");
        }
    }

    /// <summary>
    /// 设置迁移导入之后把「立刻看得出差别」的那几项重新应用一次
    /// （自上游 dv1.2.3-insider1.1 移植）。
    ///
    /// <para>
    /// 只重放**不需要重启**的项：主题、材质、置顶、托盘开关、侧边栏模块、全局快捷键。
    /// ⛔ 不要在这里重建主窗口 —— 迁移包里可能有窗口尺寸，重建会让整扇界面闪一下。
    /// </para>
    /// </summary>
    public void ReloadSettingsAfterMigration()
    {
        try
        {
            // _settings 是 readonly 字段，但它指向的就是 App.Settings 这个单例 ——
            // 迁移写的是同一实例的 Current，所以不需要（也不能）重新赋值。
            ApplyTheme(_settings.Current.Theme);
            ApplyBackdrop(_settings.Current.Backdrop);
            Topmost = _settings.Current.AlwaysOnTop;

            ApplyHotkeys();
            Views.ToolSidebarWindow.ApplyModules();

            Core.AppLog.Step("migration", "设置迁移后已重新应用主题 / 材质 / 置顶 / 快捷键 / 侧边栏");
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("migration", ex, "迁移后重新应用设置");
        }
    }

    /// <summary>按当前设置重新注册全部组合键（设置页改完调它）。</summary>
    public void ApplyHotkeys()
    {
        try
        {
            _hotkeys?.Apply(_settings.Current);
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("hotkey", ex, "重新注册全局快捷键");
        }
    }

    /// <summary>没注册上的组合键说明（设置页用来逐项提示「被哪个程序占用了」）。</summary>
    public IReadOnlyList<string> HotkeyConflicts => _hotkeys?.Conflicts ?? Array.Empty<string>();

    /// <summary>录制新组合键之前先把全部组合键撤下，录完再 <see cref="ApplyHotkeys"/>。</summary>
    public void SuspendHotkeys() => _hotkeys?.Suspend();

    /// <summary>快捷键按下去之后要干什么。全部走「开窗口 / 切页面」，不弹模态框。</summary>
    private void OnHotkey(Services.HotkeyAction action)
    {
        try
        {
            switch (action)
            {
                case Services.HotkeyAction.ShowMain:
                    ShowFromTray();
                    break;

                case Services.HotkeyAction.Announce:
                    ShowFromTray();
                    Shell.NavigateTo("announce");
                    break;

                case Services.HotkeyAction.Timer:
                    ShowFromTray();
                    Shell.NavigateTo("tools");
                    break;

                case Services.HotkeyAction.PptTouch:
                    ShowFromTray();
                    Shell.NavigateTo("ppttouch");
                    break;

                case Services.HotkeyAction.FileSearch:
                    Views.FileSearchWindow.ShowWindow();
                    break;
            }

            Core.AppLog.Info("hotkey", $"快捷键触发｜动作={Services.HotkeyService.ActionName(action)}");
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("hotkey", ex, $"处理快捷键动作｜动作={action}");
        }
    }
}
