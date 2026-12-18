// 本文件移植自 ClassSlideSync（MIT License, Copyright (c) 2026 kkt446），原项目见 NOTICE.md。
using System;
using System.Threading;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    /// <summary>
    /// The one thread that touches PowerPoint's COM object.
    ///
    /// COM calls into a busy presentation suite can take tens or hundreds of milliseconds
    /// (and a modal dialog in the suite can block them outright), so nothing here ever runs
    /// on the UI thread. The card is pushed immutable state snapshots instead.
    ///
    /// The session state machine is deliberately tiny:
    ///   showing=true  -> a lesson is being delivered, remember the highest page reached
    ///   showing=false -> the lesson ended, write one ledger record for it
    /// "Highest page reached" rather than "last page seen" because turning back to an earlier
    /// slide at the end of a lesson is normal and must not rewrite the record.
    /// </summary>
    public sealed partial class SessionEngine : IDisposable
    {
        readonly Ledger ledger;
        readonly SyncSettings settings;
        readonly object gate = new object();
        // 发布锁：Push 把 BuildState 的结果发给卡片，而 Push 可能同时来自 worker（250ms 循环）
        // 和 UI 线程（点跳转 -> SetStatus -> Push）。没有它 lastPushHash 会被两边踩，
        // 出现「该刷的没刷」，displayed 也可能被另一线程改成半截状态。
        readonly object pushGate = new object();

        Thread? thread;
        volatile bool stop;
        PptBridge? bridge;
        readonly SeewoBridge seewo;
        PptSnapshot last = new PptSnapshot();
        DateTime lastAttachTry = DateTime.MinValue;
        DateTime lastVerify = DateTime.MinValue;
        int lastPushHash = -1;
        DateTime lastSnapAt = DateTime.MinValue;   // COM 取数节流（2026-10-17）
        bool lastOnScreen;                         // 上一轮"演示软件窗口在屏幕上"
        DateTime lastScreenCheckAt = DateTime.MinValue;   // SuiteOnScreen 自身节流（2026-12-08 性能）
        string status = "";

        // session state
        string filePath = "";
        string lastFilePath = "";
        bool showing;
        bool deckOpen;    // 演示软件里此刻真的开着课件（不是台账里的历史文件名）
        bool usingSeewo;  // 当前这堂会话是从希沃 MCP 起的（不是 COM）
        string lastSeewoTitle = "";   // 希沃停止放映后仍保留课件名，用来收尾/显示
        string lastSeewoDiag = "";
        public string LastSeewoError { get; private set; } = "";
        int highest;      // 这节课翻到过的最远一页，只用于日志
        int lastSlide;    // 老师最后停下的那一页 —— 台账记的是这个
        int startSlide;
        int slideCount;

        /// <summary>
        /// 「每页耗时」的快照，给 CardState.Remaining* 用（2026-10-24 功能1）。
        /// 台账只在引擎线程读：Push 也会从 UI 线程（SetStatus）和服务线程（PushCheapState）过来，
        /// 让它们在 BuildState 里现翻台账，就会和引擎线程上正在追加的 Ledger.Add 撞车。
        /// 所以由引擎线程算好一个不可变快照放这里，其它线程只读快照。
        /// </summary>
        volatile PaceSnapshot pace = PaceSnapshot.Empty;

        /// <summary>
        /// 每页停留的落盘层（2026-10-25 功能1）。文件在插件配置目录里，和 ledger.json 同级
        /// （data\Config\Plugins\ClassSlideSync.Plugin\dwell.json）；读盘/落盘失败都只在内部
        /// 记 lastError、绝不抛，最坏情况只是少一份"每页停多久"的统计。
        /// </summary>
        readonly PageDwell dwell;

        /// <summary>
        /// 本场放映的每页停留累加器（2026-10-25 功能1）：BeginSession 起、Advance 里随翻页结算、
        /// EndSession 结算最后一页并 flush。只有引擎线程碰它 —— 别的线程读的是下面那个快照。
        /// </summary>
        PageDwellTracker? tracker;

        /// <summary>
        /// 「本次课实测速度」的快照（2026-10-25 功能2）：已翻页数 ÷ 已用时长。和 <see cref="pace"/>
        /// 一样是不可变快照 —— Push 会从 UI 线程（SetStatus）和服务线程（PushCheapState）来，
        /// 让它们现场去读 tracker（普通可变对象，引擎线程正在改）会读到半截状态。
        /// Sample &lt; 0 表示样本不足，回退链在 <see cref="PagePace.SecondsPerPage(IList{SessionRecord}, IList{SessionRecord}, int, double)"/>。
        /// </summary>
        volatile SessionSample sessionSample = SessionSample.Empty;

        DateTime startAt;
        SessionRecord? current;
        string currentFp = "";
        DateTime? pendingEnd;
        int pendingEndSlide;
        int jumpPending;   // 1 = 卡片上有人点了跳页，等工作线程去执行
        int jumpTarget;    // >0 = 这次跳页的显式目标页（点历史行）；0 = 用台账里的结束页
        string? jumpFile;   // 非空 = 这次跳页的显式文件（跨文件历史行）；null = 沿用卡片展示的那份

        // 功能8（2026-10-24）：卡片上点了「打开并接着讲」之后，等这份课件真的被演示软件认出来
        // （Bridge 第一次给出 FilePath）再跳页。只认同一路径 —— 老师中途自己打开了别的课件，
        // 这次跳页请求就该作废，不能把别的课件的放映跳走。
        string? openJumpFile;
        int openJumpSlide;
        DateTime openJumpUntil = DateTime.MinValue;

        /// <summary>
        /// 课前预备态的快照（见 <see cref="CardState.ReadyOnly"/>）。由服务线程每 2 秒算一次整份
        /// 换进来，引擎线程只读 —— 和 <see cref="pace"/> 同一个模式：台账在服务线程读，
        /// 卡片和引擎不碰台账。整份替换保证读到的永远是自洽的一组值。
        /// </summary>
        volatile ReadySnapshot ready = ReadySnapshot.None;

        // 「卡片此刻展示的那条记录」：BuildState 写、DoJump 读。
        // 跳页必须落在老师点的那一刻看到的那一页上，而不能在执行时重新查一遍
        // （2026-10-18 日志：卡片上是希沃第 8 页，点下去跳了 WPS 第 6 页）。
        SessionRecord? displayed;
        // displayed 那条记录是否「已讲完」：DoJump 据此把跳转目标改成第 1 页（从头开始）。
        bool displayedFinished;
        // 权限不一致说明（issue #1 残留 + 用户第 4 条）：COM 接不上且检测到管理员/普通权限分裂时非空。
        string blockedNotice = "";
        // 刚结束的那节课：多套件并存时用它压过另一台引擎留下的旧会话。
        SessionRecord? recentEnded;
        DateTime recentEndedAt = DateTime.MinValue;
        // 刚讲完的两分钟内，卡片优先展示那一节课，不让别的套件的旧记录抢走（见 PickRecord）。
        const int RecentSessionSeconds = 120;

        public SessionEngine(Ledger ledger, SyncSettings settings)
        {
            this.ledger = ledger;
            this.settings = settings;
            this.seewo = new SeewoBridge(ledger);
            // 2026-10-25 功能1：每页停留单独一个文件，构造时把已有数据读进来（坏文件在内部改名留档）。
            // 用 ledger 的目录和日志出口，dwell.json 永远躺在 ledger.json 旁边（官方文档要求
            // 插件数据放 PluginConfigFolder，不要放插件安装目录）。
            this.dwell = PageDwell.Load(ledger.Root, ledger.Log);
        }

        /// <summary>Raised whenever the card's contents change. Fires off the UI thread.</summary>
        public event Action<CardState> StateChanged = delegate { };

        /// <summary>Raised once the worker thread is up, for startup logging.</summary>
        public event Action Started = delegate { };

        /// <summary>
        /// Supplies the current subject / lesson name for the session being recorded. Set by
        /// the plugin from ClassIsland's lessons service; null is fine.
        ///
        /// 2026-10-24 修 bug：原来这个字段是 <c>Func&lt;string[]&gt;</c>，而 SlideSyncService 里
        /// 声明它的那个字段**从来没被赋值过**，于是 BeginSession 里那段永远不执行，台账里所有
        /// Subject / LessonName 都是空串（老师真实台账 7 个桶 39 条记录无一例外），卡片课件库
        /// 的科目分组也就永远只剩「未标注科目」一类。现在换成一次给出全部课表读数的
        /// <see cref="LessonTag"/>，第几节、周几也跟着一起记进台账。
        /// </summary>
        public Func<LessonTag>? LessonContext { get; set; }

        // 诊断日志默认关：开着一节课能写几万行，日志文件会被冲爆（老师的机器不是开发机）。
        // 需要排查时在设置页里打开。
        public bool Diag { get; set; } = false;

        /// <summary>
        /// true = 现在不该让卡片露面（用户 2026-10-13 的要求："下课后改为隐藏"）。课表说了算的
        /// 时候，只有上课时段里才显示卡片；下课铃一响，卡片立刻消失，哪怕课件还开着、引擎还在
        /// 记页码。课表之外（没排课/关掉跟课表）由调用方把它置回 false，卡片退回"有课件就显示"。
        /// </summary>
        public bool SuppressCard;

        /// <summary>
        /// 演示软件（PowerPoint / WPS 演示）此刻在桌面上开着。用户 2026-10-15 要求："插件后台一直
        /// 常驻，只看演示软件的进程——开了就把卡片露出来，关了就隐藏"，所以这个值由调度器每两秒
        /// 喂进来（见 SlideSyncService.ScheduleTick），引擎只负责照它画卡片。
        /// </summary>
        public bool SuiteRunning;

        /// <summary>正在跑的演示软件名，卡片拿它当标题（"WPS 演示" / "PowerPoint"）。</summary>
        public string SuiteName = "";

        public Ledger Ledger { get { return ledger; } }

        /// <summary>
        /// 每页停留的内存视图（2026-10-25 功能1）。只读快照都走 <see cref="PageDwell.Decks"/> /
        /// <see cref="PageDwell.Subjects"/>（返回深拷贝，随便改不影响下一次落盘），
        /// 以后面板/卡片要显示「这一页平均停多久」直接从这里拿，不要自己解析 dwell.json。
        /// </summary>
        public PageDwell Dwell { get { return dwell; } }
        public PptSnapshot Last { get { return last; } }
        public bool IsShowing { get { return showing; } }
        public string LastFilePath { get { return lastFilePath; } }
        public string AttachMode { get { return bridge == null ? "" : bridge.AttachMode; } }
        public string AppLabel { get { return bridge == null ? "" : bridge.Label; } }

        /// <summary>
        /// When the worker last finished one full step. The service watches this: a COM call can
        /// block forever (PowerPoint sitting on a modal dialog does exactly that), and a blocked
        /// worker means the plugin silently stops noticing lessons. Age it and restart the engine.
        /// </summary>
        public DateTime LastStepUtc { get; private set; }

        /// <summary>最近一次"慢 COM 调用"的时间：之后 6 秒内不再发 COM（见 Step 里的熔断）。</summary>
        DateTime lastSlowCom = DateTime.MinValue;

    }
}
