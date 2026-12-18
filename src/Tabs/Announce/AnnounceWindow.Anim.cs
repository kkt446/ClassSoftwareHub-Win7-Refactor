using System;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class AnnounceWindow : Window
{
    // ════════════════════════ 动画工具 ════════════════════════

    /// <summary>
    /// 淡入淡出。Avalonia 没有 Storyboard，用 Transitions（改属性值即开始过渡）等价实现；
    /// 延迟起跳用一次性计时器（Transition 没有 BeginTime）。
    /// </summary>
    private static void Fade(Control element, double from, double to, int ms, int beginMs = 0,
                             Easing? easing = null)
    {
        element.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(ms),
                Easing = easing ?? new CubicEaseOut(),
            },
        };
        element.Opacity = Math.Clamp(from, 0, 1);
        Delayed(beginMs, () => element.Opacity = Math.Clamp(to, 0, 1));
    }

    /// <summary>给变换对象挂一条 double 过渡（ScaleX / ScaleY / X 等都用它）。</summary>
    private static void AttachTransition(Transform transform, AvaloniaProperty property, int ms,
                                         Easing? easing = null)
    {
        transform.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = property,
                Duration = TimeSpan.FromMilliseconds(ms),
                Easing = easing ?? new CubicEaseOut(),
            },
        };
    }

    /// <summary>一次性延时（Avalonia Transition 无 BeginTime，交错 / 延迟起跳用它）。</summary>
    private static void Delayed(int ms, Action action)
    {
        if (ms <= 0)
        {
            action();
            return;
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            action();
        };
        timer.Start();
    }
}
