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
/// PickNumberToolPage 的**分组与名单**：直方图标签、按组/按名单分组、复制分组、配置读写、示例名单与名单导入清除。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class PickNumberToolPage
{
    /// <summary>
    /// 逐号码直方图上要标数字的位置：首、尾、中点，以及两个四分之一处。
    /// 57 根柱时只这 5 个标签不会重叠；号码少（≤ 12）时干脆全标。
    /// </summary>
    private static IEnumerable<int> LabelIndexes(int size)
    {
        if (size <= 12) return Enumerable.Range(0, size);

        return new[] { 0, size / 4, size / 2, size * 3 / 4, size - 1 }.Distinct();
    }

    // ══════════ 随机分组 ══════════
    /// <summary>
    /// 随机分组：号码池与名单池共用上面的抽取池设置。
    ///
    /// ⚠️ 分组**不受**「不重复」记录影响，也不消耗它 —— 每次单击都是对整池独立洗牌，
    ///    所以可以反复分组、没有次数限制。用户最常问的就是"能分几次"，这句话直接写在页面上了。
    /// </summary>
    private void Group_Click(object? sender, RoutedEventArgs e)
    {
        Toast.Text = "";
        if (UseRoster) { GroupRoster(); return; }

        if (!TryUseRange(out var size, out var rangeError)) { Toast.Text = rangeError; return; }
        if (size < 2) { Toast.Text = "至少要 2 个号码才能分组。"; return; }

        var byGroups = GroupModeBox.SelectedIndex <= 0;
        var value = GroupValue;
        var nums = Enumerable.Range(Lo, size).ToList();
        Shuffle(nums);

        var groupCount = Math.Max(1, byGroups ? Math.Min(value, size) : (int)Math.Ceiling(size / (double)value));
        var groups = new List<List<string>>();
        for (var i = 0; i < groupCount; i++) groups.Add(new List<string>());
        for (var i = 0; i < nums.Count; i++) groups[i % groupCount].Add(nums[i].ToString());
        // 号是整数，得按数值排（直接按字符串排会把 "10" 排到 "9" 前面）
        // ⚠️ 用 TryParse 而不是 Parse：这些字符串刚刚由 nums[i].ToString() 生成，正常情况下
        //    一定可解析；但分组是用户直接点的按钮，宁可让个别解析不了的元素退化成 0
        //    也不要让一次按键变成未捕获异常。
        foreach (var g in groups)
            g.Sort((a, b) => Num(a).CompareTo(Num(b)));

        RenderGroups(groups, "个号");
    }

    /// <summary>按数值解析一个号码串；解析不了返回 0（排序用，不为一个坏值打断整次分组）。</summary>
    private static int Num(string text)
        => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    /// <summary>名单分组：把导入的名字随机分成 N 组（或每组 N 人）。组内按姓名排序，看起来才整齐。</summary>
    private void GroupRoster()
    {
        var total = _roster.Count;
        if (total == 0) { Toast.Text = "尚未导入名单，请单击「导入名单」。"; return; }
        if (total < 2) { Toast.Text = "名单里至少要有 2 个人才能分组。"; return; }

        var byGroups = GroupModeBox.SelectedIndex <= 0;
        var value = GroupValue;
        var names = _roster.ToList();
        Shuffle(names);

        var groupCount = Math.Max(1, byGroups ? Math.Min(value, total) : (int)Math.Ceiling(total / (double)value));

        var groups = new List<List<string>>();
        for (var g = 0; g < groupCount; g++)
        {
            // 轮流发牌：第 g 组拿 names[g]、names[g+groupCount]、…（与号码模式同一种发法）
            var members = new List<string>();
            for (var i = g; i < names.Count; i += groupCount) members.Add(names[i]);
            members.Sort(StringComparer.CurrentCulture);
            groups.Add(members);
        }

        RenderGroups(groups, "人");
    }

    /// <summary>「组数 / 每组人数」框里的那个数（夹到合法区间，免得在 double 上溢出）。</summary>
    private int GroupValue
        => double.IsNaN(GroupValueBox.Value) ? 1 : Math.Max(1, Math.Min(9999, (int)Math.Floor(GroupValueBox.Value)));

    /// <summary>
    /// 画分组结果，同时攒一份纯文本给「复制结果」——
    /// 分完组通常要发到班级群里，复制出来的就是「第 1 组（6 人）：张三、李四…」这种能直接粘贴的格式。
    /// </summary>
    private void RenderGroups(List<List<string>> groups, string unit)
    {
        GroupHint.IsVisible = false;
        GroupsHost.Children.Clear();

        var text = new StringBuilder();
        var chipWidth = unit == "人" ? 92 : 46;

        for (var i = 0; i < groups.Count; i++)
        {
            var members = groups[i];
            text.Append($"第 {i + 1} 组（{members.Count} {unit}）：")
                .Append(string.Join("、", members))
                .Append('\n');

            // ColumnSpacing=10 → 第 1 列 Margin
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            row.Children.Add(new TextBlock
            {
                Text = $"第 {i + 1} 组 · {members.Count} {unit}",
                FontSize = 12.5,
                FontWeight = FontWeight.SemiBold,
                Opacity = 0.7,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            });

            // 原版 VariableSizedWrapGrid(ItemWidth=chipWidth, ItemHeight=30) → WrapPanel，格子尺寸由成员自带
            var chips = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var m in members)
            {
                chips.Children.Add(new Border
                {
                    Width = chipWidth,
                    Height = 30,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(8, 2, 8, 2),
                    Background = Res("ControlFillColorSecondaryBrush"),
                    Child = new TextBlock
                    {
                        Text = m,
                        FontSize = 13,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    },
                });
            }
            chips.Margin = new Thickness(10, 0, 0, 0);
            Grid.SetColumn(chips, 1);
            row.Children.Add(chips);
            GroupsHost.Children.Add(row);
        }

        _groupText = text.ToString().TrimEnd();
        CopyGroupsButton.IsEnabled = groups.Count > 0;
        Toast.Text = $"已分成 {groups.Count} 组，可反复分组。";
    }

    /// <summary>把分组结果按「第 N 组（x 人）：a、b…」复制到剪贴板，方便直接发群里。</summary>
    private async void CopyGroups_Click(object? sender, RoutedEventArgs e)
    {
        if (_groupText.Length == 0) return;
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard is not { } clip) return;
            await clip.SetTextAsync(_groupText);
            Toast.Text = "已复制分组结果";
        }
        catch { Toast.Text = "复制失败"; }
    }

    // ══════════ 本地存档 + 小工具 ══════════
    // 存档类型挪到 Data\PickNumberConfig.cs —— 工具页与置顶浮窗共用一份，字段不会再各写各的

    private void LoadConfig()
    {
        var cfg = PickNumberConfig.Load();

        FromBox.Value = cfg.From;
        ToBox.Value = cfg.To;
        CountBox.Value = cfg.Count;
        NoRepeatBox.IsChecked = cfg.NoRepeat;
        _used.Clear();
        _used.AddRange(cfg.Used);

        _roster.Clear();
        _roster.AddRange(cfg.Roster ?? new List<string>());
        _usedNames.Clear();
        _usedNames.AddRange(cfg.UsedNames ?? new List<string>());
        _rosterSource = cfg.RosterSource ?? "";
        _savedMode = cfg.Mode;

        // 2026-10-06：名字大小（滑块还没挂事件，这里设值不会触发回调；_ready 也还是 false）
        // 存档里可能是越界值：滑块会自己夹，但 _nameScale 是真正参与字号计算的，必须同样夹一遍
        _nameScale = Math.Clamp(cfg.NameScale, 0.5, 3.0);
        if (NameScaleSlider is not null)
        {
            NameScaleSlider.Value = _nameScale;
            NameScaleText.Text = $"{Math.Round(_nameScale * 100)}%";
        }
    }

    private void SaveConfig()
    {
        // 两个界面（工具页 / 置顶浮窗）共用同一个存档类型，字段不会再各写各的
        new PickNumberConfig
        {
            From = From,
            To = To,
            Count = WantCount,
            NoRepeat = NoRepeat,
            Used = _used,
            Mode = UseRoster ? 1 : 0,
            Roster = _roster,
            UsedNames = _usedNames,
            RosterSource = _rosterSource,
            NameScale = _nameScale,
        }.Save();
    }

    /// <summary>滑块改字号：记下来、存盘、把当前结果按新字号重绘一遍。</summary>
    private void NameScaleSlider_Changed(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_ready) return;

        // ⚠️ Avalonia 没有 StepFrequency：先吸附到 0.1 的整数倍，写回滑块（会再进来一圈，那一圈值已对齐）。
        var v = Math.Round(e.NewValue / 0.1) * 0.1;
        if (Math.Abs(NameScaleSlider.Value - v) > 0.001) { NameScaleSlider.Value = v; return; }

        _nameScale = v;
        NameScaleText.Text = $"{Math.Round(_nameScale * 100)}%";
        SaveConfig();
        // 两种结果都重绘：滑块叫「结果字号」了，号码和名字都该跟着变
        if (_lastNames is not null) ShowNames(_lastNames, rolling: false);
        if (_lastNumbers is not null) ShowResult(_lastNumbers, rolling: false);
    }

    // ══════════ 示例名单 ══════════
    //
    // 2026-09-29（Nick 提）：静态示例名单 —— 和「示例名单」对话框里那两张图、两份示例文件是同一批姓名。
    /// <summary>示例名单里的姓名（10 人）。与 Assets/roster 下的示例文件保持一致。</summary>
    private static readonly string[] SampleNames =
    {
        "张伟", "王伟", "王芳", "李伟", "王秀英", "李秀英", "李娜", "张秀英", "刘伟", "张敏",
    };

    private async void SampleRoster_Click(object? sender, RoutedEventArgs e)
    {
        try { await SampleRoster_ClickAsync(sender, e); }
        catch (Exception ex) { Core.AppLog.Catch("pick", "打开示例名单", ex); }
    }

    private async Task SampleRoster_ClickAsync(object? sender, RoutedEventArgs e)
    {
        HideError();
        var dialog = new Views.RosterSampleDialog(_roster.Count > 0);
        await dialog.ShowAsync(GetTopLevel());

        if (dialog.UseSampleRequested) UseSampleRoster();
    }

    /// <summary>把示例的 10 个姓名装进抽取池，并切到名单模式 —— 让用户立刻能试一次。</summary>
    private void UseSampleRoster()
    {
        _roster.Clear();
        _roster.AddRange(SampleNames);
        _usedNames.Clear();          // 名单换了，上一份名单的抽号记录就没意义了（与导入名单同一处理）
        _rosterSource = "示例名单";

        if (!UseRoster) ModeRosterRadio.IsChecked = true;

        SaveConfig();
        SyncPoolMode();
        RefreshHints();
        Toast.Text = $"已载入示例名单（{SampleNames.Length} 人）。可单击「开始抽号」，或切到「随机分组」试一次。";
    }

    // ══════════ 名单导入 / 清空 ══════════

    private async void ImportRoster_Click(object? sender, RoutedEventArgs e)
    {
        HideError();
        try
        {
            // ⚠️ Win7 走 FilePickerCompat 兜底（Avalonia 选择器在「库」里选文件会静默失败）
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;
            var picked = await FilePickerCompat.PickFilesAsync(top, "导入名单", allowMultiple: false,
                new List<FilePickerFileType>
                {
                    new FilePickerFileType("名单文件（txt / csv / Excel）")
                    {
                        Patterns = NameRoster.TextExts.Concat(NameRoster.ExcelExts).Select(x => "*" + x).ToArray(),
                    },
                });
            if (picked.Error is not null) { ShowError(picked.Error); return; }
            if (picked.Files.Count == 0) return;

            var names = NameRoster.Read(picked.Files[0]);
            if (names.Count == 0)
            {
                ShowError("该文件中未读取到姓名。txt / csv 请每行一个（或用逗号分隔）；"
                          + "Excel 请将姓名放在同一列。需要对照可单击「示例名单」。");
                return;
            }

            _roster.Clear();
            _roster.AddRange(names);
            _usedNames.Clear();          // 名单换了，上一份名单的抽号记录就没意义了
            _rosterSource = System.IO.Path.GetFileName(picked.Files[0]);

            // 滚动中换名单：先把这一轮停掉，别让 tick 继续从旧名单里取名字
            CancelRoll();

            // 导完直接切到名单模式，省得再点一次
            if (!UseRoster) ModeRosterRadio.IsChecked = true;

            SaveConfig();
            SyncPoolMode();
            RefreshHints();
            Toast.Text = $"已导入 {names.Count} 个姓名。";
        }
        catch (Exception ex)
        {
            ShowError("读取名单失败：" + ex.Message);
        }
    }

    private void ClearRoster_Click(object? sender, RoutedEventArgs e)
    {
        CancelRoll();          // 先停滚动，避免 tick 从清空后的名单里取下标
        _roster.Clear();
        _usedNames.Clear();
        _rosterSource = "";
        SaveConfig();
        SyncPoolMode();
        RefreshHints();
        Toast.Text = "已清空名单";
    }
}
