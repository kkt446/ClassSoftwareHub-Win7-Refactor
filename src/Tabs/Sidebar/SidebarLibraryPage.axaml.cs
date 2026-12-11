using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Views;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// 「侧边布局 · 模块库」：搭积木那样拼侧边栏（2026-12-05 按 Win10 版拆页，本页只管模块与预览）。
/// 左 = 模块库（卡片），右 = 按真实侧边栏比例画的预览条。
/// 加点：把卡片拖进右边 / 点一下卡片（放到末尾）；排序：在右边拖；移除：拖出右边松手，或格子上的 ×。
/// 拖动是**自己画的**（Pointer 捕获 + 浮在上面的替身卡片），所以卡片会跟着指针走、
/// 预览里的模块会实时"让开位置"，松手才落位。结果存在 AppSettings.SidebarModuleIds，改完立刻生效。
///
/// ⚠️ 触摸和鼠标在这里是**两套启动规则**（这是必须的，别为了"统一"改回去）：
///    · 鼠标 = 按下即拖。鼠标没有"上下滑页面"这个手势，按下就是想拖东西。
///    · 触摸 = 先按住 400ms 再拖。手指落在卡片上时，人可能只是想滚页面；
///      如果我们一按下就抢走指针，页面就再也滚不动了（只能在空白处滑）—— 群里反馈过这个。
///      位移超过 12px 更是直接判定为"想滚"，把手势原封不动还给 ScrollViewer。
///
/// ⚠️ 移植说明（WinUI → Avalonia）：
///    · Page → <see cref="PageBase"/>；FrameworkElement → Avalonia 的 Control。
///    · WinUI 的 DispatcherQueueTimer → Avalonia 的 DispatcherTimer。
///    · WinUI 的 Storyboard/DoubleAnimation 在 Avalonia 没有 → 全部并进本页自己的
///      补间引擎（SlideTween，见「位移补间」一节）：尺寸、透明度、垫片高度都走它，
///      语义与原版一致（EaseOut cubic、时长不变）。
///    · 指针捕获：src.CapturePointer(e.Pointer) → e.Pointer.Capture(src)；
///      ReleasePointerCapture → Capture(null)；PointerDeviceType → e.Pointer.Type。
///    · ScrollViewer.ChangeView / VerticalOffset → Avalonia 只有 Offset（Vector），直接赋值。
///    · 主题：ActualTheme/ElementTheme → ActualThemeVariant/ThemeVariant。
/// </summary>
public sealed partial class SidebarLibraryPage : PageBase
{
    /// <summary>指针挪过这么多像素才算"在拖"，否则当点击。</summary>
    private const double DragSlop = 4;

    /// <summary>让位开的那条缝 = 格子高 56 + 间距 3。</summary>
    private const double GapDip = 59;

    /// <summary>触摸按下后，按住这么久才可能进入拖动模式。太短会误吞滚动，太长会觉得"点了没反应"。</summary>
    private const int TouchHoldMs = 400;

    /// <summary>闸门期间手指挪过这么多像素，就认定是"想滚页面"，直接放弃拖动。</summary>
    private const double TouchSlop = 12;

    /// <summary>
    /// 接管前额外要求：最近这么多毫秒内手指是**静止**的。
    /// ⚠️ 这条不是"手感微调"，是正确性所需：让 ScrollViewer 松手（WinUI 的 CancelDirectManipulations）
    ///    是在 DirectManipulation 线程上做的，落地要几十毫秒。如果手指在那一瞬间正好在滑，
    ///    DM 会先一步把这个触点判成"开始平移"，我们的捕获当场被抢走 —— 拖拽还是断。
    ///    所以等手指真的定住了再接管：定住期间那几十毫秒足够它松手落地。
    ///    （Avalonia 没有 DirectManipulation 这一套，但"等定住"仍能显著减少误判，保留。）
    /// </summary>
    private const int TouchStillMs = 150;

    /// <summary>"手指还在动"的判定容差：位移比之前多出这么多像素才算动了（忽略触摸自身的抖动）。</summary>
    private const double StillSlop = 3;

    /// <summary>
    /// 「等定住」的兜底上限：按够这么久就不再等了。
    /// 指尖慢慢漂移时"定住"可能永远不成立，但慢速漂移也抢不过我们 —— 几十毫秒里挪不到 1px。
    /// </summary>
    private const int TouchHoldMaxMs = 900;

    /// <summary>闸门检查的节拍。</summary>
    private const int GateTickMs = 60;

    /// <summary>ghost 收缩 / 展开的时长（卡片尺寸 ↔ 预览格子尺寸）。</summary>
    private const int MorphMs = 150;

    /// <summary>↑/↓ 交换动画的时长。</summary>
    private const int SwapMs = 210;

    /// <summary>让位（行跟着空档挪）的时长。跟空档的上下出现同一档，看着才是"一起动"。</summary>
    private const int SlotMs = 145;

    /// <summary>预览格子的尺寸，和真侧边栏一致。</summary>
    private const double TileW = 96;
    private const double TileH = 56;

    /// <summary>落位后"收势"的时长（装饰退场 + 「轻落一下」的收缩一起走完）。</summary>
    private const int SettleMs = 190;

    /// <summary>「轻落一下」那一下的最低点（时间进度 0~1）。</summary>
    private const double DipAt = 0.38;

    /// <summary>「轻落一下」的收缩幅度；1 = 不缩。</summary>
    private const double DipScale = 0.972;

    /// <summary>当前拼好的模块 id，顺序 = 侧边栏上从上到下。</summary>
    private readonly List<string> _ids = new();

    /// <summary>预览条里的模块格子（顺序同上）。⚠️ 拖动过程中**这个列表不变** ——
    /// 让位不靠真实布局，靠每行的 TranslateY，所以顺序一乱就对不上了。</summary>
    private readonly List<Control> _tiles = new();

    private string? _dragId;                // 正被按住的模块
    private bool _dragFromPreview;          // 是从预览里拖的，还是从库里拖的
    private bool _dragging;                 // 已越过阈值，真在拖了
    private IPointer? _heldPointer;         // 本轮按下的指针（原版记 PointerId，Avalonia 直接留引用比对）
    private Point _pressInRoot;
    private Control? _pressSource;
    private Border? _ghost;                 // 跟着指针跑的那张卡
    private Border? _hole;                  // 浮层里画的那个"空档"提示框
    private Border? _pad;                   // 末尾的垫片：空档打开时它长一格高，预览条跟着变长
    private Control? _hiddenRow;            // 从预览里拿起来后暂时收起来的那一行
    private int _holeSlot = -1;             // 空档开在第几个可见位置（-1 = 合上）
    private int _dragSrcIndex = -1;         // 拿起来的那一行在 _tiles 里的下标（-1 = 从模块库拖的）
    private double _rowsTop;                // 第一行在 PreviewPanel 里的 Y（按下那一刻量的）
    private bool _swapping;                 // ↑/↓ 的滑动动画正在进行（这段时间别再点）
    private bool _footerSync;               // 正在把设置刷进底排的那六个开关（此时 Toggled 是"回声"，别当用户拨的）
    // ⛔⛔ 2026-10-22 上游：**默认 true**。XAML 解析控件时就会触发 ValueChanged / Toggled，
    //    那时候 LoadAsync 还没置 true，等于完全裸奔 —— 存的就是"空档默认值"（45% 就是这么来的）。
    private bool _toolSync = true;          // 同上，但针对「常用工具」与「截图」那几张卡（开关 / 下拉的"回声"）

    /// <summary>
    /// 「展开面板高度」滑块的落盘防抖（2026-10-18 上游；2026-10-22 移植）。拖动一次会连着触发几十次 ValueChanged，
    /// 每次写一遍 settings.json 太浪费 —— 停手 350ms 再写。
    /// 必须挂字段：局部变量会被 GC 回收，timer 就再也不 tick 了。
    /// ⚠️ 移植说明：Avalonia 的 DispatcherTimer 没有 IsRepeating，单发靠 Tick 里 Stop()。
    /// </summary>
    private DispatcherTimer? _heightSaveTimer;
    private bool _edgeRebuild;              // 「贴在哪条边」下拉正在按模式重建选项（期间忽略 SelectionChanged）
    private bool _flying;                   // 落位后的"收势"正在进行（这段时间别让新的拖动插进来）

    /// <summary>落位收缩幅度：1 = 平滑收势，<see cref="DipScale"/> = 轻落一下（「动画方案」卡切）。</summary>
    private double _dropDip = DipScale;
    private double _pageScrollOffset;       // 拖起来之前的滚动位置（拖的时候要把整页滚动锁掉）
    private double _maxMove;                // 按下之后指针走过的最大直线距离（用来看"这是想滚还是想拖"）

    // ── 触摸闸门 ──────────────────────────────────────────────────────────

    private bool _isTouch;                  // 这一轮按下是不是手指
    private bool _armed;                    // 指针已被我们接管（真能拖了）
    private bool _ending;                   // 正在自己收尾（此时 CaptureLost 是预期内的，别当"被打断"）
    private bool _latchScroll;              // 被意外打断后，滚动锁一直扣到手指抬起为止（别让页面顺着手跳）
    private DispatcherTimer? _holdTimer;    // 留住指针，闸门到点时才去 Capture
    private DateTime _downAt;               // 按下的时刻
    private DateTime _lastMoveAt;           // 手指最后一次"真的动了"的时刻（闸门靠它判断"定住没有"）

    // ── ghost 的形状（拖动时会从"库卡片"大小平滑变成"预览格子"大小）────────

    private double _srcW, _srcH;            // 按下时源元素的实际尺寸
    private Point _grabRatio;               // 抓点在源元素内的相对位置（0~1），换尺寸时按它保持跟手
    private Point _pointerInLayer;          // 最近一次指针位置（DragLayer 坐标）
    private Control? _ghostCard;            // ghost 里"库卡片"那一层
    private Control? _ghostTile;            // ghost 里"预览格子"那一层（两层交叉淡入淡出）
    private bool _ghostTileMode;            // ghost 现在是不是格子形态
    private bool _ghostFrameHooked;         // 是否已订阅每帧回调


    // ── 数据 ──────────────────────────────────────────────────────────────

    private void LoadFromSettings()
    {
        _ids.Clear();
        foreach (var id in App.Settings.Current.SidebarModuleIds ?? Array.Empty<string>())
        {
            // 认不出来的 id（老设置里存了已删除的模块）丢掉；重复的也丢掉
            if (SidebarModules.Find(id) is not null && !_ids.Contains(id)) _ids.Add(id);
        }
    }

    private void Save()
    {
        App.Settings.Current.SidebarModuleIds = _ids.ToArray();
        App.Settings.Save();
        ToolSidebarWindow.ApplyModules();      // 真侧边栏立刻跟着变
    }





    private void AddToEnd(string id)
    {
        if (_ids.Contains(id)) return;
        _ids.Add(id);
        Save();
        Refresh();
    }

    // ── 主题取色 ──────────────────────────────────────────────────────────


    // ⚠️ 移植删除：原版有两个未再使用的 WinUI 专用辅助 ——
    //    · ResourceDictionaries()（遍历 Application.Resources 合并字典，WinUI 才有这套结构）；
    //    · AccentColor()（WinRT UISettings 取系统强调色）。
    //    两者在本文件里没有任何调用点，移植时一并去掉（见交付总结）。

    // ── 左：模块库 ────────────────────────────────────────────────────────

    private void BuildLibrary()
    {
        LibraryPanel.Children.Clear();

        // 2026-11-29：卡片按"列宽"限死 —— 之前 star 列被卡片内容撑破，右列跑到窗口外，
        // 把右侧「侧边栏预览」顶出去了（用户反馈的"布局乱了"就是这个）。
        var avail = LibraryPanel.Bounds.Width > 50 ? LibraryPanel.Bounds.Width : Math.Max(320, Bounds.Width - 300);
        var cols = 1;   // 2026-11-29：先固定单列 —— 两列时右列会压到「侧边栏预览」上，单列最稳
        var gap = 10.0;
        var perCol = Math.Max(200, (avail - (cols - 1) * gap) / cols);

        Grid? row = null;
        var col = 0;
        foreach (var m in SidebarModules.All)
        {
            if (col == 0)
            {
                row = new Grid();
                for (var c = 0; c < cols; c++)
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                LibraryPanel.Children.Add(row);
            }

            var card = BuildLibraryCard(m, _ids.Contains(m.Id));
            card.MaxWidth = perCol;
            if (col > 0) card.Margin = new Thickness(gap, 0, 0, 0);
            Grid.SetColumn(card, col);
            row!.Children.Add(card);
            col++;
            if (col >= cols) col = 0;
        }

        ClassSoftwareHub.Desktop.Core.AppLog.Info("sidebar",
            $"布局量尺｜页面={Bounds.Width:F0}｜模块库={avail:F0}｜列数={cols}｜单卡上限={perCol:F0}｜预览={(PreviewStrip?.Bounds.Width ?? 0):F0}");
    }

    /// <summary>库里的卡片。可用的能拖能点；已经在侧边栏里的变灰、只做展示。</summary>
    private Border BuildLibraryCard(SidebarModule m, bool used)
    {
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = m.Name,
            FontSize = 14.5,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Views.SidebarBrush.Get(this, "ModText")
        });
        text.Children.Add(new TextBlock
        {
            Text = used ? "已在侧边栏中" : m.Hint,
            FontSize = 11.5,
            Opacity = 0.65,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Views.SidebarBrush.Get(this, "ModTextDim")
        });

        // ⚠️ 原版 ColumnSpacing=12 → 中间列文本与右侧徽标各带 12 的左边距
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(new FontIcon
        {
            Glyph = m.Glyph,
            FontSize = 20,
            VerticalAlignment = VerticalAlignment.Center
        });
        text.Margin = new Thickness(12, 0, 0, 0);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var badge = new FontIcon
        {
            Glyph = used ? "\uE73E" : "\uE710",        // 已加 = 对勾 / 未加 = 加号
            FontSize = 13,
            Opacity = used ? 0.55 : 0.8,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(badge, 2);
        grid.Children.Add(badge);

        var card = new Border
        {
            Height = 72,
            Padding = new Thickness(14, 0, 14, 0),
            Background = Views.SidebarBrush.Get(this, "ModCardBg"),
            BorderBrush = Views.SidebarBrush.Get(this, "ModCardStroke"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Tag = m.Id,
            Opacity = used ? 0.5 : 1,
            Child = grid
        };
        ToolTip.SetTip(card, used ? $"{m.Name}（已在侧边栏中）" : $"{m.Name}：单击加入侧边栏，亦可拖入右侧");

        if (used) return card;                          // 已经在了：只展示，不加不拖

        card.PointerEntered += (_, _) => card.BorderBrush = Views.SidebarBrush.Get(this, "ModAccent");
        card.PointerExited += (_, _) => card.BorderBrush = Views.SidebarBrush.Get(this, "ModCardStroke");
        card.PointerPressed += (s, e) => BeginPress(s, e, m.Id, false);
        card.PointerMoved += OnPointerMoved;
        card.PointerReleased += OnPointerReleased;
        card.PointerCaptureLost += (_, _) => CancelDrag();
        // 触点被系统收走（触摸被别的手势接管、窗口失焦、设备状态变化…）：Avalonia 没有单独的
        // PointerCanceled 事件，这些情况统一走 PointerCaptureLost 收尾，否则 ghost 会一直挂在屏幕上。
        return card;
    }

    // ── 右：侧边栏预览 ────────────────────────────────────────────────────

    private void BuildPreview()
    {
        PreviewPanel.Children.Clear();
        HoleLayer.Children.Clear();
        _tiles.Clear();
        _hole = null;
        _tweens.Clear();        // 旧行要整个换掉，挂在它们身上的补间一并作废

        // 顶部那条"常用工具"标题（照侧边栏的样子来）
        PreviewPanel.Children.Add(new TextBlock
        {
            Text = "常用工具",
            FontSize = 10,
            Opacity = 0.55,
            Width = 96,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 2)
        });

        foreach (var id in _ids)
        {
            if (SidebarModules.Find(id) is { } m) PreviewPanel.Children.Add(BuildRow(m));
        }

        if (_ids.Count == 0)
        {
            PreviewPanel.Children.Add(new TextBlock
            {
                Text = "将左侧\n卡片拖入此处",
                FontSize = 10.5,
                Opacity = 0.5,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Width = 96,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(4, 10, 4, 10)
            });
        }

        // 末尾垫片：默认 0 高、全透明，只在空档打开时长到一格高。
        // 它负责让预览条跟着变长 —— 不然行滑下去的部分会伸出边框外面（预览条是 Auto 高，得有人把它撑开）。
        _pad = new Border
        {
            Width = TileW,
            Height = 0,
            Opacity = 0,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        PreviewPanel.Children.Add(_pad);

        // 让位状态归零（重建之后每行都是新对象，本来就没有偏移）
        _holeSlot = -1;
        _hiddenRow = null;
        _dragSrcIndex = -1;

        // 注：侧边栏自带的「收起 / 位置复原 / 隐藏」在这里**不画**（不能拼不能删，画出来只会挤位置）。
    }

    /// <summary>
    /// 预览里的一行：左边是模块格子（照侧边栏的样子），右边三个独立按钮（上移 / 下移 / 移除）。
    /// 按钮做得大（38×38）且常显 —— 之前挤在格子里 20×17，触屏根本点不准。
    ///
    /// ⚠️ 让位（空档挪位置时其它行退开）**不靠真实布局**，靠每行自己的偏移补间 ——
    ///    靠布局的话，空档每跨过一行，那一行会被瞬间顶走一格（2026-09-29 复现：用户说的"截屏自己突变到上面去了"）。
    ///    而偏移之所以用 Margin、不用 RenderTransform，见 <see cref="RowShift"/> 上面那段（整格位移会整片不重画）。
    /// </summary>
    private Control BuildRow(SidebarModule m)
    {
        var index = _ids.IndexOf(m.Id);
        var tile = BuildTile(m);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            // ⚠️ 原版 ColumnSpacing=8 → 按钮组自带 8 的左边距
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        actions.Children.Add(ActionButton("\uE70E", "上移一位", m.Id, MoveUp_Click, index > 0));
        actions.Children.Add(ActionButton("\uE70D", "下移一位", m.Id, MoveDown_Click, index < _ids.Count - 1));
        actions.Children.Add(ActionButton("\uE711", "从侧边栏移除", m.Id, Remove_Click, true));

        var row = new Grid { Height = TileH };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(tile);
        Grid.SetColumn(actions, 1);
        row.Children.Add(actions);

        _tiles.Add(row);
        return row;
    }

    /// <summary>右边那几个按钮：38×38，常显，悬停给个底色（触屏没有悬停也能用）。</summary>
    private Button ActionButton(string glyph, string tip, string id, EventHandler<RoutedEventArgs> onClick, bool enabled)
    {
        var b = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 15 },
            Width = 38,
            Height = 38,
            MinWidth = 0,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Tag = id,
            IsEnabled = enabled,
            Opacity = enabled ? 0.85 : 0.28
        };
        ToolTip.SetTip(b, tip);
        b.PointerEntered += (_, _) => { if (enabled) b.Background = Views.SidebarBrush.Get(this, "ModHoverBg"); };
        b.PointerExited += (_, _) => b.Background = new SolidColorBrush(Colors.Transparent);
        b.Click += onClick;
        return b;
    }

    /// <summary>预览里的一个模块格子：图标 + 短名，跟真侧边栏一个模样。</summary>
    private Border BuildTile(SidebarModule m)
    {
        var content = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(new FontIcon
        {
            Glyph = m.Glyph,
            FontSize = 19,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        content.Children.Add(new TextBlock
        {
            Text = m.ShortName,
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = Views.SidebarBrush.Get(this, "ModText")
        });

        var tile = new Border
        {
            Width = TileW,
            Height = TileH,
            CornerRadius = new CornerRadius(6),
            Background = Views.SidebarBrush.Get(this, "ModCardBg"),
            BorderBrush = Views.SidebarBrush.Get(this, "ModCardStroke"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4, 0, 4, 0),
            Tag = m.Id,
            Child = content
        };
        ToolTip.SetTip(tile, $"{m.Name}：拖动可调整顺序，拖至别处松手即移除");

        tile.PointerEntered += (_, _) =>
        {
            tile.Background = Views.SidebarBrush.Get(this, "ModHoverBg");
            tile.BorderBrush = Views.SidebarBrush.Get(this, "ModAccent");
        };
        tile.PointerExited += (_, _) =>
        {
            tile.Background = Views.SidebarBrush.Get(this, "ModCardBg");
            tile.BorderBrush = Views.SidebarBrush.Get(this, "ModCardStroke");
        };
        tile.PointerPressed += (s, e) => BeginPress(s, e, m.Id, true);
        tile.PointerMoved += OnPointerMoved;
        tile.PointerReleased += OnPointerReleased;
        tile.PointerCaptureLost += (_, _) => CancelDrag();

        return tile;
    }


    // ── 格子上的小操作 ───────────────────────────────────────────────────

    private void Remove_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string id) return;
        if (_ids.Remove(id)) { Save(); Refresh(); }
    }

    private void MoveUp_Click(object? sender, RoutedEventArgs e) => Move(sender, -1);

    private void MoveDown_Click(object? sender, RoutedEventArgs e) => Move(sender, +1);

    private void Move(object? sender, int delta)
    {
        if (sender is not Button b || b.Tag is not string id) return;
        var i = _ids.IndexOf(id);
        if (i < 0) return;
        var j = i + delta;
        if (j < 0 || j >= _ids.Count) return;

        AnimateSwap(i, j);
    }

    /// <summary>
    /// ↑ / ↓ 点一下：两行**同时反向滑一格**，滑完再落盘重建。
    ///
    /// ⚠️ 只做滑动 —— **不压透明度、不缩小**（老写法在中间把被点的那行压到 0.72、缩到 0.94）。
    ///    两行是朝相反方向滑开的（一个 +59、一个 −59），中途根本不会重合，
    ///    那两个原本用来"区分两张卡"的动作没有意义，反而让被点的那行在中点那一刻看着快没了
    ///    —— 用户 2026-09-29 反馈的"缩小了一下，移到一半就消失了"就是它。
    /// ⚠️ 被点的那行抬到上层（ZIndex）：万一真和谁重叠，也该是"手上这张"在上面。
    /// </summary>
    private void AnimateSwap(int i, int j)
    {
        if (_swapping) return;
        if (i == j || i < 0 || j < 0 || i >= _tiles.Count || j >= _tiles.Count) return;
        if (_dragId is not null || _holeSlot >= 0) return;      // 正在拖的时候别叠交换动画

        var mover = _tiles[i];          // 用户点的那一行
        var other = _tiles[j];
        var dy = (j - i) * GapDip;      // 相邻两行 = 59

        SlideRow(mover, 0, animate: false);     // 起点归零，同时把可能还挂着的补间收掉
        SlideRow(other, 0, animate: false);
        mover.ZIndex = 1;
        _swapping = true;

        var left = 2;
        void Finish()
        {
            if (--left > 0) return;
            (_ids[i], _ids[j]) = (_ids[j], _ids[i]);
            Refresh();          // 先重建：新行没有偏移，静态位置就是动画终点，看不出接缝
            mover.ZIndex = 0;
            _swapping = false;
            Save();
        }

        StartTween(mover, v => SetRowShift(mover, v), 0, dy, SwapMs, easeInOut: true, done: Finish);
        StartTween(other, v => SetRowShift(other, v), 0, -dy, SwapMs, easeInOut: true, done: Finish);
    }

    private void ResetDefault_Click(object? sender, RoutedEventArgs e)
    {
        _ids.Clear();
        _ids.AddRange(SidebarModules.DefaultIds);
        Save();
        Refresh();
    }

    private void ToggleSidebar_Click(object? sender, RoutedEventArgs e)
    {
        if (ToolSidebarWindow.IsSidebarVisible) ToolSidebarWindow.HideSidebar();
        else ToolSidebarWindow.ShowSidebar();
        Refresh();
    }

    /// <summary>
    /// 侧边栏底部那排按钮里**某一颗**的显示开关（收起 / 常驻 / 位置复原 / 隐藏 / 打开应用，五颗各自一个）。
    /// 落设置后立刻让真侧边栏重排 —— 竖条的高矮、横条（贴上/下边）的宽窄都跟着**可见颗数**变
    /// （见 <c>ToolSidebarWindow.PlannedSize</c>）。
    /// ⚠️ 原版 ToggleSwitch.IsOn → Avalonia 的 ToggleSwitch.IsChecked（bool?）。
    /// </summary>

    // ── 常用工具 / 侧边栏开关 ─────────────────────────────────────────────
    // 2026-10-07 从「设置 → 常用工具」整块搬来（上游 2026-10-01 的改动：浮窗置顶 / 屏幕边缘侧边栏 /
    // 放置模式 / 贴哪条边）。逻辑原样保留，只把"加载中"的守卫从设置页的 _loading 换成这一页的 _toolSync。





    // ── 侧边栏放置模式 / 贴在哪条边 ───────────────────────────────────────
    // 这两项本质是"多个互斥选项里选一个"，跟「颜色模式」「更新通道」同类，
    // 一律做成下拉；不做成一排单选按钮（会把 Header 和控件挤到卡片两端，中间空出一大片）。







    // ── 动画方案（2026-10-01：两种落位收尾都挺好，留给用户自己挑） ──────────



    // ── 侧边栏样式（2026-10-11：展开 / 收起各留两套外观）───────────



    // ── 大小样式（2026-10-18 自上游 1.2.0 移植） ──────────────────────



    // ── 收起条长度（2026-10-17 用户要求"再加个长短调整功能"）────────────




    // ── 展开面板高度 / 自适应高度（2026-10-18 上游；2026-10-22 移植） ──────────────





    // ── 收起时离屏幕边缘（2026-10-11 上游；2026-10-22 移植） ──────────────────



    // ── 关机方式 ──────────────────────


    // ── 截图（2026-10-07 整组从「设置」页搬来，逻辑原样） ────────────────
    // 守卫从设置页那套 _loading 换成 _toolSync：这页的"回声"闸门就这一个。






    // ── 网格列数 / 布局切换 / 快捷按钮（2026-11-29）────────────────────

    private static readonly (string Id, string Name)[] QuickActions =
    {
        ("fold", "收起"), ("pin", "常驻"), ("hide", "隐藏"), ("openapp", "打开应用"),
        ("shutdown", "关机"), ("lock", "锁定"), ("restart", "重启"),
    };


    private bool _quickUiReady;



    /// <summary>
    /// 快捷入口改成"点开弹窗选"（2026-11-29）：这里只刷新一句摘要。
    /// </summary>
    private void OnPageSizeChanged(object? sender, SizeChangedEventArgs e) => BuildLibrary();


    // ── 「侧边栏底部按钮」改成所有组件都能加（2026-11-29）──────────────
    // 数据源和快捷行是同一份 SidebarQuickButtons：这里勾上就等于加到快捷行，取消就移出。












    private static (string Glyph, string Name, string Id) QuickButtonSpecForPreview(string id)
        => id switch
        {
            "fold" => ("‹", "收起", id),
            "pin" => ("⊕", "常驻", id),
            "hide" => ("⊘", "隐藏", id),
            "openapp" => ("⌂", "打开应用", id),
            "shutdown" => ("⏻", "关机", id),
            "lock" => ("🔒", "锁定", id),
            "restart" => ("↻", "重启", id),
            _ => ("·", "", id),
        };


    public SidebarLibraryPage()
    {
        InitializeComponent();
        LoadFromSettings();
        Core.AppLog.Info("ui", "侧边布局子页｜模块库 已加载");

        // ⚠️ 挂在根上、并且 handledEventsToo: true —— 触摸闸门要判断"手指到底动没动"，
        //    而那时我们**还没捕获指针**，卡片自己的 PointerMoved 在手指滑出去之后就收不到了。
        WorkspaceRoot.AddHandler(InputElement.PointerMovedEvent, OnRootPointerMoved, RoutingStrategies.Bubble, true);
        WorkspaceRoot.AddHandler(InputElement.PointerReleasedEvent, OnRootPointerReleased, RoutingStrategies.Bubble, true);
        WorkspaceRoot.AddHandler(InputElement.PointerPressedEvent, OnRootPointerPressed, RoutingStrategies.Bubble, true);

        Loaded += (_, _) =>
        {
            Services.ThemeBrush.Probe(this, "SidebarLibraryPage.Loaded");
            Refresh();
        };
        ActualThemeVariantChanged += (_, _) => Refresh();
    }

    /// <summary>重建模块库与预览。外观类设置不在这里管（见 SidebarLookPage）。</summary>
    private void Refresh()
    {
        BuildLibrary();
        BuildPreview();

        if (SidebarButton is not null)
            SidebarButton.Content = ToolSidebarWindow.IsSidebarVisible ? "隐藏侧边栏" : "显示侧边栏";
    }
}
