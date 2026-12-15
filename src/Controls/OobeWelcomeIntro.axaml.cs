using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Views.Oobe;

namespace ClassSoftwareHub.Desktop.Controls;

/// <summary>
/// 欢迎页开场（按上游 12 格分镜实现，自 dv1.2.0-insider1.8 移植）。
///
/// <para>
/// 一出戏一条时间线，全部在 UI 线程上用 <c>await Task.Delay</c> 串起来：
/// 跑马灯滚出 → 标语逐字曲线飞入 → 乱码 → 收成品牌名 → 品牌名下移、周围内容亮起。
/// 每个阶段只改自己的那几个元素，前一段的元素已经落定就直接停掉，不做"全场统一重排"。
/// </para>
///
/// <para>
/// ⛔ 不要往这里加字距收拢（ClassIsland 那套 Spacing/MinWidth 收紧）。
/// ⛔ 品牌名不是独立的一份文字：它就是 <see cref="Wordmark"/>，靠 TranslateY 先抬到画面中线，
///    最后落回排版里的自然位置 —— 所以中线上的字和落下来的字永远是同一个元素。
/// </para>
///
/// <para>
/// ⚠️ 移植：WinUI 的 DoubleAnimation/Storyboard 在 Avalonia 没有，这里改成手写补间
///    （<see cref="TweenAsync"/> + 逐帧算位置）。好处是「动画跑完回到基准值」这类坑不存在，
///    而且每个字四五个属性同帧推进，不会各飞各的。
/// </para>
/// </summary>
public partial class OobeWelcomeIntro : UserControl
{
    private const string Slogan = "Fast, Useful & Convenient for class";
    private const string Brand = "ClassSoftwareHub";
    private const double SloganFontSize = 30;

    /// <summary>标语落在画面中线略偏下（分镜 3.1 的"居中偏下"）。</summary>
    private const double LineOffsetY = 4;

    private const string GlyphPool =
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789#$%&*+-=/<>";

    /// <summary>跑马灯里的软件功能名（分镜第 2 幕）。</summary>
    private static readonly string[] Features =
    {
        "图片取色", "编码", "哈希工具", "函数图像分成求解", "化学方程式配平", "关闭窗口",
        "关闭前台应用", "反馈中心", "提交软件", "系统功能关闭启用", "系统优化",
        "希沃白板强制结束", "亮度调节", "日志回溯", "快速设置", "定时关机", "音量调节",
        "放大镜", "截图钉图", "任务视图", "返回桌面", "全屏时钟", "秒表计时",
        "常用系统修复指令", "剪贴板历史", "快速打开", "随机抽号", "课堂计时",
        "AppData文件管理", "局域网快速配对", "安全选项快速打开", "系统分类",
        "HubAI", "软件下载", "远程教室喊话", "任务管理器快速打开", "开机启动项管理", "时钟",
    };

    private sealed class MarqueeRow
    {
        public TextBlock Block = null!;
        public TranslateTransform Move = null!;
        public double StartX;
        public double CopyWidth;

        /// <summary>每秒滚多少像素（= 一个周期宽度 / 一个周期的时长）。</summary>
        public double SpeedPxPerMs;
    }

    private sealed class GlyphSlot
    {
        public TextBlock Block = null!;
        public ScaleTransform Scale = null!;
        public TranslateTransform Move = null!;
        public double Width;

        /// <summary>空格占位：只提供间距，不画东西，也不会被认成品牌字母。</summary>
        public bool Space;

        /// <summary>乱码时可以换的字形：按字位宽度挑出来的，换上去不会把邻字挤开。</summary>
        public string[] Glyphs = Array.Empty<string>();

        /// <summary>存活字位要认成的品牌名字母；多余字位为 null。</summary>
        public char? Target;

        /// <summary>认成品牌字母后要占的字宽（可能和原来的字宽不一样）。</summary>
        public double BrandWidth;

        /// <summary>
        /// 眼下这格占多宽。**永远是硬值**：字块此刻有多宽就占多宽（没了就 0），不做补间 ——
        /// 观感要求如打字机：字走多宽，行就是多宽，不做平滑收缩。
        /// </summary>
        public double Advance;

        /// <summary>认字时刻 / 多余字位消失的时刻（相对乱码开始，毫秒）。</summary>
        public double ResolveAt = double.MaxValue;
        public double EliminateAt = double.MaxValue;

        /// <summary>已经认成品牌字母，不再参与乱码。</summary>
        public bool Settled;

        /// <summary>已经消失：字块收起来、格子宽度归零，后面的字立刻补上来。</summary>
        public bool Gone;

        public double NextTick;
    }

    private readonly List<MarqueeRow> _marqueeRows = new();
    private readonly List<GlyphSlot> _slots = new();
    private readonly Random _random = new();

    private DispatcherTimer? _marqueeTimer;
    private long _marqueeStartedAt;

    private double _stageWidth;
    private double _stageHeight;
    private double _centerY;
    private double _wordmarkLift;

    private bool _built;
    private bool _requested;
    private bool _played;
    private bool _loaded;
    private bool _stop;
    private bool _completed;

    // ⚠️ Avalonia 的 x:Name 字段生成器**不给属性元素里的 Transform 生成字段**
    //    （与主窗口 WebSheetShift 同一取舍）：从命名控件的 RenderTransform 里现取。
    private TranslateTransform MarqueeShift =>
        (TranslateTransform)((TransformGroup)MarqueeLayer.RenderTransform!).Children[1];

    private ScaleTransform LogoScale =>
        (ScaleTransform)((TransformGroup)Logo.RenderTransform!).Children[0];

    private TranslateTransform LogoShift =>
        (TranslateTransform)((TransformGroup)Logo.RenderTransform!).Children[1];

    private TranslateTransform WelcomeShift => (TranslateTransform)WelcomeLine.RenderTransform!;

    private TranslateTransform WordmarkShift => (TranslateTransform)Wordmark.RenderTransform!;

    private TranslateTransform VersionShift => (TranslateTransform)VersionLine.RenderTransform!;

    public event EventHandler? Completed;

    public OobeWelcomeIntro()
    {
        InitializeComponent();

        VersionLine.Text = $"Desktop({(SystemInfo.IsWin11 ? "Win11" : "Win10")}) {ShellConfig.DisplayVersion}";
        LoadLogo();

        Loaded += (_, _) =>
        {
            _loaded = true;
            EnsureBuilt();
            if (_requested) StartPlay();
        };
        SizeChanged += (_, _) => EnsureBuilt();
        Unloaded += (_, _) => OnUnloaded();
    }

    /// <summary>窗口真的露脸之后由欢迎页调。幂等，重复调只会播一次。</summary>
    public void Play()
    {
        _requested = true;
        if (_built && _loaded) StartPlay();
    }

    // ── 搭台 ─────────────────────────────────────────────────────────────

    private void EnsureBuilt()
    {
        if (_built) return;

        var width = Stage.Bounds.Width;
        var height = Stage.Bounds.Height;
        if (width < 200 || height < 150) return;

        _built = true;
        _stageWidth = width;
        _stageHeight = height;
        _centerY = height / 2 + LineOffsetY;

        BuildMarquee();
        BuildSloganSlots();
        BuildWordmarkGlyphs();
        ComputeWordmarkLift();

        if (Wordmark.Bounds.Height <= 0)
            Dispatcher.UIThread.Post(ComputeWordmarkLift, DispatcherPriority.Loaded);

        if (_requested && _loaded) StartPlay();
    }

    /// <summary>图标的位子先占好（透明度 0），落下前整体不可见。</summary>
    private void LoadLogo()
    {
        try
        {
            var path = EmbeddedAssets.ExtractToCache("AppIcon-512.png", "app-icon.png");
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
                Logo.Source = new Bitmap(path);
        }
        catch (Exception ex)
        {
            AppLog.Exception("oobe", ex, "加载欢迎页图标");
        }
    }

    private void BuildMarquee()
    {
        var layerWidth = _stageWidth * 2.2;
        var layerHeight = _stageHeight * 1.9;
        MarqueeLayer.Width = layerWidth;
        MarqueeLayer.Height = layerHeight;
        Canvas.SetLeft(MarqueeLayer, (_stageWidth - layerWidth) / 2);
        Canvas.SetTop(MarqueeLayer, (_stageHeight - layerHeight) / 2);

        var probe = new TextBlock { FontWeight = FontWeight.SemiBold };

        // 用不换行空格当分隔符：尾部空白不会被排版裁掉，量出来的周期宽度才和实际渲染一致，
        // 循环滚动时接缝处才不跳。
        const string gap = "\u00A0\u00A0\u00A0\u00A0";

        for (var i = 0; i < 13; i++)
        {
            var fontSize = 11.5 + _random.NextDouble() * 6.5;

            // 一个周期由 5~8 个功能名拼成；整行重复足够多次，滚一个周期也不会露白
            var names = new List<string>();
            var count = 5 + _random.Next(4);
            for (var n = 0; n < count; n++) names.Add(Features[_random.Next(Features.Length)]);
            var period = string.Join(gap, names) + gap;

            probe.FontSize = fontSize;
            probe.Text = period;
            probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var periodWidth = Math.Max(160, probe.DesiredSize.Width);

            var repeats = (int)Math.Ceiling(layerWidth / periodWidth) + 2;
            var builder = new StringBuilder(period);
            for (var r = 1; r < repeats; r++) builder.Append(period);

            var move = new TranslateTransform();
            var durationMs = 900 + _random.NextDouble() * 800;

            var row = new TextBlock
            {
                Text = builder.ToString(),
                FontSize = fontSize,
                FontWeight = FontWeight.SemiBold,
                Opacity = 0.24 + _random.NextDouble() * 0.5,
                IsHitTestVisible = false,
                RenderTransform = move,
                // 各行起点错开一点，别像表格一样齐
                Margin = new Thickness(-_random.NextDouble() * periodWidth * 0.8, 0, 0, 0),
            };

            MarqueeRows.Children.Add(row);
            _marqueeRows.Add(new MarqueeRow
            {
                Block = row,
                Move = move,
                StartX = -_random.NextDouble() * periodWidth,
                CopyWidth = periodWidth,
                SpeedPxPerMs = periodWidth / durationMs,
            });
        }
    }

    /// <summary>
    /// 把标语按字符摆到中线上。每个字母是一块 TextBlock（方便各自飞、各自乱码），
    /// 位置按**每个字自己的字宽累积**算好、并把这个宽度钉在 TextBlock 上。
    ///
    /// ⛔ 别改回 StackPanel 自然排布：乱码时 TextBlock.Text 一换，宽度就变，
    ///    后面所有字跟着重排，整行每 40ms 抖一下 —— 这正是用户说的"不流畅"。
    /// ⛔ 也别改回"量整串前缀宽度再左移"：TextBlock 会把行尾空格裁掉，空格会变成 0 宽。
    ///    现在逐字测量、空格用固定宽，两个坑都不沾。
    /// </summary>
    private void BuildSloganSlots()
    {
        var probe = new TextBlock { FontSize = SloganFontSize, FontWeight = FontWeight.Bold };

        double WidthOf(string text)
        {
            probe.Text = text;
            probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return probe.DesiredSize.Width;
        }

        probe.Text = "Ag";
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var lineHeight = probe.DesiredSize.Height;

        // 用一个可见字符夹出空格宽度（"A A" - "AA"），比直接量 " " 可靠
        var spaceWidth = Math.Max(6, WidthOf("A A") - WidthOf("AA"));

        // 字形池按宽度分好档，字位只挑宽度相近的：换字时邻字不会互相压住
        var pool = new List<(string Text, double Width)>(GlyphPool.Length);
        foreach (var glyph in GlyphPool)
        {
            var text = glyph.ToString();
            pool.Add((text, WidthOf(text)));
        }

        string[] CandidatesFor(double width)
        {
            var list = new List<string>();
            foreach (var (text, w) in pool)
            {
                if (w >= width * 0.6 && w <= width * 1.45) list.Add(text);
            }
            if (list.Count < 4)
            {
                foreach (var (text, _) in pool) list.Add(text);
            }
            return list.ToArray();
        }

        var x = 0.0;
        foreach (var ch in Slogan)
        {
            if (ch == ' ')
            {
                // 空格也要占一个槽：整行是按「每格当下多宽」重排的，不留槽的话
                // 乱码一开始所有空格会一瞬间塌掉，整句会猛地缩一下。
                var scale = new ScaleTransform();
                var move = new TranslateTransform();
                var gapBlock = new TextBlock
                {
                    Text = " ",
                    FontSize = SloganFontSize,
                    FontWeight = FontWeight.Bold,
                    Width = spaceWidth,
                    Opacity = 0,
                    IsHitTestVisible = false,
                    RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                    RenderTransform = Group(scale, move),
                };
                Canvas.SetLeft(gapBlock, x);
                Canvas.SetTop(gapBlock, 0);
                SloganLine.Children.Add(gapBlock);

                _slots.Add(new GlyphSlot
                {
                    Block = gapBlock,
                    Scale = scale,
                    Move = move,
                    Width = spaceWidth,
                    Advance = spaceWidth,
                    Space = true,
                });
                x += spaceWidth;
                continue;
            }

            var width = Math.Max(4, WidthOf(ch.ToString()));
            var glyphScale = new ScaleTransform();
            var glyphMove = new TranslateTransform();
            var block = new TextBlock
            {
                Text = ch.ToString(),
                FontSize = SloganFontSize,
                FontWeight = FontWeight.Bold,
                TextAlignment = TextAlignment.Center,
                Width = width,          // 钉死：乱码换字不重排
                Opacity = 0,
                IsHitTestVisible = false,
                RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                RenderTransform = Group(glyphScale, glyphMove),
            };
            Canvas.SetLeft(block, x);
            Canvas.SetTop(block, 0);
            SloganLine.Children.Add(block);

            _slots.Add(new GlyphSlot
            {
                Block = block,
                Scale = glyphScale,
                Move = glyphMove,
                Width = width,
                Advance = width,
                Glyphs = CandidatesFor(width),
            });
            x += width;
        }

        Canvas.SetLeft(SloganLine, (_stageWidth - x) / 2);
        Canvas.SetTop(SloganLine, _centerY - lineHeight / 2);
    }

    /// <summary>缩放先、位移后 —— 与 WinUI CompositeTransform 的时序一致（位移在父空间里算）。</summary>
    private static TransformGroup Group(ScaleTransform scale, TranslateTransform move)
    {
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(move);
        return group;
    }

    /// <summary>
    /// 品牌名也逐字摆：每个字母一块、字宽钉死。
    ///
    /// ⛔ 别改回一个 TextBlock 装整串：整串排版会做 kerning，跟中线上那行（逐字累积字宽）
    ///    差几个像素，交接时两套字叠在一起就是一层双影。逐字摆 ⇒ 两边字位一模一样，
    ///    交接直接换人，看不出来。
    /// </summary>
    private void BuildWordmarkGlyphs()
    {
        foreach (var ch in Brand)
        {
            Wordmark.Children.Add(new TextBlock
            {
                Text = ch.ToString(),
                FontSize = SloganFontSize,
                FontWeight = FontWeight.Bold,
                TextAlignment = TextAlignment.Center,
                Width = Math.Max(4, MeasureText(ch.ToString())),
                IsHitTestVisible = false,
            });
        }
    }

    /// <summary>
    /// 品牌名排版时在页面偏下，先记下它要抬多少才能坐到中线上（第 4–5 幕就在那里演）。
    /// 只在第一次布局后算一次 —— 窗口是固定尺寸，不需要跟着缩放重算。
    /// </summary>
    private void ComputeWordmarkLift()
    {
        if (Wordmark.Bounds.Height <= 0) return;

        WordmarkShift.Y = 0;
        var origin = Wordmark.TranslatePoint(new Point(0, 0), Stage);
        if (origin is null) return;

        _wordmarkLift = _centerY - (origin.Value.Y + Wordmark.Bounds.Height / 2);
        WordmarkShift.Y = _wordmarkLift;
    }

    // ── 收尾 ─────────────────────────────────────────────────────────────

    private void OnUnloaded()
    {
        // 中途翻走了就停在终态：页面被缓存，回来时不能是一屏滚到一半的跑马灯
        _stop = true;
        StopMarquee();
        ShowFinalStatic();
        RaiseCompleted();
    }

    private void StopMarquee()
    {
        _marqueeTimer?.Stop();
        _marqueeTimer = null;
    }

    private void ShowFinalStatic()
    {
        MarqueeCanvas.IsVisible = false;
        LineCanvas.IsVisible = false;

        Logo.Opacity = 1;
        LogoShift.Y = 0;
        LogoScale.ScaleX = 1;
        LogoScale.ScaleY = 1;

        WelcomeLine.Opacity = 1;
        WelcomeShift.Y = 0;

        Wordmark.Opacity = 1;
        WordmarkShift.X = 0;
        WordmarkShift.Y = 0;

        VersionLine.Opacity = 1;
        VersionShift.Y = 0;
    }

    private void RaiseCompleted()
    {
        if (_completed) return;
        _completed = true;
        Completed?.Invoke(this, EventArgs.Empty);
    }

}
