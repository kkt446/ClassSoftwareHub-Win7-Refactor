using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

/// <summary>分类下拉里的一项。</summary>
public sealed class CategoryOption
{
    public CategoryOption(AppCategory category, string glyph, string label, int count)
    {
        Category = category;
        Glyph = glyph;
        Label = label;
        Count = count;
    }

    public AppCategory Category { get; }
    public string Glyph { get; }
    public string Label { get; }
    public int Count { get; }

    public string CountText => Count.ToString("N0");
}

/// <summary>列表里的一行（把 <see cref="InstalledApp"/> 翻译成界面要的样子）。</summary>
public sealed class UninstallRow
{
    private IImage? _icon;
    private bool _iconResolved;

    public UninstallRow(InstalledApp app)
    {
        App = app;
        Name = app.Name;
        Version = app.Version;
        CategoryText = AppCategoryLook.LabelOf(app.Category);

        // 副标题：发布者。都取不到就退一步 —— 商店包的位置是 C:\Program Files\WindowsApps\…（一长串），
        // 不如显示包标识来得可读。
        var bits = new List<string>();
        var publisher = FriendlyPublisher(app.Publisher);
        if (publisher.Length > 0) bits.Add(publisher);
        if (bits.Count == 0 && app.PackageFullName.Length > 0)
            bits.Add(app.PackageFullName.Split('_')[0]);
        if (bits.Count == 0 && app.Location.Length > 0) bits.Add(app.Location);
        Sub = string.Join(" · ", bits);

        CanUninstall = AppUninstaller.CanUninstall(app);
        ActionTip = AppUninstaller.IsSelf(app) ? "该条目为本程序自身，不提供卸载"
            : AppUninstaller.IsProtected(app) ? "该条目为 Windows 系统组件，不提供卸载"
            : CanUninstall ? $"卸载「{app.Name}」"
            : "该记录未提供卸载命令，需手动处理";
    }

    public InstalledApp App { get; }
    public string Name { get; }
    public string Version { get; }
    public string Sub { get; }
    public bool CanUninstall { get; }
    public string ActionTip { get; }
    public string CategoryText { get; }

    /// <summary>软件自己的图标。**惰性取**：第一次被界面问到才去掏。</summary>
    public IImage? Icon
    {
        get
        {
            if (!_iconResolved)
            {
                _iconResolved = true;
                _icon = AppIconService.Get(App.IconPath);
            }

            return _icon;
        }
    }

    /// <summary>掏不到图标时的占位字形 —— 按分类给。</summary>
    public string PlaceholderGlyph => AppCategoryLook.GlyphOf(App.Category);

    /// <summary>发布者友好化：注册表里偶尔直接塞的是证书主题（CN=Microsoft Corporation, O=…），取 CN= 后面那一截。</summary>
    private static string FriendlyPublisher(string raw)
    {
        if (raw.Length == 0) return "";
        if (!raw.StartsWith("CN=", StringComparison.OrdinalIgnoreCase)) return raw;

        var s = raw[3..];
        var comma = s.IndexOf(',');
        return (comma > 0 ? s[..comma] : s).Trim();
    }
}

/// <summary>
/// 应用卸载页（挂在「实验性功能」下）。
///
/// 主题是「以软件下载起步的程序，也管卸载」—— 把本机装了什么列出来，能直接卸。
/// 扫描走 <see cref="InstalledApps"/>，卸载走 <see cref="AppUninstaller"/>。
///
/// ⚠️ 扫描一定要丢后台：要遍历三个注册表视图的几百个键。
/// ⛔ 系统组件**永远不露**操作入口（后端两道闸 + 界面不给入口）。
/// </summary>
public partial class UninstallPage : Platform.PageBase
{
    private List<UninstallRow> _all = new();
    private AppCategory _category = AppCategory.Desktop;
    private bool _ready;
    private bool _loading;
    private bool _busy;

    /// <summary>残留状态：当前摆出来的那些行。</summary>
    private readonly List<LeftoverRowVm> _leftoverRows = new();

    /// <summary>残留状态：这次卸的是哪个软件（清理记录里要写）。</summary>
    private string _leftoverAppName = "";

    /// <summary>当前筛出来、真正摆在页上的那些行（给 Hub AI 当现场数据）。</summary>
    private List<UninstallRow> _shown = new();

    public UninstallPage()
    {
        InitializeComponent();

        // 两侧留白 / 标题行上的滚轮也转给列表（见 Core/WheelRelay.cs），在挂树后接线。
        AttachedToVisualTree += (_, _) => _ = LoadAsync();

        // AI 入口跟着「设置 → 启用 Hub AI」总闸走（与「软件下载」「AppData 管理」一致）。
        HubAiEntry.IsVisible = App.Settings.Current.HubAiEnabled;

        // 浮层每次提问都来取一份现场数据（见 BuildAiContext）
        AiFlyout.ContextProvider = BuildAiContext;
    }

    // ══════════════════════════════════════════════════════
    //  扫描
    // ══════════════════════════════════════════════════════

    private async Task LoadAsync()
    {
        if (_loading) return;
        _loading = true;

        LoadingPanel.IsVisible = true;
        AppListPanel.Children.Clear();
        EmptyPanel.IsVisible = false;
        RescanButton.IsEnabled = false;
        CountLine.Text = "正在扫描…";

        try
        {
            var apps = await Task.Run(() =>
            {
                var list = new List<InstalledApp>();
                list.AddRange(InstalledApps.Enumerate());              // 「程序和功能」
                list.AddRange(InstalledApps.EnumerateStorePackages()); // 商店应用
                return list.OrderBy(a => a.Name, StringComparer.CurrentCulture).ToList();
            });

            _all = apps.Select(a => new UninstallRow(a)).ToList();
            _ready = true;

            FillCategories();   // 计数在这会儿才算得出来
            ApplyFilter();

            // 图标预热：把"读文件掏图标"那一半丢后台先跑掉。
            _ = Task.Run(() =>
            {
                foreach (var a in apps) AppIconService.Prewarm(a.IconPath);
            });
        }
        catch (Exception ex)
        {
            AppLog.Exception("uninstall", ex, "扫描已安装软件");
            _all.Clear();
            _ready = true;
            AppListPanel.Children.Clear();
            EmptyPanel.IsVisible = true;
            EmptyText.Text = "扫描失败，请点击「重新扫描」后重试。";
            CountLine.Text = "";
        }
        finally
        {
            LoadingPanel.IsVisible = false;
            RescanButton.IsEnabled = true;
            _loading = false;
        }
    }

    /// <summary>把四个分类灌进下拉（带各自计数）。</summary>
    private void FillCategories()
    {
        var wanted = _category;

        var options = AppCategoryLook.Order
            .Select(c => new CategoryOption(c, AppCategoryLook.GlyphOf(c), AppCategoryLook.LabelOf(c),
                                           _all.Count(r => r.App.Category == c)))
            .ToList();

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
            panel.Children.Add(new TextBlock
            {
                Text = option.CountText, FontSize = 12, Opacity = 0.6,
                VerticalAlignment = VerticalAlignment.Center,
            });

            CategoryBox.Items.Add(new ComboBoxItem { Content = panel, Tag = option });
        }

        // 优先沿用用户当前选的那一类；重扫后那一类若空了，退到第一个有内容的；
        // 全空（本机什么都没扫到）就停在第一项，别把下拉搞成空白。
        var pick = options.FirstOrDefault(o => o.Category == wanted)
                   ?? options.FirstOrDefault(o => o.Count > 0)
                   ?? options[0];

        CategoryBox.SelectedIndex = options.IndexOf(pick);
        _category = pick.Category;
    }

    private void ApplyFilter()
    {
        if (!_ready) return;   // 构造期 TextChanged / SelectionChanged 也会进来，那时还没数据

        var key = SearchBox.Text?.Trim() ?? "";
        var catName = AppCategoryLook.LabelOf(_category);

        var shown = _all
            .Where(r => r.App.Category == _category)
            .Where(r => key.Length == 0 ||
                        r.Name.Contains(key, StringComparison.CurrentCultureIgnoreCase) ||
                        r.Sub.Contains(key, StringComparison.CurrentCultureIgnoreCase))
            .ToList();

        AppListPanel.Children.Clear();
        foreach (var row in shown)
            AppListPanel.Children.Add(BuildAppRow(row));

        // 这一页的 AI 知道装了什么：清单存下来，提问时现采成 JSON（见 BuildAiContext）
        _shown = shown;

        if (_all.Count == 0)
        {
            CountLine.Text = "未扫描到已安装的软件";
        }
        else if (key.Length > 0)
        {
            CountLine.Text = $"共 {_all.Count} 个应用 · 在{catName}中筛出 {shown.Count} 个";
        }
        else if (_category == AppCategory.System)
        {
            // 只读的一类：把"为什么没有卸载键"写在计数这行，省得用户找
            CountLine.Text = $"共 {_all.Count} 个应用 · {catName} {shown.Count} 个 · 系统组件，不提供卸载";
        }
        else
        {
            CountLine.Text = $"共 {_all.Count} 个应用 · {catName} {shown.Count} 个";
        }

        var empty = shown.Count == 0;
        EmptyPanel.IsVisible = empty;

        if (empty)
        {
            EmptyText.Text = _all.Count == 0
                ? "没有扫描到已安装的软件。"
                : key.Length == 0
                    ? $"「{catName}」这一类目前没有内容。"
                    : $"「{catName}」里没有名称或发布者包含「{key}」的应用。";
        }
    }

    private void Search_Changed(object? sender, TextChangedEventArgs e) => ApplyFilter();

    private void Category_Changed(object? sender, SelectionChangedEventArgs e)
    {
        // ⚠️ 重建下拉内容时 SelectedItem 会先变 null 再变新项 —— 那一下忽略掉
        if (CategoryBox.SelectedItem is not ComboBoxItem item || item.Tag is not CategoryOption option) return;
        _category = option.Category;
        ApplyFilter();
    }

    private void Rescan_Click(object? sender, RoutedEventArgs e) => _ = LoadAsync();

    // ══════════════════════════════════════════════════════
    //  应用列表的行
    // ══════════════════════════════════════════════════════

    private Control BuildAppRow(UninstallRow row)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2), MinHeight = 48 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 图标：能掏到就用软件自己的（多数人认图不认字），掏不到退成分类占位字形。
        var iconHost = new Grid { Width = 32, Height = 32, VerticalAlignment = VerticalAlignment.Center };
        var icon = row.Icon;
        if (icon is not null)
        {
            iconHost.Children.Add(new Image
            {
                Source = icon, Width = 32, Height = 32, Stretch = Stretch.Uniform,
            });
        }
        else
        {
            iconHost.Children.Add(new FontIcon
            {
                Glyph = row.PlaceholderGlyph, FontSize = 16, Opacity = 0.4,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        grid.Children.Add(iconHost);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 1);
        text.Margin = new Thickness(12, 0, 0, 0);
        text.Children.Add(new TextBlock
        {
            Text = row.Name, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
        });
        var sub = new TextBlock
        {
            Text = row.Sub, FontSize = 12, Opacity = 0.6,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
        };
        ToolTip.SetTip(sub, row.Sub);
        text.Children.Add(sub);
        grid.Children.Add(text);

        var version = new TextBlock
        {
            Text = row.Version, FontSize = 12, Opacity = 0.6,
            Margin = new Thickness(14, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(version, 2);
        grid.Children.Add(version);

        // 行尾：一朵透明的 ⋯，点开才是「卸载」。⛔ 系统组件连这朵都不给。
        if (row.CanUninstall)
        {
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
            more.Click += (_, _) => ShowAppMenu(more, row);
            Grid.SetColumn(more, 3);
            grid.Children.Add(more);
        }

        return grid;
    }

    /// <summary>行尾「⋯」菜单：手建，用闭包直接捕获这一行。</summary>
    private void ShowAppMenu(Control anchor, UninstallRow row)
    {
        if (!row.CanUninstall) return;

        var uninstall = new MenuItem { Header = "卸载" };
        uninstall.Click += (_, _) => _ = UninstallAsync(row);

        var flyout = new MenuFlyout();
        flyout.Items.Add(uninstall);
        flyout.ShowAt(anchor);
    }

    // ══════════════════════════════════════════════════════
    //  卸载
    // ══════════════════════════════════════════════════════

    private async Task UninstallAsync(UninstallRow row)
    {
        if (_busy) return;

        var dialog = new ContentDialog
        {
            Title = $"卸载「{row.Name}」？",
            Content = BuildConfirmBody(row),
            PrimaryButtonText = "卸载",
            CloseButtonText = "取消",
            // ⚠️ 默认落在「取消」上：这是不可逆操作，别让一个回车就卸掉东西
            DefaultButton = ContentDialogButton.Close,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        _busy = true;
        RescanButton.IsEnabled = false;
        SearchBox.IsEnabled = false;
        CategoryBox.IsEnabled = false;
        CountLine.Text = $"正在卸载「{row.Name}」…";

        try
        {
            // 卸载 + 残留体检（前后两份浅层快照求差集，见 Services/AppUninstaller.UninstallAndScanAsync）
            var run = await AppUninstaller.UninstallAndScanAsync(row.App);

            // 卸载程序退出了不等于登记表就更新了（有些要等一两拍）→ 稍等再重扫
            await Task.Delay(1200);
            await LoadAsync();

            // ⚠️ 提示必须放在 LoadAsync **之后** —— 它会把 CountLine 重写成统计值
            if (!run.Outcome.Started)
            {
                CountLine.Text = run.Outcome.Message;
                await InfoAsync("无法启动卸载程序",
                    run.Outcome.Message
                    + "\n\n可以改用系统「设置 → 应用」来卸载；"
                    + "也可以确认该软件的卸载程序是否仍在其安装目录中。");
                return;
            }

            var stillThere = _all.Any(r =>
                string.Equals(r.Name, row.Name, StringComparison.CurrentCultureIgnoreCase));
            var stillThereNote =
                $"「{row.Name}」仍存在于已安装列表：卸载可能已取消、失败，或需重启后方可完成。"
                + "为避免误删其正在使用的数据，本次不执行残留清理。";

            if (!run.Scanned)
            {
                // 没做体检（超时 / 用户取消了 UAC 之后的回落）—— 如实说，别假装"没有残留"
                CountLine.Text = run.Outcome.Message;
                await InfoAsync("未能完成残留检查",
                    run.Outcome.Message + "\n\n本次没有检查残留，也没有移除任何东西。");
                return;
            }

            if (stillThere)
            {
                // ⛔⛔ 卸载记录**还在**（卸载被取消 / 失败 / 要重启才生效）⇒ 一律不进残留状态。
                //     这时候"名字对得上的痕迹"里有一大半是这个软件**正在用的活数据**，
                //     清掉就等于把一个还在装的软件拆坏。
                CountLine.Text = stillThereNote;
                await InfoAsync("卸载未完成", stillThereNote);
                return;
            }

            if (run.Leftovers.Count == 0)
            {
                // ⚠️ 措辞是「没有扫描到」，⛔ 不是「没有」。
                CountLine.Text = $"「{row.Name}」已卸载 · 没有扫描到残留";
                await InfoAsync("卸载完成",
                    $"「{row.Name}」已卸载，没有扫描到残留的文件或注册表项。\n\n"
                    + "如需一并查看它留在 AppData 里的缓存目录，可以到「AppData 管理」中查找。");
                return;
            }

            EnterLeftoverState(row.Name, run.Leftovers);
        }
        finally
        {
            _busy = false;
            RescanButton.IsEnabled = true;
            SearchBox.IsEnabled = true;
            CategoryBox.IsEnabled = true;
        }
    }

    /// <summary>一句话的提示框（四种不进入残留确认的结局都要有看得见的落点）。</summary>
    private async Task InfoAsync(string title, string body)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = body, FontSize = 13, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "关闭",
        };
        await dialog.ShowAsync();
    }

    // ══════════════════════════════════════════════════════
    //  状态二：卸载残留确认
    // ══════════════════════════════════════════════════════

    private sealed class LeftoverRowVm
    {
        public LeftoverItem Item { get; }
        public CheckBox Check { get; }

        public LeftoverRowVm(LeftoverItem item, CheckBox check)
        {
            Item = item;
            Check = check;
        }
    }


    private static void OpenInExplorer(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppLog.Exception("uninstall", ex, $"打开所在文件夹｜路径={path}");
        }
    }

    /// <summary>在资源管理器里**选中**这个文件/文件夹（不是打开它）。</summary>
    private static void RevealInExplorer(string path)
    {
        try
        {
            var args = Directory.Exists(path) ? $"\"{path}\"" : $"/select,\"{path}\"";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = args,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppLog.Exception("uninstall", ex, $"在资源管理器中定位｜路径={path}");
        }
    }

    private void CopyText(string text)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            _ = clipboard?.SetTextAsync(text);
        }
        catch (Exception ex)
        {
            AppLog.Exception("uninstall", ex, "复制路径到剪贴板");
        }
    }

    // ══════════════════════════════════════════════════════
    //  说明 / 确认框正文
    // ══════════════════════════════════════════════════════


    // ── Hub AI ───────────────────────────────────────────────────────────

    /// <summary>
    /// Hub AI 入口：弹出提问浮层。
    /// 浮层是公共控件（Controls/HubAiFlyout），别在这一页再写一套动画与发送逻辑。
    /// </summary>
    private void HubAiEntry_Click(object? sender, RoutedEventArgs e) => AiFlyout.Toggle();

    /// <summary>
    /// 给浮层准备这一页的现场数据。
    /// <para>
    /// 这一页要知道的是"本机到底装了什么、哪些能卸" —— 注册表扫描很贵，模型自己调工具查
    /// 既慢又容易只查一半，现成清单直接给它最省事。
    /// </para>
    /// </summary>
    private PageContextDoc BuildAiContext()
    {
        var doc = new PageContextDoc(
            "应用卸载",
            "这一页列出本机已安装的软件，并提供卸载与残留清理。" +
            "「我装了什么」「这个能不能卸」「系统组件为什么没有卸载键」这类问题，直接按下表回答。");

        doc.Add("状态", new
        {
            正在扫描 = _loading,
            正在执行卸载或清理 = _busy,
            已安装总数 = _all.Count,
            当前分类 = AppCategoryLook.LabelOf(_category),
            当前分类key = _category.ToString(),
            当前显示 = _shown.Count,
            分类分布 = _all.GroupBy(r => r.App.Category)
                           .ToDictionary(g => AppCategoryLook.LabelOf(g.Key), g => g.Count()),
        });

        // 清单给 30 条：本机装了上百款，全塞读不动，30 条够模型说清"装了什么"
        doc.Add("当前分类下的软件（前 30 个）", _shown.Take(30).Select(r => new
        {
            r.Name,
            版本 = r.App.Version,
            发布者 = r.App.Publisher,
            类别 = r.CategoryText,
            可卸载 = r.CanUninstall,
            商店应用 = r.App.IsStore,
            卸载方式 = r.App.IsStore ? "按包名走 PackageManager" :
                       r.App.QuietUninstallString.Length > 0 ? "静默卸载命令" :
                       r.App.UninstallString.Length > 0 ? "注册表卸载命令" : "无（需手动处理）",
        }).ToList());

        if (_shown.Count > 30)
            doc.Add("其余软件", new
            {
                条数 = _shown.Count - 30,
                名称 = _shown.Skip(30).Select(r => r.Name).ToList(),
            });

        doc.Action("卸载", "逐条确认后执行对应的卸载命令");
        doc.Action("清理残留", "卸载后扫一遍残留目录与注册表项，可勾选删除");
        doc.Action("重新扫描", "重读注册表与商店包，刷新清单");

        if (_leftoverRows.Count > 0)
        {
            doc.Add("残留清理中的软件", new
            {
                软件 = _leftoverAppName,
                残留条目数 = _leftoverRows.Count,
                条目 = _leftoverRows.Take(20).Select(r => new { 名称 = r.Item.Name, 路径 = r.Item.DisplayPath }).ToList(),
            });
        }

        if (_all.Count == 0)
            doc.Say("还没扫描到已安装的软件（可能还在扫描，或读取注册表被安全软件拦了）");

        return doc;
    }
}
