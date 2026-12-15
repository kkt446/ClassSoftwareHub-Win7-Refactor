using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

public sealed partial class DetailPage : PageBase
{
    private async void Store_Click(object? sender, RoutedEventArgs e)
    {
        // async void 中逃逸的异常会直接终止进程，统一在入口处兜住。
        try { await Store_ClickAsync(); }
        catch (Exception ex) { Core.AppLog.Catch("ui", "打开微软商店", ex); }
    }

    private async Task Store_ClickAsync()
    {
        if (_storeUrl.Length == 0) return;

        // 微软商店本体 → 特例（能顺带把商店装回来）
        if (Services.StoreRepair.IsStoreItself(_app?.Id, _storeUrl))
        {
            await ShowStoreSelfDialogAsync();
            return;
        }

        // 其余软件：转成商店协议 → 直接拉起「微软商店」应用（别再开浏览器了）
        App.MainWindow?.OpenStore(_storeUrl);
    }

    private void Download_Click(object? sender, RoutedEventArgs e)
    {
        // 「下载」= 原样直连 GitHub 官方，不做任何加速改写（与网页端两个按钮的分工一致）。
        // 想加速就点旁边那条「加速下载」—— 它才走自建节点 / 公益镜像。
        if (sender is Button b && b.Tag is string url && url.Length > 0)
            OpenDownload(url, b, Services.DownloadRoute.Official);
    }

    /// <summary>
    /// 拆分按钮的**主键**（左半边「下载」）。
    /// ⚠️ Avalonia 11.2.8 的 SplitButton.Click 是普通 RoutedEventArgs（WinUI 那边是 SplitButtonClickEventArgs）。
    /// </summary>
    private void DownloadSplit_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is SplitButton b && b.Tag is string url && url.Length > 0)
            OpenDownload(url, b, Services.DownloadRoute.Official);
    }

    /// <summary>「下载到其他文件夹…」：这一次换地方存，不改默认位置。</summary>
    private async void DownloadTo_Click(object? sender, RoutedEventArgs e)
    {
        try { await DownloadTo_ClickAsync(sender, e); }
        catch (Exception ex) { AppLog.Catch("download", "下载到其他文件夹", ex); }
    }

    private async Task DownloadTo_ClickAsync(object? sender, RoutedEventArgs e)
    {
        var url = (sender as Control)?.Tag as string ?? "";
        if (url.Length == 0) return;

        var folder = await PickFolderAsync();
        if (string.IsNullOrEmpty(folder)) return;

        var item = _app?.Downloads.FirstOrDefault(d => string.Equals(d.Url, url, StringComparison.OrdinalIgnoreCase));
        App.MainWindow?.DownloadFile(url, DownloadNameFor(item), Services.DownloadRoute.Official, folder);
    }

    private void OpenDownloadFolder_Click(object? sender, RoutedEventArgs e)
        => Services.DownloadService.OpenDownloadsFolder();

    /// <summary>选一个文件夹；用户点取消或对话框打不开都返回 null（打不开只记日志，不打扰用户）。</summary>
    private async Task<string?> PickFolderAsync()
    {
        try
        {
            // ⚠️ Win7 走 FilePickerCompat 兜底（Avalonia 选择器在「库」里选位置会静默失败）。
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return null;

            var r = await FilePickerCompat.PickFolderAsync(top, "选择下载文件夹");
            if (r.Error is not null)
            {
                AppLog.Warn("download", "选择下载目录｜结果=被拒绝｜原因=" + r.Error);
                return null;
            }
            return r.Files.Count > 0 ? r.Files[0] : null;
        }
        catch (Exception ex)
        {
            AppLog.Catch("download", "选择下载目录", ex);
            return null;
        }
    }

    /// <summary>
    /// 下载按钮分流（判据统一到 <see cref="DownloadKind"/> 四分类，
    /// 不保留「只看后缀」的第二套实现）：
    ///   · 微软商店本体 → 特例（商店没装的话商店链接是死的，得能把商店装回来）
    ///   · 商店页 → 拉起「微软商店」应用
    ///   · 文件直链 → 原生下载
    ///   · 网盘 / 官网页面 → 开在浮层里，让人自己点
    /// </summary>
    private async void OpenDownload(string url, Control? source = null,
        Services.DownloadRoute route = Services.DownloadRoute.Setting)
    {
        try
        {
        if (Services.StoreRepair.IsStoreItself(_app?.Id, url))
        {
            await ShowStoreSelfDialogAsync();
            return;
        }

        var item = _app?.Downloads.FirstOrDefault(d => string.Equals(d.Url, url, StringComparison.OrdinalIgnoreCase));
        var kind = item?.Kind ?? DownloadLinkKind.Of(url);

        switch (kind)
        {
            case DownloadKind.Store:
                App.MainWindow?.OpenStore(url);
                return;

            case DownloadKind.File:
                App.MainWindow?.DownloadFile(url, DownloadNameFor(item), route);
                return;

            case DownloadKind.Netdisk:
                App.MainWindow?.ShowWebSheet(url, "网盘下载");
                return;
        }

        // Page：链接是官网下载页 —— 交给网页浮层，让人自己在页面上点
        App.MainWindow?.ShowWebSheet(url, "官网下载");
        }
        catch (Exception ex)
        {
            AppLog.Fail("ui", ex, "打开下载链接");
        }
    }

    /// <summary>
    /// 微软商店本体专用：一是打开商店；二是「没装 / 被精简掉了」时用 wsreset -i 装回来。
    /// ⚠️ 原版对话框带 XamlRoot；FluentAvalonia 的 ContentDialog 没有 XamlRoot，直接 ShowAsync() 即可。
    /// </summary>
    private async Task ShowStoreSelfDialogAsync()
    {
        var dialog = new ContentDialog
        {
            Title = "Microsoft Store（微软商店）",
            Content = new TextBlock
            {
                Text = "若本机未安装 Microsoft Store，商店链接将无法打开：安装过程依赖商店自身。\n\n" +
                       "· 打开微软商店：跳转到「Microsoft Store」应用\n" +
                       "· 未安装或已损坏：调用系统自带方式重新安装（约 1 至 2 分钟，期间可能出现命令行窗口，请勿关闭）",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "打开微软商店",
            SecondaryButtonText = "一键恢复商店",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        switch (await dialog.ShowAsync())
        {
            case ContentDialogResult.Primary:
                App.MainWindow?.OpenStore(_storeUrl);
                break;

            case ContentDialogResult.Secondary:
                if (Services.StoreRepair.Reinstall())
                {
                    await new ContentDialog
                    {
                        Title = "已开始安装微软商店",
                        Content = new TextBlock
                        {
                            Text = "如出现命令行窗口，请等待其自动关闭（约 1 至 2 分钟）。\n" +
                                   "安装完成后，Microsoft Store 会出现在开始菜单中，返回此处再次单击「打开微软商店」即可。",
                            TextWrapping = TextWrapping.Wrap,
                        },
                        CloseButtonText = "确定",
                    }.ShowAsync();
                }
                else
                {
                    await new ContentDialog
                    {
                        Title = "无法启动安装",
                        Content = new TextBlock
                        {
                            Text = "可在开始菜单中搜索 Microsoft Store，或用浏览器访问 " +
                                   "https://apps.microsoft.com/detail/9wzdncrfjbmp 手动安装。",
                            TextWrapping = TextWrapping.Wrap,
                        },
                        CloseButtonText = "确定",
                    }.ShowAsync();
                }
                break;
        }
    }

    /// <summary>下载文件名：优先「软件名 + 版本」，实在没有就让 DownloadService 从 URL 猜。</summary>
    private string? DownloadNameFor(DownloadItem? item)
    {
        if (_app is null) return null;

        var platform = item?.Platform ?? "";

        // 用软件名当文件名，扩展名从 URL 里取 —— 这样下载下来是「微信 4.0.exe」而不是一串 hash
        var name = _app.Name;
        if (!string.IsNullOrWhiteSpace(platform)) name += " " + platform;
        if (!string.IsNullOrWhiteSpace(_app.Version)) name += " " + _app.Version;
        return name.Trim();
    }
}
