using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

public sealed partial class DetailPage : PageBase
{
    // ═══════════════════════════════════════════════════════════════════════
    //  屏幕截图预览 / 灯箱（2026-12-19 自上游 dv1.2.5-insider1.1 T32 移植）
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>已解码的预览图（按 URL 缓存，最多 5 张；离开页面时随实例一起丢掉）。</summary>
    private readonly Dictionary<string, Bitmap> _previewBitmaps = new();

    /// <summary>截图条里每个缩略图的放大角标（进到图片条才显形，离开就收起，照上游）。</summary>
    private void SetPreviewZoomBadges(bool visible)
    {
        foreach (var badge in _previewZoomBadges) badge.IsVisible = visible;
    }

    /// <summary>左右翻页按钮的显隐与可用性：只有多张才显形；到头/到尾分别禁用（照上游 UpdatePreviewArrows）。</summary>
    private void UpdatePreviewArrows()
    {
        var multiple = PreviewStrip.Children.Count > 1;
        PreviewPrevButton.IsVisible = multiple;
        PreviewNextButton.IsVisible = multiple;
        // ⚠️ WinUI HorizontalOffset / ScrollableWidth → Avalonia Offset.X / ScrollBarMaximum.X
        //    （Avalonia 的 ScrollBarMaximum 是「可滚动的最大偏移」，不是滑块的视觉宽度）。
        PreviewPrevButton.IsEnabled = multiple && PreviewScroller.Offset.X > 0.5;
        PreviewNextButton.IsEnabled = multiple && PreviewScroller.Offset.X < PreviewScroller.ScrollBarMaximum.X - 0.5;
    }

    private void PreviewPrev_Click(object? sender, RoutedEventArgs e)
    {
        PreviewScroller.Offset = new Vector(
            Math.Max(0, PreviewScroller.Offset.X - PreviewStep), PreviewScroller.Offset.Y);
    }

    private void PreviewNext_Click(object? sender, RoutedEventArgs e)
    {
        PreviewScroller.Offset = new Vector(
            Math.Min(PreviewScroller.ScrollBarMaximum.X, PreviewScroller.Offset.X + PreviewStep), PreviewScroller.Offset.Y);
    }

    /// <summary>
    /// 建截图条。没有预览图 / 全是非法地址 ⇒ <c>PreviewSection</c> 整块隐藏（不留空标题）。
    /// ⚠️ 原版 <c>PreviewStrip</c> 直接给 <c>BitmapImage(uri)</c> 会自动异步加载；
    ///    Avalonia 的 <see cref="Bitmap"/> 得自己下载并解码，所以这里是「先放图的位置，
    ///    后台下载解码完再回 UI 线程赋值」，并且用 <see cref="_previewEpoch"/> 丢掉过期的结果。
    /// </summary>
    private void BuildPreviewStrip(SoftwareApp app, UiText ui)
    {
        PreviewTitle.Text = ui.T("detail.previews", "屏幕截图");

        _previewEpoch++;
        var epoch = _previewEpoch;

        PreviewStrip.Children.Clear();
        _previewUrls.Clear();
        _previewZoomBadges.Clear();
        ClosePreviewLightbox();
        // ⚠️ 离开/换软件时把上一轮解出来的图释放掉（教学机内存小）；先 ClosePreviewLightbox 断开引用再 Dispose。
        foreach (var old in _previewBitmaps.Values)
        {
            try { old.Dispose(); } catch (Exception __ex) { AppLog.Catch("ui", "DetailPage.Preview", __ex, LogLevel.Debug); }
        }
        _previewBitmaps.Clear();

        // 最多 5 张；只收绝对 http(s) 地址（服务端 /api/preview 给的是带 token 的本站地址）。
        foreach (var raw in app.Previews)
        {
            if (_previewUrls.Count >= 5) break;
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) continue;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) continue;
            var url = raw.Trim();
            if (url.Length == 0 || _previewUrls.Contains(url)) continue;

            var index = _previewUrls.Count;
            var image = new Image
            {
                Width = 380,
                Height = 214,
                Stretch = Stretch.UniformToFill,
            };

            var zoomBadge = new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(17),
                Background = new SolidColorBrush(Color.FromArgb(0xCC, 0, 0, 0)),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
                Margin = new Thickness(8),
                IsVisible = false,
                IsHitTestVisible = false,
                Child = new FluentAvalonia.UI.Controls.FontIcon
                {
                    Glyph = "\uE8A3",
                    FontSize = 14,
                    Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)),
                },
            };

            // 命中层：几乎全透明的底，用 PointerEntered/Exited 管角标、Tapped 打开灯箱。
            var hit = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)),
                Child = zoomBadge,
            };
            var capturedBadge = zoomBadge;
            hit.PointerEntered += (_, _) => capturedBadge.IsVisible = true;
            hit.PointerExited += (_, _) => capturedBadge.IsVisible = false;
            hit.Tapped += (_, _) => ShowPreviewLightbox(index);

            var card = new Grid { Width = 380, Height = 214 };
            card.Children.Add(image);
            card.Children.Add(hit);

            PreviewStrip.Children.Add(new Border
            {
                Width = 380,
                Height = 214,
                CornerRadius = new CornerRadius(8),
                ClipToBounds = true,
                Child = card,
            });

            _previewUrls.Add(url);
            _previewZoomBadges.Add(zoomBadge);
            _ = LoadPreviewAsync(url, image, epoch);
        }

        var count = PreviewStrip.Children.Count;
        PreviewSection.IsVisible = count > 0;
        PreviewCount.Text = count > 0 ? $"共 {count} 张" : "";
        UpdatePreviewArrows();
    }

    /// <summary>
    /// 后台把一张预览图落到本地缓存再解码，成功后回 UI 线程赋给 <paramref name="image"/>。
    /// ⚠️ 复用 <see cref="Services.AppIconCache.EnsureCachedFileAsync"/> 下载并落盘（同一 URL 只下一次、
    ///    8 秒超时、失败不抛），解码用 <see cref="Bitmap.DecodeToWidth"/> 限宽 900（灯箱大图也用同一张）。
    ///    过期（换了软件 / 离开页面）的结果直接丢弃。
    /// </summary>
    private async Task LoadPreviewAsync(string url, Image image, int epoch)
    {
        try
        {
            Bitmap? bitmap = null;
            var file = await Task.Run(async () =>
            {
                var path = await Services.AppIconCache.EnsureCachedFileAsync(url).ConfigureAwait(false);
                if (string.IsNullOrEmpty(path)) return null;

                try
                {
                    using var fs = File.OpenRead(path);
                    bitmap = Bitmap.DecodeToWidth(fs, 900);   // 后台线程解码；Bitmap 是纯数据对象，可跨线程交给 UI
                }
                catch
                {
                    bitmap = null;
                }
                return path;
            }).ConfigureAwait(false);

            if (file is null || bitmap is null) return;

            var bmp = bitmap!;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (epoch != _previewEpoch) { bmp.Dispose(); return; }   // 已经换了软件 / 离开页面
                _previewBitmaps[url] = bmp;
                image.Source = bmp;
                // 灯箱正停在这一张（用户点得快、图还没解码完）：解码一到位就补上大图
                if (_previewIndex >= 0 && _previewIndex < _previewUrls.Count
                    && string.Equals(_previewUrls[_previewIndex], url, StringComparison.Ordinal))
                    PreviewLightboxImage.Source = bmp;
            });
        }
        catch (Exception ex)
        {
            // 取不到就留空白卡位；不打断页面其他部分，也 ⛔ 不因此把整块截图条隐藏。
            AppLog.Catch("detail", "加载预览图", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>打开灯箱：显示第 index 张，并在还没解码完时先拉一次（照上游 ShowPreviewLightbox）。</summary>
    private void ShowPreviewLightbox(int index)
    {
        if (index < 0 || index >= _previewUrls.Count) return;

        _previewIndex = index;
        PreviewLightboxCount.Text = $"{index + 1} / {_previewUrls.Count}";
        PreviewLightboxPrev.IsEnabled = index > 0;
        PreviewLightboxNext.IsEnabled = index < _previewUrls.Count - 1;
        PreviewLightboxImage.Source = _previewBitmaps.TryGetValue(_previewUrls[index], out var bmp) ? bmp : null;
        PreviewLightbox.IsVisible = true;
    }

    private void ClosePreviewLightbox()
    {
        _previewIndex = -1;
        PreviewLightbox.IsVisible = false;
        PreviewLightboxImage.Source = null;
    }

    private void PreviewLightboxClose_Click(object? sender, RoutedEventArgs e) => ClosePreviewLightbox();

    private void PreviewLightboxPrev_Click(object? sender, RoutedEventArgs e) => ShowPreviewLightbox(_previewIndex - 1);

    private void PreviewLightboxNext_Click(object? sender, RoutedEventArgs e) => ShowPreviewLightbox(_previewIndex + 1);

}
