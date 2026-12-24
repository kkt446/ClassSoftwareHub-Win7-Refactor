// ToolSidebarWindow 拆分：收起条拖拽、悬停、贴边布局与底栏，喵。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering;
using Avalonia.Styling;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class ToolSidebarWindow : Window
{
    // ── 收起状态：点一下展开 / 按住拖动 ──────────────────────

    private void Strip_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _pressed = true;
        _idle.Stop();                                    // 按住期间别自动收起
        _pressScreen = ((IRenderRoot)this).PointToScreen(e.GetPosition(this));
        _dragAnchorScreen = _pressScreen;
        _dragging = false;
        _dragStartWin = WinPos();

        Log($"收起条｜事件=按下｜指针类型={e.Pointer.Type}");
        // 捕获目标**必须是 CollapsedView 自己**（不能用祖先 Root）：
        //    Avalonia 的指针捕获会把后续事件**路由到被捕获的那个控件**
        //    （Root 是 CollapsedView 的祖先，事件只会从 Root 往上冒泡，永远回不到 CollapsedView）——
        //    捕获 Root 时 PointerMoved / PointerReleased 全都收不到，只有 PointerCaptureLost 会来。
        //    捕获自己之后 Moved/Released 才真正到手，拖动才有意义。
        e.Pointer.Capture(CollapsedView);
        e.Handled = true;
    }

    /// <summary>
    /// 拖动只依赖「按下时的窗口原点 + 屏幕坐标差」，绝不读取当前窗口位置。
    /// 否则窗口每移动一像素，窗口内坐标也跟着变，下一帧会反向修正，表现为持续抽搐。
    /// </summary>
    private static PixelPoint ComputeDragPosition(
        PixelPoint startWin, PixelPoint anchorScreen, PixelPoint currentScreen,
        PixelSize size, PixelRect work)
    {
        var x = startWin.X + currentScreen.X - anchorScreen.X;
        var y = startWin.Y + currentScreen.Y - anchorScreen.Y;
        x = Math.Clamp(x, work.X - size.Width * 3 / 4, work.X + work.Width - size.Width / 4);
        y = Math.Clamp(y, work.Y - size.Height * 3 / 4, work.Y + work.Height - size.Height / 4);
        return new PixelPoint(x, y);
    }

    private void Strip_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_pressed) return;

        try
        {
            var screen = ((IRenderRoot)this).PointToScreen(e.GetPosition(this));

            if (_dragging)
            {
                var size = WinSizePx();
                var target = ComputeDragPosition(_dragStartWin, _dragAnchorScreen, screen, size, WorkAreaRect());
                MoveWin(target);
                if (IsDual) FollowPartner(target.Y, size.Height);
                e.Handled = true;
                return;
            }

            if (_expanded) return;

            var threshold = (int)Math.Round(DragThresholdDip * Math.Max(1, Scale()));
            var dx = screen.X - _pressScreen.X;
            var dy = screen.Y - _pressScreen.Y;
            if (Math.Abs(dx) < threshold && Math.Abs(dy) < threshold) return;

            // 越过阈值才开始拖：把起点重置到当前位置，避免第一帧突然跳 4dip。
            _dragStartWin = WinPos();
            _dragAnchorScreen = screen;
            _dragging = true;
            HideHitPad();
            try
            {
                ToolTip.SetIsOpen(CollapsedView, false);
                ToolTip.SetTip(CollapsedView, null);
            }
            catch (Exception __ex) { AppLog.Catch("ui", "侧栏拖动", __ex, LogLevel.Debug); }
            e.Handled = true;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "收起条移动处理", ex, Core.LogLevel.Debug);
        }
    }

    private void Strip_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_pressed) return;
        _pressed = false;
        var wasDragging = _dragging;
        _dragging = false;
        try { e.Pointer.Capture(null); } catch (Exception __ex) { AppLog.Catch("ui", "侧栏拖动", __ex, LogLevel.Debug); }

        if (wasDragging)
        {
            try { ToolTip.SetTip(CollapsedView, CollapsedTip); } catch (Exception __ex) { AppLog.Catch("ui", "侧栏拖动", __ex, LogLevel.Debug); }
            DockToNearestEdge();
            e.Handled = true;
            return;
        }

        Log("收起条｜手势=单击｜处置=展开");
        Expand();
        e.Handled = true;
    }

    private void Strip_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_pressed) return;
        _pressed = false;
        if (_dragging)
        {
            _dragging = false;
            try { ToolTip.SetTip(CollapsedView, CollapsedTip); } catch (Exception __ex) { AppLog.Catch("ui", "侧栏拖动", __ex, LogLevel.Debug); }
            DockToNearestEdge();
            return;
        }

        // 未激活的工具窗口上，按下常常只换来一次捕获丢失（没有正常的 Released）——
        // 这里若不展开，那一下点击就彻底丢了。
        Log("收起条｜事件=捕获丢失｜处置=按单击处理并展开");
        Expand();
    }

    /// <summary>收起条的悬停高亮（鼠标搭上去就亮一下，触屏不会触发）。</summary>
    private void Strip_PointerEntered(object? sender, PointerEventArgs e)
    {
        _hoverStrip = true;
        ApplyHover();
    }

    private void Strip_PointerExited(object? sender, PointerEventArgs e)
    {
        // 按着的时候不熄：捕获还在手上，指针挪出条外是常事，这时熄掉看着像"闪一下"
        if (_pressed) return;
        _hoverStrip = false;
        ApplyHover();
    }

    /// <summary>两个悬停来源取"或"后统一刷一次（避免从热区挪到线上时来回闪）。</summary>
    private void ApplyHover()
    {
        var on = _hoverStrip || _hoverPad;
        if (on == _hover) return;
        _hover = on;
        UpdateCollapsedLook();
    }

    // ── 收起条隐形热区（线太细点不着 / 手指滑不开）─────────

    /// <summary>热区朝**屏幕里**多让出来的带宽（dip）。18 ≈ 鼠标"差一点点"也中、手指也能落进来。</summary>
    private const int HitPadInwardDip = 18;

    /// <summary>热区沿线的两端各延伸多少（dip）—— 长度方向也留点容错。</summary>
    private const int HitPadEndDip = 12;

    /// <summary>热区里悬停：把那条线点亮（跟鼠标直接搭在线上同一个效果）。</summary>
    private void SetPadHover(bool on)
    {
        _hoverPad = on;
        ApplyHover();
    }

    /// <summary>
    /// 按当前状态摆/收隐形热区。收起且可见 → 摆到「竖线 + 到屏幕边的空隙 + 内侧容错带」；
    /// 展开 / 隐藏 → 收走，一像素输入都不多占。
    /// </summary>
    private void UpdateHitPad()
    {
        try
        {
            if (!_visible || _expanded)
            {
                _hitPad?.Hide();
                return;
            }

            _hitPad ??= SidebarHitPad.TryCreate(_edge, Expand, SetPadHover);
            if (_hitPad is null) return;                       // 创建失败 = 没有容错区，点击照旧走 Avalonia

            var size = CollapsedSize();
            var at = EdgePosition(size.Width, size.Height);
            var scale = Scale();
            var padIn = (int)Math.Round(HitPadInwardDip * scale);
            var padEnd = (int)Math.Round(HitPadEndDip * scale);
            var gap = (int)Math.Round(CollapsedGapDip * scale);

            int x, y, w, h;
            switch (_edge)
            {
                case "left":
                    x = at.X - gap; y = at.Y - padEnd;
                    w = size.Width + gap + padIn; h = size.Height + padEnd * 2;
                    break;
                case "top":
                    x = at.X - padEnd; y = at.Y - gap;
                    w = size.Width + padEnd * 2; h = size.Height + gap + padIn;
                    break;
                case "bottom":
                    x = at.X - padEnd; y = at.Y - padIn;
                    w = size.Width + padEnd * 2; h = size.Height + padIn + gap;
                    break;
                default: // right：外侧要盖住到屏幕边的空隙（把指针怼到屏幕边也点得中），内侧多让一条容错带
                    x = at.X - padIn; y = at.Y - padEnd;
                    w = size.Width + padIn + gap; h = size.Height + padEnd * 2;
                    break;
            }

            _hitPad.Place(new PixelRect(x, y, Math.Max(8, w), Math.Max(8, h)),
                Hwnd(),                                        // z 序：排在收起条下面一层
                (int)Math.Round(14 * scale),                   // 点击容错
                (int)Math.Round(10 * scale));                  // 朝屏幕里滑的阈值
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "摆放边缘热区", ex, Core.LogLevel.Debug);
        }
    }

    private void HideHitPad() => _hitPad?.Hide();

    /// <summary>
    /// 收起条的悬停效果：整条铺一层半透明强调色（两套收起样式一致）。
    /// 只动这一层，**绝不碰 Panel 底色 / 窗口背景** —— 那套是防白闪的（见 ApplyPanelBrush）。
    /// </summary>
    private void UpdateCollapsedLook()
    {
        try
        {
            // 悬停时整条铺一层半透明强调色当反馈；熄掉时清掉本地画刷，回到主题那支
            LineHover.Opacity = _hover ? 1.0 : 0;
            if (_hover) LineHover.Background = new SolidColorBrush(AccentColor(), 0.35);
            else LineHover.ClearValue(Border.BackgroundProperty);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "收起条悬停效果", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 松手时定位置：看窗口中心离哪条边最近就吸过去，沿边的位置按松手处记下来。
    ///   · 自由模式：左/右/上/下**四条边**都参与吸附，吸到哪条边存进 <c>SidebarFreeEdge</c>。
    ///   · 贴靠模式：**只吸左右两条** —— 松手时中心若更靠上下，也按左右就近归位（贴靠 = 左右模式）。
    ///     双边模式（设置 = both）下**不许换边** —— 换边就等于把"两边都有"拆成单边了。
    /// </summary>
    private void DockToNearestEdge()
    {
        try
        {
            var work = WorkAreaRect();
            var size = WinSizePx();
            var pos = WinPos();

            double cx = pos.X + size.Width / 2.0;
            double cy = pos.Y + size.Height / 2.0;

            var dl = Math.Abs(cx - work.X);
            var dr = Math.Abs(work.X + work.Width - cx);

            string edge;
            if (IsDual)
            {
                edge = _edge;                            // 留在自己这条边，只挪上下
            }
            else
            {
                var dt = Math.Abs(cy - work.Y);
                var db = Math.Abs(work.Y + work.Height - cy);
                var min = Math.Min(Math.Min(dl, dr), Math.Min(dt, db));
                edge = min == dl ? "left" : min == dr ? "right" : min == dt ? "top" : "bottom";

                if (IsFreeMode)
                {
                    App.Settings.Current.SidebarFreeEdge = edge;    // 四条边都收
                }
                else
                {
                    // 贴靠模式没有上下边：更靠上/下时按左右就近归位
                    if (edge is "top" or "bottom") edge = dl <= dr ? "left" : "right";
                    App.Settings.Current.SidebarEdge = edge;
                }
            }

            // 松手这一刻把沿边比例落盘。
            // 只在松手写，拖动过程中绝不写 —— 拖动时反复 Save 既卡，
            //    又会把「开机最小化」启动早期"窗口尺寸还没定"的中间态当成最终位置存下来。
            var along = edge is "left" or "right"
                ? pos.Y + size.Height / 2.0 - work.Y
                : pos.X + size.Width / 2.0 - work.X;
            var span = edge is "left" or "right"
                ? Math.Max(1, work.Height)
                : Math.Max(1, work.Width);
            _liveRatio = Math.Clamp(along / span, 0, 1);
            App.Settings.Current.SidebarPosRatio = _liveRatio;

            App.Settings.Save();

            // 单边模式换边必须走 ApplySetting()：实例化之后 _edge 是**实例级只读**字段，
            //   只改设置再 SnapToSetting() 没用 —— 这条实例仍按自己那条老边走，松手一贴就弹回原边。
            //   ApplySetting() 按新设置重建实例集合（新的那条建出来、这条藏起来）再贴过去。
            if (edge != _edge)
            {
                Log("换边｜原贴边=" + _edge + "｜新贴边=" + edge);

                // 比例已在松手时按目标边算好，交给 ApplySetting 在建/取实例时就写好。
                ApplySetting(edge, _liveRatio);
                return;
            }

            SnapToSetting();

            // 双边：比例共享，让对面那条也落回同一高度收尾
            Partner()?.SnapToSetting();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "切换侧栏贴边方向", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 双边模式的位置联动：把自己当前的沿边位置算成 0~1 比例甩给对面那条，让它立刻贴到同一高度。
    ///
    /// 拖动中每帧都会调，所以**故意不落盘** —— 每帧写一次 settings.json 会顿；
    /// 沿边比例统一在松手时落盘（<see cref="DockToNearestEdge"/>），启动 / 重建时恢复（<see cref="SyncInstances"/>）。
    /// 用 <c>verify: false</c> 挪对面：跟着走的东西要跟手，别一帧里读回位置纠偏好几次。
    /// </summary>
    private void FollowPartner(int myY, int myHeight)
    {
        var other = Partner();
        if (other is null) return;
        try
        {
            var work = WorkAreaRect();
            // 比例记「沿边中心」（见 EdgePosition），与对面窗口的长度无关
            var span = Math.Max(1, work.Height);
            _liveRatio = Math.Clamp((myY + myHeight / 2.0 - work.Y) / span, 0, 1);
            other.MoveToEdge(verify: false);
            other.UpdateHitPad();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "联动对面侧栏", ex, Core.LogLevel.Debug);
        }
    }

    // ── 动画 ─────────────────────────────────────────────────

    // ── 排版 / 位置 / 尺寸 ───────────────────────────────────

    /// <summary>按贴的边决定排版：贴左右 = 一列；贴上/下 = 两行（工具一行、按钮一行）。</summary>
    private void ApplyEdgeLayout()
    {
        try
        {
            var edge = Edge;
            var flat = edge is "top" or "bottom";

            // 收起状态：窗口本身就是那条边条（厚/长见 CollapsedDipW/H），内芯只在
            // 「圆角抓手」样式里画（见 ApplyCollapsedGrip）。
            ApplyCollapsedGrip();

            // 展开面板：工具区滚动，底栏固定停靠，避免按钮增多后把「隐藏 / 打开应用」裁掉。
            TitleRow.IsVisible = !flat;

            ToolStack.Orientation = flat ? Orientation.Horizontal : Orientation.Vertical;
            ToolStack.Spacing = flat ? 8 : 3;
            ToolStack.HorizontalAlignment = flat ? Avalonia.Layout.HorizontalAlignment.Center : Avalonia.Layout.HorizontalAlignment.Stretch;

            Sep.Margin = flat ? new Thickness(10, 4, 10, 4) : new Thickness(2, 3, 2, 3);

            FooterStack.Orientation = flat ? Orientation.Horizontal : Orientation.Vertical;
            FooterStack.Spacing = flat ? FooterFlatSpacingDip : 2;
            FooterStack.HorizontalAlignment = flat ? Avalonia.Layout.HorizontalAlignment.Center : Avalonia.Layout.HorizontalAlignment.Stretch;

            // 底部那排按钮是**逐颗**开关（「侧边布局」页底部那六个开关，key 见 SidebarFooterKeys）。
            // 关掉的那颗用 Collapsed —— StackPanel 不吃折叠子项，整排自己跟着收；一颗都不剩时连分隔线一起收。
            // 但**别靠 Visibility 反推高度**：尺寸那几处都有独立的"可见颗数"分支
            //    （<see cref="PlannedSize"/> / <see cref="ExpandedLimits"/> / <see cref="ApplyScrollLimit"/>），
            //    靠 Visibility 算会在"重排前先量尺寸"的顺序上算错。
            // 可见判定统一走 FooterButtonVisible：同时认 SidebarFooterHidden 与 SidebarQuickButtons
            // （设置页那几个开关写的是后者，以前只看前者 → 改了没反应，2026-12-06 修）。
            foreach (var (key, btn) in FooterItems())
                btn.IsVisible = FooterButtonVisible(key);

            var footerCount = VisibleFooterCount();
            FooterStack.IsVisible = footerCount > 0;
            Sep.IsVisible = footerCount > 0;

            // 排障用：底排到底显示了哪几颗（只在变化时记一条，别在拖动/重排时刷屏）。
            // 设置页「底部按钮」那排开关是否真的生效，看这条日志即可。
            var visibleKeys = string.Join(",", FooterItems().Where(i => i.Btn.IsVisible).Select(i => i.Key));
            if (visibleKeys != _lastFooterSignature)
            {
                _lastFooterSignature = visibleKeys;
                Core.AppLog.Debug("sidebar", $"底排按钮可见=[{visibleKeys}] 共{footerCount}颗");
            }

            // 贴上下边时为按钮留出宽度，避免堆叠
            foreach (var b in _toolButtons)
            {
                b.MinWidth = flat ? 64 : 0;
                b.MinHeight = flat ? 48 : 52;
                b.Padding = flat ? new Thickness(4, 6, 4, 6) : new Thickness(0, 8, 0, 8);

                // 快捷应用磁贴（Tag = pinapp:…）：横条时跟模块按钮一个体格，
                // 竖排时按模块按钮的同款尺寸走（磁贴内容自带图标 + 短名，同一套观感）。
                if (b.Tag is string t && t.StartsWith("pinapp:", StringComparison.Ordinal))
                {
                    b.MinWidth = flat ? 64 : 0;
                    b.MinHeight = flat ? 48 : 52;
                    b.Padding = flat ? new Thickness(4, 6, 4, 6) : new Thickness(0, 8, 0, 8);
                }
            }
            foreach (var (_, b) in FooterItems())
            {
                b.MinWidth = flat ? FooterFlatButtonWidthDip : 0;
                // 横条时矮一点，不然两行加起来超出面板高度，下面一排会被裁掉
                b.MinHeight = flat ? 32 : 44;
                b.Padding = flat ? new Thickness(6, 2, 6, 2) : new Thickness(8, 4, 8, 4);
                b.HorizontalContentAlignment = flat ? Avalonia.Layout.HorizontalAlignment.Center : Avalonia.Layout.HorizontalAlignment.Stretch;
            }

            ApplyFooterContent(flat);

            // 模块多了就让工具区自己滚动（贴上下边时改成左右滚）
            // WinUI 的 Vertical/HorizontalScrollMode（触摸平移开关）在 Avalonia 的 ScrollViewer
            //    上没有对应 API；滚动方向的启停已由下面两行 ScrollBarVisibility 完整控制，故降级丢弃。
            ToolsScroll.VerticalScrollBarVisibility = flat ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            ToolsScroll.HorizontalScrollBarVisibility = flat ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            ApplyScrollLimit();

            // ── 网格面板：顶条那四颗小键也按「侧边布局 → 侧边栏底部按钮」的开关逐颗显隐
            //    （两套展开样式共用同一份设置，免得"设置里关掉了、网格上还在"）。
            //    「打开应用」那颗没进来 —— 网格末尾固定补的「主页」格子干的就是同一件事。
            if (GridHideButton is not null) GridHideButton.IsVisible = FooterButtonVisible(SidebarFooterKeys.Hide);
            if (GridPinButton is not null) GridPinButton.IsVisible = FooterButtonVisible(SidebarFooterKeys.Pin);
            if (GridFoldButton is not null) GridFoldButton.IsVisible = FooterButtonVisible(SidebarFooterKeys.Fold);

            // 箭头 = "点了会往哪边收"：贴着哪条边就朝哪边收（网格顶条那颗同理）
            var dir = edge;
            var foldGlyph = dir switch
            {
                "left" => "\uE76C",      // 往左收
                "top" => "\uE70D",       // 往下收
                "bottom" => "\uE70E",    // 往上收
                _ => "\uE76B",           // 往右收
            };
            if (_foldIcon is not null) _foldIcon.Glyph = foldGlyph;
            if (_gridFoldIcon is not null) _gridFoldIcon.Glyph = foldGlyph;

            ApplyCornerRadius();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "侧栏排版", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 底下**五颗**按钮（收起 / 常驻 / 位置复原 / 隐藏 / 打开应用）的内容：
    /// 贴左右边是**竖条** → 图标在上、文字在下（跟工具块一个样式）；
    /// 贴上/下边是**横条**（面板只有 112 高）→ 左图标、右文字，竖排会被裁掉。
    /// 「打开应用」那颗是**图片图标**（软件自己的图标），走 SetFooterImageButton，别跟字形混。
    /// </summary>
    private void ApplyFooterContent(bool flat)
    {
        // 网格面板顶条那两颗的图标：XAML 里只把 FontIcon 当成 Content 摆着，这里把实例抓出来存住。
        //
        // 不能指望在 FontIcon 上写 x:Name 让字段自动赋值：Avalonia 的 x:Name 只往 XAML
        //    编译出来的那个同名字段里写，与手声明的 _gridFoldIcon / _gridPinIcon 不是同一个字段
        //    （CS0649：两个字段永远为 null，顶条的钉住状态、箭头方向不再跟着变）。
        //    所以照经典那套的路子 —— 从内容里取实例（经典那套是 SetFooterButton 的 out 参数）。
        _gridFoldIcon = GridFoldButton?.Content as FontIcon;
        _gridPinIcon = GridPinButton?.Content as FontIcon;

        SetFooterButton(FoldButton, "\uE76C", "收起", flat, out _foldIcon);
        SetFooterButton(PinButton, "\uE718", "常驻", flat, out _pinIcon);
        SetFooterButton(HideButton, "\uED1A", "隐藏", flat, out _);
        SetFooterImageButton(OpenAppButton, "打开应用", flat);
        UpdatePinVisual();
    }

    /// <summary>
    /// 底排那颗「打开应用」：版式跟 SetFooterButton 一模一样，只是把字形换成**软件自己的图标**
    /// （Assets\AppIcon-512.png，内嵌资源）。
    /// </summary>
    private static void SetFooterImageButton(Button b, string label, bool flat)
    {
        var text = new TextBlock
        {
            Text = label,
            FontSize = flat ? 11 : 10.5,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        var img = new Image
        {
            Source = AppIconImage(),
            Width = flat ? 14 : 17,
            Height = flat ? 14 : 17,
            Stretch = Stretch.Uniform,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };

        if (flat)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            row.Children.Add(img);
            row.Children.Add(text);
            b.Content = row;
        }
        else
        {
            text.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
            var col = new StackPanel { Spacing = 2 };
            col.Children.Add(img);
            col.Children.Add(text);
            b.Content = col;
        }
    }

    private static IImage? _appIconImage;

    /// <summary>软件自己的图标（内嵌 AppIcon-512.png，只解一次、缓存住）。解不开就返回 null（那颗按钮只剩文字，不会崩）。</summary>
    private static IImage? AppIconImage()
    {
        if (_appIconImage is not null) return _appIconImage;
        try
        {
            var path = EmbeddedAssets.ExtractToCache("AppIcon-512.png", "AppIcon-512.png");
            if (string.IsNullOrEmpty(path)) return null;
            // 移植说明：原版用 BitmapImage.DecodePixelWidth=64 省内存；Avalonia 的 Bitmap 没有
            //    解码尺寸选项，直接整张解（PNG 512² 解一次就缓存，代价可接受）。
            using var fs = System.IO.File.OpenRead(path);
            _appIconImage = new Bitmap(fs);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "解析应用图标", ex, Core.LogLevel.Debug);
        }
        return _appIconImage;
    }

    private static void SetFooterButton(Button b, string glyph, string label, bool flat, out FontIcon icon)
    {
        var text = new TextBlock
        {
            Text = label,
            FontSize = flat ? 11 : 10.5,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        icon = new FontIcon
        {
            Glyph = glyph,
            FontSize = flat ? 13 : 15,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };

        if (flat)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            row.Children.Add(icon);
            row.Children.Add(text);
            b.Content = row;
        }
        else
        {
            text.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
            var col = new StackPanel { Spacing = 2 };
            col.Children.Add(icon);
            col.Children.Add(text);
            b.Content = col;
        }
    }

    /// <summary>
    /// 底排五颗按钮 + 各自的设置 key（顺序 = 在侧边栏上的先后）。
    /// key 是**存档格式**的一部分（<see cref="SidebarFooterKeys"/>），别随手改字面量。
    /// </summary>
    private (string Key, Button Btn)[] FooterItems() => new (string, Button)[]
    {
        (SidebarFooterKeys.Fold, FoldButton),
        (SidebarFooterKeys.Pin, PinButton),
        (SidebarFooterKeys.Hide, HideButton),
        (SidebarFooterKeys.OpenApp, OpenAppButton),
    };

    /// <summary>
    /// 底排当前**可见**几颗（0~4）。
    ///
    /// <para>
    /// 尺寸处处用它，不要写死颗数：逐颗开关之后，少一颗面板就得少一截。
    /// </para>
    /// <para>
    /// ⚠️ 2026-12-06 修：以前按 <see cref="SidebarFooterKeys.All"/> 数（5 个，含没有对应按钮的
    /// <c>reset</c>），于是默认状态下算成 5 颗、实际只有 4 颗 —— 面板每次多留一颗按钮的高度。
    /// 现在只数**真实存在**的按钮（<see cref="FooterItems"/>）+ 同一套可见判定。
    /// </para>
    /// </summary>
    private int VisibleFooterCount()
        => FooterItems().Count(item => FooterButtonVisible(item.Key));

    /// <summary>
    /// 底排某一颗按钮该不该显示。
    ///
    /// <para>
    /// 2026-12-06 修：以前这里**只看** <c>SidebarFooterHidden</c>，而设置页里那几个
    /// 「底部按钮」开关写的是 <c>SidebarQuickButtons</c> —— 两套设置互不相通，
    /// 于是用户在设置里关掉一颗，竖排样式下面那颗照样在（「能改，但改不了」）。
    /// 现在两个都认：任一为"关"就不显示，两套设置谁写都生效。
    /// </para>
    /// <para>⚠️ <c>SidebarQuickButtons</c> 为空时按"全显示"处理 —— 老存档没这一项，别把底排整个弄没。</para>
    /// </summary>
    private static bool FooterButtonVisible(string key)
    {
        var hidden = App.Settings.Current.SidebarFooterHidden ?? Array.Empty<string>();
        if (hidden.Contains(key)) return false;

        var quick = (App.Settings.Current.SidebarQuickButtons ?? "")
            .Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim().ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);
        if (quick.Count == 0) return true;
        return quick.Contains(key);
    }
}
