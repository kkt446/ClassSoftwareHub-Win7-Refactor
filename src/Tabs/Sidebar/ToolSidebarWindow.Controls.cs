// ToolSidebarWindow 拆分：快捷栏、网格快捷按钮、工具/固定应用按钮构建，喵。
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
    /// <summary>
    /// 网格样式底部那行快捷按钮：按设置 <c>SidebarQuickButtons</c> 动态生成。
    /// 2026-11-29（用户：下面这排也要能自定义）：原来是写死的四颗，现在顺序/数量都能改。
    /// </summary>
    private void BuildQuickBar()
    {
        try
        {
            if (QuickGrid is null || QuickBar is null) return;

            var ids = (App.Settings.Current.SidebarQuickButtons ?? "")
                .Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim().ToLowerInvariant())
                .Where(x => x.Length > 0)
                .Distinct()          // 老存档里可能有重复项（写入端以前没去重），这里再兜一道
                .ToList();

            QuickGrid.Children.Clear();
            QuickGrid.ColumnDefinitions.Clear();

            if (ids.Count == 0)
            {
                QuickBar.IsVisible = false;
                return;
            }

            QuickBar.IsVisible = true;
            for (var i = 0; i < ids.Count; i++)
                QuickGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));

            for (var i = 0; i < ids.Count; i++)
            {
                var (glyph, text, handler) = QuickButtonSpec(ids[i]);
                if (handler is null) continue;

                var icon = new FontIcon { Glyph = glyph, FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center };
                if (ids[i] == "pin") _quickPinIcon = icon;

                var btn = new Button
                {
                    MinWidth = 0,
                    MinHeight = 46,
                    Padding = new Thickness(2, 4),
                    Margin = new Thickness(2, 0),
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    Content = new StackPanel
                    {
                        Spacing = 2,
                        Children =
                        {
                            icon,
                            new TextBlock { Text = text, FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center },
                        },
                    },
                };
                ToolTip.SetTip(btn, text);
                btn.Tag = ids[i];                 // 模块类按钮靠 Tag 走 Tool_Click
                btn.Click += handler;

                Grid.SetColumn(btn, i);
                QuickGrid.Children.Add(btn);
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "生成快捷按钮行", ex, Core.LogLevel.Debug);
        }
    }

    private FontIcon? _quickPinIcon;

    private (string Glyph, string Text, EventHandler<RoutedEventArgs>? Handler) QuickButtonSpec(string id)
    {
        // 2026-11-29（用户：快捷按钮要能加所有组件）：先按侧栏模块表查，查到就用模块自己的图标/名字，
        // 点击等同点侧栏里那一颗（见 InvokeModule）。
        var m = SidebarModules.Find(id);
        if (m is not null)
        {
            var module = m;
            return (module.Glyph, SidebarModule.LabelOf(module), (s2, e) => Tool_Click(s2, e));
        }
        return id switch
        {
            "fold" => ("\uE76B", "收起", (_, e) => Collapse_Click(this, e)),
            "pin" => ("\uE718", "常驻", (_, e) => Pin_Click(this, e)),
            "hide" => ("\uED1A", "隐藏", (_, e) => Hide_Click(this, e)),
            "openapp" => ("\uE80F", "打开应用", (_, e) => QuickOpenApp_Click(this, e)),
            "shutdown" => ("\uE7E8", "关机", (_, e) => QuickShutdown_Click(this, e)),
            "lock" => ("\uE72E", "锁定", (_, e) => QuickLock_Click(this, e)),
            "restart" => ("\uE72C", "重启", (_, e) => QuickRestart_Click(this, e)),
            _ => ("", "", null),
        };
    }


    // ── 网格样式：拉左边缘改列数（2026-11-29）──────────────────────
    // 侧栏贴右边时，左边那条缝就是"多宽"，宽度换算成列数即时生效，
    // 拖的过程中就能看到格子数量变化（松手不用再做别的）。

    private bool _gridColDrag;
    private const double GridColDragEdgeDip = 12;

    private void GridPanel_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        try
        {
            if (!UseGridStyle) return;
            var p = e.GetPosition(this);              // 窗口坐标
            var left = GridPanel.Bounds.X - 4;         // 面板左缘（窗口坐标）
            if (p.X > left + GridColDragEdgeDip) return;

            _gridColDrag = true;
            e.Pointer.Capture(GridPanel);
            e.Handled = true;
        }
        catch { }
    }

    private void GridPanel_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_gridColDrag) return;
        try
        {
            var p = e.GetPosition(this);
            var widthDip = Math.Max(80, Bounds.Width - p.X);      // 从指针到窗口右缘 = 想要的面板宽
            var cell = GridCellDip;
            var target = (int)Math.Round((widthDip - 16) / cell);
            target = Math.Clamp(target, 2, 6);

            if (target != App.Settings.Current.SidebarGridColumns)
            {
                App.Settings.Current.SidebarGridColumns = target;
                App.Settings.Save();
                ApplySize();
                RenderGridPageNow();
                Core.AppLog.Info("sidebar", "拖拽改列数｜列=" + target + "｜宽=" + (int)widthDip + "dip");
            }
            e.Handled = true;
        }
        catch { }
    }

    private void GridPanel_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_gridColDrag) return;
        _gridColDrag = false;
        try { e.Pointer.Capture(null); ApplySize(); MoveToEdge(); ApplyCornerRadius(); } catch { }
    }

    private void SyncStyleViews()
    {
        try
        {
            var grid = UseGridStyle;

            GridPanel.IsVisible = grid;
            ExpandedStack.IsVisible = !grid;

            if (grid) RenderGridPageNow();
            UpdateStyleToggleIcon();
            BuildQuickBar();   // 快捷行按设置重建（原来只在改长度时才建，导致一开始是空条）

            // 收起样式的内芯：只有「圆角抓手」画那截 5×48，细竖线保持光溜溜（见 ApplyCollapsedGrip）。
            ApplyCollapsedGrip();
            ApplyCornerRadius();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "切换样式", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 收起态的内芯小条（上游原版那个「圆角抓手」）：标准档 5×48 dip、紧凑档 4×34，
    /// 圆角 3、透明度 0.6，竖条时竖着、横条时横着。窗口尺寸仍由
    /// <see cref="CollapsedDipW"/> / <see cref="CollapsedDipH"/> 决定，这里只摆内芯、按样式决定显不显。
    /// 只在 grip 样式画内芯，line 样式保持无内芯（细竖线的既定外观）。
    /// </summary>
    private void ApplyCollapsedGrip()
    {
        try
        {
            // 尺寸照抄上游：标准档 5×48，紧凑档 4×34
            var flat = IsFlat;
            var gripLong = CompactCollapsed ? 34 : 48;
            var gripStub = CompactCollapsed ? 4 : 5;
            GripStack.Orientation = flat ? Orientation.Horizontal : Orientation.Vertical;
            Grip.Width = flat ? gripLong : gripStub;
            Grip.Height = flat ? gripStub : gripLong;
            GripStack.IsVisible = !UseLineCollapsed;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "摆放收起抓手", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 窗口圆角不能超过**半宽**：收起成细竖线后窗口只有 6dip 宽，
    /// 还按 XAML 里写死的 8 裁，GDI 区域就会把两端裁成尖的（椭圆比矩形宽）。
    /// 展开态一律用默认 8，别跟着网格面板的尺寸缩。
    /// </summary>
    private void ApplyCornerRadius()
    {
        try
        {
            double minDip;
            if (_expanded)
            {
                minDip = UseGridStyle
                    ? Math.Min(GridPanelDip().W, GridPanelDip().H)
                    : Math.Min(ExpandedThicknessDip, PanelLengthDip);
            }
            else
            {
                minDip = Math.Min(CollapsedDipW, CollapsedDipH);
            }

            var r = Math.Min(RoundedCorners.DefaultCornerRadiusDip, Math.Max(1, minDip / 2.0));
            Panel.CornerRadius = new CornerRadius(r);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "计算侧栏圆角", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 按 AppSettings.SidebarModuleIds（= 「侧边布局」页里勾选+排序的结果）生成工具按钮。
    /// 清单里认不出来的 id（老设置里存了后来删掉的模块）直接跳过，不会崩。
    /// </summary>
    private void BuildToolButtons()
    {
        ToolStack.Children.Clear();
        _toolButtons.Clear();

        // 快捷应用（自上游 dv1.2.4-insider1.4 移植）：模块单独取出，渲染成应用磁贴而不是模块按钮
        //（磁贴插在工具按钮前面 —— 上游也是把 pinned 拆出主按钮流）。
        var (pinnedModule, pinnedApps) = TakePinned();
        var pinnedUsed = pinnedModule is not null && pinnedApps.Count > 0
            ? AddPinnedTiles(pinnedApps) : 0;

        foreach (var id in App.Settings.Current.SidebarModuleIds ?? Array.Empty<string>())
        {
            var m = SidebarModules.Find(id);
            if (m is null) continue;
            if (m.Kind == SidebarModuleKinds.Pinned) continue;   // 已按应用磁贴渲染，跳过模块位本身

            var content = new StackPanel { Spacing = 3 };
            content.Children.Add(new FontIcon
            {
                Glyph = m.Glyph,
                // 紧凑档（SidebarExpandedDensity = compact）图标按 CompactScale 缩一点；
                // 按钮本身的最小尺寸（MinHeight 52）不跟着缩 —— 细条上的键必须点得中。
                FontSize = CompactBody ? 20 * CompactScale : 20,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
            });
            content.Children.Add(new TextBlock
            {
                Text = SidebarModule.LabelOf(m),
                FontSize = CompactBody ? 11 * CompactScale : 11,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
            });

            var btn = new Button
            {
                Tag = m.Id,
                MinWidth = 0,
                MinHeight = 52,
                Padding = new Thickness(0, 8, 0, 8),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                Content = content
            };
            // **故意不给模块按钮挂 ToolTip**：展开面板上本来就显示模块名，tooltip 纯冗余；
            //    且 tooltip 是 Popup，弹出后按下去那一下会被 Popup 的轻 dismiss 吃掉，
            //    表现为「按钮点第一次没反应需要点第二次」。模块按钮是高频点击件，
            //    宁可没有提示也不能丢点击。

            if (m.Kind == SidebarModuleKinds.Action && TeachingActions.IsHold(m.Id))
            {
                // 按住型（放大镜）：按下开始 → 松手结束。按住期间别让侧边栏自动收起，
                // 否则按钮被一起收走、指针捕获也会断，放大镜就"按两下才亮"了。
                var holdId = m.Id;
                // handledEventsToo: true —— Button 内部会把 PointerPressed 标成 handled
                //（WinUI 的 UIElement 路由事件 → Avalonia 挂在控件实例上：control.AddHandler(event, handler, route, handledEventsToo)）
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
                btn.Click += Tool_Click;
            }

            ToolStack.Children.Add(btn);
            _toolButtons.Add(btn);
        }

        // 一个模块都没选：面板里给一句说明，别让用户以为坏了
        // （快捷应用磁贴也算内容：只添加了应用、没勾任何模块时不再弹这句）
        if (_toolButtons.Count == 0 && pinnedUsed == 0)
        {
            ToolStack.Children.Add(new TextBlock
            {
                Text = "还没选模块\n去「侧边布局」挑几个",
                FontSize = 11,
                Opacity = 0.7,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                Margin = new Thickness(2, 6, 2, 6)
            });
        }
    }

    // ── 快捷应用磁贴（自上游 dv1.2.4-insider1.4 移植）──────────────────────

    /// <summary>
    /// 把应用铺成磁贴，插在工具按钮前面；返回铺下的颗数（给「还没选模块」提示做判断）。
    ///
    /// <para>
    /// 与上游的差别（取舍）：上游把快捷应用拆成独立栏（SoftwarePane，按
    /// <c>SidebarPinnedPosition</c> 摆左列 / 上方 / 横条三段）；本地侧边栏是单列 / 横排的
    /// 自绘按钮流（<c>ToolsScroll &gt; ToolStack</c>），没有那个三栏结构，
    ///    新增该设置还牵扯设置页，超出本次移植范围 —— 故磁贴直接进本地已有的按钮流，
    ///    外观与模块按钮同款（图标 + 短名，尺寸/间距随贴边自动跟，见 ApplyEdgeLayout 对
    ///    <see cref="_toolButtons"/> 的统一处理）。
    /// </para>
    ///
    /// <para>
    /// 图标走 <see cref="AppIconService.Get"/>（shell 取图标，带缓存），⛔ 别用文件缩略图：
    /// 开始菜单的 .lnk 用缩略图接口取不到，只剩通用字形（上游同一条踩坑结论）。
    /// </para>
    /// </summary>
    private int AddPinnedTiles(List<PinnedApp> apps)
    {
        foreach (var app in apps)
        {
            var btn = BuildPinnedTile(app);
            ToolStack.Children.Add(btn);
            _toolButtons.Add(btn);
        }

        return apps.Count;
    }

    /// <summary>一颗应用磁贴：图标（取不到退回 E731 字形）+ 显示名。单击启动，右键「打开 / 移除」。</summary>
    private Button BuildPinnedTile(PinnedApp app)
    {
        // 图标宿主：字形垫底、取到真图标就盖上（与上游 BuildSoftwareTile / AddPinnedButton 同思路）
        var iconHost = new Grid
        {
            Width = CompactBody ? 20 * CompactScale + 4 : 24,
            Height = CompactBody ? 20 * CompactScale + 4 : 24,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
        };
        var glyph = new FontIcon
        {
            Glyph = "\uE731",
            FontSize = CompactBody ? 20 * CompactScale : 20,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        var image = new Image
        {
            Width = CompactBody ? 16 * CompactScale : 16,
            Height = CompactBody ? 16 * CompactScale : 16,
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
            FontSize = CompactBody ? 11 * CompactScale : 11,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var btn = new Button
        {
            Tag = $"pinapp:{app.Id}",
            MinWidth = 0,
            MinHeight = 52,
            Padding = new Thickness(0, 8, 0, 8),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Content = content,
        };
        // 与模块按钮同一条结论：不给磁贴挂 ToolTip（Popup 会吃掉点击，见 BuildToolButtons 注释）。

        btn.Click += PinnedApp_Click;

        // 右键菜单：打开 / 移除（菜单项照上游；本仓库 MenuFlyout+MenuItem 的写法见 UninstallPage.ShowAppMenu）
        var openItem = new MenuItem { Header = "打开", Tag = $"pinapp:{app.Id}" };
        openItem.Click += PinnedApp_Click;
        var removeItem = new MenuItem { Header = "移除", Tag = $"pinapp:{app.Id}" };
        removeItem.Click += PinnedApp_Remove_Click;
        var flyout = new MenuFlyout();
        flyout.Items.Add(openItem);
        flyout.Items.Add(removeItem);
        btn.ContextFlyout = flyout;

        return btn;
    }

    /// <summary>
    /// 快捷应用的图标。走 shell 取图标而不是文件缩略图 ——
    /// 开始菜单里的 .lnk 用缩略图接口多半取不到，只剩一个通用字形（上游同款结论）。
    /// </summary>
    private static void LoadPinnedIcon(Image image, FontIcon fallback, string path)
    {
        try
        {
            var source = AppIconService.Get(path);
            if (source is null) return;

            image.Source = source;
            image.IsVisible = true;
            fallback.IsVisible = false;
        }
        catch
        {
            // 取不到就留着字形垫底，不提示
        }
    }

    private void PinnedApp_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control element || element.Tag is not string tag) return;
        if (!tag.StartsWith("pinapp:", StringComparison.Ordinal)) return;

        var app = PinnedAppLauncher.FindById(tag["pinapp:".Length..]);
        if (app is null) return;

        if (PinnedAppLauncher.Launch(app) is { } error)
        {
            // 启动失败：本地没有上游的 ShowPinnedError 弹层分支，借用「要先问一句」那套
            // 原生 Flyout 当提示通道（不弹确认、只给「知道了」）。
            ShowPinnedError(element as Button, error);
            return;
        }

        Collapse();                                        // 成功启动才收起边条，别挡住刚开的程序
    }

    private void PinnedApp_Remove_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control element || element.Tag is not string tag) return;
        if (!tag.StartsWith("pinapp:", StringComparison.Ordinal)) return;
        if (!PinnedAppLauncher.RemoveById(tag["pinapp:".Length..])) return;

        // 清单变了：重建磁贴 + 重新量尺寸（与模块清单变更同一条路）
        RebuildModules();
    }

    /// <summary>磁贴启动失败的提示：借确认 Flyout 的皮，只给「知道了」，不摆红键。</summary>
    private void ShowPinnedError(Button? anchor, string message)
    {
        SuppressAutoCollapse = true;
        ShowConfirmFlyout(anchor, "快捷应用", message, "知道了", () => { },
            onClosed: () => { SuppressAutoCollapse = false; }, dangerStyle: false);
    }

    // ── 展开样式的第二套：图标网格 ──────────────────────────

    /// <summary>网格里固定补的两颗格子的 id（**不是模块 id**，只活在内存里，不进设置存档）。</summary>
    private const string GridHomeId = "__home";
    private const string GridSettingsId = "__settings";

    /// <summary>
    /// 「展开样式 = 图标网格」那一套的格子：**同一份模块清单**（用户在「侧边布局」勾的那些），
    /// 末尾固定补「主页」「设置」两颗 —— 跟参考图里的 主页 / 设置 对应。
    ///
    /// <para>
    /// 这里只把格子建出来放进 <see cref="_gridCells"/>；摆到 <c>ToolGrid</c> 上、翻页都归
    ///    <see cref="RenderGridPage"/> 管。为什么不每页重建 Button：重建会把按住型模块（放大镜）
    ///    的指针捕获、以及按钮的悬停/回弹动画全部弄断。
    /// </para>
    /// </summary>

    // ── 触屏滑动翻页 ──
    //
    //  做法：**完全不抢指针**。不把指针从格子的 Button 上抢走 ——
    //  在 Win7 上无边框浮窗自己做的指针捕获会立刻丢（PointerCaptureLost），
    //  捕获一丢状态就被清空，抬手时的位移算不出来，表现为"滑了没反应"。
    //  格子 Button 自己捕获指针时，移动/抬手事件照样会从
    //  Button 沿视觉树冒泡到 Root（挂的是 handledEventsToo=true，见构造区），位移一直能算；
    //  唯一要解决的是"滑完抬手，Button 还会照常算一次点击" —— 用 _gridSwiping 标记：
    //  横滑一过锁判就在 Button 的 Click 之前置位（Click 在 Button 自己的 PointerReleased
    //  里同步触发，先于冒泡到 Root 的处理器），GridCell_Click 看到标记直接吞掉这一下。

    /// <summary>横向位移到这里就判成"要翻页"：本轮之后格子的 Click 一律作废（dip）。</summary>
    private const double GridSwipeLockDip = 12;

    /// <summary>判成滑动之后，抬手时横向位移到这里就翻页（dip）。</summary>
    private const double GridSwipeFlipDip = 24;

    /// <summary>没来得及在移动中判成滑动、只在抬手时才发现是横滑的，仍要这么多位移才算（dip）。</summary>
    private const double GridSwipeLooseDip = 40;

    /// <summary>触屏滑动翻页的起点（PointerPressed 时记下，Released 时算位移）。</summary>
    private Avalonia.Point? _gridSwipeStart;

    /// <summary>这一轮按下已经判成横向滑动 —— 抬手时按"滑动"算，且这一轮格子的 Click 作废。</summary>
    private bool _gridSwiping;

    private void ToolGrid_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _gridSwiping = false;
        _gridSwipeStart = null;

        // 单页没什么可翻的：一律不接管，免得这点逻辑掺和到"点格子"里
        if (!UseGridStyle || !GridPanel.IsVisible || GridPages <= 1) return;

        // 只认"从网格里按下去"的手势：分页行、快捷行、标题条上按下都不算（那里有自己的点击）
        var p = e.GetPosition(ToolGrid);
        if (p.X < 0 || p.Y < 0 || p.X > ToolGrid.Bounds.Width || p.Y > ToolGrid.Bounds.Height) return;
        _gridSwipeStart = p;
    }

    private void ToolGrid_PointerMoved(object? sender, PointerEventArgs e)
    {
        try
        {
            if (_gridSwiping || _gridSwipeStart is null) return;

            var now = e.GetPosition(ToolGrid);
            var dx = now.X - _gridSwipeStart.Value.X;
            var dy = now.Y - _gridSwipeStart.Value.Y;

            // 必须"横向明显占优"才判：纵向挪动（比如想滚动、或手指歪了）不能当成翻页
            if (Math.Abs(dx) < GridSwipeLockDip || Math.Abs(dx) < Math.Abs(dy) * 1.2) return;

            _gridSwiping = true;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格滑动跟踪", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 抬手前先判一次"这是不是滑动"（隧道阶段，跑在格子 Button 的 Click 之前）。
    /// 手快的时候按下到抬手之间可能一个 PointerMoved 都没有，只在移动里判会漏；
    /// 这里按抬手位置补一刀，命中就把格子的 Click 作废（见 <see cref="GridCell_Click"/>）。
    /// </summary>
    private void ToolGrid_PointerReleasedTunnel(object? sender, PointerReleasedEventArgs e)
    {
        if (_gridSwiping || _gridSwipeStart is null) return;

        try
        {
            var end = e.GetPosition(ToolGrid);
            var dx = end.X - _gridSwipeStart.Value.X;
            var dy = end.Y - _gridSwipeStart.Value.Y;
            if (Math.Abs(dx) < GridSwipeFlipDip || Math.Abs(dx) < Math.Abs(dy) * 1.2) return;
            _gridSwiping = true;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格滑动判定", ex, Core.LogLevel.Debug);
        }
    }

    private void ToolGrid_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var start = _gridSwipeStart;
        var swiping = _gridSwiping;
        _gridSwipeStart = null;
        _gridSwiping = false;

        try
        {
            if (start is null) return;
            if (!UseGridStyle || GridPages <= 1) return;

            var end = e.GetPosition(ToolGrid);
            var dx = end.X - start.Value.X;
            var dy = end.Y - start.Value.Y;

            // 已经判成横滑的只要 24dip；只在抬手时才看出来的按老规矩 40dip、且要明显比纵向大
            var need = swiping ? GridSwipeFlipDip : GridSwipeLooseDip;
            var dominance = swiping ? 1.0 : 1.4;
            if (Math.Abs(dx) < need || Math.Abs(dx) <= Math.Abs(dy) * dominance) return;

            FlipPage(dx < 0 ? 1 : -1);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格滑动翻页", ex, Core.LogLevel.Debug);
        }
    }

    // ── 网格面板的「快捷」行（关机 / 锁定 / 重启 / 打开应用）────────
    //
    // 关机 / 重启 = 走系统 shutdown 命令（/t 0 立即执行，不弹确认）；
    // 锁定       = user32 LockWorkStation —— 回到登录界面，本会话和本程序都继续活着；
    // 打开应用   = 底排「打开应用」同一条路（不收边条）。

    private void QuickShutdown_Click(object? sender, RoutedEventArgs e) => RunPowerCommand("/s /t 0", "关机");

    private void QuickRestart_Click(object? sender, RoutedEventArgs e) => RunPowerCommand("/r /t 0", "重启");

    private void QuickLock_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            Log("网格动作｜动作=锁定｜系统调用=LockWorkStation");
            Platform.NativeMethodsShell.LockWorkStation();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格动作｜动作=锁定", ex, Core.LogLevel.Debug);
        }
    }

    private void QuickOpenApp_Click(object? sender, RoutedEventArgs e) => OpenApp_Click(sender, e);

    /// <summary>执行 shutdown 命令（关机 / 重启共用）。Window 隐藏、不抢焦点。</summary>
    private void RunPowerCommand(string args, string what)
    {
        try
        {
            Log("网格动作｜动作=" + what);
            using var p = new System.Diagnostics.Process();
            p.StartInfo = new System.Diagnostics.ProcessStartInfo("shutdown", args)
            {
                UseShellExecute = true,
                CreateNoWindow = true
            };
            p.Start();
        }
        catch (Exception ex)
        {
            Log(what + "失败: " + ex.Message);
        }
    }
}
