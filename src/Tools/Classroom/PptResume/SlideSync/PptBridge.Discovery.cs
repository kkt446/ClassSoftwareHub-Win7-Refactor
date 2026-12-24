// 本文件移植自 ClassSlideSync（MIT License, Copyright (c) 2026 kkt446），原项目见 NOTICE.md。
// PptBridge 拆分：套件发现、连接、启动与诊断（Connect / Suite* / Launch / ConnectDiag）。
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    public sealed partial class PptBridge
    {
        public static PptBridge? Connect()
        {
            // 平台护栏（纵深防御）：非 Windows 上根本没有 COM，Type.GetTypeFromProgID /
            // GetActiveObject 都会抛。正常路径上 Plugin/SessionEngine 的闸门已经拦过了，
            // 这一层保证的是「就算有人绕过闸门直接调 Connect，也只拿到 null、不抛」。
            if (!PlatformGuard.IsWindows) { PlatformGuard.Announce("ppt-bridge:connect"); return null; }

            if (TestOverride != null) return TestOverride;
            // 1) Preferred: walk the ROT and, if that fails, ask GetActiveObject for every ProgID.
            //    It finds Office and WPS without being told which is installed, and it never starts
            //    a second copy of the suite. Crucially it picks the instance that actually has a
            //    deck open (see ScoreInstance): on 2026-10-15 the teacher double-clicked a file,
            //    WPS opened a *new* instance, and "the first instance that answered" was an empty
            //    shell -- so the card never appeared and the teacher saw nothing at all.
            object? com;
            string? moniker;
            string? progId;
            bool fromRot;
            if (TryFindBestInstance(out com, out moniker, out progId, out fromRot))
            {
                string label = fromRot ? ClassifyLabel(moniker) : ClassifyLabel(progId) + " (GetActiveObject)";
                return new PptBridge(com, (fromRot ? moniker : progId) ?? "", label) { AttachMode = fromRot ? "rot" : "live" };
            }

            // 2) Nothing. Deliberately *not* Activator.CreateInstance: that call succeeds by
            //    launching a headless POWERPNT.EXE that the teacher never asked for. It also lies
            //    about reality -- it reports "a presentation suite is here" on a machine where
            //    nobody is presenting. Both Office and WPS are single-instance servers, so if the
            //    teacher really is presenting, step 1 or 2 already found them.
            return null;
        }

        /// <summary>
        /// 桌面上有没有"演示"软件在跑。故意不碰 COM：课表之外的时段，插件要靠这个便宜的检查
        /// 判断"老师是不是自己打开了演示软件"，两秒问一次也不会有负担。
        ///
        /// 名字表**故意**只有两个（用户 2026-10-15 要求把 WPS 那些常驻的家伙排除掉）：
        ///   认：POWERPNT.EXE（Office 365 的 PowerPoint）、wpp.exe（WPS 演示）
        ///   不认：wps.exe（WPS 文字）、et.exe（WPS 表格）、wpspdf.exe、wpsoffice.exe / ksolaunch.exe
        ///         （WPS 首页）、wpscloudsvr.exe（云服务）、transerr.exe（传输助手）、wpscenter.exe ——
        ///         这些是开机就常驻的，认了它们卡片就永远关不掉，老师会以为插件坏了。
        /// </summary>
        public static bool SuiteIsRunning()
        {
            for (int i = 0; i < SuiteProcessNames.Length; i++)
                if (ProcessNamed(SuiteProcessNames[i])) return true;
            return false;
        }

        /// <summary>正在跑的演示软件叫什么（都跑着就优先 WPS 演示，老师这台机器实际用的是它），给卡片当标题用。</summary>
        public static string SuiteName()
        {
            if (ProcessNamed("wpp")) return "WPS 演示";
            if (ProcessNamed("POWERPNT")) return "PowerPoint";
            return "";
        }

        /// <summary>
        /// 老师现在是不是开着演示软件：**进程在**（POWERPNT.EXE / wpp.exe）**或者桌面上有演示窗口**。
        /// 后半个条件不能少：这台机器上 WPS 12.1 把"演示文稿1 - WPS Office"那个窗口挂在 wps.exe 上，
        /// 只按进程名判断时，老师明明开着 PPT，插件却认为演示软件不在（用户 2026-10-15 报的
        /// 「我开 ppt，悬浮窗一次都没打开」就是这条）。窗口类名判据见 SuiteOnScreen。
        /// </summary>
        public static bool SuiteActive()
        {
            return SuiteIsRunning() || SuiteOnScreen();
        }

        /// <summary>
        /// 桌面上有没有**演示窗口**（PowerPoint / WPS 演示）。这里绝对不能只按进程名找 ——
        /// 2026-10-15 在这台机器上实测（WPS 12.1.0.28505）：
        ///   * 真正那个"演示文稿1 - WPS Office"窗口（类名 `PP12FrameClass`）挂在 **wps.exe** 上；
        ///   * `wpp.exe` 只是后台引擎/OLE 服务，它的几十个顶层窗口一个都不是可见的。
        /// 所以判据是**窗口类名**（PowerPoint 用 `PPTFrameClass`，WPS 演示用 `PP12FrameClass`，
        /// 放映窗口是 `screenClass`），再拿"演示软件自己的进程 + 可见窗口"兜底。
        /// 这样 WPS 那堆常驻的家伙（没有窗口的 wps.exe / 云服务 / 传输助手）不会让卡片永远露着。
        /// </summary>
        public static bool SuiteOnScreen()
        {
            bool found = false;
            EnumWindowsProc cb = delegate (IntPtr h, IntPtr lparam)
            {
                if (!IsWindowVisible(h)) return true;
                if (IsSuiteFrame(h)) { found = true; return false; }
                return true;
            };
            try { EnumWindows(cb, IntPtr.Zero); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接探测", __ex, LogLevel.Debug); }
            GC.KeepAlive(cb);
            return found;
        }

        /// <summary>这个可见窗口是不是演示软件的窗口（先看类名，再按"演示软件自己的进程"兜底）。</summary>
        static bool IsSuiteFrame(IntPtr h)
        {
            var sb = new StringBuilder(64);
            try { GetClassNameW(h, sb, sb.Capacity); } catch { return false; }
            string cls = sb.ToString();
            for (int i = 0; i < SuiteWindowClasses.Length; i++)
                if (string.Equals(cls, SuiteWindowClasses[i], StringComparison.Ordinal)) return true;

            uint pid;
            GetWindowThreadProcessId(h, out pid);

            // ⛔⛔ 进程名必须走**缓存**，绝不能每个窗口都 Process.GetProcessById。
            //
            //   实测账（2026-12-08 本机）：SessionEngine 每 250ms 走一步，每步都调 SuiteOnScreen()，
            //   而它对**每一个可见顶层窗口**都构造一次 Process 对象 → OpenProcess + 查映像名 + Dispose。
            //   一台教室机 50~80 个可见窗口时 = 每拍 50~80 次跨进程句柄操作，4 拍/秒
            //   ≈ 每秒 200~300 次、每小时约 100 万次。实测单这一条就吃掉约半个核心
            //   （线程 CPU 25 秒里 13.4 秒），而且**根本不需要**：同一个 pid 的进程名一分钟内不会变。
            //   下面的字典把"pid → 进程名"记下来，TTL 5 秒；窗口查不到才补一次。
            //   这也顺手解决了 Process 对象每次构造带来的 GC 压力（每拍几十个临时对象）。
            string name;
            if (!TryGetProcessNameCached(pid, out name)) return false;

            if (name.Equals("POWERPNT", StringComparison.OrdinalIgnoreCase)
                || name.Equals("wpp", StringComparison.OrdinalIgnoreCase)) return true;
            // 2026-10-17：wps.exe 是新版 WPS 的真正窗口宿主（WPS 文字/表格也在里面）。
            // 只有类名是我们认得的 WPS Qt 主框架时才算它是"演示窗口"——判错的代价只是卡片
            // 多显示一句"正在识别课件…"，判漏的代价是老师开着课件插件却毫不知情。
            if (name.Equals("wps", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < SuiteQtFrameClasses.Length; i++)
                    if (string.Equals(cls, SuiteQtFrameClasses[i], StringComparison.Ordinal)) return true;
            }
            return false;
        }

        /// <summary>pid → 进程名（大小写无关），带 5 秒 TTL。见 <see cref="IsSuiteFrame"/> 里为什么必须有它。</summary>
        /// <remarks>
        /// ⚠️ 用锁而不是 <see cref="System.Collections.Concurrent.ConcurrentDictionary{TKey,TValue}"/>：
        ///    这张表很小（几十项），命中路径只读一次，锁的代价远低于每次分配 ConcurrentDictionary 的节点。
        /// ⚠️ 表的容量也要有上限：pid 会不断新建（每开一个程序就一个新 pid），无上限的话
        ///    一整天下来这张表能涨到上万项。超了就整体清空 —— 清空的代价只是下一次重建，
        ///    比"慢慢泄漏到几 MB"划算得多。
        /// </remarks>
        static readonly Dictionary<uint, (string Name, DateTime At)> ProcNameCache = new();
        const int ProcNameCacheTtlMs = 5000;
        const int ProcNameCacheMax = 512;

        static bool TryGetProcessNameCached(uint pid, out string name)
        {
            name = "";
            if (pid == 0) return false;

            lock (ProcNameCache)
            {
                if (ProcNameCache.TryGetValue(pid, out var hit)
                    && (DateTime.UtcNow - hit.At).TotalMilliseconds < ProcNameCacheTtlMs)
                {
                    // 命中缓存：查不到（空串）也是一种结论，TTL 内不再重查
                    name = hit.Name;
                    return name.Length > 0;
                }
            }

            string resolved;
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById((int)pid);
                resolved = p.ProcessName ?? "";
            }
            catch
            {
                resolved = "";   // 进程已经退出 / 权限不够：记成空串，TTL 内不再重查
            }

            lock (ProcNameCache)
            {
                if (ProcNameCache.Count >= ProcNameCacheMax) ProcNameCache.Clear();
                ProcNameCache[pid] = (resolved, DateTime.UtcNow);
            }

            name = resolved;
            return resolved.Length > 0;
        }

        /// <summary>
        /// 桌面上可见的演示窗口各自“打开的文档名”（从窗口标题里取，不需要 COM）。
        ///
        /// 2026-10-17 用户实测：WPS 打开一个文件的头十几秒里，它的对象模型**接受调用但不回话**，
        /// 于是“这到底是什么课件”全压在 COM 上，卡片只能干等，用户看到的就是
        /// 「一直在识别课件，过十秒才识别出来」。窗口标题是免费的（GetWindowTextW，微秒级），
        /// 拿到文档名就能去台账里翻出“上次讲到第几页”，卡片立刻有内容；COM 回话后再补实时页码。
        /// </summary>
        public static string[] SuiteFrameDocuments()
        {
            var list = new List<string>();
            EnumWindowsProc cb = delegate (IntPtr h, IntPtr lparam)
            {
                try
                {
                    if (!IsWindowVisible(h)) return true;
                    if (!IsSuiteFrame(h)) return true;
                    var sb = new StringBuilder(512);
                    GetWindowTextW(h, sb, sb.Capacity);
                    string doc = DocumentFromTitle(sb.ToString());
                    if (doc.Length > 0 && !list.Contains(doc)) list.Add(doc);
                }
                catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接探测", __ex, LogLevel.Debug); }
                return true;
            };
            try { EnumWindows(cb, IntPtr.Zero); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接探测", __ex, LogLevel.Debug); }
            GC.KeepAlive(cb);
            return list.ToArray();
        }

        /// <summary>从窗口标题里抠出文档名：“测试课件.pptx - WPS Office” → “测试课件.pptx”。</summary>
        static string DocumentFromTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return "";
            int i = title.IndexOf(" - ", StringComparison.Ordinal);
            string head = (i > 0 ? title.Substring(0, i) : title).Trim();
            string[] exts = { ".ppt", ".pptx", ".pptm", ".pps", ".ppsx", ".dps", ".dpt" };
            for (int k = 0; k < exts.Length; k++)
                if (head.EndsWith(exts[k], StringComparison.OrdinalIgnoreCase)) return head;
            return "";
        }

        // ---- 权限（integrity level）诊断：issue #1 残留 + 用户第 4 条 -------------------------
        // ClassIsland 被「以管理员身份启动」抬到 High IL 后，Windows 不让它读普通权限（Medium IL）
        // Office 的 COM ROT：GetActiveObject / ROT 遍历全空，卡片永远停在「正在识别课件…」、
        // 跳转按钮灰死（点了没反应）。跨权限 COM 是系统级禁止，插件绕不过；能做的是把"为什么读不到"
        // 算出来告诉老师，并让按钮仍然有一个有用的动作（切到已开着的课件窗口）。
        const int TOKEN_QUERY = 0x0008;
        const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        const int TokenIntegrityLevel = 25;
        const int SW_RESTORE = 9;

        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr h, int access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool GetTokenInformation(IntPtr token, int cls, IntPtr info, int len, out int retLen);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(int access, bool inherit, uint pid);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr h);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);

        static int IntegrityOfToken(IntPtr token)
        {
            // TOKEN_MANDATORY_LABEL = SID_AND_ATTRIBUTES { PSID Sid; DWORD Attributes; }，
            // 且 GetTokenInformation 会把 SID 本体紧跟在结构体后面一起写回这块缓冲区，
            // 所以缓冲区要留够"结构体 + SID"（实测 x64 需要 28 字节），只给结构体大小会 122 不足。
            int size = 128;
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                int ret;
                if (!GetTokenInformation(token, TokenIntegrityLevel, buf, size, out ret)) return -1;
                IntPtr sid = Marshal.ReadIntPtr(buf);
                if (sid == IntPtr.Zero) return -1;
                // SID 最后一个 subauthority 就是 IL：0x1000 Low / 0x2000 Medium / 0x3000 High。
                byte count = Marshal.ReadByte(sid, 1);
                if (count == 0) return -1;
                return Marshal.ReadInt32(sid, 8 + 4 * (count - 1));
            }
            catch { return -1; }
            finally { Marshal.FreeHGlobal(buf); }
        }

        public static int OurIntegrity()
        {
            if (!PlatformGuard.IsWindows) return -1;
            IntPtr token;
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out token)) return -1;
            try { return IntegrityOfToken(token); }
            finally { CloseHandle(token); }
        }

        static int WindowIntegrity(IntPtr h)
        {
            uint pid;
            GetWindowThreadProcessId(h, out pid);
            if (pid == 0) return -1;
            IntPtr proc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (proc == IntPtr.Zero) return -1;
            try
            {
                IntPtr token;
                if (!OpenProcessToken(proc, TOKEN_QUERY, out token)) return -1;
                try { return IntegrityOfToken(token); }
                finally { CloseHandle(token); }
            }
            finally { CloseHandle(proc); }
        }

        /// <summary>第一个可见的演示主窗口（不需要 COM，跨权限也能拿到标题）。</summary>
        public static bool TryGetSuiteWindow(out IntPtr hwnd, out string title)
        {
            IntPtr found = IntPtr.Zero; string foundTitle = "";
            EnumWindowsProc cb = delegate (IntPtr h, IntPtr l)
            {
                try
                {
                    if (found != IntPtr.Zero) return true;
                    if (!IsWindowVisible(h) || !IsSuiteFrame(h)) return true;
                    var sb = new StringBuilder(512);
                    GetWindowTextW(h, sb, sb.Capacity);
                    found = h; foundTitle = sb.ToString();
                }
                catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接探测", __ex, LogLevel.Debug); }
                return true;
            };
            try { EnumWindows(cb, IntPtr.Zero); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接探测", __ex, LogLevel.Debug); }
            GC.KeepAlive(cb);
            hwnd = found; title = foundTitle;
            return found != IntPtr.Zero;
        }

        static string cachedNotice = ""; static DateTime cachedNoticeAt = DateTime.MinValue;
        /// <summary>
        /// 权限不一致导致读不到课件时给老师看的一句话；其余情况返回空串。
        /// 5 秒缓存：引擎每 250ms 问一次，不能每次都去开进程查 token。
        /// </summary>
        public static string IntegrityNotice()
        {
            if (!PlatformGuard.IsWindows) return "";
            if ((DateTime.UtcNow - cachedNoticeAt).TotalSeconds < 5) return cachedNotice;
            cachedNoticeAt = DateTime.UtcNow;
            cachedNotice = "";
            try
            {
                IntPtr h; string title;
                if (!TryGetSuiteWindow(out h, out title)) return cachedNotice;
                int ours = OurIntegrity(), theirs = WindowIntegrity(h);
                if (ours > 0 && theirs > 0 && ours > theirs)
                    cachedNotice = "ClassSoftwareHub 以管理员运行、Office 是普通权限，Windows 禁止跨权限读课件。关掉「以管理员身份启动」后重启 ClassSoftwareHub 即可恢复读页。";
            }
            catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接探测", __ex, LogLevel.Debug); }
            return cachedNotice;
        }

        /// <summary>把已经开着的演示窗口切到前台：读不到 COM 时，卡片按钮仍然有用的兜底动作。</summary>
        public static bool ForegroundSuiteWindow()
        {
            if (!PlatformGuard.IsWindows) return false;
            try
            {
                IntPtr h; string title;
                if (!TryGetSuiteWindow(out h, out title)) return false;
                if (IsIconic(h)) ShowWindow(h, SW_RESTORE);
                SetForegroundWindow(h);
                return true;
            }
            catch { return false; }
        }

        /// <summary>只看进程名（大小写不敏感），给上面几个判断用。</summary>
        static bool ProcessNamed(string name)
        {
            try
            {
                var ps = System.Diagnostics.Process.GetProcessesByName(name);
                if (ps == null || ps.Length == 0) return false;
                // 同上：这批 Process 句柄要还回去（老的写法只看了长度就丢掉，句柄一直挂着）。
                for (int i = 0; i < ps.Length; i++) { try { ps[i].Dispose(); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接探测", __ex, LogLevel.Debug); } }
                return true;
            }
            catch { return false; }
        }

        static readonly string[] PowerPointFirst = { "PowerPoint.Application", "Kwpp.Application", "WPP.Application", "wpp.Application" };
        static readonly string[] WpsFirst = { "Kwpp.Application", "WPP.Application", "wpp.Application", "PowerPoint.Application" };

        /// <summary>
        /// Launch 兜底时按"老师正在用的套件"排先后：WPS 的老师不会被塞给 PowerPoint，
        /// 反之亦然。没有可见套件窗口时保持原顺序（PowerPoint 在前，兼容老机器）。
        /// 2026-11-18 起，设置里明确选了 PowerPoint / WPS 时以设置为准（设置 > 屏幕猜测）。
        /// </summary>
        static string[] LaunchProgIds()
        {
            if (DeckLauncher.Preferred == DeckOpenApp.PowerPoint) return PowerPointFirst;
            if (DeckLauncher.Preferred == DeckOpenApp.Wps) return WpsFirst;
            string suite = OnScreenSuite();
            if (suite == "WPS") return WpsFirst;
            if (suite == "PowerPoint") return PowerPointFirst;
            return LiveProgIds;
        }

        /// <summary>
        /// 老师主动点了卡片上的“从第 N 页开始放映”：这时候可以真的把 PowerPoint 拉起来。
        /// 与 <see cref="Connect"/> 的克制是两回事——Connect 是后台轮询，不能凭空启动一个老师
        /// 根本没要的程序；这里是用户自己按下去的按钮，拉不起来才是 bug。
        /// </summary>
        public static PptBridge? Launch(string filePath)
        {
            // 平台护栏：Launch 会 Type.GetTypeFromProgID + Activator.CreateInstance（COM），
            // 非 Windows 上直接放弃 —— 返回 null，调用方（SessionEngine.DoJump）本来就有
            // 「打不开 PowerPoint」的分支，不会抛。
            if (!PlatformGuard.IsWindows) { PlatformGuard.Announce("ppt-bridge:launch"); return null; }

            if (TestOverride != null) return TestOverride;

            // 也许只是刚启动、还没来得及进 ROT，先按常规路子找一遍。
            var existing = Connect();
            if (existing != null) return existing;

            foreach (var pid in LaunchProgIds())
            {
                try
                {
                    var t = Type.GetTypeFromProgID(pid, false);
                    if (t == null) continue;
                    var com = Activator.CreateInstance(t);
                    if (com == null) continue;
                    var b = new PptBridge(com, pid, ClassifyLabel(pid) + " (启动)") { AttachMode = "launch" };
                    // 起在后台也能放映，但老师看不见窗口会以为程序没打开。
                    b.TrySet(com, "Visible", true);
                    // 刚拉起来的 PowerPoint 头十几秒是“半成品”：COM 对象已经在了，但对象模型还没
                    // 准备好，这时候 Open/Run 都会被它糊弄过去（参见 2026-10-13 13:24 那次：窗口
                    // 开了、课件也开了，就是没进放映）。
                    // 判据必须是“Presentations 取得到、而且 Count 读得出来”。写成 `Count >= 0`
                    // 是个恒真条件：对象模型没就绪时 P(...) 返回 null、AsInt(null) 返回 0，
                    // 于是“等就绪”变成“根本不等”，转头 Open 就报“拿不到 Presentations 集合”
                    // （2026-10-13 22:00 实测 0 ms 就失败）。
                    var ready = WaitFor(() =>
                    {
                        try
                        {
                            var presos = P(com, "Presentations");
                            if (presos == null) return false;
                            return P(presos, "Count") != null;
                        }
                        catch { return false; }
                    }, 60000, 500);
                    if (!ready)
                    {
                        // 60 秒都没就绪：这个应用对象是刚 CreateInstance 出来、已经被设成 Visible 的
                        // 真实例，放在这里直接 continue 就是漏一组 RCW + 一个空进程（老师会看到
                        // "PowerPoint 打开了却什么都没有"，而且关不掉）。必须走 Dispose 收干净。
                        try { b.Dispose(); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接探测", __ex, LogLevel.Debug); }
                        continue;
                    }

                    // 顺手把课件打开：老师点的是“从第 N 页开始放映”，早一点打开就少一次往返。
                    // Office 刚起来时会拒绝调用（0x80010001 之类），所以重试几轮。
                    if (!string.IsNullOrEmpty(filePath) && System.IO.File.Exists(filePath))
                    {
                        for (int i = 0; i < 3; i++)
                        {
                            var oerr = b.OpenDeck(filePath);
                            if (oerr == null) break;
                            System.Threading.Thread.Sleep(1500);
                        }
                    }
                    return b;
                }
                catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接探测", __ex, LogLevel.Debug); }
            }
            return null;
        }

        /// <summary>
        /// 连不上时的定位工具：ROT 里到底有什么、每个 ProgID 的 GetActiveObject 返回什么 HRESULT。
        /// 单独放在这里（而不是测试工程里），因为 P/Invoke 声明必须和真正连接时用的那一份完全一致。
        /// </summary>
        /// <summary>
        /// 等一个条件成立，最多等 timeoutMs 毫秒。COM 刚启动时很多对象是“半成品”，
        /// 只靠 TryCall 是否返回 null 判断不了“好了没有”。
        /// </summary>
        internal static bool WaitFor(Func<bool> ready, int timeoutMs, int stepMs)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try { if (ready()) return true; } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接探测", __ex, LogLevel.Debug); }
                System.Threading.Thread.Sleep(stepMs);
            }
            try { return ready(); } catch { return false; }
        }

        public static string ConnectDiag()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("ROT 行走:");
            try { sb.Append(DumpRot()); }
            catch (Exception ex) { sb.AppendLine("  DumpRot 抛异常: " + ex.GetType().Name + " " + ex.Message); }

            sb.AppendLine("GetActiveObject:");
            foreach (var pid in LiveProgIds)
            {
                try
                {
                    Guid clsid;
                    int hr = CLSIDFromProgID(pid, out clsid);
                    if (hr != 0) { sb.AppendLine("  " + pid + " -> CLSIDFromProgID 失败 0x" + hr.ToString("X8")); continue; }
                    object o;
                    GetActiveObject(ref clsid, IntPtr.Zero, out o);
                    sb.AppendLine("  " + pid + " -> 成功: " + (o == null ? "null" : o.GetType().FullName));
                }
                catch (Exception ex)
                {
                    sb.AppendLine("  " + pid + " -> 失败: " + ex.GetType().Name + " 0x" + ex.HResult.ToString("X8") + " " + ex.Message);
                }
            }
            return sb.ToString();
        }
    }
}
