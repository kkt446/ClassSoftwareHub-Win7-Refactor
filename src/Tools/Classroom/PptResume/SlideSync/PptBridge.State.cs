// 本文件移植自 ClassSlideSync（MIT License, Copyright (c) 2026 kkt446），原项目见 NOTICE.md。
using System;
using System.Runtime.InteropServices;
using System.Text;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    public sealed partial class PptBridge : IDisposable
    {
        // ------------------------------------------------------------------ reading state

        /// <summary>
        /// 拿到"当前放映视图"。2026-10-13 本机 Office16 实测的坑：通过 IDispatch 按名字取
        /// SlideShowWindows.Item(1).View 会拿到 null，而 Presentation.SlideShowWindow.View 可以
        /// ——快照日志里那句 "via Presentation.SlideShowWindow.View" 就是被逼出来的退路。
        /// 早先 GotoSlide 只用第一条路，于是跳页永远返回"拿不到放映视图对象"，而与此同时快照
        /// 却能把页码读得好好的（同一次放映、同一个 COM 对象）。两条路都试，并把成功的路线记下来。
        /// </summary>
        object? ResolveShowView(out string route)
        {
            route = "";
            try
            {
                var windows = P(Com, "SlideShowWindows");
                int n = AsInt(P(windows, "Count")) ?? 0;
                if (n > 0)
                {
                    var w = PIndex(windows, "Item", 1) ?? windows;
                    var v = P(w, "View");
                    if (v != null) { route = "SlideShowWindows.Item(1).View"; return v; }
                    var pres = P(w, "Presentation");
                    if (pres != null)
                    {
                        var win = P(pres, "SlideShowWindow");
                        var v2 = P(win, "View");
                        if (v2 != null) { route = "SlideShowWindows.Item(1).Presentation.SlideShowWindow.View"; return v2; }
                    }
                }
                var active = FindActivePresentation();
                if (active != null)
                {
                    var win2 = P(active, "SlideShowWindow");
                    var v3 = P(win2, "View");
                    if (v3 != null) { route = "ActivePresentation.SlideShowWindow.View"; return v3; }
                }
            }
            catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接状态读取", __ex, LogLevel.Debug); }
            return null;
        }

        public PptSnapshot Snapshot()
        {
            var s = new PptSnapshot { AppFound = true, AppKind = label, ProgId = ProgId };
            try
            {
                var sb = new StringBuilder();
                var windows = P(Com, "SlideShowWindows");
                int n = AsInt(P(windows, "Count")) ?? 0;
                sb.Append("SlideShowWindows=").Append(n).Append("; ");
                if (n <= 0)
                {
                    s.Showing = false;
                    // 没在放映也要说出"打开着哪份课件"：老师刚把课件打开、还没按放映，
                    // 卡片就该显示"上次停在第 N 页"让他一点就接着讲。
                    var open = FindActivePresentation();
                    var openName = P(open, "FullName") as string;
                    if (string.IsNullOrEmpty(openName)) openName = P(open, "Name") as string;
                    s.FilePath = openName ?? "";
                    s.SlideCount = AsInt(P(P(open, "Slides"), "Count")) ?? 0;
                    s.Diag = sb.ToString().TrimEnd() + "; openDeck=" + (string.IsNullOrEmpty(s.FilePath) ? "-" : "yes");
                    return s;
                }

                var w = PIndex(windows, "Item", 1) ?? windows;
                string route;
                var view = ResolveShowView(out route);
                if (view == null) view = P(w, "View");   // 老路子兜底：别让快照因为换个写法而退化
                s.Showing = true;

                // Where the file lives: several routes exist depending on suite and version.
                var pres = P(view, "Presentation") ?? P(w, "Presentation") ?? FindActivePresentation();
                var fullName = P(pres, "FullName") as string;
                if (string.IsNullOrEmpty(fullName)) fullName = P(pres, "Name") as string;
                s.FilePath = fullName ?? "";
                var slides = P(pres, "Slides");
                s.SlideCount = AsInt(P(slides, "Count")) ?? 0;

                // Current slide: try the documented Office member first, then the WPS-shaped
                // alternatives. Which one answered is recorded so the log tells the truth
                // instead of us guessing.
                object? pos = P(view, "CurrentShowPosition");
                string how = "View.CurrentShowPosition";
                if (pos == null)
                {
                    var sl = P(view, "Slide");
                    pos = sl != null ? P(sl, "SlideIndex") : null;
                    how = "View.Slide.SlideIndex";
                }
                if (pos == null)
                {
                    var p2 = P(view, "Presentation") ?? pres;
                    var win2 = P(p2, "SlideShowWindow");
                    var view2 = P(win2, "View");
                    pos = P(view2, "CurrentShowPosition");
                    how = "Presentation.SlideShowWindow.View.CurrentShowPosition";
                }
                if (pos == null)
                {
                    pos = P(view, "State");
                    how = "View.State (unresolved)";
                }
                s.Current = AsInt(pos) ?? 0;
                sb.Append("view=").Append(string.IsNullOrEmpty(route) ? "?" : route).Append("; via ").Append(how);
                s.Diag = sb.ToString();
                return s;
            }
            catch (Exception ex)
            {
                s.Diag = "snapshot failed: " + ex.GetType().Name + " " + ex.Message;
                return s;
            }
        }

        /// <summary>Jump to a slide in whatever presentation is on screen. Returns "" on success.</summary>
        public string GotoSlide(int index, bool resetAnimation)
        {
            LastError = null;
            try
            {
                var windows = P(Com, "SlideShowWindows");
                int n = AsInt(P(windows, "Count")) ?? 0;
                if (n <= 0) return "当前没有正在放映的演示文稿";
                string route;
                var view = ResolveShowView(out route);
                if (view == null) return "拿不到放映视图对象";
                LastViewRoute = route;
                // GotoSlide(Index, ResetSlide): ResetSlide=false resumes the target slide's
                // animation instead of restarting it. msoFalse == 0, msoTrue == -1.
                var r = TryCall(view, "GotoSlide", index, resetAnimation ? -1 : 0);
                if (r == null && LastError != null) return LastError;
                return "";
            }
            catch (Exception ex)
            {
                return ex.GetType().Name + " " + ex.Message;
            }
        }

        /// <summary>
        /// Drive an already-running suite. These exist for the self test and for the classroom
        /// edge case where the deck is open but the show has not started yet; they are not on
        /// the hot path.
        /// </summary>
        public string? OpenDeck(string path)
        {
            LastError = null;
            try
            {
                var presos = P(Com, "Presentations");
                if (presos == null) return "拿不到 Presentations 集合";
                // 最后一个参数 WithWindow 必须是 -1（msoTrue）：无窗口打开的演示文稿不会进入
                // Presentations 集合，也不会出现在 ActivePresentation 里，后面所有调用都找不到它。
                // ReadOnly 用 0（正常打开）：老师点“开始放映”是想接着上课，给他一个只读副本没意义。
                var opened = TryCall(presos, "Open", path, 0, 0, -1);
                if (opened == null) return LastError ?? "Open 失败";
                // 必须留住这个引用：Office 在最后一个自动化引用被释放时会关掉由自动化打开的文档，
                // 表现就是“刚打开放映，两秒后自己结束了”。
                keepAlive = opened;
                return null;
            }
            catch (Exception ex) { return ex.GetType().Name + " " + ex.Message; }
        }

        /// <summary>Start the slideshow for whatever presentation is active.</summary>
        public string? StartShow()
        {
            LastError = null;
            try
            {
                var pres = P(Com, "ActivePresentation");
                if (pres == null)
                {
                    // Nothing active: fall back to the first open deck so a freshly opened file
                    // with no window focus can still be presented.
                    var presos = P(Com, "Presentations");
                    var n = AsInt(P(presos, "Count")) ?? 0;
                    if (n > 0) pres = PIndex(presos, "Item", 1);
                }
                if (pres == null) return "没有打开的演示文稿";
                var settings = P(pres, "SlideShowSettings");
                if (settings == null) return "拿不到 SlideShowSettings";
                var w = TryCall(settings, "Run");
                if (w == null) return LastError ?? "Run 失败";
                keepAliveShow = w;
                return null;
            }
            catch (Exception ex) { return ex.GetType().Name + " " + ex.Message; }
        }

        /// <summary>
        /// 演示软件自己不会抢前台（Windows 前台锁），但我们的进程刚刚接到过老师点卡片的那一下，
        /// 有资格把它抬到最前面，所以这里主动抬两次：一次立刻，一次等放映过渡动画结束之后。
        /// 抬不上来也无所谓——放映窗口本来就是全屏的，只是可能压在浏览器后面。
        /// </summary>
        public static void RaiseShowWindow()
        {
            try
            {
                var h = FindWindowW("screenClass", null);
                if (h != IntPtr.Zero) SetForegroundWindow(h);
            }
            catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接状态读取", __ex, LogLevel.Debug); }
        }

        static void RaiseShowWindowSoon()
        {
            RaiseShowWindow();
            try
            {
                System.Threading.Timer? t = null;
                t = new System.Threading.Timer(_ =>
                {
                    try { RaiseShowWindow(); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接状态读取", __ex, LogLevel.Debug); }
                    finally { try { t?.Dispose(); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接状态读取", __ex, LogLevel.Debug); } }
                }, null, 800, System.Threading.Timeout.Infinite);
            }
            catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接状态读取", __ex, LogLevel.Debug); }
        }

        /// <summary>Pick the deck the teacher means: the exact file first, then whatever is active.</summary>
        public object? FindPresentation(string? path)
        {
            try
            {
                var presos = P(Com, "Presentations");
                int n = AsInt(P(presos, "Count")) ?? 0;
                if (!string.IsNullOrEmpty(path))
                {
                    for (int i = 1; i <= n; i++)
                    {
                        var p = PIndex(presos, "Item", i);
                        var full = P(p, "FullName") as string;
                        if (full != null && string.Equals(full, path, StringComparison.OrdinalIgnoreCase)) return p;
                    }
                }
                var act = P(Com, "ActivePresentation");
                if (act != null) return act;
                if (n > 0) return PIndex(presos, "Item", 1);
            }
            catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接状态读取", __ex, LogLevel.Debug); }
            return null;
        }

        /// <summary>
        /// 放映刚结束时课件停在编辑视图的第几页（1 起，取不到返回 0）。
        /// 2026-10-16 用户第 6 条：老师在最后一面直接结束放映，放映窗口一消失页码就再也问不到了；
        /// 而 PowerPoint/WPS 结束放映后编辑视图会停在这一页，趁收尾的 2 秒窗口把它读回来。
        /// </summary>
        public int EditingSlide()
        {
            try
            {
                var pres = FindPresentation(null);          // 当前活动课件
                var windows = pres == null ? null : P(pres, "Windows");
                var w = windows == null ? null : PIndex(windows, "Item", 1);
                var view = w == null ? null : P(w, "View");
                var slide = view == null ? null : P(view, "Slide");
                return AsInt(P(slide, "SlideIndex")) ?? 0;
            }
            catch { return 0; }
        }

        object? TrySet(object? target, string name, object? value)
        {
            if (target == null) return null;
            try
            {
                return target.GetType().InvokeMember(name, System.Reflection.BindingFlags.SetProperty, null, target, new object?[] { value });
            }
            catch (Exception ex)
            {
                LastError = name + "(set): " + (ex.InnerException ?? ex).Message;
                return null;
            }
        }

        /// <summary>
        /// Take the teacher to <paramref name="index"/> whatever state the suite is in: a show that
        /// is already on screen is jumped, a deck that is open but not presenting is started at that
        /// page, and a deck that is not open at all is opened first. Returns "" on success, or a
        /// Chinese reason on failure (which the card shows verbatim).
        /// </summary>
        public string JumpToSlide(int index, bool resetAnimation, string filePath)
        {
            LastError = null;
            if (index <= 0) return "记录里的页码无效";

            // Already presenting: the teacher expects the screen to move right now.
            var windows = P(Com, "SlideShowWindows");
            if ((AsInt(P(windows, "Count")) ?? 0) > 0)
            {
                var g = GotoSlide(index, resetAnimation);
                // 放映窗口刚冒出来时 View 还取不到，别把这当成失败，往下走再等一轮。
                if (g.Length == 0 || g != "拿不到放映视图对象")
                {
                    if (g.Length == 0) RaiseShowWindowSoon();
                    return g;
                }
            }

            // Open but not presenting (or not open at all): start the show at the saved page.
            var pres = FindPresentation(filePath);
            if (pres == null && !string.IsNullOrEmpty(filePath) && System.IO.File.Exists(filePath))
            {
                // “拿不到 Presentations 集合”多半只是 Office 还没准备好，不要立刻判死刑。
                string? oerr = null;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    oerr = OpenDeck(filePath);
                    if (oerr == null) break;
                    if (oerr != "拿不到 Presentations 集合") break;
                    System.Threading.Thread.Sleep(1500);
                }
                if (oerr != null) return "打不开课件：" + oerr;
                pres = FindPresentation(filePath);
            }
            if (pres == null) return "没有打开的课件";

            // 课件刚打开时 Slides 还是空的；这时 Run() 会起一个空放映，屏幕上什么都不出现。
            WaitFor(() => (AsInt(P(P(pres, "Slides"), "Count")) ?? 0) > 0, 10000, 250);

            // 2026-10-13 实测（本机 Office16）：只要在 Run() 之前给 SlideShowSettings.StartingSlide
            // 赋过值，Run() 就再也起不来放映——SlideShowWindows.Count 恒为 0，屏幕上什么都不出现。
            // 证据（同一台机器、同一份课件、连续三次）：
            //   U1 全新实例 + StartingSlide=4 + Run            -> maxWins=0
            //   U2 全新实例 + Run（不碰 StartingSlide）        -> maxWins=1 pos=1，Exit 后再 Run 仍 maxWins=1
            //   T2/T3 先 Run 成功、Exit 之后设 StartingSlide 再 Run -> maxWins=0
            // 所以这里绝不设 StartingSlide：先 Run()，再由下面的 GotoSlide 在 200ms 内跳到目标页。
            // 宁可让第 1 页闪一下，也不能让放映根本起不来。
            var settings = P(pres, "SlideShowSettings");
            if (settings == null) return "拿不到 SlideShowSettings";

            string last = "放映没有起来";
            for (int attempt = 0; attempt < 2; attempt++)
            {
                // 已经在放映就别再 Run() 一次：PowerPoint 会直接报错，反而把状态行弄成失败。
                var w0 = P(Com, "SlideShowWindows");
                if ((AsInt(P(w0, "Count")) ?? 0) <= 0 && TryCall(settings, "Run") == null)
                    return LastError ?? "Run 失败";
                // A show window takes a few seconds to appear on a freshly launched PowerPoint
                // (13:24 实测：Run() 之后 2 秒内什么都没有，窗口十秒后才稳定)。
                if (WaitFor(() =>
                    {
                        var w = P(Com, "SlideShowWindows");
                        if ((AsInt(P(w, "Count")) ?? 0) <= 0) return false;
                        last = GotoSlide(index, resetAnimation);
                        return last.Length == 0;
                    }, 9000, 200)) { RaiseShowWindowSoon(); return ""; }
                if (!last.StartsWith("拿不到") && !last.StartsWith("放映没有")) return last;
            }
            return last;
        }

        /// <summary>End the show that is on screen.</summary>
        public string ExitShow()        {
            LastError = null;
            try
            {
                var windows = P(Com, "SlideShowWindows");
                int n = AsInt(P(windows, "Count")) ?? 0;
                if (n <= 0) return "当前没有放映";
                var w = PIndex(windows, "Item", 1) ?? windows;
                var view = P(w, "View");
                if (view == null) return "拿不到放映视图";
                TryCall(view, "Exit");
                return LastError ?? "";
            }
            catch (Exception ex) { return ex.GetType().Name + " " + ex.Message; }
        }

        /// <summary>Dump every property we know of, so an unknown suite can be mapped.</summary>
        public string Dump()
        {
            var sb = new StringBuilder();
            sb.AppendLine("progId        : " + ProgId + "   (" + label + ")");
            void Line(string k, object? v) { sb.AppendLine(k.PadRight(14) + ": " + (v == null ? "<null>" : v.ToString())); }
            Line("Name", P(Com, "Name"));
            Line("Version", P(Com, "Version"));
            Line("Path", P(Com, "Path"));
            Line("Visible", P(Com, "Visible"));
            var pres = P(Com, "ActivePresentation");
            Line("ActivePresentation.FullName", P(pres, "FullName"));
            var presos = P(Com, "Presentations");
            Line("Presentations.Count", P(presos, "Count"));
            var w = P(Com, "SlideShowWindows");
            int n = AsInt(P(w, "Count")) ?? 0;
            Line("SlideShowWindows.Count", n);
            if (n > 0)
            {
                var win = PIndex(w, "Item", 1);
                var view = P(win, "View");
                Line("  Window.Caption", P(win, "Caption"));
                Line("  Window.HWND", P(win, "HWND"));
                Line("  View.State", P(view, "State"));
                Line("  View.CurrentShowPosition", P(view, "CurrentShowPosition"));
                var sl = P(view, "Slide");
                Line("  View.Slide.SlideIndex", P(sl, "SlideIndex"));
                Line("  View.Slide.Name", P(sl, "Name"));
                var vpres = P(view, "Presentation");
                Line("  View.Presentation.FullName", P(vpres, "FullName"));
                Line("  View.Presentation.Slides.Count", P(P(vpres, "Slides"), "Count"));
                Line("  View.Type", P(view, "Type"));
            }
            return sb.ToString();
        }

        public void Dispose()
        {
            // 平台护栏：FinalReleaseComObject 在非 Windows 上会抛（甚至 DllNotFound）。
            // 这个桥在 Linux 上根本不该存在，这里只保证「就算存在，Dispose 也不炸」。
            if (!PlatformGuard.IsWindows) { PlatformGuard.Announce("ppt-bridge:dispose"); return; }
            // 2026-10-16 用户第 5 条（上完课关 WPS 时直接卡死）：这里原来只释放了 Com。
            // keepAlive / keepAliveShow 这两个"防止 Office 顺手关掉自动化文档"的引用一直挂着，
            // 每丢一次桥就漏一组 RCW；而 WPS 退出时要等所有外部客户端放手，于是它自己关不掉。
            Release(ref keepAliveShow);
            Release(ref keepAlive);
            try { if (Com != null && Marshal.IsComObject(Com)) Marshal.FinalReleaseComObject(Com); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接状态读取", __ex, LogLevel.Debug); }
            Com = null;

            // 2026-10-17：这里原来跟着一句 GC.Collect() + WaitForPendingFinalizers() 想催终结器。
            // 强回收本身没必要（FinalReleaseComObject 已经把引用计数打到 0，COM 服务器当场就知道
            // 客户端走了，不用等 GC），而且它把 NativeOverlayCard 的 WndProc 委托一起收走了 ——
            // 事件日志：A callback was made on a garbage collected delegate of type
            // …NativeOverlayCard+WndProcDelegate::Invoke（at DispatchMessage / Run），
            // 运行时直接 FailFast，把 ClassIsland.Desktop 整个进程带崩。所以强回收不再做。
        }

        /// <summary>
        /// 放手一个"我们 bind 出来、但没要"的 COM 对象。用 ReleaseComObject（只减一次引用计数）
        /// 而不是 FinalReleaseComObject：ROT 里两个 moniker 可能指向同一个应用实例，这时
        /// rot.GetObject / GetActiveObject 交回来的是**同一个** RCW，强释放会把已经选中的
        /// 那个一起打死（之后跳页报 "RCW 已断开"）。keep 是被保留者，同一个对象就别动。
        /// </summary>
        /// <summary>安全取 moniker 显示名：HRESULT 失败返回空串，绝不把 out 里的垃圾指针交给 marshaler。</summary>
        static string MonikerName(IMoniker mk, IBindCtx? ctx)
        {
            IntPtr p = IntPtr.Zero;
            try
            {
                int hr = mk.GetDisplayName(ctx, null, out p);
                return (hr == 0 && p != IntPtr.Zero) ? (Marshal.PtrToStringUni(p) ?? "") : "";
            }
            catch (Exception) { return ""; }
            finally { if (p != IntPtr.Zero) { try { Marshal.FreeCoTaskMem(p); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接状态读取", __ex, LogLevel.Debug); } } }
        }

        static void DropCandidate(object? o, object? keep)
        {
            // 平台护栏：ReleaseComObject 只在 Windows 上有意义。
            if (!PlatformGuard.IsWindows) { PlatformGuard.Announce("ppt-bridge:drop-candidate"); return; }
            if (o == null || ReferenceEquals(o, keep)) return;
            try { if (Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接状态读取", __ex, LogLevel.Debug); }
        }

        static void Release(ref object? o)
        {
            // 平台护栏：非 Windows 上不存在 RCW，直接摘掉引用即可（不给 marshaler 机会抛）。
            if (!PlatformGuard.IsWindows) { PlatformGuard.Announce("ppt-bridge:release"); o = null!; return; }
            if (o == null) return;
            try { if (Marshal.IsComObject(o)) Marshal.FinalReleaseComObject(o); } catch (Exception __ex) { AppLog.Catch("ppt", "PPT 桥接状态读取", __ex, LogLevel.Debug); }
            o = null;
        }
    }
}
