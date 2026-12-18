using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Views;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

public sealed partial class SidebarLibraryPage : PageBase
{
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
}
