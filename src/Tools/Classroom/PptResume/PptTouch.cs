using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 「PowerPoint 触控优化」的本地存档（%LOCALAPPDATA%\ClassSoftwareHub\ppt-touch.json）。
///
/// <para>
/// ⚠️ 单独一份文件、不和 settings.json 混：这功能将来整个不要了，删掉本文件与
/// <see cref="PptTouch"/> / <c>PptTouchPage</c> 即可，不动用户其它设置。
/// </para>
/// </summary>
public sealed class PptTouchConfig
{
    /// <summary>
    /// 存档路径。**必须与上游逐字节相同**（<c>%LOCALAPPDATA%\ClassSoftwareHub\ppt-touch.json</c>）——
    /// 本仓库的 <see cref="AppPaths.DataDir"/> 正好就是这一层目录（见 Core/ShellConfig.cs），
    /// 所以走统一入口，不再自己拼一遍 LocalApplicationData。
    /// </summary>
    public static readonly string StorePath = Path.Combine(AppPaths.DataDir, "ppt-touch.json");

    /// <summary>总开关。默认**关** —— 实验性功能，改的是全局输入行为。</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// 长按弹出本程序自己的菜单，替代 PowerPoint 原生那个（2026-11-03）。
    /// 默认**开**：总开关本身就是用户主动打开的，这一项再默认关就没意义了。
    /// </summary>
    public bool CustomMenu { get; set; } = true;

    /// <summary>
    /// 额外菜单项的 id 清单（<see cref="PptMenu.Extras"/> 里那些），默认一个都不放 ——
    /// 放映时最常用的就那几项，其余由用户自己按需加。
    /// </summary>
    public List<string> MenuExtras { get; set; } = new();

    public static PptTouchConfig Load()
    {
        try
        {
            if (File.Exists(StorePath))
                return JsonSerializer.Deserialize<PptTouchConfig>(File.ReadAllText(StorePath))
                       ?? new PptTouchConfig();
        }
        catch { /* 存档损坏就退回默认值 */ }

        return new PptTouchConfig();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
            File.WriteAllText(StorePath, JsonSerializer.Serialize(this));
        }
        catch (Exception ex)
        {
            AppLog.Warning("ppttouch", "保存设置失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 改一项配置并立即落盘 + 让钩子生效，返回**改完之后**的配置。
    ///
    /// <para>
    /// 给侧边栏那颗「PPT 触控」按钮用（自上游 dv1.2.1 移植）：它要在不开设置页的前提下
    /// 直接开关这两个功能。返回值就是"实际生效的状态"——调用方拿它回写开关，
    /// 这样保存失败时界面显示的是真状态，而不是用户以为改成了的样子。
    /// </para>
    /// </summary>
    public static PptTouchConfig Update(Action<PptTouchConfig> mutate)
    {
        var cfg = Load();
        mutate(cfg);
        cfg.Save();

        // 立刻让钩子按新配置工作，不必等重启
        PptTouch.ApplyConfig();

        return cfg;
    }
}

/// <summary>
/// PowerPoint 幻灯片放映的「轻点翻页」（需求清单第 2 条，2026-11-01）。
///
/// <para>
/// 来由：教室里用一体机放 PPT，老师习惯像 WPS 那样轻点一下翻页，而 PowerPoint 放映时
/// 只认滑动。上游 PowerPoint-Touch-Assist（CC0）的思路是「轻点就补一个空格键」，
/// 但那样连点视频、音频也会翻页（它自己的 issue #5：「触屏点击视频、音频进行播放时也会翻页」），
/// 媒体根本暂停不下来 —— 需求点名不要这个毛病。
/// </para>
///
/// <para>
/// 现在处理三种手势（2026-11-03 定）：
/// 轻点 → 在落点补一次**原地单击**，让 PowerPoint 自己判断点到了什么
///        （空白处翻页、视频暂停、链接跳转；补空格那套会让媒体点不动，2026-11-03 改掉）；
/// 上下滑 → 补 PageDown / PageUp（对齐 WPS 演示的上下滑换页）；
/// 长按并松手 → 弹出**本程序自己的菜单**（<see cref="PptMenu"/>），取代 PowerPoint 原生的右键菜单；
/// 原触摸消息一律照常放行，不拦截。
/// </para>
///
/// <para>
/// 识别方式：WH_MOUSE_LL 全局鼠标钩子 + 只处理触屏/笔合成出来的鼠标消息
/// （<c>dwExtraInfo</c> 的低 24 位是 0xFF5157），并按「按下与抬起的位移、时长」区分轻点与滑动。
/// 钩子跑在独立线程的消息循环里 —— ⛔ 别放到 UI 线程，钩子回调卡住会拖慢整机输入。
/// </para>
///
/// <para>
/// ⚠️ 移植说明（WinUI → Avalonia）：本文件本来就是**纯 Win32**，与 UI 框架无关，
/// 所以逐行直译；唯一改动的两处是
/// ① 原来的内部类 <c>Native</c> 搬到 <see cref="PptTouchNative"/>（PORTING.md 的 P/Invoke 归口要求）；
/// ② <c>GetDpiForWindow</c> 是 Win10 1607+ 的导出，Win7 上不存在，调用点加了 try/catch。
/// 钩子线程、消息循环、<c>volatile</c> 字段与 <c>Interlocked</c> 的时序一个字没动 ——
/// 那是防重入、防卡键的核心，改了会表现为「翻页按一下动两页」或「按键卡住」。
/// </para>
/// </summary>
public static partial class PptTouch
{
    // ── 判定参数 ──────────────────────────────────────────────

    /// <summary>允许的手指抖动，单位是**DIP**，按放映窗口所在屏幕的缩放换算成像素。</summary>
    private const double TapMaxDip = 16;

    /// <summary>
    /// 光标离目标点多近就算「已经落位」，可以原地点击而不必先移动（像素）。
    ///
    /// <para>
    /// 2026-11-03 加。轻点改成补「原地单击」之后，最怕的就是指针跳一下。
    /// UU 远程本来就把光标同步到手指位置，所以大多数时候距离都是 0 ——
    /// 只要在这个容差内就不发移动，指针一动不动。
    /// </para>
    /// </summary>
    private const int CursorNearPx = 32;

    /// <summary>
    /// 滑动翻页的最小竖直位移（DIP）。2026-11-02 加：WPS 演示里上下滑也能换页，
    /// 这里补同样的手感 —— 手指往上滑下一页、往下滑上一页。
    /// </summary>
    private const double SwipeMinDip = 60;

    /// <summary>
    /// 轻点的时长上限：按下到抬起超过这么久，就不当成轻点。
    ///
    /// <para>
    /// 2026-11-03 定。原来这个数还兼当「长按」的门槛（长按补右键菜单），
    /// 那条路径折腾一晚上没走通（PowerPoint 长按会进激光笔，进去之后注入的右键一律被吞），
    /// 现在长按改由本程序自己弹菜单（<see cref="PptMenu"/>），它只负责把「轻点」摘出去。
    /// </para>
    /// <para>
    /// ⚠️ 不能删掉这个上限：去掉之后「按住两秒再松手」会被当成轻点补一个空格，
    /// 变成长按翻页 —— 那不是任何一方想要的行为。
    /// </para>
    /// </summary>
    private const long TapMaxMs = 400;

    // ── 长按弹菜单（2026-11-03）──────────────────────────────────

    /// <summary>按下超过这么久才可能算长按。和 <see cref="TapMaxMs"/> 之间留一档空隙，两边都不抢。</summary>
    private const long LongPressMinMs = 450;

    /// <summary>
    /// 长按的最长有效时长。按住超过这么久还不松手，就不再当长按 ——
    /// 那是把手指杵在屏幕上没动，弹菜单反而碍事（也避免误把「慢慢挪」判成长按）。
    /// </summary>
    private const long LongPressMaxMs = 2500;

    /// <summary>
    /// 长按允许的抖动（DIP）。比轻点的 <see cref="TapMaxDip"/> 松得多：
    /// 按住不放的时候手指本来就会有位移，远程触屏还会让光标慢慢漂。
    /// </summary>
    private const double LongPressMaxDip = 48;


    // ── 运行状态 ──────────────────────────────────────────────

    private static Thread? _thread;
    private static uint _threadId;
    private static IntPtr _hook;
    private static PptTouchNative.HookProc? _hookProc;
    private static volatile bool _active;
    private static long _taps;

    /// <summary>
    /// 「长按弹本程序菜单」开着吗。**缓存**，启动时读一次 —— 钩子回调里绝不能去读配置文件，
    /// 一次磁盘 IO 就能让全机输入卡一下（钩子超时 300ms 系统就把这次输入丢掉了）。
    /// </summary>
    private static volatile bool _customMenu = true;

    /// <summary>上次记「前台不是放映窗口」诊断日志的时刻，用来限频（2026-11-02）。</summary>
    private static long _lastDiagTick;

    /// <summary>
    /// <c>GetDpiForWindow</c> 的探测结果：0 = 还没问过，1 = 可用，-1 = 该系统没有这个导出（Win7）。
    /// 只在钩子线程读写，不需要同步。
    /// </summary>
    private static int _dpiProbe;

    /// <summary>
    /// 上次收到触摸原始输入的时刻（<see cref="Environment.TickCount"/>）。
    /// 2026-11-02 加：这台机器的触屏驱动把手指当普通鼠标上报（extraInfo=0x0），
    /// 光看鼠标消息分不出手指和鼠标，靠它来补。
    /// </summary>
    private static volatile int _lastTouchTick;

    /// <summary>收触摸 Raw Input 的 message-only 窗口。</summary>
    private static IntPtr _touchHwnd;

    /// <summary>窗口过程委托要存字段，否则被 GC 掉之后窗口一分消息就崩。</summary>
    private static PptTouchNative.WndProcDelegate? _touchWndProc;

    /// <summary>窗口类名在非托管内存里的指针（RegisterClassEx 之后必须一直有效）。</summary>
    private static IntPtr _touchClassName;


    // 当前这次按下的记录（只在钩子线程读写）
    private static bool _tracking;
    private static int _startX;
    private static int _startY;
    private static long _startTick;
    private static double _scale;

    /// <summary>钩子是否已装上（页面用它显示运行状态）。</summary>
    public static bool IsActive => _active;

    /// <summary>本次运行期间由轻点触发的翻页次数。</summary>
    public static long Taps => Interlocked.Read(ref _taps);


    /// <summary>
    /// 发一次按键（真实键盘事件，**不碰鼠标**）。
    ///
    /// <para>
    /// 2026-11-02 加。原来轻点补的是 <c>SendInput</c> 鼠标点击，用户反馈「能看到鼠标替我们点一下」，
    /// 而且比发键多走一次「光标移动到绝对坐标」。上游 PowerPoint-Touch-Assist 也是发空格。
    /// 用 <c>SendInput</c> 而不是 <c>PostMessage</c>：投递的键盘消息有些程序不认，只认真实键盘焦点。
    /// </para>
    /// </summary>
    private static void SendKey(ushort vk) => SendCombo(vk);

    private static void DiagNotSlideshow(IntPtr hwnd)
    {
        var now = Environment.TickCount64;
        if (now - _lastDiagTick < 30_000) return;
        _lastDiagTick = now;

        var cls = new StringBuilder(64);
        PptTouchNative.GetClassName(hwnd, cls, cls.Capacity);
        PptTouchNative.GetWindowThreadProcessId(hwnd, out var pid);

        var path = new StringBuilder(512);
        var size = path.Capacity;
        var handle = PptTouchNative.OpenProcess(PptTouchNative.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle != IntPtr.Zero)
        {
            try { PptTouchNative.QueryFullProcessImageName(handle, 0, path, ref size); }
            finally { PptTouchNative.CloseHandle(handle); }
        }

        AppLog.Info("ppttouch",
            $"收到触屏点击，但前台不是放映窗口：类名「{cls}」，进程「{Path.GetFileName(path.ToString())}」");
    }

    /// <summary>
    /// 触屏 / 笔合成出来的鼠标消息，<c>dwExtraInfo</c> 形如 <c>0xFF5157xx</c>。
    /// </summary>
    private static bool IsTouchOrPen(IntPtr extraInfo) =>
        (extraInfo.ToInt64() & 0xFFFFFF00L) == 0xFF515700L;

    /// <summary>
    /// 前台窗口是 PowerPoint 的全屏放映窗口（窗口类名 <c>screenClass</c>）。
    /// ⚠️ 必须同时核对进程名：只看类名的话，别的程序起个同名窗口就能让本功能乱点。
    /// </summary>
    // 2026-11-28（用户：整机鼠标不动、卡死）：低级鼠标钩子里**不能**做 OpenProcess / 枚举窗口这些活，
    //   一次回调超过系统阈值（默认 1s）Windows 就会挂起**整机鼠标输入**。
    //   这里改成 250ms 定时器提前算好，钩子只读两个 volatile 字段。
    private static System.Threading.Timer? _snapTimer;
    private static volatile IntPtr _snapSlideshow;
    private static volatile bool _snapForeground;
    private static double _snapScale = 1.0;   // 只在 UI/定时器线程写，读的时候容许旧值（volatile 不支持 double）

    /// <summary>钩子专用：读快照，零系统调用。</summary>
    private static bool IsSlideshowForegroundFast()
        => _snapForeground && _snapSlideshow != IntPtr.Zero;

    /// <summary>定时器里刷新快照（250ms 一次，不在钩子线程）。</summary>
    private static void RefreshSlideshowSnapshot()
    {
        try
        {
            if (IsSlideshowForeground(out var hwnd, out var scale))
            {
                _snapSlideshow = hwnd;
                _snapScale = scale;
                _snapForeground = true;
            }
            else
            {
                _snapForeground = false;
            }
        }
        catch { _snapForeground = false; }
    }

    private static bool IsSlideshowForeground(out IntPtr hwnd, out double scale)
    {
        hwnd = PptTouchNative.GetForegroundWindow();
        scale = 1.0;
        if (hwnd == IntPtr.Zero) return false;

        var cls = new StringBuilder(64);
        if (PptTouchNative.GetClassName(hwnd, cls, cls.Capacity) == 0) return false;
        if (!string.Equals(cls.ToString(), "screenClass", StringComparison.OrdinalIgnoreCase)) return false;

        PptTouchNative.GetWindowThreadProcessId(hwnd, out var pid);
        if (!IsPowerPointProcess(pid)) return false;

        // ⚠️ 移植差异：GetDpiForWindow 是 Win10 1607+ 的导出，Win7 上**根本不存在**，
        //    直接调会抛 EntryPointNotFoundException（而且是在钩子回调里，消息会被整条丢掉）。
        //    Win7 只有系统级 DPI，按 100% 算是对的；拿不到就保持 scale = 1.0。
        //    ⚠️ 只缓存「这个系统有没有这个导出」，**不缓存缩放值** —— 放映窗口换到另一块
        //       DPI 不同的显示器时，阈值仍要按那一块屏算（不缓存的话 Win7 上每次触摸抛一次异常，
        //       钩子线程的开销会拖慢整机输入）。
        //
        // ⛔ 这里先做**版本预判**，与 Platform/NativeMethodsUtil.GetScaleForHitTest 同一套写法：
        //    只看 try/catch 的话，Win7 上第一次调用必然抛一次异常才把 _dpiProbe 置 -1；
        //    而这条路径挂在低级鼠标钩子上 —— 钩子回调里抛异常会让系统丢掉这次输入，
        //    代价远大于一次版本判断。先判版本，Win7/8 一次异常都不抛。
        if (_dpiProbe < 0 || !Platform.OsInfo.IsWindows10OrLater)
        {
            scale = 1.0;
        }
        else
        {
            try
            {
                var dpi = PptTouchNative.GetDpiForWindow(hwnd);
                _dpiProbe = 1;
                if (dpi > 0) scale = dpi / 96.0;
            }
            catch (DllNotFoundException) { _dpiProbe = -1; scale = 1.0; }
            catch (EntryPointNotFoundException) { _dpiProbe = -1; scale = 1.0; }
            catch { _dpiProbe = -1; scale = 1.0; }
        }

        return true;
    }

    private static bool IsPowerPointProcess(uint pid)
    {
        if (pid == 0) return false;

        var handle = PptTouchNative.OpenProcess(PptTouchNative.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero) return false;

        try
        {
            var path = new StringBuilder(512);
            var size = path.Capacity;
            if (!PptTouchNative.QueryFullProcessImageName(handle, 0, path, ref size)) return false;

            return string.Equals(Path.GetFileName(path.ToString()), "POWERPNT.EXE",
                                 StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            PptTouchNative.CloseHandle(handle);
        }
    }
}
