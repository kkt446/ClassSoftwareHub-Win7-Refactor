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
/// PptTouch 的**全局鼠标钩子与触摸窗口**：消息窗口注册、钩子线程、鼠标消息判定、点击处理、坐标转换。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public static partial class PptTouch
{
    /// <summary>
    /// 建一个 message-only 窗口，向触摸屏设备注册 Raw Input —— 只为知道「刚才有没有手指碰屏幕」。
    ///
    /// <para>
    /// 2026-11-02 加。来由：这台机器的触屏驱动把手指当**普通鼠标**上报（<c>dwExtraInfo=0x0</c>），
    /// 而 PowerPoint 收到这种点击不翻页（触摸带一点细微位移，被它判成拖拽）；鼠标点击却能翻。
    /// 两者在鼠标消息上完全一样，只能另外向设备要触摸事件来区分。
    /// </para>
    /// <para>
    /// ⚠️ 必须在线程自己有消息循环的地方调用（现在在 <see cref="HookThread"/> 里），
    /// 否则 <c>WM_INPUT</c> 没人泵，窗口收不到任何东西。
    /// </para>
    /// </summary>
    private static void EnsureTouchWindow()
    {
        if (_touchHwnd != IntPtr.Zero) return;

        try
        {
            var hInstance = PptTouchNative.GetModuleHandle(null);
            _touchWndProc = TouchWndProc;

            // 类名要一直留在非托管内存里（窗口类靠它索引），进程退出才释放，故意不 free
            _touchClassName = Marshal.StringToHGlobalUni("CshPptTouchRawInput");

            var wc = new PptTouchNative.WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<PptTouchNative.WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_touchWndProc),
                hInstance = hInstance,
                lpszClassName = _touchClassName,
            };
            PptTouchNative.RegisterClassEx(ref wc);

            _touchHwnd = PptTouchNative.CreateWindowEx(
                0, "CshPptTouchRawInput", "", PptTouchNative.WS_POPUP, 0, 0, 0, 0,
                IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);

            if (_touchHwnd == IntPtr.Zero)
            {
                AppLog.Warning("ppttouch", "创建触摸监听窗口失败：" + Marshal.GetLastWin32Error());
                return;
            }

            var devices = new[]
            {
                new PptTouchNative.RAWINPUTDEVICE
                {
                    usUsagePage = PptTouchNative.HID_USAGE_PAGE_DIGITIZER,
                    usUsage = PptTouchNative.HID_USAGE_DIGITIZER_TOUCH_SCREEN,
                    dwFlags = PptTouchNative.RIDEV_INPUTSINK,
                    hwndTarget = _touchHwnd,
                },
            };

            if (PptTouchNative.RegisterRawInputDevices(
                    devices, (uint)devices.Length, (uint)Marshal.SizeOf<PptTouchNative.RAWINPUTDEVICE>()))
            {
                AppLog.Info("ppttouch", "触摸 Raw Input 已注册（用来区分手指与鼠标）");
            }
            else
            {
                AppLog.Warning("ppttouch", "注册触摸 Raw Input 失败：" + Marshal.GetLastWin32Error());
            }
        }
        catch (Exception ex)
        {
            AppLog.Exception("ppttouch", ex, "建立触摸监听");
        }
    }

    private static IntPtr TouchWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == PptTouchNative.WM_INPUT)
        {
            // 只记时刻，给「这条鼠标消息是不是触摸来的」当判据用（见 HandleMouse 的 touched）。
            _lastTouchTick = Environment.TickCount;
        }

        return PptTouchNative.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    // ── 钩子线程 ──────────────────────────────────────────────

    private static void HookThread()
    {
        _threadId = PptTouchNative.GetCurrentThreadId();

        // 先把线程的消息队列建出来：⚠️ 没有队列时 PostThreadMessage(WM_QUIT) 会失败，
        // 用户开关拨得太快的话 Stop() 就停不掉这个线程了。
        PptTouchNative.PeekMessage(out _, IntPtr.Zero, 0, 0, PptTouchNative.PM_NOREMOVE);

        _hookProc = OnMouse;
        _hook = PptTouchNative.SetWindowsHookEx(
            PptTouchNative.WH_MOUSE_LL, _hookProc, PptTouchNative.GetModuleHandle(null), 0);

        if (_hook == IntPtr.Zero)
        {
            AppLog.Warning("ppttouch", "安装鼠标钩子失败：" + Marshal.GetLastWin32Error());
            _threadId = 0;
            return;
        }

        _active = true;
        AppLog.Info("ppttouch", "鼠标钩子已安装，放映时轻点翻页待命");

        // 触摸监听必须在这个线程里建：message-only 窗口的 WM_INPUT 要靠下面这个消息循环泵上来。
        EnsureTouchWindow();

        while (PptTouchNative.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            PptTouchNative.TranslateMessage(ref msg);
            PptTouchNative.DispatchMessage(ref msg);
        }

        PptTouchNative.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
        _hookProc = null;
        _active = false;
        AppLog.Info("ppttouch", "鼠标钩子已卸载");
    }

    private static IntPtr OnMouse(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                var msg = wParam.ToInt32();
                var info = Marshal.PtrToStructure<PptTouchNative.MSLLHOOKSTRUCT>(lParam);

                // ⚠️ 右键要在走到 HandleMouse 之前就拦掉：返回非 0 = 这条消息不再往下传。
                if (SwallowRightButton(msg, info)) return new IntPtr(1);

                // 菜单开着：点在菜单外面就收起来，并吞掉这一下（原生右键菜单也是只收不点）。
                if (PptMenu.IsBlocking && SwallowOutsideMenuClick(msg, info)) return new IntPtr(1);

                HandleMouse(msg, info);
            }
            catch (Exception ex)
            {
                // 钩子回调里抛异常会把整个钩子带走，这里一律吞掉只记一次
                AppLog.Exception("ppttouch", ex, "处理鼠标事件");
            }
        }

        return PptTouchNative.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    /// <summary>
    /// 吞掉放映中的右键，返回 true 表示这条消息不再传给 PowerPoint。
    ///
    /// <para>
    /// 2026-11-03 加。来由：长按屏幕时，**Windows 自己会把「按住不放」合成成一次右键点击**，
    /// PowerPoint 放映中收到右键就切到激光笔 —— 激光笔一出，长按菜单的体验就断了
    /// （日志里长按 1328ms 是能正常弹出菜单的，真正打断的是这中间那次右键）。
    /// 这是系统级的触摸手势，只能在钩子里把消息截下来。
    /// </para>
    /// <para>
    /// 顺带把鼠标右键也接过来：放映时鼠标右键原本弹的是 PowerPoint 原生菜单，
    /// 既然本程序已经有自己的菜单，两个菜单并存反而乱。现在右键统一弹本程序的菜单，
    /// 和触摸长按完全一致。已经不拦的情况下（没在放映、或不是触摸）照常放行。
    /// </para>
    /// </summary>
    private static bool SwallowRightButton(int msg, PptTouchNative.MSLLHOOKSTRUCT info)
    {
        if (msg is not (PptTouchNative.WM_RBUTTONDOWN or PptTouchNative.WM_RBUTTONUP)) return false;

        // 我们自己注入的不算
        if (info.dwExtraInfo == PptTouchNative.OurInjectedMark) return false;

        // 只在放映时动手 —— 平时右键是用户和别的程序的事，一个都不能碰
        if (!IsSlideshowForegroundFast()) return false;

        // 鼠标右键也弹我们的菜单，但只在按下那一下弹，且菜单已经开着就别再弹一次
        if (msg == PptTouchNative.WM_RBUTTONDOWN && !PptMenu.IsBlocking && _customMenu)
        {
            AppLog.Info("ppttouch", $"放映中收到右键（flags=0x{info.flags:X}），改弹本程序菜单");
            PptMenu.ShowAt(info.pt.x, info.pt.y);
        }

        return true;
    }

    /// <summary>
    /// 菜单开着的时候处理点击：点在菜单外面就收起菜单，并把这消息吞掉。返回 true = 吞掉。
    ///
    /// <para>
    /// 2026-11-03 加。为什么要自己判断、不让菜单自己收：
    /// 本程序把菜单做成了独立的小窗（原版是 1×1 宿主窗口 + 系统 MenuFlyout），
    /// 「点窗外收起」没法靠浮层自带的 dismiss 区域，窗外点击统一由这里接管。
    /// </para>
    /// <para>
    /// ⚠️ 点在菜单上时必须**放行**：钩子是全局的，吞掉的话菜单自己也收不到点击。
    /// 判断靠 <see cref="PptTouchNative.WindowFromPoint"/> 拿该点下的窗口，再看是不是本进程的
    /// （菜单浮层是独立窗口，属于本进程；幻灯片属于 POWERPNT.EXE）。
    /// </para>
    /// </summary>
    private static bool SwallowOutsideMenuClick(int msg, PptTouchNative.MSLLHOOKSTRUCT info)
    {
        if (msg is not (PptTouchNative.WM_LBUTTONDOWN or PptTouchNative.WM_LBUTTONUP)) return false;

        _tracking = false;

        if (IsOverOwnWindow(info.pt)) return false;     // 点在菜单上，交给菜单

        if (msg == PptTouchNative.WM_LBUTTONDOWN)
        {
            AppLog.Info("ppttouch", "点在菜单外面，收起菜单");
            PptMenu.MarkDismissed();
            PptMenu.HideMenu();
        }

        return true;                                    // 收起菜单的那一下不穿透到 PowerPoint
    }

    /// <summary>该屏幕坐标下是不是本程序的窗口（菜单浮层、宿主窗口）。</summary>
    private static bool IsOverOwnWindow(PptTouchNative.POINT pt)
    {
        var hwnd = PptTouchNative.WindowFromPoint(pt);
        if (hwnd == IntPtr.Zero) return false;

        PptTouchNative.GetWindowThreadProcessId(hwnd, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    private static void HandleMouse(int msg, PptTouchNative.MSLLHOOKSTRUCT info)
    {
        if (msg is not (PptTouchNative.WM_LBUTTONDOWN or PptTouchNative.WM_LBUTTONUP)) return;

        // 注入事件里只丢「我们自己补的」那一次，靠 dwExtraInfo 上的标记认。
        // ⛔ 不能再用 LLMHF_INJECTED 一刀切：Windows 触摸驱动合成鼠标消息时同样会带注入标记
        //    （2026-11-02 实测：手指点击 flags=0x1、extraInfo=0xFF5157xx），
        //    一刀切会把手指点击全丢掉 —— 这就是「轻点不翻页」的真正原因。
        if (info.dwExtraInfo == PptTouchNative.OurInjectedMark) return;

        // 菜单正开着：这几下触摸交给菜单（点在窗外的已经由 SwallowOutsideMenuClick 处理掉了）。
        if (PptMenu.IsBlocking)
        {
            _tracking = false;
            return;
        }

        // 刚点完菜单项 / 刚收起菜单：接下来这 400ms 的抬起消息一律让过，
        // 否则会被当成一次「轻点」补发到刚切回前台的 PowerPoint 上。
        if (unchecked(Environment.TickCount64 - PptMenu.LastInvokeTick) < 400)
        {
            _tracking = false;
            return;
        }

        // 只处理触屏 / 笔。标准驱动会在 extraInfo 上带 0xFF5157xx；
        // 但这台机器的驱动打的是 0x0，所以再补一条判据：800ms 内收到过触摸原始输入。
        // ⚠️ 两条都不满足就当鼠标点击丢掉 —— 鼠标单击 PPT 自己会翻页，我们再补一次就变两页。
        var touched = unchecked(Environment.TickCount - _lastTouchTick) <= 800;

        // 抬起时以「这次按下已经在跟踪中」兜底：UU 远程的抬起消息有时不带 0xFF5157xx。
        // 跟踪状态只可能由通过触摸判定的按下置上，所以拿它兜底不会把纯鼠标点击带进来。
        var isTouch = IsTouchOrPen(info.dwExtraInfo) || touched || _tracking;
        if (!isTouch) return;

        if (msg == PptTouchNative.WM_LBUTTONDOWN)
        {
            var fgHwnd = _snapSlideshow; var scale = _snapScale;
        if (!IsSlideshowForegroundFast())
            {
                _tracking = false;
                DiagNotSlideshow(fgHwnd);
                return;
            }

            _tracking = true;
            _startX = info.pt.x;
            _startY = info.pt.y;
            _startTick = Environment.TickCount64;
            _scale = scale;
            return;
        }

        // ── 抬起 ──
        if (!_tracking)
        {
            AppLog.Info("ppttouch", "抬起被丢弃：这次按下没有进入跟踪（按下时前台不是放映窗口）");
            return;
        }

        _tracking = false;

        var dx = info.pt.x - _startX;
        var dy = info.pt.y - _startY;
        var elapsed = Environment.TickCount64 - _startTick;

        // 抬起那一刻放映已经退出（按 Esc / 切窗口）就别再动作
        var endHwnd = _snapSlideshow;
        if (!IsSlideshowForegroundFast())
        {
            var cls = new StringBuilder(64);
            PptTouchNative.GetClassName(endHwnd, cls, cls.Capacity);
            AppLog.Info("ppttouch", $"抬起被丢弃：放映已退出，前台是「{cls}」");
            return;
        }

        var limit = (int)Math.Ceiling(TapMaxDip * _scale);
        var movedSq = (long)dx * dx + (long)dy * dy;

        // ⛔⛔ 用笔 / 荧光笔 / 橡皮 / 激光笔时不翻页（上游 dv1.2.0）。
        //    老师拿着笔在屏幕上写字，抬笔那一下时间短、位移小，正好符合下面的"轻点"判据，
        //    于是刚写完一横就翻到下一页 —— 这是上课时最要命的误触。
        //    这里只拦**我们自己补发的翻页动作**（轻点补单击 / 上下滑翻页）；
        //    真正的鼠标点击和 PowerPoint 自己的处理不受影响。
        //
        //    判据有两路，**COM 优先**：
        //      ① PptPointerState（读 Office 的 SlideShowView.PointerType）—— 准，
        //         连用户用 PPT 自带快捷键/右键菜单切工具也能知道；
        //      ② PptMenu.ActivePointer（记我们自己菜单里选过什么）—— 兜底，
        //         没装 PowerPoint / WPS 演示 / COM 读不到时用。
        //    ⚠️ 两路是"或"的关系：任一路说在画，就不翻页。宁可少翻一次
        //       （菜单里还有上一页/下一页可用），也不要在写字时乱翻页。
        var drawing = PptPointerState.IsToolMode || PptMenu.IsDrawingPointer;

        // ── 轻点：时间短、位移小 → 在落点补一次干净的单击 ──
        // 2026-11-03 改：原来补空格，空格只告诉 PowerPoint「下一页」，不告诉它点了哪里，
        // 于是视频暂停、音频、超链接、动作按钮全部失效。改成补单击后这些都由 PowerPoint 判断。
        // ⚠️ 光标已在落点附近时不发移动，只发按下抬起 —— 指针因此不会闪（见 SendTapAt）。
        if (elapsed <= TapMaxMs && movedSq <= (long)limit * limit)
        {
            if (drawing)
            {
                // 笔模式下这一下是"落笔/收笔"，PowerPoint 自己会画，我们什么都不补。
                AppLog.Info("ppttouch",
                    $"轻点已忽略（当前是 {PptMenu.ActivePointer}，不翻页）：({_startX},{_startY})");
                return;
            }

            SendTapAt(_startX, _startY);
            Interlocked.Increment(ref _taps);
            AppLog.Info("ppttouch",
                $"轻点：({_startX},{_startY})　{elapsed}ms　位移 {Math.Sqrt(movedSq):0.#}px");
            return;
        }

        // ── 滑动：竖直方向够长、且明显比横向多 → 翻页 ──
        // 2026-11-02 加，对齐 WPS 的上下滑翻页：手指往上滑 = 下一页，往下滑 = 上一页。
        // 要求 |dy| > |dx| 是为了避开「横向拖进度条」那类操作。
        var swipe = (int)Math.Ceiling(SwipeMinDip * _scale);
        if (Math.Abs(dy) >= swipe && Math.Abs(dy) > Math.Abs(dx))
        {
            if (drawing)
            {
                // 笔模式下竖向拖动是在画线，绝不能当翻页
                AppLog.Info("ppttouch",
                    $"滑动已忽略（当前是 {PptMenu.ActivePointer}，不翻页）：({_startX},{_startY})→({info.pt.x},{info.pt.y})");
                return;
            }

            var next = dy < 0;
            SendKey(next ? PptTouchNative.VK_NEXT : PptTouchNative.VK_PRIOR);
            Interlocked.Increment(ref _taps);
            AppLog.Info("ppttouch",
                $"滑动翻{(next ? "下一页" : "上一页")}：({_startX},{_startY})→({info.pt.x},{info.pt.y})　{elapsed}ms");
            return;
        }

        // ── 长按：按住够久、几乎没动 → 弹出本程序自己的菜单（2026-11-03）──
        // 为什么不等「按下就计时弹」：这台机器上手指的按下与抬起靠鼠标消息配不出可靠时长
        //（远程触屏有时把两者压在同一刻），只有「松手」这个动作是确定的。松手弹菜单，
        // 手指也刚好抬起来去点菜单，体验上反而顺。
        if (_customMenu && elapsed >= LongPressMinMs && elapsed <= LongPressMaxMs)
        {
            var longLimit = (int)Math.Ceiling(LongPressMaxDip * _scale);
            if (movedSq <= (long)longLimit * longLimit)
            {
                AppLog.Info("ppttouch", $"长按 {elapsed}ms，在 ({_startX},{_startY}) 弹出菜单");
                PptMenu.ShowAt(_startX, _startY);
                return;
            }
        }

        // 其余情况（长按超时、慢慢拖）**一律不干预**，原样留给 PowerPoint 自己处理。
        // 长按会出激光笔，那是它自带的行为，本程序不再插手。
    }

    /// <summary>
    /// 在指定屏幕坐标补一次**原地左键单击** —— 让 PowerPoint 自己判断点到了什么。
    ///
    /// <para>
    /// 2026-11-03 改（用户选定的方案）。原来轻点补的是空格，空格只告诉 PowerPoint
    /// 「下一页」，不告诉它「你点了哪里」，于是幻灯片里的视频暂停、音频、超链接、
    /// 动作按钮全部失效，一律变成翻页。改成补一次干净的单击之后，这些都由 PowerPoint 自己处理：
    /// 点空白翻页、点视频暂停、点链接跳转。
    /// </para>
    /// <para>
    /// ⚠️ 关键细节：**光标已经在落点附近时不发移动**。
    /// 只发「按下/抬起」（不带 ABSOLUTE 标志），系统就用当前位置，指针一动不动；
    /// 一旦带上 ABSOLUTE，即使坐标相同也会走一次定位，肉眼能看到指针闪。
    /// UU 远程本来就把光标同步到手指处，所以绝大多数情况下不会出现位移。
    /// </para>
    /// </summary>
    private static void SendTapAt(int x, int y)
    {
        var needMove = true;

        if (PptTouchNative.GetCursorPos(out var cur))
        {
            long ddx = cur.x - x;
            long ddy = cur.y - y;
            needMove = ddx * ddx + ddy * ddy > (long)CursorNearPx * CursorNearPx;
        }

        var list = new System.Collections.Generic.List<PptTouchNative.INPUT>(3);

        if (needMove)
        {
            var (mx, my) = ToAbsolute(x, y);
            list.Add(new PptTouchNative.INPUT
            {
                type = PptTouchNative.INPUT_MOUSE,
                U = new PptTouchNative.InputUnion
                {
                    mi = new PptTouchNative.MOUSEINPUT
                    {
                        dx = mx,
                        dy = my,
                        dwFlags = PptTouchNative.MOUSEEVENTF_MOVE
                                | PptTouchNative.MOUSEEVENTF_ABSOLUTE
                                | PptTouchNative.MOUSEEVENTF_VIRTUALDESK,
                        dwExtraInfo = PptTouchNative.OurInjectedMark,
                    },
                },
            });
        }

        // 不带 ABSOLUTE = 用光标当前位置，不产生任何移动。
        list.Add(new PptTouchNative.INPUT
        {
            type = PptTouchNative.INPUT_MOUSE,
            U = new PptTouchNative.InputUnion
            {
                mi = new PptTouchNative.MOUSEINPUT
                {
                    dwFlags = PptTouchNative.MOUSEEVENTF_LEFTDOWN,
                    dwExtraInfo = PptTouchNative.OurInjectedMark,
                },
            },
        });

        list.Add(new PptTouchNative.INPUT
        {
            type = PptTouchNative.INPUT_MOUSE,
            U = new PptTouchNative.InputUnion
            {
                mi = new PptTouchNative.MOUSEINPUT
                {
                    dwFlags = PptTouchNative.MOUSEEVENTF_LEFTUP,
                    dwExtraInfo = PptTouchNative.OurInjectedMark,
                },
            },
        });

        var inputs = list.ToArray();
        var sent = PptTouchNative.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<PptTouchNative.INPUT>());
        if (sent != inputs.Length)
            AppLog.Warning("ppttouch", $"补单击失败（SendInput 返回 {sent}）：{Marshal.GetLastWin32Error()}");
    }

    /// <summary>屏幕坐标 → SendInput 需要的虚拟桌面归一化坐标（0..65535）。</summary>
    private static (int X, int Y) ToAbsolute(int x, int y)
    {
        var vx = PptTouchNative.GetSystemMetrics(PptTouchNative.SM_XVIRTUALSCREEN);
        var vy = PptTouchNative.GetSystemMetrics(PptTouchNative.SM_YVIRTUALSCREEN);
        var vw = Math.Max(1, PptTouchNative.GetSystemMetrics(PptTouchNative.SM_CXVIRTUALSCREEN));
        var vh = Math.Max(1, PptTouchNative.GetSystemMetrics(PptTouchNative.SM_CYVIRTUALSCREEN));

        return (
            (int)Math.Round((x - vx) * 65535.0 / (vw - 1)),
            (int)Math.Round((y - vy) * 65535.0 / (vh - 1)));
    }
}
