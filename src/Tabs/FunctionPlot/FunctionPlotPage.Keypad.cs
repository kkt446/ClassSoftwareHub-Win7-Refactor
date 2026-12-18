using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;
using XamlPath = Avalonia.Controls.Shapes.Path;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// FunctionPlotPage 的**数学键盘**：按键定义、键盘构建、插入/包裹选区、光标后退和命令键处理。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public partial class FunctionPlotPage
{
    // ────────────────────────────── 数学键盘 ──────────────────────────────

    /// <summary>
    /// 一颗键。<para/>
    /// <see cref="Insert"/> 是插进输入框的**表达式文本**；插进去的就是显示的字样
    /// （² √ π − × ÷），解析器直接认这些字符，没有"显示一层、解析另一层"的映射。
    /// <see cref="CaretBack"/> 是插入后光标从文本末尾往回退几格（函数名那类键要留在括号里）。<para/>
    /// <see cref="WrapSelection"/> 非空时，若用户此刻**选中了文本**，则改为套用这个模板
    /// （<c>{0}</c> 代表选区）——"选中 x+1 再按 x² 得到 (x+1)²"。
    /// 后缀型键的包裹模板**必须带 {0}**，否则会把选区整个吞掉。
    /// </summary>
    private sealed record KeyCap(
        string Label,
        string Insert,
        int CaretBack = 0,
        string? WrapSelection = null,
        string? Tooltip = null,
        bool IsCommand = false);

    /// <summary>
    /// 键位表：**6 列 × 6 行 = 36 格，恰好 36 颗键，一格不空**。<para/>
    /// 左 3 列数学（三角/反三角/对数根/幂/常数/括号），右 3 列数字区（照计算器）。
    /// 键数必须凑满 36 —— 双栏行数不齐时矮的那栏下方会空一大片。
    /// </summary>
    private static readonly KeyCap[] Caps =
    {
        // ── 三角 ──
        new("sin", "sin()", 1, "sin({0})"),
        new("cos", "cos()", 1, "cos({0})"),
        new("tan", "tan()", 1, "tan({0})"),
        new("7", "7"), new("8", "8"), new("9", "9"),

        // ── 反三角 ──
        new("asin", "asin()", 1, "asin({0})", "反正弦"),
        new("acos", "acos()", 1, "acos({0})", "反余弦"),
        new("atan", "atan()", 1, "atan({0})", "反正切"),
        new("4", "4"), new("5", "5"), new("6", "6"),

        // ── 对数与根 ──
        new("ln", "ln()", 1, "ln({0})", "自然对数"),
        new("log", "log()", 1, "log({0})", "单参数按常用对数算；写 log(x, 2) 是换底"),
        new("√", "√()", 1, "√({0})", "算术平方根"),
        new("1", "1"), new("2", "2"), new("3", "3"),

        // ── 幂 ──
        // ⚠️ 后缀型键的包裹模板**必须带 {0}**，否则选中一段按下去会把选区吞掉。
        new("x²", "²", 0, "({0})²", "选中一段后按此键，给它加平方"),
        new("x³", "³", 0, "({0})³"),
        new("xⁿ", "^", 0, "({0})^", "乘方：底数后按 ^，再输指数"),
        new("0", "0"), new(".", "."), new("⌫", "", 0, null, "删除光标前一个字符", IsCommand: true),

        // ── 常数与绝对值 ──
        // ⛔ π / e **故意不给 WrapSelection**：常数直接插进光标处，不该顶掉选区。
        new("|x|", "abs()", 1, "abs({0})", "绝对值"),
        new("π", "π"),
        new("e", "e"),
        new("+", "+"), new("−", "−"), new("×", "×"),

        // ── 变量 / 括号 / 编辑 ──
        new("(", "(", 0, "({0})"),
        new(")", ")"),
        new("x", "x", 0, null, "自变量"),
        new("÷", "÷"), new(",", ","), new("清空", "", 0, null, "清空这一条表达式", IsCommand: true),
    };

    /// <summary>键盘列数。36 颗键 ÷ 6 列 = 6 行，恰好铺满。</summary>
    private const int KeypadColumns = 6;

    /// <summary>键盘作用在哪一条曲线上：点键时正在用的那个输入框。</summary>
    private TextBox? _keypadTarget;

    /// <summary>
    /// 键盘**常驻**右栏（照 Windows 计算器），页面首帧后建一次。
    /// </summary>
    private void BuildKeypadIfReady()
    {
        if (KeypadGrid.Children.Count > 0) return;
        BuildKeypad();
    }

    /// <summary>键盘当前作用的目标框。</summary>
    private TextBox? FindFocusedBox()
    {
        if (_keypadTarget is not null && _curves.Any(c => ReferenceEquals(c.Box, _keypadTarget)))
            return _keypadTarget;

        return null;
    }

    /// <summary>生成一颗键按钮。</summary>
    private Button MakeKeyButton(KeyCap cap)
    {
        var btn = new Button
        {
            Content = new TextBlock
            {
                Text = cap.Label,
                FontSize = 12,
            },
            MinWidth = 44,
            Height = 32,
            Padding = new Thickness(8, 0, 8, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Tag = cap,
        };

        if (cap.Tooltip is not null) ToolTip.SetTip(btn, cap.Tooltip);
        btn.Click += Keypad_Click;
        return btn;
    }

    private void BuildKeypad()
    {
        if (KeypadGrid.Children.Count > 0) return;

        // ── 单网格 6 列 × 6 行：左 3 列数学、右 3 列数字，36 格 36 键零空位 ──
        KeypadGrid.Children.Clear();
        KeypadGrid.RowDefinitions.Clear();
        KeypadGrid.ColumnDefinitions.Clear();

        for (var i = 0; i < KeypadColumns; i++)
            KeypadGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var rows = (int)Math.Ceiling(Caps.Length / (double)KeypadColumns);
        for (var i = 0; i < rows; i++)
            KeypadGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var i = 0; i < Caps.Length; i++)
        {
            var btn = MakeKeyButton(Caps[i]);
            Grid.SetRow(btn, i / KeypadColumns);
            Grid.SetColumn(btn, i % KeypadColumns);
            btn.Margin = new Thickness(i % KeypadColumns == 0 ? 0 : 6, i / KeypadColumns == 0 ? 0 : 6, 0, 0);
            KeypadGrid.Children.Add(btn);
        }
    }

    private void Keypad_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: KeyCap cap }) return;

        var box = _keypadTarget;
        if (box is null || !_curves.Any(c => ReferenceEquals(c.Box, box)))
        {
            box = FindFocusedBox() ?? _curves.FirstOrDefault()?.Box;
            _keypadTarget = box;
        }

        if (box is null) return;

        var text = box.Text ?? "";
        var selStart = box.SelectionStart;
        var selLength = Math.Max(0, box.SelectionEnd - box.SelectionStart);

        // ── 编辑键不走"插入" ──
        if (cap.IsCommand)
        {
            if (cap.Label == "清空")
            {
                box.Text = "";
            }
            else if (selLength > 0)
            {
                box.Text = text.Remove(selStart, selLength);
                box.SelectionStart = selStart;
                box.SelectionEnd = selStart;
            }
            else if (selStart > 0)
            {
                box.Text = text.Remove(selStart - 1, 1);
                box.SelectionStart = selStart - 1;
                box.SelectionEnd = selStart - 1;
            }

            box.Focus();
            return;
        }

        string ins;
        int caret;

        if (selLength > 0 && cap.WrapSelection is not null)
        {
            // 选中了东西 ⇒ 把选区套进模板，光标落在整个结果之后
            var picked = text.Substring(selStart, selLength);
            ins = cap.WrapSelection.Replace("{0}", picked);
            caret = selStart + ins.Length;
        }
        else
        {
            ins = cap.Insert;

            // 已有选区时替换掉它，而不是把新键插进去
            if (selLength > 0)
            {
                text = text.Remove(selStart, selLength);
                box.Text = text;
            }

            caret = selStart + ins.Length - cap.CaretBack;
        }

        box.Text = text.Insert(selStart, ins);

        var caretAt = Math.Clamp(caret, 0, (box.Text ?? "").Length);
        box.SelectionStart = caretAt;
        box.SelectionEnd = caretAt;

        box.Focus();
    }
}
