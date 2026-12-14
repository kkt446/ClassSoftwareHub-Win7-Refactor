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
/// 函数图像（2D）。输入含 x 的表达式 → 采样 → 画折线。
/// （2026-10-18 自上游 1.2.0 移植，WinUI → Avalonia。）
///
/// <para>
/// 分工：解析在 <see cref="ExpressionParser"/>（表达式树，绝不 eval），
/// 采样分段与刻度在 <see cref="FunctionPlot"/>，本页只做交互与呈现。
/// </para>
///
/// <para>⚠️ WinUI → Avalonia 移植说明：</para>
/// <list type="bullet">
/// <item>Windows.Foundation.Point → Avalonia.Point；PathGeometry/PathFigure/LineSegment 同名可用；</item>
/// <item>PointerRoutedEventArgs.GetCurrentPoint(el).Properties.MouseWheelDelta → PointerWheelEventArgs.Delta.Y；</item>
/// <item>CapturePointer/ReleasePointerCapture → e.Pointer.Capture(el) / e.Pointer.Capture(null)；</item>
/// <item>TextBox.PlaceholderText → Watermark；IsSpellCheckEnabled/InputScope 在 Avalonia 无对应，省去；</item>
/// <item>DispatcherTimer → Avalonia.Threading.DispatcherTimer；ContentDialog 不带 XamlRoot。</item>
/// </list>
/// </summary>
public partial class FunctionPlotPage : Platform.PageBase
{
    // 绘图区内边距：左留给 y 轴刻度、下留给 x 轴刻度。
    private const double PadLeft = 54;
    private const double PadTop = 16;
    private const double PadRight = 20;
    private const double PadBottom = 30;

    /// <summary>拖动期间降采样（先跟手，松手再补满密度）。</summary>
    private const double DragSamplesPerPixel = 0.35;

    private sealed class Curve
    {
        public Grid Row = null!;
        public TextBox Box = null!;
        public TextBlock Tip = null!;
        public Border Preview = null!;   // 数学排版预览（GeoGebra 观感）
        public XamlPath Path = null!;
        public Func<double, double>? Fn;
        public bool Invalid;
    }

    private readonly List<Curve> _curves = new();
    private readonly PlotViewport _vp = new();
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(220) };

    // 分析要跑闭式匹配，比解析重一些；缩放拖动时每次都算会卡，
    // 所以单独一个更长的防抖，等操作停下来再算。
    private readonly DispatcherTimer _analysisTimer = new() { Interval = TimeSpan.FromMilliseconds(420) };

    private bool _ready;
    private bool _dragging;
    private Point _dragFrom;
    private int _colorIndex;
    private IBrush[] _strokes = Array.Empty<IBrush>();

    /// <summary>分析栏是否被用户手动收起（讲课时不想让学生看到结论）。</summary>
    private bool _analysisCollapsed;

    // 曲线配色：深浅各一套。
    // ⚠️ 这属于**数据**用色不是界面用色，所以不能跟主题画刷走 —— 但必须按主题换一套，
    //    否则浅色底上的亮蓝/亮黄根本看不清。
    private static readonly Color[] DarkPalette =
    {
        Color.FromArgb(255, 0x4C, 0xC2, 0xFF),  // 天蓝
        Color.FromArgb(255, 0xFF, 0xA9, 0x4D),  // 橙
        Color.FromArgb(255, 0x69, 0xDB, 0x7C),  // 绿
        Color.FromArgb(255, 0xFF, 0x87, 0x87),  // 珊瑚红
        Color.FromArgb(255, 0xB1, 0x97, 0xFC),  // 紫
        Color.FromArgb(255, 0xFF, 0xD4, 0x3B),  // 黄
        Color.FromArgb(255, 0x66, 0xD9, 0xE8),  // 青
        Color.FromArgb(255, 0xF7, 0x83, 0xAC),  // 粉
    };

    private static readonly Color[] LightPalette =
    {
        Color.FromArgb(255, 0x0F, 0x6C, 0xBD),  // 深蓝
        Color.FromArgb(255, 0xD9, 0x53, 0x09),  // 深橙
        Color.FromArgb(255, 0x0F, 0x7B, 0x0F),  // 深绿
        Color.FromArgb(255, 0xC4, 0x2B, 0x1C),  // 深红
        Color.FromArgb(255, 0x6B, 0x3F, 0xC4),  // 深紫
        Color.FromArgb(255, 0x9A, 0x6A, 0x00),  // 深金
        Color.FromArgb(255, 0x0B, 0x6E, 0x8A),  // 深青
        Color.FromArgb(255, 0xB0, 0x2A, 0x6E),  // 深玫红
    };

    public FunctionPlotPage()
    {
        InitializeComponent();

        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            Reparse();
        };

        _analysisTimer.Tick += (_, _) =>
        {
            _analysisTimer.Stop();
            RefreshAnalysis();
        };

        AttachedToVisualTree += (_, _) => OnLoaded();
        DetachedFromVisualTree += (_, _) =>
        {
            _debounce.Stop();
            _analysisTimer.Stop();
        };
    }

    /// <summary>三角函数按弧度还是角度解释。</summary>
    private AngleMode Mode => AngleBox.SelectedIndex == 1 ? AngleMode.Degrees : AngleMode.Radians;

    private void OnLoaded()
    {
        if (_ready) return;

        // ⚠️ 取色必须在挂到树上之后 —— ThemeBrush 是按**元素所在那棵树**取色的。
        var palette = ThemeBrush.IsDark(this) ? DarkPalette : LightPalette;
        _strokes = palette.Select(c => (IBrush)new SolidColorBrush(c)).ToArray();

        _ready = true;

        // 预填一条 sin(x)：一进来就有东西可看，改一个字符比从零输入省事
        AddCurveRow("sin(x)", focus: false);

        BuildKeypadIfReady();

        Reparse();
        ApplyAnalysisLayout(Bounds.Width);
    }

    // ────────────────────────────── 表达式行 ──────────────────────────────

    private void AddCurve_Click(object? sender, RoutedEventArgs e) => AddCurveRow("", focus: true);

    private void AddCurveRow(string text, bool focus)
    {
        var stroke = _strokes.Length > 0
            ? _strokes[_colorIndex++ % _strokes.Length]
            : new SolidColorBrush(Colors.Gray);

        var dot = new Ellipse
        {
            Width = 10,
            Height = 10,
            Fill = stroke,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var box = new TextBox
        {
            Text = text,
            Watermark = "例如 sin(x)、x² − 3x + 1、2ˣ",
            TextWrapping = TextWrapping.NoWrap,
        };
        box.TextChanged += Curve_TextChanged;
        box.KeyDown += Curve_KeyDown;
        // ⚠️ 键盘的目标跟踪：记「最后在编辑哪条」。
        box.GotFocus += (_, _) => _keypadTarget = box;

        // 「y =」前缀：数学惯例，也明示了"不用输入 y ="—— 解析器只吃等号右边。
        var prefix = new TextBlock
        {
            Text = "y =",
            FontSize = 14,
            Opacity = 0.55,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
        };

        var tip = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
            Foreground = ThemeBrush.Get(this, "SystemFillColorCriticalBrush"),
            Margin = new Thickness(2, 2, 0, 0),
        };

        // 数学排版预览（GeoGebra 那种观感）：把表达式排成分数/上标/根号。
        // ⛔ 只是**显示**，输入框本身仍是线性文本 —— 可编辑、解析器吃的是它。
        var preview = new Border
        {
            // 左缩进对齐 TextBox 里的正文（输入框内容内边距约 11），别贴着列边
            Padding = new Thickness(11, 2, 0, 0),
            IsVisible = false,
            Child = new TextBlock { FontSize = 12 },
        };

        var remove = new Button
        {
            Content = new FontIcon { Glyph = "\uE74D", FontSize = 13 },
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(remove, "移除这条曲线");

        // 两行：第一行是「圆点｜y =｜输入框｜删除」，第二行是错误提示（横跨输入框那一列）。
        // ⚠️ 圆点和删除按钮必须只在**第一行**里居中 —— 跟提示挤在同一格会让它们随着提示出现往下跑。
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        Grid.SetColumn(dot, 0);
        Grid.SetRow(dot, 0);

        Grid.SetColumn(prefix, 1);
        Grid.SetRow(prefix, 0);

        Grid.SetColumn(box, 2);
        Grid.SetRow(box, 0);
        box.Margin = new Thickness(10, 0, 0, 0);

        Grid.SetColumn(remove, 3);
        Grid.SetRow(remove, 0);
        remove.Margin = new Thickness(10, 0, 0, 0);

        var under = new StackPanel { Spacing = 0 };
        under.Children.Add(preview);
        under.Children.Add(tip);
        Grid.SetColumn(under, 2);
        Grid.SetRow(under, 1);

        row.Children.Add(dot);
        row.Children.Add(prefix);
        row.Children.Add(box);
        row.Children.Add(remove);
        row.Children.Add(under);

        var line = new XamlPath
        {
            Stroke = stroke,
            StrokeThickness = 2,
            StrokeJoin = PenLineJoin.Round,
            StrokeLineCap = PenLineCap.Round,
        };
        CurveLayer.Children.Add(line);

        var curve = new Curve { Row = row, Box = box, Tip = tip, Preview = preview, Path = line };
        _curves.Add(curve);

        remove.Click += (_, _) => RemoveCurve(curve);
        CurveList.Children.Add(row);

        UpdateTargetBox();

        if (focus) box.Focus();
    }

    private void RemoveCurve(Curve curve)
    {
        if (!_curves.Remove(curve)) return;

        CurveLayer.Children.Remove(curve.Path);
        CurveList.Children.Remove(curve.Row);

        // 删空了就补一条空的：别让人对着一个没有输入框的界面发愣
        if (_curves.Count == 0) AddCurveRow("", focus: true);

        Reparse();
    }

    private void Curve_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_ready) return;

        // 防抖：一边打字一边解析会白算很多轮
        _debounce.Stop();
        _debounce.Start();
    }

    private void Curve_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;

        _debounce.Stop();
        Reparse();

        // 在最后一条上回车 → 接着加一条新的（连着输几条的常见动作）
        if (sender is TextBox box && _curves.Count > 0
            && ReferenceEquals(_curves[^1].Box, box)
            && !_curves[^1].Invalid
            && !string.IsNullOrWhiteSpace(box.Text))
        {
            AddCurveRow("", focus: true);
        }
    }

    private void AngleBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // ⚠️ 这个事件在 InitializeComponent 里就会触发一次，那时还没有任何曲线
        if (!_ready) return;

        Reparse();   // 同一个 sin(x)，弧度制与角度制的解释不同，整张图要重算
    }

    // ────────────────────────────── 解析与重绘 ──────────────────────────────

    private void Reparse()
    {
        if (!_ready) return;

        foreach (var curve in _curves)
        {
            var text = curve.Box.Text ?? "";

            if (string.IsNullOrWhiteSpace(text))
            {
                curve.Fn = null;
                curve.Invalid = false;
                ShowTip(curve, null);
                UpdatePreview(curve, null);
            }
            else if (ExpressionParser.TryCompile(text, Mode, out var fn, out var error))
            {
                curve.Fn = fn;
                curve.Invalid = false;
                ShowTip(curve, null);

                // 预览用**表达式树**排版（不是文本替换）：树里"除"就是除，
                // 排版边界天然清楚，(a+b)/(c−d) 这种不会排错。
                ExpressionParser.TryParseTree(text, Mode, out var lambda, out _);
                UpdatePreview(curve, lambda);
            }
            else
            {
                curve.Fn = null;
                curve.Invalid = true;
                ShowTip(curve, error);
                UpdatePreview(curve, null);
            }
        }

        Redraw();
        UpdateTargetBox();
        ScheduleAnalysis();
    }

    /// <summary>
    /// 渲染数学排版预览。传 null 表示收起预览（空表达式或解析失败）。
    /// ⚠️ 用 12 号字 + 半透明：它是**辅助**，主角仍是可编辑的输入框。
    /// </summary>
    private void UpdatePreview(Curve curve, LambdaExpression? lambda)
    {
        if (lambda is null)
        {
            curve.Preview.Child = null;
            curve.Preview.IsVisible = false;
            return;
        }

        try
        {
            var brush = ThemeBrush.Get(this, "TextFillColorSecondaryBrush");
            var sized = MathTypesetter.Render(lambda.Body, 13, brush, degrees: Mode == AngleMode.Degrees);

            // 预览左对齐、顶对齐（分数会把高度撑开）
            sized.HorizontalAlignment = HorizontalAlignment.Left;

            curve.Preview.Child = sized;
            curve.Preview.IsVisible = true;
        }
        catch (Exception ex)
        {
            AppLog.Exception("plot", ex, "渲染数学排版预览");
            curve.Preview.Child = null;
            curve.Preview.IsVisible = false;
        }
    }

    /// <summary>改表达式或改视图之后，隔一会儿再跑分析（分析比绘线贵得多）。</summary>
    private void ScheduleAnalysis()
    {
        if (!_ready) return;
        _analysisTimer.Stop();
        _analysisTimer.Start();
    }

    private void ShowTip(Curve curve, string? error)
    {
        if (string.IsNullOrEmpty(error))
        {
            curve.Tip.Text = "";
            curve.Tip.IsVisible = false;
            curve.Box.ClearValue(Border.BorderBrushProperty);
        }
        else
        {
            curve.Tip.Text = error;
            curve.Tip.IsVisible = true;
            curve.Box.BorderBrush = ThemeBrush.Get(this, "SystemFillColorCriticalBrush");
        }
    }

    private void PlotArea_SizeChanged(object? sender, SizeChangedEventArgs e) => Redraw();

    /// <summary>
    /// 窗口较窄时**先压缩分析栏**：图和输入优先。缩放/拖窗口时自动跟着变。
    /// ⚠️ 收起必须连 IsVisible 一起收 —— 只把列宽压成 0 的话内容还在测量/挂在树里。
    /// ⚠️ 阈值 900：实测 1018 逻辑宽的三列布局分析栏放得下，1020 会把它误杀。
    /// </summary>
    private void ApplyAnalysisLayout(double width)
    {
        if (!_ready && width <= 0) return;

        var roomy = width >= 900;
        var show = !_analysisCollapsed && roomy;

        if (Content is Grid root && root.ColumnDefinitions.Count > 0)
            root.ColumnDefinitions[0].Width = show ? new GridLength(272) : new GridLength(0);
        AnalysisPanel.IsVisible = show;

        // 只有"用户主动收起"才给画布上的展开按钮；被挤没了的话按钮会误导
        AnalysisExpand.IsVisible = _analysisCollapsed && roomy;
    }

    private void AnalysisToggle_Click(object? sender, RoutedEventArgs e)
    {
        _analysisCollapsed = !_analysisCollapsed;
        ApplyAnalysisLayout(Bounds.Width);
    }


    // ────────────────────────────── 说明 / 依据 ──────────────────────────────

    private async void Basis_Click(object? sender, RoutedEventArgs e)
    {
        try { await Basis_ClickAsync(sender, e); }
        catch (Exception ex) { AppLog.Catch("plot", "显示分析依据", ex); }
    }

    private async Task Basis_ClickAsync(object? sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = "分析依据",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            Content = BuildBasis(),
        };

        await dialog.ShowAsync();
    }

    private static Control BuildBasis()
    {
        var panel = new StackPanel { Spacing = 6, MaxWidth = 500 };

        panel.Children.Add(Line("下列结论由表达式的闭式匹配得出；匹配不到时不列结论，也不用采样值顶替。"));

        panel.Children.Add(Section("标准形式"));
        panel.Children.Add(Line("把表达式树与一批已知函数原型比对（x、x²、x³、1/x、√x、eˣ、ln x、sin/cos/tan 及其反三角等），"));
        panel.Children.Add(Line("同时识别线性包裹 y = a·f(x) + c 与商式 f(x)/g(x)（分母为一次式）。"));
        panel.Children.Add(Line("命中即给出定义域、值域、零点、奇偶性、单调性、极值、渐近线等**函数本身**的性质。"));

        panel.Children.Add(Section("为什么不做数值推断"));
        panel.Children.Add(Line("按当前视口采样得到的极值、单调区间会随缩放平移变化 —— 那描述的是采样窗口，不是函数性质。"));
        panel.Children.Add(Line("因此本页只输出能严格确证的结论；确证不了的项直接不列。"));

        panel.Children.Add(Section("已知的边界"));
        panel.Children.Add(Line("·　结论与当前视图无关，改变缩放/平移不会改变结论。"));
        panel.Children.Add(Line("·　未覆盖的复合形式（如 sin(x²)、x·ln x）暂不给出闭式结论。"));
        panel.Children.Add(Line("·　不提供导数表达式、积分与化简，那需要符号计算。"));

        return new ScrollViewer
        {
            Content = panel,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
    }

    private static TextBlock Line(string text) => new()
    {
        Text = text,
        FontSize = 13,
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 20,
    };

    private static TextBlock Section(string text) => new()
    {
        Text = text,
        FontSize = 13,
        FontWeight = FontWeight.SemiBold,
        Margin = new Thickness(0, 8, 0, 0),
    };
}
