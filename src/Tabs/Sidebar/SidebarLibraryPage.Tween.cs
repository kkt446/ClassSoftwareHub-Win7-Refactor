using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Threading;

namespace ClassSoftwareHub.Desktop.Pages;

public sealed partial class SidebarLibraryPage
{
    // ── 位移补间：自己按帧插值（别改回 TranslateTransform） ─────────────────
    //
    // 为什么行位移没法用动画、只能这样一帧一帧算：**见下面 <see cref="RowShift"/> 的注释** ——
    // 真正的自变量是"位移有没有到达自身高度"，到达了就整片不重画。
    // 所以行位移只能改 Margin，而 Margin 是布局属性，没有对应的 Animation 类型，只能自己插值。
    //
    // ⚠️ 别重走这两次误判（2026-09-29 各浪费一轮）：
    //    ① 以为"漏了 EnableDependentAnimation"；② 以为"照抄 MainWindow.PlaySheetAnimation 的写法就行"。
    //    两次的依赖属性值都在逐帧正常变化，屏幕却一动不动。
    // （移植版里尺寸 / 透明度动画也统一走这套补间 —— Avalonia 没有 Storyboard，见 MorphGhost 的注释。）

    private sealed class SlideTween
    {
        public object Key = null!;              // 补间的归属（通常是控件本身）；同 key 的新补间顶掉旧的
        public Action<double> Apply = _ => { };
        public double From;
        public double To;
        public int Ms;
        public long StartMs;
        public bool EaseInOut;
        public Action? Done;
    }

    private static readonly List<SlideTween> _tweens = new();
    private static DispatcherTimer? _tweenTick;
    private static DispatcherTimer? _ghostFrameTick;

    /// <summary>
    /// 读 / 写一行的让位偏移。
    ///
    /// ⚠️⚠️ **偏移走 Margin，不走 RenderTransform**（2026-09-29 实测，这条是整件事的根）：
    ///    只要用 <c>TranslateTransform.Y</c> 把一行挪到"整个离开它自己那一格"（我们的让位恰好就是挪一格 = 59 = 行高 + 间距），
    ///    在 WinUI 3 上这行就**整片不再重画** —— 依赖属性的值是对的（TransformToVisual 读出来分毫不差），
    ///    但屏幕上一片空白。用户看到的就是「一旦我下滑，剩下的组件全部划消失了」。
    ///    对照实验（同一帧、同一数值 30）：走 RenderTransform 但没离开格子的两行**画得出来**；
    ///    整格离开的两行**完全看不到**。改成 Margin 就正常 —— 它是布局属性，走的是和 Height 同一条必然重画的路径。
    ///    负的 Bottom 刚好把 Top 顶掉，所以这一行总占高不变、后面的行不会被顶走。
    ///    （Avalonia 的布局也是 Margin 驱动，同一招照搬。）
    /// </summary>
    private static double RowShift(Control row) => row.Margin.Top;

    private static void SetRowShift(Control row, double v)
    {
        row.Margin = new Thickness(0, v, 0, -v);
    }

    /// <summary>把行挪到目标偏移。animate=false 直接落值（用于"刚拿起来"那一下）。</summary>
    private void SlideRow(Control row, double to, bool animate)
    {
        if (!animate)
        {
            CancelTween(row);
            SetRowShift(row, to);
            return;
        }

        var from = RowShift(row);
        if (Math.Abs(from - to) < 0.5) return;

        StartTween(row, v => SetRowShift(row, v), from, to, SlotMs, easeInOut: false, done: null);
    }

    /// <summary>0→1 的归一化补间（尺寸 / 透明度 / 垫片高度都用它）。</summary>
    private static void Tween01(object key, int ms, bool easeInOut, Action<double> apply) =>
        StartTween(key, apply, 0, 1, ms, easeInOut, null);

    /// <summary>起一个补间。同一 key 上已有的补间被顶掉（后发制人）。</summary>
    private static void StartTween(object key, Action<double> apply, double from, double to, int ms,
                                   bool easeInOut, Action? done)
    {
        CancelTween(key);
        _tweens.Add(new SlideTween
        {
            Key = key,
            Apply = apply,
            From = from,
            To = to,
            Ms = ms,
            StartMs = Environment.TickCount64,
            EaseInOut = easeInOut,
            Done = done
        });
        EnsureTweenTick();
    }

    private static void CancelTween(object key)
    {
        for (var i = _tweens.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(_tweens[i].Key, key)) _tweens.RemoveAt(i);
        }
    }

    private static void EnsureTweenTick()
    {
        if (_tweenTick is null)
        {
            _tweenTick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
            _tweenTick.Tick += (_, _) => StepTweens();
        }
        if (!_tweenTick.IsEnabled) _tweenTick.Start();
    }

    private static void StepTweens()
    {
        for (var i = _tweens.Count - 1; i >= 0; i--)
        {
            var tw = _tweens[i];
            var p = tw.Ms <= 0 ? 1 : Math.Min(1, (Environment.TickCount64 - tw.StartMs) / (double)tw.Ms);
            var e = tw.EaseInOut ? EaseInOutCubic(p) : EaseOutCubic(p);
            tw.Apply(tw.From + (tw.To - tw.From) * e);

            if (p >= 1)
            {
                _tweens.RemoveAt(i);
                tw.Done?.Invoke();      // ⚠️ 放在移除之后：回调里可能 Refresh()（整列表换掉）
            }
        }
        if (_tweens.Count == 0) _tweenTick?.Stop();
    }

    private static double EaseOutCubic(double p) => 1 - Math.Pow(1 - p, 3);

    private static double EaseInOutCubic(double p) =>
        p < 0.5 ? 4 * p * p * p : 1 - Math.Pow(-2 * p + 2, 3) / 2;

    /// <summary>
    /// 透明度淡入淡出（原版 Storyboard + FillBehavior.Stop 的等价物）：
    /// 先把基准值写成目标值，再用补间从旧值滑过去，动画结束正好落在基准值上。
    /// </summary>
    private static void FadeElement(Control el, double to, int ms)
    {
        if (Math.Abs(el.Opacity - to) < 0.01) return;
        var from = el.Opacity;
        el.Opacity = to;                                // 基准值 = 目标值：动画跑完自动交还给它
        Tween01(el, ms, easeInOut: false, p => el.Opacity = from + (to - from) * p);
    }

    /// <summary>指针是不是按在某个可点控件上（那些小按钮要自己处理点击，别被拖拽抢走）。
    /// ⚠️ Avalonia 11 没有 WinUI 的 ButtonBase 基类可用，这里枚举预览里实际会用到的可点控件。</summary>
    private static bool InsideButton(object? src)
    {
        var d = src as Visual;
        while (d is not null)
        {
            // 原版判 ButtonBase；Avalonia 里等价覆盖：Button（操作按钮）+ ToggleSwitch（底部五颗开关）
            if (d is Button or ToggleSwitch) return true;
            d = d.GetVisualParent();
        }
        return false;
    }

    /// <summary>拖拽过程的流水账（出问题看 %LOCALAPPDATA%\ClassSoftwareHub\layout.log）。</summary>
    private void Log(string text)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClassSoftwareHub");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "layout.log"),
                $"[{DateTime.Now:HH:mm:ss.fff}] {text}{Environment.NewLine}");
        }
        catch
        {
            // 日志写不进去就算了
        }
    }

    private void MoveTo(string id, int index)
    {
        var from = _ids.IndexOf(id);
        if (from >= 0)
        {
            if (from < index) index--;                  // 先摘后插，位置要减一
            _ids.RemoveAt(from);
        }

        index = Math.Clamp(index, 0, _ids.Count);
        _ids.Insert(index, id);
        Save();
        Refresh();
    }
}
