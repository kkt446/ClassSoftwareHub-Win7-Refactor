using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Threading;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// <see cref="ToolSidebarWindow"/> 的**展开/收起动画**：面板透明度淡入淡出、
/// 窗口沿边滑入滑出、折叠态重新落位。
///
/// <para>
/// 从 4480 行主文件拆出的第三块（2026-12-11）。整块围绕三个不变量：
/// ① 每个动画都有对应的 Stop*（<c>StopFade</c> / <c>StopSlide</c>），
///    重复触发时先停旧的再起新的，否则两个 DispatcherTimer 会互相盖坐标；
/// ② 收起/展开是**幂等**的：<c>Expand</c> 在已展开时直接返回，
///    否则会把面板移出屏幕再滑回来，表现为位置跳变；
/// ③ 动画中间帧用 <c>MoveWin(noRedraw: true)</c>，最后一帧必须重画 ——
///    Win7 靠 WM_PAINT 出图，不重画会停在旧像素上（见 Native.cs 的说明）。
/// </para>
///
/// <para>
/// ⚠️ 这些方法读写 <c>_edge</c> / <c>_collapsed</c> / <c>_slideTimer</c> / <c>_fadeTimer</c>
/// 等窗口状态字段，所以只能做成 partial 而非独立类。
/// </para>
public sealed partial class ToolSidebarWindow
{
    // ── 展开 / 收起 / 隐藏 ───────────────────────────────────

    private void Expand()
    {
        // 已处于展开态时不重复展开 —— 重复执行会把面板移回屏幕外重新滑入，表现为位置跳变
        if (_expanded) return;

        HideHitPad();                                     // 隐形热区跟收起条一起退场，别挡屏幕
        _collapseEpoch++;                                 // 取消可能还在跑的"收起淡出"
        _collapsing = false;
        _expanded = true;
        CollapsedView.IsVisible = false;
        ExpandedView.IsVisible = true;
        Panel.BorderThickness = new Thickness(1);          // 展开是卡片：恢复 1px 描边（收起态不画，见 FinishCollapse）
        ApplyScrollLimit();                               // 先把滚动范围算好，再按它算展开尺寸
        ApplyCornerRadius();                              // 竖线样式下窗口马上要变宽，圆角得先回到 8

        ExpandInPlace();
        Touch();
        StartOutsideWatch();                              // 没钉住时：点别处要收起（见字段注释）
    }

    /// <summary>
    /// 展开发：窗口按展开尺寸摆到**屏幕外**，再整块**向屏幕里滑入**。
    ///
    /// <para>
    /// 动的是**面板本身**：收起条在滑动开始前就已经藏掉（<c>CollapsedView.IsVisible = false</c>），
    /// 屏幕上从边缘滑进来的只有展开面板，那条竖线不会再跟着飞。
    /// </para>
    ///
    /// <para>
    /// 尺寸和屏幕外起点**一次**设下去，滑动期间窗口尺寸不变 —— 每帧只挪坐标，
    ///    内容不会重排、字不会抖。
    /// 内容透明度 0 → 1 跟滑入同时跑：第一帧面板还没排版完时不会露出半成品。
    /// </para>
    /// </summary>
    private void ExpandInPlace()
    {
        SetPanelOpacity(0f);
        CancelGridFade();                                 // 上次翻页可能停在半透明：展开前先把网格归 1

        PixelPoint target, start;
        int width, height;
        try
        {
            var size = PlannedSize();
            width = size.Width;
            height = size.Height;
            target = EdgePosition(width, height);         // _expanded 已为 true → 含展开态的 5dip 间距（不含收起空隙）
            start = OffScreenPosition(target, width, height);

            MoveResizeWin(start, width, height);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "展开落位", ex, Core.LogLevel.Debug);
            FadePanelOpacity(1, ExpandFadeMs);            // 兜底：至少把内容放出来
            return;
        }

        Log($"侧栏展开｜起点={start.X},{start.Y}｜终点={target.X},{target.Y}｜尺寸={width}x{height}｜帧间隔={SlideFrameMs}ms");
        SlideWindow(start, target);
        FadePanelOpacity(1, ExpandFadeMs);
    }

    private void Collapse(bool animate = true)
    {
        _idle.Stop();
        StopOutsideWatch();                               // 收起来就不用再看前台窗口了
        CancelGridFade();                                 // 翻页过渡就地作废，别把半透明的网格留到下次展开

        // animate=false 用在"要立刻消失"的场合（截图前、刚出现时），那种必须当帧就收干净。
        if (!_expanded || !ExpandedView.IsVisible || !animate)
        {
            // 收起动画在跑：这一次是重复请求（Deactivated + 进程内按下钩子最常撞在一起）。
            // 既不重复收、也**不能 StopSlide** —— 把滑出掐掉就没人来收尾了，
            // 面板会永远停在地板上（_collapsing 一直为真，后面所有收起请求都被吞掉）。
            if (_collapsing) return;

            StopSlide();
            _expanded = false;
            FinishCollapse(anchor: animate);              // 用户触发的收起要锚在面板当前位置；"刚出现/截图"那条不动位置
            return;
        }

        // 展开滑入还没走完就收起：先把它摆到展开落点再收。
        // 拿滑动中途的位置当锚点会算出偏小的沿边比例（贴上下边时尤其明显），竖线就落到面板角上。
        if (_slideTimer is not null && _hasSlideTarget) MoveWin(Hwnd(), _slideTarget);
        StopSlide();

        _expanded = false;                                // 先立旗：避免收起期间再次触发自动收起
        _collapsing = true;
        var epoch = ++_collapseEpoch;

        // 收起 = 整个窗口往贴着的那条边**滑出去**（跟展开滑入同一条路，方向相反），
        // 滑到屏幕外再真收：这样"面板变成竖线"那一下发生在屏幕外，用户看不到，
        // 抓手随后淡入接上。没有窗口可滑（句柄还没就绪）时才退回原地淡出。
        if (SlideOutToEdge(() =>
            {
                if (epoch != _collapseEpoch) return;      // 又被展开/再次收起打断了
                _collapsing = false;
                if (_expanded) { FadePanelOpacity(1, ExpandFadeMs); return; }
                FinishCollapse(fadeIn: true, anchor: true);
            }))
            return;

        FadePanelOpacity(0, CollapseFadeMs, () =>
        {
            if (epoch != _collapseEpoch) return;
            _collapsing = false;
            if (_expanded) { FadePanelOpacity(1, ExpandFadeMs); return; }
            FinishCollapse(fadeIn: true, anchor: true);
        });
    }


    /// <summary>
    /// 真收：换回抓手 + 落位。中途用户又展开了就别收（_expanded 已被置回 true）。
    /// </summary>
    /// <param name="fadeIn">
    /// true = 竖线淡入（走收起动画那条路用它：面板刚滑出屏幕，小条淡入比"啪一下出现"自然）。
    /// false = 当帧就位（截图前、窗口刚出现时那种要立刻收干净的场合，不能有任何可见动画）。
    /// </param>
    /// <param name="anchor">
    /// true = 竖线钉在当前面板的**沿边中心**（收起时原地变身）；
    /// false = 按比例重新算（窗口刚出现、截图等场合，面板不一定还在原位，拿它当锚点只会把线甩走）。
    /// </param>
    private void FinishCollapse(bool fadeIn = false, bool anchor = false)
    {
        if (_expanded) return;

        StopSlide();                                      // 收尾时窗口只归这条路管，滑入的计时器一律作废
        _collapsing = false;

        // 先按住透明度，等落位之后再放出来 —— 顺序反了会先闪一帧不透明的小条
        if (fadeIn) SetPanelOpacity(0f);

        ExpandedView.IsVisible = false;
        CollapsedView.IsVisible = true;
        // 收起态只是个抓手、不是卡片：去掉 1px 描边（上游同款 —— 否则细条上那圈浅灰线几乎绕满两侧，像多了一圈边框）
        Panel.BorderThickness = new Thickness(0);
        ApplyCornerRadius();                              // 竖线样式下窗口马上要缩到 6 宽，圆角得先降下来，不然两端被裁尖

        // 一次到位：收起尺寸 + 贴边位。窗口只在内侧缩回去，外边缘和竖线原来的位置完全重合。
        try
        {
            var size = CollapsedSize();
            var pos = CollapsedPosition(size, anchor);
            MoveResizeWin(pos, size.Width, size.Height);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "收尾落位", ex, Core.LogLevel.Debug);
        }

        if (fadeIn) FadePanelOpacity(1, 90);
        else ResetPanelOpacity();

        ReassertCollapsed();
        UpdateHitPad();                                   // 收好位就把隐形热区摆上（鼠标/手指的容错区）
    }

    private void ResetPanelOpacity() => SetPanelOpacity(1f);

    /// <summary>
    /// 把整块面板的透明度按住（不走动画）。收起后要给抓手"淡入"，就先用它把面板压到 0。
    /// 移植说明：原版走 ElementCompositionPreview 直改合成器 Visual 的 Opacity；
    ///    Avalonia 没有这套 API，直接设 <c>Panel.Opacity</c>（这一处本来就不需要动画）。
    /// </summary>
    private void SetPanelOpacity(double value)
    {
        try
        {
            StopFade();
            Panel.Opacity = value;
        }
        catch (Exception __ex) { AppLog.Catch("ui", "ToolSidebarWindow.Animation", __ex, LogLevel.Debug); }
    }

    /// <summary>
    /// 面板透明度从当前值过渡到 <paramref name="to"/>（展开淡入 / 收起淡出共用）。
    /// 移植说明：原版是合成器 ScalarKeyFrameAnimation + 缓出贝塞尔；Avalonia 没有逐 Visual 的
    ///    合成动画，这里用 16ms 按帧计时器做线性过渡 —— 100~140ms 的透明度变化，肉眼差别可以忽略。
    /// </summary>
    private void FadePanelOpacity(double to, double ms, Action? done = null)
    {
        try
        {
            StopFade();
            var from = Panel.Opacity;
            if (ms <= 0 || Math.Abs(to - from) < 0.001)
            {
                Panel.Opacity = to;
                done?.Invoke();
                return;
            }

            var sw = Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            timer.Tick += (_, _) =>
            {
                var t = Math.Clamp(sw.Elapsed.TotalMilliseconds / ms, 0, 1);
                Panel.Opacity = from + (to - from) * t;
                if (t >= 1)
                {
                    Panel.Opacity = to;
                    StopFade();
                    done?.Invoke();
                }
            };
            _fadeTimer = timer;
            timer.Start();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "面板透明度过渡", ex, Core.LogLevel.Debug);
            Panel.Opacity = to;
            done?.Invoke();
        }
    }

    private void StopFade()
    {
        _fadeTimer?.Stop();
        _fadeTimer = null;
    }

    /// <summary>
    /// 展开滑入的起点：整块面板**完全在屏幕外**，沿"从这条边滑进来"的方向摆。
    /// 与 <see cref="EdgePosition"/> 用同一套沿边位置 —— 滑动全程只有垂直于那条边的坐标在变。
    /// </summary>
    private PixelPoint OffScreenPosition(PixelPoint target, int width, int height)
    {
        var work = WorkAreaRect();
        return _edge switch
        {
            "left" => new PixelPoint(work.X - width, target.Y),
            "right" => new PixelPoint(work.X + work.Width, target.Y),
            "top" => new PixelPoint(target.X, work.Y - height),
            _ => new PixelPoint(target.X, work.Y + work.Height)
        };
    }

    /// <summary>
    /// 沿"往屏幕外"的方向把点挪开 <paramref name="distance"/> 像素（贴哪条边就往哪边外推）。
    /// 展开滑入的起点、收起滑出的终点都靠它，两边方向正好相反。
    /// </summary>
    private PixelPoint OutwardOffset(PixelPoint from, int distance) => _edge switch
    {
        "left" => new PixelPoint(from.X - distance, from.Y),
        "right" => new PixelPoint(from.X + distance, from.Y),
        "top" => new PixelPoint(from.X, from.Y - distance),
        _ => new PixelPoint(from.X, from.Y + distance)
    };

    /// <summary>
    /// 收起滑出：整个窗口往贴着的那条边推出去，滑完交给 <paramref name="done"/> 收尾。
    ///
    /// <para>
    /// 必须推到**整块窗口都在屏幕外**（距离 = 当前厚度 + 2px 余量），而不是只推"展开宽度 − 收起宽度"：
    /// 否则滑完还剩一条展开态的窄边贴在屏幕上，紧接着又被 Resize 成抓手 ——
    /// 肉眼就是"没滑出去就突然变身"。推到全出去之后，"面板→竖线"那一下发生在屏幕外，
    /// 用户看到的是"面板滑走 → 抓手淡入"。
    /// </para>
    /// <para>
    /// 返回 false = 没有窗口可滑（句柄没就绪 / 起点终点重合），调用方退回原地淡出。
    /// </para>
    /// </summary>
    private bool SlideOutToEdge(Action done)
    {
        StopSlide();

        var hwnd = Hwnd();
        if (hwnd == IntPtr.Zero) return false;

        var from = WinPos();
        var size = WinSizePx();
        var thickness = IsFlat ? size.Height : size.Width;
        if (thickness <= 0) return false;

        var to = OutwardOffset(from, thickness + 2);
        SlideWindow(from, to, CollapseSlideMs, done);
        return true;
    }

    /// <summary>
    /// 把窗口从 <paramref name="from"/> 缓出地挪到 <paramref name="to"/>（只挪位置，不改尺寸）。
    ///
    /// <para>
    /// 最后一拍**必须**用精确坐标再挪一次：按帧插值收尾时可能还差一两像素，
    ///    不补这一下那条缝会一直留在屏幕边上。
    /// 中断（收起 / 隐藏 / 切缩放 / 重新贴边）一律只调 <see cref="StopSlide"/>：
    ///    不要在此移动窗口 —— 收起流程会在淡出后自行落位，两处同时落位会导致位置跳变。
    /// </para>
    /// </summary>
    private void SlideWindow(PixelPoint from, PixelPoint to, double ms = ExpandSlideMs, Action? done = null)
    {
        StopSlide();
        _slideTarget = to;                                // 收起打断滑入时，先摆到这里再收（见 Collapse）
        _hasSlideTarget = true;

        var hwnd = Hwnd();
        if (ms <= 0 || hwnd == IntPtr.Zero || from == to)
        {
            MoveWin(hwnd, to);
            done?.Invoke();
            return;
        }

        try
        {
            var epoch = ++_slideEpoch;
            MoveWin(hwnd, from);

            var sw = Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SlideFrameMs) };
            timer.Tick += (_, _) =>
            {
                if (epoch != _slideEpoch) return;         // 被中断了：这一拍之后不再碰窗口

                var t = Math.Clamp(sw.Elapsed.TotalMilliseconds / ms, 0, 1);
                var k = 1 - Math.Pow(1 - t, 3);           // easeOutCubic：起步快、收尾稳
                var x = from.X + (int)Math.Round((to.X - from.X) * k);
                var y = from.Y + (int)Math.Round((to.Y - from.Y) * k);
                MoveWin(hwnd, new PixelPoint(x, y));

                if (t < 1) return;

                MoveWin(hwnd, to);                        // 精确落位
                StopSlide();
                done?.Invoke();
            };
            _slideTimer = timer;
            timer.Start();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "滑入动画", ex, Core.LogLevel.Debug);
            MoveWin(Hwnd(), to);
            done?.Invoke();
        }
    }

    /// <summary>停掉滑入（不动窗口）。批次号 +1，已经排上的那一拍也会自己作废。</summary>
    private void StopSlide()
    {
        _slideEpoch++;
        _slideTimer?.Stop();
        _slideTimer = null;
    }

    /// <summary>
    /// 下一帧再确认一次"收起态"的尺寸和位置。
    /// 有些时候尺寸/位置要等系统下一帧才对得上（尤其是刚快速开关过），再兜一次就不会跑偏。
    /// 只在"仍然是收起态"时才兜 —— 用户这会儿要展开的话，不能跟展开打架。
    /// </summary>
    private void ReassertCollapsed()
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (_expanded) return;

                // 已经落对了就**什么都别做**。多挪一次窗口就多一帧重绘 ——
                //    动画刚结束那一下最容易看出抖动，不能无脑再摆一次。
                var size = CollapsedSize();
                var pos = EdgePosition(size.Width, size.Height);
                var now = WinSizePx();
                var at = WinPos();
                if (now.Width == size.Width && now.Height == size.Height
                    && Math.Abs(at.X - pos.X) <= 2 && Math.Abs(at.Y - pos.Y) <= 2) return;

                Log("兜底落位｜结果=执行｜原因=尺寸或位置不符｜次数=1");
                MoveResizeWin(pos, size.Width, size.Height);
            }
            catch (Exception ex)
            {
                Core.AppLog.Catch("sidebar", "兜底落位", ex, Core.LogLevel.Debug);
            }
        });
    }

    /// <summary>
    /// 显示器缩放 / 分辨率变了：按新缩放把尺寸、贴边位置和隐形热区重算一遍。
    ///
    /// <para>
    /// 为什么必须重算：窗口自己会被 Avalonia 按 DIP 重设尺寸，但贴边位置、收起条空隙、
    /// 以及用 <see cref="Scale"/> 换算物理像素的隐形热区（<see cref="_hitPad"/>，一个**独立原生窗口**）
    /// 都不在 Avalonia 的布局里 —— 切完缩放它们还停在旧位置旧大小，用户看到的就是
    /// 「侧边栏明明在，点上去/贴边滑却没反应」。热区甚至可能横在别处挡住点击。
    /// </para>
    ///
    /// <para>
    /// 延后一帧（Loaded）再算：<c>ScalingChanged</c> 触发时，系统的 WM_DPICHANGED
    /// 新尺寸/新位置可能还没落到窗口上，立刻量会量到旧尺寸，贴边会差一截。
    /// </para>
    /// </summary>
}
