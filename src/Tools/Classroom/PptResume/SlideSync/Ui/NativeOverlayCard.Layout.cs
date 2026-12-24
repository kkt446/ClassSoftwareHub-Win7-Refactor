using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using ClassSoftwareHub.Desktop.SlideSync;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync.Ui;

/// <summary>
/// NativeOverlayCard 的**布局与尺寸计算**：面板高度、筛选条、文件分页、药丸宽度、DPI 换算与窗口指标应用。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class NativeOverlayCard
{
        /// <summary>
        /// 面板一的总高度（96 dpi）。行高全部来自 File*Step，Paint 里的 <c>y += …</c> 必须和它一一对应。
        /// <paramref name="rows"/> 是课件行数，<paramref name="groups"/> 是科目标题行数，
        /// <paramref name="pages"/> 决定要不要分页条。
        /// </summary>
        int FilePanelHeight96(int rows, int groups, int pages, bool filterBar)
        {
            return 10
                 + FileHeadStep
                 + (filterBar ? FileFilterStep : 0)
                 + Math.Max(1, rows) * FileRowStep   // 空台账也留一行「还没有记录」
                 + groups * FileGroupStep
                 + (pages > 1 ? FilePagerStep : 0)
                 + FileBackStep
                 + 10;
        }

        /// <summary>
        /// 「哪一份？」面板的高度（96 dpi 稿子像素）。和 FilePanelHeight96 同一套写法：
        /// 上边距 10 + 抬头一行 + 每行 SameNameRowStep + 返回 + 下边距 10。
        /// 没有筛选条也没有分页条 —— 候选最多 <see cref="CardFileList.MaxSameName"/> 份，
        /// 一屏放得下，翻页只会让老师多点一次。
        /// </summary>
        int SameNameHeight96(int rows)
        {
            return 10
                 + FileHeadStep
                 + Math.Max(1, rows) * SameNameRowStep   // 候选算不出来时也留一行，别把窗口压成一条线
                 + FileBackStep
                 + 10;
        }

        /// <summary>
        /// 「哪一份？」面板此刻到底在问哪一行：按归并键从最新快照里重新找一遍。
        /// 为什么不直接信 sameNameFile 那个引用 —— 台账一刷新 BuildState 就造一批新的
        /// CardFileItem，旧引用上的 SameName 还是上一轮的候选（文件可能刚被删掉，点下去打不开）。
        /// 找不到、或者候选已经不足两份，就返回 null，调用方据此把面板收掉。
        /// </summary>
        CardFileItem? SameNameTarget(CardState? st)
        {
            if (!sameNamePanel || sameNameFile == null || st == null || st.Files == null) return null;
            string key = sameNameFile.Key ?? "";
            for (int i = 0; i < st.Files.Count; i++)
            {
                var f = st.Files[i];
                if (f == null) continue;
                if (!string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase)) continue;
                // 另一份已经没了（文件被删/被移走）：没必要再问，直接回课件库。
                if (f.SameName == null || f.SameName.Count < 2) return null;
                return f;
            }
            return null;
        }

        /// <summary>
        /// 「哪一份？」面板左边那截文件夹路径。FolderHint 是「…\桌面\classisland插件」这种两段式，
        /// 宽度不够时先退到只剩最后一段：同名文件之间唯一的区别就是位置，而位置里最有区分度的
        /// 是最后一段。所以宁可把前面省掉，也不能用尾部省略号把最后一段吃掉 ——
        /// 「…\桌面\class…」和「…\课件\class…」在面板上会长得一模一样，老师只能靠猜。
        /// </summary>
        string FitFolderHint(GdiCanvas g, string hint, int width)
        {
            if (string.IsNullOrEmpty(hint) || width <= 0) return "";
            if (g.TextWidth(hint, g.FontSmall) <= width) return hint;
            // 放不下就一级一级拆父目录：「…\桌面\classisland插件」→「…\classisland插件」。
            // 从保留两段开始试（尽量多留信息），最后只剩末级目录名；中间的分隔符统一换成 "…"，
            // 让老师一眼看出"前面还有路径，被省掉了"。
            string[] parts = hint.Split('\\');
            int keepMax = Math.Min(2, parts.Length);
            for (int keep = keepMax; keep >= 1; keep--)
            {
                string tail = "\u2026\\" + string.Join("\\", parts, parts.Length - keep, keep);
                if (g.TextWidth(tail, g.FontSmall) <= width) return tail;
            }
            // 连末级目录名都放不下（路径本身就长得夸张）：正常省略号截断，至少开头几个字还在。
            return g.Ellipsis("\u2026\\" + parts[parts.Length - 1], g.FontSmall, width);
        }

        /// <summary>
        /// 一页放几行：正常就是 8 行（用户要求「每页最多 8 条」）。只有一种极端情况会减行 ——
        /// 屏幕工作区比整块面板还矮（多科目 + 小屏 + 高缩放）。与其让最后几行画到屏幕外面去，
        /// 不如一页少放几行、多翻一页；工作区够用时这个函数永远返回 8，分页边界不受影响。
        /// </summary>
        int FilePageSize(CardState st)
        {
            var all = FileItems(st);
            int subjects = Subjects(st).Count;
            bool filterBar = HasFilterBar(st);
            for (int size = MaxFileRows; size >= 1; size--)
            {
                int pages = CardFileGroups.PageCount(all.Count, size);
                int h = FilePanelHeight96(size, Math.Min(size, subjects), pages, filterBar);
                if (screenHeight <= 0 || Scaled(h) <= screenHeight) return size;
            }
            return 1;
        }

        /// <summary>
        /// 当前这一页要画的分组（页码已经夹进有效范围）。Paint 和 ContentHeight96 都走这里，
        /// 于是「高度表」和「实际画了哪些行」不可能各算一套。
        /// </summary>
        List<CardFileGroups.FileGroup> FilePageGroups(CardState st)
        {
            var all = FileItems(st);
            int size = FilePageSize(st);
            filePage = CardFileGroups.ClampPage(filePage, all.Count, size);
            return CardFileGroups.Page(all, filePage, size);
        }

        /// <summary>
        /// 台账变了之后把筛选和页码夹回有效范围：课件被清掉、科目从课表里消失时，
        /// 旧的筛选会让面板显示一张空表，老师会以为课件丢了。
        /// </summary>
        void ClampFileView(CardState st)
        {
            if (fileFilter.Length > 0 && !Subjects(st).Contains(fileFilter)) fileFilter = "";
            var all = FileItems(st);
            filePage = CardFileGroups.ClampPage(filePage, all.Count, FilePageSize(st));
        }

        /// <summary>翻页：只改页码，不动筛选；到边界就不动（按钮画成灰的，点了也不会跳到页外）。</summary>
        void TurnFilePage(CardState st, int delta)
        {
            var all = FileItems(st);
            int size = FilePageSize(st);
            int page = CardFileGroups.ClampPage(filePage + delta, all.Count, size);
            if (page == filePage) return;
            filePage = page;
            lastActivity = DateTime.UtcNow;
            RestartHideTimer();
            Relayout();
        }

        /// <summary>
        /// 展开态正文需要的高度，单位是 96 dpi 的稿子像素。这张表必须和 <see cref="Paint"/> 里
        /// 那串 <c>y += step…</c> 一一对应：以前这里拿 look.CardHeight（外观估算值）再加常数，
        /// 一旦 Paint 增删一行、或者老师关掉某一行（ShowContext/ShowStatusLine）、或者缩放不是 1，
        /// 两边就会差几像素。差在最后一行上，表现就是「历史 · N 次」被挤出可视区
        /// （用户 2026-10-18 在 125% 缩放的机器上报"看不到这个入口"）。
        /// 现在排版只有这一份行高表，DPI 只在最后乘一次。
        /// </summary>
        int ContentHeight96(CardState st)
        {
            // 功能7（2026-10-24）：课前预备态的行高表，和 Paint 里的 DrawReady 一一对应：
            // 上边距 12 + 标题 20 + 「上次停在第 N 页」22 +（有剩余页时）「还有 M 页没讲」22
            // + 按钮间距 8 + 按钮 32 + 下边距 12。96dpi 下是 128 / 106，都在 210 的上限以内。
            // 刻意不跟 look.CardHeight / CardScale 走：预备态的行数比正常卡片少，跟着老师给
            // 正常卡片调的高度走会在按钮下面留一条白；窗口高必须正好等于 Scaled(它)。
            if (st != null && st.ReadyOnly)
                return 12 + TitleStep96 + 22 + (st.ReadyRemaining > 0 ? 22 : 0) + BtnGapTop96 + BtnHeight96 + 12;

            int h = 10;
            // 面板的抬头自己就是标题（面板二是被点的那份文件名，面板三问的是「哪一份」），
            // 再画一行“当前课件”会张冠李戴；旧的单文件历史面板保持原样，仍在顶部显示当前文件名。
            bool showTopName = look.ShowFileName && !filePanel && !sameNamePanel && !(historyPanel && selectedFile != null);
            if (showTopName) h += 22;
            if (sameNamePanel)
            {
                // 抬头 + 每份候选一行 + 返回 + 下边距（高度算法见 SameNameHeight96）
                var target = SameNameTarget(st);
                return SameNameHeight96(target == null ? 0 : target.SameName.Count);
            }
            if (filePanel)
            {
                // 抬头 +（有得筛时的）筛选条 + 每页课件行（空台账也留一行「还没有记录」）
                // + 科目标题行 +（多页时的）分页条 + 返回 + 下边距
                var page = FilePageGroups(st!);
                int rows = CardFileGroups.CountItems(page);
                int pages = CardFileGroups.PageCount(FileItems(st!).Count, FilePageSize(st!));
                return FilePanelHeight96(rows, page.Count, pages, HasFilterBar(st!));
            }
            if (historyPanel)
            {
                // 抬头 + 每条一行 + 返回 + 下边距
                return h + 26 + HistoryRows(st) * 26 + 26 + 10;
            }
            // 正常卡片（2026-10-24 A 方案改版）：整张卡就是五行固定版式——
            // 文件名 → 大页码 + 右侧两行 → 实心跳转按钮 → 进度条 → 最底下一行历史。
            // 高度取常量表相加的 176，不再跟着 ShowJumpLine / ShowStatusLine / 有没有历史增减：
            // 老师的版式里这五行一条都不能少，缺哪行就留一块白；跟着内容变高变矮还会在点跳转的
            // 瞬间让卡片一跳一跳。没有历史时那一行改显示课表上下文或提示（BitsText），
            // 诊断信息不丢，只是换了文案。
            return CardContent96;
        }

        /// <summary>正文下方那行小字（课表上下文 · 提示）。高度计算和绘制共用，免得两边不一致。</summary>
        string BitsText(CardState st)
        {
            if (st == null || !look.ShowContext) return "";
            var bits = st.Context.Length > 0 ? st.Context : "";
            if (st.Hint.Length > 0) bits += (bits.Length > 0 ? "  ·  " : "") + st.Hint;
            return bits;
        }

        /// <summary>
        /// 卡片高度随内容走：展开态按实际要画的行数算，历史面板打开时按条数继续长高。
        /// 上限是工作区高度——再高就会有一截画到屏幕外，老师点不到。
        /// 收起态保持原高，贴边药丸的大小和位置不受历史入口影响。
        /// </summary>
        void ApplyContentHeight(CardState st)
        {
            int h96 = look.CardHeight;
            if (expanded)
            {
                int need = ContentHeight96(st);
                // 面板是“一屏列表”，高度就是内容高度：多留一截空白会让面板看着像没画完。
                // 普通卡片则取大值：look.CardHeight 含老师的缩放（CardScale），内容表是 96dpi 行高；
                // 放大卡片时窗口跟着变大，缩小时也不会把内容挤掉。
                // 预备态（功能7）和面板一样：它的行数比正常卡片少，跟着 CardHeight 走会留白。
                if (historyPanel || filePanel || sameNamePanel || (st != null && st.ReadyOnly)) h96 = need;
                // 两边的单位不同：need 是 96dpi 行高表，h96 已经含老师的 CardScale。统一乘一遍 dpi 再比。
                else if (Scaled(need) > Scaled(h96)) h96 = need;
            }
            int h = Scaled(h96);
            if (screenHeight > 0 && h > screenHeight) h = screenHeight;
            if (h > 0) cardHeight = h;
        }

        /// <summary>
        /// 用 ClassIsland 自带的 HarmonyOS Sans SC 做卡片字体。GDI 不认 Avalonia 的 avares 资源，
        /// 只能把磁盘上的 ttf 以 FR_PRIVATE 私有加载进本进程；失败就退回系统字体，
        /// 并把原因留在 Diag 里——"字体不对"是卡片看起来不像 ClassIsland 最常见的原因。
        /// </summary>
        void EnsureFont()
        {
            if (fontInstalled || look.FontFile.Length == 0) return;
            try
            {
                int added = AddFontResourceExW(look.FontFile, FR_PRIVATE, IntPtr.Zero);
                if (added > 0) { fontInstalled = true; fontNote = ""; }
                else fontNote = "字体加载失败(" + look.FontFile + ")";
            }
            catch (Exception ex) { fontNote = "字体加载异常 " + ex.GetType().Name + " " + ex.Message; }
        }

        /// <summary>
        /// 把窗口本身裁成圆角矩形，圆角外的角落才是真透明（否则是内存位图里的黑角）。
        /// 展开时贴着屏幕边缘的那一侧必须保持直角，不然边角会漏出底下的桌面或放映画面。
        /// </summary>
        void ApplyWindowRegion()
        {
            if (hwnd == IntPtr.Zero) return;
            int r = Scaled(look.Radius);
            try
            {
                // 收起态窗口里只剩下贴在屏幕边缘的那个小药丸；其余部分连"存在"都不存在，
                // 所以裁掉之后既不挡桌面，也不会抢走点击（展开态则整窗可见）。
                Rect32 visible = expanded ? new Rect32(0, 0, cardWidth, cardHeight) : CollapsedPill();
                IntPtr rgn = r > 0
                    ? CreateRoundRectRgn(visible.L, visible.T, visible.R + 1, visible.B + 1, r * 2, r * 2)
                    : CreateRectRgn(visible.L, visible.T, visible.R + 1, visible.B + 1);
                if (rgn == IntPtr.Zero) return;

                if (r > 0 && visible.B - visible.T > r * 2)
                {
                    // 紧贴屏幕边缘的那一侧保持直角，不然边角会漏出底下的放映画面。
                    // 收起态只有贴左时药丸还压在屏幕左边缘；贴右时药丸停在卡片左边缘、离屏边
                    // 还有 cardWidth-tabWidth（见 Place），两边都不贴边，整颗胶囊保持全圆角。
                    IntPtr square = IntPtr.Zero;
                    if (look.OnRight)
                        square = CreateRectRgn(visible.R - r, visible.T, visible.R + 1, visible.B + 1);
                    else if (!look.OnRight)
                        square = CreateRectRgn(visible.L, visible.T, visible.L + r + 1, visible.B + 1);
                    if (square != IntPtr.Zero)
                    {
                        CombineRgn(rgn, rgn, square, RGN_OR);
                        DeleteObject(square);
                    }
                }
                SetWindowRgn(hwnd, rgn, true);
                // 交给系统之后不能再 DeleteObject，那个 region 已经归窗口所有。
            }
            catch (Exception __ex) { AppLog.Catch("ppt", "NativeOverlayCard.Layout", __ex, LogLevel.Debug); }
        }

        /// <summary>
        /// 收起态露出来的那条药丸。2026-10-24 老师要求「缩成药丸时默认长一点」，
        /// 长度从写死的 96 改成设置里的 CollapsedTabLength（默认 200，96..480 可调），
        /// 沿屏幕边缘方向；垂直于屏幕边缘那条边是 PillWidth()。
        /// 仍然不占满整张卡片：上下各留 Scaled(8) 给圆角和描边，药丸不会和卡片等高。
        /// 它固定贴窗口左边缘（贴左时就是屏幕左边缘），和展开态那条收起竖带同一条线。
        /// </summary>
        /// <summary>
        /// 收起态的药丸：窗口本身就缩成药丸大小，所以坐标永远从 (0,0) 起。
        /// 长度不再被卡片高度卡住（以前上限是 cardHeight-8，设置里调 200 也只到 168，
        /// 老师看到的就是「又短又宽」），现在最长可以到 320（96 dpi 稿值）。
        /// </summary>
        int PillHeight()
        {
            int len = look.TabLength > 0 ? look.TabLength : 200;
            int ph = Scaled((int)Math.Round(len * look.CardScale));
            int min = Scaled(120), max = Scaled(320);
            if (ph < min) ph = min;
            if (ph > max) ph = max;
            return ph;
        }

        Rect32 CollapsedPill()
        {
            int pw = PillWidth();
            int ph = PillHeight();
            // 细长条的宽度上限：再宽就不像贴在边上的一条线了。
            int cap = Scaled(60);
            if (pw > cap) pw = cap;
            return new Rect32(0, 0, pw, ph);
        }

        /// <summary>
        /// 药丸宽度（含兜底）：ApplyMetrics 还没跑过时 Diag() 也会来问，那时 pillWidth 还是 0，
        /// 用「设置宽度 / 58」顶上，绝不能让 CollapsedPill 返回 0 宽（窗口会被裁成一条缝）。
        /// </summary>
        int PillWidth()
        {
            if (pillWidth > 0) return pillWidth;
            return Math.Max(tabWidth, Scaled(PillMinWidth96));
        }

        /// <summary>
        /// 收起药丸的宽度（垂直于屏幕边缘那条边）。药丸里要竖着放「已翻 N」「共 M」两行中文，
        /// 光靠 TabWidth（32）或者 58 都装不下 12pt 的「已翻 888」（离屏实测：96dpi 49px、
        /// 144dpi 63px），再加上左右各 6px 内边距，所以取 设置宽度 / 58 下限 / 实测文字宽 三者最大。
        /// 文字按三位数预留，换一份课件时药丸不会忽宽忽窄。只在 ApplyMetrics 里算一次（见 pillWidth）。
        /// </summary>
        int ComputePillWidth()
        {
            // 2026-10-24 晚：药丸改成「细长条 + 竖排数字」，每行只有一个字，
            // 所以宽度按单个数字量，不再按整句「已翻 888」预留。
            int need = MeasurePillText("8");
            // 左右各 6px 内边距，再多给 2px：三位数时内宽刚好等于字宽的话，字体 hinting 差一像素
            // DrawTextW 就会给你加个省略号（「已翻 8…」），留一点余量更稳。
            need += Scaled(6) * 2 + Scaled(2);
            int w = Math.Max(tabWidth, Scaled(PillMinWidth96));
            if (need > w) w = need;
            // 再宽就不像贴在屏幕边上的东西了：卡片总共才 cardWidth 宽。
            int cap = cardWidth - Scaled(8);
            if (w > cap) w = cap;
            return Math.Max(w, Math.Min(Scaled(PillMinWidth96), cap));
        }

        /// <summary>
        /// 药丸里那两行字的文案：蓝字「已翻 N」= 这份课件已经翻到第几页，红字「共 M」= 总页数。
        /// </summary>
        static string PillPageText(bool shown, int page)
        {
            return (shown ? "已翻 " : "共 ") + page;
        }

        /// <summary>
        /// 量一行药丸文字在当前 dpi 下的像素宽度（和 GdiCanvas 同一个字体族、同一种字高）。
        /// 只给 ComputePillWidth 用：文字比药丸宽会被 DrawTextW 截成省略号，先量再定宽最省事。
        /// </summary>
        int MeasurePillText(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            string face = string.IsNullOrWhiteSpace(look.FontFamily) ? "Microsoft YaHei UI" : look.FontFamily;
            IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
            if (dc == IntPtr.Zero) return 0;
            IntPtr font = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                font = CreateFontW(GdiCanvas.FontHeight(GdiCanvas.PillPointSize(look), dpi), 0, 0, 0, 400,
                    0, 0, 0, 1 /*DEFAULT_CHARSET*/, 0, 0, 5 /*CLEARTYPE*/, 0, face);
                if (font == IntPtr.Zero) return 0;
                old = SelectObject(dc, font);
                RECT rc = new RECT { Left = 0, Top = 0, Right = 4000, Bottom = 200 };
                // DT_SINGLELINE | DT_CALCRECT：这次只量不画，rc 回来就是包住这行字的最小矩形。
                DrawTextW(dc, text, text.Length, ref rc, 0x00000020 | 0x00000400);
                return rc.Right - rc.Left;
            }
            catch { return 0; }
            finally
            {
                // 先还字体再删：被选着的 GDI 对象删不掉，句柄就漏了（见 GdiCanvas.savedPen 的注释）。
                if (font != IntPtr.Zero) { if (old != IntPtr.Zero) SelectObject(dc, old); DeleteObject(font); }
                DeleteDC(dc);
            }
        }

        void ApplyAlpha()
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                // 展开的卡片用设置里的不透明度（默认 90%，基本实心，和 ClassIsland 主界面的浅灰白
                // 一个观感）；贴边收起后那条小药丸单独再透一档——它只有几十像素宽，透一点才不显眼，
                // 用户 2026-10-23 就是因为药丸"又不透明了"才提的。
                int alpha = look.BgAlpha;
                if (!expanded)
                {
                    // 贴边收起后的药丸：直接用 ClassIsland 主界面那层透明（50%），不再跟展开卡片
                    // 共用一个值。用户 2026-10-24 的原话：「打开悬浮窗是还是这个亮度，缩成药丸时
                    // 为 classisland 一样的透明」。
                    // 药丸的透明度跟着设置走（默认 80%）：药丸里有两行页码，50% 时白底字几乎看不见。
                alpha = look.PillAlpha > 0 ? look.PillAlpha : 204;
                }

                SetLayeredWindowAttributes(hwnd, 0, (byte)Math.Max(20, Math.Min(255, alpha)), LWA_ALPHA);
            }
            catch (Exception __ex) { AppLog.Catch("ppt", "NativeOverlayCard.Layout", __ex, LogLevel.Debug); }
        }

        /// <summary>The monitor's DPI for this window, with a screen-wide fallback.</summary>
        static int DpiOf(IntPtr hWnd)
        {
            try
            {
                int d = GetDpiForWindow(hWnd);
                if (d >= 48 && d <= 960) return d;
            }
            catch
            {
                // GetDpiForWindow exists from Windows 10 1607; older systems get the fallback.
            }
            IntPtr dc = GetDC(IntPtr.Zero);
            try
            {
                int d = GetDeviceCaps(dc, 88 /*LOGPIXELSX*/);
                if (d >= 48 && d <= 960) return d;
            }
            finally { ReleaseDC(IntPtr.Zero, dc); }
            return 96;
        }

        void ApplyMetrics()
        {
            // look 里的宽高已经含用户缩放，这里只负责把 96 dpi 的稿子放大到本机 DPI。
            cardWidth = Scaled(look.CardWidth);
            cardHeight = Scaled(look.CardHeight);
            tabWidth = Scaled(look.TabWidth);
            // 药丸宽度只有收起态用，但它必须在这里定稿：Paint 画的和 ApplyWindowRegion 裁的
            // 是同一个数，两处各算一次迟早会差一像素（文字就被圆角切掉一条）。
            pillWidth = ComputePillWidth();
        }
}
