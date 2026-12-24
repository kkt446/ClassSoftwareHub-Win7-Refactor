using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class SnipEditorWindow : Window
{
    // ── 三个动作 ─────────────────────────────────────────────

    private async void Copy_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var png = await ComposeAsync();
            if (png is null) { Status("合成失败"); return; }

            // ⚠️ 原版剪贴板吃 PNG（WinUI DataPackage）；本移植版的 CopyToClipboardAsync 写
            //    Win32 CF_DIB，要 BMP 字节 —— 这里用 GDI+ 把 PNG 解码重编成 BMP（含文件头，
            //    服务端自己剥掉 14 字节文件头换 DIB）。
            using var pngStream = new MemoryStream(png);
            using var img = System.Drawing.Image.FromStream(pngStream);
            using var gdiBmp = new System.Drawing.Bitmap(img);
            using var bmpStream = new MemoryStream();
            gdiBmp.Save(bmpStream, System.Drawing.Imaging.ImageFormat.Bmp);
            await ScreenCapture.CopyToClipboardAsync(bmpStream.ToArray());

            Status("已复制到剪贴板");
            ScreenCapture.Log($"剪贴板写入｜来源=编辑窗｜尺寸={_pxW}x{_pxH}｜结果=成功");
        }
        catch (Exception ex)
        {
            Status("复制失败");
            Core.AppLog.Catch("snip", "写入剪贴板", ex);
        }
    }

    private async void Save_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var png = await ComposeAsync();
            if (png is null) { Status("合成失败"); return; }

            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            // 原版 FileSavePicker（PicturesLibrary + .png 过滤）的等价物
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                SuggestedFileName = $"截图_{DateTime.Now:yyyyMMdd_HHmmss}",
                DefaultExtension = "png",
                FileTypeChoices = new List<FilePickerFileType>
                {
                    new("PNG 图片") { Patterns = new[] { "*.png" } },
                },
            });
            if (file is null) return;

            await using (var s = await file.OpenWriteAsync())
            {
                await s.WriteAsync(png, 0, png.Length);
            }
            Status("已保存：" + file.Name);
            ScreenCapture.Log($"保存截图｜路径={file.Path}｜尺寸={_pxW}x{_pxH}｜结果=成功");
        }
        catch (Exception ex)
        {
            Status("保存失败");
            Core.AppLog.Catch("snip", "保存截图", ex);
        }
    }

    private async void Pin_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var png = await ComposeAsync();
            if (png is null) { Status("合成失败"); return; }
            StickerWindow.Pin(png, _shotX, _shotY, _pxW, _pxH);
            ScreenCapture.Log($"钉图窗口创建｜尺寸={_pxW}x{_pxH}｜结果=成功");
            Close();
        }
        catch (Exception ex)
        {
            Status("钉图失败");
            Core.AppLog.Catch("snip", "创建钉图窗口", ex);
        }
    }

    /// <summary>把「底图 + 标注」合成成 PNG（按物理像素输出）。
    /// ⚠️ 原版 RenderAsync 是异步的；Avalonia 的 Render 同步，语义一致（当帧渲染）。</summary>
    private Task<byte[]?> ComposeAsync()
    {
        try
        {
            var status = StatusText.Text;
            StatusText.Text = "";                        // 别把状态字也照进去

            var w = Math.Max(1, (int)Math.Ceiling(_dipW * _scale));
            var h = Math.Max(1, (int)Math.Ceiling(_dipH * _scale));

            // ⚠️ 必须 using：RenderTargetBitmap 背后是一整张 GPU/CPU 位图，
            //    每次截图/剪贴板都 new 一个而不 Dispose，连着截十几次就是几百 MB。
            using var rtb = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96 * _scale, 96 * _scale));
            rtb.Render(CanvasHost);

            StatusText.Text = status;

            using var ms = new MemoryStream();
            rtb.Save(ms);                                // Avalonia 的 Save 默认就编 PNG
            return Task.FromResult<byte[]?>(ms.ToArray());
        }
        catch (Exception ex)
        {
            Core.AppLog.Exception("snip", ex, $"合成输出图｜尺寸={_pxW}x{_pxH}");
            return Task.FromResult<byte[]?>(null);
        }
    }

    private void Status(string text)
    {
        try
        {
            StatusText.Text = text;
            _statusTimer?.Stop();
            _statusTimer?.Start();
        }
        catch (Exception __ex) { AppLog.Catch("ui", "SnipEditorWindow.Actions", __ex, LogLevel.Debug); }
    }
}
