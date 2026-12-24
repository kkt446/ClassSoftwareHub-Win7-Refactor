using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

public partial class DiskMapPage : Platform.PageBase
{
    // ══════════════════════════════════════════════════════
    //  渲染
    // ══════════════════════════════════════════════════════

    /// <param name="scanned">刚扫描完时传结果（用来显示耗时与跳过数），下钻时传 null。</param>
    private void RenderNode(DiskNode node, DiskScanResult? scanned = null)
    {
        if (scanned is not null)
        {
            var skipped = scanned.SkippedDirectories > 0
                ? $"，{scanned.SkippedDirectories} 个目录无权限已跳过"
                : "";
            var cut = scanned.Truncated ? "，已达时间或数量上限，结果为部分目录" : "";

            StatusText.Text =
                $"{DiskUsage.FormatBytes(scanned.TotalBytes)}　·　{scanned.FileCount:N0} 个文件" +
                $"　·　{scanned.Elapsed.TotalSeconds:0.0} 秒{skipped}{cut}";
        }
        else
        {
            StatusText.Text =
                $"{DiskUsage.FormatBytes(node.Bytes)}　·　{node.FileCount:N0} 个文件　·　本次统计的结果，未重新读取";
        }

        // 目录项要能点进下一层，所以先按路径把节点对回来，避免每次都翻一遍 Children
        var byPath = new Dictionary<string, DiskNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in node.Children) byPath[child.FullPath] = child;

        _rows = DiskUsage.ToEntries(node).Select(entry => new DiskRow
        {
            Name = entry.Name,
            FullPath = entry.FullPath,
            Bytes = entry.Bytes,
            Glyph = entry.IsDirectory ? "\uE8B7" : "\uE8A5",
            SizeText = DiskUsage.FormatBytes(entry.Bytes),
            Percent = node.Bytes > 0 ? entry.Bytes * 100.0 / node.Bytes : 0,
            IsDirectory = entry.IsDirectory,

            // 「其他 N 个文件」这一行是合成的，路径就是当前目录，不能拿去 explorer /select
            CanReveal = !entry.IsDirectory
                        && !string.Equals(entry.FullPath, node.FullPath, StringComparison.OrdinalIgnoreCase),

            Node = entry.IsDirectory && byPath.TryGetValue(entry.FullPath, out var child) ? child : null,
        }).ToList();

        EntryList.ItemsSource = _rows;

        FolderTitle.Text = string.IsNullOrEmpty(node.Name)
            ? node.FullPath.TrimEnd('\\')
            : node.Name;
        FolderPath.Text = node.FullPath;
        UpdateCapacity(node.FullPath);

        if (_rows.Count == 0)
        {
            EmptyText.Text = "这个位置没有可统计的内容（空目录，或全部没有访问权限）。";
            EmptyText.IsVisible = true;
            MapCanvas.Children.Clear();
            return;
        }

        EmptyText.IsVisible = false;
        DrawTreemap();
    }

    private void DrawTreemap()
    {
        MapCanvas.Children.Clear();

        var width = MapCanvas.Bounds.Width;
        var height = MapCanvas.Bounds.Height;
        if (width < 20 || height < 20) return;
        if (_rows.Count == 0) return;

        // 超过 MaxTiles 就并成「其他」：再多既点不中也刷不动
        var items = _rows.ToList();
        var others = new List<DiskRow>();

        if (items.Count > MaxTiles)
        {
            others = items.Skip(MaxTiles - 1).ToList();
            items = items.Take(MaxTiles - 1).ToList();
        }

        var weights = items.Select(i => (double)i.Bytes).ToList();
        if (others.Count > 0)
            weights.Add(others.Sum(o => (double)o.Bytes));

        var tiles = TreemapLayout.Squarify(weights, 0, 0, width - 4, height - 4);

        for (var i = 0; i < tiles.Count; i++)
        {
            var tile = tiles[i];
            if (tile.Width < 3 || tile.Height < 3) continue;

            var isOther = i == items.Count;
            var row = isOther ? null : items[i];

            MapCanvas.Children.Add(BuildTile(tile, row, isOther, others));
        }

        // 换层时整块淡入一次（图吧那边的「动画做得很好」就是这个意思，但别做成逐块飞入）
        FadeIn(MapCanvas);
    }

    private Border BuildTile(TreemapLayout.Tile tile, DiskRow? row, bool isOther, List<DiskRow> others)
    {
        var seed = row?.FullPath ?? "其他";
        var color = TileColor(Math.Abs(seed.GetHashCode()) % 360);

        var border = new Border
        {
            Width = Math.Max(2, tile.Width - 2),
            Height = Math.Max(2, tile.Height - 2),
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(color),
        };

        Canvas.SetLeft(border, tile.X + 1);
        Canvas.SetTop(border, tile.Y + 1);

        var name = isOther ? $"其他 {others.Count} 项" : row!.Name;
        var bytes = isOther ? others.Sum(o => o.Bytes) : row!.Bytes;

        // 方块太小就只上色，不塞文字（塞了也是被裁一半的残字）
        if (tile.Width > 62 && tile.Height > 30)
        {
            var panel = new StackPanel { Margin = new Thickness(7, 5, 7, 5), Spacing = 1 };

            panel.Children.Add(new TextBlock
            {
                Text = name,
                FontSize = 12,
                Foreground = Brushes.White,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            });

            if (tile.Height > 46)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = DiskUsage.FormatBytes(bytes),
                    FontSize = 10.5,
                    Foreground = new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1,
                });
            }

            border.Child = panel;
        }

        ToolTip.SetTip(border, isOther
            ? $"其余 {others.Count} 项，合计 {DiskUsage.FormatBytes(bytes)}"
            : $"{row!.FullPath}\r\n{DiskUsage.FormatBytes(bytes)}　{(row.IsDirectory ? "文件夹" : "文件")}" +
              (row.Node is not null ? "\r\n单击进入下一层" : ""));

        if (row?.Node is { } node)
        {
            TapActivate.Bind(border, () => NavigateTo(node));

            border.PointerEntered += (_, _) => border.Opacity = 0.82;
            border.PointerExited += (_, _) => border.Opacity = 1;
        }

        return border;
    }

    /// <summary>
    /// 换层时整块淡入 200ms（对应上游 Storyboard + DoubleAnimation）。
    /// ⚠️ Avalonia 的动画跑完会回到**基准值** —— 所以先把基准值写成终值 1，再从 0 补间到 1。
    /// </summary>
    private static void FadeIn(Canvas target)
    {
        try
        {
            target.Opacity = 1;

            var anim = new Animation
            {
                Duration = TimeSpan.FromMilliseconds(200),
                Easing = new CubicEaseOut(),
                Children =
                {
                    new KeyFrame { Cue = new Cue(0d), Setters = { new Setter(Visual.OpacityProperty, 0d) } },
                    new KeyFrame { Cue = new Cue(1d), Setters = { new Setter(Visual.OpacityProperty, 1d) } },
                }
            };

            _ = anim.RunAsync(target);
        }
        catch
        {
            // 动画只是点缀，失败就保持不透明
            target.Opacity = 1;
        }
    }

    /// <summary>按色相给方块上色：同一目录下颜色各不相同，深浅统一，深色主题上也压得住。</summary>
    private static Color TileColor(int hue)
    {
        var h = hue % 360;
        const double s = 0.42;
        const double v = 0.62;

        var c = v * s;
        var x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        var m = v - c;

        (double r, double g, double b) = h switch
        {
            < 60 => (c, x, 0d),
            < 120 => (x, c, 0d),
            < 180 => (0d, c, x),
            < 240 => (0d, x, c),
            < 300 => (x, 0d, c),
            _ => (c, 0d, x),
        };

        return Color.FromArgb(0xE6,
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255));
    }
}
