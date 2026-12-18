using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;
using XamlPath = Avalonia.Controls.Shapes.Path;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// FunctionPlotPage 的**绘图与交互**：坐标框测量、重绘、绘制坐标轴/曲线/标签、鼠标滚轮与拖拽缩放、重置和按钮缩放。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public partial class FunctionPlotPage
{
    private PlotFrame MeasureFrame()
    {
        var w = PlotArea.Bounds.Width;
        var h = PlotArea.Bounds.Height;
        return new PlotFrame(
            PadLeft, PadTop,
            Math.Max(1, w - PadLeft - PadRight),
            Math.Max(1, h - PadTop - PadBottom));
    }

    private void Redraw()
    {
        if (!_ready) return;

        if (PlotArea.Bounds.Width <= 1 || PlotArea.Bounds.Height <= 1) return;

        var frame = MeasureFrame();

        DrawChrome(frame);
        DrawCurves(frame);
    }

    private void DrawChrome(PlotFrame f)
    {
        ChromeLayer.Children.Clear();

        // ⚠️ 只用 ThemeBrush 表里**真实存在**的 key（表外的会静默退到应用级查找）。
        var gridBrush = ThemeBrush.Get(this, "ControlStrokeColorDefaultBrush");
        var axisBrush = ThemeBrush.Get(this, "TextFillColorTertiaryBrush");
        var labelBrush = ThemeBrush.Get(this, "TextFillColorSecondaryBrush");

        // 目标密度：横向约每 88px 一个刻度，纵向约每 62px 一个
        var xStep = FunctionPlot.NiceStep(_vp.XSpan, Math.Max(2, (int)(f.Width / 88)));
        var ySpan = _vp.YSpan(f);
        var yStep = FunctionPlot.NiceStep(ySpan, Math.Max(2, (int)(f.Height / 62)));

        var xTicks = FunctionPlot.Ticks(_vp.XMin, _vp.XMax, xStep);
        var yMin = _vp.YMin(f);
        var yMax = _vp.YMax(f);
        var yTicks = FunctionPlot.Ticks(yMin, yMax, yStep);

        // ── 网格：所有线并进一条几何，省掉几十个可视元素 ──
        var grid = new PathGeometry();
        foreach (var x in xTicks)
        {
            var px = f.Left + (x - _vp.XMin) / _vp.XSpan * f.Width;
            grid.Figures!.Add(Segment(new Point(px, f.Top), new Point(px, f.Top + f.Height)));
        }
        foreach (var y in yTicks)
        {
            var py = f.Top + (yMax - y) / (yMax - yMin) * f.Height;
            grid.Figures!.Add(Segment(new Point(f.Left, py), new Point(f.Left + f.Width, py)));
        }
        ChromeLayer.Children.Add(new XamlPath { Data = grid, Stroke = gridBrush, StrokeThickness = 1 });

        // ── 坐标轴（只在落进视口时画）──
        var onScreenAxis = yMin <= 0 && yMax >= 0;
        var axes = new PathGeometry();
        if (_vp.XMin <= 0 && _vp.XMax >= 0)
        {
            var px = f.Left + (0 - _vp.XMin) / _vp.XSpan * f.Width;
            axes.Figures!.Add(Segment(new Point(px, f.Top), new Point(px, f.Top + f.Height)));
        }
        if (onScreenAxis)
        {
            var py = f.Top + yMax / (yMax - yMin) * f.Height;
            axes.Figures!.Add(Segment(new Point(f.Left, py), new Point(f.Left + f.Width, py)));
        }
        ChromeLayer.Children.Add(new XamlPath
        {
            Data = axes,
            Stroke = axisBrush,
            StrokeThickness = 1.4,
            Opacity = 0.85,
        });

        // ── x 轴刻度：贴着 x 轴；轴不在视口里就贴底边 ──
        var xLabelY = onScreenAxis
            ? Math.Clamp(f.Top + yMax / (yMax - yMin) * f.Height + 5, f.Top, f.Top + f.Height - 18)
            : f.Top + f.Height + 5;

        foreach (var x in xTicks)
        {
            // 原点的「0」让 y 轴那一列去显示，两处都写会重字
            if (Math.Abs(x) < xStep * 1e-6) continue;

            var px = f.Left + (x - _vp.XMin) / _vp.XSpan * f.Width;
            PlaceXLabel(FunctionPlot.FormatTick(x, xStep), f, px, xLabelY, labelBrush);
        }

        // ── y 轴刻度：一律贴着左边留白，右对齐 ──
        foreach (var y in yTicks)
        {
            var py = f.Top + (yMax - y) / (yMax - yMin) * f.Height;
            PlaceYLabel(FunctionPlot.FormatTick(y, yStep), f.Left - 8, py, labelBrush);
        }
    }

    private static PathFigure Segment(Point a, Point b) => new()
    {
        StartPoint = a,
        IsClosed = false,
        IsFilled = false,
        Segments = new PathSegments { new LineSegment { Point = b } },
    };

    /// <summary>x 轴刻度：水平居中于 <paramref name="px"/>，贴住 <paramref name="py"/>。位置夹在绘图区内，别把字切掉。</summary>
    private void PlaceXLabel(string text, PlotFrame f, double px, double py, IBrush brush)
    {
        var label = MakeLabel(text, brush);
        var half = label.DesiredSize.Width / 2;

        // ⚠️ 用「先 Min 后 Max」而不是 Math.Clamp —— 窗口极窄时 lo > hi，Clamp 会直接抛。
        var left = Math.Max(f.Left + half, Math.Min(px, f.Left + f.Width - half));

        Canvas.SetLeft(label, left - half);
        Canvas.SetTop(label, py);
        ChromeLayer.Children.Add(label);
    }

    /// <summary>y 轴刻度：右对齐到 <paramref name="px"/>，垂直居中于 <paramref name="py"/>。</summary>
    private void PlaceYLabel(string text, double px, double py, IBrush brush)
    {
        var label = MakeLabel(text, brush);

        Canvas.SetLeft(label, px - label.DesiredSize.Width);
        Canvas.SetTop(label, py - label.DesiredSize.Height / 2);
        ChromeLayer.Children.Add(label);
    }

    private static TextBlock MakeLabel(string text, IBrush brush)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 12,
            Foreground = brush,
            IsHitTestVisible = false,
        };

        // Canvas 不做布局，要自己量出尺寸才能摆位置
        label.Measure(Size.Infinity);
        return label;
    }

    private void DrawCurves(PlotFrame f)
    {
        var density = _dragging ? DragSamplesPerPixel : FunctionPlot.SamplesPerPixel;

        foreach (var curve in _curves)
        {
            if (curve.Fn is null)
            {
                curve.Path.Data = null;
                continue;
            }

            var geometry = new PathGeometry();

            // ⛔ 每一段都是**独立**的 PathFigure：断开的段如果塞进同一条折线，会被连出一条假线。
            foreach (var segment in FunctionPlot.Sample(curve.Fn, _vp, f, density))
            {
                var figure = new PathFigure { StartPoint = segment[0], IsClosed = false, IsFilled = false };
                for (var i = 1; i < segment.Count; i++)
                    figure.Segments!.Add(new LineSegment { Point = segment[i] });
                geometry.Figures!.Add(figure);
            }

            curve.Path.Data = geometry;
        }

        // 曲线层只在绘图区内出图 —— 否则会盖到刻度标签上、甚至沿着卡片圆角描出去
        var rect = new Rect(f.Left, f.Top, f.Width, f.Height);
        if (CurveLayer.Clip is not RectangleGeometry current || current.Rect != rect)
            CurveLayer.Clip = new RectangleGeometry(rect);
    }

    // ────────────────────────────── 视角交互 ──────────────────────────────

    private void Plot_Wheel(object? sender, PointerWheelEventArgs e)
    {
        if (!_ready) return;

        var delta = e.Delta.Y;
        if (Math.Abs(delta) < 1e-6) return;

        var position = e.GetPosition(PlotArea);
        var f = MeasureFrame();
        _vp.Zoom(delta > 0 ? 1 / 1.15 : 1.15,
                 position.X - f.Left,
                 position.Y - f.Top,
                 f);

        Redraw();
        ScheduleAnalysis();   // 视口变了，分析结论里的范围也要跟着重算
        e.Handled = true;
    }

    private void Plot_Pressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(PlotArea);
        if (!point.Properties.IsLeftButtonPressed) return;

        _dragging = true;
        _dragFrom = point.Position;
        e.Pointer.Capture(PlotArea);
        e.Handled = true;
    }

    private void Plot_Moved(object? sender, PointerEventArgs e)
    {
        if (!_dragging) return;

        var position = e.GetPosition(PlotArea);
        var dx = position.X - _dragFrom.X;
        var dy = position.Y - _dragFrom.Y;

        if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5) return;

        _dragFrom = position;
        _vp.Pan(dx, dy, MeasureFrame());
        Redraw();
        e.Handled = true;
    }

    private void Plot_Released(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragging) return;

        _dragging = false;
        e.Pointer.Capture(null);
        Redraw();   // 松手后按满密度重画一遍，把拖动期间省掉的点补回来
        ScheduleAnalysis();   // 视口变了，取值范围与单调区间都会跟着变
        e.Handled = true;
    }

    private void Reset_Click(object? sender, RoutedEventArgs e)
    {
        _vp.Reset();
        Redraw();
        ScheduleAnalysis();
    }

    private void ZoomIn_Click(object? sender, RoutedEventArgs e) => ZoomByButton(1 / 1.25);

    private void ZoomOut_Click(object? sender, RoutedEventArgs e) => ZoomByButton(1.25);

    private void ZoomByButton(double factor)
    {
        var f = MeasureFrame();
        _vp.Zoom(factor, f.Width / 2, f.Height / 2, f);
        Redraw();
        ScheduleAnalysis();
    }
}
