using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Services.VirtualKeyboard;

namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class VirtualKeyboardWindow : Window
{
    // ── 按键 ────────────────────────────────────────────────

    internal void HandleKey(KeyDef def)
    {
        switch (def.Role)
        {
            case KeyRole.Layer:
                _layer = def.Target;
                App.Settings.Current.VirtualKeyboardLayer = _layer;
                App.Settings.Save();
                BuildKeys();
                RefreshToolbar();
                ApplyBounds();
                return;

            case KeyRole.Hide:
                HideInternal();
                return;

            case KeyRole.Shift:
                _shift = !_shift;
                RefreshCaptions();
                return;

            case KeyRole.Caps:
                _caps = !_caps;
                RefreshCaptions();
                return;

            case KeyRole.Modifier:
                _stickyMod = _stickyMod == def.Vk ? (ushort)0 : def.Vk;
                RefreshCaptions();
                return;
        }

        // 真要送字了。
        // 顺序不能反：点我们这一下已经把前台抢过来了（没有 NOACTIVATE 就躲不掉），
        //    必须先把前台还给用户原来那个窗口，紧接着送出的键才会落到它的输入框里。
        if (!RestoreTarget() && _restoreWarnings++ == 0)
            VkbdLog.Write("⚠️ 还前台没成功，这一下可能没送进输入框");

        var shifted = _shift || (_caps && KeyCode.IsLetter(def.Vk)) || def.Shifted;
        var modifier = _stickyMod;

        if (modifier != 0) KeyInjector.Chord(modifier, def.Vk, shifted);
        else KeyInjector.Tap(def.Vk, shifted);

        VkbdLog.Detail($"送键 {def.Accessible} vk=0x{def.Vk:X2} shift={shifted} mod=0x{modifier:X2}");

        // 一次性状态用掉就清
        _stickyMod = 0;
        _shift = false;
        RefreshCaptions();
    }

    // ── 前台目标跟踪 ────────────────────────────────────────

    private void TrackTarget()
    {
        var foreground = NativeMethods.GetForegroundWindow();
        if (foreground == IntPtr.Zero) return;
        if (foreground == HwndNow()) return;             // 键盘自己不算
        if (!NativeMethods.IsWindowVisible(foreground)) return;   // 收进托盘的主窗口也不算

        _target = foreground;
    }

    private bool RestoreTarget()
    {
        if (_target == IntPtr.Zero || _target == HwndNow()) return false;
        if (!NativeMethodsUtil.IsWindow(_target)) return false;

        if (NativeMethods.GetForegroundWindow() == _target) return true;
        if (NativeMethods.SetForegroundWindow(_target)) return true;

        if (_targetWarnings++ == 0) VkbdLog.Write("⚠️ 还没有可还原的目标窗口");
        return false;
    }

    // ── 顶栏交互 ────────────────────────────────────────────

    /// <summary>
    /// 挂自绘窗口框架：顶栏当标题栏（系统拖动 + 双击/贴边）、四周 6dip 当缩放带。
    /// <para>
    /// ⚠️ 2026-11-27：以前是自己 <c>SendMessage(WM_NCLBUTTONDOWN, HTCAPTION)</c> 手搓拖动，
    ///    系统模态循环结束后 Avalonia 收不到 PointerReleased，指针捕获留在工具栏上 →
    ///    之后整块键盘的点击都被路由回工具栏（键帽看起来"全部失效"）。
    ///    交给框架后走的是系统的非客户区命中，Avalonia 的指针状态始终是干净的。
    /// </para>
    /// </summary>
    private void AttachFrame()
    {
        try
        {
            _frame = SelfDrawnFrame.Attach(this);
            _frame.ResizeEnabled = true;
            _frame.ResizeBorder = 6;
            _frame.TitleBarHeight = ToolbarDip;          // 34dip：整条顶栏都能拖
            _frame.InteractiveRegions = ToolbarInteractiveRegions;
            _frame.EraseColorProvider = SelfDrawnFrame.EraseColorFrom(Root);
        }
        catch (Exception ex)
        {
            _frame = null;
            VkbdLog.Write("⚠️ 挂自绘窗口框架失败（退回无拖动/无缩放）：" + ex.Message);
        }
    }

    /// <summary>顶栏上的两颗图标按钮要报给框架，否则它们会被当成标题栏（点了变拖窗口）。</summary>
    private IReadOnlyList<Rect> ToolbarInteractiveRegions()
    {
        var list = new List<Rect>(2);
        AddRegion(list, FloatButton);
        AddRegion(list, HideButton);
        return list;
    }

    private void AddRegion(List<Rect> list, Control button)
    {
        try
        {
            if (button.IsVisible && button.Bounds.Width > 0 && button.Bounds.Height > 0
                && button.TranslatePoint(new Point(0, 0), this) is { } p)
                list.Add(new Rect(p.X, p.Y, button.Bounds.Width, button.Bounds.Height));
        }
        catch (Exception __ex) { AppLog.Catch("ui", "虚拟键盘按键", __ex, LogLevel.Debug); }
    }

    /// <summary>拖动/缩放中会连续触发 —— 防抖，停下来 400ms 再落盘一次。</summary>
    private void QueuePersist()
    {
        try
        {
            _persistTimer?.Stop();
            _persistTimer?.Start();
        }
        catch (Exception __ex) { AppLog.Catch("ui", "虚拟键盘按键", __ex, LogLevel.Debug); }
    }

    /// <summary>
    /// 把窗口当前的真实位置/尺寸折算回设置：
    ///   高度 → 键高缩放（VirtualKeyboardScale）；宽度 → 占工作区比例（VirtualKeyboardWidthRatio）；
    ///   悬浮时顺手记坐标。用户拖边缘缩放手感是"自由缩放"，落盘后下次打开还是这个大小。
    /// </summary>
    private void PersistGeometry()
    {
        try
        {
            var hwnd = HwndNow();
            if (hwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(hwnd, out var r)) return;
            if (r.Width <= 0 || r.Height <= 0) return;

            var settings = App.Settings.Current;
            var work = WorkArea();
            var dpi = DpiScale;
            var layout = KeyboardLayouts.Get(_mode, _layer);

            var ratio = Math.Clamp((double)r.Width / Math.Max(1, work.Width), 0.35, 1.0);

            var heightDip = r.Height / dpi;
            var inner = heightDip - ToolbarDip - KeyAreaBottomDip - (layout.RowCount - 1) * KeyGapDip;
            var keyHeight = layout.RowCount > 0 ? inner / layout.RowCount : KeyHeightDip;
            var scale = Math.Clamp(keyHeight / KeyHeightDip, 0.7, 1.6);

            settings.VirtualKeyboardWidthRatio = Math.Round(ratio, 3);
            settings.VirtualKeyboardScale = Math.Round(scale, 2);

            // 贴靠状态下把键盘拖走了 = 用户想自由摆位（老行为：拖一下即成悬浮）。
            if (!settings.VirtualKeyboardFloating)
            {
                var dockedY = work.Y + work.Height - r.Height;
                var dockedX = work.X + (work.Width - r.Width) / 2;
                if (Math.Abs(r.Top - dockedY) > 8 || Math.Abs(r.Left - dockedX) > 8)
                {
                    settings.VirtualKeyboardFloating = true;
                    VkbdLog.Write($"键盘从贴靠拖成悬浮（{r.Left},{r.Top}）");
                }
            }

            if (settings.VirtualKeyboardFloating)
            {
                settings.VirtualKeyboardFloatX = r.Left;
                settings.VirtualKeyboardFloatY = r.Top;
            }

            App.Settings.Save();
            ApplyScale();
            RefreshCaptions();
            VkbdLog.Write($"键盘尺寸已记：{r.Width}x{r.Height}px｜缩放={settings.VirtualKeyboardScale}｜宽度比={settings.VirtualKeyboardWidthRatio}");
        }
        catch (Exception ex)
        {
            VkbdLog.Write("⚠️ 记录键盘位置/尺寸失败：" + ex.Message);
        }
    }

    private void Hide_Click(object? sender, RoutedEventArgs e) => HideInternal();

    private void Float_Click(object? sender, RoutedEventArgs e)
    {
        var settings = App.Settings.Current;
        settings.VirtualKeyboardFloating = !settings.VirtualKeyboardFloating;

        var hwnd = HwndNow();
        if (settings.VirtualKeyboardFloating)
        {
            var pos = PixelPoint.Origin;
            if (hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(hwnd, out var r))
                pos = new PixelPoint(r.Left, r.Top);
            settings.VirtualKeyboardFloatX = pos.X;
            settings.VirtualKeyboardFloatY = pos.Y;
            VkbdLog.Write($"键盘切到悬浮（{pos.X},{pos.Y}）");
        }
        else
        {
            VkbdLog.Write("键盘切到贴靠底边");
        }

        App.Settings.Save();
        ApplyBounds();

        // 切完模式把"窗口外观"重新声明一遍：位置/尺寸变了，圆角和置顶都可能被系统重置，
        //    而这一步以前只在"显示"时做过 —— 悬浮之后变直角 / 被别的窗口压住就是这个原因。
        var hwndAfter = HwndNow();
        if (hwndAfter != IntPtr.Zero)
        {
            try
            {
                WindowChrome.RemoveBorder(hwndAfter, rounded: true,
                    dark: Root.ActualThemeVariant == ThemeVariant.Dark);
            }
            catch (Exception __ex) { AppLog.Catch("ui", "虚拟键盘按键", __ex, LogLevel.Debug); }
            _corners?.Refresh();
            _ = NativeMethods.SetWindowPos(hwndAfter, NativeMethodsUtil.HWND_TOPMOST, 0, 0, 0, 0,
                NativeMethodsUtil.SWP_NOMOVE | NativeMethodsUtil.SWP_NOSIZE | NativeMethodsUtil.SWP_NOACTIVATE);
        }
        try { Root.InvalidateVisual(); } catch (Exception __ex) { AppLog.Catch("ui", "虚拟键盘按键", __ex, LogLevel.Debug); }
        RefreshToolbar();
    }

    /// <summary>排障用：把每个键帽的屏幕位置打出来（自动验证脚本靠它反推点击坐标）。</summary>
    private void LogRects()
    {
        try
        {
            var hwnd = HwndNow();
            if (hwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(hwnd, out var wr)) return;
            var origin = new PixelPoint(wr.Left, wr.Top);
            var scale = DpiScale;
            foreach (var pad in _pads)
            {
                var fe = pad.Element;
                if (fe.Bounds.Width <= 0) continue;

                var matrix = fe.TransformToVisual(Root);
                var t = (matrix ?? Matrix.Identity).Transform(new Point(0, 0));
                VkbdLog.Detail($"键 '{pad.Def.Accessible}' 屏幕rect=" +
                    $"{origin.X + (int)Math.Round(t.X * scale)},{origin.Y + (int)Math.Round(t.Y * scale)} " +
                    $"{(int)Math.Round(fe.Bounds.Width * scale)}x{(int)Math.Round(fe.Bounds.Height * scale)}");
            }
        }
        catch (Exception ex)
        {
            VkbdLog.Write("⚠️ 打印键帽位置失败：" + ex.Message);
        }
    }
}
