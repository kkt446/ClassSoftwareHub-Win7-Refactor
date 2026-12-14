using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop;

/// <summary>
/// App 的**启动链接与启动模式标记**：取走 csh 启动链接、Shell 菜单入口、Shell 目标处理、命令行解析与 OOBE/托盘重启标记。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public partial class App
{
    /// <summary>取走本次启动带的链接（取一次即清空，免得重启窗口时重复跳转）。</summary>
    public static string? TakeStartupLink()
    {
        var link = _startupLink;
        _startupLink = null;
        return link;
    }

    /// <summary>
    /// 资源管理器右键菜单的一次性入口（自上游 dv1.2.3-insider1.1 移植）。
    ///
    /// <para>
    /// <see cref="Services.ShellMenu"/> 写进注册表的是
    /// <c>"csh.exe" --qr "%1"</c> / <c>--hash</c> / <c>--color</c> / <c>--ghost</c> / <c>--md</c> 这几条。
    /// 它们都是「针对一个文件开一扇独立窗」，不该把主界面拉出来盖住资源管理器。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 一律推到首帧之后再执行：窗口在建主界面的过程中抢焦点，用户会看到
    /// 主界面闪一下又被压下去。
    /// </para>
    /// </summary>
    private static void ScheduleShellMenuEntry()
    {
        string? switchName = null;

        try
        {
            var argv = Environment.GetCommandLineArgs();

            // 只认第一个出现的开关；后面的第一个非开关参数当文件路径
            foreach (var arg in argv)
            {
                var normalized = arg.Trim().ToLowerInvariant();
                if (normalized is "--qr" or "--hash" or "--color" or "--ghost" or "--md")
                {
                    switchName = normalized;
                    break;
                }
            }

            if (switchName is null) return;

            // 开关之后第一个存在的东西当目标路径（右键菜单总是把它放在最后，带引号）
            string? target = null;
            for (var i = 0; i < argv.Length; i++)
            {
                if (!argv[i].Trim().Equals(switchName, StringComparison.OrdinalIgnoreCase)) continue;

                for (var j = i + 1; j < argv.Length; j++)
                {
                    var candidate = argv[j].Trim().Trim('"');
                    if (candidate.Length == 0 || candidate.StartsWith("--", StringComparison.Ordinal)) continue;
                    target = candidate;
                    break;
                }

                break;
            }

            if (target is null) return;

            Core.AppLog.Info("shell", $"右键菜单入口｜动作={switchName}｜目标={target}");
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("shell", "解析右键菜单启动参数", ex);
            return;
        }

        var action = switchName;
        var path = Environment.GetCommandLineArgs()
            .SkipWhile(a => !a.Trim().Equals(action, StringComparison.OrdinalIgnoreCase))
            .Skip(1)
            .Select(a => a.Trim().Trim('"'))
            .FirstOrDefault(a => a.Length > 0 && !a.StartsWith("--", StringComparison.Ordinal));

        if (path is null) return;

        DispatcherTimer.RunOnce(() =>
        {
            try
            {
                // kind 归一成不带横杠的形式（"qr"/"md"/…），与 ShellTargetQueue 存的一致
                HandleShellTarget(action.TrimStart('-'), path);
            }
            catch (Exception ex)
            {
                Core.AppLog.Exception("shell", ex, $"右键菜单动作失败｜动作={action}");
            }
        }, TimeSpan.FromMilliseconds(600));
    }

    /// <summary>
    /// 按 kind 处理右键文件目标（自上游 ShellLauncher.Open 的语义移植，B3）。
    ///
    /// <para>
    /// 两条路共用：<b>①</b> 本次启动参数直接带的（<see cref="ScheduleShellMenuEntry"/>）；
    /// <b>②</b> 应用已运行时第二实例经 <see cref="Services.ShellTargetQueue"/> 转交来的
    /// （<see cref="StartActivateListener"/>）。一律开独立窗口，不经过主界面导航；
    /// <c>ghost</c> 例外 —— 幽灵文件清理是主窗口里的一页，不是独立小窗。
    /// </para>
    /// </summary>
    private static void HandleShellTarget(string kind, string path)
    {
        switch (kind)
        {
            case "qr":
                Views.QrShareWindow.Show(path);
                break;

            case "md":
                Views.MarkdownWindow.Show(path);
                break;

            case "hash":
                Views.HashCheckWindow.ShowWithFile(path);
                break;

            case "color":
                Views.ImageColorWindow.ShowWithFile(path);
                break;

            case "ghost":
                // 幽灵文件清理要扫整个盘，不是单个文件 —— 拉出主界面并跳到该页更合适
                MainWindow?.OpenToolSettings(typeof(Pages.GhostFilePage));
                break;

            default:
                Core.AppLog.Warn("shell", "认不出的右键目标类型：" + kind);
                break;
        }
    }

    /// <summary>
    /// 从命令行解析右键菜单目标（<c>--md/--color/--qr/--hash/--ghost</c> + 文件路径），
    /// 自上游 dv1.2.4 的 <c>CaptureShellTarget</c> 移植（B3）。
    ///
    /// <para>
    /// 用于<b>第二实例</b>：应用已经在跑时用户又右键打开了一个文件，
    /// 把解析结果交给 <see cref="Services.ShellTargetQueue"/> 转交，别让参数白丢。
    /// 目标必须是真实存在的文件或目录（幽灵文件清理针对文件夹，其余几项针对文件 —— 两种都要认）。
    /// </para>
    /// </summary>
    private static (string Kind, string Path)? CaptureShellTargetFromCommandLine()
    {
        var argv = Environment.GetCommandLineArgs();

        for (var i = 0; i < argv.Length - 1; i++)
        {
            var kind = argv[i].ToLowerInvariant() switch
            {
                "--md" => "md",
                "--color" => "color",
                "--qr" => "qr",
                "--hash" => "hash",
                "--ghost" => "ghost",
                _ => null,
            };

            if (kind is null) continue;

            var path = (argv[i + 1] ?? "").Trim().Trim('"');

            if (path.Length == 0
                || (!File.Exists(path) && !Directory.Exists(path))) continue;

            Core.AppLog.Info("shell", $"右键菜单打开：{kind} {path}");
            return (kind, path);
        }

        return null;
    }

    /// <summary>
    /// 本次启动要不要走初次配置（OOBE，自上游 dv1.2.0-insider1.8 移植）。
    /// 由 <see cref="OnFrameworkInitializationCompleted"/> 在读出存档后置位，
    /// 之后一直有效到 <see cref="EndOobeAndShowMainWindow"/>。
    /// <para>
    /// ⚠️ 隐藏式启动（<c>--minimized</c> / <c>--palette</c>）不会置位：那两种启动本来就是
    /// "主窗口别露脸"，压一扇欢迎窗上去等于把用户从托盘里拽出来。此时**不动** OobeState，
    /// 还是 Pending，下次正常启动接着问。
    /// </para>
    /// </summary>
    private static bool _oobePending;

    /// <summary>
    /// 主窗口要不要把 Shell 初始化推迟到初次配置结束。
    /// ⚠️ 只有"这次真的会弹向导"才为真 —— 新装带 <c>--minimized</c> / <c>--palette</c> 时
    /// <see cref="_oobePending"/> 仍是 true 但向导不弹，那种情况不能推迟，否则 Shell 永远是空的。
    /// </summary>
    internal static bool ShellDeferredForOobe { get; private set; }

    /// <summary>
    /// 这一趟启动是「下载完成后自动安装」装完由安装包拉回来的（自上游 1.2.4 移植）：
    /// 主窗口只进托盘、不抢前台 —— 用户没点过任何按钮，别把窗口顶到他脸上。
    /// 标记只认一次（启动早期由 <see cref="Services.Updating.UpdateFlow.ConsumeTrayRelaunchFlag"/> 吃掉），
    /// 用户手动再开应用时恢复正常。
    /// </summary>
    internal static bool RelaunchToTray { get; private set; }
}
