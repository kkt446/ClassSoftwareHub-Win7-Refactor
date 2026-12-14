using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Controls;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// 列表里的一行。两种来源共用一个类型：
///  - 体检行：一级目录，**永远不可清理**（只读体检）；
///  - 清理行：命中白名单的缓存目录。
///
/// ⚠️ 体积是**后台一个个填进来的**，行控件里直接改文字（本站风格：模板事件不跨绑定）。
/// </summary>
public sealed class AppDataRow : INotifyPropertyChanged
{
    private long _bytes = -1;      // -1 = 还没统计
    private int _files;
    private bool _busy;
    private string _status = "";

    private AppDataRow(string name, string sub, string glyph, bool cleanable,
        AppDataEntry? entry, AppDataKind kind, string measuredPath)
    {
        Name = name;
        Sub = sub;
        Glyph = glyph;
        Cleanable = cleanable;
        Entry = entry;
        Kind = kind;
        MeasuredPath = measuredPath;
    }

    /// <summary>体检行：一级目录，只读。</summary>
    public static AppDataRow FromFolder(AppDataFolder f) => new(
        f.Name,
        AppDataLook.ZoneLabelOf(f.Zone) + " · 一级目录（只读体检，不提供清理）",
        "\uE8B7",
        cleanable: false, entry: null, AppDataKind.Temp, f.FullPath);

    /// <summary>清理行：白名单命中的缓存目录。</summary>
    public static AppDataRow FromEntry(AppDataEntry e) => new(
        e.RelPath, e.Note, AppDataLook.GlyphOf(e.Kind),
        cleanable: true, e, e.Kind, e.FullPath);

    public string Name { get; }
    public string Sub { get; }
    public string Glyph { get; }
    public bool Cleanable { get; }
    public AppDataEntry? Entry { get; }
    public AppDataKind Kind { get; }

    /// <summary>统计体积时用的路径（概览行是一级目录本身，清理行是那个缓存目录）。</summary>
    public string MeasuredPath { get; }

    public long Bytes
    {
        get => _bytes;
        set
        {
            if (_bytes == value) return;
            _bytes = value;
            Raise(nameof(SizeText));
            Raise(nameof(CanClean));
            Raise(nameof(ActionTip));
        }
    }

    public int Files
    {
        get => _files;
        set
        {
            if (_files == value) return;
            _files = value;
            Raise(nameof(CountText));
        }
    }

    public bool Busy
    {
        get => _busy;
        set
        {
            if (_busy == value) return;
            _busy = value;
            Raise(nameof(CanClean));
            Raise(nameof(CountText));
            Raise(nameof(ActionTip));
        }
    }

    /// <summary>清理完之后的一句状态（"已清空" / "已清空（跳过 N 项）"），压过文件数显示。</summary>
    public string Status
    {
        get => _status;
        set
        {
            if (_status == value) return;
            _status = value;
            Raise(nameof(CountText));
        }
    }

    public string SizeText => _bytes < 0 ? "统计中…" : AppLog.Size(_bytes);

    public string CountText =>
        _busy ? "清理中…"
        : _status.Length > 0 ? _status
        : _files > 0 ? _files.ToString("N0") + " 个文件"
        : "";

    /// <summary>⛔ 体积没统计完不给点：确认弹窗要写清"将释放多少"，没数字就没法交代。</summary>
    public bool CanClean => Cleanable && !_busy && _bytes >= 0;

    public string ActionTip =>
        !Cleanable ? ""
        : _busy ? "正在清理"
        : _bytes < 0 ? "等体积统计完再清理"
        : $"清理「{Name}」（永久删除，删掉找不回来）";

    private bool _checked;

    /// <summary>这一行有没有被勾上（勾选状态存在行自己身上，页面只读它）。</summary>
    public bool IsChecked
    {
        get => _checked;
        set
        {
            if (_checked == value) return;
            _checked = value;
            Raise(nameof(IsChecked));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// AppData 管理。
///
/// 三层边界的定义全在 <see cref="AppDataScan"/> 的类注释里，
/// 这一层只负责：**把体积一个个问出来、按分类摆好、把删除动作交给服务层**。
///
/// 扫描是**两段式**的：
///  阶段 A：只读目录结构 —— 秒出，列表立刻有内容，体积先显示"统计中…"；
///  阶段 B：后台逐个递归统计体积 —— 不冻 UI、可取消，填一个刷一个。
/// </summary>
public partial class AppDataPage : Platform.PageBase
{
    /// <summary>下拉里的一项。</summary>
    private sealed class CategoryOption
    {
        public CategoryOption(bool isOverview, AppDataZone zone, AppDataKind kind, string glyph, string label)
        {
            IsOverview = isOverview;
            Zone = zone;
            Kind = kind;
            Glyph = glyph;
            Label = label;
        }

        public bool IsOverview { get; }
        public AppDataZone Zone { get; }
        public AppDataKind Kind { get; }
        public string Glyph { get; }
        public string Label { get; }

        /// <summary>下拉项里那个计数 TextBlock 的引用 —— 统计完要**就地**改它（重建下拉会把选中项弄丢）。</summary>
        public TextBlock? CountBlock { get; set; }
    }

    /// <summary>一行的可视件（行控件 + 需要随时改的文字/勾选框）。</summary>
    private sealed class RowVisual
    {
        public AppDataRow Row = null!;
        public TextBlock SizeText = null!;
        public TextBlock CountText = null!;
        public CheckBox? Check;
        public Button? More;
    }

    private readonly List<AppDataRow> _foldersLocal = new();
    private readonly List<AppDataRow> _foldersRoaming = new();
    private readonly List<AppDataRow> _clean = new();

    /// <summary>行对象 → 可视件（统计时逐行刷新）。</summary>
    private readonly Dictionary<AppDataRow, RowVisual> _visuals = new();

    /// <summary>
    /// 分批渲染的「代数」：<see cref="ShowCategory"/> 每换一次分类就 +1，
    /// 后台续批只认自己那一代，避免快速切分类时旧批次往新面板里塞行。
    /// </summary>
    private int _renderGeneration;

    /// <summary>已经挂过 PropertyChanged 的行（行对象跨分类共用，卡片却会反复重建）。</summary>
    private readonly HashSet<AppDataRow> _subscribed = new();

    private CategoryOption? _category;
    private CancellationTokenSource? _cts;

    private bool _ready;        // 目录结构到位了没
    private bool _measuring;    // 正在统计体积
    private bool _busy;         // 正在跑一次清理

    public AppDataPage()
    {
        InitializeComponent();

        // 构造期控件还没进可视化树，扫描放 Attached（与其它页一致）
        AttachedToVisualTree += (_, _) =>
        {
            if (!_ready && _cts is null) _ = ScanAsync();
        };

        // 离开页面就掐掉后台统计
        DetachedFromVisualTree += (_, _) => CancelScan();

        // AI 入口跟着「设置 → 启用 Hub AI」总闸走（与「软件下载」页一致）
        HubAiEntry.IsVisible = App.Settings.Current.HubAiEnabled;

        // 浮层每次提问都来取一份现场数据（见 BuildAiContext）
        AiFlyout.ContextProvider = BuildAiContext;
    }


    // ── 分类 ──────────────────────────────────────────────────────────

    private void FillCategories()
    {
        var wanted = _category;

        var options = new List<CategoryOption>
        {
            new(true, AppDataZone.Local, AppDataKind.Temp, "\uE8B7", "概览 · 本地"),
            new(true, AppDataZone.Roaming, AppDataKind.Temp, "\uE8B7", "概览 · 漫游"),
        };

        foreach (var kind in AppDataLook.Order)
            options.Add(new(false, AppDataZone.Local, kind, AppDataLook.GlyphOf(kind),
                "可清理 · " + AppDataLook.LabelOf(kind)));

        CategoryBox.Items.Clear();
        foreach (var option in options)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            panel.Children.Add(new FontIcon
            {
                Glyph = option.Glyph, FontSize = 14, VerticalAlignment = VerticalAlignment.Center,
            });
            panel.Children.Add(new TextBlock
            {
                Text = option.Label, VerticalAlignment = VerticalAlignment.Center,
            });

            var count = new TextBlock
            {
                FontSize = 12, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center,
            };
            option.CountBlock = count;
            panel.Children.Add(count);

            CategoryBox.Items.Add(new ComboBoxItem { Content = panel, Tag = option });
        }

        var pick = options.FirstOrDefault(o => wanted is not null && o.Label == wanted.Label) ?? options[0];
        _category = pick;
        CategoryBox.SelectedIndex = options.IndexOf(pick);

        RefreshCounts();
    }

    /// <summary>刷新下拉里每一项的计数（统计中会变），顺带更新当前分类的计数文案。</summary>
    private void RefreshCounts()
    {
        foreach (var option in CategoryBox.Items.OfType<ComboBoxItem>()
                     .Select(i => i.Tag).OfType<CategoryOption>())
        {
            if (option.CountBlock is not null)
                option.CountBlock.Text = RowsOf(option).Count.ToString("N0");
        }

        UpdateCountText();
    }

    private void UpdateCountText()
    {
        if (!_ready || _category is null) return;

        var rows = RowsOf(_category);
        var label = _category.Label;
        var done = rows.Count(r => r.Bytes >= 0);

        if (_measuring && done < rows.Count)
        {
            CountLine.Text = $"{label} · {rows.Count} 项，正在统计体积（{done}/{rows.Count}）";
            return;
        }

        CountLine.Text = rows.Count == 0
            ? $"{label} · 没有东西"
            : $"{label} · {rows.Count} 项 · 合计 {AppLog.Size(rows.Sum(r => Math.Max(0, r.Bytes)))}";
    }

    private List<AppDataRow> RowsOf(CategoryOption option) =>
        option.IsOverview
            ? (option.Zone == AppDataZone.Local ? _foldersLocal : _foldersRoaming)
            : _clean.Where(r => r.Kind == option.Kind).ToList();

    private void Category_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (CategoryBox.SelectedItem is ComboBoxItem { Tag: CategoryOption option })
        {
            // 切分类就把勾清空：跨分类保留勾选只会让人记不清自己到底勾了哪一类。
            ClearAllChecks();

            _category = option;
            ShowCategory();
        }
    }

    /// <summary>分批续填行控件（见 <see cref="ShowCategory"/> 里的说明）。</summary>
    private void AppendRowsBatch(List<AppDataRow> rows, int from, int generation)
    {
        if (generation != _renderGeneration) return;   // 分类已经换了，丢弃这一批

        var take = Math.Min(24, rows.Count - from);
        if (take <= 0) return;

        for (var i = from; i < from + take; i++)
            EntryListPanel.Children.Add(BuildRowVisual(rows[i]));

        var next = from + take;
        if (next < rows.Count)
            Dispatcher.UIThread.Post(() => AppendRowsBatch(rows, next, generation), DispatcherPriority.Background);
    }

    /// <summary>把当前分类的行摆上去。</summary>
    private void ShowCategory()
    {
        if (!_ready || _category is null) return;

        var rows = RowsOf(_category);
        var any = rows.Count > 0;

        EntryListPanel.Children.Clear();
        _visuals.Clear();

        // ⚠️ 2026-12-12（性能）：一帧里把当前分类的所有行控件都建出来，
        //    在慢机器 / 冷启动时会把 UI 线程占住。分批喂给 UI 线程，
        //    每批之间让出一次，让看门狗/输入/绘制有机会跑。
        //    ⚠️ 用「快照 + 代数」防止分类快速切换时旧批次继续往新面板里塞行。
        var snapshot = rows.ToList();
        var generation = ++_renderGeneration;
        EntryListPanel.Children.AddRange(snapshot.Take(24).Select(BuildRowVisual));
        if (snapshot.Count > 24)
            Dispatcher.UIThread.Post(() => AppendRowsBatch(snapshot, 24, generation), DispatcherPriority.Background);

        EmptyPanel.IsVisible = !any;
        if (!any)
            EmptyText.Text = _category.IsOverview
                ? "这个根下没有可读的目录。"
                : $"「{_category.Label}」下没有找到可清理的缓存目录。";

        LoadingPanel.IsVisible = false;
        UpdateCountText();
        UpdateActionBar();
    }

    /// <summary>阶段 A 失败时的落地状态：收起转圈、给一句人话。</summary>
    private void ShowEmpty(string text)
    {
        _ready = false;
        LoadingPanel.IsVisible = false;
        EntryListPanel.Children.Clear();
        CleanBar.IsVisible = false;
        EmptyText.Text = text;
        EmptyPanel.IsVisible = true;
        CountLine.Text = "";
    }

    // ── 行控件 ────────────────────────────────────────────────────────

    private Control BuildRowVisual(AppDataRow row)
    {
        var grid = new Grid { MinHeight = 34, Margin = new Thickness(0, 2, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 复选框只在可清理分类下出现（只读体检那一层没有删除入口）。
        CheckBox? check = null;
        if (row.Cleanable)
        {
            check = new CheckBox
            {
                IsChecked = row.IsChecked,
                MinWidth = 0,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTip.SetTip(check, "勾选这一项");
            check.IsCheckedChanged += (_, _) =>
            {
                row.IsChecked = check.IsChecked == true;
                if (!_suppressCheckEvent) UpdateActionBar();
            };
            grid.Children.Add(check);
        }

        var glyph = new FontIcon
        {
            Glyph = row.Glyph, FontSize = 15, Opacity = 0.55,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(glyph, 1);
        grid.Children.Add(glyph);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 2);
        text.Children.Add(new TextBlock
        {
            Text = row.Name, FontSize = 14,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
        });
        var sub = new TextBlock
        {
            Text = row.Sub, FontSize = 12, Opacity = 0.6,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
        };
        ToolTip.SetTip(sub, row.Sub);
        text.Children.Add(sub);
        grid.Children.Add(text);

        var stats = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var sizeText = new TextBlock
        {
            Text = row.SizeText, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Right,
        };
        var countText = new TextBlock
        {
            Text = row.CountText, FontSize = 12, Opacity = 0.6,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        stats.Children.Add(sizeText);
        stats.Children.Add(countText);
        Grid.SetColumn(stats, 3);
        grid.Children.Add(stats);

        // 行尾：一朵透明的「⋯」。菜单里有「打开文件夹」，可清理的行多一项「清理」。
        var more = new Button
        {
            Width = 32, Height = 32, Padding = new Thickness(0),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Content = new FontIcon { Glyph = "\uE712", FontSize = 14 },
        };
        ToolTip.SetTip(more, "更多操作");
        more.Click += (_, _) => ShowRowMenu(more, row);
        Grid.SetColumn(more, 4);
        grid.Children.Add(more);

        var visual = new RowVisual
        {
            Row = row, SizeText = sizeText, CountText = countText, Check = check, More = more,
        };
        _visuals[row] = visual;

        // 行对象状态变化时同步文字（体积统计完 / 清理中）。
        // ⚠️ 行对象在各分类之间是共用的，而卡片每次切换分类都会重建：不做标记的话，
        //    来回切几次就会给同一行挂上几十个一模一样的处理器（只增不减，审计 P2 #33）。
        if (_subscribed.Add(row))
        {
            row.PropertyChanged += (_, e) =>
            {
                if (!_visuals.TryGetValue(row, out var v)) return;
                if (e.PropertyName == nameof(AppDataRow.SizeText)) v.SizeText.Text = row.SizeText;
                if (e.PropertyName == nameof(AppDataRow.CountText)) v.CountText.Text = row.CountText;
            };
        }

        return grid;
    }

    private void RefreshRowVisual(AppDataRow row)
    {
        if (!_visuals.TryGetValue(row, out var v)) return;
        v.SizeText.Text = row.SizeText;
        v.CountText.Text = row.CountText;
    }

    // ── 批量选择（底部动作条） ──────────────────────────────────────────

    /// <summary>批量改写勾选时把逐行的刷新压住：几百项全选时不至于刷几百次动作条。</summary>
    private bool _suppressCheckEvent;

    private void SelectAll_Click(object? sender, RoutedEventArgs e)
    {
        if (_category is null || _category.IsOverview) return;

        // 只勾**能清**的：体积还在统计的那些不进选择区。
        _suppressCheckEvent = true;
        try
        {
            foreach (var row in RowsOf(_category))
            {
                row.IsChecked = row.CanClean;
                if (_visuals.TryGetValue(row, out var v) && v.Check is not null)
                    v.Check.IsChecked = row.IsChecked;
            }
        }
        finally
        {
            _suppressCheckEvent = false;
        }

        UpdateActionBar();
    }

    private void ClearSel_Click(object? sender, RoutedEventArgs e) => ClearAllChecks();

    /// <summary>
    /// 把所有行上的勾清掉。
    /// ⛔ 清的是**全部行**，不是当前分类那一屏 —— 切分类与清理收尾都要用它。
    /// </summary>
    private void ClearAllChecks()
    {
        _suppressCheckEvent = true;
        try
        {
            foreach (var row in _foldersLocal.Concat(_foldersRoaming).Concat(_clean))
            {
                row.IsChecked = false;
                if (_visuals.TryGetValue(row, out var v) && v.Check is not null)
                    v.Check.IsChecked = false;
            }
        }
        finally
        {
            _suppressCheckEvent = false;
        }

        UpdateActionBar();
    }

    private async void CleanSelected_Click(object? sender, RoutedEventArgs e)
    {
        try { await CleanSelected_ClickAsync(sender, e); }
        catch (Exception ex) { AppLog.Catch("appdata", "清理选中目录", ex); }
    }

    private async Task CleanSelected_ClickAsync(object? sender, RoutedEventArgs e)
    {
        var chosen = ChosenRows();
        if (chosen.Count == 0) return;
        await CleanAsync(chosen);
    }

    /// <summary>当前勾选里**真能清**的那些（还在统计体积、正在清理的不算）。</summary>
    private List<AppDataRow> ChosenRows() =>
        _category is null
            ? new List<AppDataRow>()
            : RowsOf(_category).Where(r => r.IsChecked && r.CanClean).ToList();

    /// <summary>刷新底部动作条。⛔ 只读体检分类、空分类、没准备好时整条藏起来。</summary>
    private void UpdateActionBar()
    {
        var show = _ready
                   && _category is { IsOverview: false }
                   && RowsOf(_category).Count > 0;

        CleanBar.IsVisible = show;
        if (!show) return;

        var chosen = ChosenRows();
        var size = chosen.Sum(r => Math.Max(0, r.Bytes));

        SelectAllButton.IsEnabled = !_busy;
        ClearSelButton.IsEnabled = !_busy && chosen.Count > 0;
        CleanSelectedButton.Content = chosen.Count > 0 ? $"清理选中 ({chosen.Count})" : "清理选中";
        CleanSelectedButton.IsEnabled = !_busy && chosen.Count > 0;

        CleanBarSummary.Text = chosen.Count == 0
            ? "勾选左侧复选框可一次处理多项。"
            : $"已选 {chosen.Count} 项" + (size > 0 ? $" · 合计约 {AppLog.Size(size)}" : "");
    }

    // ── 行尾菜单 ────────────────────────────────────────────────────────

    /// <summary>
    /// 行尾「⋯」—— 弹出这一行的操作。
    /// 顺序固定：**三项只读动作在前**，分隔线之后才是「清理」。
    /// </summary>
    private void ShowRowMenu(Control anchor, AppDataRow row)
    {
        var flyout = new MenuFlyout();

        var copy = new MenuItem { Header = "复制完整路径" };
        copy.Click += (_, _) => _ = CopyPathAsync(row);
        flyout.Items.Add(copy);

        // 「打开文件夹」对所有行都开放 —— 只读体检行尤其需要。
        var open = new MenuItem { Header = "打开文件夹" };
        open.Click += (_, _) => _ = OpenFolderAsync(row);
        flyout.Items.Add(open);

        // 「搜索」：查的是**完整路径**（不附加任何后缀）。
        var search = new MenuItem { Header = "在网上搜索完整路径" };
        search.Click += (_, _) => _ = SearchAsync(row);
        flyout.Items.Add(search);

        // 「清理」只有白名单命中的行才有（⛔ 只读项永远不出这一项）
        if (row.CanClean && row.Entry is not null)
        {
            flyout.Items.Add(new Separator());

            var clean = new MenuItem { Header = "清理" };
            clean.Click += (_, _) => _ = CleanAsync(new[] { row });
            flyout.Items.Add(clean);
        }

        flyout.ShowAt(anchor);
    }

    // ── 打开所在目录 / 复制路径 / 搜索（三个只读动作） ──────────────────

    private async Task OpenFolderAsync(AppDataRow row)
    {
        if (AppDataScan.OpenInExplorer(row.MeasuredPath)) return;

        await InfoAsync("没能打开", $"「{row.Name}」这个目录可能已经不在了，点「重新扫描」刷新一下。");
    }

    private async Task CopyPathAsync(AppDataRow row)
    {
        if (CopyText(row.MeasuredPath)) return;

        await InfoAsync("没能复制", "写入剪贴板失败，详情见日志。");
    }

    private async Task SearchAsync(AppDataRow row)
    {
        if (SearchOnline(row.MeasuredPath)) return;

        await InfoAsync("没能打开浏览器",
            "本机可能没有可用的默认浏览器。可以手动复制路径后在搜索框里查：" + row.MeasuredPath);
    }

    /// <summary>复制到剪贴板。</summary>
    private bool CopyText(string text)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null) return false;
            _ = clipboard.SetTextAsync(text);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Exception("appdata", ex, $"复制路径到剪贴板｜路径={text}");
            return false;
        }
    }

    /// <summary>
    /// 用**系统默认浏览器**去 Bing 搜这个目录。
    /// 查询词必须是完整路径本身，不做任何加工。
    /// </summary>
    private static bool SearchOnline(string fullPath)
    {
        var url = "https://www.bing.com/search?q=" + Uri.EscapeDataString(fullPath);

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Exception("appdata", ex, $"用浏览器搜索｜关键词={fullPath}");
            return false;
        }
    }

    // ── 清理 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 清理一批目录。
    /// ⛔ 行菜单里的「清理」和底部动作条的「清理选中」**走的是同一个方法**。
    /// </summary>
    private async Task CleanAsync(IReadOnlyList<AppDataRow> rows)
    {
        if (_busy) return;

        var work = rows.Where(r => r.CanClean && r.Entry is not null).ToList();
        if (work.Count == 0) return;

        // 占用检测：这批涉及哪几类就问哪几类，别按行重复问
        var running = work.Select(r => r.Entry!.Kind)
                          .Distinct()
                          .SelectMany(AppDataScan.RunningApps)
                          .Distinct(StringComparer.OrdinalIgnoreCase)
                          .ToList();

        var total = work.Sum(r => Math.Max(0, r.Bytes));
        var fileCount = work.Sum(r => Math.Max(0, r.Files));

        var dialog = new ContentDialog
        {
            Title = work.Count == 1 ? $"清理「{work[0].Name}」？" : $"清理选中的 {work.Count} 个目录？",
            Content = BuildConfirmBody(work, total, fileCount, running),
            PrimaryButtonText = "清理",
            CloseButtonText = "取消",
            // ⚠️ 默认落在「取消」：删的是别人的数据，别让一个回车就动手
            DefaultButton = ContentDialogButton.Close,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        _busy = true;
        RescanButton.IsEnabled = false;
        CategoryBox.IsEnabled = false;
        UpdateActionBar();                       // 让三颗按钮一起变灰

        var okCount = 0;
        var partialCount = 0;   // 删掉了一部分、但有文件被占用跳过（见下面判定）
        var failCount = 0;
        var skipped = 0;
        var freed = 0L;
        var notes = new List<string>();
        var partialNotes = new List<string>();   // 「清掉一部分」的目录名，单独一张单子（别混进失败清单）

        // 登记一条清理任务，进度与结局都回报给「任务进行」（自上游 1.8）。
        // 为什么：清一个几百 MB 的缓存目录要几十秒，用户一旦切走页面，这边就只剩一个空壳，
        // 既看不到跑到哪、也不知道有没有完成。
        var totalBytes = Math.Max(1, work.Sum(r => Math.Max(0, r.Bytes)));
        var task = Services.DownloadManager.Current.TrackCleanup(
            work.Count == 1 ? $"清理「{work[0].Name}」" : $"清理 {work.Count} 个缓存目录", totalBytes);

        // 只有清理线程在写这两个量，所以不需要 Interlocked；节流到 120ms 一次，
        // 否则一个几万文件的小目录会把绑定刷爆。
        long deletedBytes = 0;
        long lastReportTick = 0;

        // ⚠️ 用全局 UI 调度器而不是页面自己的：清理跑起来之后用户很可能切去别的页面，
        //    这一页一旦不在可视化树里，它自己的调度就不可靠了 —— 进度会停在半路，
        //    而清理其实还在后台跑。Dispatcher.UIThread 在整个进程里都在。
        void OnBytesDeleted(long n)
        {
            deletedBytes += n;

            var tick = Environment.TickCount64;
            if (tick - lastReportTick < 120) return;
            lastReportTick = tick;

            var snapshot = deletedBytes;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                Services.DownloadManager.Current.ReportCleanupProgress(task, snapshot, totalBytes));
        }

        foreach (var row in work)
        {
            row.Busy = true;
            var before = Math.Max(0, row.Bytes);

            try
            {
                // ⚠️ **串行**跑：这是秒级动作，几条并行没有意义。
                var entry = row.Entry!;
                var outcome = await Task.Run(() => AppDataScan.Clean(entry, CancellationToken.None, OnBytesDeleted));

                // 清完重新量一次，把新体积如实显示出来
                var (bytes, files) = await Task.Run(() => AppDataScan.Measure(row.MeasuredPath, CancellationToken.None));
                row.Bytes = bytes;
                row.Files = files;

                if (outcome.Ok)
                {
                    okCount++;
                    skipped += outcome.Skipped;
                    freed += before - bytes;
                    row.Status = outcome.Skipped > 0 ? $"已清空（跳过 {outcome.Skipped} 项）" : "已清空";
                }
                else if (outcome.Cleaned > 0)
                {
                    // 「删掉一部分、剩下被占用」不算失败：只要清理有实际产出，任务就不标记为未完成。
                    partialCount++;
                    skipped += outcome.Skipped;
                    freed += before - bytes;
                    row.Status = $"部分清理（跳过 {outcome.Skipped} 项）";
                    partialNotes.Add($"「{row.Name}」：{outcome.Message}");
                }
                else
                {
                    failCount++;
                    row.Status = "";
                    notes.Add($"「{row.Name}」：{outcome.Message}");
                }
            }
            catch (Exception ex)
            {
                failCount++;
                row.Status = "";
                AppLog.Fail("appdata", ex, $"清理目录｜目录={row.Name}");
                notes.Add($"「{row.Name}」：遇到错误，详情见日志。");
            }
            finally
            {
                row.Busy = false;
            }
        }

        _busy = false;
        RescanButton.IsEnabled = true;
        CategoryBox.IsEnabled = true;

        // 任务收尾：清干净或「部分清掉」都算完成（剩下那几个被占用的文件，页面结果框里会说清），
        // 只有整个目录一个文件都没删掉才算未完成。
        if (failCount == 0 && (okCount > 0 || partialCount > 0))
            Services.DownloadManager.Current.CompleteCleanup(task, freed);
        else
            Services.DownloadManager.Current.FailExternal(task,
                failCount > 0 ? $"{failCount} 个目录未能完成" : "没有可清理的内容");

        // ⛔ 走 ShowCategory 而不是就地改：清完体积变小，计数行、下拉里的数字、动作条都要跟着重算。
        ClearAllChecks();
        ShowCategory();
        RefreshCounts();

        await InfoAsync(failCount == 0 && partialCount == 0 ? "清理完成" : "部分完成",
            BuildResultBody(okCount, partialCount, failCount, freed, skipped, notes, partialNotes));
    }


    // ── Hub AI ───────────────────────────────────────────────────────────

    /// <summary>
    /// Hub AI 入口：弹出提问浮层。
    /// 浮层是公共控件（Controls/HubAiFlyout），与「软件下载」页同一份 —— 别在页面里再写一套。
    /// </summary>
    private void HubAiEntry_Click(object? sender, RoutedEventArgs e) => AiFlyout.Toggle();

    /// <summary>
    /// 给浮层准备这一页的现场数据。
    /// <para>
    /// 每次发消息时现采：清单里的体积是后台一个个填进来的、勾选会变、分类会切，
    /// 提前算好存着的必然是旧数。这里只做内存里的投影，不碰磁盘，开销可以忽略。
    /// </para>
    /// </summary>
    private PageContextDoc BuildAiContext()
    {
        var doc = new PageContextDoc(
            "AppData 管理",
            "这一页统计 AppData 下各项的体积，并允许清理命中白名单的缓存目录。" +
            "用户问「哪个占地方」「这个能不能删」「删了有什么影响」时，直接引用下面清单里的数字与说明回答；" +
            "界面上的体积单位是程序算好的，不要自己换算。");

        var cleanBytes = _clean.Sum(r => Math.Max(r.Bytes, 0));
        var localBytes = _foldersLocal.Sum(r => Math.Max(r.Bytes, 0));
        var roamingBytes = _foldersRoaming.Sum(r => Math.Max(r.Bytes, 0));

        doc.Add("状态", new
        {
            目录结构已读取 = _ready,
            体积统计中 = _measuring,
            正在清理 = _busy,
            当前分类 = _category?.Label ?? "",
        });

        doc.Add("统计", new
        {
            本地一级目录数 = _foldersLocal.Count,
            本地一级目录合计 = new { bytes = localBytes, text = AppLog.Size(localBytes) },
            漫游一级目录数 = _foldersRoaming.Count,
            漫游一级目录合计 = new { bytes = roamingBytes, text = AppLog.Size(roamingBytes) },
            可清理项数 = _clean.Count,
            可清理合计 = new { bytes = cleanBytes, text = AppLog.Size(cleanBytes) },
            已勾选可清理项 = _clean.Count(r => r.IsChecked && r.CanClean),
            已勾选合计 = new
            {
                bytes = _clean.Where(r => r.IsChecked && r.CanClean).Sum(r => Math.Max(r.Bytes, 0)),
                text = AppLog.Size(_clean.Where(r => r.IsChecked && r.CanClean).Sum(r => Math.Max(r.Bytes, 0))),
            },
        });

        // 清单限 40 条：全量列出会超出上下文预算，40 条已覆盖绝大部分体积
        const int take = 40;
        doc.Add("可清理项（按体积降序）", _clean.Take(take).Select(r => new
        {
            名称 = r.Name,
            卷 = r.Entry is null ? "" : (r.Entry.Zone == AppDataZone.Local ? "本地" : "漫游"),
            类别 = AppDataLook.LabelOf(r.Kind),
            bytes = Math.Max(r.Bytes, 0),
            大小 = r.SizeText,
            文件数 = r.Files,
            路径 = r.Entry?.FullPath ?? "",
            说明 = r.Sub,
            已勾选 = r.IsChecked,
        }).ToList());

        if (_clean.Count > take)
        {
            var rest = _clean.Skip(take).ToList();
            doc.Add("未尽的可清理项", new
            {
                条数 = rest.Count,
                合计 = new { bytes = rest.Sum(r => Math.Max(r.Bytes, 0)), text = AppLog.Size(rest.Sum(r => Math.Max(r.Bytes, 0))) },
                说明 = "下面这些没有逐条列出；用户问到具体某一项时，可以让他先在界面上按名称找一下",
                名称 = rest.Take(30).Select(r => r.Name).ToList(),
            });
        }

        doc.Add("本地一级目录（体积前 12，只读体检项，不提供清理）",
            _foldersLocal.Take(12).Select(r => new { 名称 = r.Name, 大小 = r.SizeText, 文件数 = r.Files }).ToList());

        doc.Add("漫游一级目录（体积前 12，只读体检项，不提供清理）",
            _foldersRoaming.Take(12).Select(r => new { 名称 = r.Name, 大小 = r.SizeText, 文件数 = r.Files }).ToList());

        doc.Action("清理勾选的项", "只清理命中白名单的缓存目录，逐项报告成功/跳过");
        doc.Action("全选", "把当前分类下可清理的项全部勾上");
        doc.Action("重新扫描", "重读目录结构并重新统计体积");

        if (_measuring)
            doc.Say("体积还在后台逐个统计，界面上有「统计中…」的行就是还没算完的，这些项的数字不可引用");

        return doc;
    }
}
