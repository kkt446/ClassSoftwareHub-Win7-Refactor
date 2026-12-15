using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.Desktop.Controls;

public partial class OobeWelcomeIntro : UserControl
{
    // ── 小工具 ───────────────────────────────────────────────────────────

    /// <summary>把 0~1 的进度逐帧交给调用方；16ms 一帧，跑满就停。动画被中途截断也不会留下半截状态。</summary>
    private static async Task TweenAsync(double durationMs, Action<double> apply)
    {
        var start = Environment.TickCount64;
        while (true)
        {
            var t = Math.Min(1, (Environment.TickCount64 - start) / durationMs);
            apply(t);
            if (t >= 1) break;
            await Task.Delay(16);
        }
    }

    private static async Task FadeAsync(Control element, double from, double to, double durationMs)
    {
        try
        {
            await TweenAsync(durationMs, t => element.Opacity = Lerp(from, to, t));
        }
        catch (Exception ex)
        {
            AppLog.Catch("oobe", "欢迎页淡入动画", ex, LogLevel.Debug);
        }
        finally
        {
            element.Opacity = to;
        }
    }

    private static double Lerp(double from, double to, double p) =>
        from + (to - from) * Math.Clamp(p, 0, 1);

    private static double EaseOutCubic(double p)
    {
        p = Math.Clamp(p, 0, 1);
        return 1 - Math.Pow(1 - p, 3);
    }

    private static double EaseOutQuad(double p)
    {
        p = Math.Clamp(p, 0, 1);
        return 1 - (1 - p) * (1 - p);
    }

    private static double EaseInQuart(double p)
    {
        p = Math.Clamp(p, 0, 1);
        return p * p * p * p;
    }

    /// <summary>按标语的字体量一段文字的显示宽度（品牌名里没有空格，不用管行尾裁剪）。</summary>
    private static double MeasureText(string text)
    {
        var probe = new TextBlock
        {
            Text = text,
            FontSize = SloganFontSize,
            FontWeight = FontWeight.Bold,
        };
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return probe.DesiredSize.Width;
    }

    private static Task Delay(double ms) => Task.Delay(TimeSpan.FromMilliseconds(ms));
}
