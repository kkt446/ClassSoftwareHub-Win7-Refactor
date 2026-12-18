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
/// SettingsPage 的**关于页快捷入口与安装包开关**：快捷链接与图标、关于页标题、快捷项点击、自动删除/自动打开开关。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class SettingsPage
{
    /// <summary>关于区的一行快捷入口（同首页；2026-10-18 对齐上游 1.2.0：图标改走染色 SVG）。</summary>
    private void BuildQuickLinks()
    {
        var links = Core.QuickLinks.Build(App.Content.Ui);
        SettingsQuickGrid.ItemsSource = links;
        ApplyQuickLinkIcons(links);

        ActualThemeVariantChanged -= SettingsPage_ThemeChanged;
        ActualThemeVariantChanged += SettingsPage_ThemeChanged;
    }

    private void SettingsPage_ThemeChanged(object? sender, EventArgs e)
    {
        if (SettingsQuickGrid.ItemsSource is IEnumerable<Core.QuickLink> links) ApplyQuickLinkIcons(links);
    }

    /// <summary>按"本页所在的树"的主题前景色把 SVG 染色（别从应用级资源取，见首页同名方法）。</summary>
    private void ApplyQuickLinkIcons(IEnumerable<Core.QuickLink> links)
    {
        var color = (Services.ThemeBrush.Get(this, "TextFillColorPrimaryBrush") as Avalonia.Media.ISolidColorBrush)?.Color
                    ?? Avalonia.Media.Colors.Black;
        foreach (var link in links)
        {
            if (string.IsNullOrWhiteSpace(link.IconSvg)) continue;
            try { link.IconSource = Services.QuickLinkIconLoader.GetIcon(link.IconSvg!, color); }
            catch { /* 取不到就退回 FontIcon，不影响点击 */ }
        }
    }

    /// <summary>关于区的软件图标（内嵌资源，单文件发布下也能取到）。</summary>
    private void BuildAboutHeader()
    {
        try
        {
            var path = Services.EmbeddedAssets.ExtractToCache("AppIcon-512.png", "AppIcon-512.png");
            if (!string.IsNullOrEmpty(path) && System.IO.File.Exists(path))
                // ⚠️ WinUI BitmapImage(new Uri(path)) → Avalonia Bitmap(文件名)。
                AboutIcon.Source = new Bitmap(path);
        }
        catch { /* 图标取不到就不显示 */ }
    }

    /// <summary>
    /// 跟首页那一行同一个口径：带 Tag 的走应用内导航（「更新日志」），其余才丢给系统浏览器。
    /// ⚠️ 原版 GridView 的 ItemClick（e.ClickedItem）→ Avalonia 用 Tapped 冒泡 + 从
    ///    DataContext 取 QuickLink（与 WelcomePage.QuickGrid_Tapped 同一套写法）。
    /// </summary>
    private void Quick_ItemClick(object? sender, TappedEventArgs e)
    {
        if ((e.Source as StyledElement)?.DataContext is not Core.QuickLink link) return;

        if (link.Tag.Length > 0)
        {
            App.MainWindow?.Shell.NavigateTo(link.Tag);
            return;
        }

        if (link.Url.Length > 0)
            App.MainWindow?.OpenExternal(link.Url);
    }


    // ── 下载后动作（2026-10-18 自上游 1.2.0 移植） ───────────────────

    /// <summary>「安装或解压完成后自动删除安装包或压缩包」。</summary>
    private void AutoDeletePackage_IsCheckedChanged(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.AutoDeletePackage = AutoDeletePackageSwitch.IsChecked == true;
        App.Settings.Save();
    }

    /// <summary>「解压完成后自动打开所在文件夹」。</summary>
    private void AutoOpenExtractFolder_IsCheckedChanged(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.AutoOpenExtractFolder = AutoOpenExtractFolderSwitch.IsChecked == true;
        App.Settings.Save();
    }
}
