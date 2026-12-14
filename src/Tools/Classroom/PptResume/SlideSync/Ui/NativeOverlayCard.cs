using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using ClassSoftwareHub.Desktop.SlideSync;

namespace ClassSoftwareHub.Desktop.SlideSync.Ui
{
    /// <summary>
    /// The floating card, as a plain Win32 window painted with GDI.
    ///
    /// Why native and not Avalonia or WPF? ClassIsland 2 runs on Avalonia, while the plugin
    /// targets net8.0-windows against the ordinary .NET runtime -- a classroom PC is not
    /// guaranteed to have the WindowsDesktop/WPF runtime, and System.Drawing is not part of the
    /// shared framework at all. A native window (user32 + gdi32, both always present on Windows)
    /// is the one implementation that cannot fail to load inside the host.
    ///
    /// Two measured Windows facts shape this file:
    ///
    /// 1. The card must be clickable but must NOT take focus, because a slideshow runs
    ///    full-screen and owns the keyboard. That needs WS_EX_NOACTIVATE plus handling
    ///    WM_MOUSEACTIVATE and returning MA_NOACTIVATE, which is 3. Returning 4 -- a value that
    ///    does not exist -- leaves the window in an undefined state where clicks arrive halved
    ///    and the message pump stops delivering WM_TIMER, so the card looks hung.
    ///
    /// 2. A WS_EX_NOACTIVATE window never receives WM_TIMER. The auto-hide countdown therefore
    ///    runs on a background thread and wakes this window with PostMessage(WM_APP_HIDE).
    /// </summary>
    public sealed partial class NativeOverlayCard : IDisposable, ICardSink
    {
        const int WS_EX_NOACTIVATE = 0x08000000;
        const int WS_EX_TOOLWINDOW = 0x00000080;
        const int WS_EX_TOPMOST = 0x00000008;
        const int WS_POPUP = unchecked((int)0x80000000);
        const int WM_MOUSEACTIVATE = 0x0021;
        const int MA_NOACTIVATE = 3;
        const int WM_DPICHANGED = 0x02E0;
        const int WM_APP_APPLY = 0x8001;
        const int WM_APP_HIDE = 0x8002;
        const int WM_PAINT = 0x000F;
        const int WM_CLOSE = 0x0010;
        const int WM_DESTROY = 0x0002;
        // 分辨率和色彩位深变了（插拔投影仪、切换镜像/扩展、改分辨率）：dpi 常常不变，
        // 所以收不到 WM_DPICHANGED，只能靠这条消息重算工作区。
        const int WM_DISPLAYCHANGE = 0x007E;
        // 系统级设置广播：任务栏换边/自动隐藏、显示缩放设置变化都会走它。
        const int WM_SETTINGCHANGE = 0x001A;
        const int WM_ERASEBKGND = 0x0014;
        const int WM_MOUSEMOVE = 0x0200;
        const int WM_LBUTTONDOWN = 0x0201;
        const int WM_LBUTTONUP = 0x0202;
        const int WM_LBUTTONDBLCLK = 0x0203;
        const int WM_SETCURSOR = 0x0020;
        // 捕获被抢（或用 ReleaseCapture 主动放开）时系统送的：拖动状态机靠它收尾，
        // 否则丢了 WM_LBUTTONUP 就会一直以为自己在拖。注意别和 WM_SETCURSOR 的 0x0020 混了。
        const int WM_CAPTURECHANGED = 0x0215;
        const int IDC_HAND = 32649;
        const int IDC_ARROW = 32512;
        static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        const uint SWP_NOACTIVATE = 0x0010;
        const uint SWP_SHOWWINDOW = 0x0040;
        const uint SWP_NOMOVE = 0x0002;
        const uint SWP_NOSIZE = 0x0001;
        const int SW_HIDE = 0;
        const int SW_SHOWNOACTIVATE = 4;

        readonly object gate = new object();
        CardState pending = new CardState();
        string statusText = "";

        /// <summary>窗口此刻是不是可见的。没有课件时必须彻底不可见（待命期间屏幕上啥都不留）。</summary>
        bool shown;
        /// <summary>设置页点"预览"之后的一段时间里，即使没有课件也把卡片显示出来。</summary>
        DateTime previewUntil = DateTime.MinValue;

        Thread thread;
        IntPtr hwnd;
        IntPtr pumpHwnd;
        uint taskbarCreated;
        WndProcDelegate proc;

        // 2026-10-17 崩溃根因（把 ClassIsland.Desktop 整个进程带崩的那个 FailFast）：
        // RegisterClassEx 只是把函数指针交给系统，托管侧不留任何引用。委托一旦被 GC 回收，
        // 下一条窗口消息就会踩到"在已回收的委托上回调"，运行时立刻 FailFast。事件日志原文：
        //   A callback was made on a garbage collected delegate of type
        //   'ClassSoftwareHub.Desktop.SlideSync!ClassSoftwareHub.Desktop.SlideSync.Ui.NativeOverlayCard+WndProcDelegate::Invoke'
        //   栈：NativeOverlayCard.DispatchMessage → DispatchMessage → Run
        // 所以每注册一个窗口类，就把它的委托放进这个静态表里钉住（类活到进程结束，委托也得活着）。
        static readonly System.Collections.Generic.List<WndProcDelegate> classRoots =
            new System.Collections.Generic.List<WndProcDelegate>();

        // 窗口类名也改成"一个卡片实例一个"：以前固定叫 ClassSlideSyncCard，第二次注册必然 1410
        // （已存在）而沿用**上一个实例**的 wndproc —— 于是卸下再待命之后，新窗口的消息全被
        // 旧实例的代码处理，而旧实例的 hwnd 早就销毁了，绘制全落到空处：表现就是老师看到的
        // "第一节课还有卡片，后面开 WPS 就不显示了"（2026-10-17 日志：00:25 那次有 paint，
        // 00:31/00:37 两次 applies 涨、paint 一直是 0）。
        static int classSeq;
        readonly string className = "ClassSlideSyncCard" + System.Threading.Interlocked.Increment(ref classSeq);
        bool quit;

        // Layout is authored against 96 dpi and scaled to whatever the window's monitor runs at.
        // Classroom PCs are regularly at 125% or 150%, where a fixed-pixel card looks tiny; the
        // host is per-monitor DPI aware, so this window must scale itself rather than rely on
        // Windows bitmap-stretching it.
        const int BaseCardWidth = 236;
        const int BaseCardHeight = 150;
        const int BaseTabWidth = 32;
        /// <summary>
        /// 收起药丸里那两行页码（蓝「已翻 N」/ 红「共 M」）的稿子行高。字号用 fontTiny（默认 12pt，
        /// 96dpi 下字高 16px），行框给 18 是为了数字和中文都不贴边、不被 DrawText 裁掉。
        /// </summary>
        const int PillLineStep96 = 18;
        /// <summary>药丸宽度下限（96dpi 稿值）：再窄放不下「已翻 24」这一行。真实宽度见 PillWidth()。</summary>
        const int PillMinWidth96 = 30;
        /// <summary>历史面板最多列几条。卡片不做滚动，多出来的旧记录就不显示了。</summary>
        const int MaxHistoryRows = 6;
        /// <summary>「打开过的课件」一页最多列几行。第 9 份起翻页（见 FilePageSize）。</summary>
        const int MaxFileRows = 8;
        /// <summary>筛选条最多记几个 chip 的命中区。一行 208 逻辑像素放得下的还不到这个数。</summary>
        const int MaxFilterChips = 6;
        /// <summary>
        /// 面板一的行高（96 dpi 稿子像素）：抬头 / 筛选条 / 科目标题 / 课件行 / 分页条 / 返回。
        /// 这些常数是 ContentHeight96 和 Paint 共用的唯一一份行高表 —— 以前两边各写一套，
        /// 一改 Paint 高度就对不上，最后一行会被挤出可视区。
        /// </summary>
        const int FileHeadStep = 26;
        const int FileFilterStep = 26;
        const int FileGroupStep = 18;
        const int FileRowStep = 26;
        const int FilePagerStep = 26;
        const int FileBackStep = 26;
        /// <summary>
        /// 「哪一份？」面板一行的高度：比课件库的行高两档（26 → 40）。
        /// 为什么不用 26 —— 236 宽的卡片里，「…\桌面\classisland插件」和「第 8 页 · 10 小时前」
        /// 挤在同一行时两边都只剩十几个像素，最后变成「classislan…」+「第 8 页 · 10 小…」，
        /// 老师照样分不清是哪一份。所以一行拆两截：folder 一行、页码/时间一行。
        /// </summary>
        const int SameNameRowStep = FileRowStep + 14;
        /// <summary>右上角那个图标（原来是文件夹，2026-10-24 换成齿轮）的稿子尺寸（96 dpi），实际绘制走 Scaled()。</summary>
        const int FolderIconSize = 24;

        // ---- 2026-10-24 卡片改版（A 方案）：整张卡片固定 236×176 ----------------------
        // 老师原话：「1：课件进度条现在缩成药丸也竖屏显示进度条……2：历史记录放最下面。
        // 3：这个删了，原位置改成设置，把缩小的跟最早一版一样放在悬浮窗靠左竖着」。
        // 新版式就是五行固定：文件名 → 大页码 + 右侧两行 → 实心跳转按钮 → 进度条 → 历史行。
        // 下面这张表是 ContentHeight96 和 Paint 共用的唯一一份行高表，加起来必须正好 176：
        // 12 + 20 + 54 + 8 + 32 + 8 + 4 + 8 + 18 + 12 = 176。
        const int CardPadTop96 = 12;
        const int TitleStep96 = 20;
        const int PageBlockStep96 = 54;
        const int BtnGapTop96 = 8;
        const int BtnHeight96 = 32;
        const int BarGapTop96 = 8;
        const int BarHeight96 = 4;
        const int HistGapTop96 = 8;
        const int HistStep96 = 18;
        const int CardPadBottom96 = 12;
        /// <summary>正常卡片的高度（96 dpi 稿）。固定值：老师的版式里这五行一条都不能少，少一行整张卡就会抖。</summary>
        const int CardContent96 = CardPadTop96 + TitleStep96 + PageBlockStep96 + BtnGapTop96 + BtnHeight96
                                + BarGapTop96 + BarHeight96 + HistGapTop96 + HistStep96 + CardPadBottom96;
        /// <summary>卡片左边缘那条竖向收起把手的宽度（96 dpi）。它整条高度都能点，18 宽并不难点。</summary>
        const int HandleWidth96 = 18;
        /// <summary>正文左边距 = 把手宽 + 10 空隙；右边距 14。整张卡因此左边比右边宽一指，视觉上把把手让出来。</summary>
        const int ContentPadLeft96 = HandleWidth96 + 10;
        const int ContentPadRight96 = 14;
        /// <summary>大页码那一列（96 dpi）：三位数的 40px 数字也放得下，右边还有 124 给两行小字。</summary>
        const int PageColumn96 = 70;
        /// <summary>进度条轨道色（ClassIsland 课程时间条底下那条浅灰），填充用主题 accent。</summary>
        static readonly Color32 ProgressTrack = Color32.FromArgb(255, 0xCD, 0xD0, 0xD5);
        int dpi = 96;

        int Scaled(int v) { return (int)Math.Round(v * dpi / 96.0); }

        int cardWidth = BaseCardWidth;
        int cardHeight = BaseCardHeight;
        int tabWidth = BaseTabWidth;
        // 收起药丸沿屏幕边缘那条边的长度（普通宽度不动它，见 PillWidth / CollapsedPill）。
        // 2026-10-24 起药丸里要竖着放「已翻 N」「共 M」两行字，实测后它比 tabWidth 还宽，单独记一份。
        int pillWidth;
        int screenLeft;
        int screenRight;
        int screenTop;
        int screenHeight;

        // 外观：ClassIsland 主题 ⊕ 用户自定义（见 Core/Appearance.cs）。绘制只读这一个对象，
        // 于是"跟随主题"和"自定义"的优先级只在一处实现。
        CardAppearance look = CardAppearance.Resolve(null, null);
        bool fontInstalled;
        string fontNote = "";
        bool expanded;

        // 历史面板（用户 2026-10-18 要求：从卡片上翻这份课件的历史页码并跳过去）。
        // 命中矩形和页码都在 Paint 里现算，只在浮层线程读写，不需要额外加锁。
        bool historyPanel;
        Rect32 historyHit;
        Rect32 backHit;
        readonly Rect32[] historyRowHits = new Rect32[MaxHistoryRows];
        readonly int[] historyRowSlides = new int[MaxHistoryRows];
        // 面板二（某份文件的历史）点开的那份文件；为 null 时沿用旧的“本课件历史”。
        CardFileItem? selectedFile;
        // true = 面板二是从「打开过的课件」进来的，返回要回面板一，而不是直接回卡片。
        bool historyBackToFiles;

        // 面板一（文件夹 → 打开过的全部课件）。folderHit 是右下角那个文件夹图标。
        bool filePanel;
        Rect32 folderHit;
        // 2026-10-24 控制面板：右上角文件夹图标左边的齿轮按钮。卡片是 WS_EX_NOACTIVATE，
        // 键盘焦点永远在放映窗口那边，搜索框只能放进独立窗口；这个齿轮就是入口。
        Rect32 panelHit;
        bool showPanelButton = true;
        readonly Rect32[] fileRowHits = new Rect32[MaxFileRows];

        // 2026-10-24 功能2（按科目分组 + 筛选 + 分页）：课件一多，平铺一列就找不着了。
        // fileFilter = "" 是「全部」，否则是选中的科目名；filePage 从 0 起。
        // 这两个都只是浮层上的临时状态，不进设置 —— 老师下次打开面板该看到的是全部课件。
        string fileFilter = "";
        int filePage;
        /// <summary>命中行对应的课件归并键。分组+筛选+分页之后，第 i 行已经不等于 st.Files[i] 了。</summary>
        readonly string?[] fileRowKeys = new string?[MaxFileRows];
        /// <summary>筛选条每个 chip 的命中区，和它对应的科目（"" = 全部）。</summary>
        readonly Rect32[] filterHits = new Rect32[MaxFilterChips];
        readonly string?[] filterKeys = new string?[MaxFilterChips];
        /// <summary>分页条的「上一页 / 下一页」命中区；不需要分页时是空矩形，点不到。</summary>
        Rect32 pagePrevHit;
        Rect32 pageNextHit;

        // 面板三（2026-10-24 功能9）：「同名不同课件，问一下」。
        // 课件库的一行背后可能是两份内容不同的同名文件，点之前先问「哪一份？」。
        // 候选快照在 CardFileItem.SameName 里（引擎算好），卡片只读；点开的这一份按归并键
        // 每帧重新找一遍（SameNameTarget），台账刷新后那份文件没了也不会画出一张空面板。
        bool sameNamePanel;
        CardFileItem? sameNameFile;
        readonly Rect32[] sameNameRowHits = new Rect32[CardFileList.MaxSameName];
        // 行 → 路径 / 页码。和 historyRowSlides 一个思路：命中区里不存对象，
        // 只存跳页要的两个值，点下去就发 HistoryJumpRequested。
        readonly string?[] sameNameRowPaths = new string?[CardFileList.MaxSameName];
        readonly int[] sameNameRowSlides = new int[CardFileList.MaxSameName];

        // 课前预备态（2026-10-24 功能7/8）：「打开并接着讲」按钮的命中区。预备态整张卡都能点
        // （见 OnClick），这个矩形只用来让按钮本身落点更精确，不参与"是不是预备态"的判断。
        Rect32 readyOpenHit;

        // 拖拽（2026-10-16 用户要求：悬浮窗可以鼠标拖着走，松手记住位置）。
        // 按下时先只记"预备"，移动超过几个像素才算真拖 —— 否则每一次点击都会被当成抖动的拖拽，
        // 跳页就再也点不动了。
        bool dragArmed;
        bool dragging;
        POINT dragStartCursor;
        RECT dragStartRect;

        // 自动化「隐藏悬浮卡片」的抑制位：只影响"要不要显示"，不影响引擎继续记台账。
        // 打开新课件或自动化再点"显示"时清掉。
        bool suppressShow;

        // 这一份课件打开后是不是已经自动弹过一次小窗了。老师手动收回之后不能再弹回来，
        // 只有"关掉课件再打开一份"才算新的一轮（用户 2026-10-13 要求：打开课件先弹小窗，
        // 15 秒后自己贴边收回）。
        bool expandedForDeck;
        // 2026-10-23 用户第 2 条：从一份课件换到另一份（WPS 里打开别的文件、希沃里换课件）时，
        // 卡片要"再弹一次"，而不是因为他上一份已经收起过就一直是把手。判据是"文件名 + 页数"，
        // 换文件一定变；同一份课件被改过（页数变了）也当新的一轮，反正只是弹一次。
        string lastDeckKey = "";
        // 2026-10-24 审出：上面那个 lastDeckKey 只由"文件名 + 页数"组成，而 CardState 里根本没有
        // 文件路径（CardFileList 的 IsCurrent 对同名两份同时为真），所以"关掉 A、马上打开同名的 B"
        // 时键完全不变，switchedDeck 判不出来，新课件只能显示把手。路径这条路走不通，就改判
        // "课件从关到开"这个边沿：只要上一轮收到的是 DeckOpen=false、这一轮变成 true，
        // 不管文件叫什么，都算新的一轮（同一份课件被重新打开也确实该再弹一次）。
        bool deckWasOpen;
        DateTime deckLatchUntil = DateTime.MinValue;
        bool autoHideEnabled = true;
        bool autoShow = true;
        int autoHideSeconds = 15;
        DateTime lastActivity = DateTime.UtcNow;
        Timer? hideTimer;
        Timer? consistencyTimer;

        public NativeOverlayCard()
        {
            proc = WindowProc;
            thread = new Thread(Run) { IsBackground = true, Name = "ClassSlideSync-overlay" };
            // 平台护栏：SetApartmentState 在非 Windows 上抛 PlatformNotSupportedException ——
            // 也就是说 Linux 上「构造这张卡片」本身就会炸。这里只在 Windows 上设 STA；
            // 真正的窗口创建由 Start() 拦住（非 Windows 不会走进那个线程）。
            if (PlatformGuard.IsWindows) thread.SetApartmentState(ApartmentState.STA);
        }

        /// <summary>Raised on the overlay thread when the teacher clicks the page number.</summary>
        public event Action? JumpRequested;

        /// <summary>
        /// 权限不一致读不到 COM 时，卡片按钮换成「切换到课件窗口」，点下去触发这个（浮层线程）。
        /// 服务把它转成 PptBridge.ForegroundSuiteWindow()：把已开着的演示窗口切到前台。
        /// </summary>
        public event Action? SwitchToSuiteRequested;

        /// <summary>
        /// 历史面板里点了一条记录（浮层线程）。参数是「哪份文件 + 要跳到的页码」；真正的
        /// COM / MCP 调用由服务转给引擎的工作线程，浮层线程不碰。
        /// 文件夹面板可以跨文件翻历史，所以文件必须跟着页码一起走。
        /// </summary>
        public event Action<string, int>? HistoryJumpRequested;

        /// <summary>
        /// 老师把卡片拖到新位置并松手时触发（浮层线程）：参数是"贴不贴右边"和竖直百分比。
        /// 宿主把这两个值写进设置，下次启动就从这个位置显示。
        /// </summary>
        public event Action<bool, int>? PositionChanged;

        /// <summary>
        /// 点了右上角的齿轮（浮层线程）。服务收到后切到 Avalonia UI 线程打开控制面板：
        /// 卡片跑在自己的 Win32 线程上，不能在这里直接 new Window（会抛 Call from invalid thread）。
        /// </summary>
        public event Action? PanelRequested;

        /// <summary>
        /// 课前预备态里点了「打开并接着讲」（或者整张预备态卡片）：参数是课件真实路径与上次停下
        /// 的页码（浮层线程）。打开文件交给服务走系统文件关联（Process.Start + UseShellExecute）——
        /// 那是外部课件，不是插件宿主导航，卡片线程不碰进程。
        /// </summary>
        public event Action<string, int>? OpenDeckRequested;

        public void Start()
        {
            // 平台护栏（要求 4 的「NativeOverlayCard 的窗口创建」）：窗口、消息循环、
            // GDI 绘制全部是 user32/gdi32。非 Windows 上一行都不做，只留一行日志 ——
            // 卡片线程不启动，IsCreated 保持 false，Dispose 也就没有窗口可 Post。
            if (!PlatformGuard.IsWindows)
            {
                lastError = "platform: skipped (non-windows) overlay-card";
                PlatformGuard.Announce("overlay-card:start", m => Log?.Invoke(m));
                return;
            }
            thread.Start();
        }

        volatile string lastError = "";

        /// <summary>
        /// Why the card could not be created, if it could not be. Swallowing creation failures
        /// silently is how this window once spent a whole test run not existing while every
        /// focus check happily reported "focus was not stolen".
        /// </summary>
        public string LastError { get { return lastError; } }

        void Fail(string where)
        {
            int code = Marshal.GetLastWin32Error();
            lastError = where + " 失败，Win32 错误码 " + code;
        }

        public bool IsCreated { get { return hwnd != IntPtr.Zero; } }

        /// <summary>
        /// One-line state dump. Diagnostics matter here: when the card is wrong on a teacher's
        /// screen there is no debugger to attach, only a log file.
        /// </summary>
        public string Diag()
        {
            var pill = CollapsedPill();
            CardState now;
            lock (gate) { now = pending; }
            // 2026-10-24 审出的真 bug：这里直接读 now.DeckOpen，而服务端要等引擎第一次推状态
            // 才会 Apply()，Arm 之后 1.5 秒就有人来调 Diag() 写诊断日志 —— pending 还是 null，
            // 于是 Diag() 本身抛 NullReferenceException，最需要日志的时候日志正好没了。
            CardState s = now ?? new CardState();
            return string.Format(
                "hwnd=0x{0:X} pump=0x{1:X} expanded={2} dpi={3} card={4}x{5} tab={6} pill={7}x{8}@{9} workRight={10} workTop={11} workH={12} paint={13}{14}{15}",
                hwnd.ToInt64(), pumpHwnd.ToInt64(), expanded, dpi,
                cardWidth, cardHeight, tabWidth,
                pill.R - pill.L, pill.B - pill.T, pill.T,
                screenRight, screenTop, screenHeight,
                paintCount,
                paintError.Length > 0 ? "  << paint error: " + paintError : "",
                lastError.Length > 0 ? "  << " + lastError : "")
                + " | state: shown=" + shown + " deck=" + s.DeckOpen + " suiteOnly=" + s.SuiteOnly
                + " showing=" + s.Showing + " applies=" + applyCount + " file=" + s.FileName
                // hist/prev 是「历史 · N 次」入口与「第 N 页」的来源：入口看不见时，先看这两个数
                // 是不是 0（键查不到台账），再看 card 高度有没有随 hist>0 长高（排版算错）。
                + " hist=" + HistoryTotal(s) + "/" + HistoryRows(s)
                + " files=" + (s.Files == null ? 0 : s.Files.Count) + "/" + FileRows(s)
                + " prev=" + s.Previous + (historyPanel ? " panel" : "") + (filePanel ? " filesPanel" : "")
                + " stage=" + stage
                + " | look: " + look.Describe() + (fontNote.Length > 0 ? "  << " + fontNote : "");
        }

        /// <summary>
        /// Number of completed paints. A visible window that never painted is the failure that
        /// looks like "the plugin does nothing", so this counter is the first thing to check.
        /// </summary>
        int paintCount;
        string paintError = "";

        // 最近一次绘制出来的可点区域（客户区坐标）与当时是不是在放映 —— 点击要按这个判定。
        Rect32 jumpHit;
        Rect32 switchHit;        // 权限不一致时「切换到课件窗口」按钮的命中区（与 jumpHit 互斥）
        Rect32 collapseHit;      // 小窗右上角那个"收回"箭头，点它就把卡片贴回屏幕边
        bool showingCard;
        // ⚠️ 2026-12-08：原先这里有个 `volatile bool wakePending`，注释说它是"状态比窗口早到时
        //    记一笔、等窗口建好补一次"的标记。但实际代码**只写不读** —— 窗口建好之后那段
        //    无条件调了一次 ApplyPending()，补的动作本来就不依赖这个标记（构建时 CS0414 也报了）。
        //    删掉标记，保留"建窗后补一次"这个真实行为（见 Run 里的注释）。
        // ApplyPending 跑过几次（诊断用）：卡片不显示时，用来区分"状态没送到"和"送到了但判成不显示"。
        int applyCount;
        // 已经真正应用过的那份状态的哈希。唤醒消息（PostMessage）万一丢了，引擎按哈希去重不会再推，
        // 卡片就永远停在旧状态（2026-10-17 老师报"开 WPS 卡片出不来"）——每秒的自检心跳拿它兜底。
        int appliedHash = int.MinValue;
        // 状态变化的日志出口（由插件服务接到台账 app.log）：卡片该出现却没出现时只看日志。
        public Action<string>? Log;
        // 浮层线程走到哪一步了（诊断用）：卡片线程一旦死在半路，窗口会留在屏幕上但什么都不画。
        volatile string stage = "new";

        public void Configure(CardAppearance appearance, bool showOnStart, bool autoHide, int seconds, bool showPanel = true)
        {
            look = appearance ?? CardAppearance.Resolve(null, null);
            autoShow = showOnStart;
            autoHideEnabled = autoHide;
            autoHideSeconds = seconds < 5 ? 5 : (seconds > 600 ? 600 : seconds);
            showPanelButton = showPanel;
            RestartHideTimer();
            Wake(WM_APP_APPLY);   // 设置页里刚改的颜色/大小要立刻可见，不能等下一次翻页
        }

        internal struct TopIconLayout
        {
            public Rect32 GearIcon, GearHit;
        }

        /// <summary>
        /// 右上角齿轮（控制面板入口）的几何（纯函数；测试工程反射调用，在 96/144 dpi 下验命中区）。
        /// 2026-10-24 改版：文件夹图标删了（卡片上不再有「课件库」入口，代码保留但暂时不可达），
        /// 齿轮占它原来的右上角位置；右上角那个收起箭头也搬去了左边缘的竖带（见 RailRect）。
        /// 图标顶端对齐标题行中线，命中区四周外扩 6px 免瞄准，但顶端仍压在客户区里（144 dpi 也不为负）。
        /// </summary>
        internal static TopIconLayout ComputeTopIcons(int width, int dpi, bool showPanel, bool onRight = false)
        {
            int S(int v) { return (int)Math.Round(v * dpi / 96.0); }
            var layout = new TopIconLayout();
            if (!showPanel || width <= 0) return layout;
            int icon = S(FolderIconSize);
            int iconY = S(CardPadTop96) + (S(TitleStep96) - icon) / 2;
            int iconX = width - S(onRight ? ContentPadLeft96 : ContentPadRight96) - icon;
            layout.GearIcon = new Rect32(iconX, iconY, iconX + icon, iconY + icon);
            layout.GearHit = new Rect32(iconX - S(6), iconY - S(6), iconX + icon + S(6), iconY + icon + S(6));
            return layout;
        }

        /// <summary>
        /// 贴着卡片左边缘、竖贯整张卡片的那条收起把手，也是「缩小成药丸」的按钮
        /// （老师原话：「把他放在悬浮窗最左边竖着跟悬浮窗的宽一样长」）。
        /// 整条高度都能点；拖动位置仍然是移动窗口的手势（超过 4px 就算拖动，不算点击）。
        /// </summary>
        internal static Rect32 RailRect(int width, int height, int dpi, bool onRight = false)
        {
            int S(int v) { return (int)Math.Round(v * dpi / 96.0); }
            if (width <= 0 || height <= 0) return new Rect32(0, 0, 0, 0);
            int railW = Math.Min(S(HandleWidth96), width);
            // 2026-10-24：竖带放在卡片「靠屏幕外侧」那条边上——贴右时贴右边缘、贴左时贴左边缘。
            // 这样收起后的药丸既能和竖带落在同一条竖线，又能紧贴屏幕边（老师的两条要求同时成立）。
            return onRight
                ? new Rect32(width - railW, 0, width, height)
                : new Rect32(0, 0, railW, height);
        }

        /// <summary>进度比例 = 已讲页数 / 总页数，夹到 0..1：超过总页数（老师手动翻到片尾）算 100%。</summary>
        internal static double ProgressRatio(int page, int total)
        {
            if (total <= 0 || page <= 0) return 0;
            if (page >= total) return 1;
            return page / (double)total;
        }

        /// <summary>展开卡片底部那条横向进度条的填充宽度（从左往右）。</summary>
        internal static int ProgressFillWidth(int width, int page, int total)
        {
            if (width <= 0) return 0;
            int w = (int)Math.Round(width * ProgressRatio(page, total));
            if (w < 0) w = 0;
            if (w > width) w = width;
            // 讲了一页也要看得见：算出 0 但确实讲过时至少留 2px，否则会被圆角整段吃掉。
            if (w == 0 && page > 0 && total > 0) w = Math.Min(width, 2);
            return w;
        }

        /// <summary>收起药丸里那条竖向进度条的填充高度（从下往上）。</summary>
        internal static int PillFillHeight(int height, int page, int total)
        {
            if (height <= 0) return 0;
            int hh = (int)Math.Round(height * ProgressRatio(page, total));
            if (hh < 0) hh = 0;
            if (hh > height) hh = height;
            if (hh == 0 && page > 0 && total > 0) hh = Math.Min(height, 2);
            return hh;
        }

        /// <summary>
        /// 药丸里画不画那两行竖排数字（2026-10-25 用户第 3 条「设置里记得加悬浮窗缩成药丸时页码关闭」）。
        /// textLines 是两行页码的字符总数：一页都没打开时当然也不画。
        /// 单独抽成纯函数，好让离线 harness 直接断言"开关关掉就一个字都不画"。
        /// </summary>
        internal static bool PillPageTextEnabled(CardAppearance look, int textLines)
        {
            if (look == null || !look.ShowPillPageNumbers) return false;
            return textLines > 0;
        }

        /// <summary>
        /// 这一帧药丸进度条该用哪个颜色：返回 {r,g,b}；返回 null = 没有匹配到科目，
        /// 调用方用主题强调色。2026-10-25 用户第 9 条「每科改颜色」。
        /// </summary>
        internal static int[]? PillBarAccent(CardAppearance look, CardState? st)
        {
            if (look == null || st == null) return null;
            int r, g, b;
            if (!look.PillAccentFor(PillSubject(st), out r, out g, out b)) return null;
            return new int[] { r, g, b };
        }

        /// <summary>
        /// 当前课件属于哪一科。不改 SessionEngine 的字段（别的改动正在动它），只用现成的两处信息：
        /// 1) CardState.Files 里 IsCurrent 的那一项 —— Subject 是台账里可靠的科目名；
        /// 2) 退一步用 CardState.Context —— LessonTag 拼的「科目 · 第 N 节」，取 " · " 之前那截。
        /// 都拿不到就返回空串，调用方回退主题强调色（"未标注科目"也算拿不到）。
        /// </summary>
        internal static string PillSubject(CardState st)
        {
            if (st == null) return "";
            var files = st.Files;
            if (files != null)
            {
                for (int i = 0; i < files.Count; i++)
                {
                    CardFileItem f = files[i];
                    if (f == null || !f.IsCurrent) continue;
                    string subject = f.Subject == null ? "" : f.Subject.Trim();
                    // "未标注科目"是 CardFileGroups 的占位名，不是一个真的科目，别拿它染色；
                    // 但也别就此放弃 —— 往下走，Context 里可能还带着真正的科目名。
                    if (string.Equals(subject, CardFileGroups.Unmarked, StringComparison.Ordinal)) break;
                    if (subject.Length > 0) return subject;
                }
            }
            string ctx = st.Context == null ? "" : st.Context.Trim();
            int cut = ctx.IndexOf(" · ", StringComparison.Ordinal);
            if (cut > 0) return ctx.Substring(0, cut).Trim();
            // 课表没排到节次时 Context 就是光秃秃的科目名（LessonTag.Context 只有 Subject 时才非空），
            // 这时整串就是科目；"第 3 节"这种时段名会被 LooksLikeSubject 挡掉。
            if (ctx.Length > 0 && CardFileList.LooksLikeSubject(ctx)) return ctx;
            return "";
        }

        /// <summary>
        /// 运行期换外观（老师在设置页里改了颜色、大小、位置）。真正的重排在浮层线程里做，
        /// 这里只把新值挂上去并叫醒消息循环——跨线程直接摆弄窗口属性是自找麻烦。
        /// </summary>
        public void SetAppearance(CardAppearance appearance)
        {
            if (appearance == null) return;
            look = appearance;
            Wake(WM_APP_APPLY);
        }

        public void Apply(CardState st)
        {
            lock (gate) { pending = st; }
            Wake(WM_APP_APPLY);
        }

        public void ShowStatus(string text)
        {
            lock (gate) { statusText = text ?? ""; }
            Wake(WM_APP_APPLY);
        }

        public void Expand()
        {
            // 设置页的"预览"就在走这条路：即使此刻没有课件，也给 20 秒把卡片显示出来，
            // 让老师当场看到自己刚调的颜色和大小。
            suppressShow = false;
            previewUntil = DateTime.UtcNow.AddSeconds(20);
            Wake(WM_APP_APPLY);
        }

        /// <summary>
        /// 自动化「隐藏悬浮卡片」：只把卡片收起来，引擎照旧记台账。
        /// 之前这条走 Disarm，卡片一收这节课从此不记，用户报过"点了隐藏就不记了"。
        /// </summary>
        public void HideForAutomation()
        {
            lock (gate) { suppressShow = true; }
            Wake(WM_APP_APPLY);
        }

        /// <summary>卡片当前是否真的显示在屏幕上（自动化用来决定"显示"还是"隐藏"）。</summary>
        public bool IsHidden
        {
            get { lock (gate) { return suppressShow; } }
        }

        // ---- ICardSink 的语义化别名 -------------------------------------------
        // 服务只跟 ICardSink 说话；Windows 这边的 Show/Hide 就落在上面两个既有方法上，
        // 绘制、消息循环、自动隐藏计时一行没动（Linux 卡片见 Ui/LinuxCardWindow.cs）。

        void ICardSink.Show() { Expand(); }

        void ICardSink.Hide() { HideForAutomation(); }

        Action<string>? ICardSink.Log
        {
            get { return Log; }
            set { Log = value ?? (_ => { }); }
        }

        void Wake(int msg)
        {
            IntPtr target = pumpHwnd != IntPtr.Zero ? pumpHwnd : hwnd;
            if (target != IntPtr.Zero) { PostMessage(target, msg, IntPtr.Zero, IntPtr.Zero); return; }
            // 窗口还没建出来（引擎的第一次状态推送常常比卡片线程早几个毫秒）。**不能就这样丢掉**：
            // 引擎按状态哈希去重，同一个状态不会推第二次，丢掉之后卡片会一直停在初始状态
            // （停在 DeckOpen=false → 屏幕上永远不显示），表现就是老师报的"我开 PPT 卡片没出来"。
            // 这条消息确实没法送出去了 —— 但 Run() 在窗口建好后**无条件**补一次 ApplyPending()，
            // 所以最早那份状态依然会落地（这也是为什么这里不需要另记标记）。
            Log?.Invoke("wake: 窗口未就绪（建窗后会补一次 ApplyPending）");
        }

        // ---- overlay thread ---------------------------------------------------

        void Run()
        {
            try
            {
                taskbarCreated = RegisterWindowMessage("TaskbarCreated");
                var hInst = GetModuleHandle(null);

                var wc = new WNDCLASSEX();
                wc.cbSize = Marshal.SizeOf(typeof(WNDCLASSEX));
                wc.lpfnWndProc = proc;
                wc.hInstance = hInst;
                wc.hCursor = LoadCursor(IntPtr.Zero, IDC_HAND);
                wc.lpszClassName = className;
                if (RegisterClassEx(ref wc) == 0) { Fail("RegisterClassEx"); return; }
                classRoots.Add(proc);   // 钉住委托：类活着，回调指针就必须一直有效

                // A message-only window keeps the pump alive even while the card is collapsed.
                pumpHwnd = CreateWindowEx(0, className, "pump", WS_POPUP,
                    0, 0, 0, 0, new IntPtr(-3) /*HWND_MESSAGE*/, IntPtr.Zero, hInst, IntPtr.Zero);
                if (pumpHwnd == IntPtr.Zero) { Fail("CreateWindowEx(pump)"); return; }

                ApplyWorkArea(WorkingArea());

                // WS_EX_LAYERED：GDI 没有逐图元 alpha，整窗混合是唯一能让卡片半透明、
                // 从而与 ClassIsland 主界面（黑底 50%）观感一致的办法。
                hwnd = CreateWindowEx(
                    WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_LAYERED,
                    className, "课件续页", WS_POPUP,
                    screenRight - tabWidth, screenTop + (screenHeight - cardHeight) / 2,
                    cardWidth, cardHeight, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
                if (hwnd == IntPtr.Zero) { Fail("CreateWindowEx(card)"); return; }

                // Only now does Windows know which monitor this window landed on, so this is the
                // first moment the real DPI can be asked for; the window was created with the
                // 96 dpi sizes and is resized immediately afterwards.
                dpi = DpiOf(hwnd);
                ApplyMetrics();
                ApplyLook();

                expanded = false;
                Place();
                // 建窗时不显示：待命可能在上课前 1 分钟就开始，而那时还没有任何课件 ——
                // 第一次状态推送（ApplyPending）会决定它要不要露出来。
                ShowWindow(hwnd, SW_HIDE);
                shown = false;

                // 补一次：如果状态推送比窗口早到（那时 Wake 发不出消息），它得在这里落地，
                // 否则卡片会一直不显示（引擎按哈希去重，不会再推同一个状态）。
                // ⚠️ 这是**无条件**的一次，不依赖任何"有没有早到"的标记 —— 早到与否都补得起。
                try { ApplyPending(); }
                catch (Exception ex)
                {
                    // 这一下有闪失不能让消息循环起不来 —— 卡片线程一死就再也没有第二次机会。
                    lastError = "首次应用状态失败：" + ex.GetType().Name + " " + ex.Message;
                }

                // 自检心跳：丢一次唤醒不至于让卡片永远不显示（见 OnConsistencyCheck）。
                consistencyTimer = new Timer(OnConsistencyCheck, null, 1000, 1000);

                stage = "loop";
                MSG msg;
                int got = 0;
                while (!quit && (got = GetMessage(out msg, IntPtr.Zero, 0, 0)) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
                stage = "loop exited: quit=" + quit + " GetMessage=" + got;
            }
            catch (Exception ex)
            {
                // The overlay must never take the host application down with it, but it must also
                // not vanish without a trace: LastError is what the host logs.
                lastError = "浮层线程异常：" + ex.GetType().Name + " " + ex.Message;
            }
        }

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
            var rail = RailRect(w, cardHeight, dpi, look.OnRight);
            var gearHit = ComputeTopIcons(w, dpi, showPanelButton, look.OnRight).GearHit;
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
            catch { }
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
            catch { }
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
            catch { }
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
            catch { }
        }

    }
}
