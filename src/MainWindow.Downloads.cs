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
/// MainWindow 的**原生下载流程**：下载进度弹窗、下载完成提示、运行时缺失提示。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class MainWindow
{
    // ============================================================
    // 原生下载（不跳浏览器）
    // ============================================================

    /// <summary>
    /// 原生下载一个文件。
    ///
    /// ⚠️ 下载本身跑在 <see cref="DownloadManager"/> 里，**跟这个弹窗解绑**：
    ///   · 点「后台继续」把弹窗收掉，下载在后台接着跑；
    ///   · 想反悔就按「取消下载」，或者去左侧「任务进行」页取消；
    ///   · 下完/失败会弹系统通知，通知点开直接跳到「任务进行」。
    /// 弹窗还开着的时候跑完了，更省事：直接在这儿弹「下载完成」。
    ///
    /// <paramref name="directory"/> 只在「这一次换个地方存」时给（详情页的「下载到其他文件夹…」）；
    /// 不给就按用户设的默认下载文件夹走（见 <see cref="DownloadService.SaveDir"/>）。
    /// </summary>
    public async void DownloadFile(string? url, string? suggestedName = null,
        DownloadRoute route = DownloadRoute.Setting, string? directory = null)
    {
        // ⛔ async void 里逃逸的异常**不会被调用方接住**：Release 下被全局兜底吞掉并把界面
        //    永久卡住（进度卡片停在 100%、按钮禁用、也不弹完成框），DEBUG 下直接带走进程。
        //    下载是这个程序最常用的动作，而它后面 2649 / 2658 / 2676 三个 ShowAsync 全都
        //    没兜 —— 更常见的是主窗口收进托盘时 ContentDialog 找不到宿主直接抛。
        //    所以整段包一层，一次兜到底。
        try
        {
            await DownloadFileCoreAsync(url, suggestedName, route, directory);
        }
        catch (Exception ex)
        {
            AppLog.Exception("download", ex, "下载流程收尾");
        }
    }

    private async Task DownloadFileCoreAsync(string? url, string? suggestedName,
        DownloadRoute route, string? directory)
    {
        if (string.IsNullOrWhiteSpace(url)) return;

        var task = DownloadManager.Current.Start(url, suggestedName, suggestedName, route, directory);
        _dialogDownloadTaskIds[task.Id] = 0;   // 这条由本方法负责收尾，别让系统通知重复报一次

        // 同一时刻只允许一个 ContentDialog：上一条下载的弹窗先收掉（它自己的下载转后台继续）
        if (_downloadDialog is { } previous)
        {
            try { previous.Hide(); } catch (Exception __ex) { AppLog.Catch("app", "MainWindow.Downloads", __ex, LogLevel.Debug); }
            await Task.Yield();
        }

        var bar = new ProgressBar { Minimum = 0, Maximum = 100, IsIndeterminate = true };
        var status = new TextBlock { Text = "正在连接", FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
        var hint = new TextBlock
        {
            Text = $"保存到：{directory ?? DownloadService.SaveDir}\n单击「后台继续」后，下载任务转入后台运行。",
            FontSize = 11.5,
            Opacity = 0.6,
            TextWrapping = TextWrapping.Wrap,
        };
        var panel = new StackPanel { Spacing = 10, MinWidth = 340 };
        panel.Children.Add(bar);
        panel.Children.Add(status);
        panel.Children.Add(hint);

        var dialog = new AvaloniaDialog
        {
            Title = "下载 " + task.Title,
            Content = panel,
            PrimaryButtonText = "后台继续",     // 只是把弹窗收掉，下载继续
            CloseButtonText = "取消下载",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.CloseButtonClick += (_, _) => DownloadManager.Current.Cancel(task.Id);

        void Sync()
        {
            bar.IsIndeterminate = task.BarIndeterminate;
            bar.Value = task.BarValue;
            status.Text = task.StatusText;
        }

        void OnTaskChanged(object? _, PropertyChangedEventArgs __)
        {
            Sync();
            // 跑完了（成功/失败/取消）→ 把进度框收掉，下面接着弹结果
            if (task.IsFinished)
            {
                try { dialog.Hide(); } catch (Exception __ex) { AppLog.Catch("app", "MainWindow.Downloads", __ex, LogLevel.Debug); }
            }
        }

        task.PropertyChanged += OnTaskChanged;
        Sync();

        if (task.IsRunning)
        {
            _downloadDialog = dialog;
            try { await dialog.ShowAsync(this); }
            catch (Exception __ex) { AppLog.Catch("app", "MainWindow.Downloads", __ex, LogLevel.Debug); }
            finally
            {
                task.PropertyChanged -= OnTaskChanged;
                if (ReferenceEquals(_downloadDialog, dialog)) _downloadDialog = null;
            }
        }
        else
        {
            // 极端情况：还没来得及弹就被下完了（只在"上一张弹窗还停着"那种空档里可能发生）
            task.PropertyChanged -= OnTaskChanged;
        }

        // 从这儿往后是**收尾**：完成 / 失败由下面自己弹，不再叠一条系统通知
        _dialogDownloadTaskIds.TryRemove(task.Id, out _);

        // 「后台继续」→ 任务还在跑：放手让它下，收尾交给系统通知
        if (task.IsRunning) return;
        if (task.State == DownloadState.Canceled) return;    // 自己取消的，不用报错

        if (task.State == DownloadState.Failed)
        {
            await new AvaloniaDialog
            {
                Title = "下载失败",
                Content = new TextBlock
                {
                    Text = $"{task.Title}\n\n{task.Error}\n\n可在左侧「任务进行」页单击「重试」。",
                    TextWrapping = TextWrapping.Wrap,
                },
                CloseButtonText = "确定",
            }.ShowAsync(this);
            return;
        }

        var done = new AvaloniaDialog
        {
            Title = "下载完成",
            Content = new TextBlock
            {
                Text = $"{task.FileName}\n{DownloadProgress.Size(task.Bytes)}\n\n{task.Path}",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "立即打开",
            SecondaryButtonText = "打开所在文件夹",
            CloseButtonText = "完成",
            DefaultButton = ContentDialogButton.Primary,
        };

        switch (await done.ShowAsync(this))
        {
            case ContentDialogResult.Primary:
                OpenFile(task.Path);
                break;
            case ContentDialogResult.Secondary:
                RevealFile(task.Path);
                break;
        }
    }

    /// <summary>缺 WebView2 时的统一提示（官网浮层、提交软件都用它）。</summary>
    private async Task ShowRuntimeMissingDialogAsync(string? fallbackUrl = null)
    {
        var target = string.IsNullOrWhiteSpace(fallbackUrl) ? ShellConfig.SiteUrl : fallbackUrl!;

        var dialog = new AvaloniaDialog
        {
            Title = "缺少 WebView2 运行时",
            Content = new TextBlock
            {
                Text = "本页面需要系统安装 WebView2 运行时（Microsoft Edge 内核组件，免费）。\n\n" +
                       "可立即安装，也可使用浏览器打开，内容一致。",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "安装 WebView2",
            SecondaryButtonText = "浏览器打开",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        switch (await dialog.ShowAsync(this))
        {
            case ContentDialogResult.Primary:
                OpenExternal(ShellConfig.WebView2DownloadUrl);
                break;
            case ContentDialogResult.Secondary:
                OpenExternal(target);
                break;
        }
    }
}
