using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// <see cref="ToolSidebarWindow"/> 的**工具网格**：把模块摆成格子、分页、翻页动画。
///
/// <para>
/// 从 4480 行主文件拆出的第四块（2026-12-11）。这一块的核心设计决定是
/// **格子只建一次、复用到翻页**（见 <c>BuildGridButtons</c> 的注释）：
/// 每页重建 Button 会打断按住型模块（放大镜）的指针捕获、以及悬停/回弹动画，
/// 表现为「按住拖到一半突然断了」。
/// </para>
/// <para>
/// ⚠️ 翻页有 epoch 机制（<c>_gridFadeEpoch</c>）：淡出过程中又翻页 / 收起 / 换样式，
/// 旧回调必须自己作废，否则会把已经过期的目标页盖上来。改这里时别把 epoch 判断删了。
/// </para>
public sealed partial class ToolSidebarWindow
{
    private void BuildGridButtons()
    {
        _gridCells.Clear();
        _gridPage = 0;

        foreach (var id in App.Settings.Current.SidebarModuleIds ?? Array.Empty<string>())
        {
            var m = SidebarModules.Find(id);
            if (m is null) continue;                       // 老设置里留下的已删模块：跳过，不崩
            if (m.Kind == SidebarModuleKinds.Pinned)
            {
                // 快捷应用：模块位不进格子，换成应用磁贴（图标走 AppIconService，与竖排同口径）
                var (_, apps) = TakePinned();
                foreach (var app in apps)
                    _gridCells.Add(CreatePinnedGridCell(app));
                continue;
            }
            _gridCells.Add(CreateGridCell(m.Id, m.Glyph, SidebarModule.LabelOf(m), m.Note ?? m.Name, m));
        }

        // 固定补两颗（放最后 —— 翻到最后一页总能找到）
        _gridCells.Add(CreateGridCell(GridHomeId, "\uE80F", "主页", "打开应用主界面（主窗口在托盘里或最小化时，点它叫出来）", null));
        _gridCells.Add(CreateGridCell(GridSettingsId, "\uE713", "设置", "打开应用设置页", null));
    }

    /// <summary>建一颗网格格子。<paramref name="m"/> 为 null = 固定补的那两颗（主页 / 设置）。</summary>
    private Control CreateGridCell(string id, string glyph, string shortName, string tip, SidebarModule? m)
    {
        var cell = GridCellDip;
        var content = new StackPanel { Spacing = 3 };
        content.Children.Add(new FontIcon
        {
            Glyph = glyph,
            FontSize = GridIconFontSize(cell),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
        });
        content.Children.Add(new TextBlock
        {
            Text = shortName,
            FontSize = GridLabelFontSize(cell),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
        });

        var btn = new Button
        {
            Tag = id,
            MinWidth = cell,
            MinHeight = cell,
            Padding = new Thickness(2, 6, 2, 6),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Content = content
        };
        ToolTip.SetTip(btn, tip);

        if (m is not null && m.Kind == SidebarModuleKinds.Action && TeachingActions.IsHold(m.Id))
        {
            // 按住型（放大镜）：跟经典竖排那套一模一样 —— 按下开始、松手结束，
            // 按住期间压住自动收起，免得面板被收走把指针捕获也一起断掉。
            var holdId = m.Id;
            btn.AddHandler(InputElement.PointerPressedEvent,
                new EventHandler<PointerPressedEventArgs>((_, _) =>
                {
                    SuppressAutoCollapse = true;
                    TeachingActions.Begin(holdId);
                }), RoutingStrategies.Bubble, true);
            btn.AddHandler(InputElement.PointerReleasedEvent,
                new EventHandler<PointerReleasedEventArgs>((_, _) => EndHold(holdId)), RoutingStrategies.Bubble, true);
            btn.AddHandler(InputElement.PointerCaptureLostEvent,
                new EventHandler<PointerCaptureLostEventArgs>((_, _) => EndHold(holdId)), RoutingStrategies.Bubble, true);
        }
        else
        {
            btn.Click += GridCell_Click;
        }

        return btn;
    }

    /// <summary>
    /// 网格样式里的快捷应用格子：与 <see cref="CreateGridCell"/> 同款尺寸/字号，
    /// 图标换应用真图标（AppIconService），点击转 <see cref="PinnedApp_Click"/>。
    /// </summary>
    private Control CreatePinnedGridCell(PinnedApp app)
    {
        var cell = GridCellDip;
        var iconHost = new Grid
        {
            Width = Math.Round(cell * 22.0 / GridCellDefaultDip, 1) + 4,
            Height = Math.Round(cell * 22.0 / GridCellDefaultDip, 1) + 4,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
        };
        var glyph = new FontIcon
        {
            Glyph = "\uE731",
            FontSize = GridIconFontSize(cell),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        var image = new Image
        {
            Width = Math.Round(cell * 16.0 / GridCellDefaultDip, 1),
            Height = Math.Round(cell * 16.0 / GridCellDefaultDip, 1),
            Stretch = Stretch.Uniform,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            IsVisible = false,
        };
        iconHost.Children.Add(glyph);
        iconHost.Children.Add(image);
        LoadPinnedIcon(image, glyph, app.Path);

        var content = new StackPanel { Spacing = 3 };
        content.Children.Add(iconHost);
        content.Children.Add(new TextBlock
        {
            Text = PinnedAppLauncher.DisplayName(app),
            FontSize = GridLabelFontSize(cell),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = cell - 8,
        });

        var btn = new Button
        {
            Tag = $"pinapp:{app.Id}",
            MinWidth = cell,
            MinHeight = cell,
            Padding = new Thickness(2, 6, 2, 6),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Content = content,
        };
        // 网格格子统一走 GridCell_Click：那边有横滑手势的收尾判定，直接挂 PinnedApp_Click
        // 会在滑动结束时误当点击触发（见 GridCell_Click 注释）。
        btn.Click += GridCell_Click;
        return btn;
    }

    // 格子里图标与短名的字号都按边长等比缩放：60 dip 时是 22 / 10.5（老观感），
    // 调大调小两边一起走，不会出现"格子变大、字还那么小"的空洞感。
    private static double GridIconFontSize(int cell) => Math.Round(cell * 22.0 / GridCellDefaultDip, 1);

    private static double GridLabelFontSize(int cell) => Math.Round(cell * 10.5 / GridCellDefaultDip, 1);

    /// <summary>
    /// 「网格图标大小」改了：把**已经建好**的格子就地改尺寸与字号，然后重新量一遍面板。
    ///
    /// <para>
    /// ⚠️ 不重建格子（不走 <see cref="BuildGridButtons"/>）：滑杆是拖动时连续触发的，
    /// 重建会拆掉按钮、断掉悬停动画与按住型（放大镜）的指针捕获，拖动过程中一路闪。
    /// </para>
    /// </summary>
    public static void ApplyGridCellSize()
    {
        foreach (var w in _pool.Values)
        {
            try
            {
                w.RefreshGridCellSize();
                w.SnapToSetting();                        // 尺寸变了要重新量 + 重新贴边
            }
            catch (Exception __ex) { AppLog.Catch("ui", "侧栏网格", __ex, LogLevel.Debug); }
        }
    }

    /// <summary>把现有格子的边长 / 字号刷成当前设置值（见 <see cref="ApplyGridCellSize"/>）。</summary>
    private void RefreshGridCellSize()
    {
        var cell = GridCellDip;
        var iconSize = GridIconFontSize(cell);
        var labelSize = GridLabelFontSize(cell);

        foreach (var control in _gridCells)
        {
            if (control is not Button btn) continue;
            btn.MinWidth = cell;
            btn.MinHeight = cell;

            if (btn.Content is not StackPanel sp) continue;
            if (sp.Children.Count > 0 && sp.Children[0] is FontIcon icon) icon.FontSize = iconSize;
            if (sp.Children.Count > 1 && sp.Children[1] is TextBlock label) label.FontSize = labelSize;
        }

        // 网格高度是按边长算死的（见 RenderGridPage）：尺寸变了这里也得跟着改，
        // 否则行高还是老值，格子会被拉扁或被裁。
        try { RenderGridPageNow(); } catch (Exception __ex) { AppLog.Catch("ui", "侧栏网格", __ex, LogLevel.Debug); }
    }

    /// <summary>网格里那两颗固定格子（主页 / 设置）的动作；其余格子转给经典那套 <see cref="Tool_Click"/>。</summary>
    private void GridCell_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string id) return;

        // 这一下是横滑手势的收尾，不是点格子：Button 的 Click 先于 ToolGrid 的抬手处理器触发，
        // 所以这里看到的 _gridSwiping 还是滑动时置上的标记（见 ToolGrid_PointerMoved）。
        if (_gridSwiping) return;

        try
        {
            if (id == GridHomeId)
            {
                // 「主页」＝底排那颗「打开应用」的等价物，所以同样**不收起**边条
                App.MainWindow?.ShowFromTray();
                return;
            }

            if (id == GridSettingsId)
            {
                // 「设置」＝跳主窗口的某一页，跟模块里 kind=page 的一样：先把边条收了，别挡着主窗口
                Collapse();
                App.MainWindow?.ShowFromTray();
                App.MainWindow?.Shell.NavigateTo("settings");
                return;
            }

            // 快捷应用磁贴（Tag = pinapp:{应用Id}）：不进模块表，直接转磁贴那套点击逻辑
            if (id.StartsWith("pinapp:", StringComparison.Ordinal))
            {
                PinnedApp_Click(sender, e);
                return;
            }

            Tool_Click(sender, e);                          // 模块：跟竖排共用同一套点击逻辑
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格格子打开", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 把当前页的格子摆进 <c>ToolGrid</c>，并按页数显隐 / 重建分页点。
    ///
    /// <para>
    /// 列数会随"贴哪条边"变（左右 4 列 / 上下 8 列），所以每次都重设行列定义；
    ///    格子本身**不重建**，只是从上一个父容器里搬过来（<c>Children.Clear()</c> 会先摘干净）。
    /// </para>
    /// </summary>
    private void RenderGridPage()
    {
        try
        {
            var cols = GridCols;
            var rows = GridRows;
            var per = cols * rows;
            var pages = GridPages;
            if (_gridPage >= pages) _gridPage = 0;           // 模块变少了：这一页已经不存在

            ToolGrid.Children.Clear();
            ToolGrid.ColumnDefinitions.Clear();
            ToolGrid.RowDefinitions.Clear();
            for (var c = 0; c < cols; c++)
                ToolGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var r = 0; r < rows; r++)
                ToolGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // 锁死网格区高度：外层 GridPanel 是竖排 StackPanel，ToolGrid 的期望高取自当前页
            // 格子数 —— 翻到格子少的一页 Star 行塌下去，底下的分页点 / QuickBar 会整体上移。
            // 按行数算死高度，翻页时快捷设置行位置纹丝不动。
            ToolGrid.Height = rows * GridCellDip + (rows - 1) * GridGapDip;

            for (var i = 0; i < per; i++)
            {
                var idx = _gridPage * per + i;
                if (idx >= _gridCells.Count) break;
                var cell = _gridCells[idx];
                Grid.SetRow(cell, i / cols);
                Grid.SetColumn(cell, i % cols);
                ToolGrid.Children.Add(cell);
            }

            BuildPagerDots(pages);

            // 分页行（◀ 点 ▶）：多页才露面（单页没有可翻的东西）
            var showPager = pages > 1;
            PagerRow.IsVisible = showPager;
            GridPrevPage.IsVisible = showPager;
            GridNextPage.IsVisible = showPager;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格翻页", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 「立刻换页、不走过渡」的入口：主题变更、换展开样式这类**重新渲染**用它。
    /// 与 <see cref="GoToPage"/> 的区别只在动画 —— 顺带把可能停在半路的透明度归 1。
    /// </summary>
    private void RenderGridPageNow()
    {
        CancelGridFade();
        RenderGridPage();
    }

    /// <summary>
    /// 把 <c>ToolGrid</c> 的透明度从当前值过渡到 <paramref name="to"/>（翻页淡出 / 淡入共用）。
    ///
    /// <para>
    /// 与 <see cref="FadePanelOpacity"/> 同一套写法（16ms 按帧、线性），但用**独立**计时器：
    /// 面板自身的展开 / 收起淡入淡出可能同时在跑，共用一个计时器会互相掐断。
    /// </para>
    /// </summary>
    private void FadeGridTo(double to, double ms, Action? done = null)
    {
        try
        {
            StopGridFade();
            var from = ToolGrid.Opacity;
            if (ms <= 0 || Math.Abs(to - from) < 0.001)
            {
                ToolGrid.Opacity = to;
                done?.Invoke();
                return;
            }

            var sw = Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            timer.Tick += (_, _) =>
            {
                var t = Math.Clamp(sw.Elapsed.TotalMilliseconds / ms, 0, 1);
                ToolGrid.Opacity = from + (to - from) * t;
                if (t >= 1)
                {
                    ToolGrid.Opacity = to;
                    StopGridFade();
                    done?.Invoke();
                }
            };
            _gridFadeTimer = timer;
            timer.Start();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格透明度过渡", ex, Core.LogLevel.Debug);
            ToolGrid.Opacity = to;
            done?.Invoke();
        }
    }

    private void StopGridFade()
    {
        _gridFadeTimer?.Stop();
        _gridFadeTimer = null;
    }

    /// <summary>
    /// 取消进行中的翻页过渡，并把网格恢复到不透明。
    ///
    /// <para>
    /// 收起面板、换展开样式、主题变更这类"重新渲染"的场合必须调：否则透明度停在半路，
    /// 下次展开整块网格是半透明的，看起来像坏了。
    /// </para>
    /// </summary>
    private void CancelGridFade()
    {
        _gridFadeEpoch++;                                  // 作废已经排上的那一段收尾
        _gridFadeTarget = -1;
        _gridFadingOut = false;
        StopGridFade();
        try { ToolGrid.Opacity = 1; } catch (Exception __ex) { AppLog.Catch("ui", "侧栏网格", __ex, LogLevel.Debug); }
    }

    /// <summary>
    /// 分页点。一页放得下就整行收掉（面板也跟着矮一截，见 <see cref="GridPanelDip"/>）。
    /// 圆点外面包一层 Button 当触摸靶（8dip 的点在触屏上点不中）。
    /// </summary>
    private void BuildPagerDots(int pages)
    {
        PagerRow.IsVisible = pages > 1;
        PagerDots.Children.Clear();
        if (pages <= 1) return;

        var dark = Root.ActualThemeVariant == ThemeVariant.Dark;
        var idle = new SolidColorBrush(dark ? Color.FromRgb(0x8A, 0x8A, 0x8A) : Color.FromRgb(0x60, 0x60, 0x60));
        var accent = new SolidColorBrush(AccentColor());

        for (var p = 0; p < pages; p++)
        {
            var me = p;
            var dot = new Border
            {
                Width = 8,
                Height = 8,
                CornerRadius = new CornerRadius(4),
                Opacity = p == _gridPage ? 1.0 : 0.35,
                Background = p == _gridPage ? accent : idle,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            var hit = new Button
            {
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(7, 9),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = dot
            };
            // Avalonia 的 ToolTip 是**附加属性**，C# 里只能用 SetTip 写，不能塞进对象初始化器
            ToolTip.SetTip(hit, "第 " + (p + 1) + " / " + pages + " 页");
            hit.Click += (_, _) => GoToPage(me);
            PagerDots.Children.Add(hit);
        }
    }

    /// <summary>网格上滚滚轮翻页（触屏直接点分页点）。</summary>
    private void GridPanel_Wheel(object? sender, PointerWheelEventArgs e)
    {
        try
        {
            if (!UseGridStyle || GridPages <= 1) return;
            var next = _gridPage + (e.Delta.Y < 0 ? 1 : -1);
            if (next < 0) next = GridPages - 1;
            if (next >= GridPages) next = 0;
            if (next == _gridPage) return;
            e.Handled = true;
            GoToPage(next);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格滚轮翻页", ex, Core.LogLevel.Debug);
        }
    }

    // ── 网格换页：两侧半透明小箭头 + 触屏左右滑动 ──

    /// <summary>翻一页（dir = +1 下一页 / -1 上一页，循环）。滚轮、箭头、触屏滑动共用这一个入口。</summary>
    private void FlipPage(int dir)
    {
        if (GridPages <= 1) return;
        var next = (_gridPage + dir) % GridPages;
        if (next < 0) next += GridPages;
        if (next == _gridPage) return;
        GoToPage(next);
    }

    /// <summary>
    /// 跳到指定页 —— 箭头、分页点、滚轮、触屏滑动都走这一个入口（<see cref="FlipPage"/> 也一样）。
    ///
    /// <para>
    /// 过渡是「当前页淡出 → 换内容 → 新页淡入」（<see cref="GridFadeOutMs"/> + <see cref="GridFadeInMs"/>）。
    /// 为什么不做交叉淡化：格子是**复用**的 —— <c>_gridCells</c> 里的 Button 只是搬进搬出 <c>ToolGrid</c>，
    /// 同一颗按钮不可能同时挂在两层上，所以没有"新旧两页并存"的那一帧。
    /// </para>
    ///
    /// <para>
    /// 淡出期间又来一次请求（连滚、连点下一页）：只改 <see cref="_gridFadeTarget"/>，不重启动画 ——
    /// 否则每次请求都重新淡出一遍，Opacity 会在 1 和 0 之间来回抖。
    /// </para>
    /// </summary>
    private void GoToPage(int page)
    {
        if (page < 0 || page >= GridPages || page == _gridPage) return;

        if (_gridFadingOut && _gridFadeTimer is not null)  // 淡出中：记下目标，由这一段收尾时接上
        {
            _gridFadeTarget = page;
            return;
        }

        StopGridFade();                                   // 淡入中又来一次：掐掉剩下的淡入，重新走一轮
        _gridFadingOut = true;
        _gridFadeTarget = page;
        var epoch = ++_gridFadeEpoch;

        FadeGridTo(0, GridFadeOutMs, () =>
        {
            if (epoch != _gridFadeEpoch) return;           // 被收起 / 换样式 / 新一轮翻页作废
            _gridFadingOut = false;

            var target = _gridFadeTarget;
            _gridFadeTarget = -1;
            if (target >= 0 && target < GridPages && target != _gridPage)
            {
                _gridPage = target;
                RenderGridPage();
                Touch();
                Log($"网格翻页｜页={_gridPage + 1}/{GridPages}");
            }
            FadeGridTo(1, GridFadeInMs);
        });
    }

    private void GridPrevPage_Click(object? sender, RoutedEventArgs e) => FlipPage(-1);
    private void GridNextPage_Click(object? sender, RoutedEventArgs e) => FlipPage(1);
}
