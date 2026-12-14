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
/// PickNumberToolPage 的**抽号与结果展示**：抽取算法、滚动动画、数字/名单结果块、网格单元与字号估算。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class PickNumberToolPage
{
    // ══════════ 抽号 ══════════
    private static int RandInt(int n) => n <= 1 ? 0 : RandomNumberGenerator.GetInt32(n);

    private List<int>? PickOnce(int k)
    {
        var size = PoolSize;
        if (size <= 0 || k > size) return null;

        List<int> available;
        if (NoRepeat)
        {
            var usedSet = new HashSet<int>(_used);
            available = Enumerable.Range(Lo, size).Where(n => !usedSet.Contains(n)).ToList();
            if (available.Count < k) return null;
        }
        else
        {
            available = Enumerable.Range(Lo, size).ToList();
        }

        for (var i = available.Count - 1; i > 0; i--)
        {
            var j = RandInt(i + 1);
            (available[i], available[j]) = (available[j], available[i]);
        }
        return available.Take(k).ToList();
    }

    private void Draw_Click(object? sender, RoutedEventArgs e)
    {
        HideError();

        if (UseRoster) { DrawFromRoster(); return; }

        var k = WantCount;
        if (!TryUseRange(out var size, out var rangeError)) { ShowError(rangeError); return; }
        if (k > size) { ShowError($"单次最多抽取 {size} 个号"); return; }
        if (NoRepeat && UsedInRange + k > size)
        {
            ShowError("范围内号码不足，请单击「重置记录」后重新抽取");
            return;
        }

        var final = PickOnce(k);
        if (final is null) { ShowError("抽号失败，请检查范围与数量"); return; }

        _pending = final;
        _ticks = 0;
        DrawButton.IsEnabled = false;
        DrawButton.Content = "抽号中";
        _rollTimer.Start();
    }

    private void DrawFromRoster()
    {
        var k = WantCount;
        var total = _roster.Count;
        if (total == 0) { ShowError("名单是空的，请单击上方的「导入名单」；不清楚格式可先单击「示例名单」。"); return; }
        if (k > total) { ShowError($"名单共 {total} 人，单次最多抽取 {total} 个"); return; }

        List<string> available;
        if (NoRepeat)
        {
            var usedSet = new HashSet<string>(_usedNames, StringComparer.OrdinalIgnoreCase);
            available = _roster.Where(n => !usedSet.Contains(n)).ToList();
            if (available.Count < k)
            {
                ShowError("名单中未抽取的人数不足，请单击「重置记录」后重新抽取");
                return;
            }
        }
        else
        {
            available = _roster.ToList();
        }

        Shuffle(available);
        _pendingNames = available.Take(k).ToList();
        _ticks = 0;
        DrawButton.IsEnabled = false;
        DrawButton.Content = "抽号中";
        _rollTimer.Start();
    }

    /// <summary>Fisher–Yates（和号码模式同一套洗牌，保证公平性一致）。</summary>
    private static void Shuffle<T>(IList<T> list)
    {
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = RandInt(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }

    // ── 结果格尺寸：原版由 VariableSizedWrapGrid 的 ItemWidth/ItemHeight 定格 ──
    //
    // ⚠️ 2026-10-06（Nick 实机反馈「抽号字多显示不开」）：
    //    原来是「宽 150 × **高 92**」的硬格子 + 写死字号。号码只有 1~4 位数看不出问题，
    //    但名单模式抽到 4 个字以上的名字时，42px 的字折成两行就有 100+ 高 —— 超出的部分
    //    被格子直接裁掉，屏幕上看到的就是「字显示不开 / 半截字」。
    //    现在改成：
    //      · 宽度**钉住**（150 → 176），保证多个人并排时列宽整齐；
    //      · 高度只给 **MinHeight**（不再是 Height）—— 内容高就让它自己长，WrapPanel 里
    //        这一行跟着高，外层 ScrollViewer 负责滚动，**永远不裁字**；
    //      · 名字字号按字数收档（见 <see cref="NameFontSize"/>），长名字先折行、再收字号；
    //      · 号码字号对齐上游 dv1.1.0 的 72（结果区是这一页的主角）。
    // 2026-10-08（Nick）：100% 基准 72 → 96（"字号还是太小了"）；上限档显示不全改由
    //    <see cref="ShowResult"/> 的**自动收字号**根治（放不下就缩，绝不裁半截字）。
    private const double NumberCellWidth = 176;
    private const double NumberCellMinHeight = 120;
    private const double NumberBaseFontSize = 96;

    /// <summary>结果字号的行高估算系数（给"按高度收字号"用，宁可比真实行高略大也别裁字）。</summary>
    private const double LineHeightFactor = 1.4;

    /// <summary>
    /// 名单模式的名字字号：**按字数收档**。
    ///
    /// 目标：在 176 宽（可用 164）的格子里，最多折成两行就把人名字放下 ——
    /// 中文一个字约占 1 个字宽，所以「一行放得下几个字」≈ 164 / 字号。
    /// 三字名（最常见）保持 44 不缩；越长的名字字号越小，宁可字小也不要折成四五行。
    /// </summary>
    private static double NameFontSize(string name)
    {
        var len = name.Length;
        if (len <= 3) return 44;
        if (len <= 5) return 34;
        if (len <= 8) return 26;
        if (len <= 12) return 20;
        return 16;
    }

    private void RollTick()
    {
        _ticks++;
        var roster = UseRoster;

        if (_ticks >= RollTicks)
        {
            _rollTimer.Stop();
            DrawButton.IsEnabled = true;
            DrawButton.Content = "开始抽号";

            if (roster) ShowNames(_pendingNames, rolling: false);
            else ShowResult(_pending, rolling: false);

            if (NoRepeat)
            {
                if (roster) _usedNames.AddRange(_pendingNames);
                else _used.AddRange(_pending);
                SaveConfig();
                RefreshHints();
            }
            return;
        }

        // 滚动中：号码模式刷随机号，名单模式刷随机名字（轻量随机，结果与展示无关）
        if (roster)
        {
            var total = _roster.Count;

            // ⛔ 名单可能在滚动途中被清空/替换（点「清空名单」、导入新名单、离开页面）。
            //    Random.Next(0) 会抛 ArgumentOutOfRangeException，直接把整个应用带走。
            if (total == 0)
            {
                CancelRoll();
                ShowError("名单是空的，请单击上方的「导入名单」；不清楚格式可先单击「示例名单」。");
                return;
            }

            ShowNames(Enumerable.Range(0, _pendingNames.Count).Select(_ => _roster[RollRandom.Next(total)]).ToList(), rolling: true);
        }
        else
        {
            ShowResult(Enumerable.Range(0, _pending.Count).Select(_ => Lo + RollRandom.Next(PoolSize)).ToList(), rolling: true);
        }
    }

    /// <summary>
    /// 中止正在进行的滚动并恢复按钮。清空/替换名单、离开页面时必须调用 ——
    /// 否则定时器停了但按钮还停在「抽号中」且不可用，回来就点不动了。
    /// </summary>
    private void CancelRoll()
    {
        if (!_rollTimer.IsEnabled) return;

        _rollTimer.Stop();
        _ticks = 0;
        DrawButton.IsEnabled = true;
        DrawButton.Content = "开始抽号";
    }

    private void ShowResult(IReadOnlyList<int> numbers, bool rolling)
    {
        // ⚠️ 2026-10-08（Nick 截图：300% 时数字上半截被裁）：
        //    号码字号 = 基准 × 滑块，300% 就是 288px —— 塞在 176 宽的格子里必然超界，
        //    超界部分在不同容器上表现成"上半截被裁"。根治办法与名单模式一致：
        //      · 单抽 = 铺满整张结果卡（不进 176 小格子），宽、高放不下都自动收字号；
        //      · 多抽 = 仍是 176 格子，字号放不下就收 —— 收完也比旧版 100% 大得多。
        //    口径：**宁可字小一点，也绝不出半截字**。
        var single = numbers.Count == 1;
        var cardW = ResultCard.Bounds.Width;
        if (cardW <= 0) cardW = 460;              // 结果卡还没量过尺寸时的兜底
        var cardH = ResultCard.Bounds.Height;
        if (cardH <= 0) cardH = 320;

        EnsureResultBlocks(isNames: false, single: single, count: numbers.Count,
            singleAvailW: Math.Max(NumberCellWidth - 12, cardW - 40));

        for (var i = 0; i < numbers.Count; i++)
        {
            var text = numbers[i].ToString();
            var size = NumberBaseFontSize * _nameScale;

            if (single)
            {
                // 单抽：可用宽 = 结果卡内容宽（Padding 20 左右各一）；高同理（上下各留 20）
                var availW = Math.Max(NumberCellWidth - 12, cardW - 40);
                var availH = Math.Max(NumberCellMinHeight, cardH - 40);

                var est = EstimateTextWidth(text, size);
                if (est > availW) size = Math.Max(11, size * availW / est);
                if (size * LineHeightFactor > availH) size = Math.Max(11, availH / LineHeightFactor);
            }
            else
            {
                // 多抽：176 格子，宽（164 可用）放不下就收字号；行高再兜一道，别让一行字超出结果卡
                var availW = NumberCellWidth - 12;
                var est = EstimateTextWidth(text, size);
                if (est > availW) size = Math.Max(11, size * availW / est);
                if (size * LineHeightFactor > NumberCellMinHeight * 2)
                    size = Math.Max(11, NumberCellMinHeight * 2 / LineHeightFactor);
            }

            var tb = _resultBlocks[i];
            tb.Text = text;
            tb.FontSize = size;
            tb.Opacity = rolling ? 0.72 : 1;
        }
        ResultHint.IsVisible = numbers.Count == 0;
        if (!rolling) _lastNumbers = numbers.ToList();
    }

    /// <summary>
    /// 保证结果区里有一组与目标结构一致的控件（结构签名变了才整组重建，否则全部复用）。
    /// 每格一个 TextBlock：单抽 = 铺满结果卡的 Grid；多抽 = 176 宽的标准格（<see cref="Cell"/>）。
    /// 滚动动画期间结构与个数不变，因此整个滚动过程零新建、零 GC 压力。
    /// </summary>
    private void EnsureResultBlocks(bool isNames, bool single, int count, double singleAvailW)
    {
        var key = $"{isNames}|{single}|{count}|{(single ? (int)singleAvailW : 0)}";
        if (key == _resultLayoutKey) return;
        _resultLayoutKey = key;

        ResultHost.Children.Clear();
        _resultBlocks.Clear();

        for (var i = 0; i < count; i++)
        {
            var tb = new TextBlock
            {
                FontWeight = FontWeight.SemiBold,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            if (isNames)
            {
                // 名字单行显示（折行是上一版被否掉的观感）：放不下按字数收字号，… 兜底
                tb.TextWrapping = TextWrapping.NoWrap;
                tb.TextTrimming = TextTrimming.CharacterEllipsis;
                tb.MaxWidth = single ? singleAvailW : NumberCellWidth - 12;
            }
            else if (single)
            {
                tb.MaxWidth = singleAvailW;
            }

            if (single)
                ResultHost.Children.Add(new Grid { MinHeight = NumberCellMinHeight, Margin = new Thickness(4, 6, 4, 6), Children = { tb } });
            else
                ResultHost.Children.Add(Cell(tb));

            _resultBlocks.Add(tb);
        }
    }

    /// <summary>
    /// 名单模式的结果：名字比号码长 —— 字号按字数收档（<see cref="NameFontSize"/>），
    /// 太长就折行；格子只钉宽度、不钉高度，所以折几行都不会被裁。
    /// </summary>
    private void ShowNames(IReadOnlyList<string> names, bool rolling)
    {
        // ⚠️ 2026-10-07（Nick 实机反馈「抽号那么大的地方，还要用 … 显示不开」）：
        //    只抽 1 人时，别再把名字塞进 176 宽的小格子里 —— 那样结果卡里明明空着一大片，
        //    长一点的名字还是被 164 的 MaxWidth 截成「华风夏韵洛…」。
        //    单抽 = 名字横跨整个结果卡（居中、不折行），并且放不下就**自动收字号**，宁可小一点也要看全。
        var single = names.Count == 1;
        var cardW = ResultCard.Bounds.Width;
        if (cardW <= 0) cardW = 460;              // 结果卡还没量过尺寸时的兜底

        EnsureResultBlocks(isNames: true, single: single, count: names.Count,
            singleAvailW: Math.Max(NumberCellWidth - 12, cardW - 40));

        for (var i = 0; i < names.Count; i++)
        {
            // 单抽：可用宽度 = 结果卡内容宽（Padding 20 左右各一）；多抽：仍旧按 176 格子算
            var allowed = single ? Math.Max(NumberCellWidth - 12, cardW - 40)
                                 : NumberCellWidth - 12;

            var size = NameFontSize(names[i]) * _nameScale;
            var est = EstimateTextWidth(names[i], size);
            if (est > allowed) size = Math.Max(11, size * allowed / est);   // 放不下就收字号，不出现 …

            var tb = _resultBlocks[i];
            tb.Text = names[i];
            tb.FontSize = size;
            tb.Opacity = rolling ? 0.72 : 1;
        }

        ResultHint.IsVisible = names.Count == 0;
        if (!rolling) _lastNames = names.ToList();
    }

    /// <summary>粗略估一行文字的像素宽（中日韩字 ≈ 1 个字宽，其它 ≈ 0.56）—— 给「自动收字号」用。</summary>
    private static double EstimateTextWidth(string s, double fontSize)
    {
        double units = 0;
        foreach (var ch in s) units += ch > 0x2E7F ? 1.0 : 0.56;
        return units * fontSize;
    }

    /// <summary>
    /// 一个结果格：宽度钉死、高度只给下限。
    ///
    /// ⛔ 别把 <c>MinHeight</c> 改回 <c>Height</c> —— 那正是 2026-10-06「字显示不开」的成因：
    ///    写了 Height 就等于告诉布局「内容只能这么高」，多出来的字会被裁掉且不会报错。
    /// </summary>
    private static Grid Cell(Control content) => new Grid
    {
        Width = NumberCellWidth,
        MinHeight = NumberCellMinHeight,
        Margin = new Thickness(4, 6, 4, 6),
        Children = { content },
    };
}
