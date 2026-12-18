using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Services.Updating;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// WelcomePage 的**快捷入口与系统信息**：快捷链接、图标、点击处理、信息行构建与图标映射。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class WelcomePage
{
    /// <summary>一行快捷入口：项目仓库 / 作者主页 / 赞助作者 / 加入Q群 / 更新日志。</summary>
    private void BuildQuickLinks()
    {
        var links = QuickLinks.Build(App.Content.Ui);
        QuickGrid.ItemsSource = links;
        ApplyQuickLinkIcons(links);

        // 主题切换后按新主题色重新染 SVG；
        // ⚠️ 只在页面活着的时候听，别让已离开的页面被事件勾住。
        ActualThemeVariantChanged -= WelcomePage_ThemeChanged;
        ActualThemeVariantChanged += WelcomePage_ThemeChanged;

        // 面板是随 ItemsSource 才生成的 ⇒ 等一帧再按实际宽度收格宽（SizeChanged 也会兜一次）
        Dispatcher.UIThread.Post(() => FitQuickRow(QuickGrid.Bounds.Width), DispatcherPriority.Loaded);
        QuickGrid.SizeChanged -= QuickGrid_SizeChanged;
        QuickGrid.SizeChanged += QuickGrid_SizeChanged;
    }

    private void QuickGrid_SizeChanged(object? sender, SizeChangedEventArgs e) => FitQuickRow(e.NewSize.Width);

    /// <summary>
    /// 快捷入口必须排在一行。
    /// 做法是按可用宽度重算 <see cref="WrapPanel.ItemWidth"/>：宽屏维持 192 不动，
    /// 窄了就把五颗平分一行；只有窄到 104×5 以下才允许折行（那时确实放不下了）。
    /// </summary>
    private void FitQuickRow(double width)
    {
        if (QuickGrid.ItemsPanelRoot is not WrapPanel panel) return;

        var count = QuickGrid.ItemCount;
        if (count == 0 || width <= 0) return;

        // 不能正好用 width / count：浮点/取整误差会让最后一颗被挤到下一行，留 1px 余量。
        var itemWidth = Math.Clamp(Math.Floor(width / count) - 1d, 104d, 192d);
        if (Math.Abs(panel.ItemWidth - itemWidth) > 0.5) panel.ItemWidth = itemWidth;
    }

    private void WelcomePage_ThemeChanged(object? sender, EventArgs e)
    {
        if (QuickGrid.ItemsSource is IEnumerable<QuickLink> links) ApplyQuickLinkIcons(links);
    }

    /// <summary>
    /// 把每颗入口的 SVG 染成当前主题的前景色调。
    /// 颜色必须从本页所在的树里取（`ThemeBrush.Get(this, …)`）：从应用级资源取会在
    /// "浅色界面 + 深色系统"时染成不可见的字色。
    /// </summary>
    private void ApplyQuickLinkIcons(IEnumerable<QuickLink> links)
    {
        var color = (Services.ThemeBrush.Get(this, "TextFillColorPrimaryBrush") as ISolidColorBrush)?.Color
                    ?? Colors.Black;
        foreach (var link in links)
        {
            if (string.IsNullOrWhiteSpace(link.IconSvg)) continue;
            try { link.IconSource = Services.QuickLinkIconLoader.GetIcon(link.IconSvg!, color); }
            catch { /* 取不到就退回 FontIcon，不影响点击 */ }
        }
    }

    /// <summary>
    /// 点的路线跟原版 <c>Quick_ItemClick</c> 一致：
    /// 带 Tag 的是**应用内页面**（目前只有「更新日志」）：走导航栏那套，左侧高亮也会跟过去。
    /// </summary>
    private void QuickGrid_Tapped(object? sender, TappedEventArgs e)
    {
        // ItemsControl 冒泡上来的 Tapped：从命中的控件往上找它的数据上下文
        if ((e.Source as StyledElement)?.DataContext is not QuickLink link) return;

        if (link.Tag.Length > 0)
        {
            App.MainWindow?.Shell.NavigateTo(link.Tag);
            return;
        }

        if (link.Url.Length > 0)
            App.MainWindow?.OpenExternal(link.Url);
    }

    /// <summary>「硬件信息 / 系统信息」：一行一项的列表（图标 + 标签 + 值），不用卡片。</summary>
    ///
    /// <para>
    /// ⛔⛔ 2026-12-09（启动性能）：<c>SystemInfo.Gather()</c> **不能在 UI 线程上同步跑**，
    /// 而它原来就挂在这里 —— 这个页面是启动时的首页，于是整段采集全都落在
    /// 「主窗口构造函数 → 首帧」这条关键路径上。那里面包含：
    /// <list type="bullet">
    ///   <item><c>DriveInfo.TotalSize</c> —— 机械盘上会**唤醒盘片**，100~800ms；</item>
    ///   <item>枚举 <c>HKLM\SYSTEM\CurrentControlSet\Enum\DISPLAY</c> 读 EDID；</item>
    ///   <item><c>GetSystemFirmwareTable</c> 拷 SMBIOS（最大 8MB）；</item>
    ///   <item>DirectX 组件的若干次 System32 文件探测。</item>
    /// </list>
    /// 在教室机（机械盘 + 实时杀软）上实测合计 0.3~1.5 秒，**全是在用户看到窗口之前**。
    /// </para>
    /// <para>
    /// 现在改成：先把两栏留空，采集丢到线程池，采完回 UI 线程填。
    /// 页面本来就在首帧之后才被看到，用户感知到的只是"这两栏晚一点点出现"，
    /// 而窗口本身提前了将近一秒。
    /// </para>
    private void BuildQuickInfo()
    {
        try
        {
            HardwareList.Children.Clear();
            SystemList.Children.Clear();
        }
        catch { /* 清空失败不影响后面填充 */ }

        System.Threading.Tasks.Task.Run(() =>
        {
            SystemInfo.QuickInfo? q = null;
            try { q = SystemInfo.Gather(); }
            catch (Exception ex) { AppLog.Catch("ui", "采集系统信息", ex, LogLevel.Debug); }
            if (q is null) return;

            // 回到 UI 线程再动控件。用 Post 而不是 await：这个方法是同步签名，
            // 而且页面可能已经离开可视树 —— 填充时再判一次句柄有效性。
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    if (!IsLoaded) return;
                    FillRows(HardwareList, q.Hardware);
                    FillRows(SystemList, q.System);
                }
                catch (Exception ex) { AppLog.Catch("ui", "填充系统信息", ex, LogLevel.Debug); }
            });
        });
    }

    private void FillRows(StackPanel panel, IReadOnlyList<SystemInfo.InfoLine> lines)
    {
        panel.Children.Clear();
        for (var i = 0; i < lines.Count; i++)
        {
            // ⚠️ 原版用 Page.Resources 里一个命名的 Border Style（InfoRowDivider）；
            //    Avalonia 的 Style 不能像 WinUI 那样直接赋给 Controls.Style 属性，
            //    这里按同样的外观（高 1px + 分隔线颜色）直接构造 Border。
            if (i > 0)
                panel.Children.Add(new Border
                {
                    Height = 1,
                    Background = ThemeBrush.Get(this, "DividerStrokeColorDefaultBrush"),
                });
            panel.Children.Add(BuildRow(lines[i]));
        }
    }

    private static Grid BuildRow(SystemInfo.InfoLine line)
    {
        // ⚠️ Avalonia 的 Grid 没有 Padding / ColumnSpacing：
        //    原版 Padding="0,9,0,9" → 整行 Margin；原版 ColumnSpacing="12" → 第 1、2 列各加 12 的左 Margin。
        var row = new Grid { Margin = new Thickness(0, 9, 0, 9) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(148) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = new FontIcon
        {
            Glyph = RowGlyphs.TryGetValue(line.Label, out var glyph) ? glyph : "\uE946",
            FontSize = 14,
            Opacity = 0.75,
            Width = 20,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var label = new TextBlock
        {
            Text = line.Label,
            FontSize = 13,
            Opacity = 0.65,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        // ⚠️ 原版 TextBlock.IsTextSelectionEnabled（WinUI 才有的属性）→ Avalonia 里能选中复制的文本控件是
        //    SelectableTextBlock，用它保留"值可选中复制"的语义。
        var value = new SelectableTextBlock
        {
            Text = line.Value,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(value, line.Value);

        Grid.SetColumn(icon, 0);
        Grid.SetColumn(label, 1);
        Grid.SetColumn(value, 2);
        row.Children.Add(icon);
        row.Children.Add(label);
        row.Children.Add(value);
        return row;
    }

    /// <summary>每行的图标（码位取自 Segoe Fluent Icons 官方名字表）。</summary>
    private static readonly Dictionary<string, string> RowGlyphs = new()
    {
        ["处理器"] = "\uEEA1",   // CPU
        ["内存"] = "\uEEA0",     // RAM
        ["硬盘"] = "\uEDA2",     // HardDrive
        ["触摸"] = "\uEDA4",     // Touchscreen
        ["显卡"] = "\uE7F4",     // TVMonitor
        ["显存"] = "\uE714",     // Video
        ["显示器"] = "\uE7F3",   // SettingsDisplaySound
        ["操作系统"] = "\uE770",  // System
        ["系统版本"] = "\uE946",  // Info
        ["安装日期"] = "\uE787",  // Calendar
        ["虚拟内存"] = "\uEDA2",  // HardDrive
        ["虚拟化"] = "\uEEA3",   // VirtualMachineGroup
        ["DirectX"] = "\uE7FC",  // Game
    };
}
