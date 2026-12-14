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
/// MainWindow 的**外链与协议处理**：外部链接白名单、商店/文件/资源管理器打开、重启、csh 协议与系统设置 Uri 处理。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>
    /// 把链接交给系统浏览器处理（只有「必须用外部程序」的场景才该走这里）。
    ///
    /// ⚠️ 必须限协议。这里最终是 `Process.Start(UseShellExecute = true)`，等于把 URL 直接交给
    /// shell 解析 —— 放行任意协议的话，一个 `file:///C:/Windows/...` 或者攻击者自定义注册的协议
    /// 就能拉起本机程序。而 URL 的来源（软件条目的 website、网页浮层里的链接）并不都是我们自己写的，
    /// 所以这里只留真正需要的三个，其余一律拒绝并记日志。
    /// </summary>
    public void OpenExternal(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;

        if (!AllowedExternalSchemes.Contains(uri.Scheme))
        {
            Core.AppLog.Warn("links", $"打开外部链接｜结果=拒绝｜原因=协议不在白名单｜协议={uri.Scheme}");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("links", "打开外部链接", ex);
        }
    }

    /// <summary>允许交给系统的协议：网页、微软商店。其余（file / 自定义协议等）不放行。</summary>
    private static readonly HashSet<string> AllowedExternalSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "http",
        "https",
        "ms-windows-store",
    };

    /// <summary>
    /// 打开 Microsoft Store 链接：先转成商店协议拉起身上的「微软商店」应用；
    /// 转不出来（不是商店链接）就当普通网页开在浮层里；商店应用不在再退回浏览器。
    /// </summary>
    public void OpenStore(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            OpenExternal(url);
            return;
        }

        var storeUri = Core.StoreLink.ToStoreUri(url);
        if (storeUri is null)
        {
            ShowWebSheet(url);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(storeUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("links", "打开商店应用（已改用网页）", ex);
            OpenExternal(url);
        }
    }

    /// <summary>
    /// 用系统的默认关联打开一个本地文件（刚下载完的安装包之类）。
    /// ⚠️ 故意不加 shell 参数：安装包会按自己的清单弹 UAC，我们不该替它提权。
    /// </summary>
    public void OpenFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("links", "打开文件", ex);
        }
    }

    /// <summary>在资源管理器里定位到某个文件。</summary>
    public void RevealFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("links", "在资源管理器中定位文件", ex);
        }
    }

    // ============================================================


    /// <summary>
    /// 重启应用（自上游 1.8 移植）：安排一个延迟启动的新实例，再走正常退出流程。
    /// <para>
    /// ⚠️ **不能**先 <c>Process.Start</c> 再退出：本进程持有单实例互斥体，新进程一起来就发现
    /// 「已经有一个实例在跑」，按 <c>App</c> 的启动逻辑去"敲门"叫醒旧实例、然后自己 <c>Exit(0)</c> ——
    /// 结果就是旧的一退、新的也没了，用户看到的是"点了重启软件直接消失"。
    /// 所以先安排一个**延迟 2 秒**的启动命令，让旧进程有时间退干净、把互斥体放开，再走正常退出流程。
    /// </para>
    /// <para>
    /// 用 <c>ping -n</c> 而不是 <c>timeout</c> 做延时：timeout.exe 在没有交互式控制台时会直接报错
    /// 「输入重定向不支持」，等于没延时。
    /// </para>
    /// </summary>
    public void RestartApp()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            Core.AppLog.Warn("exit", "重启应用失败｜原因=无法获取自身可执行文件路径");
            return;
        }

        try
        {
            // -n 4 = 约 3 秒。给足时间：ExitApp 里有 1.5 秒硬退兜底，余下 1.5 秒留给互斥体释放。
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c ping 127.0.0.1 -n 4 >nul & start \"\" \"{exe}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            };

            System.Diagnostics.Process.Start(psi);
            Core.AppLog.Info("exit", "安排重启｜延时=约 2 秒｜可执行文件=" + exe);
        }
        catch (Exception ex)
        {
            // 安排不成就别退出 —— 否则用户既没重启成，手上的窗口也没了
            Core.AppLog.Fail("exit", ex, "安排重启｜处置=放弃退出并保留当前进程");
            return;
        }

        ExitApp();
    }

    /// <summary>
    /// 处理一条应用链接（<c>csh://…</c> 或 <c>ms-settings:…</c>），需求 1:18。
    ///
    /// <para>
    /// 来源有三处：① 命令行（Windows 唤起协议时把链接当参数传进来）；② 第二个实例通过
    /// <c>AppLinks</c> 的信箱递过来再敲叫醒事件；③ 将来文档库文章里的超链接。
    /// 三处都汇到这里，避免"点文章里的链接"和"点浏览器里的链接"走两套逻辑。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 先 <see cref="ShowFromTray"/>：链接要跳到某个页面，窗口隐在托盘里就等于"点了没反应"。
    /// </para>
    /// </summary>
    public System.Threading.Tasks.Task HandleAppUriAsync(string uri)
    {
        try
        {
            var target = Core.AppUri.Parse(uri);
            if (target is null)
            {
                // 本应用不认识的链接：交给系统（ms-settings: 这类），其余只留痕不弹窗 ——
                // 一条坏链接不该打断用户手上的事。
                if (uri.StartsWith(Core.AppUri.SystemSchemePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    OpenSystemUri(uri);
                }
                else
                {
                    Core.AppLog.Warn("links", "链接被忽略｜原因=既非本应用 scheme 也非 ms-settings｜链接=" + uri);
                }
                return System.Threading.Tasks.Task.CompletedTask;
            }

            ShowFromTray();
            Core.AppLog.Step("links", $"处理链接｜类型={target.Kind}｜目标={target.Target}");

            switch (target.Kind)
            {
                case Core.AppUriKind.Settings:
                    Shell?.NavigateToSettings(target.Target);
                    break;

                case Core.AppUriKind.Page:
                case Core.AppUriKind.Tool:
                    // 两者走同一条路：工具子项的 tag 就是 ToolCatalog 的 Id，NavigateTagCore
                    // 会先按 Id 反查工具表（连带载体选择），认不出才当普通页面 tag 处理。
                    Shell?.NavigateTo(target.Target);
                    break;

                case Core.AppUriKind.Article:
                    // 文档库正文页（需求 1:15，2026-11-05 自上游 1.10 移植）。
                    // 找不到这篇文章时由页面自己给出人话提示。
                    Shell?.NavigateToDocArticle(target.Target);
                    break;

                case Core.AppUriKind.System:
                    OpenSystemUri(target.Raw);
                    break;
            }

            return System.Threading.Tasks.Task.CompletedTask;
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("links", ex, "处理应用链接");
            return System.Threading.Tasks.Task.CompletedTask;
        }
    }

    /// <summary>
    /// 把 <c>ms-settings:</c> 交给系统。
    /// <para>
    /// ⚠️ 不走 <see cref="OpenExternal"/>：那条路的协议白名单刻意只放行网页与商店；
    ///    这里的前缀在上游已经校验过，只可能是 <c>ms-settings:</c>。
    /// </para>
    /// </summary>
    private void OpenSystemUri(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            // Win7 没有 ms-settings: 处理器 —— 打不开就只留痕，不打扰用户
            Core.AppLog.Catch("links", "交由系统处理 ms-settings 链接", ex);
        }
    }
}
