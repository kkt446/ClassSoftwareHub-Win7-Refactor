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
/// PptTouch 的**放映窗口发现与输入基础**：查找放映窗口、诊断窗口列表、启停、前台强制、发送组合键和键输入构造。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public static partial class PptTouch
{
    /// <summary>当前是不是有 PowerPoint 在全屏放映（页面定时刷新状态用）。</summary>
    public static bool IsSlideshowShowing() => FindSlideshowWindow() != IntPtr.Zero;

    /// <summary>
    /// 找 PowerPoint 的放映窗口，**不要求它是前台**。
    ///
    /// <para>
    /// 2026-11-02 修：原来这里用 <c>GetForegroundWindow()</c> 判断，可用户必须切到本程序
    /// 才能看到这行状态 —— 一切过来 PPT 就丢了前台，于是永远显示「未检测到放映」。
    /// 改成枚举所有可见顶层窗口找 <c>screenClass</c>（PowerPoint 放映窗口的类名）。
    /// </para>
    /// <para>
    /// ⚠️ 枚举回调不能抛异常（会穿过 native 边界），一律就地吞掉。
    /// </para>
    /// </summary>
    private static IntPtr FindSlideshowWindow()
    {
        var found = IntPtr.Zero;

        try
        {
            PptTouchNative.EnumWindows((hwnd, _) =>
            {
                try
                {
                    if (!PptTouchNative.IsWindowVisible(hwnd)) return true;

                    var cls = new StringBuilder(64);
                    if (PptTouchNative.GetClassName(hwnd, cls, cls.Capacity) == 0) return true;
                    if (!string.Equals(cls.ToString(), "screenClass", StringComparison.OrdinalIgnoreCase))
                        return true;

                    PptTouchNative.GetWindowThreadProcessId(hwnd, out var pid);
                    if (!IsPowerPointProcess(pid)) return true;

                    found = hwnd;
                    return false;   // 找到了，停止枚举
                }
                catch
                {
                    return true;
                }
            }, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            AppLog.Exception("ppttouch", ex, "枚举 PowerPoint 放映窗口");
        }

        return found;
    }

    /// <summary>
    /// 诊断：把当前所有可见的 PowerPoint 窗口类名写进日志（30 秒最多一次）。
    /// 2026-11-02 加 —— 状态显示「未检测到放映」时，日志里能直接看到 PPT 现在是什么窗口，
    /// 省得靠猜（放映窗口是 screenClass，编辑窗口是 PPTFrameClass）。
    /// </summary>
    public static void DescribePowerPointWindows()
    {
        var now = Environment.TickCount64;
        if (now - _lastDiagTick < 30_000) return;
        _lastDiagTick = now;

        var list = new List<string>();

        try
        {
            PptTouchNative.EnumWindows((hwnd, _) =>
            {
                try
                {
                    if (!PptTouchNative.IsWindowVisible(hwnd)) return true;

                    PptTouchNative.GetWindowThreadProcessId(hwnd, out var pid);
                    if (!IsPowerPointProcess(pid)) return true;

                    var cls = new StringBuilder(64);
                    PptTouchNative.GetClassName(hwnd, cls, cls.Capacity);
                    PptTouchNative.GetWindowRect(hwnd, out var r);
                    list.Add($"{cls}（{r.Right - r.Left}×{r.Bottom - r.Top}）");
                }
                catch (Exception __ex) { AppLog.Catch("ppt", "PptTouch.Discovery", __ex, LogLevel.Debug); }

                return true;
            }, IntPtr.Zero);
        }
        catch (Exception __ex) { AppLog.Catch("ppt", "PptTouch.Discovery", __ex, LogLevel.Debug); }

        AppLog.Info("ppttouch", list.Count == 0
            ? "未检测到放映：当前没有可见的 PowerPoint 窗口"
            : "未检测到放映：现有 PowerPoint 窗口 " + string.Join("、", list));
    }

    /// <summary>按存档里的开关启动。已开着就什么都不做。</summary>
    public static void Start()
    {
        if (_active) return;

        // 上一次启动失败留下的死线程不算「已经在跑」，重试时要能重新起一个
        if (_thread is { IsAlive: true }) return;
        _thread = null;

        var config = PptTouchConfig.Load();
        _customMenu = config.CustomMenu;
        if (!config.Enabled) return;

        var thread = new Thread(HookThread)
        {
            IsBackground = true,
            Name = "ppttouch-hook",
        };
        _thread = thread;
        thread.Start();

        // 等钩子真正装上再返回：页面点完开关马上读状态，不能还停在「没开」
        // （装失败时线程会自己退出，这里也就不会再等满 1 秒）
        for (var i = 0; i < 100 && thread.IsAlive && !_active; i++) Thread.Sleep(10);

        // 同时起「放映指针类型」轮询（自上游 dv1.2.0）：用 Office COM 读真实指针状态，
        // 这样才能知道用户是不是切到了笔 / 荧光笔 —— 墨迹模式下手指是在画线，
        // 位移轻松越过滑动阈值，光看鼠标消息根本分辨不出来。
        try { PptPointerState.Start(); } catch (Exception ex) { AppLog.Catch("ppttouch", "启动指针状态轮询", ex); }

        // 放映窗快照（钩子只读它，见 RefreshSlideshowSnapshot）
        _snapTimer ??= new System.Threading.Timer(_ => RefreshSlideshowSnapshot(), null, 0, 250);
    }

    /// <summary>卸载钩子。没在跑就直接返回。</summary>
    public static void Stop()
    {
        try { PptPointerState.Stop(); } catch { /* 停不下来不影响卸载钩子 */ }

        var thread = _thread;
        if (thread is null) return;

        var id = _threadId;
        if (id != 0) PptTouchNative.PostThreadMessage(id, PptTouchNative.WM_QUIT, IntPtr.Zero, IntPtr.Zero);

        thread.Join(1000);

        _thread = null;
        _threadId = 0;
        _tracking = false;

        // ⛔ 快照定时器必须一起停掉并释放。
        //    原来只停线程、不动 _snapTimer：用户在设置里关掉 PPT 触控后，
        //    这个 250 ms 定时器还在永远地跑，每拍都要 GetForegroundWindow +
        //    GetClassNameW + GetDpiForWindow 三个 Win32 调用。教室机一开一整天，
        //    关掉的功能不该继续吃 CPU。
        if (_snapTimer is { } timer)
        {
            _snapTimer = null;
            try
            {
                // Dispose(WaitHandle) 会等正在执行的回调结束，避免回调跑在已释放的对象上。
                // ⚠️ 不能在回调线程里调它自己（会死锁），所以这里只是停定时器本身，
                //    回调里已经用 try/catch 兜住，不依赖这个等待。
                timer.Dispose();
            }
            catch { /* 释放失败不影响卸载钩子 */ }
        }
    }

    /// <summary>
    /// 设置页改完开关后叫一声：让「长按弹菜单」的判定立刻跟上，不必重装钩子。
    /// 钩子回调里不读配置文件（一次磁盘 IO 就够拖出钩子超时），只认这个缓存值。
    /// </summary>
    public static void ApplyConfig()
    {
        _customMenu = PptTouchConfig.Load().CustomMenu;
    }

    /// <summary>当前 PowerPoint 放映窗口的句柄；没有放映就返回 <see cref="IntPtr.Zero"/>。</summary>
    public static IntPtr SlideshowWindow() => FindSlideshowWindow();

    /// <summary>
    /// 把某个窗口强行拉到前台。
    ///
    /// <para>
    /// 为什么不能直接 <c>SetForegroundWindow</c>：系统的前台锁只允许「当前前台进程」直接切，
    /// 否则调用会被忽略、只在任务栏闪一下。菜单窗口自己就是前台，从它这里切回 PowerPoint
    /// 属于跨进程切换，正好撞在这条锁上。把两个线程的输入队列临时接起来再切，系统就认了。
    /// </para>
    /// </summary>
    public static void ForceForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;

        try
        {
            if (PptTouchNative.GetForegroundWindow() == hwnd) return;

            var fg = PptTouchNative.GetForegroundWindow();
            var fgThread = fg == IntPtr.Zero ? 0u : PptTouchNative.GetWindowThreadProcessId(fg, out _);
            var self = PptTouchNative.GetCurrentThreadId();

            var attached = fgThread != 0 && fgThread != self
                           && PptTouchNative.AttachThreadInput(self, fgThread, true);
            try
            {
                PptTouchNative.SetForegroundWindow(hwnd);
                PptTouchNative.SetFocus(hwnd);
            }
            finally
            {
                if (attached) PptTouchNative.AttachThreadInput(self, fgThread, false);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warning("ppttouch", "切回放映窗口失败：" + ex.Message);
        }
    }

    /// <summary>把前台还给放映窗口（菜单被点空白处关掉时用，否则下一次触摸会被判定成「前台不是放映」）。</summary>
    public static void RestoreSlideshowForeground()
    {
        var hwnd = FindSlideshowWindow();
        if (hwnd != IntPtr.Zero) ForceForeground(hwnd);
    }

    /// <summary>这个窗口现在是不是前台。注入按键之前的最后一道检查。</summary>
    public static bool IsForeground(IntPtr hwnd) => hwnd != IntPtr.Zero && PptTouchNative.GetForegroundWindow() == hwnd;

    /// <summary>
    /// 按顺序发一次组合键：先依次按下 <paramref name="keys"/>，再倒序抬起。
    /// 例：<c>SendCombo(PptKey.Ctrl, PptKey.S)</c> 就是 Ctrl+S。
    /// </summary>
    public static void SendCombo(params ushort[] keys)
    {
        if (keys.Length == 0) return;

        var list = new List<PptTouchNative.INPUT>(keys.Length * 2);
        foreach (var vk in keys) list.Add(KeyInput(vk, up: false));
        for (var i = keys.Length - 1; i >= 0; i--) list.Add(KeyInput(keys[i], up: true));

        var inputs = list.ToArray();
        var sent = PptTouchNative.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<PptTouchNative.INPUT>());
        if (sent != inputs.Length)
            AppLog.Warning("ppttouch", $"补按键失败（SendInput 返回 {sent}）：{Marshal.GetLastWin32Error()}");
    }

    private static PptTouchNative.INPUT KeyInput(ushort vk, bool up) => new()
    {
        type = PptTouchNative.INPUT_KEYBOARD,
        U = new PptTouchNative.InputUnion
        {
            ki = new PptTouchNative.KEYBDINPUT
            {
                wVk = vk,
                dwFlags = up ? PptTouchNative.KEYEVENTF_KEYUP : 0,
                dwExtraInfo = PptTouchNative.OurInjectedMark,
            },
        },
    };
}
