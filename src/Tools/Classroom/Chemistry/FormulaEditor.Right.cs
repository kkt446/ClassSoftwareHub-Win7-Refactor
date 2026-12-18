using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Automation;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

internal sealed partial class FormulaEditor
{
    // ── 右：括号 / 数字 + 常用物质 / 离子根 ──
    private Control BuildRightPanel()
    {
        // 整条右栏都进滚动区：窗口矮的时候 数字键 / 常用物质 / 离子根 必须都够得着，
        //    固定住键盘只让下面滚，离子根必然被截断。
        var content = new StackPanel();
        content.Children.Add(BuildKeypad());
        content.Children.Add(BuildFavoriteSection("常用物质", false));
        content.Children.Add(BuildFavoriteSection("常用离子根", true));

        return new ScrollViewer
        {
            Content = content,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
    }

    private Control BuildFavoriteSection(string title, bool isIons)
    {
        var section = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        var body = new StackPanel();

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        header.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            Opacity = 0.55,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var edit = new Button
        {
            Content = "编辑",
            FontSize = 11.5,
            Padding = new Thickness(10, 3, 10, 3),
        };
        Grid.SetColumn(edit, 1);
        header.Children.Add(edit);

        void ShowChips()
        {
            body.Children.Clear();

            var items = isIons ? _ions : _substances;
            if (items.Count == 0)
            {
                body.Children.Add(new TextBlock { Text = "（空）点「编辑」添加", FontSize = 11.5, Opacity = 0.4 });
                return;
            }

            body.Children.Add(BuildChips(items));
        }

        edit.Click += (_, _) =>
        {
            body.Children.Clear();

            var box = new TextBox
            {
                Text = string.Join("\n", isIons ? _ions : _substances),
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                Height = isIons ? 120 : 160,
                Watermark = "一行一个",
            };
            body.Children.Add(box);

            var hint = new TextBlock
            {
                Text = isIons
                    ? "一行一个。下标直接写数字，电荷写在 ^ 之后，例如 SO4^2-、NH4^+。"
                    : "一行一个。下标直接写数字，例如 H2O、Ca(OH)2。",
                FontSize = 11,
                Opacity = 0.45,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
            };
            body.Children.Add(hint);

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 6, 0, 0),
            };

            var save = new Button { Content = "保存", FontSize = 12, Padding = new Thickness(12, 4, 12, 4) };
            save.Click += (_, _) =>
            {
                var list = (box.Text ?? "")
                    .Split('\n')
                    .Select(l => l.Trim())
                    .Where(l => l.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .Take(40)
                    .ToList();

                if (isIons) _ions = list; else _substances = list;
                ChemicalFavorites.Save(_substances, _ions);
                ShowChips();
            };
            actions.Children.Add(save);

            var reset = new Button { Content = "恢复默认", FontSize = 12, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(6, 0, 0, 0) };
            reset.Click += (_, _) =>
            {
                if (isIons) _ions = ChemicalFavorites.DefaultIons.ToList();
                else _substances = ChemicalFavorites.DefaultSubstances.ToList();

                ChemicalFavorites.Save(_substances, _ions);
                ShowChips();
            };
            actions.Children.Add(reset);

            var cancel = new Button { Content = "取消", FontSize = 12, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(6, 0, 0, 0) };
            cancel.Click += (_, _) => ShowChips();
            actions.Children.Add(cancel);

            body.Children.Add(actions);
        };

        section.Children.Add(header);
        body.Margin = new Thickness(0, 6, 0, 0);
        section.Children.Add(body);
        ShowChips();
        section.Margin = new Thickness(0, 10, 0, 0);

        return section;
    }

    /// <summary>常用项：两列，按钮 40 高 —— 鼠标好点、投影上也看得清。</summary>
    private Control BuildChips(IReadOnlyList<string> items)
    {
        var stack = new StackPanel();

        for (var i = 0; i < items.Count; i += 2)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            for (var c = 0; c < 2 && i + c < items.Count; c++)
            {
                var text = items[i + c];

                // 按钮上不能出 "SO4^2-" 这种计算机写法：照化学式排成 SO₄²⁻
                var chip = new Button
                {
                    Content = ChemicalNotation.Formula(text, 14, _brush),
                    Tag = text,
                    Padding = new Thickness(2),
                    Height = 40,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                };

                ToolTip.SetTip(chip, $"追加 {ChemicalNotation.Plain(text)}");
        ButtonFeel.ApplyPressGradient(chip);
                AutomationProperties.SetName(chip, ChemicalNotation.Plain(text));

                chip.Click += (sender, _) => Append((sender as Button)?.Tag as string ?? text);
                Grid.SetColumn(chip, c);
                if (c == 1) chip.Margin = new Thickness(5, 0, 0, 0);
                if (i > 0) chip.Margin = new Thickness(c == 1 ? 5 : 0, 5, 0, 0);
                row.Children.Add(chip);
            }

            stack.Children.Add(row);
        }

        return stack;
    }

    // ── 括号 / 结晶水 / 数字 ──
    private Control BuildKeypad()
    {
        var stack = new StackPanel();

        var symbols = new StackPanel { Orientation = Orientation.Horizontal };
        var lp = Key("(", "左括号", width: 60);
        symbols.Children.Add(lp);
        var rp = Key(")", "右括号", width: 60);
        rp.Margin = new Thickness(6, 0, 0, 0);
        symbols.Children.Add(rp);
        var dot = Key("·", "结晶水（如 CuSO4·5H2O）", width: 60);
        dot.Margin = new Thickness(6, 0, 0, 0);
        symbols.Children.Add(dot);
        stack.Children.Add(symbols);

        var digits = new StackPanel { Orientation = Orientation.Horizontal };
        for (var d = 1; d <= 9; d++)
        {
            var text = d.ToString();
            var k = Key(text, "下标", () => Append(text), width: 30);
            k.Margin = new Thickness(4, 5, 0, 0);
            digits.Children.Add(k);
        }

        var zero = Key("0", "下标", () => Append("0"), width: 30);
        zero.Margin = new Thickness(4, 5, 0, 0);
        digits.Children.Add(zero);
        stack.Children.Add(digits);

        return stack;
    }

    private Button Key(string text, string tip, Action? onClick = null, double width = 26)
    {
        var button = new Button
        {
            Content = text,
            FontSize = 15,
            Width = width,
            Height = 40,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
        };

        ToolTip.SetTip(button, tip);
        ButtonFeel.ApplyPressGradient(button);
        button.Click += (_, _) =>
        {
            if (onClick is not null) onClick();
            else Append(text);
        };

        return button;
    }

    private void Append(string text)
    {
        _raw.Append(text);
        Refresh();
    }

    private void Backspace()
    {
        if (_raw.Length > 0) _raw.Remove(_raw.Length - 1, 1);
        Refresh();
    }
}
