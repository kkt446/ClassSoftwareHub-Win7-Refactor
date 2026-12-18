using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Pages.Tools;

/// <summary>
/// MarkdownToolPage 的**编辑操作**：文本替换、加粗/斜体/代码/标题/列表/引用/链接/图片/表格、列表续行、缩进、查找与替换。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class MarkdownToolPage
{
    // ══════════ 编辑操作 ══════════

    private void SetEditorText(string text)
    {
        _suppressDirty = true;
        try
        {
            EditorBox.Text = text;
            EditorBox.CaretIndex = 0;
        }
        finally
        {
            _suppressDirty = false;
        }
    }

    /// <summary>在当前选区外面包一层标记（加粗 / 斜体 / 代码）。</summary>
    private void Wrap(string token)
    {
        var text = EditorText;
        var start = Math.Min(EditorBox.SelectionStart, EditorBox.SelectionEnd);
        var end = Math.Max(EditorBox.SelectionStart, EditorBox.SelectionEnd);
        var selected = text.Substring(start, end - start);

        var replacement = token + selected + token;
        ReplaceRange(start, end - start, replacement, start + token.Length, selected.Length);
    }

    /// <summary>给光标所在行加前缀（标题 / 列表 / 引用）。</summary>
    private void PrefixLine(string prefix)
    {
        var text = EditorText;
        var caret = EditorBox.CaretIndex;
        var lineStart = text.LastIndexOf('\n', Math.Max(0, Math.Min(caret, text.Length) - 1)) + 1;
        if (lineStart < 0) lineStart = 0;

        // 已经带同前缀就取消（再点一次等于撤销那次前缀）
        if (string.CompareOrdinal(text, lineStart, prefix, 0, prefix.Length) == 0)
        {
            ReplaceRange(lineStart, prefix.Length, "", lineStart, 0);
            return;
        }

        ReplaceRange(lineStart, 0, prefix, caret + prefix.Length, 0);
    }

    private void ReplaceRange(int start, int length, string replacement, int newStart, int newLength)
    {
        var text = EditorText;
        if (start < 0 || start > text.Length) return;
        if (start + length > text.Length) length = text.Length - start;

        var updated = text.Remove(start, length).Insert(start, replacement);

        _suppressDirty = true;
        try
        {
            EditorBox.Text = updated;
            EditorBox.SelectionStart = Math.Clamp(newStart, 0, updated.Length);
            EditorBox.SelectionEnd = Math.Clamp(newStart + newLength, 0, updated.Length);
            EditorBox.CaretIndex = EditorBox.SelectionEnd;
        }
        finally
        {
            _suppressDirty = false;
        }

        RefreshDirty();
        ScheduleRender();
    }

    private void Bold_Click(object? sender, RoutedEventArgs e) => Wrap("**");
    private void Italic_Click(object? sender, RoutedEventArgs e) => Wrap("*");
    private void Code_Click(object? sender, RoutedEventArgs e) => Wrap("`");
    private void Heading_Click(object? sender, RoutedEventArgs e) => PrefixLine("## ");
    private void Bullet_Click(object? sender, RoutedEventArgs e) => PrefixLine("- ");
    private void Quote_Click(object? sender, RoutedEventArgs e) => PrefixLine("> ");
    private void Link_Click(object? sender, RoutedEventArgs e) => InsertLink();

    private void InsertLink()
    {
        var text = EditorText;
        var start = Math.Min(EditorBox.SelectionStart, EditorBox.SelectionEnd);
        var end = Math.Max(EditorBox.SelectionStart, EditorBox.SelectionEnd);
        var selected = text.Substring(start, end - start);

        var label = selected.Length > 0 ? selected : "链接文字";
        var replacement = $"[{label}](https://)";
        // 光标落在 https:// 之后，省得用户再找位置
        ReplaceRange(start, end - start, replacement, start + label.Length + 3, 8);
    }

    private async void Image_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null) return;

            var r = await FilePickerCompat.PickFilesAsync(top, "选择要插入的图片", allowMultiple: false, null);

            if (r.Error is not null || r.Files.Count == 0) return;

            var path = r.Files[0];
            var start = Math.Min(EditorBox.SelectionStart, EditorBox.SelectionEnd);
            var end = Math.Max(EditorBox.SelectionStart, EditorBox.SelectionEnd);

            var replacement = $"![{Path.GetFileNameWithoutExtension(path)}]({path})";
            ReplaceRange(start, end - start, replacement, start + replacement.Length, 0);
        }
        catch (Exception ex)
        {
            AppLog.Exception("markdown", ex, "插入图片");
            Flash("无法插入该图片。");
        }
    }

    private void Table_Click(object? sender, RoutedEventArgs e)
    {
        var start = Math.Min(EditorBox.SelectionStart, EditorBox.SelectionEnd);
        var end = Math.Max(EditorBox.SelectionStart, EditorBox.SelectionEnd);

        // 空行已经存在时别再多插一个
        var lead = start == 0 ? "" : "\n\n";
        const string table =
            "| 列一 | 列二 |\n" +
            "| --- | --- |\n" +
            "| 内容 | 内容 |";

        var replacement = lead + table;
        ReplaceRange(start, end - start, replacement, start + replacement.Length, 0);
    }

    private void EditorBox_KeyDown(object? sender, KeyEventArgs e)
    {
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);

        if (ctrl && e.Key == Key.S)
        {
            _ = SaveAsync(false);
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.B) { Wrap("**"); e.Handled = true; return; }
        if (ctrl && e.Key == Key.I) { Wrap("*"); e.Handled = true; return; }
        if (ctrl && e.Key == Key.F) { ShowFind(); e.Handled = true; return; }

        // 回车接力列表：上一行是列表项就自动续一个
        if (e.Key == Key.Enter && !ctrl)
        {
            if (ContinueList()) e.Handled = true;
            return;
        }

        // Tab / Shift+Tab 缩进
        if (e.Key == Key.Tab)
        {
            Indent(e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            e.Handled = true;
        }
    }

    /// <summary>列表接力：回车后自动补上同样的列表前缀。</summary>
    private bool ContinueList()
    {
        var text = EditorText;
        var caret = EditorBox.CaretIndex;
        var lineStart = text.LastIndexOf('\n', Math.Max(0, Math.Min(caret, text.Length) - 1)) + 1;
        if (lineStart < 0) lineStart = 0;

        var line = text.Substring(lineStart, Math.Max(0, Math.Min(caret, text.Length) - lineStart));

        var bullet = Regex.Match(line, @"^(\s*)([-*+])\s+(.*)$");
        var ordered = Regex.Match(line, @"^(\s*)(\d{1,3})([.)])\s+(.*)$");

        string prefix;
        if (bullet.Success)
        {
            // 空列表项再回车 = 结束列表
            if (bullet.Groups[3].Value.Trim().Length == 0) return false;
            prefix = "\n" + bullet.Groups[1].Value + bullet.Groups[2].Value + " ";
        }
        else if (ordered.Success)
        {
            if (ordered.Groups[4].Value.Trim().Length == 0) return false;

            // ⛔ 不能 int.Parse：这条路径挂在每一次回车键上。`\d{1,3}` 允许 "999"，
            //    +1 后没问题；但输入法全角数字 / 被 IME 改写过的内容仍可能让 Parse 抛
            //    异常，而调用方是按键处理器 —— 抛出去就是一次未捕获的 UI 线程异常。
            //    解析不了就不接力，把这一行当普通文本处理。
            if (!int.TryParse(ordered.Groups[2].Value, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var ordinal))
                return false;

            prefix = "\n" + ordered.Groups[1].Value + (ordinal + 1) + ordered.Groups[3].Value + " ";
        }
        else
        {
            return false;
        }

        ReplaceRange(caret, 0, prefix, caret + prefix.Length, 0);
        return true;
    }

    private void Indent(bool backward)
    {
        var start = Math.Min(EditorBox.SelectionStart, EditorBox.SelectionEnd);
        var end = Math.Max(EditorBox.SelectionStart, EditorBox.SelectionEnd);
        const string unit = "    ";

        if (!backward)
        {
            ReplaceRange(start, 0, unit, start + unit.Length, end - start);
            return;
        }

        // 退格缩进：吃掉选区前至多 4 个空格
        var text = EditorText;
        var take = 0;
        while (take < unit.Length && start - take - 1 >= 0 && text[start - take - 1] == ' ') take++;
        if (take > 0) ReplaceRange(start - take, take, "", start - take, end - start);
    }

    // ══════════ 查找替换 ══════════

    private void Find_Click(object? sender, RoutedEventArgs e) => ShowFind();

    private void FindClose_Click(object? sender, RoutedEventArgs e) => CloseFind();

    private void ShowFind(bool focusReplace = false)
    {
        FindBar.IsVisible = true;
        if (focusReplace) ReplaceBox.Focus(); else FindBox.Focus();
    }

    private void CloseFind()
    {
        FindBar.IsVisible = false;
        EditorBox.Focus();
    }

    private void FindBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;

        Find(backward: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        e.Handled = true;
    }

    private void FindPrev_Click(object? sender, RoutedEventArgs e) => Find(backward: true);

    private void FindNext_Click(object? sender, RoutedEventArgs e) => Find(backward: false);

    private bool Find(bool backward)
    {
        var needle = FindBox.Text ?? "";
        if (needle.Length == 0) return false;

        var text = EditorText;
        var caret = backward
            ? Math.Min(EditorBox.SelectionStart, EditorBox.SelectionEnd)
            : Math.Max(EditorBox.SelectionStart, EditorBox.SelectionEnd);

        var index = backward
            ? text.LastIndexOf(needle, Math.Max(0, caret - 1), StringComparison.OrdinalIgnoreCase)
            : text.IndexOf(needle, Math.Min(caret, Math.Max(0, text.Length - 1)), StringComparison.OrdinalIgnoreCase);

        // 到头了绕回另一端（照常见编辑器的做法）
        if (index < 0)
            index = backward
                ? text.LastIndexOf(needle, StringComparison.OrdinalIgnoreCase)
                : text.IndexOf(needle, StringComparison.OrdinalIgnoreCase);

        if (index < 0)
        {
            Flash("没有找到匹配的内容。");
            return false;
        }

        EditorBox.SelectionStart = index;
        EditorBox.SelectionEnd = index + needle.Length;
        EditorBox.CaretIndex = index + needle.Length;
        return true;
    }

    private void Replace_Click(object? sender, RoutedEventArgs e)
    {
        var needle = FindBox.Text ?? "";
        var with = ReplaceBox.Text ?? "";
        if (needle.Length == 0) return;

        var text = EditorText;
        var start = Math.Min(EditorBox.SelectionStart, EditorBox.SelectionEnd);
        var end = Math.Max(EditorBox.SelectionStart, EditorBox.SelectionEnd);

        // 只有当前选区正好是被找的内容才替换，否则先跳到下一个
        if (end - start != needle.Length
            || string.Compare(text, start, needle, 0, needle.Length, StringComparison.OrdinalIgnoreCase) != 0)
        {
            if (!Find(backward: false)) return;
            start = EditorBox.SelectionStart;
            end = EditorBox.SelectionEnd;
        }

        ReplaceRange(start, end - start, with, start + with.Length, 0);
        Find(backward: false);
    }

    private void ReplaceAll_Click(object? sender, RoutedEventArgs e)
    {
        var needle = FindBox.Text ?? "";
        var with = ReplaceBox.Text ?? "";
        if (needle.Length == 0) return;

        var text = EditorText;
        var count = 0;
        var index = 0;

        var builder = new StringBuilder();
        while (true)
        {
            var hit = text.IndexOf(needle, index, StringComparison.OrdinalIgnoreCase);
            if (hit < 0)
            {
                builder.Append(text, index, text.Length - index);
                break;
            }

            builder.Append(text, index, hit - index).Append(with);
            index = hit + needle.Length;
            count++;
        }

        if (count == 0) { Flash("没有找到匹配的内容。"); return; }

        SetEditorText(builder.ToString());
        RefreshDirty();
        ScheduleRender();
        Flash($"已替换 {count} 处。");
    }
}
