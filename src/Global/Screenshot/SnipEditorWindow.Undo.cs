using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class SnipEditorWindow : Window
{
    // ── 撤销 / 重做 / 清除 ────────────────────────────────────

    private void Undo_Click(object? sender, RoutedEventArgs e)
    {
        if (_items.Count == 0) return;
        var last = _items[^1];
        _items.RemoveAt(_items.Count - 1);
        InkLayer.Children.Remove(last);
        _redo.Add(last);
        RecountNumbers();
    }

    private void Redo_Click(object? sender, RoutedEventArgs e)
    {
        if (_redo.Count == 0) return;
        var el = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        InkLayer.Children.Add(el);
        _items.Add(el);
    }

    private void Clear_Click(object? sender, RoutedEventArgs e)
    {
        InkLayer.Children.Clear();
        _items.Clear();
        _redo.Clear();
        _numberNext = 1;
        Status("已清除所有标注");
    }

}
