using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

/// <summary>
/// 随机抽号（对齐网页版 tools/PickNumberTool.vue）：
/// 加密随机抽号（Fisher–Yates）+ 滚动动画 + 不重复记录（本地存档）+ 公平性自检（2 万次直方图 + 卡方）+ 随机分组。
/// 2026-09-27（Nick）：抽取对象可以是号码范围，也可以是导入的班级名单（Excel / txt）。
/// 2026-09-29（Nick）：名单要能预览、能就地改名、能导出回 Excel / txt —— 见 Views\RosterEditorDialog。
/// </summary>
public sealed partial class PickNumberToolPage : PageBase
{
    private const int RollTicks = 16;
    private const int FairTotal = 20000;

    private static readonly string[] GroupModeItems = { "按组数（分成 N 组）", "按人数（每组 N 人）" };

    private readonly DispatcherTimer _rollTimer;
    private readonly List<int> _used = new();
    private List<int> _pending = new();
    private int _ticks;
    private bool _ready;
    private bool _updating;   // RefreshHints 正在改控件（改 Maximum 会连带触发 ValueChanged，得挡掉）

    // ── 名单模式（2026-09-27 Nick 提）──
    private readonly List<string> _roster = new();
    private readonly List<string> _usedNames = new();
    private List<string> _pendingNames = new();
    private string _rosterSource = "";   // 导入时的文件名，只用来显示
    private int _savedMode;              // 从存档读出来的模式，铺完控件才生效
    private string _groupText = "";      // 最近一次分组结果的纯文本（给「复制结果」用）

    private double _nameScale = 1.0;     // 结果字号的缩放系数（2026-10-06 滑块可调；2026-10-07 上限提到 3.0，号码也吃它）
    private List<string>? _lastNames;     // 最近一次（非滚动中）展示的名单，滑块改字号时重绘用
    private List<int>? _lastNumbers;     // 同上，号码模式（2026-10-07：号码也吃缩放）

    // ── 滚动性能（2026-10-09，真机反馈"抽号偶尔卡一下"）──
    // 原实现每个 tick 都把 ResultHost 清空重建：TextBlock/Grid 全新分配 + 视觉树/逻辑树重挂 +
    // 样式重新应用，16 个 tick 连续重建大字号结果树，是卡顿的主要来源。
    // 现在结构不变时复用既有 TextBlock，每 tick 只改 Text / FontSize / Opacity；
    // 结构（名单 / 号码、单抽 / 多抽、个数、单抽可用宽）变化才整组重建。
    private readonly List<TextBlock> _resultBlocks = new();
    private string? _resultLayoutKey;    // 当前结果区的结构签名

    /// <summary>
    /// 滚动动画专用的轻量随机数：每个 tick 只负责"看起来在滚"，不产生结果，
    /// 没必要走加密随机。最终抽中的结果与公平性自检仍然全部出自加密随机（<see cref="RandInt"/>）。
    /// </summary>
    private static readonly Random RollRandom = new();

    public PickNumberToolPage()
    {
        InitializeComponent();

        // 两侧留白 / 标题行上的滚轮也转给内容区（见 Core/WheelRelay.cs）：

        // 原版 DispatcherQueue.CreateTimer() + IsRepeating=true → DispatcherTimer 天生重复
        _rollTimer = new DispatcherTimer();
        _rollTimer.Interval = TimeSpan.FromMilliseconds(65);
        _rollTimer.Tick += (_, _) => RollTick();

        // 离开页面把抽号滚动停掉（并恢复按钮状态，回来还能继续用）
        Unloaded += (_, _) => CancelRoll();

        foreach (var item in GroupModeItems) GroupModeBox.Items.Add(item);
        GroupModeBox.SelectedIndex = 0;

        LoadConfig();

        // 抽取对象：两条 Checked 已经挂在 XAML 上（PoolMode_Changed），这里只按存档恢复选中。
        // ⚠️ IsChecked 不能在 XAML 里写 True —— 见 App.xaml 里 CshModeCardStyle 的注释。
        if (_savedMode == 1) ModeRosterRadio.IsChecked = true;
        else ModeRangeRadio.IsChecked = true;

        FromBox.ValueChanged += (_, _) => OnSettingChanged();
        ToBox.ValueChanged += (_, _) => OnSettingChanged();
        CountBox.ValueChanged += (_, _) => OnSettingChanged();
        NoRepeatBox.IsCheckedChanged += (_, _) => OnSettingChanged();

        _ready = true;
        SyncPoolMode();
        RefreshHints();

        // 功能：抽号 / 随机分组 —— 一次只面对一件事（两件事共用上面的抽取对象设置）
        TaskDrawRadio.IsChecked = true;
        SyncTask();

        // 分组方式一换，「组数」这个标题就得跟着换（按人数时它其实叫「每组人数」）
        GroupModeBox.SelectionChanged += (_, _) => SyncGroupModeHeader();
        SyncGroupModeHeader();
    }


    /// <summary>「按组数」/「按人数」切换时，同步旁边那个数字框的标题与提示。</summary>
    private void SyncGroupModeHeader()
    {
        GroupValueBox.Header = GroupModeBox.SelectedIndex <= 0 ? "组数" : "每组人数";
        RefreshGroupRangeHint();
    }

    /// <summary>分组页那一行小字：说清"要分的到底是哪个池子、有多少人/号"。</summary>
    private void RefreshGroupRangeHint()
    {
        if (UseRoster)
        {
            var total = _roster.Count;
            GroupRangeHint.Text = total > 0
                ? $"抽取池：导入的名单，共 {total} 人。"
                : "抽取池：尚未导入名单，请在上方导入。";
            return;
        }

        GroupRangeHint.Text = PoolSize > 0
            ? $"抽取池：{Lo} ~ {Hi}，共 {PoolSize} 个号码。"
            : "抽取池：请先在上方填写有效的号码范围。";
    }

    /// <summary>把这个工具丢到工具浮窗里跑（浮窗和这一页共用同一个抽号存档）。</summary>
    private void OpenPalette_Click(object? sender, RoutedEventArgs e)
        => Views.ToolPaletteWindow.ShowTool("pick-number");

    // ══════════ 功能切换：抽号 / 随机分组 ══════════
    private void TaskMode_Changed(object? sender, RoutedEventArgs e) => SyncTask();

    /// <summary>按「功能」卡片切左右两块视图。两块共用上面的「抽取对象」设置。</summary>
    private void SyncTask()
    {
        var draw = TaskDrawRadio.IsChecked == true;
        DrawView.IsVisible = draw;
        GroupView.IsVisible = !draw;

        // ⚠️ 只在已经挂进视觉树之后才 ChangeView：构造函数里控件还没进树，
        //    那时调等于"在布局过程中请求滚动"，原 WinUI 会判成 Layout cycle。
        var view = draw ? DrawView : GroupView;
        // ⚠️ 原版 ChangeView(0, 0, null) → Avalonia 没有，直接写 Offset（SettingsPage 同款写法）
        if (view.IsLoaded) view.Offset = new Vector(0, 0);
    }

    // ══════════ 抽取对象：号码范围 / 名单 ══════════
    private bool UseRoster => ModeRosterRadio.IsChecked == true;

    private void PoolMode_Changed(object? sender, RoutedEventArgs e)
    {
        // ⚠️ Avalonia 的 RadioButton 是**先**触发新选中那一支的 Checked、**后**才取消同组的另一支。
        //    所以在 Checked 里读 UseRoster 拿到的还是上一次的状态 —— 表现出来就是
        //    「使用名单 → 抽取座号」切回来之后，名单那一排按钮还留在界面上（真机反馈）。
        //    这里先把同组另一支明确取消掉，再统一走 SyncPoolMode。
        if (_ready && sender is RadioButton changed && changed.IsChecked == true)
        {
            if (ReferenceEquals(changed, ModeRosterRadio)) ModeRangeRadio.IsChecked = false;
            else ModeRosterRadio.IsChecked = false;
        }

        OnPoolModeChanged();
    }

    private void OnPoolModeChanged()
    {
        if (!_ready) return;
        SyncPoolMode();
        SaveConfig();
        RefreshHints();
    }

    /// <summary>按当前模式收起 / 放出参数行里的那一组输入控件。</summary>
    private void SyncPoolMode()
    {
        var roster = UseRoster;
        RangePanel.IsVisible = !roster;
        RosterPanel.IsVisible = roster;

        // ⚠️ 2026-10-07：切了抽取对象就把另一模式的"上次结果"清掉 ——
        //    否则拖「结果字号」滑块时，ShowNames / ShowResult 会把**两种**结果都重绘出来，
        //    结果区里会同时出现号码和名字（而且那个号码早就不是当前模式抽的了）。
        if (roster) _lastNumbers = null;
        else _lastNames = null;

        // 「抽取数量 / 不重复」两种模式共用（上游 dv1.1.1）：旧版它俩锁在「号码」那一组里，
        // 名单模式一整组被收起来，于是名单模式压根没有"抽几个"（2026-10-05 反馈）。
        // 两种模式的摆位不同：
        //   · 号码模式：并到第一行右边 ⇒ 整条参数带仍是一行，与旧版一致；
        //   · 名单模式：自己占第二行 ⇒ 名单那一排（标签 + 四个按钮）本来就长，
        //     同一行再塞数量框，窗口一窄就会被裁掉。见 ParamGrid 上的注释。
        //   上游靠 Grid 的 ColumnSpacing="22" 拉开间距，Avalonia 这边用 Margin 模拟。
        Grid.SetRow(BatchPanel, roster ? 1 : 0);
        Grid.SetColumn(BatchPanel, roster ? 0 : 1);
        BatchPanel.Margin = roster ? new Thickness(0, 8, 0, 0) : new Thickness(22, 0, 0, 0);

        // 2026-09-29：勾选框挤在控制行里，文案只能短 —— "抽过的名字不再出现"这种补充说明挪到悬停提示
        ToolTip.SetTip(NoRepeatBox, roster ? "抽过的名字不再出现" : "抽过的不再出现");
        RefreshRosterText();
    }

    /// <summary>名单相关按钮的可用性（名单为空时"查看 / 编辑""清空""导出"都没意义）。</summary>
    private void RefreshRosterText()
    {
        var has = _roster.Count > 0;
        ClearRosterButton.IsEnabled = has;
        OpenRosterButton.IsEnabled = has;
    }

    /// <summary>
    /// 打开「查看 / 编辑名单」弹窗，回来时把改动收下。
    ///
    /// 弹窗里是"当场改、当场删"的语义，所以这里只做两件事：把结果写回抽取池、把界面刷一遍。
    /// ⚠️ 名单变了要顺手清掉「抽号记录」—— 记录里存的是**旧名字**，
    ///    留着会让"不重复"认不出改名后的人（同一个人被再抽一次）。
    /// </summary>
    private async void OpenRoster_Click(object? sender, RoutedEventArgs e)
    {
        try { await OpenRoster_ClickAsync(sender, e); }
        catch (Exception ex) { Core.AppLog.Catch("pick", "打开名单编辑", ex); }
    }

    private async Task OpenRoster_ClickAsync(object? sender, RoutedEventArgs e)
    {
        HideError();
        var dialog = new Views.RosterEditorDialog(_roster, _rosterSource);
        await dialog.ShowAsync(GetTopLevel());

        var updated = dialog.Result;
        var same = updated.Count == _roster.Count && !updated.Where((n, i) => n != _roster[i]).Any();
        if (same) return;

        _roster.Clear();
        _roster.AddRange(updated);
        _usedNames.Clear();

        SaveConfig();
        RefreshRosterText();
        RefreshHints();
        Toast.Text = $"名单已更新，共 {_roster.Count} 人（抽号记录已重置）。";
    }

    // ══════════ 设置 ══════════
    private int From => double.IsNaN(FromBox.Value) ? 0 : (int)Math.Floor(FromBox.Value);
    private int To => double.IsNaN(ToBox.Value) ? 0 : (int)Math.Floor(ToBox.Value);
    private int Lo => Math.Min(From, To);
    private int Hi => Math.Max(From, To);
    /// <summary>号码范围上限（跟浮窗版一致）。一万个号足够任何班级场景，再大就是误输入了。</summary>
    private const int MaxRange = 9999;

    /// <summary>
    /// 池子大小 —— **已经夹到合法区间**，所以任何调用点都拿不到一个荒谬的数。
    ///
    /// ⚠️ 为什么必须夹：原来这里直接写 `Hi - Lo + 1`。
    ///   · 极端输入下（如 To = 2000000000）这个减法会在 int 上溢出变负；
    ///   · 老师在数字框里粘一个 100000000，`Enumerable.Range(Lo, size).ToList()` 会立刻申请
    ///     数亿个 int（几 GB）→ 先是界面冻死，再大一点直接 OutOfMemoryException。
    /// 这里用 long 算再夹到 MaxRange，从根上保证"绝不分配巨型列表"。
    /// 至于"要告诉老师范围填太大了"，由 <see cref="TryUseRange"/> 负责，不靠这里静默夹取。
    /// </summary>
    private int PoolSize
    {
        get
        {
            var raw = (long)Hi - Lo + 1;
            if (raw <= 0) return 0;
            return (int)Math.Min(raw, MaxRange);
        }
    }

    /// <summary>范围是否合法可用；不合法时给出能直接显示给老师的原因。</summary>
    private bool TryUseRange(out int size, out string error)
    {
        var raw = (long)Hi - Lo + 1;
        if (raw <= 1)
        {
            size = 0;
            error = "请填写有效的号码范围（如 1 ~ 50）";
            return false;
        }

        if (raw > MaxRange)
        {
            size = 0;
            error = $"号码范围过大（{raw:N0} 个），本工具上限为 {MaxRange}。请检查起止数字是否输入有误。";
            return false;
        }

        size = (int)raw;
        error = "";
        return true;
    }

    private int WantCount => double.IsNaN(CountBox.Value) ? 1 : Math.Max(1, (int)Math.Floor(CountBox.Value));
    private bool NoRepeat => NoRepeatBox.IsChecked == true;

    private void OnSettingChanged()
    {
        // ⚠️ _updating：RefreshHints 改 CountBox.Maximum 时会把超标的 Value 夹回来，
        //    那一下也会走到这里 —— 那不是"用户改了设置"，别再存一遍、也别再刷一次提示（会形成回环）。
        if (!_ready || _updating) return;
        SaveConfig();
        RefreshHints();
    }

    private int UsedInRange => _used.Where(n => n >= Lo && n <= Hi).Distinct().Count();

    private void RefreshHints()
    {
        // ⚠️ 下面第一件事就是改 CountBox.Maximum —— 而改上限会把超标的 Value 夹进来、
        //    触发一次 ValueChanged；用 _updating 挡掉，免得被当成"用户改了设置"再存一遍
        //    （上游 dv1.1.1 同款写法）。
        _updating = true;
        try { RefreshHintsCore(); }
        finally { _updating = false; }
    }

    /// <summary>
    /// 提示 + 「抽取数量」的上限。
    ///
    /// ⚠️ 上限按当前池子走（与浮窗版 MiniPickNumber 同一套规则）：名单模式跟人数、号码模式跟号码范围 ——
    ///    名单只有 10 人时，框里就不该填得出 11。旧版这个框的 Maximum 在 XAML 里写死 50，
    ///    名单超过 50 人的班就一次抽不完（2026-10-05 顺带修掉）。
    /// </summary>
    private void RefreshHintsCore()
    {
        CountBox.Maximum = Math.Max(1, UseRoster ? _roster.Count : PoolSize);

        if (UseRoster) { RefreshRosterHints(); return; }

        SummaryText.Text = $"本次设置：从 {Lo} ~ {Hi} 中抽取 {WantCount} 个号" + (NoRepeat ? "，抽过的不再出现" : "");

        // 参数行右侧那句状态 —— 就在起止框旁边，不用去别处找
        PoolStatusText.Text = PoolSize > 0 ? PoolStatus(PoolSize, UsedInRange, "个号") : "请填写有效的号码范围（如 1 ~ 50）";

        UsedRow.IsVisible = _used.Count > 0;
        UsedText.Text = _used.Count > 0 ? $"已抽取 {_used.Count} 个：{Head(_used.Select(n => n.ToString()))}" : "";
        RefreshGroupRangeHint();
    }

    private void RefreshRosterHints()
    {
        var total = _roster.Count;
        var used = _usedNames.Count;

        SummaryText.Text = $"本次设置：从名单中抽取 {WantCount} 人" + (NoRepeat ? "，抽过的不再出现" : "");
        PoolStatusText.Text = total == 0
            ? "名单是空的 · 可先单击「示例名单」看一份现成的"
            : PoolStatus(total, used, "人");

        UsedRow.IsVisible = used > 0;
        UsedText.Text = used > 0 ? $"已抽取 {used} 人：{Head(_usedNames)}" : "";
        RefreshGroupRangeHint();
    }

    /// <summary>
    /// 参数行右侧那句状态：池子多大、抽掉多少、还剩多少。
    /// 抽完时直接把"怎么重来"写在这儿 —— 用户看到"剩 0 个"的第一反应就是找按钮。
    /// </summary>
    private string PoolStatus(int size, int used, string unit)
    {
        if (!NoRepeat) return $"共 {size} {unit}";
        var remain = Math.Max(0, size - used);
        return remain == 0
            ? $"共 {size} {unit} · 已抽完，如需重新抽取请单击「重置记录」"
            : $"共 {size} {unit} · 已抽 {used} · 剩 {remain}";
    }

    /// <summary>记录行只列前 12 个，剩下的用省略号 —— 五十几个名字铺满两行反而看不清。</summary>
    private static string Head(IEnumerable<string> items)
    {
        var list = items.ToList();
        var shown = string.Join("、", list.Take(12));
        return list.Count > 12 ? shown + $" 等 {list.Count} 个" : shown;
    }


    private void ResetUsed_Click(object? sender, RoutedEventArgs e)
    {
        _used.Clear();
        _usedNames.Clear();
        SaveConfig();
        RefreshHints();
        Toast.Text = "已重置抽号记录";
    }

    // ══════════ 公平性自检 ══════════
    /// <summary>
    /// 在本机实抽 2 万次，画一张分布直方图 + 卡方结论。
    ///
    /// 2026-09-29：从"设置栏里的折叠区"改成"链接 + 浮出面板"。
    /// 折叠区那一版实测会被挤到可视区下面（AutomationId 还在，但高度被裁成 1px）——
    /// 对一个从没看过说明书的用户来说，等于这个功能不存在。浮出面板贴在链接上弹，
    /// 点哪儿看哪儿，也不占设置栏的高度。
    /// </summary>
    private void FairCheck_Click(object? sender, RoutedEventArgs e)
    {
        var size = PoolSize;
        if (size <= 1) { Toast.Text = "请先填写有效的号码范围"; return; }

        // 2026-12-06（自上游 dv1.2.3-insider1.5 移植）：不再分 10 格。号码数不能被 10 整除时
        // （1-57 → 每格 5 或 6 个号），各格期望值天生不等，柱高看着就"有偏差"，
        // 而那是分组造成的、不是抽号造成的。改成逐号码统计：每个号一根柱，
        // 期望值统一 FairTotal / size，偏差才是真偏差。
        var counts = new int[size];
        for (var i = 0; i < FairTotal; i++)
            counts[RandInt(size)]++;

        var expect = FairTotal / (double)size;

        var chi = 0.0;
        var maxDev = 0.0;
        for (var i = 0; i < size; i++)
        {
            chi += Math.Pow(counts[i] - expect, 2) / expect;
            maxDev = Math.Max(maxDev, Math.Abs(counts[i] - expect) / expect);
        }

        var maxCount = counts.Max();
        var minCount = counts.Min();
        var normal = chi < ChiCritical(size - 1);

        // 柱高按「最高柱 = 78」归一，理论均值画一条横线做参照 —— 用户一眼就能看出各柱是否贴着它。
        var scale = 78.0 / Math.Max(1, maxCount);

        // 图是每次现搭的：柱数跟着号码范围走，没法预先钉在 XAML 上
        var chart = new Grid { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom };
        for (var i = 0; i < size; i++)
            chart.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        for (var i = 0; i < size; i++)
        {
            var bar = new Rectangle
            {
                Height = Math.Max(2, counts[i] * scale),
                RadiusX = 2,
                RadiusY = 2,
                Margin = new Thickness(0.5, 0, 0.5, 0),
                Fill = AccentBrush(),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom,
            };
            ToolTip.SetTip(bar, $"{Lo + i} 号：{counts[i]} 次（理论 {expect:0}）");
            Grid.SetColumn(bar, i);
            chart.Children.Add(bar);
        }

        // 理论均值参照线：贴在柱状区里，1px 细条，不抢柱子。
        var meanLine = new Rectangle
        {
            Height = 1,
            Margin = new Thickness(0, 0, 0, expect * scale),
            Fill = Res("TextFillColorSecondaryBrush"),
            Opacity = 0.55,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom,
        };
        Grid.SetColumnSpan(meanLine, Math.Max(1, size));
        chart.Children.Add(meanLine);

        // 号码标签：57 根柱放不下 57 个标签，只标首尾与四分之一、中点几处，其余靠悬停提示。
        var labels = new Grid();
        for (var i = 0; i < size; i++)
            labels.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        foreach (var index in LabelIndexes(size))
        {
            var label = new TextBlock
            {
                Text = (Lo + index).ToString(),
                FontSize = 10,
                Opacity = 0.6,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            };
            Grid.SetColumn(label, index);
            labels.Children.Add(label);
        }

        var chartHost = new StackPanel { Spacing = 2, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom };
        chartHost.Children.Add(chart);
        chartHost.Children.Add(labels);

        var note = new TextBlock
        {
            Text = $"实抽 {FairTotal:N0} 次，共 {size} 个号，每号理论 {expect:0} 次；" +
                   $"实际最少 {minCount} 次、最多 {maxCount} 次，最大偏差 {maxDev * 100:0.0}%。" +
                   (normal ? "分布正常。" : "本次分布略有偏差，可再次抽取。"),
            FontSize = 12.5,
            Opacity = 0.75,
            MaxWidth = 460,
            TextWrapping = TextWrapping.Wrap,
        };

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = "在本机实抽 2 万次，逐个号码检验分布是否均匀。",
            FontSize = 12,
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 4),
            Height = 142,
            Width = 460,
            Background = Res("ControlFillColorDefaultBrush"),
            Child = chartHost,
        });
        panel.Children.Add(note);

        // 原版 MenuFlyout 家族的 Flyout → Avalonia 同名 Flyout（Placement: Top 同语义）
        new Flyout { Content = panel, Placement = PlacementMode.Top }.ShowAt(FairLink);
    }


    private Brush Res(string key) => Services.ThemeBrush.Get(this, key);

    /// <summary>FA ContentDialog 的宿主（原版 XamlRoot 的等价物）。</summary>
    private TopLevel? GetTopLevel() => TopLevel.GetTopLevel(this);

    private Brush AccentBrush() => Services.ThemeBrush.Get(this, "AccentFillColorDefaultBrush");

    /// <summary>
    /// 卡方 0.001 显著性的临界值（自由度 = 号码数 - 1）。
    ///
    /// <para>
    /// 用 Wilson–Hilferty 近似：χ²(p, df) ≈ df · (1 − 2/(9df) + zₚ·√(2/(9df)))³，
    /// 0.001 上分位 z = 3.0902。原先写死一个 27.9（那是 df=9 才成立的数），
    /// 改成逐号码后 df 会到 56 甚至更大，所以换成通用公式（2026-12-06 自上游移植）。
    /// </para>
    /// </summary>
    private static double ChiCritical(int df)
    {
        if (df <= 0) return double.PositiveInfinity;

        const double z = 3.0902;                 // 标准正态 0.999 分位
        var term = 1.0 - 2.0 / (9.0 * df) + z * Math.Sqrt(2.0 / (9.0 * df));
        return df * Math.Pow(term, 3);
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.IsVisible = true;
    }

    private void HideError() => ErrorText.IsVisible = false;
}
