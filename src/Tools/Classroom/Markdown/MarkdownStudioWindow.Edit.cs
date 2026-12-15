using System;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class MarkdownStudioWindow : Window
{
    // ── 编辑命令 ────────────────────────────────────────────────

    private void WrapSelection(string prefix, string suffix)
    {
        var start = Editor.CaretIndex;
        var length = Editor.SelectionEnd - Editor.SelectionStart;
        var text = Editor.Text ?? "";

        var selected = length > 0 ? text.Substring(start, length) : "文本";
        var replacement = prefix + selected + suffix;

        Editor.Text = text.Remove(start, length).Insert(start, replacement);
        Editor.CaretIndex = start + replacement.Length;
        Editor.Focus();
    }

    private void PrefixLines(string prefix)
    {
        var text = Editor.Text ?? "";
        var start = Editor.CaretIndex;
        var length = Editor.SelectionEnd - Editor.SelectionStart;

        // 选区起点所在行的行首（Avalonia TextBox 内部用 \r？不 —— 统一按 \n 找）
        var lineStart = start == 0 ? 0 : text.LastIndexOf('\n', Math.Max(0, start - 1)) + 1;
        if (lineStart < 0) lineStart = 0;

        var block = length > 0 ? text.Substring(lineStart, start + length - lineStart) : "";
        var target = block.Length > 0 ? block : text.Substring(Math.Min(lineStart, text.Length));

        var lines = target.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Length == 0 && lines.Length > 1) continue;
            lines[i] = prefix + lines[i];
        }

        var replaced = string.Join("\n", lines);
        var span = block.Length > 0 ? block.Length : target.Length;

        Editor.Text = text.Remove(lineStart, span).Insert(lineStart, replaced);
        Editor.CaretIndex = lineStart + replaced.Length;
        Editor.Focus();
    }

    private void InsertBlock(string snippet)
    {
        var start = Editor.CaretIndex;
        var text = Editor.Text ?? "";

        Editor.Text = text.Insert(start, snippet);
        Editor.CaretIndex = start + snippet.Length;
        Editor.Focus();
    }

    private void Bold_Click(object? sender, RoutedEventArgs e) => WrapSelection("**", "**");
    private void Italic_Click(object? sender, RoutedEventArgs e) => WrapSelection("*", "*");
    private void Code_Click(object? sender, RoutedEventArgs e) => WrapSelection("`", "`");
    private void Heading_Click(object? sender, RoutedEventArgs e) => PrefixLines("## ");
    private void Bullet_Click(object? sender, RoutedEventArgs e) => PrefixLines("- ");
    private void Quote_Click(object? sender, RoutedEventArgs e) => PrefixLines("> ");
    private void Link_Click(object? sender, RoutedEventArgs e) => WrapSelection("[", "](https://)");

    private void Image_Click(object? sender, RoutedEventArgs e) => InsertBlock("![](图片路径)\n");

    private void Table_Click(object? sender, RoutedEventArgs e) =>
        InsertBlock("| 列一 | 列二 |\n| --- | --- |\n| 内容 | 内容 |\n");

    // ── 查找替换 ────────────────────────────────────────────────

    private void Find_Click(object? sender, RoutedEventArgs e)
    {
        FindBar.IsVisible = !FindBar.IsVisible;
        if (FindBar.IsVisible) FindBox.Focus();
    }

    private void FindClose_Click(object? sender, RoutedEventArgs e) => FindBar.IsVisible = false;

    private void FindBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) FindNext_Click(sender, e);
    }

    private void FindNext_Click(object? sender, RoutedEventArgs e)
    {
        var query = FindBox.Text;
        if (string.IsNullOrEmpty(query)) return;

        var text = Editor.Text ?? "";
        var from = Math.Min(Editor.CaretIndex + (Editor.SelectionEnd - Editor.SelectionStart), text.Length);
        var index = text.IndexOf(query, from, StringComparison.OrdinalIgnoreCase);

        if (index < 0) index = text.IndexOf(query, 0, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return;

        Editor.Focus();
        Editor.CaretIndex = index;
        Editor.SelectionStart = index;
        Editor.SelectionEnd = index + query.Length;
    }

    private void Replace_Click(object? sender, RoutedEventArgs e)
    {
        var query = FindBox.Text;
        if (string.IsNullOrEmpty(query)) return;

        if (string.Equals(Editor.SelectedText, query, StringComparison.OrdinalIgnoreCase))
        {
            var start = Editor.SelectionStart;
            var replacement = ReplaceBox.Text ?? "";
            Editor.Text = (Editor.Text ?? "").Remove(start, Editor.SelectionEnd - Editor.SelectionStart).Insert(start, replacement);
            Editor.CaretIndex = start + replacement.Length;
        }

        FindNext_Click(sender, e);
    }

    private void ReplaceAll_Click(object? sender, RoutedEventArgs e)
    {
        var query = FindBox.Text;
        if (string.IsNullOrEmpty(query)) return;

        var text = Editor.Text ?? "";
        var builder = new StringBuilder();
        var position = 0;
        var count = 0;

        while (true)
        {
            var index = text.IndexOf(query, position, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                builder.Append(text, position, text.Length - position);
                break;
            }

            builder.Append(text, position, index - position);
            builder.Append(ReplaceBox.Text);
            position = index + query.Length;
            count++;
        }

        if (count > 0) Editor.Text = builder.ToString();
    }
}
