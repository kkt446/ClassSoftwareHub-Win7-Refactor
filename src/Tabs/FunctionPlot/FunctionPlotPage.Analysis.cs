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
/// FunctionPlotPage 的**函数分析**：分析对象下拉、刷新分析结果、数值分析与结论正文。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public partial class FunctionPlotPage
{
    // ────────────────────────────── 函数分析 ──────────────────────────────

    /// <summary>曲线列表变了就刷新「分析对象」下拉；只有一条曲线时整个藏起来。</summary>
    private void UpdateTargetBox()
    {
        if (!_ready) return;

        var previous = TargetBox.SelectedIndex;

        // ⚠️ 改 Items 会触发 SelectionChanged，先摘掉处理器免得白跑一轮分析
        TargetBox.SelectionChanged -= TargetBox_Changed;
        TargetBox.Items.Clear();
        foreach (var curve in _curves)
            TargetBox.Items.Add(string.IsNullOrWhiteSpace(curve.Box.Text) ? "（空表达式）" : curve.Box.Text);

        TargetBox.SelectedIndex = previous >= 0 && previous < _curves.Count ? previous : 0;
        TargetBox.SelectionChanged += TargetBox_Changed;

        // ⚠️ 只有一条曲线时别显示选择器 —— 空壳控件比没有更难懂
        TargetBox.IsVisible = _curves.Count > 1;
    }

    private void TargetBox_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        ScheduleAnalysis();
    }

    private Curve? AnalysisTarget()
    {
        if (_curves.Count == 0) return null;

        var index = TargetBox.SelectedIndex;
        if (index < 0 || index >= _curves.Count) index = 0;
        return _curves[index];
    }

    private void RefreshAnalysis()
    {
        if (!_ready) return;

        var curve = AnalysisTarget();

        if (curve?.Fn is null)
        {
            AnalysisEmpty.Text = curve is null
                ? "输入表达式后显示分析结果。"
                : "当前表达式无法解析，暂不能分析。";
            AnalysisEmpty.IsVisible = true;
            AnalysisMode.Text = "";
            AnalysisList.Children.Clear();
            return;
        }

        // 只给**函数本身的性质**：标准形式、线性包裹、商式走闭式匹配；其余只在能严格确证时给。
        //    绝不按当前视口采样后当结论 —— 视口一变数字就变，那是采样窗口的坐标而非函数性质。
        //
        // 2026-12-06 自上游 insider1.4 恢复「数值观察」一节（上游 AddNumericAnalysis）：
        //    闭式结论之后追加三行数值读数 —— f′(0)、当前视口的定积分、当前视口内的零点。
        //    与闭式结论分属两块语义：闭式讲「函数是什么」，数值讲「这个窗口里它长什么样」，
        //    数值块明确标注依赖当前视口（_vp.XMin/XMax），不冒充函数性质。
        ClosedForm? closed = null;
        if (ExpressionParser.TryParseTree(curve.Box.Text ?? "", Mode, out var lambda, out _)
            && lambda is not null)
        {
            closed = FunctionExact.Match(lambda, Mode);
        }

        AnalysisList.Children.Clear();

        if (closed is null)
        {
            AnalysisMode.Text = "无解析结论";
            AnalysisEmpty.Text = "该表达式暂无可给出的闭式结论。";
            AnalysisEmpty.IsVisible = true;
            return;
        }

        AnalysisMode.Text = "精确结论";
        foreach (var (label, value) in closed.Fields)
            AnalysisList.Children.Add(Field(label, value));

        if (closed.Note is { Length: > 0 } note)
            AnalysisList.Children.Add(Footnote(note));

        AddNumericAnalysis(curve);

        AnalysisEmpty.IsVisible = false;
    }

    /// <summary>
    /// 数值观察一节（自上游 insider1.4 <c>AddNumericAnalysis</c> 移植，2026-12-06）。
    /// 三行读数都依赖**当前视口**（<see cref="_vp"/> 的 XMin/XMax），是「这个窗口里长什么样」，
    /// 不是函数性质 —— 所以只在闭式结论有内容时才追加，避免与闭式块混成一谈。
    /// </summary>
    private void AddNumericAnalysis(Curve curve)
    {
        if (curve.Fn is null) return;
        var fn = curve.Fn!;
        var a = _vp.XMin;
        var b = _vp.XMax;

        var derivative = MathSolver.Derivative(fn, 0);
        AnalysisList.Children.Add(Field("f′(0)", MathSolver.Format(derivative)));

        var integral = MathSolver.Integral(fn, a, b);
        var integralText = double.IsNaN(integral) ? "不可积" : MathSolver.Format(integral);
        AnalysisList.Children.Add(Field("定积分", $"∫[{MathSolver.Format(a)}, {MathSolver.Format(b)}] = {integralText}"));

        var roots = MathSolver.Solve(fn, a, b);
        AnalysisList.Children.Add(Field("零点", roots.Count == 0 ? "当前视口内无" : string.Join(", ", roots.Select(MathSolver.Format))));

        AnalysisList.Children.Add(Footnote("数值观察依赖当前视口，缩放平移后数字会变。"));
    }

    /// <summary>一项＝「标签（固定宽）＋ 值（数学排版）」同行。同行比上下堆紧凑得多，能省出画布的高度。</summary>
    private Control Field(string label, string value)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var caption = new TextBlock
        {
            Text = label,
            FontSize = 12,
            Opacity = 0.6,
            TextWrapping = TextWrapping.Wrap,
            // ⛔⛔ 底对齐＝对齐**文字基线**，不是对齐行中心（分数会把行框撑高）。
            VerticalAlignment = VerticalAlignment.Bottom,
        };

        // ⛔ 值走**数学排版**：π/2 是上下堆叠的分数、变量斜体、区间括号按记号排。
        var content = MathText.Render(value, 13, ThemeBrush.Get(this, "TextFillColorPrimaryBrush"));

        Grid.SetColumn(caption, 0);
        Grid.SetColumn(content, 1);
        content.Margin = new Thickness(10, 0, 0, 0);
        grid.Children.Add(caption);
        grid.Children.Add(content);

        return grid;
    }

    /// <summary>末尾说明（为什么有些项没列）。小一号、半透明，不抢结论。</summary>
    private static TextBlock Footnote(string text) => new()
    {
        Text = text,
        FontSize = 11,
        Opacity = 0.55,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 4, 0, 0),
    };
}
