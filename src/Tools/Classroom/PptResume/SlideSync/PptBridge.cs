// 本文件移植自 ClassSlideSync（MIT License, Copyright (c) 2026 kkt446），原项目见 NOTICE.md。
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    /// <summary>One observation of the presentation application.</summary>
    public sealed class PptSnapshot
    {
        public bool AppFound;          // a COM instance (Office or WPS) answered
        public string AppKind = "";    // "PowerPoint" / "WPS" / ""
        public string ProgId = "";     // the moniker that answered
        public bool Showing;           // a full-screen slideshow is on screen right now
        public string FilePath = "";   // the file being shown ("" when unknown)
        public int Current;            // current slide, 1-based (0 when unknown)
        public int SlideCount;         // 0 when unknown
        public string Diag = "";       // what worked / what failed

        public override string ToString()
        {
            return "app=" + (AppFound ? AppKind : "none") + " showing=" + Showing
                + " file=" + FilePath + " slide=" + Current + "/" + SlideCount;
        }
    }

    /// <summary>
    /// Talks to a running PowerPoint / WPS presentation over COM, by late binding only.
    /// Late binding matters: the plugin must not require Office PIAs, and WPS does not ship
    /// equivalents, so every call goes through IDispatch by name.
    ///
    /// The instance is located through the Running Object Table. Marshal.GetActiveObject
    /// would be the one-liner, but it was removed in .NET Core / .NET 5+, so the ROT walk is
    /// the supported route -- with two fallbacks for machines where the ROT walk comes back
    /// empty even though the suite is plainly running (observed on the development machine).
    /// </summary>
    public sealed partial class PptBridge : IDisposable
    {
        [DllImport("ole32.dll")] static extern int CreateBindCtx(int reserved, out IBindCtx ppbc);
        [DllImport("ole32.dll")] static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable pprot);
        [DllImport("oleaut32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        static extern void GetActiveObject(ref Guid rclsid, IntPtr reserved, [MarshalAs(UnmanagedType.Interface)] out object ppunk);
        [DllImport("ole32.dll")] static extern int CLSIDFromProgID([MarshalAs(UnmanagedType.LPWStr)] string progId, out Guid clsid);

        // 放映窗口是普通窗口，不像我们的卡片那样带 TOPMOST：实测点完跳转后它老老实实全屏铺在
        // (0,0) 2560x1600，前台却还是浏览器 —— 老师会以为"点了没反应"。
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);
        [DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hWnd);

        // 判断"演示软件是不是真的在桌面上"用的（见 SuiteOnScreen）。
        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")]
        static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")]
        static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [ComImport, Guid("00000010-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IRunningObjectTable
        {
            // 槽位顺序必须严格按 objidl.idl（已对照 Wine objidl.idl 与 .NET ComTypes.IRunningObjectTable）：
            //   Register / Revoke / IsRunning / GetObject / NoteChangeTime / GetTimeOfLastChange / EnumRunning
            // 原来把 NoteChangeTime、GetTimeOfLastChange、IsRunning 排在 GetObject 前面，于是 GetObject 落到
            // 了 GetTimeOfLastChange 的槽位：它往 out 对象指针里写了一个 FILETIME（8 字节时间戳），marshaler
            // 再把这 8 字节当成 IUnknown* 去 QueryInterface → coreclr 访问冲突。这才是 2026-10-24 崩溃栈顶
            // 那一帧的真因（当时误判成"对文件 moniker 取 RCW 弄坏引用"，其实是 vtable 错位）。EnumRunning
            // 恰好在末尾槽位没受影响，所以 DumpRot 能跑、TryFindBestInstance 一调 GetObject 就崩。
            void Register(int grfFlags, [MarshalAs(UnmanagedType.Interface)] object punkObject, [MarshalAs(UnmanagedType.Interface)] object pmkObjectName);
            void Revoke(int dwRegister);
            void IsRunning([MarshalAs(UnmanagedType.Interface)] object pmkObjectName);
            void GetObject([MarshalAs(UnmanagedType.Interface)] object pmkObjectName, [MarshalAs(UnmanagedType.Interface)] out object ppunkObject);
            void NoteChangeTime(int dwRegister, ref System.Runtime.InteropServices.ComTypes.FILETIME pfiletime);
            void GetTimeOfLastChange([MarshalAs(UnmanagedType.Interface)] object pmkObjectName, out System.Runtime.InteropServices.ComTypes.FILETIME pfiletime);
            void EnumRunning([MarshalAs(UnmanagedType.Interface)] out IEnumMoniker ppenumMoniker);
        }

        [ComImport, Guid("00000102-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IEnumMoniker
        {
            [PreserveSig] int Next(int celt, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)][Out] IMoniker[] rgelt, IntPtr pceltFetched);
            void Skip(int celt);
            void Reset();
            void Clone(out IEnumMoniker ppenum);
        }

        [ComImport, Guid("0000000f-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMoniker
        {
            void GetClassID(out Guid pClassID);
            // IMoniker 继承 IPersistStream，槽位必须严格按 objidl.idl 的顺序排：
            //   IPersist: GetClassID
            //   IPersistStream: IsDirty / Load / Save / GetSizeMax
            //   IMoniker: BindToObject … IsEqual / **Hash** / IsRunning … GetDisplayName … IsSystemMoniker
            // 任何一个成员漏写或挪位，后面所有槽位整体错位，GetDisplayName 就会调到别的方法
            // （参数个数/含义都不同），COM 把指针写进托管 out 槽 → coreclr 访问冲突（2026-10-24 闪退）。
            // 关键坑：Hash 不是最后一个，它在 IsEqual 之后、IsRunning 之前；IsSystemMoniker 才是末尾。
            // 顺序已对照 .NET 运行时 System.Runtime.InteropServices.ComTypes.IMoniker 校正。
            [PreserveSig] int IsDirty();
            void Load(object pStm);
            void Save(object pStm, bool fClearDirty);
            void GetSizeMax(out long pcbSize);
            // 参数类型一律写具体的 COM 接口，不要用 object：
            // .NET 10 把 object 形参按 VARIANT 封送，而 IMoniker 的原生签名要的是接口指针，
            // 系统 moniker 会把 VARIANT* 当 IBindCtx* 用，写坏调用方栈后直接 fastfail
            // （0xc0000409，2026-11-18 ClassIsland 2.2 / net10 x86 闪退）。
            void BindToObject(IBindCtx pbc, IMoniker pmkToLeft, ref Guid riidResult, [MarshalAs(UnmanagedType.Interface)] out object ppvResult);
            void BindToStorage(IBindCtx pbc, IMoniker pmkToLeft, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppvObj);
            void Reduce(IBindCtx pbc, int dwReduceHowFar, ref IMoniker ppmkToLeft, out IMoniker ppmkReduced);
            void ComposeWith(IMoniker pmkRight, bool fOnlyIfNotGeneric, out IMoniker ppmkComposite);
            void Enum(bool fForward, out IEnumMoniker ppenumMoniker);
            void IsEqual(IMoniker pmkOtherMoniker);
            void Hash(out int pdwHash);
            void IsRunning(IBindCtx pbc, IMoniker pmkToLeft, IMoniker pmkNewlyRunning);
            void GetTimeOfLastChange(IBindCtx pbc, IMoniker pmkToLeft, out System.Runtime.InteropServices.ComTypes.FILETIME pFileTime);
            void Inverse(out IMoniker ppmk);
            void CommonPrefixWith(IMoniker pmkOther, out IMoniker ppmkPrefix);
            void RelativePathTo(IMoniker pmkOther, out IMoniker ppmkRelPath);
            [PreserveSig] int GetDisplayName(IBindCtx? pbc, IMoniker? pmkToLeft, out IntPtr ppszDisplayName);
            // HRESULT 失败时 out 里是垃圾指针，交给 marshaler 翻译就是 0xc0000005，所以自己看。
            void ParseDisplayName(IBindCtx pbc, IMoniker pmkToLeft, [MarshalAs(UnmanagedType.LPWStr)] string pszDisplayName, out int pchEaten, out IMoniker ppmkOut);
            void IsSystemMoniker(out int pdwMksys);
        }

        [ComImport, Guid("0000000e-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IBindCtx
        {
        }

        // Both Office and WPS expose the presentation application under one of these.
        static readonly string[] MonikerProgIds = { "PowerPoint.Application", "Kwpp.Application", "WPP.Application" };

        /// <summary>
        /// ROT 遍历重新开启（2026-11-08，修 issue #1：PowerPoint LTSC 2408 64 位识别不到课件）。
        /// 2026-10-24 关掉它，是因为当时手写的 IMoniker vtable 错位，GetDisplayName 实际调到了
        /// 别的方法 → coreclr.dll +0x2fdc 访问冲突。根因是把 Hash 误当成"最后一个"挪到了末尾；
        /// 正确位置在 IsEqual 之后、IsRunning 之前（见上方 IMoniker 声明，已对照 .NET
        /// ComTypes.IMoniker 校正）。槽位对齐后 GetDisplayName 落在真正的槽位上，ROT 遍历安全。
        /// 只走 GetActiveObject 在 LTSC / 点击运行版 Office 上会 "nothing answered"——老师开着
        /// 课件却附着不上，卡片永远停在 "PowerPoint / 正在识别课件…"。必须靠 ROT 枚举择优附着。
        /// 万一某台机器仍崩，可临时改回 false 退守 GetActiveObject（但会重现 issue #1）。
        /// </summary>
        static readonly bool RotWalkEnabled = true;
        static readonly string[] LiveProgIds = { "PowerPoint.Application", "Kwpp.Application", "WPP.Application", "wpp.Application" };

        /// <summary>
        /// 只认这两个进程是"演示软件"（见 SuiteIsRunning 的注释：WPS 的常驻进程一律不认，
        /// 否则卡片永远关不掉）。
        /// </summary>
        static readonly string[] SuiteProcessNames = { "POWERPNT", "wpp" };

        /// <summary>
        /// 演示窗口的窗口类名（2026-10-15 实测：PowerPoint 365 是 `PPTFrameClass`，放映窗口是
        /// `screenClass`；WPS 演示 12.1 是 `PP12FrameClass`）。见 SuiteOnScreen。
        /// </summary>
        static readonly string[] SuiteWindowClasses = { "PPTFrameClass", "PP12FrameClass", "screenClass" };

        /// <summary>
        /// 2026-10-17 实测（用户报「关掉 PPT 再打开，插件要好几十秒才响应」时顺手枚举了本机窗口）：
        /// 现在这版 WPS 的文档/放映窗口是 Qt 做的，类名 `Qt5QWindowIcon`，而且**主进程是 wps.exe**
        /// （枚举结果：wps.exe / wpscloudsvr.exe，一个 wpp.exe 都没有）。这个类名太通用，所以只在
        /// "窗口属于演示软件进程"时才认（见 IsSuiteFrame），免得别的 Qt 程序把卡片勾出来。
        /// </summary>
        static readonly string[] SuiteQtFrameClasses = { "Qt5QWindowIcon" };

        /// <summary>
        /// 老师此刻正在用的是哪个套件（"WPS" / "PowerPoint" / 空）。两个套件都装着时，
        /// 跳页兜底要用同一个：2026-11-15 实测，WPS 的老师点「接着讲」，Launch 先试
        /// PowerPoint.Application，结果真的拉起了微软 PowerPoint 去放这份课件。
        /// 判据只用窗口（类名 + 进程名 + 标题里的课件扩展名），不碰 COM，几十微秒。
        /// </summary>
        public static string OnScreenSuite()
        {
            if (!PlatformGuard.IsWindows) { PlatformGuard.Announce("ppt-bridge:on-screen-suite"); return ""; }
            string kind = "";
            EnumWindowsProc cb = delegate (IntPtr h, IntPtr lparam)
            {
                try
                {
                    if (!IsWindowVisible(h)) return true;
                    var cls = new StringBuilder(64);
                    GetClassNameW(h, cls, cls.Capacity);
                    string c = cls.ToString();
                    var txt = new StringBuilder(512);
                    GetWindowTextW(h, txt, txt.Capacity);
                    uint pid;
                    GetWindowThreadProcessId(h, out pid);
                    string proc = "";
                    try
                    {
                        using (var p = System.Diagnostics.Process.GetProcessById((int)pid))
                            proc = p.ProcessName;
                    }
                    catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接操作", __ex, LogLevel.Debug); }

                    bool wps = c == "PP12FrameClass"
                               || proc.Equals("wpp", StringComparison.OrdinalIgnoreCase)
                               || (proc.Equals("wps", StringComparison.OrdinalIgnoreCase)
                                   && DocumentFromTitle(txt.ToString()).Length > 0);
                    bool ppt = c == "PPTFrameClass" || proc.Equals("POWERPNT", StringComparison.OrdinalIgnoreCase);
                    if (wps && !ppt) { kind = "WPS"; return false; }
                    if (ppt && !wps) { kind = "PowerPoint"; return false; }
                }
                catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接操作", __ex, LogLevel.Debug); }
                return true;
            };
            try { EnumWindows(cb, IntPtr.Zero); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接操作", __ex, LogLevel.Debug); }
            GC.KeepAlive(cb);
            return kind;
        }

        /// <summary>
        /// 这些进程的窗口才可能是演示窗口。wps.exe 只出现在这里、**不**进 SuiteProcessNames：
        /// 它是开机常驻的（WPS 文字/表格也用），进了进程判据卡片就永远关不掉。
        /// </summary>
        static readonly string[] SuiteWindowOwnerNames = { "POWERPNT", "wpp", "wps" };

        public object? Com { get; private set; }
        public string ProgId { get; private set; }
        readonly string label;

        // 由自动化打开的演示文稿必须一直留着引用，否则 Office 会在垃圾回收时把它关掉。
        object? keepAlive;
        // 同理：Run() 返回的放映窗口引用一被释放，放映就可能自己结束（现象是“刚开映两三秒就没了”）。
        object? keepAliveShow;

        PptBridge(object? com, string progId, string label)
        {
            Com = com; ProgId = progId; this.label = label;
        }

        /// <summary>
        /// 测试用注入点：测试进程自己创建了 PowerPoint 并持有 COM 引用时，可以不经过 ROT 直接使用它。
        /// 生产环境永远为 null —— 插件必须去附着老师正在用的那个实例。
        /// </summary>
        public static PptBridge? TestOverride;

        /// <summary>测试用：把已有的 COM 对象包成 PptBridge。</summary>
        public static PptBridge Wrap(object? com, string progId, string label)
        {
            return new PptBridge(com, progId, label) { AttachMode = "test" };
        }

        public string Label { get { return label; } }

        /// <summary>最近一次拿到放映视图用的路线（诊断用，会写进日志）。</summary>
        public string LastViewRoute { get; private set; } = "";

        /// <summary>
        /// How the connection was made. "rot" = found through the Running Object Table;
        /// "live" = COM handed us a running instance; "created" = COM started/bound the
        /// server. Worth keeping apart, because on some machines the ROT walk returns
        /// nothing at all while COM itself works perfectly.
        /// </summary>
        public string AttachMode { get; private set; } = "";


        /// <summary>
        /// Pick the deck to watch. Prefers whatever is on screen right now, so the plugin keeps
        /// working when a teacher has two decks open or opens one before the other.
        /// </summary>
        public object? FindActivePresentation()
        {
            object? best = null;
            try
            {
                var pres = P(Com, "Presentations");
                int n = AsInt(P(pres, "Count")) ?? 0;
                for (int i = 1; i <= n; i++)
                {
                    var p = PIndex(pres, "Item", i);
                    if (p == null) continue;
                    if (P(p, "SlideShowWindow") != null) return p;   // this one is on screen
                    if (best == null) best = p;
                }
            }
            catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接操作", __ex, LogLevel.Debug); }
            if (best != null) return best;
            try { return P(Com, "ActivePresentation"); } catch { return null; }
        }

        static string ClassifyLabel(string? monikerOrProgId)
        {
            if (monikerOrProgId == null) return "";
            if (monikerOrProgId.IndexOf("Kwpp", StringComparison.OrdinalIgnoreCase) >= 0) return "WPS";
            if (monikerOrProgId.IndexOf("WPP", StringComparison.OrdinalIgnoreCase) >= 0) return "WPS";
            if (monikerOrProgId.IndexOf("wpp", StringComparison.Ordinal) >= 0) return "WPS";
            if (monikerOrProgId.IndexOf("PowerPoint", StringComparison.OrdinalIgnoreCase) >= 0) return "PowerPoint";
            return "unknown";
        }

        /// <summary>
        /// 这个 COM 实例"值不值得用"：
        ///   3 = 打开着**有文件**的课件（FullName 有值）—— 最好的；
        ///   2 = 有课件但都没存过（WPS 一启动自带的"演示文稿1"就是这样）—— 次好；
        ///   1 = 活着，但一个课件都没打开；
        ///   0 = 连 Application.Name 都问不出来（多半是已经死掉的服务器）。
        /// 2026-10-15 实测的坑：原来只拿"第一个答话的实例"，而老师双击文件打开课件的是**新**实例，
        /// 先答话的却可能是个空壳（或者只是张空白新稿）。插件于是对着它问一辈子，老师看到的就是
        /// "打开 PPT 了，屏幕上什么都没有"。
        /// </summary>
        static int ScoreInstance(object? com)
        {
            if (com == null) return 0;
            bool alive = P(com, "Name") != null || P(com, "Presentations") != null;
            if (!alive) return 0;

            var presos = P(com, "Presentations");
            int n = presos == null ? 0 : (AsInt(P(presos, "Count")) ?? 0);
            if (n > 0) return HasFileBackedDeck(com, presos, n) ? 3 : 2;

            // 没有 Presentations 但正在放映（个别版本/时机下会这样），也算好实例。
            var wins = P(com, "SlideShowWindows");
            if (wins != null && (AsInt(P(wins, "Count")) ?? 0) > 0) return 3;

            return 1;
        }

        /// <summary>
        /// 这些文稿里有没有"已经存成文件"的那一份。两个坑都要绕：
        ///   1) FullName 非空 ≠ 有文件 —— 实测 WPS 对没存过的空白稿也塞了个显示名（"演示文稿1"），
        ///      所以必须是**像路径**的字符串；
        ///   2) ActivePresentation 挂在 **Application** 上，不在 Presentations 集合上 —— 只查集合的话，
        ///      PowerPoint 里明明开着的真课件会被算成"空白稿"（评分 2），插件就不再去找对的那个实例了。
        ///      （2026-10-15 实测：PowerPoint 那次评分确实是 2，改成从 app 上取才对。）
        /// </summary>
        static bool HasFileBackedDeck(object? app, object? presos, int count)
        {
            if (LooksLikePath(P(P(app, "ActivePresentation"), "FullName") as string)) return true;
            for (int i = 1; i <= count; i++)
            {
                var one = PIndex(presos, "Item", i);
                if (LooksLikePath(P(one, "FullName") as string)) return true;
            }
            return false;
        }

        /// <summary>
        /// 像不像"磁盘上的路径"（C:\... 、\\server\... 或含 / 的 Unix 风格）而不是一个显示名。
        /// 公开出来是给引擎用的：WPS 演示刚启动时会自带一份没存过的空白稿，FullName 是"演示文稿1"
        /// 这种显示名 —— 那不是老师要讲的课件，卡片不该拿它当"有课件"（用户 2026-10-15 要求：
        /// 这种情况下应该显示"等待打开课件"）。
        /// </summary>
        public static bool LooksLikePath(string? s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            if (s.Length >= 3 && s[1] == ':') return true;          // C:\...
            if (s.StartsWith("\\\\", StringComparison.Ordinal)) return true;   // UNC
            return s.IndexOf('/') >= 0;
        }

        /// <summary>这个实例现在的"值不值得用"评分，见 <see cref="ScoreInstance"/>。引擎靠它决定要不要换实例。</summary>
        public int DeckScore { get { return ScoreInstance(Com); } }

        /// <summary>
        /// 找出"最值得用"的演示实例：先把 ROT 里的匹配项**全部** bind 一遍（WPS 常见同时注册好几个，
        /// 不同 ProgID 甚至可能是不同实例），谁打开着课件就用谁；都没有课件时，退而求其次用一个活着的
        /// 实例（至少能读放映状态）。找不到任何活实例才返回 false。
        /// </summary>
        static bool TryFindBestInstance(out object? com, out string? moniker, out string? progId, out bool fromRot)
        {
            com = null; moniker = null; progId = null; fromRot = false;
            // 平台护栏：ROT（GetRunningObjectTable / moniker）是 Windows COM 的东西。
            if (!PlatformGuard.IsWindows) { PlatformGuard.Announce("ppt-bridge:find-instance"); return false; }
            int best = 0;

            if (RotWalkEnabled)
            {
            IBindCtx? ctx = null; IRunningObjectTable? rot = null; IEnumMoniker? en = null;
                try
                {
                    if (CreateBindCtx(0, out ctx) != 0) return false;
                    if (GetRunningObjectTable(0, out rot) != 0) return false;
                    rot.EnumRunning(out en);
                    if (en == null) return false;

                    var monikers = new IMoniker[1];
                    var fetched = IntPtr.Zero;
                    while (en.Next(1, monikers, fetched) == 0 && monikers[0] != null)
                    {
                        try
                        {
                            string? name = null;
                            name = MonikerName(monikers[0], ctx);
                            if (string.IsNullOrEmpty(name)) continue;

                            bool interesting = false;
                            foreach (var pid in MonikerProgIds)
                                if (name.IndexOf(pid, StringComparison.OrdinalIgnoreCase) >= 0) { interesting = true; break; }
                            if (!interesting) continue;

                            object? o = null;
                            try { rot.GetObject(monikers[0], out o); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接操作", __ex, LogLevel.Debug); }
                            if (o == null) continue;

                            int s = ScoreInstance(o);
                            if (s > best)
                            {
                                // 换赢家时先把上一个赢家放掉：它是我们 bind 出来的 RCW，
                                // 一直钉着的话 PowerPoint 关掉课件后进程仍然退不干净。
                                DropCandidate(com, o);
                                best = s; com = o; moniker = name; progId = name; fromRot = true;
                                if (best >= 2) return true;   // 已经找到开着课件的实例，不用再找了
                            }
                            else
                            {
                                // 落选的候选同样要放掉，否则 ROT 里每个演示实例都留一个 RCW。
                                DropCandidate(o, com);
                            }
                        }
                        finally
                        {
                            // 每一轮都必须放掉 moniker。以后台每 2 s 重连一次算，漏掉的
                            // moniker 引用计数会一直堆到宿主重启（PPT 退出后 ROT 项还在）。
                            try { if (monikers[0] != null) Marshal.ReleaseComObject(monikers[0]); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接操作", __ex, LogLevel.Debug); }
                            System.Array.Clear(monikers, 0, 1);   // 等价于置 null，只是不写 null 字面量
                        }
                    }
                }
                catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接操作", __ex, LogLevel.Debug); }
                finally
                {
                    if (en != null) try { Marshal.ReleaseComObject(en); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接操作", __ex, LogLevel.Debug); }
                    if (rot != null) try { Marshal.ReleaseComObject(rot); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接操作", __ex, LogLevel.Debug); }
                    if (ctx != null) try { Marshal.ReleaseComObject(ctx); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接操作", __ex, LogLevel.Debug); }
                }

            }

            if (best >= 2) return true;

            // GetActiveObject：WPS 会用多个 ProgID 注册，不同的 ProgID 可能就是不同的实例。
            foreach (var pid in LiveProgIds)
            {
                try
                {
                    Guid clsid;
                    if (CLSIDFromProgID(pid, out clsid) != 0) continue;
                    object o;
                    GetActiveObject(ref clsid, IntPtr.Zero, out o);
                    if (o == null) continue;
                    int s = ScoreInstance(o);
                    if (s > best)
                    {
                        DropCandidate(com, o);
                        best = s; com = o; moniker = null; progId = pid; fromRot = false;
                        if (best >= 2) return true;
                    }
                    else
                    {
                        DropCandidate(o, com);
                    }
                }
                catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接操作", __ex, LogLevel.Debug); }
            }

            // 一个活实例都没有（ROT 空、GetActiveObject 全失败）→ 调用方按"没挂上"处理。
            return best >= 1;
        }

        /// <summary>
        /// List every moniker in the Running Object Table. Written because a live slideshow
        /// once produced "no presentation app in the ROT" and guessing why is a waste of
        /// everyone's time -- this prints the ground truth.
        /// </summary>
        public static string DumpRot()
        {
            // 平台护栏：纯诊断输出，非 Windows 直接给一句说明，不去碰 ROT。
            if (!PlatformGuard.IsWindows) { PlatformGuard.Announce("ppt-bridge:dump-rot"); return "platform: skipped (non-windows) ppt-bridge:dump-rot"; }
            // RotWalkEnabled 关闭时只报状态、不碰 moniker（见 RotWalkEnabled 的注释）。
            if (!RotWalkEnabled) return "ROT walk disabled (RotWalkEnabled=false)";
            var sb = new StringBuilder();
            IBindCtx? ctx = null; IRunningObjectTable? rot = null; IEnumMoniker? en = null;
            try
            {
                if (CreateBindCtx(0, out ctx) != 0) return "CreateBindCtx failed";
                if (GetRunningObjectTable(0, out rot) != 0) return "GetRunningObjectTable failed";
                rot.EnumRunning(out en);
                if (en == null) return "EnumRunning returned null";
                var monikers = new IMoniker[1];
                var fetched = IntPtr.Zero;
                int i = 0;
                while (en.Next(1, monikers, fetched) == 0 && monikers[0] != null)
                {
                    try
                    {
                        i++;
                        string? name = null;
                        name = MonikerName(monikers[0], ctx);
                        // 只打名字，不对 moniker 调 rot.GetObject：DumpRot 是纯诊断，取 RCW 只会徒增引用 churn。
                        // （2026-10-24 崩溃栈顶虽是 GetObject，但真因是 IRunningObjectTable vtable 错位——
                        //   GetObject 落到了 GetTimeOfLastChange 槽位，已在接口声明处校正，不是"文件 moniker"的锅。）
                        sb.AppendLine("[" + i + "] " + name);
                    }
                    finally
                    {
                        try { if (monikers[0] != null) Marshal.ReleaseComObject(monikers[0]); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接操作", __ex, LogLevel.Debug); }
                        System.Array.Clear(monikers, 0, 1);   // 等价于置 null，只是不写 null 字面量
                    }
                }
                sb.AppendLine("(" + i + " moniker(s) total)");
            }
            catch (Exception ex) { sb.AppendLine("ROT dump failed: " + ex.GetType().Name + " " + ex.Message); }
            finally
            {
                if (en != null) try { Marshal.ReleaseComObject(en); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接操作", __ex, LogLevel.Debug); }
                if (rot != null) try { Marshal.ReleaseComObject(rot); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接操作", __ex, LogLevel.Debug); }
                if (ctx != null) try { Marshal.ReleaseComObject(ctx); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接操作", __ex, LogLevel.Debug); }
            }
            return sb.ToString();
        }
    }
}
