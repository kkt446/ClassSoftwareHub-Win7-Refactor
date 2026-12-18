using System;
using System.Globalization;
using System.Runtime.InteropServices;

namespace ClassSoftwareHub.Desktop.SlideSync.Ui
{
    // 从 NativeOverlayCard.Window.cs 抽出的 GDI 绘制段（DrawReady / Paint）。
    public sealed partial class NativeOverlayCard
    {
        // ---- GDI painting -----------------------------------------------------

        /// <summary>
        /// 课前预备态正文（2026-10-24 功能7）。行高必须和 <see cref="ContentHeight96"/> 里
        /// ReadyOnly 那一段一一对应：正文 22×2 → 按钮间距 8 → 按钮 32，底部再留 12。
        /// 少算一行，按钮就会被窗口下边缘裁掉（96dpi 下窗口只有 128 高）。
        /// </summary>
        void DrawReady(GdiCanvas g, CardState st, int w, int pad, int padR, int inner, int y, int btnH,
                       Color32 accent, Color32 text, Color32 muted)
        {
            showingCard = false;          // 预备态还没在放映，不给"整卡跳页"的老逻辑留口子
            jumpHit = new Rect32(0, 0, 0, 0);
            switchHit = new Rect32(0, 0, 0, 0);
            int step = Scaled(22);

            // 「上次停在第 N 页」用正文色：这是老师扫一眼就要读到的数字。
            string pageLine = "上次停在第 " + st.ReadySlide.ToString(CultureInfo.InvariantCulture) + " 页";
            g.Text(g.Ellipsis(pageLine, g.FontSub2, inner), g.FontSub2, text,
                   new Rect32(pad, y, w - padR, y + step), Align.Left, false);
            y += step;

            // 「还有 M 页没讲」：只有页数已知时才画（SlideCount<=0 时服务端给 0）。
            // 用弱化色——它是补充信息，正文里最该被读到的是"停在第几页"。
            if (st.ReadyRemaining > 0)
            {
                string rest = "还有 " + st.ReadyRemaining.ToString(CultureInfo.InvariantCulture) + " 页没讲";
                g.Text(g.Ellipsis(rest, g.FontSub2, inner), g.FontSub2, muted,
                       new Rect32(pad, y, w - padR, y + step), Align.Left, false);
                y += step;
            }

            // 实心 accent 按钮，和正常卡片那颗「从第 N 页接着讲」同一套视觉；文案换成"打开"，
            // 因为这一步真的会拉起演示软件，不只是跳页。
            y += Scaled(BtnGapTop96);
            var btn = new Rect32(pad, y, w - padR, y + btnH);
            g.FillRounded(accent, btn, Scaled(8), true, true);
            g.Text("打开并接着讲", g.FontTitle, Color32.White, btn, Align.Center, true);
            readyOpenHit = btn;
        }

        void Paint(IntPtr hWnd)
        {
            PAINTSTRUCT ps;
            IntPtr hdc = BeginPaint(hWnd, out ps);
            if (hdc == IntPtr.Zero) return;
            try
            {
              try
              {
                RECT rc;
                GetClientRect(hWnd, out rc);
                int w = rc.Right - rc.Left, h = rc.Bottom - rc.Top;
                if (w <= 0 || h <= 0) return;

                CardState st;
                string status;
                lock (gate) { st = pending; status = statusText; }
                // 2026-10-24：pending 只由 Apply 写，正常永远非空，但 ContentHeight96 早就按 null 兜底了，
                // 这里对齐一下。否则真有人把 null 传进来，异常会被下面的 catch 吞进 paintError，
                // 表现是「卡片只画了半张 / 一片空白」而不是一条错误——这种静默失败最难查。
                if (st == null) st = new CardState();

                IntPtr memDc = CreateCompatibleDC(hdc);
                IntPtr bmp = CreateCompatibleBitmap(hdc, w, h);
                IntPtr oldBmp = SelectObject(memDc, bmp);
                try
                {
                    using (var g = new GdiCanvas(memDc, w, h, dpi, look))
                    {
                        // 配色全部来自 ClassIsland 主题（见 CardAppearance），插件不另立一套色板。
                        var bg = Color32.FromArgb(255, (byte)look.BgR, (byte)look.BgG, (byte)look.BgB);
                        var accent = Color32.FromArgb(255, (byte)look.AccentR, (byte)look.AccentG, (byte)look.AccentB);
                        var text = Color32.FromArgb(255, (byte)look.TextR, (byte)look.TextG, (byte)look.TextB);
                        var muted = Color32.FromArgb(255, (byte)look.MutedR, (byte)look.MutedG, (byte)look.MutedB);
                        var hairline = Color32.Mix(bg, text, 0.12);
                        int radius = Scaled(look.Radius);
                        g.Clear(bg);

                        // 命中区每次重画都先清空：分页/历史一变，旧矩形不能继续可点。
                        readyOpenHit = new Rect32(0, 0, 0, 0);
                        historyHit = new Rect32(0, 0, 0, 0);
                        backHit = new Rect32(0, 0, 0, 0);
                        for (int i = 0; i < MaxHistoryRows; i++)
                        {
                            historyRowHits[i] = new Rect32(0, 0, 0, 0);
                            historyRowSlides[i] = 0;
                        }
                        folderHit = new Rect32(0, 0, 0, 0);
                        panelHit = new Rect32(0, 0, 0, 0);
                        for (int i = 0; i < MaxFileRows; i++) { fileRowHits[i] = new Rect32(0, 0, 0, 0); fileRowKeys[i] = null; }
                        for (int i = 0; i < MaxFilterChips; i++) { filterHits[i] = new Rect32(0, 0, 0, 0); filterKeys[i] = null; }
                        pagePrevHit = new Rect32(0, 0, 0, 0);
                        pageNextHit = new Rect32(0, 0, 0, 0);
                        // 2026-10-24 审：整张卡片的跳页区和竖带原来是各个分支自己赋的（收起分支赋
                        // 全窗、展开分支末尾赋竖带），只有"正常卡"分支会主动把 jumpHit 清成 0。
                        // 面板分支里万一以后加了提前 return，就会留着上一次的跳页区 —— 点到面板
                        // 空白处会把放映跳走。统一在这里先清，各分支再按需覆盖。
                        jumpHit = new Rect32(0, 0, 0, 0);
                        switchHit = new Rect32(0, 0, 0, 0);
                        collapseHit = new Rect32(0, 0, 0, 0);
                        for (int i = 0; i < CardFileList.MaxSameName; i++)
                        {
                            sameNameRowHits[i] = new Rect32(0, 0, 0, 0);
                            sameNameRowPaths[i] = null;
                            sameNameRowSlides[i] = 0;
                        }

                        if (!expanded)
                        {
                            // 收起态：一条竖着的药丸，落点和展开态那条左边缘竖带是同一条线。
                            // 老师原话「1：课件进度条现在缩成药丸也竖屏显示进度条」——所以药丸里
                            // 也有一条竖向进度：从下往上按 已讲页数/总页数 填 accent，剩余浅灰，
                            // 扫一眼就知道讲到哪了（和 ClassIsland 课程时间条一个意思，只是转了 90°）。
                            // 2026-10-24 追加：进度条下面加蓝字「已翻 N」，再下面一行红字「共 M」
                            // （老师原话「进度条下面加蓝字(此课件已翻ppt页数），下面再加一行红字(总共ppt页数)」）。
                            // 于是从上到下的顺序是：箭头 → 竖向进度条 → 蓝字 → 红字。
                            var pill = CollapsedPill();
                            jumpHit = new Rect32(0, 0, w, h);   // 收起时点标签任意处都是“展开”
                            collapseHit = new Rect32(0, 0, 0, 0);
                            showingCard = st != null && st.Showing;
                            // 药丸永远贴窗口左边：贴左时它压在屏幕左边缘（那条边保持直角），
                            // 贴右时它离屏边还有一截，整颗胶囊全圆角。
                            bool rl = look.OnRight, rr = !look.OnRight;
                            // 收起把手：白底 + 纯黑箭头（2026-10-17 用户要求“背景白色，箭头改为纯黑”）。
                            // 白底上的黑箭头对比最强，不用再描边。
                            g.FillRounded(bg, pill, radius, rl, rr);
                            g.StrokeRounded(hairline, pill, radius, rl, rr);
                            int capH = Scaled(26);
                            // 箭头指向卡片主体：贴在右边缘时朝左（❮），贴在左边缘时朝右（❯）。
                            g.Text(look.OnRight ? "\u276E" : "\u276F", g.FontHuge, Color32.FromArgb(255, 0, 0, 0),
                                   new Rect32(pill.L, pill.T + Scaled(2), pill.R, pill.T + Scaled(2) + capH), Align.Center, true);

                            // 页码和展开态大页码同一个来源：正在放映取 Current，否则取上次停的 Previous。
                            int pillPage = st == null ? 0 : (st.Showing ? st.Current : st.Previous);
                            int pillTotal = st == null ? 0 : st.SlideCount;

                            int padX = Scaled(6);
                            int lineBottomPad = Scaled(6);        // 离药丸下沿
                            // 2026-10-25 用户反馈：药丸下面那两行数字不要了，药丸里只留箭头 + 进度条。
                            int barBottom = pill.B - lineBottomPad;
                            int barTop = pill.T + Scaled(2) + capH + Scaled(2);
                            int bx = pill.L + padX, bxr = pill.R - padX;
                            // 药丸进度条按科目着色（2026-10-25 用户第 9 条「每科改颜色」）：
                            // 当前课件的科目在设置表里对得上就用那一科的颜色，对不上（或没配）还是主题强调色。
                            var barColor = accent;
                            int[]? subjectAccent = PillBarAccent(look, st);
                            if (subjectAccent != null)
                            {
                                barColor = Color32.FromArgb(255, (byte)subjectAccent[0],
                                                            (byte)subjectAccent[1], (byte)subjectAccent[2]);
                            }

                            // 药丸里的竖向进度条：轨道铺满箭头以下、文字以上的剩余高度，科目色从底往上填。
                            if (bxr - bx >= Scaled(4) && barBottom - barTop >= Scaled(8))
                            {
                                int pillRange = barBottom - barTop;
                                // 圆角只给 4px（不超过半宽）：药丸里的轨道又窄又长，用半宽当圆角时
                                // 30% 那一点点填充会画成一颗圆球，看不出「条」的意思（出图确认过）。
                                int barRadius = Math.Min(Scaled(4), (bxr - bx) / 2);
                                g.FillRounded(ProgressTrack, new Rect32(bx, barTop, bxr, barBottom), barRadius, true, true);
                                int fh = CardGeometry.PillFillHeight(pillRange, pillPage, pillTotal);
                                if (fh > 0)
                                {
                                    g.FillRounded(barColor, new Rect32(bx, barBottom - fh, bxr, barBottom),
                                                  barRadius, true, true);
                                }
                            }
                        }
                        else
                        {
                            bool rl = !look.OnRight, rr = look.OnRight;
                            // 2026-10-24：传 (0,0,w-1,h-1) 会让 1px 描边内缩一整像素（贴着黑行/黑列内侧画），
                            // 右/下外面反而露出一行/一列底色；传 (0,0,w,h) 描边才正好压在窗口最外一圈像素上。
                            g.StrokeRounded(hairline, new Rect32(0, 0, w, h), radius, rl, rr);

                            // 竖带在哪一边，正文就让出哪一边（贴右时竖带在右，左边就不必让了）。
                            int pad = Scaled(look.OnRight ? ContentPadRight96 : ContentPadLeft96);
                            int padR = Scaled(look.OnRight ? ContentPadLeft96 : ContentPadRight96);
                            int inner = w - pad - padR;
                            int y = Scaled(CardPadTop96);
                            int lineSmall = Scaled(20), stepSmall = Scaled(22);
                            int lineJump = Scaled(22), stepJump = Scaled(26);
                            // 新五行版式（2026-10-24）的四个行高/尺寸，和 ContentHeight96 共用同一张表。
                            int lineTitle = Scaled(TitleStep96);
                            int linePage = Scaled(PageBlockStep96);
                            int btnH = Scaled(BtnHeight96);
                            int barH = Math.Max(2, Scaled(BarHeight96));
                            int lineHist = Scaled(HistStep96);

                            // 右上角齿轮（控制面板）和左边缘那条竖带共用一份几何，Paint 与测试用的是同一套数。
                            var top = CardGeometry.ComputeTopIcons(w, dpi, showPanelButton, look.OnRight);
                            var rail = CardGeometry.RailRect(w, h, dpi, look.OnRight);

                            // 面板二（某份文件的历史）自己就是标题，不再画顶部“当前课件”那一行：
                            // 否则老师点开的是另一份课件，标题却写着当前这份，会看错。
                            bool panelTwo = historyPanel && selectedFile != null;
                            if (look.ShowFileName && !filePanel && !sameNamePanel && !panelTwo)
                            {
                                string title = st.FileName.Length > 0 ? st.FileName : (st.Showing ? "正在放映" : "课件续页");
                                // 右边只留齿轮（文件夹和右上角箭头都删了），长文件名不会从图标底下穿过去。
                                int iconsLeft = top.GearIcon.R > top.GearIcon.L ? top.GearIcon.L : w - padR;
                                int titleWidth = Math.Max(Scaled(40), iconsLeft - pad - Scaled(4));
                                // 标题 12.5px 加粗深色（视觉规格），竖着居中才和右边齿轮同一条中线。
                                g.Text(g.Ellipsis(title, g.FontTitle, titleWidth), g.FontTitle, text,
                                       new Rect32(pad, y, w - padR, y + lineTitle), Align.Left, true);
                                y += lineTitle;
                            }

                            if (filePanel)
                            {
                                // 面板一：台账里打开过的课件。抬头不显示路径，老师不需要看 c:\...。
                                // 2026-10-23 用户第 3 条（"全部课件历史记录长的太丑"）重排：
                                // 抬头压一条分隔线、文件名升到 FontSmall、当前行整行淡强调底 + 左侧竖条、
                                // 返回改成居中弱化文字。行高和面板总高都不变，只换排版。
                                g.Text("课件库", g.FontTiny, muted,
                                       new Rect32(pad, y, w - pad, y + lineSmall), Align.Left, false);
                                int sepY = y + lineSmall - Scaled(2);
                                g.FillRounded(hairline, new Rect32(pad, sepY, w - pad, sepY + Math.Max(1, Scaled(1))), 0, false, false);
                                y += Scaled(FileHeadStep);

                                // 筛选条（2026-10-24 功能2）：纯鼠标交互。卡片窗口是 WS_EX_NOACTIVATE，
                                // 拿不到键盘焦点，任何输入框/快捷键都会把放映界面顶掉。
                                var subjects = Subjects(st);
                                if (HasFilterBar(st))
                                {
                                    var chips = FilterChips(g, subjects, inner);
                                    int chipH = Scaled(20);
                                    int gap = Scaled(4);
                                    int cx = pad;
                                    for (int i = 0; i < chips.Count; i++)
                                    {
                                        string key = chips[i];
                                        string label = key.Length == 0 ? "全部" : key;
                                        int cw = ChipWidth(g, label);
                                        var chip = new Rect32(cx, y + Scaled(3), cx + cw, y + Scaled(3) + chipH);
                                        bool on = string.Equals(key, fileFilter, StringComparison.Ordinal);
                                        // 选中态用主题色的淡底，未选中用比底色深一档的淡底：都是现有的
                                        // bg/accent/text 混出来的，不引新配色。
                                        g.FillRounded(on ? Color32.Mix(bg, accent, 0.18) : Color32.Mix(bg, text, 0.05),
                                                      chip, chipH / 2, true, true);
                                        g.Text(g.Ellipsis(label, g.FontTiny, cw - Scaled(8)), g.FontTiny,
                                               on ? accent : muted, chip, Align.Center, true);
                                        // 命中区比 chip 高一档（整条筛选行）：鼠标不用瞄准药丸的边缘。
                                        // 贴右时最后一个 chip 可能被"补进选中项"挤出行宽（见 FilterChips），
                                        // 这里统一裁掉压在竖带上的那一截（ClipHit）。
                                        filterHits[i] = ClipHit(new Rect32(chip.L, y, chip.R, y + Scaled(FileFilterStep)), rail, top.GearHit);
                                        filterKeys[i] = key;
                                        cx += cw + gap;
                                    }
                                    y += Scaled(FileFilterStep);
                                }

                                var page = FilePageGroups(st);
                                int rows = CardFileGroups.CountItems(page);
                                if (rows == 0)
                                {
                                    // 空台账也把面板打开：显示一句“还没有记录”，老师知道是没记录，
                                    // 而不是图标坏了。筛选后为空也要说话，否则像筛选把课件弄丢了。
                                    // 这一层只留“返回”。
                                    string empty = fileFilter.Length > 0 ? "这个科目还没有记录" : "还没有记录";
                                    g.Text(g.Ellipsis(empty, g.FontTiny, inner), g.FontTiny, muted,
                                           new Rect32(pad, y, w - pad, y + lineJump), Align.Left, false);
                                    y += Scaled(FileRowStep);
                                }
                                int rowIndex = 0;
                                for (int gi = 0; gi < page.Count; gi++)
                                {
                                    var grp = page[gi];
                                    // 科目分组标题：小号字 + 比正文更弱的颜色，只做分段的记号，不抢课件名。
                                    g.Text(g.Ellipsis(grp.Subject, g.FontTiny, inner), g.FontTiny,
                                           Color32.Mix(bg, muted, 0.80),
                                           new Rect32(pad, y, w - pad, y + Scaled(FileGroupStep)), Align.Left, true);
                                    y += Scaled(FileGroupStep);

                                    for (int k = 0; k < grp.Items.Count; k++)
                                    {
                                        var f = grp.Items[k];
                                        if (f == null) continue;
                                        var row = new Rect32(pad - Scaled(7), y - Scaled(2), w - pad + Scaled(7), y + lineJump - Scaled(2));
                                        if (rowIndex < MaxFileRows)
                                        {
                                            // 记的是归并键，不是 st.Files 的下标：分组+筛选+分页之后两者不再对应。
                                            // 行框右端压着竖带那 11px 必须裁掉，否则点行尾会当成"收起"（ClipHit）。
                                            fileRowHits[rowIndex] = ClipHit(row, rail, top.GearHit);
                                            fileRowKeys[rowIndex] = f.Key;
                                            rowIndex++;
                                        }
                                        // 正在讲的这份：整行淡强调底 + 左边一小条，扫一眼就知道“现在在哪份”。
                                        if (f.IsCurrent)
                                        {
                                            g.FillRounded(Color32.Mix(bg, accent, 0.10), row, Scaled(6), true, true);
                                            g.FillRounded(accent, new Rect32(row.L + Scaled(2), y + Scaled(4), row.L + Scaled(4), y + lineJump - Scaled(4)), Scaled(1), true, true);
                                        }
                                        // 行尾的「第 N 页 · 3 小时前」右对齐；文件名先按剩余宽度截断，两段不会叠。
                                        int detailW = g.TextWidth(f.Detail, g.FontTiny);
                                        int nameW = inner - detailW - Scaled(14);
                                        if (nameW < Scaled(24)) nameW = inner;   // 细节太长时宁可截细节，也不把文件名挤没
                                        g.Text(g.Ellipsis(f.DisplayName, g.FontSmall, nameW), g.FontSmall,
                                               f.IsCurrent ? accent : text,
                                               new Rect32(pad, y, w - pad, y + lineJump - Scaled(1)), Align.Left, false);
                                        if (detailW > 0 && detailW < inner - Scaled(24))
                                        {
                                            // 行尾详情右对齐到"内容右边界"，不是 w-pad：贴右时 pad=14，
                                            // w-pad=222 已经压进竖带（rail.L=218），最后几个字会被竖带盖掉
                                            // （144dpi 的 shots\audit-card-144-right-files.png 一眼可见）。
                                            int detailRight = w - pad;
                                            // 竖带在右边时才需要让开；在左边时（贴左布局 pad=28）行尾离竖带还远。
                                            if (rail.L > pad && rail.L < detailRight) detailRight = rail.L - Scaled(2);
                                            g.Text(f.Detail, g.FontTiny, muted,
                                                   new Rect32(pad, y, detailRight, y + lineJump - Scaled(1)), Align.Right, false);
                                        }
                                        y += Scaled(FileRowStep);
                                    }
                                }

                                // 分页条：只在真的多页时占位置。上一页/下一页各占左右半边，
                                // 中间的「1/3」只做指示、不可点，于是两个命中区不可能重叠。
                                int pageSize2 = FilePageSize(st);
                                int pages = CardFileGroups.PageCount(FileItems(st).Count, pageSize2);
                                if (pages > 1)
                                {
                                    string pageText = (filePage + 1) + "/" + pages;
                                    int midW = g.TextWidth(pageText, g.FontTiny);
                                    int midX = (w - midW) / 2;
                                    var midRect = new Rect32(midX, y, midX + midW, y + Scaled(FilePagerStep));
                                    pagePrevHit = ClipHit(new Rect32(pad - Scaled(7), y - Scaled(2), midX - Scaled(4), y + Scaled(FilePagerStep) - Scaled(2)), rail, top.GearHit);
                                    pageNextHit = ClipHit(new Rect32(midX + midW + Scaled(4), y - Scaled(2), w - pad + Scaled(7), y + Scaled(FilePagerStep) - Scaled(2)), rail, top.GearHit);
                                    bool canPrev = filePage > 0, canNext = filePage < pages - 1;
                                    var off = Color32.Mix(bg, muted, 0.45);
                                    g.Text("\u2039 上一页", g.FontTiny, canPrev ? muted : off,
                                           new Rect32(pad, pagePrevHit.T, pagePrevHit.R, pagePrevHit.B), Align.Left, true);
                                    g.Text(pageText, g.FontTiny, muted, midRect, Align.Center, true);
                                    g.Text("下一页 \u203A", g.FontTiny, canNext ? muted : off,
                                           new Rect32(pageNextHit.L, pageNextHit.T, w - pad, pageNextHit.B), Align.Right, true);
                                    y += Scaled(FilePagerStep);
                                }

                                var fileBack = ClipHit(new Rect32(pad - Scaled(7), y - Scaled(2), w - pad + Scaled(7), y + lineJump - Scaled(2)), rail, top.GearHit);
                                backHit = fileBack;
                                int backSep = y + lineJump - Scaled(2);
                                g.FillRounded(hairline, new Rect32(pad, backSep, w - pad, backSep + Math.Max(1, Scaled(1))), 0, false, false);
                                g.Text("\u2039 返回", g.FontTiny, muted,
                                       new Rect32(pad, y, w - pad, y + lineJump), Align.Center, false);
                            }
                            else if (sameNamePanel)
                            {
                                // 面板三（2026-10-24 功能9）「哪一份？」：一行一份候选文件。
                                // 左边是它的文件夹（弱化色 —— 同名文件之间唯一的区别就是位置），
                                // 右边是「第 N 页 · 时间」。默认那一份（ChooseJumpPath 挑出来的）
                                // 用强调色 + 淡强调底 + 左侧竖条，和课件库的"当前"行同一套视觉。
                                var same = SameNameTarget(st);
                                if (same != null)
                                {
                                    string head = "哪一份？（同名 " + same.SameName.Count.ToString(CultureInfo.InvariantCulture) + " 份）";
                                    g.Text(g.Ellipsis(head, g.FontSmall, inner), g.FontSmall, text,
                                           new Rect32(pad, y, w - pad, y + lineSmall), Align.Left, false);
                                    int sameHeadSep = y + lineSmall - Scaled(2);
                                    g.FillRounded(hairline, new Rect32(pad, sameHeadSep, w - pad, sameHeadSep + Math.Max(1, Scaled(1))), 0, false, false);
                                    y += Scaled(FileHeadStep);

                                    for (int i = 0; i < same.SameName.Count && i < CardFileList.MaxSameName; i++)
                                    {
                                        var cand = same.SameName[i];
                                        if (cand == null) continue;
                                        bool current = string.Equals(cand.FilePath, same.FilePath, StringComparison.OrdinalIgnoreCase);
                                        // 一行占 SameNameRowStep（两截）：上面文件夹、下面「第 N 页 · 时间」。
                                        var row = new Rect32(pad - Scaled(7), y - Scaled(2), w - pad + Scaled(7), y + Scaled(SameNameRowStep) - Scaled(2));
                                        // 命中区比文字行高一档（整行可点）；
                                        // 但行首会顶到右上角的齿轮、行尾会伸进右侧竖带：这两块在 OnClick 里比面板先判，
                                        // 真点下去其实不会抢，可命中矩形叠着容易被当成"点错行"，所以只把命中区裁开，
                                        // 画出来的行底不动（和课件库的行同一套视觉）。
                                        int hitT = row.T;
                                        int hitR = row.R;
                                        if (top.GearHit.B > hitT) hitT = top.GearHit.B;
                                        if (rail.L > row.L && rail.L < hitR) hitR = rail.L;
                                        sameNameRowHits[i] = new Rect32(row.L, hitT, hitR, row.B);
                                        sameNameRowPaths[i] = cand.FilePath;
                                        sameNameRowSlides[i] = cand.Slide;
                                        if (current)
                                        {
                                            g.FillRounded(Color32.Mix(bg, accent, 0.10), row, Scaled(6), true, true);
                                            g.FillRounded(accent, new Rect32(row.L + Scaled(2), y + Scaled(4), row.L + Scaled(4), y + Scaled(SameNameRowStep) - Scaled(4)), Scaled(1), true, true);
                                        }
                                        // 第一截：文件夹。路径不能用尾部省略号 —— 两份同名文件差的就是路径尾部，
                                        // 「…\桌面\class…」和「…\课件\class…」截完长得一模一样。
                                        g.Text(FitFolderHint(g, cand.FolderHint, inner), g.FontSmall,
                                               current ? accent : text,
                                               new Rect32(pad, y, w - pad, y + lineJump), Align.Left, false);
                                        // 第二截：页码 + 距上次多久，弱一档颜色，和第一截错开基线。
                                        g.Text(cand.Detail, g.FontTiny, muted,
                                               new Rect32(pad, y + Scaled(SameNameRowStep - 18), w - pad, y + Scaled(SameNameRowStep)), Align.Left, false);
                                        y += Scaled(SameNameRowStep);
                                    }

                                    var sameBack = new Rect32(pad - Scaled(7), y - Scaled(2), w - pad + Scaled(7), y + lineJump - Scaled(2));
                                    // 返回行同理让开竖带，命中矩形不叠在上面。
                                    int sameBackR = sameBack.R;
                                    if (rail.L > sameBack.L && rail.L < sameBackR) sameBackR = rail.L;
                                    backHit = new Rect32(sameBack.L, sameBack.T, sameBackR, sameBack.B);
                                    int sameSep = y + lineJump - Scaled(2);
                                    g.FillRounded(hairline, new Rect32(pad, sameSep, w - pad, sameSep + Math.Max(1, Scaled(1))), 0, false, false);
                                    g.Text("\u2039 返回", g.FontTiny, accent,
                                           new Rect32(pad, y, w - pad, y + lineJump), Align.Center, false);
                                }
                            }
                            else if (historyPanel)
                            {
                                // 面板二：整块替换正常卡片正文。不做滚动，最多列 6 条。
                                // 正文画在 DrawHistoryPanel 里（2026-10-24 功能3 搬出去，方便离线出图）。
                                DrawHistoryPanel(g, st, w, pad, inner, y, lineSmall, lineJump, stepJump, accent, muted);
                            }
                            else if (st.ReadyOnly)
                            {
                                // 课前预备态（2026-10-24 功能7）：标题行已经在上面画过文件名，
                                // 这里只画「上次停在第 N 页」「还有 M 页没讲」和那颗按钮。
                                DrawReady(g, st, w, pad, padR, inner, y, btnH, accent, text, muted);
                            }
                            else
                            {
                                // 行一：大页码（40px 粗）+ 右侧两行小字。
                                // 「共 N 页」是事实，「还剩 N 页 · 约 M 分钟」才是老师判断要不要快进的依据
                                // （2026-10-24 功能1），所以后者字号大一号、颜色更实。
                                int page = st.Showing ? st.Current : st.Previous;
                                string pageText = page > 0 ? page.ToString(CultureInfo.InvariantCulture) : "\u2014";
                                // 页码用正文字色（视觉规格：「页码 40px 加粗（深色）」）。早先试过给放映中的
                                // 页码上 accent，出图一看 40px 的大橙数字把整张卡的重心全抢走了，按钮反而
                                // 不像主操作，所以两种状态都回正文色。
                                g.Text(pageText, g.FontPage, text,
                                       new Rect32(pad, y, pad + Scaled(PageColumn96), y + linePage), Align.Left, false);

                                // 页码列按数字实际宽度收窄（2026-10-24）：固定 70 时右列只剩 124px，
                                // 「还剩 17 页 · 约 17 分钟」就得退让成「剩 17 页 · 17 分钟」。一位数的页码
                                // 只用 46px 就够了，让出来的宽度刚够右列把话说完；上限仍是 PageColumn96，
                                // 三位数页也不会挤到右列里去。
                                int pageColW = Math.Max(Scaled(46), Math.Min(Scaled(PageColumn96),
                                                         g.TextWidth(pageText, g.FontPage) + Scaled(8)));
                                int rightX = pad + pageColW;
                                int rightW = w - padR - rightX;
                                if (rightW > Scaled(24))
                                {
                                    int totalPages = st.SlideCount;
                                    string totalText = totalPages > 0
                                        ? "共 " + totalPages.ToString(CultureInfo.InvariantCulture) + " 页"
                                        : "页数未知";
                                    g.Text(g.Ellipsis(totalText, g.FontSub, rightW), g.FontSub, muted,
                                           new Rect32(rightX, y + Scaled(2), w - padR, y + Scaled(22)), Align.Right, false);

                                    string remainText;
                                    if (st.Finished) remainText = "上次已讲完";
                                    else if (!st.Showing && st.Previous > 0) remainText = "上次停在这一页";
                                    else if (st.RemainingPages > 0)
                                        remainText = "还剩 " + st.RemainingPages.ToString(CultureInfo.InvariantCulture) + " 页 · 约 "
                                                   + st.RemainingMinutes.ToString(CultureInfo.InvariantCulture) + " 分钟";
                                    else if (st.Showing && totalPages > 0) remainText = "已经讲到最后一页";
                                    else if (st.BlockedNotice.Length > 0) remainText = "权限不一致·读不到页码";
                                    else remainText = st.SuiteOnly ? "正在识别课件…" : "等待放映";
                                    g.Text(g.Ellipsis(FitRemain(g, remainText, rightW), g.FontSub2, rightW), g.FontSub2, text,
                                           new Rect32(rightX, y + Scaled(24), w - padR, y + linePage), Align.Right, false);
                                }
                                y += linePage;

                                // 行二：实心 accent 圆角按钮，宽 = 卡片内容宽，高 32（96dpi），白字 12.5 粗。
                                // 整块按钮就是「跳页」的命中区（见 OnClick 里的 jumpHit）；没有上次进度
                                // 或者老师关掉这一行时画一个灰掉的同形按钮：位置留着，卡片高度不抖。
                                showingCard = st.Showing || st.SuiteOnly;   // 等课件时整张卡片都不可点（只有把手能点）
                                jumpHit = new Rect32(0, 0, 0, 0);
                                switchHit = new Rect32(0, 0, 0, 0);
                                y += Scaled(BtnGapTop96);
                                var btn = new Rect32(pad, y, w - padR, y + btnH);
                                if (st.BlockedNotice.Length > 0)
                                {
                                    // 权限分裂读不到 COM：按钮不灰死，换成一个仍然有用的动作（切到课件窗口）。
                                    g.FillRounded(accent, btn, Scaled(8), true, true);
                                    g.Text("切换到课件窗口", g.FontTitle, Color32.White, btn, Align.Center, true);
                                    switchHit = btn;
                                }
                                else if (look.ShowJumpLine && st.Previous > 0)
                                {
                                    g.FillRounded(accent, btn, Scaled(8), true, true);
                                    string jump = st.Finished
                                        ? "从头开始"
                                        : "从第 " + st.Previous.ToString(CultureInfo.InvariantCulture) + " 页接着讲";
                                    g.Text(g.Ellipsis(jump, g.FontTitle, inner - Scaled(12)), g.FontTitle, Color32.White,
                                           btn, Align.Center, true);
                                    jumpHit = btn;
                                }
                                else
                                {
                                    g.FillRounded(Color32.Mix(bg, text, 0.06), btn, Scaled(8), true, true);
                                    string why = st.SuiteOnly ? "正在识别课件…" : (st.Showing ? "还没讲到下一页" : "还没有上次的进度");
                                    g.Text(g.Ellipsis(why, g.FontTitle, inner - Scaled(12)), g.FontTitle, muted,
                                           btn, Align.Center, true);
                                }
                                y += btnH + Scaled(BarGapTop96);

                                // 行三：进度条。4px 高（96dpi）、圆角、轨道 #CDD0D5、填充 accent。
                                // 参照 ClassIsland 的课程时间条：长度本身就是信息，不用再写字。
                                var bar = new Rect32(pad, y, w - padR, y + barH);
                                g.FillRounded(ProgressTrack, bar, barH / 2, true, true);
                                int barFill = CardGeometry.ProgressFillWidth(bar.R - bar.L, page, st.SlideCount);
                                if (barFill > 0)
                                    g.FillRounded(accent, new Rect32(bar.L, bar.T, bar.L + barFill, bar.B), barH / 2, true, true);
                                y += barH + Scaled(HistGapTop96);

                                // 行四（整张卡最后一行）：历史入口。老师原话「历史记录放最下面」，
                                // 所以它在卡片最底下一行，弱化色——和上面那块实心按钮区分开：
                                // 一个是「打开列表」，一个是「立刻跳页」，误点的后果不一样。
                                // 没有历史时这一行改显示课表上下文或提示，信息不丢，高度也不变。
                                int histTotal = HistoryTotal(st);
                                if (histTotal > 0)
                                {
                                    string hist = "历史 · " + histTotal.ToString(CultureInfo.InvariantCulture) + " 次 \u203A";
                                    historyHit = new Rect32(pad - Scaled(7), y, w - padR + Scaled(7), y + lineHist);
                                    g.Text(g.Ellipsis(hist, g.FontSub, inner), g.FontSub, muted,
                                           new Rect32(pad, y, w - padR, y + lineHist), Align.Left, true);
                                }
                                else
                                {
                                    string foot = BitsText(st);
                                    bool diagOnly = foot.Length == 0;
                                    if (diagOnly) foot = status;
                                    if (foot.Length > 0)
                                    {
                                        g.Text(g.Ellipsis(foot, g.FontSub, inner), g.FontSub, diagOnly ? accent : muted,
                                               new Rect32(pad, y, w - padR, y + lineHist), Align.Left, true);
                                    }
                                }
                                y += lineHist;
                            }

                            // 左边缘那条竖向把手 = 「缩小成药丸」的按钮（2026-10-24 老师原话
                            // 「把他放在悬浮窗最左边竖着跟悬浮窗的宽一样长」）。整条卡片高度都能点，
                            // 所以原来右上角那个小箭头没了；箭头竖着指（❮）表示往左收进去。
                            // 从卡片左边缘往内拖仍然是移动窗口的手势（超过 4px 就不算点击），不会误触收起。
                            collapseHit = rail;
                            if (rail.R > rail.L)
                            {
                                // 竖带底色比卡片深一档，右边缘压一条 hairline——让「这里能按」看得出来。
                                // 左侧圆角跟着卡片走，右侧是直角，贴住卡片主体。
                                // 0.06 出图时几乎看不见（#EEEEEE 只压到 #E9E9EA），提到 0.10 刚好看得出来
                                // 又不像是选中态；箭头也跟着放大一档（FontSmall），18px 宽的竖带放得下。
                                // 圆角只给卡片外侧那条边，内侧压直角贴住卡片主体；分隔线画在朝内的那一侧。
                                bool railOnRight = look.OnRight;
                                g.FillRounded(Color32.Mix(bg, text, 0.10), rail, radius, !railOnRight, railOnRight);
                                int sepX = railOnRight
                                    ? Math.Min(rail.R, rail.L + Math.Max(1, Scaled(1)))
                                    : Math.Max(rail.L, rail.R - Math.Max(1, Scaled(1)));
                                var sep = railOnRight
                                    ? new Rect32(rail.L, radius, sepX, Math.Max(radius + 1, h - radius))
                                    : new Rect32(sepX, radius, rail.R, Math.Max(radius + 1, h - radius));
                                g.FillRounded(hairline, sep, 0, false, false);
                                // 箭头指向卡片收进去的方向：贴右时朝右（❯），贴左时朝左（❮）。
                                g.Text(railOnRight ? "\u276F" : "\u276E", g.FontSmall, muted, rail, Align.Center, true);
                            }

                            // 控制面板齿轮（2026-10-24：老师让把右上角那个文件夹「这个删了，原位置改成设置」）。
                            // 面板是独立的 Avalonia 窗口，卡片这边只发 PanelRequested，不把面板代码搬进来。
                            if (top.GearIcon.R > top.GearIcon.L)
                            {
                                DrawGearIcon(g, top.GearIcon, muted, bg);
                                panelHit = top.GearHit;
                            }
                            // 文件夹图标已删，folderHit 保持空（上面已清零），OnClick 里那个分支自然进不去；
                            // DrawFolderIcon / OpenFilePanel 和课表面板代码都还在，只是暂时不可达。
                        }
                    }

                    BitBlt(hdc, 0, 0, w, h, memDc, 0, 0, 0x00CC0020 /*SRCCOPY*/);
                }
                finally
                {
                    SelectObject(memDc, oldBmp);
                    DeleteObject(bmp);
                    DeleteDC(memDc);
                }
              }
              catch (Exception ex) { paintError = ex.GetType().Name + " " + ex.Message; }
              paintCount++;
            }
            finally
            {
                EndPaint(hWnd, ref ps);
            }
        }
    }
}
