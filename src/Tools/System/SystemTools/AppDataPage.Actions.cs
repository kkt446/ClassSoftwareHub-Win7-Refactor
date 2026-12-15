using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Pages;

public sealed partial class AppDataPage
{
    // ── 打开所在目录 / 复制路径 / 搜索（三个只读动作） ──────────────────

    private async Task OpenFolderAsync(AppDataRow row)
    {
        if (AppDataScan.OpenInExplorer(row.MeasuredPath)) return;

        await InfoAsync("没能打开", $"「{row.Name}」这个目录可能已经不在了，点「重新扫描」刷新一下。");
    }

    private async Task CopyPathAsync(AppDataRow row)
    {
        if (CopyText(row.MeasuredPath)) return;

        await InfoAsync("没能复制", "写入剪贴板失败，详情见日志。");
    }

    private async Task SearchAsync(AppDataRow row)
    {
        if (SearchOnline(row.MeasuredPath)) return;

        await InfoAsync("没能打开浏览器",
            "本机可能没有可用的默认浏览器。可以手动复制路径后在搜索框里查：" + row.MeasuredPath);
    }

    /// <summary>复制到剪贴板。</summary>
    private bool CopyText(string text)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null) return false;
            _ = clipboard.SetTextAsync(text);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Exception("appdata", ex, $"复制路径到剪贴板｜路径={text}");
            return false;
        }
    }

    /// <summary>
    /// 用**系统默认浏览器**去 Bing 搜这个目录。
    /// 查询词必须是完整路径本身，不做任何加工。
    /// </summary>
    private static bool SearchOnline(string fullPath)
    {
        var url = "https://www.bing.com/search?q=" + Uri.EscapeDataString(fullPath);

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Exception("appdata", ex, $"用浏览器搜索｜关键词={fullPath}");
            return false;
        }
    }
}
