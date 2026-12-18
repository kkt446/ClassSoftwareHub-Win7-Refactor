using System;
using System.Collections.Generic;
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

public partial class OobeWelcomeIntro : UserControl
{
    // ── 时间线 ───────────────────────────────────────────────────────────

    private void StartPlay()
    {
        if (_played || !_built) return;
        _played = true;

        if (!OobeMotion.AnimationsEnabled)
        {
            ShowFinalStatic();
            RaiseCompleted();
            return;
        }

        _ = PlayAsync();
    }

    private async Task PlayAsync()
    {
        try
        {
            MarqueeCanvas.IsVisible = true;
            StartMarqueeScroll();
            _ = FadeAsync(MarqueeCanvas, 0, 1, 220);

            // 第 1 幕：空窗留一口气，再让跑马灯起来
            await Delay(320);
            if (_stop) return;

            // 第 2 幕：滚一段
            await Delay(1800);
            if (_stop) return;

            // 第 3 幕：整层向左下滚出，标语在中线上露出来
            _ = AnimateMarqueeExitAsync();
            await Delay(160);

            // 第 4 幕：逐字曲线飞入（和跑马灯退场有一小段重叠，衔接更顺）
            FlyInSlogan();
            await Delay(900);
            if (_stop) return;

            await Delay(260);
            if (_stop) return;

            // 第 5 幕：整行乱码，同时在乱码里逐渐认字、逐渐变短，最后正好缩成品牌名
            await ScrambleToBrand();
            if (_stop) return;

            await Delay(260);
            if (_stop) return;

            // 交接给真正的品牌名控件（同一套字位，一帧换过去看不出变化）
            HandOffToWordmark();
            if (_stop) return;

            await Delay(60);
            if (_stop) return;

            // 第 6 幕：品牌名落回自然位置，图标 / 欢迎语 / 版本号围上来
            _ = DescendAsync();
            await Delay(680);
            if (_stop) return;

            RaiseCompleted();
        }
        catch (Exception ex)
        {
            AppLog.Catch("oobe", "播放欢迎页开场动画", ex, LogLevel.Debug);
            ShowFinalStatic();
            RaiseCompleted();
        }
    }

    private void StartMarqueeScroll()
    {
        StopMarquee();

        foreach (var row in _marqueeRows) row.Move.X = row.StartX;

        _marqueeStartedAt = Environment.TickCount64;
        _marqueeTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render,
            (_, _) => TickMarquee());
        _marqueeTimer.Start();
    }

    private void TickMarquee()
    {
        if (_stop) return;

        var elapsed = Environment.TickCount64 - _marqueeStartedAt;
        foreach (var row in _marqueeRows)
        {
            var travel = row.SpeedPxPerMs * elapsed % row.CopyWidth;
            row.Move.X = row.StartX - travel;
        }
    }

    private async Task AnimateMarqueeExitAsync()
    {
        try
        {
            await TweenAsync(560, t =>
            {
                var p = EaseInQuart(t);
                MarqueeShift.X = -_stageWidth * 1.5 * p;
                MarqueeShift.Y = _stageHeight * 0.35 * p;
            });
        }
        catch (Exception ex)
        {
            AppLog.Catch("oobe", "跑马灯退场动画", ex, LogLevel.Debug);
        }
        finally
        {
            if (!_stop)
            {
                StopMarquee();
                MarqueeCanvas.IsVisible = false;
            }
        }
    }

    /// <summary>每个字符从画面左侧外沿沿一条弧线落到自己的字位；带点横向拉伸当动态模糊。</summary>
    private void FlyInSlogan()
    {
        LineCanvas.IsVisible = true;
        LineCanvas.Opacity = 1;

        var plan = new List<(GlyphSlot Slot, double Delay, double Duration, double Jitter, double StartX)>();
        var order = 0;
        foreach (var slot in _slots)
        {
            var delay = order * 10 + _random.Next(0, 28);
            var duration = 250 + _random.NextDouble() * 130;
            var jitter = (_random.NextDouble() - 0.5) * 56;

            // 一律从画面左侧外沿起飞（不依赖字位，飞到的是相对位移）
            var startX = -(_stageWidth + 80 + _random.NextDouble() * 220);

            slot.Move.X = startX;
            slot.Move.Y = jitter;
            slot.Scale.ScaleX = 1.4;
            slot.Scale.ScaleY = 1.4;
            slot.Block.Opacity = 0;

            plan.Add((slot, delay, duration, jitter, startX));
            order++;
        }

        _ = FlyInAsync(plan);
    }

    private async Task FlyInAsync(List<(GlyphSlot Slot, double Delay, double Duration, double Jitter, double StartX)> plan)
    {
        const double total = 900;
        try
        {
            await TweenAsync(total, t =>
            {
                var elapsed = t * total;
                foreach (var (slot, delay, duration, jitter, startX) in plan)
                {
                    var local = elapsed - delay;

                    slot.Move.X = Lerp(startX, 0, EaseOutCubic(local / duration));
                    slot.Move.Y = Lerp(jitter, 0, EaseOutQuad(local / (duration * 0.9)));
                    slot.Scale.ScaleX = Lerp(1.4, 1, EaseOutCubic(local / (duration * 0.8)));
                    slot.Scale.ScaleY = Lerp(1.4, 1, EaseOutCubic(local / (duration * 0.8)));
                    slot.Block.Opacity = Math.Clamp((local - 30) / 90, 0, 1);
                }
            });
        }
        catch (Exception ex)
        {
            AppLog.Catch("oobe", "标语飞入动画", ex, LogLevel.Debug);
        }
        finally
        {
            foreach (var (slot, _, _, _, _) in plan)
            {
                slot.Move.X = 0;
                slot.Move.Y = 0;
                slot.Scale.ScaleX = 1;
                slot.Scale.ScaleY = 1;
                slot.Block.Opacity = 1;
            }
        }
    }

    /// <summary>
    /// 第 5 幕：乱码和"字变少"是**同一段时间**里一起发生的 ——
    /// 每个字位各自换字、各自消失，整行按「每格当下多宽」逐帧重排，
    /// 多余的字位一没，后面的字立刻补上来；等噪声散完，这行已经是品牌名的排版。
    ///
    /// <para>
    /// ⛔ 宽度**一律是硬切**，不许做补间：这里要像打字机 ——
    ///    屏幕上此刻是哪些字，行宽就是那些字本身有多宽。字一没，行立刻变短；
    ///    字一认成品牌字母，占宽立刻变成那个字母的字宽。把它做成"平滑收缩"会让
    ///    行宽和实际字形对不上，看着像一条橡皮筋在缩。
    /// </para>
    ///
    /// <para>
    /// ⛔ 也别拆成"先乱码 → 再删字 → 最后整行收拢"三段：那样前两段行宽一动不动，
    ///    收拢那一下就是一次横向突变（用户要的是边乱边短）。
    /// </para>
    /// </summary>
    private async Task ScrambleToBrand()
    {
        var end = PrepareMorphTargets();
        foreach (var slot in _slots) slot.NextTick = 0;

        var start = Environment.TickCount64;
        while (!_stop)
        {
            var elapsed = Environment.TickCount64 - start;
            if (elapsed >= end) break;

            MorphTick(elapsed);
            await Delay(8);
        }

        // 收尾：最后几格也要散干净、认字也要全部落定 —— 之后这行就是品牌名本身
        if (!_stop) MorphTick(end);
    }

    /// <summary>推进一帧：换字 / 消失 / 认字 / 重排。所有位置都由「当下字宽」硬算，不叠加位移。</summary>
    private void MorphTick(double elapsed)
    {
        var total = 0.0;

        foreach (var slot in _slots)
        {
            if (slot.Space)
            {
                // 空格字位同样按时刻硬归零：它也是"多余字位"，只是不画字
                slot.Advance = elapsed >= slot.EliminateAt ? 0 : slot.Width;
                total += slot.Advance;
                continue;
            }

            if (slot.Target is char target)
            {
                if (!slot.Settled)
                {
                    if (elapsed >= slot.ResolveAt)
                    {
                        slot.Settled = true;
                        slot.Block.Text = target.ToString();
                        // 字块宽度直接换成品牌字母自己的字宽：装得下，不会被裁
                        slot.Block.Width = slot.BrandWidth;
                        slot.Block.Opacity = 1;
                        SetGlyphScale(slot, 1);
                    }
                    else
                    {
                        ScrambleGlyph(slot, elapsed);
                    }
                }

                slot.Advance = slot.Settled ? slot.BrandWidth : slot.Width;
            }
            else
            {
                if (!slot.Gone && elapsed >= slot.EliminateAt)
                {
                    slot.Gone = true;
                    slot.Block.IsVisible = false;
                }

                if (!slot.Gone) ScrambleGlyph(slot, elapsed);
                slot.Advance = slot.Gone ? 0 : slot.Width;
            }

            total += slot.Advance;
        }

        // 逐格摆位：字块在格子里居中，格子多宽就摆多宽 —— 格子归零，后面的字当帧补上来
        var x = 0.0;
        foreach (var slot in _slots)
        {
            Canvas.SetLeft(slot.Block, x + (slot.Advance - slot.Block.Width) / 2);
            x += slot.Advance;
        }

        // 整行始终居中：两头一起变短，而不是整句往左缩
        Canvas.SetLeft(SloganLine, (_stageWidth - total) / 2);
    }

    /// <summary>按各自的节拍换一个字；空格槽没有候选字形，什么都不做。</summary>
    private void ScrambleGlyph(GlyphSlot slot, double elapsed)
    {
        if (slot.Glyphs.Length == 0 || elapsed < slot.NextTick) return;

        slot.NextTick = elapsed + 34 + _random.NextDouble() * 40;
        slot.Block.Text = slot.Glyphs[_random.Next(slot.Glyphs.Length)];
    }

    private static void SetGlyphScale(GlyphSlot slot, double scale)
    {
        slot.Scale.ScaleX = scale;
        slot.Scale.ScaleY = scale;
    }

    /// <summary>
    /// 排好这场戏的走位：哪些字位活下来、各自认成哪个字母、什么时候认、多余的什么时候没。
    /// 返回整段 morph 的结束时刻（相对乱码开始，毫秒）。
    /// </summary>
    private double PrepareMorphTargets()
    {
        // 只在能显示字的槽里挑存活字位（空格槽不能变成品牌字母）
        var glyphSlots = new List<int>();
        for (var i = 0; i < _slots.Count; i++)
        {
            if (!_slots[i].Space) glyphSlots.Add(i);
        }

        // 16 个存活字位均匀铺在整行上 —— 认出来的字母从左边排到右边，读起来就是品牌名
        var survivors = new HashSet<int>();
        for (var k = 0; k < Brand.Length; k++)
        {
            var at = (int)Math.Round(k * (glyphSlots.Count - 1) / (double)(Brand.Length - 1));
            survivors.Add(glyphSlots[at]);
        }

        var lastResolve = 0.0;
        var rank = 0;
        var extras = new List<int>();

        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            slot.Advance = slot.Width;

            if (!survivors.Contains(i))
            {
                slot.Target = null;
                extras.Add(i);
                continue;
            }

            var ch = Brand[rank];
            slot.Target = ch;
            slot.BrandWidth = MeasureText(ch.ToString());
            slot.ResolveAt = 160 + rank * 46 + _random.NextDouble() * 70;
            lastResolve = Math.Max(lastResolve, slot.ResolveAt);
            rank++;
        }

        // 多余字位从两端往中间没，时刻**在整段乱码里均匀铺开**：
        // 随机撒时刻会扎堆，一眨眼连着掉好几个，看起来就是一记突缩而不是"边乱边短"。
        var half = (_slots.Count - 1) / 2.0;
        extras.Sort((a, b) => Math.Abs(b - half).CompareTo(Math.Abs(a - half)));
        var span = 620.0 / Math.Max(1, extras.Count - 1);
        var lastGone = 0.0;
        for (var j = 0; j < extras.Count; j++)
        {
            var slot = _slots[extras[j]];
            // 从 0 就开始没：整段乱码里都在变短，而不是先乱一阵再开始删
            slot.EliminateAt = j * span + _random.NextDouble() * 50;
            lastGone = Math.Max(lastGone, slot.EliminateAt);
        }

        return Math.Max(lastResolve, lastGone) + 40;
    }

    /// <summary>
    /// 把中线上那行字交给真正的品牌名控件。两边是同一套字、同一种逐字排版、同一个位置，
    /// 所以可以直接一帧换过去 —— 不需要交叉淡化，也就没有双影。
    ///
    /// ⛔ 不要改回"这边淡出、那边淡入"：只要排版差一个像素，淡化期间就会看到一层重影
    ///    （即用户所述的"突变"，已实际验证）。
    /// </summary>
    private void HandOffToWordmark()
    {
        LineCanvas.IsVisible = false;
        LineCanvas.Opacity = 0;
        Wordmark.Opacity = 1;
    }

    private async Task DescendAsync()
    {
        // 先摆好起点
        Logo.Opacity = 0;
        LogoShift.Y = 14;
        LogoScale.ScaleX = 0.88;
        LogoScale.ScaleY = 0.88;

        WelcomeLine.Opacity = 0;
        WelcomeShift.Y = 18;

        VersionLine.Opacity = 0;
        VersionShift.Y = 8;

        // 品牌名：从画面中线**直线**落到排版里的位置。
        // ⛔ 不要加横向位移（曾有 -22→0 的"弧"）—— 横竖两条动画一叠加，
        //    看上去就是先往左下滑、再往右下滑，用户明确要求直着下来。
        WordmarkShift.X = 0;
        WordmarkShift.Y = _wordmarkLift;

        try
        {
            await TweenAsync(720, t =>
            {
                var elapsed = t * 720;

                WordmarkShift.Y = Lerp(_wordmarkLift, 0, EaseOutCubic(elapsed / 620));

                var logoMove = EaseOutCubic((elapsed - 80) / 460);
                Logo.Opacity = EaseOutCubic((elapsed - 80) / 420);
                LogoShift.Y = Lerp(14, 0, logoMove);
                LogoScale.ScaleX = Lerp(0.88, 1, logoMove);
                LogoScale.ScaleY = Lerp(0.88, 1, logoMove);

                WelcomeLine.Opacity = EaseOutCubic((elapsed - 230) / 380);
                WelcomeShift.Y = Lerp(18, 0, EaseOutCubic((elapsed - 230) / 420));

                VersionLine.Opacity = EaseOutCubic((elapsed - 390) / 320);
                VersionShift.Y = Lerp(8, 0, EaseOutCubic((elapsed - 390) / 320));
            });
        }
        catch (Exception ex)
        {
            AppLog.Catch("oobe", "收尾落位动画", ex, LogLevel.Debug);
        }
        finally
        {
            if (!_stop)
            {
                Logo.Opacity = 1;
                LogoShift.Y = 0;
                LogoScale.ScaleX = 1;
                LogoScale.ScaleY = 1;
                WelcomeLine.Opacity = 1;
                WelcomeShift.Y = 0;
                VersionLine.Opacity = 1;
                VersionShift.Y = 0;
                WordmarkShift.X = 0;
                WordmarkShift.Y = 0;
            }
        }
    }

}
