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
    //  分享（2026-12-19 自上游 dv1.2.5-insider1.1 T33 移植）
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>分享链接固定指向主域网页，镜像域名不参与分享。</summary>
    private static string ShareLinkFor(string id)
        => "https://classsoftwarehub.cn/#/download/" + Uri.EscapeDataString(id);

    private async void Share_Click(object? sender, RoutedEventArgs e)
    {
        if (_app is null || _shareLink.Length == 0) return;

        try
        {
            var qr = Services.QrCodeImage.Render(_shareLink);

            // 二维码必须白底才扫得出，不跟主题走。
            var paper = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                Child = new Image
                {
                    Source = qr.Bitmap,
                    Width = 232,
                    Height = 232,
                    Stretch = Stretch.Uniform,
                },
            };

            var body = new StackPanel { Spacing = 12, Width = 300 };
            body.Children.Add(paper);
            body.Children.Add(new TextBlock
            {
                Text = _shareLink,
                FontSize = 12,
                Opacity = 0.65,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
            });
            body.Children.Add(new TextBlock
            {
                Text = "用手机扫码打开这个页面",
                FontSize = 12,
                Opacity = 0.55,
                TextAlignment = TextAlignment.Center,
            });

            var dialog = new ContentDialog
            {
                Title = _app.Name,
                Content = body,
                PrimaryButtonText = "复制链接",
                SecondaryButtonText = "保存二维码",
                CloseButtonText = "关闭",
                DefaultButton = ContentDialogButton.Primary,
            };

            // 复制后留在弹窗里，方便接着保存；按钮文字临时反馈一下。
            // ⚠️ WinUI ContentDialog 的 PrimaryButtonClick → FluentAvalonia 同名事件；
            //    args.Cancel = true 让弹窗保持打开（与上游一致）。
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                args.Cancel = true;
                if (await CopyShareLinkAsync()) dialog.PrimaryButtonText = "已复制";
            };
            dialog.SecondaryButtonClick += async (_, args) =>
            {
                args.Cancel = true;
                await SaveQrAsync(qr);
            };

            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            AppLog.Catch("detail", "打开分享弹窗", ex);
        }
    }

    private async Task<bool> CopyShareLinkAsync()
    {
        try
        {
            // ⚠️ WinRT 的 Clipboard.SetContent(DataPackage) → Avalonia 的 TopLevel.Clipboard.SetTextAsync。
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null) return false;
            await clipboard.SetTextAsync(_shareLink);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("detail", "复制分享链接失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>保存分享二维码 PNG（2026-12-19 自上游 T33：WinRT FileSavePicker → Avalonia StorageProvider）。</summary>
    private async Task SaveQrAsync(Services.QrRenderResult qr)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存二维码",
                SuggestedFileName = "csh-" + (_app?.Id ?? "software"),
                DefaultExtension = "png",
                FileTypeChoices = new List<FilePickerFileType>
                {
                    new("PNG 图片") { Patterns = new[] { "*.png" } },
                },
            });
            if (file is null) return;

            var png = await Services.QrCodeImage.EncodePngAsync(qr.Bitmap);
            await using var stream = await file.OpenWriteAsync();
            await stream.WriteAsync(png, 0, png.Length);
        }
        catch (Exception ex)
        {
            AppLog.Warn("detail", "保存分享二维码失败：" + ex.Message);
        }
    }
}
