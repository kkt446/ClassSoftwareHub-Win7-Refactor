using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

public sealed partial class SidebarLibraryPage
{
    // ── 跟手的那张"替身卡片" ──────────────────────────────────────────────
    //
    // 它有两层内容（库卡片样式 / 预览格子样式）叠在一起，靠透明度交叉切换：
    // 从库里拖出来时是卡片大小、卡片样子；拖进预览条就一边缩小一边换成格子样子。
    // 位置**不是**在移动事件里算的 —— 尺寸是动画在改，移动事件频率又和尺寸动画无关，
    // 两边各算各的就会差一帧、看起来就是"错位"。统一放到每帧回调里算，永远对齐。

    private void ShowGhost()
    {
        if (_dragId is null || SidebarModules.Find(_dragId) is not { } m) return;

        // 从预览里拖出来：本来就是格子体积；从库里拖：先用卡片的真实体积
        _ghostTileMode = _dragFromPreview;
        var w = _ghostTileMode ? TileW : (_srcW > 1 ? _srcW : TileW);
        var h = _ghostTileMode ? TileH : (_srcH > 1 ? _srcH : TileH);

        _ghostCard = GhostCardContent(m);
        _ghostTile = GhostTileContent(m);
        _ghostCard.Opacity = _ghostTileMode ? 0 : 1;
        _ghostTile.Opacity = _ghostTileMode ? 1 : 0;

        var layers = new Grid();
        layers.Children.Add(_ghostCard);
        layers.Children.Add(_ghostTile);

        var ghost = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(8),
            Background = Views.SidebarBrush.Get(this, "ModCardBg"),
            BorderBrush = Views.SidebarBrush.Get(this, "ModAccent"),
            BorderThickness = new Thickness(1.5),
            Opacity = 0.95,
            Child = layers,
            // ⚠️ 原版是 ThemeShadow + Translation(0,0,32)（WinUI 合成器的 3D 投影）；
            //    Avalonia 用 BoxShadow 还原同一观感（向上浮起的投影）。
            BoxShadow = new BoxShadows(new BoxShadow { OffsetY = 8, Blur = 24, Color = Color.FromArgb(60, 0, 0, 0) }),
        };

        _ghost = ghost;
        DragLayer.Children.Add(ghost);
        HookGhostFrame();
        PlaceGhost();
    }

    /// <summary>ghost 里的"库卡片"层（横排：图标 + 名称 / 说明）。</summary>
    private Control GhostCardContent(SidebarModule m)
    {
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = m.Name,
            FontSize = 14.5,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Views.SidebarBrush.Get(this, "ModText")
        });
        text.Children.Add(new TextBlock
        {
            Text = m.Hint,
            FontSize = 11.5,
            Opacity = 0.65,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Views.SidebarBrush.Get(this, "ModTextDim")
        });

        // ⚠️ 原版 ColumnSpacing=12 → 文本列自带 12 的左边距
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        grid.Children.Add(new FontIcon
        {
            Glyph = m.Glyph,
            FontSize = 20,
            VerticalAlignment = VerticalAlignment.Center
        });
        text.Margin = new Thickness(12, 0, 0, 0);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    /// <summary>ghost 里的"预览格子"层（竖排：图标 + 短名，跟真侧边栏一个模样）。</summary>
    private Control GhostTileContent(SidebarModule m)
    {
        var content = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        content.Children.Add(new FontIcon
        {
            Glyph = m.Glyph,
            FontSize = 19,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        content.Children.Add(new TextBlock
        {
            Text = m.ShortName,
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = Views.SidebarBrush.Get(this, "ModText")
        });
        return content;
    }

    /// <summary>
    /// 把 ghost 在「库卡片尺寸」和「预览格子尺寸」之间平滑过渡（进/出预览条时切）。
    /// ⚠️ 原版是 Storyboard + DoubleAnimation（依赖动画）；Avalonia 没有 Storyboard，
    ///    尺寸/透明度动画统一并进本页自己的补间引擎（时长、缓动照搬）。
    /// </summary>
    private void MorphGhost(bool toTile)
    {
        if (_ghost is null || _ghostTileMode == toTile) return;
        _ghostTileMode = toTile;

        var fromW = _ghost.Width;
        var fromH = _ghost.Height;
        var toW = toTile ? TileW : (_srcW > 1 ? _srcW : TileW);
        var toH = toTile ? TileH : (_srcH > 1 ? _srcH : TileH);

        Tween01(_ghost, MorphMs, easeInOut: false, p =>
        {
            if (_ghost is null) return;
            _ghost.Width = fromW + (toW - fromW) * p;
            _ghost.Height = fromH + (toH - fromH) * p;
        });

        if (_ghostCard is not null) FadeElement(_ghostCard, toTile ? 0 : 1, MorphMs / 2);
        if (_ghostTile is not null) FadeElement(_ghostTile, toTile ? 1 : 0, MorphMs / 2);
    }

    private void HookGhostFrame()
    {
        if (_ghostFrameHooked) return;
        // ⚠️ 原版挂 CompositionTarget.Rendering（WinUI 合成器的每帧回调）；
        //    Avalonia 里等价的公开入口不稳定，用 15ms 的 DispatcherTimer 兜住（≈60fps，与补间同款）。
        _ghostFrameTick ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
        _ghostFrameTick.Tick -= OnGhostFrame;
        _ghostFrameTick.Tick += OnGhostFrame;
        _ghostFrameTick.Start();
        _ghostFrameHooked = true;
    }

    private void UnhookGhostFrame()
    {
        if (!_ghostFrameHooked) return;
        _ghostFrameTick?.Stop();
        _ghostFrameHooked = false;
    }

    /// <summary>
    /// 每帧把 ghost 摆到"指针减去抓点比例"的位置。
    /// ⚠️ 用 Bounds（布局后的真值），不是 Width —— 后者是动画的目标值，
    ///    在 150ms 的收缩过程里读它，位置会和看得见的尺寸对不上，又变成错位。
    ///    （原版读 ActualWidth / ActualHeight；Avalonia 的对应物是 Bounds.Width / Bounds.Height。）
    /// </summary>
    private void OnGhostFrame(object? sender, EventArgs e) => PlaceGhost();

    private void PlaceGhost()
    {
        if (_ghost is null) return;
        var w = _ghost.Bounds.Width > 0.5 ? _ghost.Bounds.Width : _ghost.Width;
        var h = _ghost.Bounds.Height > 0.5 ? _ghost.Bounds.Height : _ghost.Height;
        Canvas.SetLeft(_ghost, _pointerInLayer.X - _grabRatio.X * w);
        Canvas.SetTop(_ghost, _pointerInLayer.Y - _grabRatio.Y * h);
    }

    private void HideGhost()
    {
        UnhookGhostFrame();
        if (_ghost is null) return;
        DragLayer.Children.Remove(_ghost);
        _ghost = null;
        _ghostCard = null;
        _ghostTile = null;
    }

    /// <summary>
    /// 落位后的"收势"：把提起来的那几样装饰退场（透明度补满 + 可选的"轻落一下"收缩），
    /// 走完才把替身撤掉。
    ///
    /// 为什么要有这一步：落位若是一帧里 <c>HideGhost()</c> + <c>Refresh()</c>
    /// 直接交接 —— "提起来"的三样标记（蓝描边 1.5px、投影、Opacity 0.95）在**一帧之内**同时蒸发，
    /// 底下的卡同时由灰变亮，就是那下突变。拆成"先就位、再收势、最后撤替身"三步才干净。
    ///
    /// ⚠️「轻落一下」（「动画方案」选了它才有）：替身先轻微下沉再缓出复位。
    ///    选了「平滑收势」时 <see cref="_dropDip"/> 就是 1.0，整段跳过 —— 别起一个原地不动的动画白占资源。
    /// ⚠️ 上游这段走 Composition 的关键帧动画（Scale.X/Y 上挂着 PopGhost 的动画，基础值会被盖住）；
    ///    本仓库的替身没有 Composition 那层浮起动画，直接用 RenderTransform 缩放即可，观感一致。
    /// ⚠️ 纯装饰：一律 try/catch —— 坏了顶多收势不好看，绝不能影响交接。
    /// </summary>
    private void SettleGhost(Action done)
    {
        if (_ghost is not { } g) { done(); return; }

        UnhookGhostFrame();                 // 别再让它每帧跟着指针摆 —— 就定在松手那一格收势
        _flying = true;                     // 收势期间挡住新的按下（见 BeginPress）

        var fromOpacity = g.Opacity;

        StartTween(g, t =>
        {
            try
            {
                g.Opacity = fromOpacity + (1.0 - fromOpacity) * t;

                // 「轻落一下」：0 → 最低点（压下去）→ 缓出复位（尾巴长）
                if (_dropDip < 0.999)
                {
                    var scale = t < DipAt
                        ? 1.0 + (_dropDip - 1.0) * (t / DipAt)
                        : _dropDip + (1.0 - _dropDip) * EaseOutCubic((t - DipAt) / (1 - DipAt));
                    g.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
                    g.RenderTransform = new ScaleTransform(scale, scale);
                }
            }
            catch { /* 纯装饰 */ }
        }, 0, 1, SettleMs, easeInOut: false, done: () =>
        {
            _flying = false;                // ⚠️ 闸门等替身真的收掉再解
            done();
        });
    }

}
