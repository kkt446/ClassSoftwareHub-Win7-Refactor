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
/// SettingsPage 的**自定义背景图设置**：图片选择/清除、模糊与压暗滑条、拉伸方式与浮动开关。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class SettingsPage
{
    // ── 自定义背景图（Backdrop = image）────────────────────────────────

    /// <summary>把设置刷进"自定义图片"那一组控件；顺带按当前模式显隐整组。</summary>
    private void SyncBackdropImagePanel(ClassSoftwareHub.Desktop.Services.AppSettings s)
    {
        if (BackdropImagePanel is null) return;

        var imageMode = string.Equals(s.Backdrop, "image", StringComparison.OrdinalIgnoreCase);
        BackdropImagePanel.IsVisible = imageMode;
        if (!imageMode) return;

        _loading = true;
        try
        {
            BackdropBlurSlider.Value = Math.Clamp(s.BackdropImageBlur, BackdropBlurSlider.Minimum, BackdropBlurSlider.Maximum);
            BackdropDimSlider.Value = Math.Clamp(s.BackdropImageDim, BackdropDimSlider.Minimum, BackdropDimSlider.Maximum);
            BackdropImagePairSwitch.IsChecked = s.BackdropImageThemePair;
            BackdropImageFloatingSwitch.IsChecked = s.BackdropImageOnFloating;
            PickBackdropImageDarkButton.IsEnabled = s.BackdropImageThemePair;

            BackdropStretchCombo.SelectedIndex = (s.BackdropImageStretch ?? "cover").ToLowerInvariant() switch
            {
                "contain" => 1,
                "fill" => 2,
                "tile" => 3,
                _ => 0,
            };

            BackdropImagePathText.Text = string.IsNullOrWhiteSpace(s.BackdropImage)
                ? "还没有选图片"
                : s.BackdropImage + (File.Exists(s.BackdropImage) ? "" : "（文件不存在）");
            BackdropImageDarkText.Text = string.IsNullOrWhiteSpace(s.BackdropImageDark)
                ? "深色图片未选"
                : s.BackdropImageDark + (File.Exists(s.BackdropImageDark) ? "" : "（文件不存在）");
        }
        finally { _loading = false; }

        // 推荐值直接标在按钮上：点一下回到推荐值（用户要的"推荐值留个标记"）
        BackdropBlurRecommend.Content = $"推荐 {Platform.BackdropImage.RecommendedBlur:0}";
        BackdropDimRecommend.Content = $"推荐 {Math.Round(Platform.BackdropImage.RecommendedDim * 100)}%";
        RefreshBackdropImageLabels();
    }

    private void RefreshBackdropImageLabels()
    {
        BackdropBlurText.Text = $"{BackdropBlurSlider.Value:0}";
        BackdropDimText.Text = $"{Math.Round(BackdropDimSlider.Value * 100)}%";
    }

    /// <summary>改完图/参数：清缓存 + 让主界面重画一次。</summary>
    private void ReapplyBackdropImage()
    {
        Platform.BackdropImage.Invalidate();
        if (string.Equals(App.Settings.Current.Backdrop, "image", StringComparison.OrdinalIgnoreCase))
            App.MainWindow?.SetBackdrop("image");
    }

    private async void PickBackdropImage_Click(object? sender, RoutedEventArgs e) => await PickBackdropImageAsync(dark: false);
    private async void PickBackdropImageDark_Click(object? sender, RoutedEventArgs e) => await PickBackdropImageAsync(dark: true);

    private async Task PickBackdropImageAsync(bool dark)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            var filters = new List<FilePickerFileType>
            {
                new("图片") { Patterns = new[] { "*.jpg", "*.jpeg", "*.png", "*.webp", "*.bmp" } },
                new("所有文件") { Patterns = new[] { "*" } },
            };

            var result = await Platform.FilePickerCompat.PickFilesAsync(top, dark ? "选择深色主题背景图" : "选择背景图", false, filters);
            if (result.Files.Count == 0)
            {
                if (!string.IsNullOrEmpty(result.Error)) Core.AppLog.Warn("appearance", "选背景图失败：" + result.Error);
                return;
            }

            if (dark) App.Settings.Current.BackdropImageDark = result.Files[0];
            else App.Settings.Current.BackdropImage = result.Files[0];

            App.Settings.Save();
            SyncBackdropImagePanel(App.Settings.Current);
            ReapplyBackdropImage();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("appearance", "选择背景图", ex);
        }
    }

    private void ClearBackdropImage_Click(object? sender, RoutedEventArgs e)
    {
        App.Settings.Current.BackdropImage = "";
        App.Settings.Current.BackdropImageDark = "";
        App.Settings.Save();
        SyncBackdropImagePanel(App.Settings.Current);
        ReapplyBackdropImage();
    }

    private void BackdropBlur_Changed(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.BackdropImageBlur = Math.Clamp(e.NewValue, 0, Platform.BackdropImage.MaxBlur);
        RefreshBackdropImageLabels();
        ScheduleBackdropReapply();
    }

    private void BackdropDim_Changed(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.BackdropImageDim = Math.Clamp(e.NewValue, 0, Platform.BackdropImage.MaxDim);
        RefreshBackdropImageLabels();
        ScheduleBackdropReapply();
    }

    /// <summary>
    /// 背景图模糊 / 暗化的落盘 + 重绘防抖。
    ///
    /// <para>
    /// ⛔ 2026-12-09（性能）：原来这两个滑杆的 <c>ValueChanged</c> 里直接调
    /// <c>App.Settings.Save()</c> + <c>ReapplyBackdropImage()</c>。拖动一次会发 50~100 个事件，
    /// 每一个都是：
    ///   ① 整份 AppSettings 序列化成 JSON → 写临时文件 → <c>File.Replace</c>（机械盘 + 杀软下每次几十毫秒，**同步**在 UI 线程）；
    ///   ② <c>BackdropImage.Invalidate()</c> 清空缓存 → <c>SetBackdrop("image")</c> → **重新解码一张 4K JPEG** 并重建
    ///      <c>RenderTargetBitmap</c>。
    /// 合计是"拖一下滑杆，UI 卡好几百毫秒"。而这期间中间值**没有任何人需要**——
    /// 老师要的只是松手之后的那个值。
    /// </para>
    /// <para>
    /// 所以改成：标签文字照旧即时刷新（拖的时候能看到数字在动），落盘和重绘等停手 350ms 再做一次。
    /// 用的是本页已有的 <see cref="_settleTimer"/> 模式，不额外引依赖。
    /// </para>
    /// </summary>
    private void ScheduleBackdropReapply()
    {
        _backdropApplyTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _backdropApplyTimer.Stop();
        _backdropApplyTimer.Tick -= BackdropApplyTimer_Tick;
        _backdropApplyTimer.Tick += BackdropApplyTimer_Tick;
        _backdropApplyTimer.Start();
    }

    private void BackdropApplyTimer_Tick(object? sender, EventArgs e)
    {
        _backdropApplyTimer?.Stop();
        try
        {
            App.Settings.Save();
            ReapplyBackdropImage();
        }
        catch (Exception ex)
        {
            AppLog.Catch("ui", "应用背景图参数", ex, LogLevel.Debug);
        }
    }

    private DispatcherTimer? _backdropApplyTimer;

    private void BackdropBlurRecommend_Click(object? sender, RoutedEventArgs e)
        => BackdropBlurSlider.Value = Platform.BackdropImage.RecommendedBlur;

    private void BackdropDimRecommend_Click(object? sender, RoutedEventArgs e)
        => BackdropDimSlider.Value = Platform.BackdropImage.RecommendedDim;

    private void BackdropStretch_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (BackdropStretchCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string mode) return;
        App.Settings.Current.BackdropImageStretch = mode;
        App.Settings.Save();
        ReapplyBackdropImage();
    }

    private void BackdropImagePair_Toggled(object? sender, RoutedEventArgs e)
    {
        var on = BackdropImagePairSwitch.IsChecked == true;
        PickBackdropImageDarkButton.IsEnabled = on;
        if (_loading) return;
        App.Settings.Current.BackdropImageThemePair = on;
        App.Settings.Save();
        ReapplyBackdropImage();
    }

    private void BackdropImageFloating_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.BackdropImageOnFloating = BackdropImageSwitchValue();
        App.Settings.Save();
    }

    private bool BackdropImageSwitchValue() => BackdropImageFloatingSwitch.IsChecked == true;

    private void RememberSwitch_Toggled(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        App.Settings.Current.RememberWindowBounds = RememberSwitch.IsChecked == true;
        App.Settings.Save();
    }
}
