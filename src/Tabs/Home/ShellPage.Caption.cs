using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// <see cref="ShellPage"/> 的**自绘标题栏按钮**（只有挂上 SelfDrawnFrame 时才显示）：
/// 最小化 / 最大化 / 关闭，以及喂给框架的"交互区矩形"清单。
///
/// <para>
/// 从 1867 行主文件拆出的第一块（2026-12-11）。
/// </para>
/// <para>
/// ⚠️ 两个不能改的点：
/// ① <c>CaptionInteractiveControls</c> 必须把标题栏上的交互控件**全部**列出来 ——
///    自绘框架要把这些矩形从"拖动区"里挖掉，漏一个就会变成"点它等于拖窗口"，点击直接丢失。
/// ② 三个按钮**故意不挂 ToolTip**：Tooltip 是独立 Popup 窗口，悬停弹出后紧接着的那次点击
///    会被 Popup 的 dismiss 吃掉。三大金刚是高频点击件，宁可没提示也不能丢点击。
/// </para>
public sealed partial class ShellPage
{
    // ============================================================
    // 自绘标题栏的窗口按钮（只有挂上 SelfDrawnFrame 时才显示）
    // ============================================================

    private Control[]? _captionInteractive;

    /// <summary>
    /// 标题栏上的交互控件清单 —— 喂给 <see cref="Core.SelfDrawnFrame.InteractiveRegions"/>。
    /// 自绘框架要把这几个矩形从「拖动区」里挖掉，否则点它们会被系统当成拖窗口，点击直接丢失。
    /// </summary>
    public IReadOnlyList<Control> CaptionInteractiveControls
        => _captionInteractive ??= new Control[]
        {
            BackButton, ThemeButton, CaptionMinButton, CaptionMaxButton, CaptionCloseButton,
            // 搜索框也必须列进来：它整块坐在标题栏里，
            // 不挖出来的话点它就是"系统拖动窗口"，输入框永远拿不到焦点。
            SearchBox
        };

    /// <summary>
    /// 切到「自绘窗口」模式：右侧不再为系统按钮留 170px，三大金刚改由我们自己画。
    ///
    /// ⚠️ 只允许在 MainWindow **成功挂上** <see cref="Core.SelfDrawnFrame"/> 之后调用 ——
    ///    挂失败会退回原生标题栏，那时系统那三个按钮还在，这里再画三个就重了。
    /// </summary>
    public void UseSelfDrawnCaption()
    {
        // ⚠️ 2026-10-03（用户第 16 轮「关闭键有时候点了没反应」）：右边距 6 → **0**。
        //    真实 Windows 的标题栏按钮是**怼着窗口右缘**的（用户也习惯点最右上角那个角）。
        //    之前留 6dip：最右边那一条既不是按钮（命中测试归标题栏 → 拖动），
        //    又是缩放带的地盘 —— 点在最角落上等于点了"空白处"。
        //    现在按钮自己贴边，配合 SelfDrawnFrame 里「交互控件优先于缩放带」的判定，
        //    右上角就是关闭键本键。
        TitleBarActions.Margin = new Thickness(0, 0, 0, 0);
        TitleBarActions.Spacing = 4;

        CaptionMinButton.IsVisible = true;
        CaptionMaxButton.IsVisible = true;
        CaptionCloseButton.IsVisible = true;

        UpdateCaptionGlyphs();
    }

    /// <summary>最大化 / 还原：按钮图标跟着窗口状态走（还原态是「两个叠起来的方框」）。</summary>
    public void UpdateCaptionGlyphs()
    {
        try
        {
            var maximized = App.MainWindow?.WindowState == WindowState.Maximized;

            CaptionMaxGlyph.Data = Geometry.Parse(maximized
                ? "M3.5,0.5 H9.5 V6.5 H3.5 Z M0.5,3.5 H6.5 V9.5 H0.5 Z"    // 向下还原
                : "M0.5,0.5 H9.5 V9.5 H0.5 Z");                            // 最大化

            // 故意不挂 ToolTip：Tooltip 是独立 Popup 窗口，悬停弹出后紧接着的那次点击
            // 会被 Popup 的 dismiss 吃掉。三大金刚是高频点击件，宁可没有提示也不能丢点击。
        }
        catch
        {
            // 图标切不过来不值得影响窗口操作
        }
    }

    private void CaptionMinimize_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => App.MainWindow?.HandleWindowCommand("minimize");

    private void CaptionMaximize_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => App.MainWindow?.HandleWindowCommand("toggleMaximize");

    private void CaptionClose_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => App.MainWindow?.HandleWindowCommand("close");
}
