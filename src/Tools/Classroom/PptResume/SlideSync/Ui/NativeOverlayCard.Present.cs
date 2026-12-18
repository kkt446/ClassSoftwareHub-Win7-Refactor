using System;
using System.Collections.Generic;
using System.Globalization;

namespace ClassSoftwareHub.Desktop.SlideSync.Ui
{
    // 从 NativeOverlayCard.cs 抽出的窗口定位与面板呈现段。
    public sealed partial class NativeOverlayCard : IDisposable, ICardSink
    {
        void ApplyWorkArea(Rect32 wa)
        {
            screenLeft = wa.L;
            screenRight = wa.Right;
            screenTop = wa.T;
            screenHeight = wa.Height;
        }

        void Place()
        {
            // 2026-10-24 改版：收起后的药丸要和展开态那条左边缘竖带落在同一条线上
            // （老师原话「把他放在悬浮窗最左边竖着跟悬浮窗的宽一样长」），所以窗口 x 在两种状态
            // 下都不动，收起时只是把可见区域收窄到 tabWidth（见 ApplyWindowRegion）。
            // 代价：贴右（默认）时收起药丸停在卡片左边缘、离右屏边还有 cardWidth-tabWidth，
            // 不再像以前那样紧贴屏幕边——这是「药丸和竖带同一条线」的直接后果，报告里写明了。
            if (!expanded)
            {
                // 收起态窗口就是药丸本身：宽度窄、长度按设置（可超过卡片高度）。
                var pillRect = CollapsedPill();
                int pw = pillRect.R - pillRect.L, ph = pillRect.B - pillRect.T;
                int px = look.OnRight ? screenRight - pw : screenLeft;
                int py = screenTop + (int)Math.Round((screenHeight - ph) * look.VerticalPercent / 100.0);
                if (py < screenTop) py = screenTop;
                SetWindowPos(hwnd, HWND_TOPMOST, px, py, pw, ph, SWP_NOACTIVATE);
                return;
            }
            int x = look.OnRight ? screenRight - cardWidth : screenLeft;
            int y = screenTop + (int)Math.Round((screenHeight - cardHeight) * look.VerticalPercent / 100.0);
            SetWindowPos(hwnd, HWND_TOPMOST, x, y, cardWidth, cardHeight, SWP_NOACTIVATE);
        }

        /// <summary>
        /// 把外观落到窗口上：装字体、按缩放算尺寸、按圆角裁窗口形状、设整窗透明度。
        /// 每次状态更新都重算一遍，是为了让设置页里的改动立刻生效——代价只是几个 Win32 调用。
        /// </summary>
        void ApplyLook()
        {
            EnsureFont();
            ApplyMetrics();
            CardState st;
            lock (gate) { st = pending; }
            ApplyContentHeight(st);
            ApplyWindowRegion();
            ApplyAlpha();
        }

        static int HistoryTotal(CardState st)
        {
            return st == null ? 0 : st.HistoryTotal;
        }

        /// <summary>面板二显示哪份文件的历史：从文件夹进来的用被点的那份，否则用卡片的当前课件。</summary>
        List<CardHistoryItem>? HistoryItems(CardState? st)
        {
            if (historyPanel && selectedFile != null && selectedFile.History != null) return selectedFile.History;
            return st == null ? null : st.History;
        }

        int HistoryRows(CardState? st)
        {
            var rows = HistoryItems(st);
            return rows == null ? 0 : Math.Min(rows.Count, MaxHistoryRows);
        }

        /// <summary>
        /// 面板二（历史）的正文。2026-10-24 功能3 从 Paint 里整块搬出来，为的是能在测试工程里
        /// 直接对着内存 DC 画一遍、存成 PNG 逐张看排版 —— 卡片是原生窗口画的，平时只能靠老师
        /// 上课时瞄一眼，动文案最容易在这里把行挤爆。GdiCanvas / Color32 都是私有嵌套类型，
        /// 所以这里只能是私有方法，测试工程用反射调（bindingflags NonPublic | Instance）。
        ///
        /// 抬高位、行高、返回位一律由调用方按 ContentHeight96 那套算好传进来，这里不许自己加行：
        /// 面板高度是提前算出来的（命中矩形、贴边位置、15 秒自动收起都指着它）。
        /// </summary>
        void DrawHistoryPanel(GdiCanvas g, CardState st, int w, int pad, int inner,
                              int y, int lineSmall, int lineJump, int stepJump,
                              Color32 accent, Color32 muted)
        {
            var items = HistoryItems(st);
            if (items == null) return;
            int total = selectedFile != null ? selectedFile.Total : HistoryTotal(st);
            string head = selectedFile != null && !string.IsNullOrEmpty(selectedFile.DisplayName)
                ? selectedFile.DisplayName
                : (total > 0 ? "本课件历史 · " + total + " 次" : "本课件历史");
            // 收起箭头在右上角，抬头也要给它让位，不然两段字会叠在一起。
            g.Text(g.Ellipsis(head, g.FontSmall, inner - Scaled(22)), g.FontSmall, muted,
                   new Rect32(pad, y, w - pad, y + lineSmall), Align.Left, false);
            y += stepJump;

            int rows = HistoryRows(st);
            // 行框右端会压在竖带上（w-pad+7 对 rail.L），而 OnClick 先判竖带：
            // 不裁的话点历史行末尾等于"收起卡片"，行本身点不中（2026-10-24 审出，同 ClipHit）。
            var rail = CardGeometry.RailRect(w, cardHeight, dpi, look.OnRight);
            var gearHit = CardGeometry.ComputeTopIcons(w, dpi, showPanelButton, look.OnRight).GearHit;
            for (int i = 0; i < rows; i++)
            {
                var item = items[i];
                var hit = ClipHit(new Rect32(pad - Scaled(7), y - Scaled(2), w - pad + Scaled(7), y + lineJump - Scaled(2)), rail, gearHit);
                historyRowHits[i] = hit;
                historyRowSlides[i] = item.Slide;
                // 最近一条用强调色，其余弱化——一眼看出“上次停在哪”。
                g.Text(FitHistory(item, g, inner), g.FontTiny, item.IsLatest ? accent : muted,
                       new Rect32(pad, y, w - pad, y + lineJump), Align.Left, false);
                y += stepJump;
            }

            var back = ClipHit(new Rect32(pad - Scaled(7), y - Scaled(2), w - pad + Scaled(7), y + lineJump - Scaled(2)), rail, gearHit);
            backHit = back;
            g.Text("\u2039 返回", g.FontTiny, accent,
                   new Rect32(pad, y, w - pad, y + lineJump), Align.Left, false);
        }

        /// <summary>
        /// 挑一个塞得进 inner 像素宽的历史行写法：按 <see cref="CardHistoryItem.Labels"/> 从最全
        /// 往最省试（先砍时分、节次和页码必须留着），都塞不进才截断最全那条。
        /// 一行就一行，绝不换行、绝不溢出到卡片外面。
        /// </summary>
        string FitHistory(CardHistoryItem item, GdiCanvas g, int inner)
        {
            if (item == null) return "";
            var variants = item.Labels;
            if (variants != null)
            {
                for (int i = 0; i < variants.Length; i++)
                {
                    string v = variants[i];
                    if (string.IsNullOrEmpty(v)) continue;
                    if (g.TextWidth(v, g.FontTiny) <= inner) return v;
                }
            }
            string all = item.Label;
            if (string.IsNullOrEmpty(all) && variants != null && variants.Length > 0) all = variants[0];
            if (string.IsNullOrEmpty(all)) return "";
            return g.Ellipsis(all, g.FontTiny, inner);
        }

        /// <summary>
        /// 「还剩 N 页 · 约 M 分钟」在右列放不下时逐级退让（2026-10-24）：先砍「约」，再把「还剩」
        /// 缩成「剩」，都塞不进才交给 Ellipsis 截断。
        /// 起因是出图看到 124px 的右列把「还剩 17 页 · 约 17 分钟」截成了「还剩 17 页 · 约 17…」——
        /// 剩下半句「分钟」才是老师判断要不要快进的关键，宁可按级减字，也不能截在数字后面。
        /// </summary>
        string FitRemain(GdiCanvas g, string text, int maxWidth)
        {
            if (string.IsNullOrEmpty(text) || maxWidth <= 0) return text ?? "";
            if (g.TextWidth(text, g.FontSub2) <= maxWidth) return text;

            string t = text.Replace(" \u00B7 约 ", " \u00B7 ");
            if (g.TextWidth(t, g.FontSub2) <= maxWidth) return t;

            if (t.StartsWith("还剩 ", StringComparison.Ordinal))
            {
                t = "剩 " + t.Substring(3);
                if (g.TextWidth(t, g.FontSub2) <= maxWidth) return t;
            }
            return t;
        }

        /// <summary>面板一里一共几份课件（不是一页几行）。快照上限由 CardFileList.MaxSnapshot 决定。</summary>
        int FileRows(CardState st)
        {
            if (st == null || st.Files == null) return 0;
            return Math.Min(st.Files.Count, CardFileList.MaxSnapshot);
        }

    }
}
