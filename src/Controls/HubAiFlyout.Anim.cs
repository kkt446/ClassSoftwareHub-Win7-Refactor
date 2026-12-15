using System;
using System.Threading.Tasks;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Services.Diagnostics;

namespace ClassSoftwareHub.Desktop.Controls;

public sealed partial class HubAiFlyout : UserControl
{
    // ── 动画 ─────────────────────────────────────────────────────────────

    /// <summary>
    /// 出场 / 收起：轻微放大（0.96→1）+ 8px 归位 + 淡入，200ms、EaseOut；
    /// 收起 130ms、EaseIn。
    /// ⚠️ 手写插值而不是 <c>Animation.RunAsync(变换对象)</c>：直接驱动 RenderTransform
    ///    在本项目里出现过不生效/抢属性的问题（与 OobeMotion 同一套写法）。
    /// </summary>
    private async Task PlayAppearAsync(bool show, Action? onDone = null)
    {
        var version = ++_appearVersion;
        var durationMs = show ? 200d : 130d;
        var ease = show ? (Easing)new CubicEaseOut() : new CubicEaseIn();

        var fromScale = show ? _scale.ScaleX : 1d;
        var toScale = show ? 1d : 0.98d;
        var fromY = show ? _translate.Y : 0d;
        var toY = show ? 0d : 6d;
        var fromOpacity = show ? 0d : Card.Opacity;
        var toOpacity = show ? 1d : 0d;

        var watch = System.Diagnostics.Stopwatch.StartNew();

        while (true)
        {
            if (version != _appearVersion) return;

            var progress = Math.Min(1d, watch.Elapsed.TotalMilliseconds / durationMs);
            var eased = ease.Ease(progress);

            _scale.ScaleX = fromScale + (toScale - fromScale) * eased;
            _scale.ScaleY = _scale.ScaleX;
            _translate.Y = fromY + (toY - fromY) * eased;
            Card.Opacity = fromOpacity + (toOpacity - fromOpacity) * eased;

            if (progress >= 1d) break;
            await Task.Delay(16);
        }

        onDone?.Invoke();
    }

    /// <summary>
    /// 深色下的表面处理：背景用原生窗口底色，外面描一圈**主题色**边框。
    /// ⚠️ 浅色**不动** —— 浅色观感已确认，无需处理。
    /// </summary>
    private void ApplySurface()
    {
        try
        {
            if (ThemeBrush.IsDark(this))
            {
                Card.Background = ThemeBrush.Get(this, "SolidBackgroundFillColorBaseBrush");
                Card.BorderBrush = ThemeBrush.Get(this, "AccentFillColorDefaultBrush");
            }
            else
            {
                Card.Background = ThemeBrush.Get(this, "HubAiPanelBackground");
                Card.BorderBrush = ThemeBrush.Get(this, "HubAiPanelBorder");
            }
        }
        catch (Exception ex)
        {
            AppLog.Catch("hubai", "设置浮层配色", ex, LogLevel.Debug);
        }
    }
}
