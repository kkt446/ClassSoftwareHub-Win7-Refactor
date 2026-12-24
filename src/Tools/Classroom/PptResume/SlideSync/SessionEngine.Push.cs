// 本文件移植自 ClassSlideSync（MIT License, Copyright (c) 2026 kkt446），原项目见 NOTICE.md。
using System;
using System.Collections.Generic;
using System.Threading;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    public sealed partial class SessionEngine : IDisposable
    {
        // ------------------------------------------------------------------ push

        /// <summary>「每页耗时」的一次计算结果。算好就不再改，换一个数就整份换掉 —— 别的线程正在读它。</summary>
        sealed class PaceSnapshot
        {
            public static readonly PaceSnapshot Empty = new PaceSnapshot();
            public string Key = "";           // 算的是哪份课件（引擎线程当轮的 CurrentKey）
            public int DeckCount;             // 这份课件的记录数：变了才值得重算
            public int TotalCount;            // 全台账记录数
            public double DeckSeconds = -1;   // 这份课件每页秒数；-1 = 它没有可用记录
            public double AllSeconds = -1;    // 全台账每页秒数；-1 = 一条可用记录都没有
        }

        /// <summary>
        /// 「本次课实测速度」的一次计算结果（2026-10-25 功能2）。整份不可变、换一个数就整份替换 ——
        /// 卡片线程正在读它。Sample = 已翻页数 ÷ 已用时长；-1 表示样本还不够
        /// （不足 3 页或不足 60 秒），回退链在 PagePace.SecondsPerPage 里。
        /// Turns/Seconds 只用于诊断日志和以后面板上显示"本课已翻 N 页"。
        /// </summary>
        sealed class SessionSample
        {
            public static readonly SessionSample Empty = new SessionSample { Sample = -1 };
            public int Turns;
            public double Seconds;
            public double Sample = -1;
        }

        /// <summary>
        /// 重算「每页耗时」快照。只在这一条引擎线程上调用（见 <see cref="pace"/> 的注释）。
        /// 用「键 + 记录数」判断要不要重算：台账只追加、旧记录不改，记录数没变就说明没有新数据，
        /// 每 250ms 重扫一遍 ΣSeconds 是白费力气。
        /// </summary>
        void RefreshPace()
        {
            string key = CurrentKey();
            // 整段在台账锁里算：Count/Recent 各自会拿同一把锁（Monitor 可重入），但"这份课件
            // 有几条记录"和"全库有哪几条记录"必须是同一个瞬间的样子。引擎线程正在
            // Add/Prune 时分开拿锁，会得到"DeckCount 是新的、all 是旧的"这种自相矛盾的
            // 快照 —— 而它一旦被 pace 缓存住（Key/DeckCount/TotalCount 相同就不再重算），
            // 错的每页秒数会一直用到下一次记录数变化为止。
            lock (ledger.Sync)
            {
                int deckCount = key.Length > 0 ? ledger.Count(key) : 0;
                var byFile = ledger.ByFile;
                int total = 0;
                if (byFile != null) foreach (var kv in byFile) if (kv.Value != null) total += kv.Value.Count;

                var cur = pace;
                if (cur.Key == key && cur.DeckCount == deckCount && cur.TotalCount == total) return;

                var deck = key.Length > 0 ? ledger.Recent(key, PagePace.MaxRecordsPerDeck) : null;
                double deckSeconds = PagePace.Average(deck);
                // 全台账的平均值只有「这份课件没数据」时才用得上；真要用就得扫全库，
                // 所以只在那种时候扫（一节课只发生一次：记录数变了才重算）。
                List<SessionRecord>? all = null;
                if (deckSeconds <= 0 && byFile != null)
                {
                    all = new List<SessionRecord>(total > 0 ? total : 8);
                    foreach (var kv in byFile) if (kv.Value != null) all.AddRange(kv.Value);
                }
                pace = new PaceSnapshot
                {
                    Key = key,
                    DeckCount = deckCount,
                    TotalCount = total,
                    DeckSeconds = deckSeconds,
                    AllSeconds = PagePace.Average(all)
                };
            }
        }

        /// <summary>
        /// 眼前这份放映中的课件每页大概多少秒：优先用「本次课实测速度」（已翻页数 ÷ 已用时长，
        /// 2026-10-25 功能2），样本不足再退回它自己的历史，再退回全台账，最后 60 秒兜底。
        /// 键对不上（改名 / 按文件名或指纹认回来的旧桶）时用快照里 CurrentKey 那份的数 ——
        /// 那张屏幕上的课件才是要估的对象，换成别的课件的平均没有意义。
        /// </summary>
        double SecondsPerPage()
        {
            var p = pace;
            var s = sessionSample;
            double v = s.Sample;        // 这一场自己测出来的：最贴眼前这块屏幕
            if (v <= 0) v = p.DeckSeconds;
            if (v <= 0) v = p.AllSeconds;
            if (v <= 0) v = PagePace.DefaultSecondsPerPage;
            return PagePace.ClampSecondsPerPage(v);
        }

        void Push(bool isShowing, int currentSlide, int count)
        {
            // 只有引擎线程才重算「每页耗时」快照（pace 是 volatile 的不可变快照，见字段注释）。
            // 注意下面 BuildState 会从任意线程读台账（Last/Count/Recent/CardFileList.Build）——
            // 那条路不是"只在引擎线程读"，所以 Ledger 内部有锁（见 Ledger.Sync 的注释）。
            if (Thread.CurrentThread == thread) RefreshPace();

            CardState st;
            lock (pushGate)
            {
                st = BuildState(isShowing, currentSlide, count);
                int h = st.Hash();
                if (h == lastPushHash) return;
                lastPushHash = h;
            }
            // 事件在锁外抛：卡片的事件处理器会回头调 RequestJumpTo / ClearStatus，
            // 在锁里调虽然 Monitor 可重入，但没必要冒这个险。
            var ev = StateChanged;
            if (ev != null)
            {
                try { ev(st); } catch (Exception __ex) { AppLog.Catch("ppt", "SessionEngine.Push", __ex, LogLevel.Debug); }
            }
        }

        CardState BuildState(bool isShowing, int currentSlide, int count)
        {
            var st = new CardState();
            st.Showing = isShowing;
            // SuppressCard = 课表说了算、而且现在不在正课时间里（下课了、或者还没到上课时间）。
            // 这时候卡片整体不出现——下课铃一响屏幕上就该干净（用户 2026-10-13 要求）。
            // 注意引擎照旧在跑、照旧记页码，只是不往屏幕上画。
            bool hasDeck = deckOpen || isShowing;
            // 演示软件开着也算"该露面"（用户 2026-10-15 要求）：这时候哪怕还没打开课件，
            // 也要让老师看见卡片在等他打开。
            st.DeckOpen = (hasDeck || SuiteRunning) && !SuppressCard;
            st.SuiteOnly = SuiteRunning && !hasDeck && !SuppressCard;
            st.SuiteName = SuiteRunning ? SuiteName : "";
            st.Current = currentSlide;
            st.SlideCount = count;
            lock (gate) { st.Status = status; }
            st.FileName = FileLabel(lastFilePath);

            var ctx = LessonContext;
            if (ctx != null)
            {
                try
                {
                    // 只读内存里的课表快照（SlideSyncService 每 2 秒刷新一次），不在这里读服务。
                    var tag = ctx();
                    if (tag != null) st.Context = tag.Context;
                }
                catch (Exception __ex) { AppLog.Catch("ppt", "SessionEngine.Push", __ex, LogLevel.Debug); }
            }

            // 只认“这份课件”的记录。以前查不到时会退回到 ledger.Newest()（全库最新一条），
            // 结果希沃那边退出授课、filePath 被清空之后，卡片上直接冒出上一份 WPS 课件的历史
            // （2026-10-18 用户报“历史变成以前翻过的测试课件”）。宁可不显示，也不张冠李戴。
            string histKey;
            bool recent;
            var r = PickRecord(out histKey, out recent);
            // 这一条就是卡片正在展示的记录，DoJump 直接用它 —— 显示什么就跳什么。
            displayed = r;
            displayedFinished = false;

            // 「还剩 N 页 · 约 M 分钟」（2026-10-24 功能1）。没在放映时一律不给值：那时候
            // Current / SlideCount 可能是上一节课的残留，或者窗口标题兜底猜出来的，
            // 算出来的会是"屏幕上并不存在的剩余页数"。
            PagePace.Remaining(isShowing, count, currentSlide, SecondsPerPage(),
                               out st.RemainingPages, out st.RemainingMinutes);
            if (r != null)
            {
                st.Previous = r.EndSlide > 0 ? r.EndSlide : r.StartSlide;
                // 2026-10-17 用户第 6 条澄清：课件停在最后一页收场 = 这份课件讲完了，下次打开不该再
                // 提示"上次停在第 N 页"（点了也是从头讲），所以干脆不给续讲页，只说一句已讲完。
                bool finished = st.Previous > 0 && r.SlideCount > 0 && st.Previous >= r.SlideCount;
                if (finished) st.Previous = 0;
                st.PreviousAgeDays = Age(r);
                if (string.IsNullOrEmpty(r.Fingerprint)) st.PreviousTrusted = true;
                else if (SeewoBridge.IsSeewoKey(r.FilePath)) st.PreviousTrusted = true;   // 希沃没有文件路径，谈不上指纹
                else st.PreviousTrusted = TrustedFingerprint(r);
                // 标题必须跟着这条记录走：recent 的时候 filePath 往往已经是另一套件的课件，
                // 否则会出现“标题写着 WPS 的课件、页码却是希沃的第 8 页”。
                if (recent || string.IsNullOrEmpty(st.FileName))
                {
                    st.FileName = FileLabel(r.FilePath);
                }
                // 任务 6：文件改过（指纹变了）时不再只说「可能偏移」——把旧版的每页文字和现在这版
                // 对一遍，真能对上就给出对齐后的页码；对不上就明说改得太多、别乱跳。
                if (!st.PreviousTrusted && st.Previous > 0)
                {
                    try
                    {
                        var remap = DeckRemap.RemapFor(ledger, r, histKey, st.Previous, ledger.Root);
                        if (remap != null)
                        {
                            if (remap.Usable && remap.NewSlide > 0) st.Previous = remap.NewSlide;
                            else if (remap.Kind == RemapKind.Replaced) st.Previous = 0;
                            if (!string.IsNullOrEmpty(remap.Note)) st.RemapNote = remap.Note;
                        }
                    }
                    catch (Exception ex) { ledger.Log("remap failed: " + ex.Message); }
                }
                st.Hint = st.PreviousTrusted
                    ? "记录于 " + ShortAge(st.PreviousAgeDays)
                    : (string.IsNullOrEmpty(st.RemapNote) ? "文件在那之后被改过，页码可能已偏移" : st.RemapNote);
                if (finished)
                {
                    // 讲完了：续讲页改成第 1 页，按钮文案「从头开始」（用户 2026-11-11 第 6 条）。
                    // 放在 remap 之后：finished 期间 Previous 先是 0，remap 不会去对齐一个已讲完的课件。
                    st.Previous = 1;
                    st.Finished = true;
                    displayedFinished = true;
                    st.Hint = "上次已讲到最后一页";
                }
                // 刚讲完的这份：明说一句，免得老师把它当成“别的套件里那份课件”。
                if (recent) st.Hint = "刚讲完 · " + (st.PreviousTrusted ? "点这里接着讲" : "文件改过，页码可能偏移");
            }
            else st.Hint = "还没有这堂课的记录";

            // 历史列表跟着“卡片正在讲的那份课件”走：有当前文件就用当前文件，没有就退回
            // 上面兜底用的最近一条记录。这样卡片标题显示的是哪份课件，历史就是哪份的。
            if (string.IsNullOrEmpty(histKey) && r != null) histKey = r.FilePath;
            st.HistoryTotal = ledger.Count(histKey);
            if (st.HistoryTotal > 0)
            {
                var recents = ledger.Recent(histKey, 6);
                for (int i = 0; i < recents.Count; i++)
                {
                    var hr = recents[i];
                    var labels = HistoryLine.Variants(hr.Weekday, hr.Period, hr.StartedAt,
                                                      hr.StartSlide, hr.EndSlide, DateTime.Now);
                    st.History.Add(new CardHistoryItem
                    {
                        // EndSlide 正是“下次接着讲的那一页”，历史跳转也应该落在那里。
                        // 文件也一起带上：以后单文件面板也可能点开旧污染键里的记录。
                        FilePath = CardFileList.Normalize(hr.FilePath),
                        Slide = hr.EndSlide,
                        Label = labels.Length > 0 ? labels[0] : "",
                        Labels = labels,
                        IsLatest = i == 0
                    });
                }
            }

            // 文件夹面板的完整列表：所有打开过的课件（归并同名/旧污染键），新的在前。
            // 放在这里一次算好，卡片和面板都只读这份快照（见 CardFileList 的线程说明）。
            // 传 MaxSnapshot 而不是 MaxFiles：面板每页只画 8 行，但快照得带够全部课件，
            // 否则第 9 份起根本不在快照里，分页翻到下一页也是空的。
            st.Files = CardFileList.Build(ledger, histKey, CardFileList.MaxSnapshot, 6);

            // 演示软件开着、课件还没打开：这时候台账里的"最近一条记录"跟眼前无关（那份课件还没被
            // 打开），所以标题写软件名、页码留空、也不给跳页行，只说一句在等什么（用户 2026-10-15）。
            // 例外：刚讲完两分钟内（recent）——那节课就是老师刚才在用的，不能因为课件关了就把
            // 它连带历史一起擦掉，否则卡片会瞬间变成“等待打开课件”（用户 2026-10-18 报的就是这个）。
            if (st.SuiteOnly && !recent)
            {
                st.FileName = SuiteName;
                st.Previous = 0;
                st.Context = "";
                st.Hint = "打开课件就能接着上次讲";
                // 课件还没打开时，台账里那份“最近记录”跟眼前无关，别拿它的历史冒充“本课件”。
                st.History.Clear();
                st.HistoryTotal = 0;
            }

            // 功能7（2026-10-24）：课前预备态。只有"眼前真的没有任何课件"时才顶替正常态：
            // DeckOpen / SuiteOnly / 正在放映任一为真，就说明老师已经自己打开了课件，预备态让位。
            // 数据全部来自服务线程算好的 ready 快照，这里不读台账 —— 卡片只吃这一份快照。
            var rd = ready;
            if (rd.On && !st.DeckOpen && !st.SuiteOnly && !isShowing)
            {
                st.ReadyOnly = true;
                st.ReadyFile = rd.FilePath;
                st.ReadySlide = rd.Slide;
                st.ReadyRemaining = rd.Remaining;
                // 标题就是文件名；页码/历史全部清掉，免得预备态一边写"上次停在第 N 页"、
                // 一边又把正常态的字段画一遍。SlideCount 给 0：这条快照里没有"共 N 页"。
                st.FileName = FileLabel(rd.FilePath);
                st.Current = 0;
                st.SlideCount = 0;
                st.Previous = 0;
                st.Hint = "";
                st.History.Clear();
                st.HistoryTotal = 0;
            }
            st.BlockedNotice = blockedNotice;
            if (blockedNotice.Length > 0) st.Hint = blockedNotice;
            return st;
        }
    }
}
