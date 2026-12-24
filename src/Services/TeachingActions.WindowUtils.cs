using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Platform;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// TeachingActions 的**窗口判定与工具**：批量关闭资格、前台窗口解析、最小化/还焦点、自家进程判定、Win32 键盘输入和日志。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public static partial class TeachingActions
{
    /// <summary>批量关窗口时的"合格"判定：比「关前台」宽松（允许最小化），但排除系统壳、工具窗、我们自家那些。</summary>
    private static bool EligibleForBulkClose(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return false;
            if (!NativeMethods.IsWindowVisible(hwnd)) return false;
            if (IsOurApp(hwnd)) return false;
            if (NativeMethodsEx.GetWindow(hwnd, NativeMethodsEx.GW_OWNER) != IntPtr.Zero) return false;
            if ((NativeMethodsEx.GetWindowLongPtr(hwnd, NativeMethodsEx.GWL_EXSTYLE).ToInt64() & WsExToolWindow) != 0) return false;

            var cls = ClassNameOf(hwnd);
            if (ShellClassNames.Contains(cls)) return false;

            return TitleOf(hwnd).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static readonly HashSet<string> ShellClassNames = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "XamlExplorerHostIslandWindow_WASDK",
        "ShellHandwritingCanvas", "DuiHostWnd", "ThumbnailDeviceHelperWnd",
        // 输入法/系统小窗：有标题、不一定带 TOOLWINDOW，光靠"标题非空"挡不住
        "IME", "MSCTFIME UI", "Default IME", "CicMarshalWnd",
        "EdgeUiInputTopWndClass", "Shell_InputSwitchTopLevelWindow", "ApplicationFrameInputSinkWindow",
    };

    /// <summary>「关前台应用」：正常关（发 WM_CLOSE，等于点 ×），绝不硬杀。</summary>
    private static void CloseForegroundApp()
    {
        var hwnd = ResolveTargetWindow();
        if (hwnd == IntPtr.Zero)
        {
            Log("关闭前台窗口｜结果=跳过｜原因=未找到可关的前台窗口");
            return;
        }

        var cls = ClassNameOf(hwnd);
        var ttl = TitleOf(hwnd);
        _ = NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);

        if (!NativeMethodsShell.PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
        {
            Log($"关闭前台窗口｜结果=发送失败｜Win32={Marshal.GetLastWin32Error()}｜标题={ttl}｜类={cls}", Core.LogLevel.Warning);
            return;
        }

        Log($"关闭前台窗口｜结果=已发送｜标题={ttl}｜类={cls}｜pid={pid}");
    }

    /// <summary>
    /// 找"用户正在看的那个应用窗口"。
    /// ⚠️ 不能用"上一次不在我们家的前台窗口"这个记法，**会记错人**
    /// （其他程序（如悬浮助手）抢占一下焦点就被记录下来），结果按下去关的是别的应用，
    /// 用户看到的就是"关前台关不掉前台，只关掉一部分应用"。
    /// 现在改成：① 当前前台要是"干净的应用窗口"就用它；② 否则按 **z 序**从上往下找第一个合格的
    /// （我们自己的窗口是置顶的，所以"我们下面那个"正是用户刚才在用的窗口）。
    /// </summary>
    private static IntPtr ResolveTargetWindow()
    {
        var fg = NativeMethods.GetForegroundWindow();
        if (EligibleAppWindow(fg)) return RootWindowOf(fg);

        var found = IntPtr.Zero;
        _ = NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!EligibleAppWindow(hwnd)) return true;
            found = hwnd;
            return false;                       // EnumWindows 是按 z 序来的，第一个就是最上面的
        }, IntPtr.Zero);

        return found == IntPtr.Zero ? IntPtr.Zero : RootWindowOf(found);
    }

    /// <summary>是不是"一个可以让人关掉的应用窗口"。</summary>
    private static bool EligibleAppWindow(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return false;
            if (!NativeMethods.IsWindowVisible(hwnd)) return false;
            if (NativeMethods.IsIconic(hwnd)) return false;                        // 最小化的不算"正在看"
            if (IsOurApp(hwnd)) return false;                        // 别关自己（含我们的其它实例）
            if (NativeMethodsEx.GetWindow(hwnd, NativeMethodsEx.GW_OWNER) != IntPtr.Zero) return false;   // 有主的（弹窗之类）跟着主人走
            if ((NativeMethodsEx.GetWindowLongPtr(hwnd, NativeMethodsEx.GWL_EXSTYLE).ToInt64() & WsExToolWindow) != 0) return false;

            var cls = ClassNameOf(hwnd);
            if (ShellClassNames.Contains(cls)) return false;

            return TitleOf(hwnd).Length > 0;                          // 没标题的十有八九是杂窗
        }
        catch
        {
            return false;
        }
    }

    /// <summary>往上找到整窗（比如点在某控件/弹窗上时，关掉的是整个应用窗口）。</summary>
    private static IntPtr RootWindowOf(IntPtr hwnd)
    {
        try
        {
            var root = NativeMethodsShell.GetAncestor(hwnd, NativeMethodsShell.GA_ROOTOWNER);
            return root == IntPtr.Zero ? hwnd : root;
        }
        catch
        {
            return hwnd;
        }
    }

    /// <summary>最小化全部：所有"普通顶层窗口"收进任务栏（跳过工具窗、有主的窗口、系统窗和我们自己）。</summary>
    private static void MinimizeAll()
    {
        var count = 0;
        var detail = new System.Text.StringBuilder();
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            try
            {
                if (!NativeMethods.IsWindowVisible(hwnd)) return true;
                if (NativeMethods.IsIconic(hwnd)) return true;
                if (IsOurApp(hwnd)) return true;
                if ((NativeMethodsEx.GetWindowLongPtr(hwnd, NativeMethodsEx.GWL_EXSTYLE).ToInt64() & WsExToolWindow) != 0) return true;
                if (NativeMethodsEx.GetWindow(hwnd, NativeMethodsEx.GW_OWNER) != IntPtr.Zero) return true;       // 有主的窗口跟着主人一起收
                var cls = ClassNameOf(hwnd);
                if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return true;

                var ok = NativeMethods.ShowWindow(hwnd, NativeMethodsShell.SW_MINIMIZE);
                count++;
                if (detail.Length < 300) detail.Append($"[{TitleOf(hwnd)}/{cls}→{ok}] ");
            }
            catch (Exception __ex) { AppLog.Catch("ui", "教学操作窗口工具", __ex, LogLevel.Debug); }
            return true;
        }, IntPtr.Zero);

        Log($"最小化全部窗口｜数量={count}｜详情={detail}");
    }

    /// <summary>点完把焦点还给原来那个窗口（否则老师全屏的 PPT 会"失焦"）。</summary>
    private static void ReturnFocus(IntPtr previous)
    {
        if (previous == IntPtr.Zero) return;
        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    var now = NativeMethods.GetForegroundWindow();
                    if (now == IntPtr.Zero || now == previous) return;
                    if (!IsOwnWindow(now)) return;              // 焦点已经不在我们身上了，别乱抢
                    NativeMethods.SetForegroundWindow(previous);
                }
                catch (Exception __ex) { AppLog.Catch("ui", "教学操作窗口工具", __ex, LogLevel.Debug); }
            });
        }
        catch (Exception __ex) { AppLog.Catch("ui", "教学操作窗口工具", __ex, LogLevel.Debug); }
    }

    // ── Win32 ────────────────────────────────────────────────

    private const long WsExToolWindow = 0x00000080;
    private const uint WM_CLOSE = 0x0010;

    private const ushort VkLWin = 0x5B;
    private const ushort VkTab = 0x09;
    private const ushort VkD = 0x44;
    private const ushort VkControl = 0x11;
    private const ushort VkMenu = 0x12;      // Alt
    private const ushort VkL = 0x4C;
    private const ushort VkV = 0x56;         // V（Win+V = 剪贴板历史）
    private const ushort VkR = 0x52;         // R（Win+R = 运行对话框，自上游 dv1.2.1 移植）

    private static bool _inputSizeLogged;

    private static bool IsOwnWindow(IntPtr hwnd)
    {
        try
        {
            _ = NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            return pid == (uint)Environment.ProcessId;
        }
        catch
        {
            return false;
        }
    }

    private static readonly Dictionary<uint, bool> _ourPidCache = new();

    /// <summary>
    /// 是不是"我们家的"窗口 —— **用进程名判断，包含我们的其它实例**。
    /// ⚠️ 只比自己的 pid 不够：另一个实例的窗口会被当成"别人"，被"关前台"关掉。
    /// </summary>
    private static bool IsOurApp(IntPtr hwnd)
    {
        try
        {
            _ = NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == (uint)Environment.ProcessId) return true;
            if (_ourPidCache.TryGetValue(pid, out var cached)) return cached;

            var ours = false;
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById((int)pid);
                ours = string.Equals(p.ProcessName, "ClassSoftwareHub", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception __ex) { AppLog.Catch("ui", "教学操作窗口工具", __ex, LogLevel.Debug); }

            _ourPidCache[pid] = ours;
            return ours;
        }
        catch
        {
            return false;
        }
    }

    private static string ClassNameOf(IntPtr hwnd)
    {
        try
        {
            var sb = new System.Text.StringBuilder(256);
            _ = NativeMethodsEx.GetClassNameW(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }
        catch
        {
            return "";
        }
    }

    /// <summary>模拟 Win+某键（Win 键必须按下再松开成对，不然会"卡住"）。返回实际插入的事件数（0 = 被系统拦了）。</summary>
    private static uint SendWinChord(ushort vk)
    {
        try
        {
            var inputs = new[]
            {
                Key(VkLWin, false),
                Key(vk, false),
                Key(vk, true),
                Key(VkLWin, true),
            };
            var cb = Marshal.SizeOf<NativeMethods.INPUT>();
            var sent = NativeMethods.SendInput((uint)inputs.Length, inputs, cb);
            if (sent == 0 && !_inputSizeLogged)
            {
                _inputSizeLogged = true;
                Log($"模拟按键｜结果=拒绝｜原因=INPUT 结构尺寸不符｜实际={cb}｜期望=40（x64）｜Win32={Marshal.GetLastWin32Error()}", Core.LogLevel.Warning);
            }
            return sent;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("teaching", "模拟按键", ex);
            return 0;
        }
    }

    /// <summary>模拟组合键（如 Ctrl+Alt+L）：按下按给的顺序，松开按倒序。</summary>
    private static uint SendChord(params ushort[] keys)
    {
        try
        {
            var list = new List<NativeMethods.INPUT>();
            foreach (var k in keys) list.Add(Key(k, false));
            for (var i = keys.Length - 1; i >= 0; i--) list.Add(Key(keys[i], true));

            var inputs = list.ToArray();
            var cb = Marshal.SizeOf<NativeMethods.INPUT>();
            var sent = NativeMethods.SendInput((uint)inputs.Length, inputs, cb);
            if (sent == 0 && !_inputSizeLogged)
            {
                _inputSizeLogged = true;
                Log($"模拟按键｜结果=拒绝｜原因=INPUT 结构尺寸不符｜实际={cb}｜期望=40（x64）｜Win32={Marshal.GetLastWin32Error()}", Core.LogLevel.Warning);
            }
            return sent;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("teaching", "模拟按键", ex);
            return 0;
        }
    }

    private static string TitleOf(IntPtr hwnd)
    {
        try
        {
            var sb = new System.Text.StringBuilder(128);
            _ = NativeMethodsEx.GetWindowTextW(hwnd, sb, sb.Capacity);
            var t = sb.ToString().Replace('\n', ' ').Replace('\r', ' ');
            return t.Length > 28 ? t[..28] : t;
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// 造一个键盘事件。⚠️ 结构体用 <c>Platform.NativeMethods.INPUT</c>（x64 上 40 字节，
    /// 联合体按最长的 MOUSEINPUT 32 字节算）—— 少了尺寸 SendInput 会整批拒收（返回 0 / err=87）。
    /// </summary>
    private static NativeMethods.INPUT Key(ushort vk, bool up) => new()
    {
        type = NativeMethods.INPUT_KEYBOARD,
        u = new NativeMethods.INPUTUNION
        {
            ki = new NativeMethods.KEYBDINPUT
            {
                wVk = vk,
                wScan = 0,
                dwFlags = up ? NativeMethods.KEYEVENTF_KEYUP : 0,
                time = 0,
                dwExtraInfo = IntPtr.Zero,
            }
        }
    };

    private static void Log(string message, Core.LogLevel level = Core.LogLevel.Info)
    {
        try
        {
            Core.AppLog.Write("teaching", level, message);
        }
        catch (Exception __ex) { AppLog.Catch("ui", "教学操作窗口工具", __ex, LogLevel.Debug); }
    }
}
