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

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// SnipOverlayWindow 的**选区交互**：指针按下/移动/松开、键盘操作、矩形新建与缩放手柄、边角夹紧和悬停高亮。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class SnipOverlayWindow
{
    // ── 指针 ─────────────────────────────────────────────────

    private void Root_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_frame is null) return;
        var pt = e.GetPosition(Root);

        switch (_mode)
        {
            case SnipMode.Rect:
            case SnipMode.Scroll:
                BeginDrag(pt, e);
                break;

            case SnipMode.Window:
                UpdateHover(pt);
                CommitHover();
                break;

            default:
                break;
        }
    }

    /// <summary>
    /// 按下时决定这一拖是"新框 / 移动 / 拖把手"（上游 2026-12-06）。
    /// ⚠️ 把手判定**不用元素命中测试**：视觉上只有 10px，手指按不准；
    ///    这里按到中心点的距离算，触屏放到 26 DIP。
    /// </summary>
    private void BeginDrag(Point pt, PointerPressedEventArgs e)
    {
        var touch = e.Pointer.Type == PointerType.Touch;
        var slop = touch ? 26.0 : 13.0;

        if (_sel is Rect s)
        {
            var handle = HitHandle(s, pt, slop);
            if (handle != DragKind.None)
            {
                _drag = handle;
                _pressDip = pt;
                _selAtPress = s;
            }
            else if (pt.X >= s.X && pt.X <= s.X + s.Width && pt.Y >= s.Y && pt.Y <= s.Y + s.Height)
            {
                _drag = DragKind.Move;
                _pressDip = pt;
                _selAtPress = s;
            }
            else
            {
                _sel = null;
                _drag = DragKind.New;
                _pressDip = pt;
                Redraw();
            }
        }
        else
        {
            _drag = DragKind.New;
            _pressDip = pt;
        }

        try { e.Pointer.Capture(Root); } catch (Exception __ex) { AppLog.Catch("ui", "SnipOverlayWindow.Selection", __ex, LogLevel.Debug); }
        HideLens();
    }

    private void Root_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_frame is null) return;
        var pt = e.GetPosition(Root);

        if (_mode == SnipMode.Window)
        {
            UpdateHover(pt);
            return;
        }

        if (_mode is not (SnipMode.Rect or SnipMode.Scroll)) return;

        if (_drag != DragKind.None)
        {
            _sel = _drag switch
            {
                DragKind.New => NewRectAt(pt),
                DragKind.Move or DragKind.NW or DragKind.N or DragKind.NE
                    or DragKind.E or DragKind.SE or DragKind.S or DragKind.SW or DragKind.W => ResizeByHandle(pt),
                _ => _sel,
            };
            Redraw();
            return;
        }

        UpdateLens(pt);
    }

    private void Root_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_mode is not (SnipMode.Rect or SnipMode.Scroll)) return;

        // 右键轻点 = 取消（上游 RightTapped 的等价判定，本地既有写法）
        if (e.InitialPressMouseButton == MouseButton.Right) return;

        if (_drag == DragKind.None) return;

        var wasNew = _drag == DragKind.New;
        _drag = DragKind.None;
        try { e.Pointer.Capture(null); } catch (Exception __ex) { AppLog.Catch("ui", "SnipOverlayWindow.Selection", __ex, LogLevel.Debug); }

        if (_sel is Rect s && (s.Width < 4 || s.Height < 4))
        {
            _sel = wasNew ? null : s;
            if (wasNew) Log($"框选太小，忽略这次拖拽（{s.Width:0.#}×{s.Height:0.#}）");
        }

        Redraw();
    }

    private void Root_KeyDown(object? sender, KeyEventArgs e)
    {
        var sel = _sel;
        var step = (e.KeyModifiers & KeyModifiers.Control) != 0 ? 10.0 : 1.0;

        // 方向键：默认整块移动，按住 Shift 改尺寸（跟 Flameshot 一样）。
        var dx = 0.0;
        var dy = 0.0;
        switch (e.Key)
        {
            case Key.Left: dx = -step; break;
            case Key.Right: dx = step; break;
            case Key.Up: dy = -step; break;
            case Key.Down: dy = step; break;
        }

        if (dx != 0 || dy != 0)
        {
            e.Handled = true;
            if (sel is Rect s)
            {
                _sel = (e.KeyModifiers & KeyModifiers.Shift) != 0
                    ? ClampRect(new Rect(s.X, s.Y, Math.Max(1, s.Width + dx), Math.Max(1, s.Height + dy)))
                    : ClampRect(new Rect(s.X + dx, s.Y + dy, s.Width, s.Height));
                Redraw();
            }
            return;
        }

        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                Cancel();
                break;

            case Key.Enter:
            case Key.Space:
                e.Handled = true;
                if (sel is Rect r && r.Width >= 4 && r.Height >= 4) CommitRect(r);
                break;
        }
    }

    // ── 选区几何 ─────────────────────────────────────────────

    /// <summary>新框：从按下点拖到当前点（Shift 正方形 / Alt 以起点为中心）。
    /// ⚠️ Avalonia 的 KeyEventArgs 只在 KeyDown 里有修饰键，Pointer 事件拿不到 ——
    ///    这里读键盘实际状态（user32 GetAsyncKeyState，Win7 可用）。</summary>
    private Rect? NewRectAt(Point pt)
    {
        var dx = pt.X - _pressDip.X;
        var dy = pt.Y - _pressDip.Y;

        if (KeyReallyDown(VkShift))
        {
            var side = Math.Max(Math.Abs(dx), Math.Abs(dy));
            dx = dx < 0 ? -side : side;
            dy = dy < 0 ? -side : side;
        }

        if (KeyReallyDown(VkMenu))
        {
            var x0 = _pressDip.X - Math.Abs(dx);
            var y0 = _pressDip.Y - Math.Abs(dy);
            return ClampRect(new Rect(x0, y0, Math.Abs(dx) * 2, Math.Abs(dy) * 2));
        }

        return ClampRect(new Rect(
            Math.Min(_pressDip.X, _pressDip.X + dx),
            Math.Min(_pressDip.Y, _pressDip.Y + dy),
            Math.Abs(dx),
            Math.Abs(dy)));
    }

    /// <summary>拖动已有选区：整体挪位或拖某个把手改尺寸。
    /// ⚠️ 名字不能叫 Resized —— 与 WindowBase.Resized 事件撞名（编译警告 CS0108）。</summary>
    private Rect ResizeByHandle(Point pt)
    {
        var dx = pt.X - _pressDip.X;
        var dy = pt.Y - _pressDip.Y;
        var r = _selAtPress;

        if (_drag == DragKind.Move)
            return ClampRect(new Rect(r.X + dx, r.Y + dy, r.Width, r.Height));

        var left = r.X;
        var top = r.Y;
        var right = r.X + r.Width;
        var bottom = r.Y + r.Height;

        switch (_drag)
        {
            case DragKind.W:
            case DragKind.NW:
            case DragKind.SW:
                left += dx;
                break;
        }

        switch (_drag)
        {
            case DragKind.E:
            case DragKind.NE:
            case DragKind.SE:
                right += dx;
                break;
        }

        switch (_drag)
        {
            case DragKind.N:
            case DragKind.NW:
            case DragKind.NE:
                top += dy;
                break;
        }

        switch (_drag)
        {
            case DragKind.S:
            case DragKind.SW:
            case DragKind.SE:
                bottom += dy;
                break;
        }

        return ClampRect(new Rect(
            Math.Min(left, right),
            Math.Min(top, bottom),
            Math.Abs(right - left),
            Math.Abs(bottom - top)));
    }

    /// <summary>夹到窗口内，且至少 1 DIP（0 宽的框后面算像素会除零）。</summary>
    private Rect ClampRect(Rect r)
    {
        var w = Math.Min(Math.Max(1, r.Width), Math.Max(1, Root.Bounds.Width));
        var h = Math.Min(Math.Max(1, r.Height), Math.Max(1, Root.Bounds.Height));
        var x = Math.Clamp(r.X, 0, Math.Max(0, Root.Bounds.Width - w));
        var y = Math.Clamp(r.Y, 0, Math.Max(0, Root.Bounds.Height - h));
        return new Rect(x, y, w, h);
    }

    /// <summary>Pointer 事件里拿不到修饰键，直问键盘（GetAsyncKeyState，最低 Win2000）。</summary>
    private const int VkShift = 0x10;
    private const int VkMenu = 0x12;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private static bool KeyReallyDown(int vk)
    {
        try { return (GetAsyncKeyState(vk) & 0x8000) != 0; }
        catch { return false; }
    }

    /// <summary>「窗口」方式：找光标底下那个窗口的框（DIP）。</summary>
    private void UpdateHover(Point ptDip)
    {
        var frame = _frame;
        if (frame is null) return;

        var px = frame.X + (int)Math.Round(ptDip.X * _scale);
        var py = frame.Y + (int)Math.Round(ptDip.Y * _scale);

        var hit = ScreenCapture.WindowRectUnderPoint(px, py);
        if (hit is null)
        {
            if (_hoverDip is not null)
            {
                _hoverDip = null;
                Redraw();
            }
            return;
        }

        var r = hit.Value;
        _hoverDip = new Rect(
            (r.X - frame.X) / _scale,
            (r.Y - frame.Y) / _scale,
            r.W / _scale,
            r.H / _scale);

        Redraw();
    }
}
