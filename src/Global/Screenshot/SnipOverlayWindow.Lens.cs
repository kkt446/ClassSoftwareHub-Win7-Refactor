using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Controls.Shapes;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// SnipOverlayWindow 的**放大镜与手柄命中**：手柄中心、命中测试、放大镜缓冲更新与隐藏、元素边界计算。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class SnipOverlayWindow
{
    private static Point HandleCenter(Rect r, DragKind kind)
    {
        var cx = r.X + r.Width / 2;
        var cy = r.Y + r.Height / 2;
        return kind switch
        {
            DragKind.NW => new Point(r.X, r.Y),
            DragKind.N => new Point(cx, r.Y),
            DragKind.NE => new Point(r.X + r.Width, r.Y),
            DragKind.E => new Point(r.X + r.Width, cy),
            DragKind.SE => new Point(r.X + r.Width, r.Y + r.Height),
            DragKind.S => new Point(cx, r.Y + r.Height),
            DragKind.SW => new Point(r.X, r.Y + r.Height),
            DragKind.W => new Point(r.X, cy),
            _ => new Point(cx, cy),
        };
    }

    private DragKind HitHandle(Rect r, Point pt, double slop)
    {
        // 四角优先：角上的判定区重叠时，用户想拉的通常是角
        foreach (var kind in new[] { DragKind.NW, DragKind.NE, DragKind.SE, DragKind.SW,
                                     DragKind.N, DragKind.E, DragKind.S, DragKind.W })
        {
            var c = HandleCenter(r, kind);
            if (Math.Abs(pt.X - c.X) <= slop && Math.Abs(pt.Y - c.Y) <= slop) return kind;
        }

        return DragKind.None;
    }

    // ── 放大镜 ───────────────────────────────────────────────

    private void EnsureLens()
    {
        if (_lensBmp is not null) return;

        try
        {
            _lensBmp = new WriteableBitmap(new PixelSize(LensPx, LensPx), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Opaque);
            _lensBuf = new byte[LensPx * LensPx * 4];
            LensImage.Source = _lensBmp;
        }
        catch (Exception ex)
        {
            Log("放大镜初始化失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 画放大镜（上游 2026-12-06）：从冻屏帧里取光标周围 15×15 个物理像素，
    /// 每颗放大成 8×8 填进 WriteableBitmap —— 逐像素、不带插值，对齐 1px 用。
    /// 只在光标跨过一颗物理像素时重画，省得移动时不停刷。
    /// </summary>
    private void UpdateLens(Point dip)
    {
        var frame = _frame;
        if (frame is null) return;

        EnsureLens();
        if (_lensBmp is null) return;

        // 指针在工具栏/收尾按钮上时不显示，免得挡住按钮
        if (BoundsOf(Toolbar).Contains(dip) || BoundsOf(ActionBar).Contains(dip))
        {
            HideLens();
            return;
        }

        var fx = Math.Clamp((int)Math.Round(dip.X * _scale), 0, frame.Width - 1);
        var fy = Math.Clamp((int)Math.Round(dip.Y * _scale), 0, frame.Height - 1);

        if (fx != _lensFx || fy != _lensFy)
        {
            _lensFx = fx;
            _lensFy = fy;

            var stride = frame.Width * 4;
            const int half = LensSrc / 2;

            var centerB = (byte)0;
            var centerG = (byte)0;
            var centerR = (byte)0;

            for (var sy = 0; sy < LensSrc; sy++)
            {
                var py = Math.Clamp(fy + sy - half, 0, frame.Height - 1);

                for (var sx = 0; sx < LensSrc; sx++)
                {
                    var px = Math.Clamp(fx + sx - half, 0, frame.Width - 1);
                    var si = py * stride + px * 4;
                    if (si < 0 || si + 3 >= frame.Bgra.Length) continue;

                    var b = frame.Bgra[si];
                    var g = frame.Bgra[si + 1];
                    var r = frame.Bgra[si + 2];

                    if (sx == half && sy == half)
                    {
                        centerB = b;
                        centerG = g;
                        centerR = r;
                    }

                    for (var oy = 0; oy < LensZoom; oy++)
                    {
                        var row = ((sy * LensZoom + oy) * LensPx + sx * LensZoom) * 4;
                        for (var ox = 0; ox < LensZoom; ox++)
                        {
                            var di = row + ox * 4;
                            _lensBuf[di] = b;
                            _lensBuf[di + 1] = g;
                            _lensBuf[di + 2] = r;
                            _lensBuf[di + 3] = 255;
                        }
                    }
                }
            }

            // ⚠️ UIElement.Clip 在 WinUI 3 里只收 RectangleGeometry，圆裁不了；
            //    Border 的 CornerRadius 又不会裁子元素（方块四角会顶出圆外）。
            //    所以干脆把圆画进像素里：圆外的 alpha 置 0，露出来的就是圆的形状。
            //    Avalonia 的 Clip 同样只收矩形几何 —— 这条写法原样保留。
            var cx = LensPx / 2.0;
            var cy = LensPx / 2.0;
            var rr = cx - 1;
            for (var y = 0; y < LensPx; y++)
            {
                for (var x = 0; x < LensPx; x++)
                {
                    var ddx = x + 0.5 - cx;
                    var ddy = y + 0.5 - cy;
                    if (ddx * ddx + ddy * ddy > rr * rr)
                        _lensBuf[(y * LensPx + x) * 4 + 3] = 0;
                }
            }

            try
            {
                using var fb = _lensBmp.Lock();
                for (var y = 0; y < LensPx; y++)
                {
                    var src = y * LensPx * 4;
                    var dst = IntPtr.Add(fb.Address, y * fb.RowBytes);
                    System.Runtime.InteropServices.Marshal.Copy(_lensBuf, src, dst, LensPx * 4);
                }
                // Lock() 写完就是当帧内容；Avalonia 的 WriteableBitmap 无需手动 Invalidate。
            }
            catch (Exception ex)
            {
                Log("放大镜刷图失败: " + ex.Message);
                return;
            }

            LensSwatch.Fill = new SolidColorBrush(Color.FromArgb(255, centerR, centerG, centerB));
            LensHex.Text = $"#{centerR:X2}{centerG:X2}{centerB:X2}";
            LensPoint.Text = $"{frame.X + fx}, {frame.Y + fy}";
        }

        // 摆位：默认贴光标右下方（让开手指/笔尖），靠边就翻到另一侧
        const double gap = 22;
        const double readoutH = 26;

        var lx = dip.X + gap;
        var ly = dip.Y + gap;
        if (lx + Lens.Width > Root.Bounds.Width) lx = dip.X - gap - Lens.Width;
        if (ly + Lens.Height + readoutH + 4 > Root.Bounds.Height)
            ly = dip.Y - gap - Lens.Height - readoutH - 4;

        lx = Math.Clamp(lx, 0, Math.Max(0, Root.Bounds.Width - Lens.Width));
        ly = Math.Clamp(ly, 0, Math.Max(0, Root.Bounds.Height - Lens.Height));

        Lens.IsVisible = true;
        LensReadout.IsVisible = true;
        Lens.Margin = new Thickness(lx, ly, 0, 0);

        var rx = Math.Clamp(lx, 0, Math.Max(0, Root.Bounds.Width - LensReadout.Bounds.Width));
        var ry = ly + Lens.Height + 4;
        if (ry + LensReadout.Bounds.Height > Root.Bounds.Height)
            ry = Math.Max(0, ly - LensReadout.Bounds.Height - 4);
        LensReadout.Margin = new Thickness(rx, ry, 0, 0);
    }

    private void HideLens()
    {
        Lens.IsVisible = false;
        LensReadout.IsVisible = false;
    }

    private Rect BoundsOf(Control el)
    {
        // ⚠️ Avalonia 的 Rect 没有 Empty 静态成员（WinUI 有）；这里用 default(Rect)
        //    （0×0 位于原点）—— Contains 对 0×0 矩形恒为 false，语义与"不可见=不命中"一致。
        try
        {
            if (!el.IsVisible) return default;
            return el.TranslatePoint(new Point(0, 0), Root) is { } p
                ? new Rect(p, new Point(p.X + el.Bounds.Width, p.Y + el.Bounds.Height))
                : default;
        }
        catch
        {
            return default;
        }
    }
}
