// 本文件移植自 ClassSlideSync（MIT License, Copyright (c) 2026 kkt446），原项目见 NOTICE.md。
using System;
using System.Collections.Generic;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    // 从 SessionEngine.cs 抽出的希沃白板桥接 + 会话生命周期（2026-12-11）。
    //
    // 希沃白板没有 COM，只有进程内的 MCP HTTP 服务。这里把它的状态翻译成和 COM 一样的
    // PptSnapshot，后面 BeginSession / Advance / EndSession / Push 全部复用 ——
    // 卡片和台账不需要知道数据是 COM 来的还是 HTTP 来的。
    //
    // ⚠️ TrySeewo 返回 true 表示"这一轮已经由希沃给出结论"，调用方不要再走 COM 的收尾逻辑。
    //    这个布尔是两条数据源不打架的唯一开关，别简化成 void。
    public sealed partial class SessionEngine
    {
        // ------------------------------------------------------------------ seewo

        /// <summary>
        /// 希沃白板没有 COM，只有进程内的 MCP HTTP 服务。这里把它的状态翻译成和 COM 一样的
        /// PptSnapshot，后面 BeginSession / Advance / EndSession / Push 全部复用，卡片和台账
        /// 不需要知道数据是 COM 来的还是 HTTP 来的。
        /// 返回 true 表示“这一轮已经由希沃给出了结论”，调用方不要再走 COM 的收尾逻辑。
        /// </summary>
        bool TrySeewo()
        {
            try
            {
                var s = seewo.GetState();
                if (s == null) return false;

                // 服务不可用（进程没开、端口没探到、请求超时）。如果当前这段本来就是希沃记的：
                //   - 进程真的没了 -> 当作停止放映，走 2 秒宽限期收尾；
                //   - 进程还在（MCP 临时抽风）-> 保持现状，别让 COM 分支把会话误收掉。
                if (!s.Found)
                {
                    if (!usingSeewo) return false;
                    if (!s.Running)
                    {
                        ProcessSeewoSnapshot(NewSeewoSnapshot(false, lastSeewoTitle, 0, slideCount, ""));
                        usingSeewo = false;
                    }
                    return true;
                }

                string title = (s.Title ?? "").Trim();
                if (title.Length == 0)
                {
                    // 希沃这边真的没有打开的课件（shells=[]）。绝不能退回 lastSeewoTitle：
                    // 老师关掉课件后，卡片会一直挂着上一份课件的名字和页码。
                    // 但只有当前卡片本来就是希沃的课件（或者会话是希沃起的）才清；
                    // 否则 COM 那边还开着一份编辑中的课件，不能被希沃的空白状态抢掉。
                    if (!usingSeewo && !SeewoBridge.IsSeewoKey(lastFilePath)) return false;
                    ProcessSeewoSnapshot(NewSeewoSnapshot(false, "", 0, 0, s.Diag));
                    usingSeewo = false;
                    return true;
                }
                lastSeewoTitle = title;

                if (s.Showing)
                {
                    if (showing && !usingSeewo)
                    {
                        // COM 那边正在放另一个课件，而希沃也开始放映了：希沃是老师此刻看的屏幕，
                        // 把 COM 那段先收掉，避免两条会话并行。
                        EndSession(lastSlide);
                        pendingEnd = null;
                    }
                    usingSeewo = true;
                    ProcessSeewoSnapshot(NewSeewoSnapshot(true, title, s.Current, s.SlideCount, s.Diag));
                    return true;
                }

                // 没在放映。纯希沃环境（没有 COM 桥）里，课件开着也应该让卡片显示
                // 课件名、总页数和上次停在哪一页——和 PPT/WPS 的编辑态一致。
                // COM 桥还在时不抢：那可能是 PowerPoint 编辑中的另一份课件。
                if (!usingSeewo)
                {
                    if (bridge != null) return false;
                    usingSeewo = true;
                }
                ProcessSeewoSnapshot(NewSeewoSnapshot(false, title, 0, s.SlideCount, s.Diag));
                return true;
            }
            catch (Exception ex)
            {
                LastSeewoError = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        PptSnapshot NewSeewoSnapshot(bool showingNow, string title, int current, int total, string? diag = null)
        {
            return new PptSnapshot
            {
                AppFound = true,
                AppKind = "希沃白板",
                ProgId = "EasiNote.McpServer",
                Showing = showingNow,
                FilePath = SeewoBridge.KeyFor(title),
                Current = current,
                SlideCount = total,
                Diag = diag ?? ""
            };
        }

        void ProcessSeewoSnapshot(PptSnapshot snap)
        {
            last = snap;
            // 诊断行只记变化，别每 250ms 往日志里灌一遍。
            string d = snap.Diag ?? "";
            if (d.Length > 0 && d != lastSeewoDiag)
            {
                lastSeewoDiag = d;
                ledger.Log("snapshot: " + snap + " | " + d);
            }
            if (!string.IsNullOrEmpty(snap.FilePath))
            {
                filePath = snap.FilePath;
                lastFilePath = snap.FilePath;
            }
            else if (!snap.Showing)
            {
                // 希沃把课件关了：路径必须清掉，否则卡片会一直挂着上一份课件的名字。
                filePath = "";
                lastFilePath = "";
            }
            if (snap.SlideCount > 0) slideCount = snap.SlideCount;
            // 和 COM 分支的 deckOpen=LooksLikePath(filePath) 对齐：只要识到课件名，
            // 就算这份课件"开着"（编辑态也要让卡片显示课件名和上次页码），而不是只有
            // 放映时才算。否则编辑态会掉进 SuiteOnly 分支，标题变成"希沃白板"。
            deckOpen = !string.IsNullOrEmpty(snap.FilePath);

            if (snap.Showing)
            {
                if (!showing) BeginSession(snap);
                else Advance(snap);
                pendingEnd = null;
                Push(true, snap.Current, snap.SlideCount);
            }
            else
            {
                if (showing)
                {
                    // 和 COM 分支一样给 2 秒宽限：希沃从放映退回编辑时，MCP 可能短暂报“没在放映”，
                    // 立刻收尾会把最后翻的那一页丢掉。
                    if (!pendingEnd.HasValue) { pendingEnd = DateTime.UtcNow; pendingEndSlide = lastSlide; }
                    else if ((DateTime.UtcNow - pendingEnd.Value).TotalSeconds >= 2)
                    {
                        EndSession(pendingEndSlide);
                        pendingEnd = null;
                        usingSeewo = false;
                    }
                }
                else
                {
                    usingSeewo = false;
                }
                Push(false, 0, snap.SlideCount > 0 ? snap.SlideCount : slideCount);
            }
        }

        // ------------------------------------------------------------------ sessions

        void BeginSession(PptSnapshot snap)
        {
            showing = true;
            startAt = DateTime.Now;   // 本地时间：老师看台账时要对得上墙上钟，不能写 UTC
            startSlide = snap.Current > 0 ? snap.Current : 1;
            highest = startSlide;
            lastSlide = startSlide;

            // Fingerprinting reads up to 128 KB; once per lesson, off the hot path.
            currentFp = Ledger.Fingerprint(filePath);

            // 任务 6：课件一旦被编辑，旧版的每页文字就再也读不出来了，页码对齐只能靠历史记录猜。
            // 所以每次开课都把这一版的分页文字留个底（按指纹存，见 DeckRemap.deckpages.json）。
            if (currentFp.Length > 0)
            {
                try { DeckRemap.Remember(ledger.Root, filePath); }
                catch (Exception ex) { ledger.Log("decksnapshot failed: " + ex.Message); }
            }

            // 2026-10-24 第二轮 F3：课件改名/挪目录后键变了，但内容没变（指纹相同）。以前这里
            // 直接另起一条，同一份课件在台账里出现两条"各自为战"的记录，卡片也不再提示
            // "上次停在第 5 页"。当前键在台账里查不到时，先用内容指纹认领旧桶，把历史迁过来。
            // 注意：Fingerprint 变了（课件被真的编辑过）就不认领，页码本来也不该继承。
            if (currentFp.Length > 0 && ledger.Last(filePath) == null)
            {
                var old = ledger.FindByFingerprint(filePath);
                if (old != null && !string.IsNullOrEmpty(old.FilePath) && !SameBucket(old.FilePath, filePath))
                {
                    try
                    {
                        string oldPath = old.FilePath;
                        int oldEnd = old.EndSlide;
                        if (ledger.Adopt(oldPath, filePath))
                        {
                            ledger.Save();
                            ledger.Log("renamed deck adopted: " + FileLabel(oldPath) + " -> " + FileLabel(filePath)
                                + " (was at page " + oldEnd + ")");
                        }
                    }
                    catch (Exception ex) { ledger.Log("adopt failed: " + ex.Message); }
                }
            }

            current = new SessionRecord
            {
                FilePath = filePath,
                StartedAt = startAt.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                StartSlide = startSlide,
                EndSlide = startSlide,
                SlideCount = snap.SlideCount
            };

            var ctx = LessonContext;
            if (ctx != null)
            {
                try
                {
                    var tag = ctx();
                    if (tag != null)
                    {
                        // 空串也照抄：老记录里 Subject 是 ""，新记录里"课间/没课表"也是 ""，
                        // 两者在台账里等价，渲染时都退回日期格式。
                        current.Subject = tag.Subject;
                        current.LessonName = tag.LessonName;
                        // 2026-10-24 功能3：周几 + 第几节，历史行靠它们定位到某一节课。
                        current.Weekday = tag.Weekday;
                        current.Period = tag.Period;
                        current.PeriodName = tag.PeriodName;
                    }
                }
                catch (Exception __ex) { AppLog.Catch("ppt", "SessionEngine.Seewo", __ex, LogLevel.Debug); }
            }

            // 指纹在方法开头就算好了（认领改名旧记录要用），这里不再重复读文件。
            // 2026-10-25 功能1/2：本场放映的每页停留从这里起算（起点就是台账的 startAt，
            // 两份数据不用两套时钟）；实测速度的样本也一并清零，免得上一场的翻页数漏进来。
            // subject 用刚记下的 current.Subject —— dwell.json 的科目聚合就取这个值。
            if (tracker == null) tracker = new PageDwellTracker();
            tracker.Begin(current.FilePath, current.Subject, startSlide, startAt);
            sessionSample = SessionSample.Empty;

            // 任务 10：课件被移动/改名/另存成新版后指纹变了，按指纹认领不上旧记录。
            // 退一步按「内容像 + 名字像」去本课科目文件夹和这份课件的原目录里找，
            // 找得到就把整桶历史迁到新路径（找不到就什么都不动，卡片照常显示"还没记录"）。
            if (ledger.Last(filePath) == null)
            {
                try
                {
                    var moved = DeckRemap.Relink(ledger, filePath,
                        new[] { settings.FindSubjectFolder(current.Subject) });
                    if (moved.Found && !SameBucket(moved.Path, filePath))
                    {
                        ledger.Log("relinked deck: " + FileLabel(filePath) + " <- " + FileLabel(moved.Path));
                    }
                }
                catch (Exception ex) { ledger.Log("relink failed: " + ex.Message); }
            }

            ledger.Log("show started: file=" + filePath + " start=" + startSlide + "/" + snap.SlideCount
                + (string.IsNullOrEmpty(current.Subject) ? "" : " subject=" + current.Subject)
                + (current.Period > 0 ? " period=" + current.Period : ""));
        }

        void Advance(PptSnapshot snap)
        {
            // 一拍之内换了课件：WPS 里关掉 A 直接双击 B，Step 仍然走 Advance。若不在这里分界，
            // B 的页码会被写进 A 的记录 —— A 变成 B 的页，B 一条都没有（同一份也就算了，
            // 两份不同的课件这么串，第二天谁的“上次停在第几页”都是错的）。
            if (current != null
                && !string.IsNullOrEmpty(snap.FilePath)
                && PptBridge.LooksLikePath(snap.FilePath)
                && !string.IsNullOrEmpty(current.FilePath)
                && !SameBucket(snap.FilePath, current.FilePath))
            {
                EndSession(lastSlide);   // 先把上一份收尾（EndSlide 取 max，见下）
                BeginSession(snap);
                return;
            }

            if (current == null) return;
            if (snap.Current > highest) highest = snap.Current;
            // 记“翻到过的最远页”，不是“关掉时停在哪一页”：老师上完课常把课件翻回第 1 页再关，
            // 那一页不是下次要接着讲的地方。EndSlide 的语义就是这份课件讲到哪儿了。
            if (snap.Current > 0) { lastSlide = snap.Current; current.EndSlide = highest; }

            // 2026-10-25 功能1/2：同一拍里取一次时钟，页面停留和会话时长用同一个 now，
            // 免得两份数据差出几毫秒（测试里更难对齐）。
            var now = DateTime.Now;
            // 功能1：页面真的换了才结算上一页。同一页的重复快照（每 250ms 一次）不算翻页、
            // 也不重置计时 —— 否则老师停在一页上看十分钟会被记成 4 秒一次 × 150 次。
            if (tracker != null && snap.Current > 0) tracker.Enter(snap.Current, now);
            // 功能2：每翻一页刷新一次实测速度，卡片上的「约 M 分钟」下一拍就跟着变。
            UpdateSessionSample(now);

            if (snap.SlideCount > 0)
            {
                current.SlideCount = snap.SlideCount;
                slideCount = snap.SlideCount;
            }
            // Keep the on-disk copy honest even if the plugin is killed mid-lesson.
            current.EndedAt = now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            current.Seconds = (int)(now - startAt).TotalSeconds;
            // 指纹也要一起写：这条中途落盘的记录很可能就是这堂课的最后一条（课件关得太快、
            // 或者插件被强杀），少了指纹下次会判成"文件在那之后被改过"。
            current.Fingerprint = currentFp;
            if (settings.RecordLedger && current.Seconds >= settings.MinSessionSeconds) Commit(current);
        }

        void EndSession(int endSlide)
        {
            showing = false;
            if (current == null) return;
            var now = DateTime.Now;
            if (endSlide <= 0) endSlide = lastSlide;
            if (endSlide <= 0) endSlide = current.StartSlide;   // 都拿不到时至少别写成 0（用户第 6 条）
            // EndSlide 一律取“翻到过的最远页”：关课件前翻回第 1 页不该把这堂课讲到哪儿抹掉。
            int end = Math.Max(highest, endSlide);
            current.EndSlide = end > 0 ? end : 1;
            current.EndedAt = now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            current.Seconds = (int)(now - startAt).TotalSeconds;
            current.Fingerprint = currentFp;
            if (current.Seconds >= settings.MinSessionSeconds)
            {
                if (settings.RecordLedger)
                {
                    Commit(current);
                    // 2026-10-25 功能1：这一场的「每页停留」跟着台账这条记录一起落盘。
                    // 挂在 RecordLedger/最短时长这两个条件里面不是偷懒：台账都不记的会话
                    // （打开一下就关、不到 MinSessionSeconds）写进去，只会把「这一页平均停
                    // 多久」拉成一堆 3 秒的噪音，和台账"太短不算一节课"的规矩也自相矛盾。
                    FlushDwell(current, now);
                }
                ledger.Log("session recorded: " + FileLabel(current.FilePath) +
                    " pages " + current.StartSlide + "->" + current.EndSlide +
                    " (max " + highest + ")" +
                    " for " + current.Seconds + "s");
            }
            else ledger.Log("session ignored (only " + current.Seconds + "s)");

            // 2026-10-25 功能1/2：会话到这里就结束了。累加器收掉，实测速度的样本也清空 ——
            // 那个数字只代表"这一场"，下一场从零攒起；卡片下一拍回退历史均值。
            tracker = null;
            sessionSample = SessionSample.Empty;

            // 记住“刚刚讲完的是哪一节”。希沃退出授课后课件常常立刻被关掉，而 WPS 那边
            // 可能还开着一份上次留下的旧课件；没有这条信息，卡片下一拍就会换成那份的记录，
            // 老师刚在希沃操作完、回头点卡片就跳到了别的课件上（2026-10-18 实测）。
            recentEnded = current;
            recentEndedAt = DateTime.Now;
            current = null;
        }

        void Commit(SessionRecord r)
        {
            var same = ledger.Last(r.FilePath);
            // 2026-10-18 用户实测：课件只是被打开了一下（还没进全屏放映），
            // 也会走一次"开始/结束"，于是一条「第 1 页、几秒钟」的记录把上一堂课
            // 「停在第 9 页」的历史顶掉了。
            // 判据不能挂时长：希沃在编辑态里开着课件一放就是几分钟（日志里那次 81 秒），
            // 照样把 9 盖成 2。所以只要一页都没翻就不写；只有该文件还没有任何记录时
            // （第一次见面）才记，因为那一下确实是有意义的信息。
            // 2026-10-24 第二轮 F4：这条判定必须排在"同一 StartedAt 就地更新"之前。
            // StartedAt 只有秒精度，上一堂课刚结束、一秒内又打开一次时，两条不同会话的
            // StartedAt 会相同，旧顺序会把「上次停在第 5 页」就地改写成「第 3 页」且条数不变。
            bool noise = r.EndSlide == r.StartSlide && same != null;
            if (noise)
            {
                ledger.Log("session ignored (no page advance, " + r.Seconds + "s): " + FileLabel(r.FilePath));
                return;
            }

            // 就地更新只对"同一场放映自己"成立：Advance/EndSession 每隔几拍就把同一个
            // current 对象再 Commit 一次，而第一次提交 Add 进台账的就是**这个对象**，
            // 所以 last 取回来必定是同一个引用。
            // 光看 StartedAt（只有秒精度）不够：上一堂课刚结束、一秒内又打开一次时，
            // 两场不同会话的 StartedAt 完全相同，旧写法会把上一堂课那条记录就地改写 ——
            // 条数不变（老师以为这节课只讲了一次）、页码变成后一场的（"上次停在第 9 页"
            // 变成"第 3 页"）、而它自己的记录就此消失。改成引用相等后，撞在同一秒的两场
            // 会话各自留一条，先后顺序由 Ledger.Recent 用下标兜住。
            if (same != null && ReferenceEquals(same, r))
            {
                same.EndSlide = r.EndSlide;
                same.EndedAt = r.EndedAt;
                same.Seconds = r.Seconds;
                same.SlideCount = r.SlideCount;
                same.Fingerprint = r.Fingerprint;
            }
            else
            {
                ledger.Add(r);
            }
            ledger.Save();
        }

        /// <summary>
        /// 把这一场攒下的「每页停留」并进 dwell.json 并落盘（2026-10-25 功能1）。
        ///
        /// 最后一页的结算也在这里做（tracker.Settle）：老师停在第 12 页讲了 10 分钟然后关掉
        /// 课件，EndSession 拿到的 endSlide 只是页码，停留时长只有累加器自己知道。
        /// 整段包 try/catch：每页停留是锦上添花的数据，写坏了也只是少一份统计，
        /// 绝不能影响台账落盘、更不能把引擎循环带崩。
        /// </summary>
        void FlushDwell(SessionRecord r, DateTime now)
        {
            var t = tracker;
            if (t == null || r == null) return;
            try
            {
                t.Settle(now);
                var pages = t.Pages;
                if (pages.Count == 0) return;   // 一页都没停住（例如全程只给第 0 页的脏快照），不写空壳
                dwell.AddSession(r.FilePath, r.Subject, FileLabel(r.FilePath), pages, t.PageVisits, now);
                dwell.Save();
                if (dwell.LastError.Length > 0)
                    ledger.Log("dwell save failed: " + dwell.LastError);
                else
                    ledger.Log("dwell recorded: " + FileLabel(r.FilePath) + " " + pages.Count + " pages "
                        + t.TotalSeconds + "s");
            }
            catch (Exception ex)
            {
                ledger.Log("dwell flush failed: " + ex.GetType().Name + " " + ex.Message);
            }
        }

        /// <summary>
        /// 刷新「本次课实测速度」快照（2026-10-25 功能2）：已翻页数 ÷ 已用时长。
        ///
        /// 分子用 tracker.Turns（页面真的变了几次），不用页号差：老师从第 2 页直接跳到第 30 页
        /// 只算翻了一次，用页号差会把每页耗时算成两秒，卡片立刻变成「约 1 分钟」。
        /// 样本不足时 Sample 是 -1，SecondsPerPage 会回退历史均值 —— 回退的判断（&lt;3 页或
        /// &lt;60 秒）收在 PagePace 里，这里只负责喂当前读数。
        /// </summary>
        void UpdateSessionSample(DateTime now)
        {
            double elapsed = (now - startAt).TotalSeconds;
            if (elapsed < 0) elapsed = 0;   // 系统校时把时钟往回拨：不能给出负时长
            int turns = tracker == null ? 0 : tracker.Turns;
            sessionSample = new SessionSample
            {
                Turns = turns,
                Seconds = elapsed,
                Sample = PagePace.SessionSecondsPerPage(turns, elapsed)
            };
        }

    }
}
