using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using FluentAvalonia.UI.Controls;
using AvaloniaDialog = FluentAvalonia.UI.Controls.ContentDialog;
using ClassSoftwareHub.Desktop.Services;
using Microsoft.Win32;

namespace ClassSoftwareHub.Desktop;

public sealed partial class MainWindow
{
    // ============================================================
    // 启动 / WebView2 初始化
    // ============================================================

    private Task BootAsync()
    {
        // 原生界面完全不依赖 WebView2 —— 所以缺了也照常进主界面。
        // 只有应用内网页浮层（WebSheet）需要它，那边会给「去安装 / 用浏览器打开」的兜底。
        _runtime.Probe();

        // 记一笔"这台电脑运行过的版本"（更新页的「历史版本」读的就是这份记录）
        Services.VersionHistory.Record();

        // 原生界面优先：启动时不加载任何网页。
        return Task.CompletedTask;
    }

    // ============================================================
    // 桥接动作
    // ============================================================

    public void HandleWindowCommand(string action)
    {
        switch (action)
        {
            case "minimize":
                WindowState = WindowState.Minimized;
                break;
            case "maximize":
                WindowState = WindowState.Maximized;
                break;
            case "restore":
                WindowState = WindowState.Normal;
                break;
            case "toggleMaximize":
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                break;
            case "close":
                Close();
                break;
        }
        _bridge.Send("shell.state", BuildStatePayload());
    }


    /// <summary>托盘菜单「检查更新」：查到新版就走更新流程，没有就明确说一声。</summary>
    private async Task CheckUpdateManualAsync()
    {
        try
        {
            var service = Services.Updating.UpdateService.CreateDefault();
            if (!service.Source.IsConfigured) return;

            var channel = Services.Updating.UpdateChannels.Parse(_settings.Current.UpdateChannel);
            var result = await service.CheckAsync(channel, ShellConfig.ShellVersion);

            if (result is { HasUpdate: true, Release: { } release })
            {
                // 记下"有新版本"：首页那颗「立即更新」靠它（自上游 1.2.0 移植）
                Services.Updating.UpdateNotice.Set(release);

                // 一样先问，绝不替用户做主（返回值是三态：Later / Now / Background）
                var choice = await Services.Updating.UpdateFlow.AskAsync(release, this);
                if (choice == Services.Updating.UpdateFlow.UpdateChoice.Now)
                    await Services.Updating.UpdateFlow.RunAsync(service, release, owner: this);
                else if (choice == Services.Updating.UpdateFlow.UpdateChoice.Background)
                    Services.Updating.UpdateFlow.StartBackgroundDownload(service, release);
                return;
            }

            // 已经是最新：清掉首页那颗「发现新版本」入口
            Services.Updating.UpdateNotice.Clear();

            await new AvaloniaDialog
            {
                Title = "当前已是最新版本",
                Content = $"当前：dv{ShellConfig.ShellVersion}\n通道：{Services.Updating.UpdateChannels.ToDisplay(channel)}",
                CloseButtonText = "确定",
            }.ShowAsync(this);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("update", "检查更新", ex);
        }
    }

    /// <summary>把自启项写进注册表 Run；开着「开机最小化」时附带 --minimized 参数。</summary>
    private void ApplyAutoStart()
    {
        try
        {
            const string runKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
            const string valueName = "ClassSoftwareHubDesktop";
            using var key = Registry.CurrentUser.OpenSubKey(runKey, writable: true);
            if (key is null) return;

            if (_settings.Current.AutoStart)
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) return;

                // ⛔ 跑的是构建产物（路径含 \bin\）时，别把自启指到 bin 下 ——
                //    那个目录随时会被清理/重建（重新编译就没了），指过去就是
                //    「开机时什么都没启动」、界面上开关却还开着。装了正式版就让自启走正式版。
                if (exe.Contains(@"\bin\", StringComparison.OrdinalIgnoreCase))
                {
                    var installed = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Programs", "ClassSoftwareHub", "ClassSoftwareHub.exe");
                    if (System.IO.File.Exists(installed)) exe = installed;
                }

                var cmd = _settings.Current.MinimizeOnStart ? $"\"{exe}\" --minimized" : $"\"{exe}\"";

                // 值没变就别写：避免每次启动都碰注册表（时间戳变了，排查问题时会误导）
                var current = key.GetValue(valueName) as string;
                if (!string.Equals(current, cmd, StringComparison.OrdinalIgnoreCase))
                {
                    key.SetValue(valueName, cmd);
                    AppLog.Info("startup",
                        $"开机自启项校正｜原值={(string.IsNullOrEmpty(current) ? "(无)" : current)}｜新值={cmd}");
                }
            }
            else if (key.GetValue(valueName) is not null)
            {
                key.DeleteValue(valueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("startupitem", "设置开机自启", ex);
        }
    }



    private async Task ExecuteScriptAsync(string script)
    {
        try
        {
            if (_sheetHost is { IsReady: true } host)
                await host.ExecuteScriptAsync(script);
        }
        catch (Exception __ex) { AppLog.Catch("app", "MainWindow.Ui", __ex, LogLevel.Debug); }
    }

    // ============================================================
    // 给网页的信息
    // ============================================================

    public object BuildInfoPayload() => new
    {
        appName = ShellConfig.AppName,
        appVersion = ShellConfig.ShellVersion,
        // ⚠️ 站点外壳脚本按 "winui3" 分支（它不懂 Avalonia）；移植版刻意保留这个值，避免网页侧行为变化。
        shell = "winui3",
        shellVersion = ShellConfig.ShellVersion,
        siteVersionTarget = ShellConfig.SiteVersionTarget,
        os = OsInfo.Describe(),
        osBuild = OsInfo.Version.Build,
        isWin11 = OsInfo.IsWindows11,
        webView2 = _runtime.Version ?? string.Empty,
        theme = _settings.Current.Theme,
        actualTheme = RootGrid.ActualThemeVariant.ToString(),
        backdrop = _settings.Current.Backdrop,
        alwaysOnTop = false,   // 主窗口固定不置顶（2026-12-05），字段保留是因为站点外壳脚本还在读
        autoStart = _settings.Current.AutoStart,
        telemetryEnabled = _settings.Current.TelemetryEnabled,
        webTransparent = _settings.Current.WebTransparent,
        zoom = _settings.Current.WebZoom,
        titleBarHeight = ShellConfig.TitleBarHeight,
        themeFromWeb = _themeFromWeb,
        siteUrl = ShellConfig.SiteUrl
    };

    public object BuildStatePayload() => new
    {
        theme = _settings.Current.Theme,
        actualTheme = RootGrid.ActualThemeVariant.ToString(),
        backdrop = _settings.Current.Backdrop,
        alwaysOnTop = false,   // 主窗口固定不置顶（2026-12-05），字段保留是因为站点外壳脚本还在读
        autoStart = _settings.Current.AutoStart,
        telemetryEnabled = _settings.Current.TelemetryEnabled,
        webTransparent = _settings.Current.WebTransparent,
        zoom = _settings.Current.WebZoom,
        isMaximized = WindowState == WindowState.Maximized,
        navigated = _sheetHost is { IsReady: true },
    };

    /// <summary>
    /// 启动最大化：Opened 后补一次，下一个 UI 轮次再确认一次
    /// （Show 之后框架会用 Width/Height 覆盖一次状态，只补一次有时会被吃掉）。
    /// </summary>
    private void EnsureStartMaximized()
    {
        if (!_startMaximized) return;
        try
        {
            if (WindowState != WindowState.Maximized) WindowState = WindowState.Maximized;

            // Avalonia 的 WindowState 会在 Show 之后被 Width/Height 覆盖一次（这就是"看着不全屏"的原因）。
            // 这里再用 Win32 的 SW_MAXIMIZE 兜一次：HWND 级别最大化，谁也覆盖不掉。
            var hwnd = Platform.Backdrop.TryGetHwnd(this);
            if (hwnd != IntPtr.Zero)
            {
                Platform.NativeMethods.ShowWindow(hwnd, 3 /*SW_MAXIMIZE*/);
                Core.AppLog.Info("window", "启动最大化｜SW_MAXIMIZE 已下发｜状态=" + WindowState);
            }

            // 下一轮再确认一次（框架补尺寸是异步的），确认完只记日志，不再反复 Maximize
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    var h = Platform.Backdrop.TryGetHwnd(this);
                    if (h != IntPtr.Zero && !Platform.NativeMethods.IsZoomed(h))
                        Platform.NativeMethods.ShowWindow(h, 3);
                    Core.AppLog.Info("window", "启动最大化｜补正完成｜状态=" + WindowState + "｜zoomed=" + (h != IntPtr.Zero && Platform.NativeMethods.IsZoomed(h)));
                }
                catch (Exception __ex) { AppLog.Catch("app", "MainWindow.Ui", __ex, LogLevel.Debug); }
            }, Avalonia.Threading.DispatcherPriority.Loaded);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("window", "启动最大化补正", ex, Core.LogLevel.Debug);
        }
    }
}
