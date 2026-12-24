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
/// SettingsPage 的**外观与功能开关**：词典源、AI 模板、主题/扩展主题、背景、课件续页与 ClassIsland 联动方式。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class SettingsPage
{
    // ── 查阅单词（2026-11-01 自上游 dv1.2.0-insider1.8 移植）──────

    /// <summary>词典源优先级。页面只存值；真正按它调度的是 <c>DictionaryService</c>。</summary>
    private void DictSource_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (DictSourceCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;

        App.Settings.Current.DictionarySource = Core.Dictionary.DictSourceModes.Normalize(tag);
        App.Settings.Save();
    }

    // ── 助手模板（自上游 dv1.2.4 移植）──────

    /// <summary>助手模板。页面只存值；真正按它重建 system 提示的是 <c>HubAi.AiChatService.EnsureSystemPrompt</c>。</summary>
    private void AiTemplate_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (AiTemplateCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string template) return;
        App.Settings.Current.HubAiTemplate = template;
        App.Settings.Save();
    }

    private void ThemeChoice_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (ThemeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string theme) return;
        App.MainWindow?.SetTheme(theme);       // 里面会 Save + 重算背景 + 通知外部组件
        App.MainWindow?.Shell.UpdateThemeButton();
    }

    // ── 外部组件（分体）外观 ─────────────────────────────────

    private void SplitTheme_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.SplitTheme = SplitThemeSwitch.IsChecked == true;
        App.Settings.Save();
        UpdateExtThemeAvailability();
        ThemeCompat.Notify();                  // 外部组件（侧边栏/浮窗/截图窗）立刻换过来
    }

    private void ExtTheme_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (ExtThemeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string theme) return;
        App.Settings.Current.ExternalTheme = theme;
        App.Settings.Save();
        ThemeCompat.Notify();
    }

    private void UpdateExtThemeAvailability()
    {
        ExtThemeCombo.IsEnabled = SplitThemeSwitch.IsChecked == true;
        // ⚠️ 文案要与 ThemeCompat 里的分类一致（2026-10-29，上游 1.8）：只有侧边栏与
        //    「常用工具」浮窗吃这一套，文档窗口等其余窗口永远跟应用主题。
        ExtThemeHint.Text = SplitThemeSwitch.IsChecked == true
            ? "只有侧边栏与「常用工具」浮窗跟着这个走；主界面与其它窗口仍跟「颜色模式」"
            : "现在是关的：常用工具浮窗跟主界面的颜色模式保持一致";
    }

    private void BackdropChoice_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (BackdropCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string kind) return;
        App.Settings.Current.Backdrop = kind;
        App.Settings.Save();
        SyncBackdropImagePanel(App.Settings.Current);

        // 离开图片模式时清掉位图缓存（图可能已被用户替换）
        if (!string.Equals(kind, "image", StringComparison.OrdinalIgnoreCase))
            Platform.BackdropImage.Invalidate();

        App.MainWindow?.SetBackdrop(kind);
    }

    /// <summary>
    /// 课件续页总开关（2026-12-08）。老师报「课件续页插件无法关闭」——
    /// 以前 App 启动时无条件拉起整个服务，用户没有任何开关。
    ///
    /// <para>
    /// 打开 → 立即 EnsureStarted（不必重启）；关闭 → 立即 Shutdown，
    /// 停掉 worker / 钩子 / 希沃轮询 / 本机 API 并释放卡片与面板。
    /// </para>
    /// </summary>
    private void PptResume_Changed(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool on = PptResumeSwitch.IsChecked == true;
        App.Settings.Current.PptResumeEnabled = on;
        App.Settings.Save();

        try
        {
            if (on) PptResumeService.Current.EnsureStarted();
            else PptResumeService.Current.Shutdown();
            Core.AppLog.Info("ppt-resume", "总开关｜启用=" + on);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("ppt-resume", "切换课件续页开关", ex);
        }
    }

    /// <summary>
    /// ClassIsland 联动方式（2026-12-14 起为唯一入口）。
    ///
    /// <para>
    /// auto = 启动时发现 ClassIsland 就自动装精简版挂件，并自动共用课件记录；
    /// off = 完全不碰 ClassIsland 的文件。
    /// 旧配置里的 manual 视同 off（手动操作页已删除）。
    /// </para>
    /// <para>改完不需要重启：联动方式和共用记录都在下次启动课件续页时生效。</para>
    /// </summary>
    private void CiLinkMode_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (CiLinkModeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string mode) return;
        App.Settings.Current.ClassIslandLinkMode = mode;
        App.Settings.Save();
        Core.AppLog.Info("classisland", "联动方式已改｜方式=" + mode);
    }

    private void SidebarPinnedPosition_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (SidebarPinnedPositionCombo.SelectedItem is not ComboBoxItem item
            || item.Tag is not string value) return;
        if (value is not ("left" or "top")) value = "left";

        var s = App.Settings.Current;
        if (string.Equals(s.SidebarPinnedPosition, value, StringComparison.Ordinal)) return;

        s.SidebarPinnedPosition = value;
        App.Settings.Save();
        // 与 SidebarLookPage 同口径：立刻让侧边栏重建，不等重开。
        try { ToolSidebarWindow.ApplyModules(); }
        catch (Exception ex) { Core.AppLog.Catch("sidebar", "按快捷应用位置重建侧边栏", ex, Core.LogLevel.Debug); }
    }
}
