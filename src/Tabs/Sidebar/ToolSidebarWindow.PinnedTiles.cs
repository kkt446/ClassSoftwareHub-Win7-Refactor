using System;
using Avalonia.Controls;
using Avalonia;
using Avalonia.Media;
using Avalonia.Layout;
using FluentAvalonia.UI.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Controls.Primitives;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class ToolSidebarWindow : Window
{
    // ── 快捷应用磁贴（自上游 dv1.2.4-insider1.4 移植）──────────────────────

    /// <summary>
    /// 把应用铺成磁贴，插在工具按钮前面；返回铺下的颗数（给「还没选模块」提示做判断）。
    ///
    /// <para>
    /// 与上游的差别（取舍）：上游把快捷应用拆成独立栏（SoftwarePane，按
    /// <c>SidebarPinnedPosition</c> 摆左列 / 上方 / 横条三段）；本地侧边栏是单列 / 横排的
    /// 自绘按钮流（<c>ToolsScroll &gt; ToolStack</c>），没有那个三栏结构，
    ///    新增该设置还牵扯设置页，超出本次移植范围 —— 故磁贴直接进本地已有的按钮流，
    ///    外观与模块按钮同款（图标 + 短名，尺寸/间距随贴边自动跟，见 ApplyEdgeLayout 对
    ///    <see cref="_toolButtons"/> 的统一处理）。
    /// </para>
    ///
    /// <para>
    /// 图标走 <see cref="AppIconService.Get"/>（shell 取图标，带缓存），⛔ 别用文件缩略图：
    /// 开始菜单的 .lnk 用缩略图接口取不到，只剩通用字形（上游同一条踩坑结论）。
    /// </para>
    /// </summary>
    private int AddPinnedTiles(List<PinnedApp> apps)
    {
        foreach (var app in apps)
        {
            var btn = BuildPinnedTile(app);
            ToolStack.Children.Add(btn);
            _toolButtons.Add(btn);
        }

        return apps.Count;
    }

    /// <summary>一颗应用磁贴：图标（取不到退回 E731 字形）+ 显示名。单击启动，右键「打开 / 移除」。</summary>
    private Button BuildPinnedTile(PinnedApp app)
    {
        // 图标宿主：字形垫底、取到真图标就盖上（与上游 BuildSoftwareTile / AddPinnedButton 同思路）
        var iconHost = new Grid
        {
            Width = CompactBody ? 20 * CompactScale + 4 : 24,
            Height = CompactBody ? 20 * CompactScale + 4 : 24,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
        };
        var glyph = new FontIcon
        {
            Glyph = "\uE731",
            FontSize = CompactBody ? 20 * CompactScale : 20,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        var image = new Image
        {
            Width = CompactBody ? 16 * CompactScale : 16,
            Height = CompactBody ? 16 * CompactScale : 16,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            IsVisible = false,
        };
        iconHost.Children.Add(glyph);
        iconHost.Children.Add(image);
        LoadPinnedIcon(image, glyph, app.Path);

        var content = new StackPanel { Spacing = 3 };
        content.Children.Add(iconHost);
        content.Children.Add(new TextBlock
        {
            Text = PinnedAppLauncher.DisplayName(app),
            FontSize = CompactBody ? 11 * CompactScale : 11,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var btn = new Button
        {
            Tag = $"pinapp:{app.Id}",
            MinWidth = 0,
            MinHeight = 52,
            Padding = new Thickness(0, 8, 0, 8),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Content = content,
        };
        // 与模块按钮同一条结论：不给磁贴挂 ToolTip（Popup 会吃掉点击，见 BuildToolButtons 注释）。

        btn.Click += PinnedApp_Click;

        // 右键菜单：打开 / 移除（菜单项照上游；本仓库 MenuFlyout+MenuItem 的写法见 UninstallPage.ShowAppMenu）
        var openItem = new MenuItem { Header = "打开", Tag = $"pinapp:{app.Id}" };
        openItem.Click += PinnedApp_Click;
        var removeItem = new MenuItem { Header = "移除", Tag = $"pinapp:{app.Id}" };
        removeItem.Click += PinnedApp_Remove_Click;
        var flyout = new MenuFlyout();
        flyout.Items.Add(openItem);
        flyout.Items.Add(removeItem);
        btn.ContextFlyout = flyout;

        return btn;
    }

    /// <summary>
    /// 快捷应用的图标。走 shell 取图标而不是文件缩略图 ——
    /// 开始菜单里的 .lnk 用缩略图接口多半取不到，只剩一个通用字形（上游同款结论）。
    /// </summary>
    private static void LoadPinnedIcon(Image image, FontIcon fallback, string path)
    {
        try
        {
            var source = AppIconService.Get(path);
            if (source is null) return;

            image.Source = source;
            image.IsVisible = true;
            fallback.IsVisible = false;
        }
        catch
        {
            // 取不到就留着字形垫底，不提示
        }
    }

    private void PinnedApp_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control element || element.Tag is not string tag) return;
        if (!tag.StartsWith("pinapp:", StringComparison.Ordinal)) return;

        var app = PinnedAppLauncher.FindById(tag["pinapp:".Length..]);
        if (app is null) return;

        if (PinnedAppLauncher.Launch(app) is { } error)
        {
            // 启动失败：本地没有上游的 ShowPinnedError 弹层分支，借用「要先问一句」那套
            // 原生 Flyout 当提示通道（不弹确认、只给「知道了」）。
            ShowPinnedError(element as Button, error);
            return;
        }

        Collapse();                                        // 成功启动才收起边条，别挡住刚开的程序
    }

    private void PinnedApp_Remove_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control element || element.Tag is not string tag) return;
        if (!tag.StartsWith("pinapp:", StringComparison.Ordinal)) return;
        if (!PinnedAppLauncher.RemoveById(tag["pinapp:".Length..])) return;

        // 清单变了：重建磁贴 + 重新量尺寸（与模块清单变更同一条路）
        RebuildModules();
    }

    /// <summary>磁贴启动失败的提示：借确认 Flyout 的皮，只给「知道了」，不摆红键。</summary>
    private void ShowPinnedError(Button? anchor, string message)
    {
        SuppressAutoCollapse = true;
        ShowConfirmFlyout(anchor, "快捷应用", message, "知道了", () => { },
            onClosed: () => { SuppressAutoCollapse = false; }, dangerStyle: false);
    }
}
