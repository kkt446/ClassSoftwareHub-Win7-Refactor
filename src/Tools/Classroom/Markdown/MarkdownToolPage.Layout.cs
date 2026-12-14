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
/// MarkdownToolPage 的**视图与布局**：编辑/预览/分栏切换、拖拽分隔条、文本变化后的节流渲染。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class MarkdownToolPage
{
    // ══════════ 视图 ══════════

    private void ViewModeItem_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || item.Tag is not string tag) return;

        _viewMode = tag switch
        {
            "EditOnly" => ViewMode.EditOnly,
            "PreviewOnly" => ViewMode.PreviewOnly,
            _ => ViewMode.Split,
        };

        ApplyViewMode();
    }

    private void ApplyViewMode()
    {
        var split = _viewMode == ViewMode.Split;

        EditorPane.IsVisible = _viewMode != ViewMode.PreviewOnly;
        PreviewPane.IsVisible = _viewMode != ViewMode.EditOnly;
        Splitter.IsVisible = split;

        // ⚠️ Avalonia 的 ColumnDefinition 不会生成命名字段（WinUI 会），所以按下标取：
        //    0 = 编辑栏、1 = 分隔条、2 = 预览栏（见 axaml 里 ContentGrid 的定义顺序）。
        var columns = ContentGrid.ColumnDefinitions;
        if (columns.Count < 3) return;

        // 分栏宽度只在分栏模式下有意义
        columns[1].Width = split ? new GridLength(SplitterWidth) : new GridLength(0);

        if (split)
        {
            columns[0].Width = new GridLength(_splitRatio, GridUnitType.Star);
            columns[2].Width = new GridLength(1 - _splitRatio, GridUnitType.Star);
        }
        else if (_viewMode == ViewMode.EditOnly)
        {
            columns[0].Width = new GridLength(1, GridUnitType.Star);
            columns[2].Width = new GridLength(0);
        }
        else
        {
            columns[0].Width = new GridLength(0);
            columns[2].Width = new GridLength(1, GridUnitType.Star);
        }

        UpdateChrome();
    }

    private void ResetSplit_Click(object? sender, RoutedEventArgs e)
    {
        _splitRatio = 0.5;
        if (_viewMode == ViewMode.Split) ApplyViewMode();
    }

    private void Splitter_PointerEntered(object? sender, PointerEventArgs e)
        => SplitterLine.Background = new SolidColorBrush(Color.FromArgb(0x60, 0x80, 0x80, 0x80));

    private void Splitter_PointerExited(object? sender, PointerEventArgs e)
    {
        if (_splitDragging) return;
        SplitterLine.Background = ThemeBrush.Get(this, "ControlStrokeColorDefaultBrush");
    }

    private void Splitter_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _splitDragging = true;
        e.Pointer.Capture(Splitter);
        e.Handled = true;
    }

    private void Splitter_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_splitDragging) return;

        var total = ContentGrid.Bounds.Width - SplitterWidth;
        if (total <= MinPaneWidth * 2) return;

        var x = e.GetPosition(ContentGrid).X - SplitterWidth / 2;
        var ratio = Math.Clamp(x / total, MinPaneWidth / total, 1 - MinPaneWidth / total);

        _splitRatio = ratio;

        // 同上：ColumnDefinition 没有命名字段，按下标取（0 编辑 / 2 预览）
        var columns = ContentGrid.ColumnDefinitions;
        if (columns.Count < 3) return;

        columns[0].Width = new GridLength(_splitRatio, GridUnitType.Star);
        columns[2].Width = new GridLength(1 - _splitRatio, GridUnitType.Star);
        e.Handled = true;
    }

    private void Splitter_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _splitDragging = false;
        e.Pointer.Capture(null);
        SplitterLine.Background = ThemeBrush.Get(this, "ControlStrokeColorDefaultBrush");
    }

    // ⚠️ Avalonia 的 Border 没有 PointerCaptureLost 事件（WinUI 有 PointerCaptureLost），
    //    所以「捕获被系统收走」这条路只能靠 PointerReleased 兜住。
    //    真丢了捕获时 _splitDragging 会一直是 true —— 下次 PointerExited 不清线色而已，不影响拖动。

    // ══════════ 渲染 ══════════

    private void EditorBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_suppressDirty) return;

        RefreshDirty();
        SetStatus(CountWords(EditorText));
        ScheduleRender();
    }

    /// <summary>预览重绘防抖：连续敲字时不要每个键都重建整棵控件树。</summary>
    private void ScheduleRender()
    {
        _renderTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _renderTimer.Stop();
        _renderTimer.Tick -= RenderTick;
        _renderTimer.Tick += RenderTick;
        _renderTimer.Start();
    }

    private void RenderTick(object? sender, EventArgs e)
    {
        _renderTimer?.Stop();
        Render();
    }

    private void Render(bool force = false)
    {
        if (Preview is null) return;

        var text = EditorText;
        if (!force && string.Equals(text, _renderedText, StringComparison.Ordinal)) return;
        _renderedText = text;

        // 预览字号跟随编辑字号（照上游语义：两边正文同一把尺）
        MarkdownText.Apply(Preview, text, ThemeBrush.Get(this, "TextFillColorPrimaryBrush"),
            fontSize: _fontSize, lineHeight: Math.Round(_fontSize * 1.85));
    }
}
