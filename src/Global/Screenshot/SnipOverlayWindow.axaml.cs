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
/// 截屏的**框选层**（上游 2026-12-06 重做，Avalonia 移植）。
///
/// <para>
/// 套路没变，还是「先冻屏再在图上裁」，理由见本地上一版：
/// ① 打开时先把整屏抓成 ScreenFrame 冻住当背景，用户看到的是暂停的画面；
/// ② 框选只是在这张已经抓好的图上裁，不用 live BitBlt，绕开"覆盖层会不会把自己照进去"那堆坑；
/// ③ 不用把窗口做成真透明，因为背景本来就是那张图。
/// </para>
///
/// <para>
/// 这一版（上游 insider1.5）解决三件事：
/// <b>默认矩形</b>（打开就能拖，不用先点一次）、<b>选区可再调整</b>（八把手 / 拖动 / 方向键）、
/// <b>放大镜</b>（8 倍逐像素 + 坐标 + 取色）；外加**长截屏**方式
/// （框一块区域 → ScrollCaptureBar 接手 → 用户自己滚）。
/// </para>
///
/// <para>
/// ⚠️ 全程**必须异步**：曾经在 UI 线程上 `.GetAwaiter().GetResult()` 同步等建图 → 死锁、整个程序卡死。
/// </para>
///
/// <para>
/// ⚠️ 移植说明（WinUI → Avalonia）：
///   · 跨屏铺虚拟桌面：先设 Position 再 Show，显示后按实测缩放再精铺一次（沿用本地既有写法）；
///   · 上游 Root.RightTapped → PointerReleased 里判右键（Avalonia 没有便捷事件，本地既有）；
///   · InputKeyboardSource.GetKeyStateForCurrentThread → e.KeyModifiers + KeyModifiers 里现成
///     的修饰位（Avalonia 的 KeyEventArgs 自带，无需查键盘状态）；
///   · WriteableBitmap.PixelBuffer.AsStream() → Lock() 直接写帧缓冲（照 QrCodeImage）；
///   · UIElement.ProtectedCursor → CursorGrid.SetCursor（公开属性包装，形态与上游一致）；
///   · InputSystemCursor.Cross → new Cursor(StandardCursorType.Cross)。
/// </para>
/// </summary>
public sealed partial class SnipOverlayWindow : Window
{
    private enum SnipMode
    {
        None,
        Rect,
        Window,
        Full,
        Scroll,          // 长截屏：框一块区域，用户自己滚（上游 2026-12-06）
    }

    /// <summary>当前这一拖是在干什么（上游 2026-12-06）：新框 / 整体移动 / 拖某个把手。</summary>
    private enum DragKind
    {
        None,
        New,
        Move,
        NW,
        N,
        NE,
        E,
        SE,
        S,
        SW,
        W,
    }

    private static readonly DragKind[] HandleKinds =
    {
        DragKind.NW, DragKind.N, DragKind.NE, DragKind.E,
        DragKind.SE, DragKind.S, DragKind.SW, DragKind.W,
    };

    // ── 放大镜参数 ───────────────────────────────────────────────
    private const int LensSrc = 15;                       // 取 15×15 个物理像素
    private const int LensZoom = 8;                        // 每个放大成 8×8
    private const int LensPx = LensSrc * LensZoom;          // 120

    private static SnipOverlayWindow? _instance;
    private static bool _starting;

    private ScreenFrame? _frame;
    private double _scale = 1.0;                 // DIP → 物理像素

    private SnipMode _mode = SnipMode.Rect;

    /// <summary>当前选区（DIP）。null = 还没框 / 已清空。</summary>
    private Rect? _sel;

    private DragKind _drag = DragKind.None;
    private Point _pressDip;
    private Rect _selAtPress;

    /// <summary>「窗口」方式下，光标底下那个窗口的框（DIP，相对本窗口）。</summary>
    private Rect? _hoverDip;

    private readonly Rectangle[] _handles = new Rectangle[8];
    private WriteableBitmap? _lensBmp;
    private byte[] _lensBuf = Array.Empty<byte>();
    private int _lensFx = int.MinValue;
    private int _lensFy = int.MinValue;

    private static readonly SolidColorBrush ActiveFill = new(Color.FromArgb(40, 0x4C, 0xC2, 0xFF));
    private static readonly SolidColorBrush ActiveStroke = new(Color.FromArgb(255, 0x4C, 0xC2, 0xFF));
    private static readonly SolidColorBrush HandleFill = new(Color.FromArgb(255, 0xFF, 0xFF, 0xFF));

    private SnipOverlayWindow()
    {
        InitializeComponent();

        Title = "截屏";

        StickerWindow.KillSystemBorder(Backdrop.TryGetHwnd(this));   // 无边框窗那一圈系统边也去掉（跟贴图一致）
        ThemeCompat.Apply(Root);                          // 深浅色跟「设置」走（不只是跟系统走）

        BuildHandles();

        Root.PointerPressed += Root_PointerPressed;
        Root.PointerMoved += Root_PointerMoved;
        Root.PointerReleased += Root_PointerReleased;
        Root.PointerCaptureLost += (_, _) => _drag = DragKind.None;
        Root.KeyDown += Root_KeyDown;
        // ⚠️ 上游 Root.RightTapped（Avalonia 没有便捷事件）→ PointerReleased 里判右键，语义一样
        Root.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Right) Cancel();
        };
        Root.Loaded += (_, _) =>
        {
            EnsureLens();
            Redraw();
        };

        // 工具栏与收尾按钮上的按下别当成"开始框选"
        Toolbar.PointerPressed += (_, e) => e.Handled = true;
        ActionBar.PointerPressed += (_, e) => e.Handled = true;

        ApplyMode(SnipMode.Rect);                       // 上游 2026-12-06：默认矩形，打开就能拖

        Closed += (_, _) =>
        {
            if (ReferenceEquals(_instance, this)) _instance = null;
        };
    }

    /// <summary>
    /// 打开框选层。<paramref name="delayMs"/> 给边条收起留点时间 —— 别把边条一起照进图里。
    /// </summary>
    public static void Begin(int delayMs = 0) => _ = BeginAsync(delayMs);

    private static async Task BeginAsync(int delayMs)
    {
        try
        {
            if (_instance is not null || _starting)
            {
                Log("已经开着（或在开）框选层了，忽略这次");
                return;
            }

            _starting = true;

            if (delayMs > 0) await Task.Delay(delayMs);      // 等边条收起来

            var (vx, vy, vw, vh) = ScreenCapture.VirtualScreen();
            var frame = ScreenCapture.Grab(vx, vy, vw, vh);
            if (frame is null)
            {
                Log("抓全屏失败，截屏中止");
                return;
            }

            var w = new SnipOverlayWindow();
            w._frame = frame;

            // 覆盖整个虚拟桌面：先落位再显示，显示后按实测缩放再精铺一次（本地既有写法）
            w.Position = new PixelPoint(vx, vy);
            w.Show();
            w._scale = w.DpiScale();
            w.MoveResizeWin(vx, vy, vw, vh);
            _instance = w;

            // 冻屏背景：整屏图铺满窗口（**await**，不能同步等）
            var bmp = ScreenCapture.ToBmp(frame);
            if (bmp is not null)
            {
                var img = await ScreenCapture.ToImageAsync(bmp);
                if (img is not null) w.Frozen.Source = img;
            }

            w.Reset();
            try { w.KeyCatcher.Focus(); } catch (Exception __ex) { AppLog.Catch("ui", "截图覆盖层", __ex, LogLevel.Debug); }

            Log($"框选层已开: 虚拟屏={vx},{vy} {vw}x{vh} 缩放={w._scale:0.##}");
        }
        catch (Exception ex)
        {
            Log("框选层打开失败: " + ex);
        }
        finally
        {
            _starting = false;
        }
    }

    // ── 顶部工具栏：切方式 ───────────────────────────────────

    private void Mode_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tag) return;

        switch (tag)
        {
            case "rect":
                ApplyMode(SnipMode.Rect);
                break;

            case "window":
                ApplyMode(SnipMode.Window);
                break;

            case "full":
                ApplyMode(SnipMode.Full);
                CommitFullscreen();                        // 全屏不用框，直接拍
                break;

            case "scroll":
                ApplyMode(SnipMode.Scroll);
                break;
        }
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Cancel();

    private void ApplyMode(SnipMode mode)
    {
        _mode = mode;
        _drag = DragKind.None;
        _hoverDip = null;
        _sel = null;

        HintText.Text = mode switch
        {
            SnipMode.Rect => "拖动框选 · 松手后仍可拖把手调整 · 方向键微调 · 回车完成 · Esc 取消",
            SnipMode.Window => "将鼠标移至目标窗口后单击 · Esc 取消",
            SnipMode.Full => "正在截取全屏",
            SnipMode.Scroll => "拖动框选要长截的区域 · 松手后可调整 · 回车或「开始」后，自己用滚轮滚，随时点完成",
            _ => "选择截取方式：矩形 / 窗口 / 全屏 / 长截屏 · Esc 取消",
        };

        // 矩形方式给个十字光标，框起来才有"对准了"的手感（上游 2026-12-06）。
        // ⚠️ Avalonia 的 Cursor 是公开属性，不设自绘指针；Windows 下 StandardCursorType.Cross 直接可用。
        try
        {
            Root.SetCursor(mode is SnipMode.Rect or SnipMode.Scroll
                ? new Cursor(StandardCursorType.Cross)
                : null);
        }
        catch (Exception __ex) { AppLog.Catch("ui", "截图覆盖层", __ex, LogLevel.Debug); }

        Highlight(ModeRect, mode == SnipMode.Rect);
        Highlight(ModeWindow, mode == SnipMode.Window);
        Highlight(ModeFull, mode == SnipMode.Full);
        Highlight(ModeScroll, mode == SnipMode.Scroll);

        // 长截屏模式下这颗按钮是「开始」，点了才进入滚动截取
        try { DoneText.Text = mode == SnipMode.Scroll ? "开始" : "完成"; } catch (Exception __ex) { AppLog.Catch("ui", "截图覆盖层", __ex, LogLevel.Debug); }

        Redraw();
    }

    private static void Highlight(Button b, bool on)
    {
        try
        {
            if (on)
            {
                b.Background = ActiveFill;
                b.BorderBrush = ActiveStroke;
                b.BorderThickness = new Thickness(1);
            }
            else
            {
                b.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
                b.BorderBrush = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
                b.BorderThickness = new Thickness(1);
            }
        }
        catch (Exception __ex) { AppLog.Catch("ui", "截图覆盖层", __ex, LogLevel.Debug); }
    }


    // ── 画框 ─────────────────────────────────────────────────

    private void BuildHandles()
    {
        for (var i = 0; i < _handles.Length; i++)
        {
            var h = new Rectangle
            {
                Width = 10,
                Height = 10,
                RadiusX = 2,
                RadiusY = 2,
                Fill = HandleFill,
                Stroke = ActiveStroke,
                StrokeThickness = 1,
                IsVisible = false,
            };

            _handles[i] = h;
            HandleLayer.Children.Add(h);
        }
    }

    private void Reset()
    {
        if (Layer is null) return;
        _sel = null;
        Dim.Data = new RectangleGeometry { Rect = new Rect(0, 0, Root.Bounds.Width, Root.Bounds.Height) };
        Redraw();
    }

    /// <summary>按当前状态重画：暗化层挖洞 + 选中框 + 把手 + 尺寸标 + 收尾按钮 + 工具栏显隐。</summary>
    private void Redraw()
    {
        // 「窗口」和「长截屏」都靠悬停高亮告诉用户"点下去会截哪个窗口"
        var rect = _mode == SnipMode.Window ? _hoverDip : _sel;

        if (rect is not Rect r || r.Width <= 0 || r.Height <= 0)
        {
            Dim.Data = new RectangleGeometry { Rect = new Rect(0, 0, Root.Bounds.Width, Root.Bounds.Height) };
            SelBorder.IsVisible = false;
            SizeBadge.IsVisible = false;
            ActionBar.IsVisible = false;
            foreach (var h in _handles) h.IsVisible = false;

            // 没选区时才露工具栏，有选区就收起（别挡住要框的内容）
            Toolbar.IsVisible = true;
            return;
        }

        // 奇偶填充：外面一整块 + 里面选中块 → 中间挖出透明的"洞"
        var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
        group.Children.Add(new RectangleGeometry { Rect = new Rect(0, 0, Root.Bounds.Width, Root.Bounds.Height) });
        group.Children.Add(new RectangleGeometry { Rect = r });
        Dim.Data = group;

        Canvas.SetLeft(SelBorder, r.X);
        Canvas.SetTop(SelBorder, r.Y);
        SelBorder.Width = r.Width;
        SelBorder.Height = r.Height;
        SelBorder.IsVisible = true;

        // 物理像素尺寸（老师关心的是"我截了多大一块"）
        var pxW = (int)Math.Round(r.Width * _scale);
        var pxH = (int)Math.Round(r.Height * _scale);
        SizeText.Text = $"{pxW} × {pxH}";

        SizeBadge.IsVisible = true;
        SizeBadge.Measure(Size.Infinity);
        var badgeW = SizeBadge.DesiredSize.Width;
        var badgeH = SizeBadge.DesiredSize.Height;
        var badgeLeft = Math.Clamp(r.X, 0, Math.Max(0, Root.Bounds.Width - badgeW));
        var badgeTop = r.Y - badgeH - 6;
        if (badgeTop < 0) badgeTop = Math.Min(Root.Bounds.Height - badgeH, r.Y + 6);
        Canvas.SetLeft(SizeBadge, badgeLeft);
        Canvas.SetTop(SizeBadge, badgeTop);

        // 把手：只在矩形方式、且真的有选区时显示
        var showHandles = _mode is SnipMode.Rect or SnipMode.Scroll;
        for (var i = 0; i < _handles.Length; i++)
        {
            var h = _handles[i];
            if (!showHandles)
            {
                h.IsVisible = false;
                continue;
            }

            var c = HandleCenter(r, HandleKinds[i]);
            Canvas.SetLeft(h, c.X - h.Width / 2);
            Canvas.SetTop(h, c.Y - h.Height / 2);
            h.IsVisible = true;
        }

        // 收尾按钮：贴在选区右下角外，放不下就翻到内侧
        if (_mode is SnipMode.Rect or SnipMode.Scroll)
        {
            ActionBar.IsVisible = true;
            ActionBar.Measure(Size.Infinity);
            var barW = ActionBar.DesiredSize.Width;
            var barH = ActionBar.DesiredSize.Height;

            var left = Math.Clamp(r.X + r.Width - barW, 0, Math.Max(0, Root.Bounds.Width - barW));
            var top = r.Y + r.Height + 8;
            if (top + barH > Root.Bounds.Height) top = Math.Max(0, r.Y + r.Height - barH - 8);
            Canvas.SetLeft(ActionBar, left);
            Canvas.SetTop(ActionBar, top);
        }
        else
        {
            ActionBar.IsVisible = false;
        }

        Toolbar.IsVisible = false;
    }


}
