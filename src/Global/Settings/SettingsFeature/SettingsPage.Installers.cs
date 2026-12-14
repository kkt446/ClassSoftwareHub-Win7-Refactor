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
/// SettingsPage 的**本地安装包管理**：扫描安装包目录、分页列表、本地安装与删除、通用分页渲染。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class SettingsPage
{
    /// <summary>「本地安装包」展开时现读目录（平时折叠，不占加载时间）。</summary>
    private void RefreshInstallerList()
    {
        InstallerDirText.Text = $"存放位置：{InstallerCleanup.InstallerDirectory}";

        var files = InstallerCleanup.Scan();
        if (files.Count == 0)
        {
            InstallerList.Children.Clear();
            InstallerPager.IsVisible = false;
            InstallerList.Children.Add(new TextBlock
            {
                Text = "本地暂无安装包。更新完成后会自动存放于此。",
                FontSize = 12,
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        _installerPage = RenderPagedList(InstallerList, files, _installerPage, BuildInstallerRow,
                                         InstallerPager, InstallerPageText,
                                         InstallerPrevButton, InstallerNextButton);
    }

    private void InstallerPrev_Click(object? sender, RoutedEventArgs e)
    {
        _installerPage--;
        RefreshInstallerList();
    }

    private void InstallerNext_Click(object? sender, RoutedEventArgs e)
    {
        _installerPage++;
        RefreshInstallerList();
    }

    /// <summary>单行：左边名称 + 大小/时间，右边「覆盖安装」「删除」。</summary>
    private StackPanel BuildInstallerRow(InstallerFileInfo f)
    {
        var meta = $"{FormatSize(f.Length)}　·　{f.ModifiedUtc.LocalDateTime:yyyy-MM-dd HH:mm}"
                   + (f.HasMd5File ? "　·　含校验文件" : "");

        var name = new TextBlock
        {
            Text = f.Name,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        var sub = new TextBlock
        {
            Text = meta,
            FontSize = 12,
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap,
        };

        // 「覆盖安装」：留着这个包的直接用途 —— 原地覆盖装一遍当前（或更旧）版本，不用重新下载。
        // ⚠️ 对象初始化器里 VerticalAlignment 会被解析成控件自身属性（CS0176），写全限定名（同 HistoryRow）。
        var install = new Button { Content = "覆盖安装", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        ToolTip.SetTip(install, "用这个安装包原地覆盖安装，安装目录与各项设置保持不变。");
        install.Click += async (_, _) => await InstallFromLocalAsync(f);

        var del = new Button { Content = "删除", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        del.Click += async (_, _) => await DeleteInstallerAsync(f);

        var actions = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        actions.Children.Add(install);
        actions.Children.Add(del);

        var left = new StackPanel { Spacing = 2 };
        left.Children.Add(name);
        left.Children.Add(sub);

        // ⚠️ 原版 Grid ColumnSpacing=12；本仓库不用 Grid 的 ColumnSpacing，右列靠按钮自身左边距让位。
        install.Margin = new Thickness(12, 0, 0, 0);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        left.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
        Grid.SetColumn(left, 0);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(left);
        grid.Children.Add(actions);

        var wrap = new StackPanel { Spacing = 0 };
        wrap.Children.Add(grid);
        return wrap;
    }

    /// <summary>
    /// 用本地已有的安装包覆盖安装（不必重新下载）。
    /// ⚠️ 真正的"先退应用、安装程序后起"由 UpdateFlow.InstallLocalAsync 保证 ——
    ///    顺序反了安装会被 Inno 静默取消（见 UpdateService.RunInstaller 的注释）。
    /// </summary>
    private async Task InstallFromLocalAsync(InstallerFileInfo f)
    {
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock
        {
            Text = f.Name,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(new TextBlock
        {
            Text = "安装程序会按同一个应用标识原地覆盖安装，安装目录与各项设置都保持不变，无需重新下载。"
                 + "安装过程中应用会自动关闭，装好后自动重新打开（约十几秒），此过程并非程序异常。",
            FontSize = 12,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
        });

        // ⚠️ 原版 ContentDialog.XamlRoot → FA 的 ShowAsync(TopLevel)（同 RollbackAsync 的写法）。
        var confirm = new ContentDialog
        {
            Title = "用这个安装包覆盖安装",
            Content = body,
            PrimaryButtonText = "覆盖安装",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        var top = TopLevel.GetTopLevel(this);
        var result = top is null ? await confirm.ShowAsync() : await confirm.ShowAsync(top);
        if (result != ContentDialogResult.Primary) return;

        await UpdateFlow.InstallLocalAsync(f.FullPath);
    }

    private async Task DeleteInstallerAsync(InstallerFileInfo f)
    {
        var confirm = new ContentDialog
        {
            Title = "删除安装包",
            Content = $"删除 {f.Name}？删除后装回该版本需重新下载。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        var top = TopLevel.GetTopLevel(this);
        var result = top is null ? await confirm.ShowAsync() : await confirm.ShowAsync(top);
        if (result != ContentDialogResult.Primary) return;

        InstallerCleanup.TryDeleteWithMd5(f.FullPath);
        RefreshInstallerList();
    }

    private static string FormatSize(long bytes)
    {
        // ⚠️ 常量必须带 L：`1024 * 1024 * 1024` 三个操作数都是 int，整个乘积按 int 求值。
        //    1 GiB 刚好没溢出，但改成 2048 就变成负数，所有体积都会退化成 "B"。
        //    仓库里 AppLog.Size / UpdateModels 用的都是 1024L 写法，这里对齐。
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024 / 1024:0.0#} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / 1024.0 / 1024:0.0#} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:0} KB";
        return $"{bytes} B";
    }

    /// <summary>
    /// 把 <paramref name="items"/> 的第 <paramref name="page"/> 页填进 <paramref name="host"/>，并同步分页栏。
    /// 「本地缓存」「本地日志」「本地安装包」「本机版本记录」「从仓库装回旧版本」结构一模一样，
    /// 就这一份逻辑共用。
    ///
    /// ⚠️ 返回值是**夹紧后**的页码，调用方必须写回自己的字段：删掉最后一页最后一条时页码会超界，
    ///    不写回的话下一轮刷新会从空页算起。
    /// ⚠️ 条数不超一页时整条分页栏收起 —— 只有两三条也顶一排翻页按钮太闹。
    /// </summary>
    private static int RenderPagedList<T>(
        StackPanel host,
        IReadOnlyList<T> items,
        int page,
        Func<T, Control> buildRow,
        StackPanel pager,
        TextBlock pageText,
        Button prev,
        Button next)
    {
        var pageCount = Math.Max(1, (items.Count + ListPageSize - 1) / ListPageSize);
        page = Math.Clamp(page, 1, pageCount);

        host.Children.Clear();
        var from = (page - 1) * ListPageSize;
        var to = Math.Min(items.Count, from + ListPageSize);
        for (var i = from; i < to; i++) host.Children.Add(buildRow(items[i]));

        pager.IsVisible = items.Count > ListPageSize;
        pageText.Text = $"第 {page} / {pageCount} 页　·　共 {items.Count} 条";
        prev.IsEnabled = page > 1;
        next.IsEnabled = page < pageCount;
        return page;
    }
}
