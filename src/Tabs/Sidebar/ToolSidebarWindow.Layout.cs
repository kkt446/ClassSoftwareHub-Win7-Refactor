using System;
using Avalonia;
using Avalonia.Controls;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// <see cref="ToolSidebarWindow"/> 的**尺寸与贴边几何**：窗口该多大、贴在哪、
/// 折叠态尺寸、沿边比例位置。
///
/// <para>
/// 从 4480 行主文件拆出的第二块（2026-12-11）。这一整块是**纯计算**：
/// 输入是设置值与屏幕工作区，输出是像素尺寸/坐标，不建控件、不发消息 ——
/// 唯一副作用是 MoveToEdge 末尾调 MoveWin/ResizeWin（走 Native.cs 里的原语）。
/// </para>
/// <para>
/// ⚠️ Scale() / PlannedSize() / CollapsedSize() 三个是**全局口径**：
/// 布局、动画、命中测试全按它们算。改其中一个都要把三处一起对一遍，
/// 否则会出现「窗口大小和内容对不上」这种只在特定边/特定模块数下才复现的问题。
/// </para>
public sealed partial class ToolSidebarWindow
{
    private double Scale() => RenderScaling > 0 ? RenderScaling : 1.0;

    /// <summary>当前状态下窗口该多大（dip → 物理像素）。尺寸会跟着模块数量走。</summary>
    private PixelSize PlannedSize()
    {
        var scale = Scale();
        // 模块数量：按钮 52 + 间距 3；竖着时面板高度 = 200 + 55×个数（少于 4 个也不缩太多，免得看着空）
        var count = Math.Max(1, _toolButtons.Count);
        // 底排现在能看见几颗（逐颗开关，见 VisibleFooterCount）：尺寸处处按它算，
        // 少一颗竖条矮一截、横条窄一截，一颗不剩时横条还会从两行变一行（薄一截）。
        var footerCount = VisibleFooterCount();
        int dipW, dipH;
        if (_expanded)
        {
            if (UseGridStyle)
            {
                // 图标网格：宽按"一页铺得开的列数"算死（不随模块数变，多了只加页），
                // 高按 顶条 + 网格 + 分页点(可选) + 快捷设置行 加起来，再夹到工作区内。
                // 这条分支**不走 ExpandedLimits** —— 那套为竖排列表设定（横条固定 112 高），
                //    网格面板贴上下边时要自己的一套。
                var g = GridPanelDip();
                var sc = Scale();
                var work = WorkAreaRect();
                dipW = (int)Math.Min(g.W, work.Width / sc - 32);
                dipH = (int)Math.Min(g.H, work.Height / sc - 32);
            }
            else
            {
                var lim = ExpandedLimits();
                if (IsFlat)
                {
                    // 上/下边：竖着两行 —— 第一行工具、第二行底排按钮（一颗不剩就只剩第一行）。
                    // 宽度取**两行里更宽的那行**：底排是固定几颗（不被裁的硬要求），
                    // 工具行多到放不下时由 ToolsScroll 横向滚动兜底。
                    var toolsRow = count * 64 + (count - 1) * 8 + FlatRowPadDip;
                    var footerRow = footerCount > 0
                        ? footerCount * FooterFlatButtonWidthDip
                          + (footerCount - 1) * FooterFlatSpacingDip + FlatRowPadDip
                        : 0;

                    dipW = (int)Math.Min(Math.Max(Math.Max(PanelLengthFlatDip, toolsRow), footerRow), lim.W);
                    dipH = footerCount > 0 ? PanelThicknessFlatDip : PanelThicknessFlatBareDip;
                }
                else
                {
                    dipW = ExpandedThicknessDip;
                    // 展开后实际要多高：让内容自己报，见 ExpandedHeight
                    dipH = ExpandedHeight(dipW, lim.H);
                }
            }
        }
        else
        {
            return CollapsedSize();
        }

        return new PixelSize((int)Math.Round(dipW * scale), (int)Math.Round(dipH * scale));
    }

    /// <summary>
    /// 竖条展开后**实际需要多高**（dip）。
    ///
    /// 老算法是 <c>max(PanelLengthDip(450), 200+55×个数) + 底排</c>，而 <see cref="ExpandedLimits"/>
    /// 的 <c>H</c> 又拿「屏幕的 85%」当下限，模块一少就白空一大块。
    ///
    /// 现在**让内容自己报高度**：把整个展开面板按「面板宽度 × 不限高」量一遍，取它的 DesiredSize
    /// （工具区是 ScrollViewer，<see cref="ApplyScrollLimit"/> 已经给它设了 MaxHeight ⇒ 内容超限时
    /// 它报的就是那个上限，正好实现"封顶后滚动"）。量不出来再退回按内容估算的公式。
    /// </summary>
    private int ExpandedHeight(int dipW, double limitH)
    {
        // 锁定高度（「自适应高度」关掉）：滑块值就是面板高度，内容少也照撑满 —— 下面留白是预期的。
        // 只对竖条（贴左右边、单列）生效：横条厚度固定（112 / 72），不参与这套。
        if (!HeightAuto && !IsFlat) return (int)Math.Round(limitH);

        try
        {
            ExpandedView.Measure(new Size(dipW, double.PositiveInfinity));
            var want = ExpandedView.DesiredSize.Height;
            if (want > 1) return (int)Math.Min(Math.Ceiling(want) + 2, limitH);   // +2 给边框留余量
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "测量展开面板高度", ex, Core.LogLevel.Debug);
        }

        // 兜底：不 Measure 了，按行数估算（跟按钮实际高度走，别写死数字）
        // 本移植版工具区是**单列**（没有上游的「每行三个」），所以行数 = 按钮数
        var rows = Math.Max(1, _toolButtons.Count);
        var fn = VisibleFooterCount();
        var body = 34 + rows * (52 + 3) + (fn > 0 ? 10 + fn * (44 + 2) : 0) + 14;
        return (int)Math.Min(body, limitH);
    }

    /// <summary>
    /// 展开面板最多占多大（dip）。模块再多也不让它长满整屏 —— 超出的部分交给工具区滚动（ToolsScroll）。
    /// </summary>
    private (double W, double H) ExpandedLimits()
    {
        var scale = Scale();
        var work = WorkAreaRect();
        var workW = work.Width / scale - 32;          // 离屏幕两边留点空
        var workH = work.Height / scale - 32;
        var footerCount = VisibleFooterCount();

        if (IsFlat)
            return (Math.Min(workW, Math.Max(PanelLengthFlatDip, workW * 0.92)),
                    footerCount > 0 ? PanelThicknessFlatDip : PanelThicknessFlatBareDip);

        // 竖条的高度上限＝「工作区高度 × 用户调的比例」（0.45~0.95，默认 0.75），
        //    不要拿"屏幕的 85%"当下限 —— 那正是「模块少还空一大块」的根源（见 ExpandedHeight）。
        return (ExpandedThicknessDip, workH * SingleColumnMaxHeightRatio);
    }

    /// <summary>工具区最多能占多高/多宽（面板高度 - 标题/分隔线/底排按钮）。</summary>
    private void ApplyScrollLimit()
    {
        try
        {
            if (!_expanded) return;

            // 图标网格那套不滚动：一页几列几行是定死的，模块多了只加页（分页点切），
            // 所以这里既不用算竖排那套 chrome，也不该把 ToolsScroll 的范围留成上一次的旧值。
            if (UseGridStyle)
            {
                ToolsScroll.MaxHeight = double.PositiveInfinity;
                ToolsScroll.MaxWidth = double.PositiveInfinity;
                return;
            }

            var scale = Scale();
            var work = WorkAreaRect();

            if (IsFlat)
            {
                var chrome = 12 + 24;                                    // 面板 padding + 间距余量
                ToolsScroll.MaxWidth = Math.Max(120, work.Width / scale - 32 - chrome);
                ToolsScroll.MaxHeight = double.PositiveInfinity;
                ToolsScroll.MinHeight = 0;                               // 横条厚度固定，不吃自适应这套
            }
            else
            {
                var title = TitleRow.IsVisible ? 26 : 0;
                // 底排：可见 n 颗 → n×44 + (n−1)×2；一颗都不显示时这段是 0（工具区能多吃掉这份高度）
                var fn = VisibleFooterCount();
                var footer = fn > 0 ? fn * 44 + (fn - 1) * 2 : 0;
                var chrome = title + 7 + footer + 17 + 9;                // + 分隔线 + 面板 padding + 几个间距
                var max = Math.Max(120, ExpandedLimits().H - chrome);
                ToolsScroll.MaxHeight = max;
                // 锁定高度时把工具区撑到上限：底排按钮贴住面板下沿，空白留在工具与底排之间会很难看
                // （自适应时 MinHeight 归零，让内容自己决定多高）
                ToolsScroll.MinHeight = !HeightAuto ? max : 0;
                ToolsScroll.MaxWidth = double.PositiveInfinity;
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "计算滚动范围", ex, Core.LogLevel.Debug);
        }
    }


    private void ApplySize()
    {
        try
        {
            ApplyScrollLimit();
            var size = PlannedSize();
            ResizeWin(size.Width, size.Height);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "调整侧栏尺寸", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>收起态的窗口尺寸（跟 PlannedSize 的收起分支同一套算法，抽出来给动画算落位用）。</summary>
    private PixelSize CollapsedSize()
    {
        var scale = Scale();
        // 两种收起样式尺寸不一样（grip 20×110、紧凑 12×72 / line 6×220，长度可调），换算式都收在
        //    CollapsedDipW / CollapsedDipH 里 —— 圆角也是从那儿读的，改就一起改。
        return new PixelSize(
            (int)Math.Round(CollapsedDipW * scale),
            (int)Math.Round(CollapsedDipH * scale));
    }

    /// <summary>
    /// 收起态那条离屏幕边缘留多少 dip —— **默认值兜底**。
    /// 可在「侧边布局 → 收起时离屏幕边缘」调整 → <c>AppSettings.SidebarCollapsedGap</c>；
    /// 真正用的是 <see cref="CollapsedGapDip"/>。
    ///
    /// 只作用于**收起态**：展开态的间距是写死的 <see cref="ExpandedGapDip"/>，不跟这一项走。
    /// 连带 <see cref="ConfirmPlacement"/> 里"这条边"的判定阈值必须跟着放宽 ——
    ///    它拿 `work.X + 8` 当"贴左"的判据，空隙一大就认不出来了。
    /// </summary>
    private const int CollapsedEdgeGapDip = 6;

    /// <summary>
    /// 展开面板离屏幕边缘留多少 dip。
    ///
    /// 写死、**不进设置**：收起态那道缝是用户可调的（<see cref="CollapsedGapDip"/>），
    ///    展开态的间距只是统一视觉口径（面板别跟屏幕边糊在一起）。
    /// 单位是 dip（跟本类其余尺寸一致）：200% 缩放的实际屏幕上就是 10 物理像素。
    /// 四个方向都往**屏幕里**让，落位算式见 <see cref="EdgePosition"/>；滑入动画的终点也走它。
    /// </summary>
    private const int ExpandedGapDip = 5;

    /// <summary>离屏幕边缘最多能留多少（dip）—— 再大就不是"贴边"了。</summary>
    private const int MaxCollapsedGapDip = 24;

    /// <summary>
    /// 当前该留的空隙（dip）：读设置并夹到 <c>0 ~ MaxCollapsedGapDip</c>。
    /// 夹取不能省：存档里躺着一个离谱的值时，边条会被推到屏幕中间去。
    /// </summary>
    private static int CollapsedGapDip
    {
        get
        {
            try
            {
                var v = App.Settings.Current.SidebarCollapsedGap;
                return v < 0 ? 0 : v > MaxCollapsedGapDip ? MaxCollapsedGapDip : v;
            }
            catch
            {
                return CollapsedEdgeGapDip;
            }
        }
    }

    /// <summary>
    /// 收起态的落位。
    ///
    /// <para>
    /// <paramref name="anchor"/> = true：把竖线的沿边中心钉在**当前面板的沿边中心**上，再把等价比例写回
    /// <see cref="_liveRatio"/> —— 这样随后的 <see cref="ReassertCollapsed"/> / <see cref="UpdateHitPad"/> /
    /// <see cref="MoveToEdge"/> 算出来都是同一个点，竖线不会在收好之后又被搬去别处。
    /// </para>
    /// <para>
    /// <paramref name="anchor"/> = false：按比例重新算（窗口刚出现 / 截图这类面板不在原位的场合）。
    /// </para>
    /// <para>
    /// ⚠️ 反推比例必须**校验**：收起紧跟在展开滑入后面发生时，<c>GetWindowRect</c> 有可能仍返回
    /// 上一次 SetWindowPos 前的几何，或者干脆是 (0,0)。拿这种数据反推出来的比例会贴近 0，
    /// 表现就是竖线偶发甩到面板左上角。所以量到的尺寸小于竖线尺寸、或比例与 <see cref="_liveRatio"/>
    /// 差出 0.2 以上时，一律判为不可信，沿用现有比例。
    /// </para>
    /// </summary>
    private PixelPoint CollapsedPosition(PixelSize size, bool anchor)
    {
        if (anchor)
        {
            try
            {
                var work = WorkAreaRect();
                var now = WinSizePx();
                var at = WinPos();
                var flat = Edge is "top" or "bottom";
                var alongLen = flat ? work.Width : work.Height;

                var myLen = flat ? now.Width : now.Height;
                var minLen = flat ? size.Width : size.Height;
                var plausible = myLen > 0 && alongLen > 0 && myLen >= minLen;

                if (plausible)
                {
                    var center = flat ? at.X + now.Width / 2.0 : at.Y + now.Height / 2.0;
                    var start = flat ? work.X : work.Y;
                    var derived = Math.Clamp((center - start) / alongLen, 0, 1);

                    // 正常收起时 derived 与 _liveRatio 本来就相等（面板中心就是按它摆的）；
                    // 差太多说明这次读到的是滑动/缩放中途的临时几何，丢掉。
                    if (_liveRatio < 0 || Math.Abs(derived - _liveRatio) <= 0.2)
                        _liveRatio = derived;
                    else
                        Log($"收起锚定｜结果=按既有比例落位｜原因=位置不可信｜位置={at.X},{at.Y}｜尺寸={now.Width}x{now.Height}"
                        + $"｜推算比例={derived:0.###}｜沿用比例={_liveRatio:0.###}");
                }
                else
                {
                    Log($"收起锚定｜结果=按既有比例落位｜原因=窗口几何未稳定｜位置={at.X},{at.Y}｜尺寸={now.Width}x{now.Height}");
                }
            }
            catch (Exception ex)
            {
                Log("收起锚定失败（退回按比例）: " + ex.Message);
            }
        }

        return EdgePosition(size.Width, size.Height);
    }

    /// <summary>按当前贴的边算"贴边位置"（**纯计算，不动窗口**）。参数是窗口按哪套尺寸算。
    /// 两种状态都会往里让空隙：收起态用 <see cref="CollapsedGapDip"/>（用户可在「侧边布局 → 收起时离屏幕边缘」调），
    ///    展开态用写死的 <see cref="ExpandedGapDip"/>。</summary>
    private PixelPoint EdgePosition(int width, int height)
    {
        var work = WorkAreaRect();

        var edge = Edge;
        var flat = edge is "top" or "bottom";

        var alongLen = flat ? work.Width : work.Height;
        var myLen = flat ? width : height;
        var free = Math.Max(0, alongLen - myLen);

        // 位置记忆已移除：它和「开机最小化」相互打架，而且拖完记住的位置
        //    常常不再合适。启动/重建时一律沿边**居中**；
        //    拖动过程中对面靠 <see cref="_liveRatio"/> 跟随，但那只是内存状态，不落盘。
        //
        // _liveRatio 的语义是「**沿边中心**在工作区里的比例」（0.5 = 正中），不是"可移动范围的顶端比例"。
        //    原因：面板与收起条长度差好几倍，按顶端比例算的话，同一比例在两种状态下中心偏差很大 ——
        //    收起时竖线会从面板中间跳到另一处，展开时面板又从竖线上方斜着冒出来。
        //    改成中心对齐后，收起/展开两个方向都围绕同一条竖线对称生长。
        var ratio = double.IsNaN(_liveRatio) || _liveRatio < 0 ? 0.5 : Math.Clamp(_liveRatio, 0, 1);
        var center = (flat ? work.X : work.Y) + ratio * alongLen;
        var offset = Math.Clamp(center - myLen / 2.0 - (flat ? work.X : work.Y), 0, free);

        // 离边空隙（换算成物理像素）：收起态跟设置走，展开态固定 5dip
        var gap = (int)Math.Round((_expanded ? ExpandedGapDip : CollapsedGapDip) * Scale());

        return edge switch
        {
            "left" => new PixelPoint(work.X + gap, (int)Math.Round(work.Y + offset)),
            "top" => new PixelPoint((int)Math.Round(work.X + offset), work.Y + gap),
            "bottom" => new PixelPoint((int)Math.Round(work.X + offset), work.Y + work.Height - height - gap),
            _ => new PixelPoint(work.X + work.Width - width - gap, (int)Math.Round(work.Y + offset))
        };
    }

    /// <summary>贴到设置里那条边；沿边位置按记忆比例（<see cref="_liveRatio"/>：松手落盘、启动恢复）。</summary>
    /// <param name="verify">
    /// false = 只挪一次，**不读回位置做纠偏**。纠偏最多会连挪 4 次窗口，放在动画前会把头几帧挤掉，
    /// 所以动画路径上用它（落位精度由动画自己的最后一帧保证）。
    /// </param>
    private void MoveToEdge(bool verify = true)
    {
        try
        {
            // 用自己的目标尺寸算，别读窗口实测尺寸 —— Resize 刚调完它还没更新，会按老尺寸贴边
            var size = PlannedSize();
            var pos = EdgePosition(size.Width, size.Height);
            var x = pos.X;
            var y = pos.Y;

            if (!verify)
            {
                MoveWin(pos);
                return;
            }

            // 移动有时不精确，量一下再纠偏几次
            var target = new PixelPoint(x, y);
            for (var i = 0; i < 4; i++)
            {
                MoveWin(target);
                var now = WinPos();
                var dx = x - now.X;
                var dy = y - now.Y;
                if (Math.Abs(dx) <= 2 && Math.Abs(dy) <= 2) break;
                target = new PixelPoint(target.X + dx, target.Y + dy);
            }

            // 窗口动了，隐形热区跟着挪（展开态它自己会收走）
            UpdateHitPad();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "侧栏贴边", ex, Core.LogLevel.Debug);
        }
    }
}
