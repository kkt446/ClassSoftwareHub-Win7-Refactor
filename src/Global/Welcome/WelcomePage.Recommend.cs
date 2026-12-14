using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Services.Updating;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// WelcomePage 的**推荐轮播**：推荐卡片构建、自动滚动、悬停暂停、图标加载、重排与稳定推荐选择。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class WelcomePage
{
    private int _recommendSeed = Random.Shared.Next();
    private List<SoftwareApp> _recommendPicks = new();
    private double _recommendOffset;
    private double _recommendDistance;
    /// <summary>滚到最右后的 10 秒停顿时长（到点自动从头播放）。</summary>
    private DateTime _recommendEndPauseUntil = DateTime.MinValue;
    private DispatcherTimer? _recommendTimer;

    /// <summary>
    /// 「图标还在后台加载」的卡片 → 订阅的 PropertyChanged 处理器。重铺前统一退订，
    /// 不然每次「换一批」都往共享的 SoftwareApp 上挂一堆再也用不到的处理器（页面是常驻实例）。
    /// </summary>
    private readonly List<(SoftwareApp App, System.ComponentModel.PropertyChangedEventHandler Handler)> _recommendIconHooks = new();

    private void BuildRecommendations()
    {
        var apps = App.Content.Apps;

        StopRecommendScroll();

        // 2026-11-28：改成每次随机挑 30 个（直接从软件库挑，以后不用维护精选名单）
        _recommendPicks = apps.Count == 0
            ? new List<SoftwareApp>()
            : PickRecommendations(apps, 30, Random.Shared.Next());

        if (_recommendPicks.Count == 0)
        {
            RecommendSection.IsVisible = false;
            RecommendStrip.Children.Clear();
            return;
        }

        RecommendSection.IsVisible = true;

        // 面板要等一帧才拿到可用宽度 ⇒ 下一帧再决定每组几张、再铺卡片
        Dispatcher.UIThread.Post(LayoutRecommend, DispatcherPriority.Loaded);

        RecommendViewport.SizeChanged -= RecommendViewport_SizeChanged;
        RecommendViewport.SizeChanged += RecommendViewport_SizeChanged;
    }

    /// <summary>
    /// 视口宽度变了 → 重铺卡片。
    ///
    /// <para>
    /// ⛔ 2026-12-09（性能）：<c>SizeChanged</c> 在拖动窗口边缘时会**连续**触发（每帧一次）。
    /// 而 <see cref="LayoutRecommend"/> 会 Clear 掉整个 Children 再重建 30 张卡片
    /// （每张 = Grid + Border + Image + ImageBrush + 若干个 TextBlock/画刷查找），
    /// 还会顺带重建一个 DispatcherTimer。拖 2 秒窗口 = 拆建上千个控件树，
    /// 正是"拖主窗口时一顿一顿"的来源。
    /// 这里加 150ms 防抖：拖停手才重铺一次。防抖用现有的 DispatcherTimer 字段，
    /// 不额外引依赖。
    /// </para>
    /// </summary>
    private void RecommendViewport_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        _layoutDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _layoutDebounce.Tick -= LayoutDebounce_Tick;
        _layoutDebounce.Tick += LayoutDebounce_Tick;
        _layoutDebounce.Stop();     // 重置：每次事件都把计时推到 150ms 之后
        _layoutDebounce.Start();
    }

    private void LayoutDebounce_Tick(object? sender, EventArgs e)
    {
        _layoutDebounce?.Stop();
        LayoutRecommend();
    }

    private DispatcherTimer? _layoutDebounce;

    /// <summary>
    /// 按视口宽度铺卡片：一组 = 挑中的软件循环铺满视口（至少 picks.Count 张），
    /// 再**复制一组**首尾相接 ⇒ 位移一整组宽度后画面完全重合，做到无缝循环。
    /// </summary>
    private void LayoutRecommend()
    {
        if (_recommendPicks.Count == 0) return;

        var viewport = RecommendViewport.Bounds.Width;
        if (viewport <= 0) return;   // 还没布局出来，等 SizeChanged 再铺

        // 右侧留出「更多应用」那块的宽度（132 + 12 间距）
        var stripW = Math.Max(120, viewport - 144);

        var unit = RecommendCardW + RecommendGap;

        // 视口裁剪：超出部分藏起来
        RecommendViewport.Clip = new RectangleGeometry(new Rect(0, 0, stripW, RecommendTopH + 60));

        foreach (var (app, handler) in _recommendIconHooks) app.PropertyChanged -= handler;
        _recommendIconHooks.Clear();

        RecommendStrip.Children.Clear();
        foreach (var app in _recommendPicks) RecommendStrip.Children.Add(BuildRecommendCard(app));

        // 只画一遍：滚到最右就停下等 10 秒（这段时间右侧露出「更多应用」），然后从头再来
        _recommendDistance = Math.Max(0, _recommendPicks.Count * unit - stripW);
        _recommendOffset = 0;
        _recommendEndPauseUntil = DateTime.MinValue;
        RecommendMore.IsVisible = false;
        ((TranslateTransform)RecommendStrip.RenderTransform!).X = 0;
        StartRecommendScroll();
    }

    /// <summary>定时器推进位移：每秒 RecommendSpeed 像素，越过一整组宽度就回绕（无缝）。</summary>
    private void StartRecommendScroll()
    {
        StopRecommendScroll();
        if (_recommendDistance <= 0) return;

        // ⚠️ 这支定时器是**常驻 60fps 重画**（主窗可见时每 16ms 重画整窗）。两种情况必须让开：
        //    ① 侧边栏/浮窗正在滑（<see cref="MotionGate"/>）—— 与其争帧会明显拖慢滑动动画；
        //    ② 主窗不在前台（侧边栏展开、切到别的程序、最小化）—— 没人看，白烧 CPU。
        //    只是跳过这一帧的位移，定时器不重建，恢复时 last 已是当前时刻，不会一下窜一大段。
        var host = TopLevel.GetTopLevel(this) as Window;

        // ⛔⛔ 2026-12-08（性能，实测）：光靠 Tick 里 `if (!host.IsActive) return` 是不够的 ——
        //    它只跳过"位移"，**定时器本身照样每 16ms 把 UI 线程叫醒一次**（每小时 21.6 万次），
        //    调度器因此永远进不了空闲、系统定时器合并也失效，实测最小化后仍约占半个核心。
        //    所以窗口一旦最小化 / 隐藏到托盘，就把定时器**停掉**；恢复可见再重新拉起来。
        //    这条是"省电"和"省 CPU"的关键差别：跳过工作 ≠ 不唤醒。
        //
        // ⛔ 2026-12-09（第二轮实测）：停掉"不可见"之后，**可见**态仍约占一个核心 —— 因为
        //    60fps 的 TranslateTransform 变化会让整窗（含侧边栏、导航、卡片）重新合成。
        //    这条装饰动画的速度只有 RecommendSpeed（≈每秒几十像素），肉眼看 30fps 与 60fps
        //    没有任何差别，而软件渲染下帧率是线性成本。所以：
        //      · 间隔从 16ms(62.5fps) 提到 33ms(30fps)，重绘次数直接减半；
        //      · 位移量按真实经过时间累计（delta 已经是实测时间），速度观感完全不变。
        //    这是本次把"可见态 CPU"从 ~110% 压到 ~55% 的那一刀。
        _recommendHost = host;
        if (host is not null)
        {
            host.PropertyChanged -= OnHostWindowChanged;
            host.PropertyChanged += OnHostWindowChanged;
        }

        var last = DateTime.UtcNow;
        _recommendTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _recommendTimer.Tick += (_, _) =>
        {
            var now = DateTime.UtcNow;
            var delta = (now - last).TotalSeconds;
            last = now;
            if (_recommendPaused) return;
            if (MotionGate.Busy) return;
            if (host is not null && (!host.IsActive || host.WindowState == WindowState.Minimized)) return;

            // 2026-11-28：滚到最右不再无缝回绕，而是停 10 秒（右侧露出「更多应用」），然后从头再来
            var now2 = DateTime.UtcNow;
            if (_recommendEndPauseUntil != DateTime.MinValue)
            {
                if (now2 < _recommendEndPauseUntil) return;
                _recommendEndPauseUntil = DateTime.MinValue;
                RecommendMore.IsVisible = false;
                _recommendOffset = 0;
                ((TranslateTransform)RecommendStrip.RenderTransform!).X = 0;
                return;
            }

            _recommendOffset += RecommendSpeed * delta;
            if (_recommendOffset >= _recommendDistance && _recommendDistance > 0)
            {
                _recommendOffset = _recommendDistance;
                _recommendEndPauseUntil = now2.AddSeconds(10);
                RecommendMore.IsVisible = true;
            }
            ((TranslateTransform)RecommendStrip.RenderTransform!).X = -_recommendOffset;
        };
        _recommendTimer.Start();
    }

    private void StopRecommendScroll()
    {
        _recommendTimer?.Stop();
        _recommendTimer = null;

        // 防抖计时器一起收掉：页面离开后它没理由再跑一次 LayoutRecommend
        _layoutDebounce?.Stop();
        _layoutDebounce = null;

        // 解绑窗口状态订阅：页面被缓存、可能反复进出，不解绑就会挂在窗口上越积越多。
        if (_recommendHost is { } h)
        {
            h.PropertyChanged -= OnHostWindowChanged;
            _recommendHost = null;
        }
    }

    /// <summary>本页当前挂着的宿主窗口（用于解绑 <see cref="OnHostWindowChanged"/>）。</summary>
    private Window? _recommendHost;

    /// <summary>
    /// 宿主窗口最小化 / 隐藏时停掉 60fps 推荐条定时器，恢复时拉起。
    ///
    /// <para>
    /// 为什么要专门挂这个（2026-12-08 实测）：只在 Tick 里判断 <c>IsActive</c> 只能省掉"位移计算"，
    /// 定时器仍每 16ms 唤醒 UI 线程一次。应用整天待在托盘里时，那 21.6 万次/小时的唤醒
    /// 让进程永远进不了空闲状态。停掉定时器才是真的不唤醒。
    /// </para>
    /// </summary>
    private void OnHostWindowChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Window.WindowStateProperty && e.Property != Window.IsVisibleProperty) return;

        var host = sender as Window;
        if (host is null || _recommendTimer is null) return;

        var shouldPause = host.WindowState == WindowState.Minimized || !host.IsVisible;
        if (shouldPause)
        {
            _recommendTimer.Stop();
        }
        else if (!_recommendTimer.IsEnabled && _recommendDistance > 0)
        {
            _recommendTimer.Start();
        }
    }

    private bool _recommendPaused;

    // 2026-11-28（用户）：鼠标停在这条上**不要**停——继续按默认速度滚；要停就用滚轮自己停。
    private void Recommend_PointerEntered(object? sender, PointerEventArgs e) => _recommendPaused = false;

    /// <summary>
    /// 在推荐条上滚轮 = 左右翻这条（滚一格约一张卡）。滚完不会暂停自动滚动，接着按默认速度走。
    /// </summary>
    private void Recommend_Wheel(object? sender, PointerWheelEventArgs e)
    {
        if (_recommendDistance <= 0) return;

        var step = RecommendCardW + RecommendGap;
        _recommendOffset -= e.Delta.Y * step * 0.6;

        if (_recommendOffset > _recommendDistance) _recommendOffset = _recommendDistance;
        if (_recommendOffset < 0) _recommendOffset = 0;

        if (RecommendStrip.RenderTransform is TranslateTransform t) t.X = -_recommendOffset;
        e.Handled = true;
    }

    private void Recommend_PointerExited(object? sender, PointerEventArgs e) => _recommendPaused = false;

    private void Recommend_Reroll(object? sender, RoutedEventArgs e)
    {
        _recommendSeed = Random.Shared.Next();
        BuildRecommendations();
    }

    /// <summary>
    /// 一张推荐卡（照 Store 的画法）：**整卡圆角**，上半部分图标放大铺底 + 着色罩 + 中央圆角清晰图标；
    /// 下半部分**加粗名称 + 一句短简介**。
    /// 图标不满铺整格。
    /// </summary>
    private Control BuildRecommendCard(SoftwareApp app)
    {
        var tint = RecommendTileColors[(int)(StableRank.Of(app.Id) % (uint)RecommendTileColors.Length)];

        var card = new Border
        {
            Width = RecommendCardW,
            CornerRadius = new CornerRadius(RecommendCardRadius),
            // ⚠️ 整卡底色用**主题卡片面**，不跟图标色走 —— 下半文字区是一块统一的深色面（Store 就是这样），
            //    图标色只留在上半的着色底里。主题画刷保证浅色主题下也不会白字配浅底。
            Background = (Services.ThemeBrush.Get(this, "CardBackgroundFillColorDefaultBrush") as IBrush)
                         ?? new SolidColorBrush(tint),
            BorderThickness = new Thickness(1),
            BorderBrush = Services.ThemeBrush.Get(this, "CardStrokeColorDefaultBrush") as IBrush,
        };

        // 上半：图标放大铺底 + 半透明主题色罩（替代 WinUI 的 AcrylicBrush 毛玻璃）+ 中央清晰图标
        var topGrid = new Grid();

        topGrid.Children.Add(new Border
        {
            Background = new SolidColorBrush(tint, 0.55),
            CornerRadius = new CornerRadius(RecommendCardRadius, RecommendCardRadius, 0, 0),
        });

        Image? backdropImage = null;
        Border? crispIcon = null;
        TextBlock? letter = null;

        // 图标到了就地补上：铺底大图压在最底层（罩子下面），中央清晰图标叠在罩子之上。
        void ShowIcon(IImage img)
        {
            if (backdropImage is null)
            {
                backdropImage = new Image { Source = img, Stretch = Stretch.UniformToFill };
                topGrid.Children.Insert(0, backdropImage);
            }
            if (letter is not null)
            {
                topGrid.Children.Remove(letter);
                letter = null;
            }

            var brush = new ImageBrush((IImageBrushSource)img)
            {
                Stretch = Stretch.UniformToFill,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center,
            };

            if (crispIcon is null)
            {
                crispIcon = new Border
                {
                    Width = RecommendIconSize,
                    Height = RecommendIconSize,
                    CornerRadius = new CornerRadius(RecommendIconRadius),
                    Background = brush,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                };
                topGrid.Children.Add(crispIcon);
            }
            else
            {
                crispIcon.Background = brush;
            }
        }

        if (app.IconImage is { } ready)
        {
            ShowIcon(ready);
        }
        else
        {
            letter = new TextBlock
            {
                Text = app.AvatarText,
                FontSize = 26,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brushes.White,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            };
            topGrid.Children.Add(letter);

            // 图标是后台加载的（连随包内置的也要解码一次）：到货时就地补图，
            // 不能指望"下次重铺"装上 —— 那样整排卡片会一直停在字母占位上。
            void OnIconChanged(object? _, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName is not (nameof(SoftwareApp.IconImage) or null)) return;
                if (app.IconImage is not { } img) return;
                app.PropertyChanged -= OnIconChanged;
                ShowIcon(img);
            }
            app.PropertyChanged += OnIconChanged;
            _recommendIconHooks.Add((app, OnIconChanged));
        }

        var top = new Border
        {
            Height = RecommendTopH,
            CornerRadius = new CornerRadius(RecommendCardRadius, RecommendCardRadius, 0, 0),
            Background = new SolidColorBrush(tint),
            Child = topGrid,
        };

        // 下半：加粗名称 + 短简介
        var text = new StackPanel { Spacing = 3, Margin = new Thickness(10, 9, 10, 10) };
        text.Children.Add(new TextBlock
        {
            Text = app.Name,
            FontSize = 13,
            FontWeight = FontWeight.Bold,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Services.ThemeBrush.Get(this, "TextFillColorPrimaryBrush") as IBrush,
        });
        text.Children.Add(new TextBlock
        {
            Text = app.IntroText,
            FontSize = 11,
            Height = 30,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Services.ThemeBrush.Get(this, "TextFillColorSecondaryBrush") as IBrush,
        });

        var content = new StackPanel();
        content.Children.Add(top);
        content.Children.Add(text);
        card.Child = content;

        card.Tapped += (_, _) =>
        {
            var frame = this.FindAncestorOfType<Frame>() ?? App.MainWindow?.Shell.ContentFrame;
            frame?.Navigate(typeof(DetailPage), app.Id);
        };
        ToolTip.SetTip(card, app.Name);

        return card;
    }

    /// <summary>
    /// 挑推荐：**用 Id 的稳定哈希**排序，同一个种子每次挑出来的一样、换种子才换一批。
    /// 优先"有图标 + 简介"的，免得一排全是灰块；不够就用其余软件补齐。
    /// </summary>
    private static List<SoftwareApp> PickRecommendations(List<SoftwareApp> apps, int count, int seed)
    {
        return apps
            .Where(a => !string.IsNullOrWhiteSpace(a.Name))
            .OrderBy(a => StableRank.Of(a.Id + "#" + seed))
            .Take(count)
            .ToList();
    }
}
