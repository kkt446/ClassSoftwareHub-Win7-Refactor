// 本文件移植自 ClassSlideSync（MIT License, Copyright (c) 2026 kkt446），原项目见 NOTICE.md。
using System;
using System.Collections.Generic;
using System.Threading;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    /// <summary>One row in the card's history panel: where a lesson stopped, and when.</summary>
    public sealed class CardHistoryItem
    {
        public string FilePath = "";  // 这条记录属于哪份文件（跨文件历史跳页必须认它，不能只认页码）
        public int Slide;             // 点这行要跳到的页码（那条记录停下的地方）
        public string Label = "";     // 整行文字；== 不含文件路径，卡片上放不下也没必要
        /// <summary>
        /// 同一行的几种写法，从最全到最省（见 <see cref="HistoryLine.Variants"/>）。
        /// 卡片两百多像素宽，"周三 第 3 节 · 15:20 · 第 5 → 8 页"常常放不下，
        /// 绘制时挑第一个塞得进的，先砍秒级细节、绝不动节次和页码。
        /// Label 永远是这里的第一项，取不到 Variants 时绘制代码只用 Label。
        /// </summary>
        public string[] Labels = new string[0];
        public bool IsLatest;         // 最近一条，用强调色标出来
    }

    /// <summary>Everything the card needs to draw itself, as one immutable value.</summary>
    public sealed class CardState
    {
        public bool Showing;             // a slideshow is on screen right now
        public int Current;              // current slide (0 when unknown)
        public int SlideCount;           // total slides (0 when unknown)
        public int Previous;             // where the last lesson stopped (0 when unknown)
        /// <summary>
        /// 上次已讲到最后一页（2026-11-11 用户第 6 条）：这份课件讲完了，再打开不该续旧页，
        /// 而是「从头开始」。此时 <see cref="Previous"/> 被置成 1（跳转目标），卡片按钮文案换成「从头开始」。
        /// </summary>
        public bool Finished;
        public double PreviousAgeDays = -1;
        public bool PreviousTrusted = true;   // false => the deck was edited since the record
        public string FileName = "";
        public string Hint = "";
        public string Context = "";      // subject / lesson name, when ClassIsland knows them
        public string Status = "";       // the last one-off message (e.g. jump result)

        /// <summary>
        /// 任务 6：课件改过、页码和旧版对不齐时，这里放「已按内容对齐到第 N 页」或
        /// 「课件改得太多，页码对不上了」这类说明；空串表示没有可说的，退回通用提示。
        /// </summary>
        public string RemapNote = "";

        /// <summary>
        /// 「还剩 N 页 · 约 M 分钟」（2026-10-24 功能1）：0 表示这一段不该出现在卡片上。
        /// 只有放映中、总页数已知、当前页后面还有页时才有值 —— 算法和边界都在 <see cref="PagePace"/> 里，
        /// 这里只放算好的结果，卡片拿到什么画什么。
        /// </summary>
        public int RemainingPages;
        public int RemainingMinutes;

        /// <summary>这份课件的总记录数；历史入口上的 N 用它，而不是截断后的 History.Count。</summary>
        public int HistoryTotal;

        /// <summary>最近几条记录，新的在前。最多 6 条，卡片面板不做滚动。</summary>
        public List<CardHistoryItem> History = new List<CardHistoryItem>();

        /// <summary>
        /// 台账里所有打开过的课件（归并后），卡片右下角文件夹面板用。和 History 一样是
        /// 引擎线程算好的快照，卡片只读；最多 8 份，新的在前。
        /// </summary>
        public List<CardFileItem> Files = new List<CardFileItem>();

        /// <summary>
        /// true 只表示"演示软件此刻真的打开着某份课件"。不能用 FileName 判断：没有课件时
        /// FileName 会退回台账里最近一条记录的名字，卡片会因此以为自己有课件而一直露在屏幕上。
        /// </summary>
        public bool DeckOpen;

        /// <summary>
        /// 演示软件已经打开了、但还没打开课件（用户 2026-10-15 要求："只要 WPS 演示/PowerPoint
        /// 开着就把小窗露出来，关了就隐藏"）。这时候卡片没有页码可讲，显示"等待打开课件"，
        /// 让老师一眼看出插件在工作，而不是怀疑它没生效。
        /// </summary>
        public bool SuiteOnly;

        /// <summary>正在跑的演示软件名（"WPS 演示" / "PowerPoint"），空白表示没有。</summary>
        public string SuiteName = "";

        /// <summary>
        /// 权限不一致（ClassIsland 管理员 / Office 普通）导致 COM 读不到课件时的一句话说明
        /// （issue #1 残留 + 用户第 4 条）。空串表示没有这回事。卡片据此把灰死的跳转按钮换成
        /// 「切换到课件窗口」，并把原因显示出来，而不是让老师对着「正在识别课件…」干点。
        /// </summary>
        public string BlockedNotice = "";

        /// <summary>
        /// 功能7（2026-10-24）：课前预备态。true 表示现在没有任何课件，但这一科上次那份没讲完，
        /// 卡片要换成「文件名 + 上次停在第 N 页 + 还有 M 页没讲 + 打开并接着讲」。
        /// 卡片只读这个标志和下面三个快照字段，**不要**去读台账 —— 台账只在引擎/服务线程上碰。
        /// </summary>
        public bool ReadyOnly;
        /// <summary>预备态要打开的那份课件的真实路径（卡片不解析路径，只看这个）。</summary>
        public string ReadyFile = "";
        /// <summary>上次停下、这次要接着讲的那一页。</summary>
        public int ReadySlide;
        /// <summary>还有多少页没讲（SlideCount - EndSlide）。0 = 页数未知，卡片不写这一行。</summary>
        public int ReadyRemaining;

        /// <summary>Key for change detection: identical states are not re-published.</summary>
        public int Hash()
        {
            int h = Showing
                ? 100000 + Current * 7 + SlideCount
                : 200000 + Previous * 7 + Current + (DeckOpen ? 500000 : 0)
                  + (SuiteOnly ? 1000000 : 0) + SuiteName.Length * 10000;
            // 台账只追加、旧记录不会被改，所以“总数 + 最新一条的页码”足以代表整份历史；
            // 新记录即使停在同一页也会让总数 +1，卡片照样会重画。
            h = h * 31 + HistoryTotal;
            // 「还剩几页 · 约几分钟」也是卡片上的字：换一页、或者一节课结束让每页耗时变了，
            // 这两个数都会变，哈希不带上它们卡片就会停在上一秒的估计上。
            h = h * 31 + RemainingPages * 7 + RemainingMinutes;
            // 「从头开始」是另一种按钮文案：讲完与否变了，卡片必须重画（Previous 同为 1 时哈希也要不同）。
            if (Finished) h = h * 31 + 900000;
            // 权限说明出现/消失是另一种卡片形态（按钮从灰死变可点），哈希必须带上它。
            if (!string.IsNullOrEmpty(BlockedNotice)) h = h * 31 + 800000 + BlockedNotice.GetHashCode();
            if (History != null && History.Count > 0) h = h * 31 + History[0].Slide;
            // 预备态是三种卡片形态之一（2026-10-24 功能7），它和正常态/课表面板的排版完全不同：
            // 只换 Hint 不改这几项的话，卡片收到新状态却不重画，会继续画上一个形态。
            if (ReadyOnly)
                h = h * 31 + 700000 + ReadySlide * 7 + ReadyRemaining * 13 + (ReadyFile ?? "").GetHashCode();
            // 文件面板的内容变化也要让卡片重画：新开一份课件、旧记录被清掉、当前文件换人，
            // 任何一项变了哈希就得变，否则面板会停在上一秒的列表上。
            if (Files != null)
            {
                h = h * 31 + Files.Count;
                for (int i = 0; i < Files.Count; i++)
                {
                    var f = Files[i];
                    if (f == null) { h = h * 31 + 17; continue; }
                    h = h * 31 + (f.Key ?? "").GetHashCode();
                    h = h * 31 + f.Total;
                    h = h * 31 + (f.IsCurrent ? 1 : 0);
                    // 科目也会画在面板上（分组标题、筛选条）。课表换课导致科目变了，卡片也得重画。
                    h = h * 31 + (f.Subject ?? "").GetHashCode();
                    // 功能9：同名候选也会画在卡片上（「哪一份？」面板的行）。
                    // 候选换了一份、或多了一份、或某一份停到了别的页，哈希必须跟着变，
                    // 否则面板会停在上一秒的候选上，老师点下去跳的是旧路径。
                    // FolderHint 不单独算：它就是 FilePath 的那两级目录，路径变了它自然变。
                    if (f.SameName != null && f.SameName.Count > 0)
                    {
                        h = h * 31 + 4000000 + f.SameName.Count;
                        for (int j = 0; j < f.SameName.Count; j++)
                        {
                            var c = f.SameName[j];
                            if (c == null) { h = h * 31 + 23; continue; }
                            h = h * 31 + (c.FilePath ?? "").GetHashCode();
                            h = h * 31 + c.Slide;
                            h = h * 31 + (c.Detail ?? "").GetHashCode();
                        }
                    }
                    if (f.History != null && f.History.Count > 0) h = h * 31 + f.History[0].Slide;
                }
            }
            return h;
        }
    }

    public sealed partial class SessionEngine : IDisposable
    {
        /// <summary>
        /// 引擎卡在 COM 上时的兜底：不碰 COM，只用内存里已有的状态推一次，让卡片至少显示
        /// 「正在识别课件…」而不是整块屏幕十几秒没反应（2026-10-17 用户报的「关掉 PPT 再打开，
        /// 插件要好几十秒才响应」）。服务端每 2 秒看心跳兜一次。
        /// </summary>
        public void PushCheapState()
        {
            try { Push(showing, lastSlide, slideCount); } catch (Exception __ex) { AppLog.Catch("ppt", "课件续页会话引擎", __ex, LogLevel.Debug); }
        }

        /// <summary>
        /// 免费的兜底线索：从可见演示窗口的标题里读出文档名，去台账里翻出上次的记录，用它当"当前课件"。
        /// 2026-10-17 用户实测「卡片一直显示正在识别课件，过了十秒才识别出来」——那十秒全卡在 COM 上，
        /// 而窗口标题（GetWindowTextW）不需要 COM。COM 之后回话时会用自己的路径覆盖，更准。
        /// </summary>
        void ApplyTitleFallback()
        {
            try
            {
                if (PptBridge.LooksLikePath(filePath)) return;
                var docs = PptBridge.SuiteFrameDocuments();
                for (int i = 0; i < docs.Length; i++)
                {
                    var rec = ledger.FindByName(docs[i]);
                    if (rec == null || !PptBridge.LooksLikePath(rec.FilePath)) continue;
                    filePath = rec.FilePath;
                    lastFilePath = rec.FilePath;
                    if (rec.SlideCount > 0 && slideCount <= 0) slideCount = rec.SlideCount;
                    if (Diag) ledger.Log("deck from window title: " + docs[i] + " -> " + rec.FilePath);
                    return;
                }
            }
            catch (Exception __ex) { AppLog.Catch("ppt", "课件续页会话引擎", __ex, LogLevel.Debug); }
        }

        /// <summary>记一次 COM 调用的耗时；超过 4000ms（对象模型被占住的典型表现）就熔断 6 秒。</summary>
        void NoteComCost(string what, long ms)
        {
            if (ms < 4000) return;
            lastSlowCom = DateTime.UtcNow;
            try { ledger.Log("slow COM: " + what + " took " + ms + " ms -- 暂停发 COM 6 秒"); } catch (Exception __ex) { AppLog.Catch("ppt", "课件续页会话引擎", __ex, LogLevel.Debug); }
        }

        public void Start()
        {
            if (thread != null) return;
            // 平台护栏（要求 4）：这个引擎线程干的全是 COM（PptBridge）和 Win32 窗口轮询。
            // 非 Windows 上不起线程 —— Step() 里的 PptBridge.Connect 因此一次都不会被调用。
            if (!PlatformGuard.IsWindows) { PlatformGuard.Announce("session-engine:start", ledger.Log); return; }
            LastStepUtc = DateTime.UtcNow;
            thread = new Thread(Loop) { IsBackground = true, Name = "ClassSlideSync-com" };
            // Office 自动化按 STA 调用最稳；CSH 原来的续播线程也是 STA。
            try { thread.SetApartmentState(ApartmentState.STA); } catch (Exception __ex) { AppLog.Catch("ppt", "课件续页会话引擎", __ex, LogLevel.Debug); }
            thread.Start();
        }

        void Loop()
        {
            ledger.Log("worker started (diag=" + Diag + ")");
            var started = Started;
            if (started != null) started();

            while (!stop)
            {
                try { Step(); }
                catch (Exception ex) { ledger.Log("step failed: " + ex.GetType().Name + " " + ex.Message); }
                LastStepUtc = DateTime.UtcNow;   // 心跳：给看门狗用（Step 里若卡在 COM 上，这行就不会执行）
                // 2026-10-17：节拍固定 250ms。用户反馈"打开课件后显示页码、点跳页都要等好久"——
                // 之前把整个循环睡到 400/800/1500ms，反应自然慢。现在改成"跑得勤、但 COM 取数限速"
                // （见 Step 里的 lastSnapAt），打开课件和点跳页都能在 250ms 内被接住。
                // 第 5 条（关 WPS 卡死）要省的 COM 调用由限速负责，不再靠睡大觉。
                Thread.Sleep(250);
            }
            ledger.Log("worker stopped");
        }

        void Step()
        {
            // 平台护栏（要求 4 的「SessionEngine 的桥创建」）：Step 的每一步都在碰 COM 和
            // 桌面窗口。非 Windows 上整个跳过 —— 桥永远不会被创建，PptBridge 一次都不会被调用。
            // 正常路径上 Start() 已经拦住了线程，这里是双保险（就算有人直接调 Step 也不炸）。
            if (!PlatformGuard.IsWindows) { PlatformGuard.Announce("session-engine:step", ledger.Log); return; }
            // 跳页请求必须最先处理。2026-10-13 实测的坑：老师点“从第 N 页开始放映”时 PowerPoint
            // 往往根本没开，而下面 bridge == null 的分支会直接 return，请求就永远轮不到执行——
            // 卡片停在“正在跳转…”，什么也不发生。DoJump 里会按需把 PowerPoint 拉起来。
            if (Interlocked.Exchange(ref jumpPending, 0) != 0)
            {
                try { DoJump(); }
                catch (Exception ex) { SetStatus("跳页出错：" + ex.Message); }
            }

            // 2026-10-17 用户实测：关掉课件再重新打开时，插件要"好几十秒"才响应 —— WPS 打开文件
            // 的那几十秒里，对象模型会接受调用但不回话，任何一次 COM 调用都会把这条引擎线程钉死
            // （连心跳都刷不了，只能等看门狗 30 秒后重启引擎）。三点兜住：
            //   1) 刚发生过慢调用（>4000ms）就熔断 6 秒，期间一次 COM 都不发；
            //   2) 窗口出现/消失是便宜的窗口检查、不碰 COM，仍然放行去取数；
            //   3) 服务端每 2 秒用 PushCheapState() 兜一次，卡片不跟着僵住。
            bool comBlocked = (DateTime.UtcNow - lastSlowCom).TotalSeconds < 6;

            if (bridge == null)
            {
                // 希沃白板没有 COM 入口，只能走它自带的 MCP HTTP 服务。先在这里试一次：
                // 没装/没开时 GetState 会很快返回 false（探测结果有 30 秒 TTL，不会每 250ms 打网络）。
                if (comBlocked)
                {
                    if (TrySeewo()) return;
                    Push(showing, lastSlide, slideCount);
                    return;
                }

                // 1.2 秒试一次：WPS 的 COM 实例要等窗口起来几秒后才登记进 ROT，重试慢的话
                // 老师刚打开课件那几秒卡片只会显示"正在识别课件…"（2026-10-15 实测大约 4 秒）。
                if ((DateTime.UtcNow - lastAttachTry).TotalSeconds >= 1.2)
                {
                    lastAttachTry = DateTime.UtcNow;
                    PptBridge? b = null;
                    var swAttach = System.Diagnostics.Stopwatch.StartNew();
                    try { b = PptBridge.Connect(); }
                    catch (Exception ex) { if (Diag) ledger.Log("attach threw: " + ex.GetType().Name + " " + ex.Message); }
                    swAttach.Stop();
                    NoteComCost("Connect", swAttach.ElapsedMilliseconds);
                    if (b != null)
                    {
                        bridge = b;
                        blockedNotice = "";
                        ledger.Log("attached to " + b.Label + " via " + b.ProgId + " [mode=" + b.AttachMode + "]");
                    }
                    else if (Diag)
                    {
                        ledger.Log("attach: nothing answered, and COM could not start a suite");
                        ledger.Log("ROT dump:" + Environment.NewLine + PptBridge.DumpRot());
                    }
                }
                if (bridge == null)
                {
                    // WPS / PowerPoint 都没接上：希沃在放映就交给希沃（台账键是「希沃:课件名」）。
                    if (TrySeewo()) return;
                    if (showing) EndSession(0);
                    // 2026-10-17：没有 COM 也先把卡片点亮（窗口标题里的文档名足够翻出"上次讲到第几页"）。
                    ApplyTitleFallback();
                    // issue #1 残留 + 用户第 4 条：接不上又开着演示窗口时，看看是不是权限分裂，
                    // 是的话给老师一句原因 + 一个仍可点的按钮，而不是灰死在「正在识别课件…」。
                    blockedNotice = PptBridge.IntegrityNotice();
                    Push(false, 0, 0);
                    return;
                }
            }

            // While idle, re-locate the suite every few seconds. A teacher's PC restarts PowerPoint,
            // or the teacher closes and reopens it, and the cached COM pointer then points at a dead
            // server: every call on it fails, the snapshot reads as "nobody is presenting", and the
            // plugin looks like it is ignoring the lesson. Re-connecting finds the new instance by
            // itself. Only done while idle -- an in-progress show proves its own pointer is alive.
            //
            // 2026-10-15 的护栏：只有在"找到一个更值得用的实例"时才换。老师双击文件打开课件时
            // WPS 会开一个**新**实例，而这台机器上往往还挂着别的演示实例（空壳、或者 WPS 一启动
            // 自带的那张没存过的"演示文稿1"）。原来每 5 秒盲换一次，可能把手里真握着课件的实例
            // 换掉，也可能一直挂在空白稿上 —— 老师看到的就是"打开 PPT 了，屏幕上什么都没有"。
            if (!showing && !comBlocked && (DateTime.UtcNow - lastVerify).TotalSeconds >= 5)
            {
                lastVerify = DateTime.UtcNow;
                try
                {
                    var swVerify = System.Diagnostics.Stopwatch.StartNew();
                    int mine = bridge.DeckScore;   // 3=有真课件 2=只有没存过的空白稿 1=什么都没有 0=死的
                    swVerify.Stop();
                    NoteComCost("DeckScore", swVerify.ElapsedMilliseconds);
                    if (mine == 0)
                    {
                        // 2026-11-15：WPS 结束放映后自动化服务退出登记，指针变成死壳。留在手里
                        // 只会让下一次点「接着讲」走进 OpenDeck 的“拿不到 Presentations 集合”。
                        // 直接丢掉：Step 的空桥分支每 1.2 秒重连；实在没有自动化时卡片走标题兜底，
                        // 老师点跳页则由 DoJump 里的 Launch 兜底。
                        ledger.Log("bridge is dead (score=0) -- dropped, will reattach");
                        DropBridge();
                        ApplyTitleFallback();
                        Push(false, 0, 0);
                        return;
                    }
                    if (mine < 3)
                    {
                        var swFresh = System.Diagnostics.Stopwatch.StartNew();
                        var fresh = PptBridge.Connect();
                        int theirs = fresh == null ? 0 : fresh.DeckScore;
                        swFresh.Stop();
                        NoteComCost("Connect+DeckScore", swFresh.ElapsedMilliseconds);
                        if (fresh != null && theirs > mine)
                        {
                            // 换掉旧 bridge 之前先收掉它，否则空闲重连每成功一次就漏一组
                            // COM 应用对象（Com/keepAlive/keepAliveShow）—— 与"WPS 关不掉"
                            // 是同一病灶：应用级 RCW 不释放，演示软件就退不出去。
                            var old = bridge;
                            bridge = fresh;
                            try { old?.Dispose(); } catch (Exception __ex) { AppLog.Catch("ppt", "课件续页会话引擎", __ex, LogLevel.Debug); }
                            ledger.Log("reattached: " + fresh.Label + " via " + fresh.ProgId + " [mode=" + fresh.AttachMode + "] (score " + mine + "→" + theirs + ")");
                        }
                        else
                        {
                            // fresh 不比现在好：它同样是 CreateInstance/GetActiveObject 出来的 RCW，
                            // 不 Dispose 一样会拖住演示软件进程。
                            if (fresh != null) { try { fresh.Dispose(); } catch (Exception __ex) { AppLog.Catch("ppt", "课件续页会话引擎", __ex, LogLevel.Debug); } }
                            if (Diag)
                            {
                                ledger.Log("verified: " + bridge.Label + " score=" + mine
                                    + (fresh == null ? "（没找到别的实例）" : "（找到的 " + fresh.Label + " score=" + theirs + "，不比现在好）"));
                            }
                        }
                    }
                }
                catch (Exception ex) { if (Diag) ledger.Log("verify failed: " + ex.GetType().Name + " " + ex.Message); }
            }

            // 2026-10-17：省 COM 但不牺牲反应速度。便宜的窗口检查每 250ms 做一次（外加系统调度器
            // 每 2 秒喂进来的 SuiteRunning）；真正的 COM 取数按状态限速：放映中 350ms（页码跟手）、
            // 演示软件开着 700ms、什么都没开 2000ms。窗口"刚出现/刚消失"时立刻放行，不等限速。
            //
            // ⛔ 2026-12-08（性能）：SuiteOnScreen() 本身**并不便宜** —— 它是对全部可见顶层窗口的
            //    EnumWindows，每个窗口还要查一次进程名。250ms 一拍、每拍一次，在开了几十个窗口的
            //    教室机上是实打实的持续开销。这里把它单独降频：放映中 500ms（老师正在用，保持跟手），
            //    其余 1500ms（足够接住"课件刚打开"那一下，而课间空闲时省掉 5/6 的枚举）。
            //    进程名查询另有一层 5 秒缓存（见 PptBridge.IsSuiteFrame），两层叠加后
            //    空闲态下的窗口枚举从 4Hz×N窗口 降到 0.67Hz×N窗口。
            var screenCheckMs = showing ? 500 : 1500;
            bool needScreenCheck = (DateTime.UtcNow - lastScreenCheckAt).TotalMilliseconds >= screenCheckMs;

            bool onScreen;
            if (needScreenCheck)
            {
                lastScreenCheckAt = DateTime.UtcNow;
                try { onScreen = PptBridge.SuiteOnScreen(); } catch { onScreen = false; }
            }
            else
            {
                onScreen = lastOnScreen;   // 这一拍没到检查时间：沿用上一次结论
            }

            int snapInterval = showing ? 350 : ((SuiteRunning || onScreen) ? 700 : 2000);
            bool windowChanged = onScreen != lastOnScreen;
            lastOnScreen = onScreen;
            if (!windowChanged && (DateTime.UtcNow - lastSnapAt).TotalMilliseconds < snapInterval) return;
            lastSnapAt = DateTime.UtcNow;

            // 熔断期间一次 COM 都不发：只把内存里的状态推给卡片，别让老师对着一个僵住的屏幕。
            if (comBlocked)
            {
                // 但希沃走的是 HTTP，不受 COM 熔断影响；它还在放映就继续由它给状态。
                if (TrySeewo()) return;
                Push(showing, lastSlide, slideCount);
                return;
            }

            PptSnapshot snap;
            var swSnap = System.Diagnostics.Stopwatch.StartNew();
            try { snap = bridge.Snapshot(); }
            catch (Exception ex)
            {
                swSnap.Stop();
                NoteComCost("Snapshot(抛异常)", swSnap.ElapsedMilliseconds);
                ledger.Log("snapshot threw: " + ex.Message + " -- dropping the COM reference");
                DropBridge();
                if (TrySeewo()) return;
                return;
            }
            swSnap.Stop();
            NoteComCost("Snapshot", swSnap.ElapsedMilliseconds);

            // A suite closed mid-lesson leaves us holding a dead pointer. The snapshot reports
            // that rather than throwing, so treat *any* failed snapshot as a disconnect and
            // reattach later -- the old code only reacted to one exception type and sat on a dead
            // pointer for the rest of the lesson when the message happened to differ.
            if (snap.Diag != null && snap.Diag.StartsWith("snapshot failed:", StringComparison.Ordinal))
            {
                ledger.Log("snapshot failed (" + snap.Diag + ") -- dropping the COM reference");
                DropBridge();
                // COM 死了不代表没在上课：希沃可能正在另一个进程里放映。
                if (TrySeewo()) return;
                return;
            }

            // COM 桥回到"正在放映"时，如果上一段是希沃记的，先把希沃那段收尾，
            // 不然会有两条同时开着（台账里两个键，卡片也会串）。
            if (snap.Showing && usingSeewo)
            {
                EndSession(lastSlide);
                pendingEnd = null;
                usingSeewo = false;
            }

            // COM 拿不到"正在放映"时，再看希沃一眼。只在两种情况下查：
            //   - COM 手里根本没有可用课件（空白稿/没打开），希沃是唯一的线索；
            //   - 希沃进程确实在跑（便宜的进程检查，有 3 秒缓存），避免每次轮询都打一次 MCP。
            if (!snap.Showing
                && (!PptBridge.LooksLikePath(snap.FilePath) || SeewoBridge.LooksRunning())
                && TrySeewo())
            {
                return;
            }

            last = snap;
            if (Diag) ledger.Log("snapshot: " + snap + " | " + snap.Diag);

            if (!string.IsNullOrEmpty(snap.FilePath))
            {
                filePath = snap.FilePath;
                lastFilePath = snap.FilePath;
            }
            // COM 还没给出可用路径（WPS 的空白稿 FullName 是"演示文稿1"、或者干脆没回话）时，
            // 用窗口标题里的文档名兜一下，省得卡片一直停在"正在识别课件…"（2026-10-17 用户实测）。
            if (!PptBridge.LooksLikePath(filePath)) ApplyTitleFallback();
            if (snap.SlideCount > 0) slideCount = snap.SlideCount;

            // "演示软件里真的开着课件"和"台账里有历史文件名"是两件事，卡片显示与否只看前者。
            // 判据是**像路径**、不只是非空：WPS 演示刚启动时自带一份没存过的空白稿，FullName 是
            // "演示文稿1"，那种"课件"没地方跳页、也不该顶掉"等待打开课件"的提示（用户 2026-10-15）。
            // 2026-10-17：改用 filePath（上面可能已经被窗口标题兜底填过），WPS 窗口一出现就点亮卡片。
            deckOpen = PptBridge.LooksLikePath(filePath);

            // 功能8：如果卡片上刚点过「打开并接着讲」，课件此刻刚被认出来，就在这里兑现跳页。
            TryJumpPendingOpen();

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
                    // Some suites briefly report zero windows while a show is still up, so wait
                    // a couple of polls before declaring the lesson over.
                    if (!pendingEnd.HasValue) { pendingEnd = DateTime.UtcNow; pendingEndSlide = lastSlide; }
                    else
                    {
                        // 放映窗口已经没了，但编辑视图还停在刚才那一页 —— 用它兜住"最后一面"：
                        // 老师连按两下翻页直接退出放映时，400ms 的轮询可能一次都没看到最后一页。
                        try
                        {
                            int edit = bridge.EditingSlide();
                            if (edit > pendingEndSlide && (slideCount <= 0 || edit <= slideCount)) pendingEndSlide = edit;
                        }
                        catch (Exception __ex) { AppLog.Catch("ppt", "课件续页会话引擎", __ex, LogLevel.Debug); }

                        if ((DateTime.UtcNow - pendingEnd.Value).TotalSeconds >= 2)
                        {
                            EndSession(pendingEndSlide);
                            pendingEnd = null;
                        }
                    }
                }
                Push(false, 0, snap.SlideCount);
            }
        }

    }
}
