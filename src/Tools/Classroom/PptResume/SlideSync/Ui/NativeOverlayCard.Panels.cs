using System;
using System.Collections.Generic;
using System.Globalization;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync.Ui
{
    // 从 NativeOverlayCard.cs 抽出的面板分组/筛选/分页与面板开关段落。
    public sealed partial class NativeOverlayCard : IDisposable, ICardSink
    {
        // ---- 面板一的分组 / 筛选 / 分页（2026-10-24 功能2） ----------------------

        List<string> Subjects(CardState st)
        {
            if (st == null || st.Files == null) return new List<string>();
            return CardFileGroups.Subjects(st.Files);
        }

        /// <summary>筛选后（按科目分组、组内最近优先）的完整列表。分页只在这个列表上切。</summary>
        List<CardFileItem> FileItems(CardState st)
        {
            if (st == null || st.Files == null) return new List<CardFileItem>();
            return CardFileGroups.Filter(st.Files, fileFilter);
        }

        /// <summary>筛选条要不要画：只有一种科目时没有可筛的东西，画出来只是白占一行高度。</summary>
        bool HasFilterBar(CardState st)
        {
            return Subjects(st).Count >= 2;
        }

        int ChipWidth(GdiCanvas g, string label)
        {
            int wpx = g.TextWidth(label, g.FontTiny) + Scaled(14);
            int max = Scaled(84);
            return wpx > max ? max : wpx;
        }

        /// <summary>
        /// 筛选条实际放哪几项：从「全部」开始横着塞，塞不下就停在最后一个塞得下的 chip 上 ——
        /// 不换行、也不做「更多」（多一层弹窗在这个 208 像素宽的面板里没法看）。
        /// 例外：当前选中的科目要是被挤到可见范围外，就用它顶掉最后一个 chip，
        /// 否则老师选了科目之后就再也点不回「全部」了。
        /// </summary>
        List<string> FilterChips(GdiCanvas g, List<string> subjects, int inner)
        {
            var keys = new List<string>();
            if (subjects.Count < 2) return keys;   // 只有一种科目：没有可筛的
            keys.Add("");
            int used = ChipWidth(g, "全部");
            int gap = Scaled(4);
            bool selectedVisible = fileFilter.Length == 0;
            for (int i = 0; i < subjects.Count && keys.Count < MaxFilterChips; i++)
            {
                int cw = ChipWidth(g, subjects[i]);
                if (used + gap + cw > inner) break;
                used += gap + cw;
                keys.Add(subjects[i]);
                if (string.Equals(subjects[i], fileFilter, StringComparison.Ordinal)) selectedVisible = true;
            }
            if (!selectedVisible && fileFilter.Length > 0)
            {
                if (keys.Count > 1) keys[keys.Count - 1] = fileFilter;
                else keys.Add(fileFilter);
            }
            return keys;
        }


        void DoExpand()
        {
            if (expanded) return;
            expanded = true;
            lastActivity = DateTime.UtcNow;
            RestartHideTimer();
            CardState st;
            lock (gate) { st = pending; }
            ApplyContentHeight(st);   // 历史入口那一行只在展开态占高度
            Place();
            ApplyWindowRegion();   // 展开态整窗可见，收起态只有那个小把手
            ApplyAlpha();          // 药丸 50% / 展开卡片按设置：状态一变就得跟着变，不能等下一拍 ApplyPending
            InvalidateRect(hwnd, IntPtr.Zero, false);
        }

        void DoCollapse()
        {
            if (!expanded) return;
            expanded = false;
            // 面板是临时菜单：收起来之后下次展开应该回到正常卡片，而不是停在文件/历史列表上。
            ResetPanels();
            CardState st;
            lock (gate) { st = pending; }
            ApplyContentHeight(st);
            Place();
            ApplyWindowRegion();
            ApplyAlpha();          // 收起成药丸立刻回到 50% 透明，否则要等下一次状态推送才变
            InvalidateRect(hwnd, IntPtr.Zero, false);
        }

        /// <summary>
        /// 把两层菜单状态一起清掉。收起卡片、课件关掉时都走这里，避免残留的选中项。
        /// 筛选和页码也在这里复位：老师收起卡片再打开，要看到的是「全部课件」第一页。
        /// </summary>
        void ResetPanels()
        {
            filePanel = false;
            historyPanel = false;
            sameNamePanel = false;
            sameNameFile = null;
            selectedFile = null;
            historyBackToFiles = false;
            fileFilter = "";
            filePage = 0;
        }

        /// <summary>面板开/关/换层共用的重排：高度、贴边位置、圆角 region、重画一次都做齐。</summary>
        void Relayout()
        {
            CardState st;
            lock (gate) { st = pending; }
            ApplyContentHeight(st);
            Place();
            ApplyWindowRegion();
            InvalidateRect(hwnd, IntPtr.Zero, false);
        }

        /// <summary>打开「打开过的课件」面板。台账为空也打开：显示一行“还没有记录”比点了没反应好。</summary>
        void OpenFilePanel()
        {
            if (filePanel) return;
            filePanel = true;
            historyPanel = false;
            sameNamePanel = false;
            sameNameFile = null;
            selectedFile = null;
            historyBackToFiles = false;
            fileFilter = "";   // 每次从文件夹图标进来都从「全部 / 第 1 页」开始
            filePage = 0;
            lastActivity = DateTime.UtcNow;
            RestartHideTimer();   // 老师主动点开的面板，15 秒倒计时重新开始
            Relayout();
        }

        void CloseFilePanel()
        {
            if (!filePanel) return;
            filePanel = false;
            selectedFile = null;
            Relayout();
        }

        /// <summary>
        /// 面板三「哪一份？」（2026-10-24 功能9）：这一行背后有两份以上内容可能不同的同名文件。
        /// 默认跳转路径是 ChooseJumpPath 挑出来的，凭什么挑，老师并不知道；猜错就是把他扔到
        /// 另一份课件的同一页上。所以这里把候选列出来让他自己点。
        /// 候选在引擎里已经筛过（存在、有页码、指纹证明不是同一份拷贝），这里只负责显示。
        /// </summary>
        void OpenSameNamePanel(CardFileItem f)
        {
            if (f == null || f.SameName == null || f.SameName.Count < 2) return;
            sameNamePanel = true;
            sameNameFile = f;
            filePanel = false;      // 面板三顶掉课件库；返回时再回那一页（筛选/页码都不动）
            historyPanel = false;
            selectedFile = null;
            historyBackToFiles = false;
            lastActivity = DateTime.UtcNow;
            RestartHideTimer();     // 老师主动点开的面板，15 秒倒计时重新开始
            Relayout();
        }

        /// <summary>
        /// 「‹ 返回」：回课件库，而且筛选和页码原样保留 —— 老师刚才就是从那一页点进来的，
        /// 回来还被扔回「全部 / 第 1 页」的话，找同一份课件得再翻一次。所以直接置 filePanel，
        /// 不走 OpenFilePanel（那个函数会按"从文件夹图标进来"的语义把筛选复位）。
        /// </summary>
        void CloseSameNamePanel()
        {
            if (!sameNamePanel) return;
            sameNamePanel = false;
            sameNameFile = null;
            filePanel = true;
            Relayout();
        }

        /// <summary>
        /// 按归并键在快照里找那一行。分组 + 筛选 + 分页之后，行号早就不是 st.Files 的下标了，
        /// 只认键；找不到（台账刚被清掉）就当没点。
        /// </summary>
        CardFileItem? FileByKey(CardState st, string key)
        {
            if (st == null || st.Files == null || string.IsNullOrEmpty(key)) return null;
            for (int i = 0; i < st.Files.Count; i++)
            {
                var f = st.Files[i];
                if (f != null && string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase)) return f;
            }
            return null;
        }

        /// <summary>
        /// 从面板一某一行进入那份文件的历史（面板二）。按归并键找，不按下标：
        /// 分组+筛选+分页之后，第 i 行早就不是 st.Files[i] 了，按下标会打开错的那份课件。
        /// </summary>
        void OpenFileHistory(CardState st, string key)
        {
            if (st == null || st.Files == null || string.IsNullOrEmpty(key)) return;
            CardFileItem? f = FileByKey(st, key);
            if (f == null) return;
            filePanel = false;
            historyPanel = true;
            selectedFile = f;
            historyBackToFiles = true;
            lastActivity = DateTime.UtcNow;
            RestartHideTimer();
            Relayout();
        }

        void OpenHistoryPanel()
        {
            if (historyPanel) return;
            // 卡片底部「历史 · N 次」入口：看的是当前课件的单文件历史，返回直接回卡片。
            historyPanel = true;
            filePanel = false;
            selectedFile = null;
            historyBackToFiles = false;
            lastActivity = DateTime.UtcNow;
            RestartHideTimer();   // 老师主动点开的面板，15 秒倒计时重新开始
            Relayout();
        }

        void CloseHistoryPanel()
        {
            if (!historyPanel) return;
            if (historyBackToFiles)
            {
                // 面板二是从文件夹面板进来的：返回应该回面板一，让老师继续翻别的课件。
                historyPanel = false;
                filePanel = true;
                historyBackToFiles = false;
            }
            else
            {
                historyPanel = false;
                selectedFile = null;
            }
            Relayout();
        }

        void RestartHideTimer()
        {
            if (hideTimer == null) hideTimer = new Timer(OnHideTimer, null, Timeout.Infinite, Timeout.Infinite);
            if (!autoHideEnabled) { hideTimer.Change(Timeout.Infinite, Timeout.Infinite); return; }
            hideTimer.Change(TimeSpan.FromSeconds(autoHideSeconds), Timeout.InfiniteTimeSpan);
        }

        void OnHideTimer(object? _)
        {
            try
            {
                if (!autoHideEnabled || !expanded) return;
                double idle = (DateTime.UtcNow - lastActivity).TotalSeconds;
                if (idle < autoHideSeconds - 0.5)
                {
                    // 2026-10-24 审出的真 bug：Timer 是一次性的（Change 用的 InfiniteTimeSpan），
                    // 这里原来直接 return，等于"这一轮自动收起被吃掉"。老师刚在卡片上点过一下
                    // （lastActivity 被刷新），15 秒的定时器照点响，一看还没闲够就走人 ——
                    // 之后再也没有人重新排，卡片就一直贴在屏幕中间不收了。
                    // 补排一次，而且只排剩下的那点时间，别重新数 15 秒（否则每次点击都往后推）。
                    var t = hideTimer;
                    if (t != null) t.Change(TimeSpan.FromSeconds(autoHideSeconds - idle), Timeout.InfiniteTimeSpan);
                    return;
                }
                Wake(WM_APP_HIDE);
            }
            catch (Exception __ex) { AppLog.Catch("ppt", "NativeOverlayCard.Panels", __ex, LogLevel.Debug); }
        }

        /// <summary>
        /// 自检心跳（1 秒一次）：状态说"该显示"，窗口却还是藏着的，就补一条 WM_APP_APPLY。
        /// 2026-10-15 的真事故：引擎的状态推送比卡片窗口早几十毫秒时，那次唤醒会被丢掉
        /// （引擎按哈希去重，不会再推一遍），卡片就永远停在"隐藏"—— 老师看到的就是
        /// "我开 PPT 卡片没出来，重开一次有时又好了"。靠这条心跳，丢消息最多晚一秒。
        /// 状态一致时这里什么也不做，不产生任何窗口操作。
        /// </summary>
        void OnConsistencyCheck(object? _)
        {
            try
            {
                CardState st;
                lock (gate) { st = pending; }
                // 一秒钟一跳的心跳：pending 还是 null 时（引擎没推过状态）就别读了，
                // 否则每秒抛一次 NRE 再被这里 catch 掉，等于这道兜底完全失效。
                if (st == null) return;
                bool want = st.DeckOpen || st.ReadyOnly || DateTime.UtcNow < previewUntil;
                // 2026-10-17：状态变了却没被应用（唤醒消息丢了、或者 ApplyPending 里出过异常），
                // 这里补一条。引擎按哈希去重不会再推第二遍，没有这道兜底卡片就永远停在旧状态。
                if (st.Hash() != appliedHash) { Wake(WM_APP_APPLY); return; }
                if (want != shown) { Wake(WM_APP_APPLY); return; }
                // 课件刚打开、本该弹小窗，却还缩在边上（同样是被丢消息的后果）。
                if (want && !expanded && !expandedForDeck) Wake(WM_APP_APPLY);
            }
            catch (Exception __ex) { AppLog.Catch("ppt", "NativeOverlayCard.Panels", __ex, LogLevel.Debug); }
        }
    }
}
