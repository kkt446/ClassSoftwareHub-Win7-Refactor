using System;
using System.Collections.Generic;
using System.Threading;

namespace ClassSoftwareHub.Desktop.SlideSync;

/// <summary>
/// SessionEngine 的**外部动作入口**：跳页请求、预备态与「打开并接着讲」请求、状态行设置。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class SessionEngine
{
        // ------------------------------------------------------------------ actions

        /// <summary>
        /// Ask for a jump to where the last lesson stopped. Called from the card's UI thread, so it
        /// only raises a flag -- the COM work happens on the worker thread in <see cref="Step"/>.
        /// </summary>
        public void RequestJump()
        {
            // 普通跳页没有显式目标：先清掉上一次历史行留下的页码和文件，DoJump 才会用台账里的结束页。
            Interlocked.Exchange(ref jumpTarget, 0);
            Interlocked.Exchange(ref jumpFile, null);
            Interlocked.Exchange(ref jumpPending, 1);
            SetStatus("正在跳转…");
        }

        /// <summary>
        /// 跳到这份课件历史上某一页。和 <see cref="RequestJump"/> 一样只在 UI 线程抬标志，
        /// 真正的 COM / MCP 调用仍由工作线程在 <see cref="Step"/> 里执行。
        /// </summary>
        public void RequestJumpTo(int slide)
        {
            RequestJumpTo(null, slide);
        }

        /// <summary>
        /// 跳到「某份文件」的某一页（卡片文件夹面板里的跨文件历史）。
        /// 保留 <see cref="RequestJumpTo(int)"/> 的旧行为：filePath 为空 = 用卡片此刻展示的那份。
        /// </summary>
        public void RequestJumpTo(string? filePath, int slide)
        {
            string file = CardFileList.Normalize(filePath);
            // 旧重载允许传 0（表示“用台账里的结束页”）；但跨文件跳页如果没有页码就没有意义，
            // 这里不能悄悄去跳那份文件的最后记录，否则等于替老师选了一页。
            if (slide <= 0 && file.Length > 0) return;
            Interlocked.Exchange(ref jumpFile, file);
            Interlocked.Exchange(ref jumpTarget, slide);
            Interlocked.Exchange(ref jumpPending, 1);
            SetStatus("正在跳转…");
        }

        /// <summary>预备态的一份不可变快照（见 <see cref="ready"/>）。</summary>
        sealed class ReadySnapshot
        {
            public static readonly ReadySnapshot None = new ReadySnapshot();
            public bool On;
            public string FilePath = "";
            public int Slide;
            public int Remaining;
        }

        /// <summary>
        /// 功能7（2026-10-24）：换入「这一科上次那份没讲完」的快照。由服务线程在每次课表 tick 里
        /// 调；传空（页数 &lt;= 0 或路径为空）= 离开预备窗口，卡片回到正常态。
        /// </summary>
        public void SetReady(string filePath, int slide, int remaining)
        {
            bool on = settings.ReadyCardEnabled && slide > 0 && !string.IsNullOrWhiteSpace(filePath);
            int rem = Math.Max(0, remaining);
            var cur = ready;
            if (cur.On == on
                && string.Equals(cur.FilePath, on ? filePath : "", StringComparison.OrdinalIgnoreCase)
                && cur.Slide == (on ? slide : 0)
                && cur.Remaining == (on ? rem : 0)) return;

            ready = on
                ? new ReadySnapshot { On = true, FilePath = filePath, Slide = slide, Remaining = rem }
                : ReadySnapshot.None;
            // 立刻推一次：预备态要在打铃前两分钟就出现，不能等到下一次翻页/下一次 tick 才刷新。
            Push(showing, last == null ? 0 : last.Current, slideCount);
        }

        public void ClearReady()
        {
            SetReady("", 0, 0);
        }

        /// <summary>
        /// 功能8（2026-10-24）：卡片上点了「打开并接着讲」。先记下"等这份课件出现就跳到第 N 页"，
        /// 真正的跳页交给工作线程：外部的进程刚被拉起来，这一刻 COM 桥可能还没连上。
        /// </summary>
        public void RequestJumpOnOpen(string filePath, int slide)
        {
            string file = CardFileList.Normalize(filePath);
            if (file.Length == 0 || slide <= 0) return;
            Interlocked.Exchange(ref openJumpFile, file);
            Interlocked.Exchange(ref openJumpSlide, slide);
            openJumpUntil = DateTime.UtcNow.AddSeconds(90);
            ledger.Log("open-request: " + file + " -> " + slide);
        }

        /// <summary>
        /// 每轮 <see cref="Step"/> 在拿到 Bridge 的 FilePath 之后调：同一份课件第一次被认出来时
        /// 把「打开并接着讲」兑现成一次跳页。用 SameBucket 比较而不是字符串相等：COM / 标题兜底
        /// 给出的路径大小写、短路径、相对路径都可能不同，但台账键是同一个。
        /// </summary>
        void TryJumpPendingOpen()
        {
            string? want = Interlocked.CompareExchange(ref openJumpFile, null, null);
            if (want == null) return;
            if (DateTime.UtcNow > openJumpUntil)
            {
                // 90 秒都没等到这份课件（老师点了按钮又去干别的了）：请求作废，
                // 免得下一节课打开同一份课件时莫名其妙跳页。
                Interlocked.Exchange(ref openJumpFile, null);
                return;
            }
            string cur = filePath;
            if (cur.Length == 0 || !SameBucket(cur, want)) return;

            int slide = Interlocked.Exchange(ref openJumpSlide, 0);
            if (Interlocked.Exchange(ref openJumpFile, null) == null) return;   // 被别的线程先取走了
            openJumpUntil = DateTime.MinValue;
            if (slide <= 0) return;
            ledger.Log("open-request matched: " + cur + " -> " + slide);
            RequestJumpTo(cur, slide);
        }

        /// <summary>
        /// 卡片“正在讲的那份课件”用哪个键查台账。<see cref="BuildState"/> 和 <see cref="DoJump"/>
        /// 必须共用这一个：两边各算一遍就是多套件并存时错位的根源。
        /// </summary>
        string CurrentKey()
        {
            return filePath.Length > 0 ? filePath : lastFilePath;
        }

        static bool SameBucket(string a, string b)
        {
            string ka = Ledger.Key(a), kb = Ledger.Key(b);
            return ka.Length > 0 && ka == kb;
        }

        /// <summary>
        /// 卡片此刻该展示的台账记录 —— 同时也是跳页要用的那条记录。
        /// 显示和动作必须来自同一次计算：以前 BuildState 用 filePath 查一次、DoJump 执行时
        /// 又重查一次（还多一个 ledger.Newest() 兜底），于是出现“卡片显示希沃第 8 页，
        /// 点下去跳了 WPS 第 6 页”（2026-10-18 用户实测）。
        /// </summary>
        SessionRecord? PickRecord(out string histKey, out bool recent)
        {
            recent = false;
            histKey = CurrentKey();
            string curKey = histKey;   // 眼前这份课件的键（改名后 histKey 可能会挪到旧桶上）
            var r = histKey.Length > 0 ? ledger.Last(histKey) : null;
            if (r == null && histKey.Length > 0)
            {
                // COM 给的 FullName 可能只是同一份课件的另一种写法（相对路径 / 另一份同名副本），
                // 精确查会扑空：卡片既没有“上次停在第几页”，也没有历史入口（实测台账里明明有
                // 7 条，卡片高度却一直停在“无历史”的尺寸，用户报“看不到历史入口”）。
                // 同名即同一份课件，比“什么都不显示”更接近事实，也不至于张冠李戴到别的课件。
                var byName = ledger.FindByName(FileLabel(histKey));
                if (byName != null) { r = byName; histKey = byName.FilePath; }
                else
                {
                    // 改名或换目录后文件名对不上，但文件内容没变：按指纹认回来，
                    // histKey 留在原来的桶里，历史记录照旧看得见。
                    var byFp = ledger.FindByFingerprint(curKey);
                    if (byFp != null) { r = byFp; histKey = byFp.FilePath; }
                }
            }
            // 记录指向的那份文件已经不在了（改名/移动），而眼前这份确实存在：把记录认到眼前的路径上。
            // 不做这一步，卡片会得出“文件在那之后被改过”的结论，点跳转还会去打开一个不存在的文件。
            r = Retarget(r, curKey);

            // 最近活动优先：两分钟内刚结束的那节课压过其他套件留下的旧会话。
            // 没有这一条，希沃一退出授课（课件随即关掉）、WPS 里还开着旧课件时，卡片会立刻
            // 换成 WPS 的记录 —— 老师眼里“这张卡刚才还是希沃的第 8 页”。
            // 但**正在放映**时不抢：老师已经在新课件上讲起来了，卡片必须跟着眼前这块屏幕，
            // 不能被两分钟前那节课的页码顶掉（那样最先看到的是别人的页）。
            if (!showing
                && recentEnded != null
                && (DateTime.Now - recentEndedAt).TotalSeconds <= RecentSessionSeconds
                && !SameBucket(histKey, recentEnded.FilePath)
                && !DeckWindowOnScreen())
            {
                recent = true;
                histKey = recentEnded.FilePath;
                return recentEnded;
            }
            return r;
        }

        /// <summary>
        /// 桌面上是否还有打开着的课件窗口（只读窗口标题，不碰 COM）。
        ///
        /// bug 5（2026-11-11 用户第 5 条）：眼前这份课件没进过缓存时，不能拿「刚讲完的另一份」
        /// 的页码冒充它 —— 否则未缓存课件也会显示一个页码且可跳转（张冠李戴）。只有桌面上确实
        /// 没有课件窗口时，才允许用最近结束的那节课兜底（希沃退出授课、屏幕已空的那种情形）。
        /// 只在 PickRecord 真要启用 recent 兜底时才调用（短路在前），不会每拍都枚举窗口。
        /// </summary>
        static bool DeckWindowOnScreen()
        {
            try { return PptBridge.SuiteFrameDocuments().Length > 0; }
            catch { return false; }
        }

        /// <summary>
        /// 台账记录里的文件已经不在了（改名/移动），眼前这份却存在：返回一份指向眼前路径的副本。
        /// 原记录不动 —— 历史里那条仍然属于它自己的文件，只是“这次要跳的那份”换成了眼前的。
        /// </summary>
        static SessionRecord? Retarget(SessionRecord? r, string path)
        {
            if (r == null || string.IsNullOrEmpty(path)) return r;
            if (string.Equals(r.FilePath, path, StringComparison.OrdinalIgnoreCase)) return r;
            // 只在“两边都是磁盘路径”时换路径：希沃的记录是伪键，绝不能认到眼前这份 WPS 课件上。
            if (!PptBridge.LooksLikePath(r.FilePath) || !PptBridge.LooksLikePath(path)) return r;
            if (File.Exists(r.FilePath) || !File.Exists(path)) return r;
            return new SessionRecord
            {
                FilePath = path,
                StartedAt = r.StartedAt,
                EndedAt = r.EndedAt,
                StartSlide = r.StartSlide,
                EndSlide = r.EndSlide,
                SlideCount = r.SlideCount,
                Fingerprint = r.Fingerprint,
                Seconds = r.Seconds,
                Subject = r.Subject,
                LessonName = r.LessonName,
                Weekday = r.Weekday,
                Period = r.Period,
                PeriodName = r.PeriodName,
            };
        }

        void DoJump()
        {
            // 历史面板点的行不一定是“最后一次停下”的页，所以先把显式目标取出来。
            int explicitSlide = Interlocked.Exchange(ref jumpTarget, 0);
            // 文件夹面板里的历史可能是另一份课件的：文件也必须按点击那一刻带过来，
            // 不能等到工作线程执行时再按 CurrentKey() 查一遍（那时可能已经换了课件）。
            string explicitFile = CardFileList.Normalize(Interlocked.Exchange(ref jumpFile, null));
            // 优先用卡片上正在显示的那条记录：从点击到工作线程执行之间，换套件、关课件都可能
            // 让 filePath 变成另一份课件，重查一次就会跳到别的记录上（2026-10-18 实测：
            // 14:26:26 记录落到希沃的 1->8，14:26:29 希沃里课件关了，14:26:32 点跳转却跳了
            // WPS 的第 6 页）。查不到时才重新算一遍，也不再退到 ledger.Newest()（全库最新一条
            // 往往是另一台引擎的旧课件）。
            string histKey;
            bool recent;
            var r = displayed;
            if (r == null) r = PickRecord(out histKey, out recent);
            // 显式文件优先；没有就退回旧逻辑：用卡片展示的那条记录里的文件。
            string jumpPath = explicitFile;
            if (jumpPath.Length == 0 && r != null) jumpPath = CardFileList.Normalize(r.FilePath);
            if (jumpPath.Length == 0)
            {
                SetStatus("还没有这堂课的记录");
                ledger.Log("jump ignored: no record for " + FileLabel(CurrentKey()));
                return;
            }
            int target = explicitSlide > 0 ? explicitSlide : (r != null ? r.EndSlide : 0);
            // 已讲完的课件：卡片按钮是「从头开始」，跳转目标就是第 1 页，而不是旧的最后一次页码。
            if (explicitSlide <= 0 && displayedFinished) target = 1;
            if (target <= 0)
            {
                SetStatus("这条记录没有页码");
                ledger.Log("jump ignored: no slide for " + FileLabel(jumpPath));
                return;
            }

            // 希沃台账的键是「希沃:课件名」，不是磁盘路径：既不能 GetFileName，也不能
            // PptBridge.Launch（那会拿这个假路径去起 PowerPoint）。走 MCP 的 goto_slide。
            // 旧版污染键（c:\…\希沃:xxx）在 CardFileList.Normalize 里已经还原，这里只认干净的。
            if (SeewoBridge.IsSeewoKey(jumpPath))
            {
                SetStatus("正在跳转…");
                string seewoErr = seewo.GotoSlide(target);
                SetStatus(seewoErr.Length == 0 ? "已跳到第 " + target + " 页" : seewoErr);
                ledger.Log("jump -> " + target + " (seewo): " + (seewoErr.Length == 0 ? "ok" : seewoErr));
                return;
            }

            var b = bridge;
            // 2026-11-15 用户实测「点接着讲不跳转」：WPS 结束放映后自动化服务会退出登记
            // （wpp.exe 没了、ROT 清空），手里这个 COM 指针就成了"死壳"——Snapshot 安静地
            // 报 0/0、DeckScore=0，但旧代码照样拿它去 JumpToSlide，OpenDeck 只能报
            // “拿不到 Presentations 集合”。判据与空闲校验同一把尺子：0 = 连 Name /
            // Presentations 都问不出来。丢掉死壳，让下面的兜底按"老师正在用的套件"重来。
            if (b != null && b.DeckScore == 0)
            {
                ledger.Log("jump: bridge is dead (score=0) -- dropping it");
                DropBridge();
                b = null;
            }
            if (b == null)
            {
                // 刚打开/刚重开的 WPS 要几秒才登记自动化（2026-11-15 实测：8 秒内就点会落空）。
                // 先给它 2 秒，避免"先拉起第二个实例"这种更吵的兜底。
                SetStatus("正在连接演示软件…");
                for (int i = 0; i < 4 && b == null; i++)
                {
                    if (i > 0) System.Threading.Thread.Sleep(500);
                    b = PptBridge.Connect();
                }
                if (b == null)
                {
                    // 老师点了“从第 N 页开始放映”，这时候连 PowerPoint 一起拉起来才是他要的。
                    SetStatus("正在打开演示软件…");
                    b = PptBridge.Launch(jumpPath);
                }
                if (b == null) { SetStatus("打不开演示软件"); return; }
                bridge = b;   // 让后面的轮询也用上这个实例
                ledger.Log("jump: attached " + b.Label + " via " + b.ProgId
                           + " [mode=" + b.AttachMode + "] for " + jumpPath);
            }

            bool wasShowing = last != null && last.Showing;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var err = b.JumpToSlide(target, settings.JumpResetsAnimation, jumpPath);
            // 指针在跳页途中烂掉（WPS 结束放映时偶发）：不再让老师点第二下，换一次重跳。
            if (err.Length > 0 && b.DeckScore == 0)
            {
                DropBridge();
                SetStatus("正在重新连接演示软件…");
                b = PptBridge.Launch(jumpPath);
                if (b != null)
                {
                    bridge = b;
                    err = b.JumpToSlide(target, settings.JumpResetsAnimation, jumpPath);
                }
            }
            sw.Stop();
            SetStatus(err.Length == 0
                ? (wasShowing ? "已跳到第 " + target + " 页" : "已从第 " + target + " 页开始放映")
                : err);
            ledger.Log("jump -> " + target + " : " + (err.Length == 0 ? "ok" : err)
                + " (" + sw.ElapsedMilliseconds + " ms"
                + (b == null || string.IsNullOrEmpty(b.LastViewRoute) ? "" : ", view=" + b.LastViewRoute) + ")");
        }

        /// <summary>Clear the one-off status line shown on the card.</summary>
        public void ClearStatus() { SetStatus(""); }

        void SetStatus(string s)
        {
            lock (gate) { status = s; }
            lastPushHash = -1;   // force the next push to go out even if the page did not move
            Push(showing, last == null ? 0 : last.Current, slideCount);
        }
}
