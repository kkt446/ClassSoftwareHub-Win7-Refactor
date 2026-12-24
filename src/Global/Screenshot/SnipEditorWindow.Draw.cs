using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class SnipEditorWindow : Window
{
    // ── 画 ──────────────────────────────────────────────────

    private void Ink_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_drawing || _textPending) return;
        var pt = e.GetPosition(InkLayer);

        if (_tool == Tool.Text)
        {
            _ = PromptTextAsync(pt);
            return;
        }

        // 序号：单击就落一个数字，不进入拖拽（上游 2026-12-06）。触屏点一下也成立。
        if (_tool == Tool.Number)
        {
            AddNumberBadge(pt);
            e.Handled = true;
            return;
        }

        _drawing = true;
        _start = pt;
        try { e.Pointer.Capture(InkLayer); } catch (Exception __ex) { AppLog.Catch("ui", "SnipEditorWindow.Draw", __ex, LogLevel.Debug); }

        var brush = new SolidColorBrush(_color);

        switch (_tool)
        {
            case Tool.Pen:
            case Tool.Marker:
                // ⚠️ WinUI 的 StrokeLineJoin/StrokeStartLineCap/StrokeEndLineCap：Avalonia 的 Shape.Stroke
                //    只接受 IBrush，圆头线帽没有对应属性（Pen 的 cap/join 无法回灌进 Shape 渲染管线）。
                //    降级：仅保留颜色与粗细，笔迹端点为方头（视觉差异极小）。
                _stroke = new Polyline
                {
                    Stroke = brush,
                    StrokeThickness = _tool == Tool.Marker ? _thickness * 3 : _thickness,
                    Opacity = _tool == Tool.Marker ? 0.32 : 1.0,
                };
                _stroke.Points.Add(pt);
                InkLayer.Children.Add(_stroke);
                break;

            case Tool.Arrow:
                //（同上：线帽/连接方式无对应属性，仅保留颜色与粗细）
                _stroke = new Polyline
                {
                    Stroke = brush,
                    StrokeThickness = _thickness,
                };
                _stroke.Points.Add(pt);
                _stroke.Points.Add(pt);
                InkLayer.Children.Add(_stroke);
                break;

            case Tool.Rect:
                _shape = new Rectangle { Stroke = brush, StrokeThickness = _thickness, Fill = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)) };
                InkLayer.Children.Add(_shape);
                break;

            case Tool.Ellipse:
                _shape = new Ellipse { Stroke = brush, StrokeThickness = _thickness, Fill = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)) };
                InkLayer.Children.Add(_shape);
                break;

            case Tool.Mosaic:
                _shape = new Rectangle
                {
                    Stroke = new SolidColorBrush(Color.FromArgb(255, 80, 80, 80)),
                    StrokeThickness = 1,
                    // ⚠️ Avalonia 没有 DoubleCollection，工程统一用 AvaloniaList<double>（见 ImageColorToolPage）
                    StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 4, 3 },
                    Fill = new SolidColorBrush(Color.FromArgb(56, 0, 0, 0)),
                };
                InkLayer.Children.Add(_shape);
                break;
        }

        e.Handled = true;
    }

    private void Ink_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_drawing) return;
        var pt = e.GetPosition(InkLayer);

        if (_stroke is not null)
        {
            if (_tool == Tool.Arrow)
            {
                UpdateArrow(_stroke, _start, pt);
            }
            else
            {
                _stroke.Points.Add(pt);
            }
        }
        else if (_shape is not null)
        {
            PlaceRect(_shape, new Rect(
                Math.Min(_start.X, pt.X), Math.Min(_start.Y, pt.Y),
                Math.Abs(pt.X - _start.X), Math.Abs(pt.Y - _start.Y)));
        }

        e.Handled = true;
    }

    private void Ink_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_drawing) return;
        _drawing = false;
        try { e.Pointer.Capture(null); } catch (Exception __ex) { AppLog.Catch("ui", "SnipEditorWindow.Draw", __ex, LogLevel.Debug); }

        var end = e.GetPosition(InkLayer);
        var moved = Math.Abs(end.X - _start.X) + Math.Abs(end.Y - _start.Y);

        if (_stroke is not null)
        {
            // 点一下没动 → 不要这一笔
            if (moved < 3) InkLayer.Children.Remove(_stroke);
            else Commit(_stroke);
            _stroke = null;
        }
        else if (_shape is not null)
        {
            var rect = new Rect(
                Math.Min(_start.X, end.X), Math.Min(_start.Y, end.Y),
                Math.Abs(end.X - _start.X), Math.Abs(end.Y - _start.Y));

            if (rect.Width < 3 || rect.Height < 3 || moved < 3)
            {
                InkLayer.Children.Remove(_shape);
            }
            else if (_tool == Tool.Mosaic)
            {
                InkLayer.Children.Remove(_shape);        // 换成一格一格的颜色块
                AddMosaic(rect);
            }
            else
            {
                Commit(_shape);
            }

            _shape = null;
        }

        e.Handled = true;
    }

    private void Commit(Control el)
    {
        _items.Add(el);
        _redo.Clear();
    }

    private static void UpdateArrow(Polyline line, Point a, Point b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var len = Math.Sqrt(dx * dx + dy * dy);
        line.Points.Clear();
        if (len < 1)
        {
            line.Points.Add(a);
            line.Points.Add(b);
            return;
        }

        var ux = dx / len;
        var uy = dy / len;
        var head = Math.Clamp(len * 0.22, 9, 26);
        var hx = b.X - ux * head;
        var hy = b.Y - uy * head;
        var px = -uy * head * 0.45;
        var py = ux * head * 0.45;

        line.Points.Add(a);
        line.Points.Add(b);
        line.Points.Add(new Point(hx + px, hy + py));
        line.Points.Add(b);
        line.Points.Add(new Point(hx - px, hy - py));
    }

    private static void PlaceRect(Shape shape, Rect r)
    {
        Canvas.SetLeft(shape, r.X);
        Canvas.SetTop(shape, r.Y);
        shape.Width = Math.Max(0, r.Width);
        shape.Height = Math.Max(0, r.Height);
    }

    /// <summary>马赛克：按"截图原始像素"取色，一格一格铺（格数封顶，别造出几万个元素）。</summary>
    private void AddMosaic(Rect rDip)
    {
        var frame = _frame;
        if (frame is null) return;

        var x0 = Math.Clamp((int)Math.Round(rDip.X * _scale), 0, _pxW);
        var y0 = Math.Clamp((int)Math.Round(rDip.Y * _scale), 0, _pxH);
        var x1 = Math.Clamp((int)Math.Round((rDip.X + rDip.Width) * _scale), 0, _pxW);
        var y1 = Math.Clamp((int)Math.Round((rDip.Y + rDip.Height) * _scale), 0, _pxH);

        var w = x1 - x0;
        var h = y1 - y0;
        if (w < 4 || h < 4) return;

        var block = 10;
        while ((long)(w / block + 1) * (h / block + 1) > 1200 && block < 80) block *= 2;

        var group = new Canvas();
        var stride = frame.Width * 4;

        for (var by = y0; by < y1; by += block)
        {
            for (var bx = x0; bx < x1; bx += block)
            {
                var bw = Math.Min(block, x1 - bx);
                var bh = Math.Min(block, y1 - by);

                long r = 0, g = 0, bl = 0;
                var n = 0;
                for (var y = by; y < by + bh; y++)
                {
                    for (var x = bx; x < bx + bw; x++)
                    {
                        var i = (_cropY + y) * stride + (_cropX + x) * 4;
                        if (i < 0 || i + 2 >= frame.Bgra.Length) continue;
                        bl += frame.Bgra[i];
                        g += frame.Bgra[i + 1];
                        r += frame.Bgra[i + 2];
                        n++;
                    }
                }

                if (n == 0) continue;
                var col = Color.FromArgb(255, (byte)(r / n), (byte)(g / n), (byte)(bl / n));
                var cell = new Rectangle { Width = bw / _scale, Height = bh / _scale, Fill = new SolidColorBrush(col) };
                Canvas.SetLeft(cell, bx / _scale);
                Canvas.SetTop(cell, by / _scale);
                group.Children.Add(cell);
            }
        }

        InkLayer.Children.Add(group);
        Commit(group);
    }

    /// <summary>
    /// 序号工具：落一个带数字的圆点，编号自动递增（上游 2026-12-06）。
    /// 讲题时最常用的就是"第一步圈这里、第二步圈那里"，比自己写 1、2、3 快。
    /// ⚠️ 序号存在元素的 <c>Tag</c> 上，撤销之后要重算下一个号，否则会出现 1、2、4 这种断号。
    /// </summary>
    private void AddNumberBadge(Point at)
    {
        const double diameter = 26;
        var badge = new Border
        {
            Width = diameter,
            Height = diameter,
            CornerRadius = new CornerRadius(diameter / 2),
            Background = new SolidColorBrush(_color),
            BorderThickness = new Thickness(1.5),
            BorderBrush = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)),
            Tag = _numberNext,
            Child = new TextBlock
            {
                Text = _numberNext.ToString(),
                Foreground = new SolidColorBrush(Luminance(_color) > 0.6 ? Colors.Black : Colors.White),
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            },
        };

        Canvas.SetLeft(badge, Math.Clamp(at.X - diameter / 2, 0, Math.Max(0, _dipW - diameter)));
        Canvas.SetTop(badge, Math.Clamp(at.Y - diameter / 2, 0, Math.Max(0, _dipH - diameter)));
        InkLayer.Children.Add(badge);
        Commit(badge);

        _numberNext++;
    }

    /// <summary>选中色的亮度（0–1），决定序号里的数字用黑还是白 —— 黄色底上白字看不清。</summary>
    private static double Luminance(Color c)
        => (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;

    /// <summary>撤销 / 清除之后重算下一个编号，避免 1、2、4 断号（上游 2026-12-06）。</summary>
    private void RecountNumbers()
    {
        var max = 0;
        foreach (var el in _items)
            if (el is Border { Tag: int n }) max = Math.Max(max, n);

        _numberNext = max + 1;
    }

    private async Task PromptTextAsync(Point at)
    {
        _textPending = true;
        try
        {
            var box = new TextBox { Watermark = "输入文字", Width = 260 };
            var dlg = new ContentDialog
            {
                Title = "添加文字",
                Content = box,
                PrimaryButtonText = "添加",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
            };

            var res = await dlg.ShowAsync(this);
            var text = box.Text?.Trim();
            if (res != ContentDialogResult.Primary || string.IsNullOrEmpty(text)) return;

            var tb = new TextBlock
            {
                Text = text,
                Foreground = new SolidColorBrush(_color),
                FontSize = 10 + _thickness * 1.6,
                FontWeight = FontWeight.SemiBold,
            };
            Canvas.SetLeft(tb, at.X);
            Canvas.SetTop(tb, Math.Max(0, at.Y - 12));
            InkLayer.Children.Add(tb);
            Commit(tb);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("snip", "编辑窗文字工具", ex);
        }
        finally
        {
            _textPending = false;
        }
    }
}
