using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Services;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop;

/// <summary>
/// App 的**单实例仲裁与唤醒**：互斥体冲突判定、僵尸实例清理、唤醒事件、错误提示框和警告对话框。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public partial class App
{
    /// <summary>建"叫醒"事件。建不出来（极罕见）只是丢掉这条兜底路径，不影响启动。</summary>
    private static void TryCreateActivateSignal()
    {
        try
        {
            _activateSignal = new EventWaitHandle(
                initialState: false, EventResetMode.AutoReset, Core.ShellConfig.ActivateEventName);
        }
        catch (Exception ex)
        {
            _activateSignal = null;
            Core.AppLog.Catch("single", "创建唤醒事件", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>上一次"为什么退出"的原因。给诊断控制台 <c>NoteExit</c> 用。</summary>
    private static string _exitReason = "检测到已有 ClassSoftwareHub 实例正在运行。";

    /// <summary>
    /// 本实例该不该退出 —— 单实例冲突的全部决策都在这里。
    ///
    /// 返回 <c>true</c>  = 对方是好好的（或刚启动、值得再等），本实例退出。
    /// 返回 <c>false</c> = 对方是「进程活着但界面永远不显示」的僵尸，已经清掉了，本实例接管启动。
    ///
    /// ⚠️ 判据是「**对方有没有一个看得见的主窗口**」，绝不是「互斥体还在不在」。
    ///    这是这次修复的全部要点 —— 详见构造函数里那段说明。
    /// </summary>
    private static bool ResolveSingleInstanceConflict()
    {
        var name = Process.GetCurrentProcess().ProcessName;

        // 1) 先敲门：请现有实例把主窗口亮出来。
        //    --takeover 时跳过这步，直接进入"拿不出窗口就清场"。
        if (!Program.ForceTakeover) KnockExistingInstance();

        // 2) 最多等 6 秒，反复确认对方到底有没有把主窗口露出来。
        //    ⚠️ 这段必须放在**带超时的后台线程**上跑：
        //       枚举别的进程的窗口走的是 P/Invoke（EnumWindows / GetWindowRect），
        //       对面如果是个**挂死**的进程，这些调用有可能卡住不返回 ——
        //       单实例判定卡在这儿，用户看到的就是"双击后毫无反应"，和要修的毛病一样糟。
        //       超时一律按"拿不出窗口"处理（僵尸），这是安全的那一侧。
        if (WaitForVisibleWindowOrExit(name, 6000)) return true;

        // 3) 对方占着互斥体整整 6 秒，却始终拿不出一个看得见的主窗口。
        //    先给「老机器启动慢」留余地：进程刚起来没多久就别急着杀。
        if (!Program.ForceTakeover && Platform.WindowProbe.SiblingStartedWithin(name, TimeSpan.FromSeconds(20)))
        {
            _exitReason = "检测到另有一个 ClassSoftwareHub 正在启动中（进程刚起来不到 20 秒），已向它发出唤醒请求。"
                        + "请再等几秒；如果界面一直不出来，重新运行本程序即可 —— 新版会自动清理掉卡住的实例。";
            return true;
        }

        // 4) 判定僵尸 → 结束它，本实例接管。
        Platform.PortLog.Step("单实例: 现有实例活着但主窗口始终不可见 → 判定为僵尸，开始清理");

        if (!Platform.WindowProbe.TrySiblingPids(name, out var siblings))
        {
            _exitReason = "检测到一个没有界面的 ClassSoftwareHub 实例，但无法读取进程列表（权限不足）。"
                        + "请打开任务管理器，结束所有 ClassSoftwareHub.exe，然后再运行本程序。";
            WarnUser(_exitReason);
            return true;
        }

        var killed = 0;
        var failed = new List<string>();
        foreach (var pid in siblings)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                p.Kill();
                p.WaitForExit(3000);
                killed++;
                Platform.PortLog.Step($"单实例: 已结束卡住的实例 PID={pid}");
            }
            catch (Exception ex)
            {
                failed.Add($"PID={pid}（{ex.GetType().Name}）");
            }
        }

        if (failed.Count > 0)
        {
            // 没权限清掉 → 别硬撑，给一句人能照做的话，别让程序静默消失。
            _exitReason = "检测到一个卡住的 ClassSoftwareHub 实例（进程活着但界面不显示），"
                        + "但本程序没有权限结束它：" + string.Join("、", failed)
                        + "。请打开任务管理器，结束所有 ClassSoftwareHub.exe，然后再运行本程序。";
            WarnUser(_exitReason);
            return true;
        }

        if (killed > 0)
        {
            Platform.PortLog.Step($"单实例: 僵尸实例已清理（{killed} 个）—— 本次以干净状态启动");
            return false;
        }

        // 一个都没杀到、也没报错 → 它们刚好在枚举与结束之间自己退了
        return true;
    }

    /// <summary>
    /// 在后台线程上轮询：现有实例是不是**要么自己退了、要么把主窗口露出来了**。
    ///
    /// 返回 <c>true</c> = 两者之一成立（本实例该退出）。
    /// 返回 <c>false</c> = 超时，或者探测线程被对面的挂死进程卡住 —— 一律按"僵尸"处理。
    ///
    /// 为什么要专门起线程：见调用点的说明（对面挂死时 EnumWindows/GetWindowRect 可能不返回）。
    /// </summary>
    private static bool WaitForVisibleWindowOrExit(string processName, int timeoutMs)
    {
        var ok = false;
        using var done = new ManualResetEventSlim(false);

        var probe = new Thread(() =>
        {
            try
            {
                var deadline = Environment.TickCount64 + timeoutMs;
                while (Environment.TickCount64 < deadline)
                {
                    // ⛔ 枚举失败（权限等）不等于"对方已退出"：当成退出会让僵尸还在时本实例静默消失。
                    if (!Platform.WindowProbe.TrySiblingPids(processName, out var siblings))
                    {
                        Thread.Sleep(100);
                        continue;
                    }

                    if (siblings.Count == 0) { ok = true; break; }                            // 对方自己退了
                    if (Platform.WindowProbe.HasVisibleMainWindow(siblings)) { ok = true; break; }  // 界面看得见
                    Thread.Sleep(100);
                }
            }
            catch { /* 探测本身出问题 → 保持 ok=false，按僵尸处理 */ }
            finally { try { done.Set(); } catch (Exception __ex) { AppLog.Catch("app", "App.SingleInstance", __ex, LogLevel.Debug); } }
        })
        {
            IsBackground = true,          // 万一真被卡住，绝不能拖住进程退出
            Name = "csh-single-probe",
        };

        probe.Start();
        done.Wait(timeoutMs + 1500);      // 线程卡住时这里到点就返回，不死等
        return ok;
    }

    /// <summary>
    /// 敲一下"叫醒"事件，请已经在跑的那个实例把主窗口亮出来。
    /// 敲不敲得响都不影响后面的判据 —— 最终看的是"窗口有没有出现"。
    /// </summary>
    private static void KnockExistingInstance()
    {
        var name = Core.ShellConfig.ActivateEventName;

        // 第一个实例理论上可能还卡在启动途中（事件还没建出来），给它几秒。
        for (var attempt = 0; attempt < 30; attempt++)
        {
            try
            {
                using var handle = EventWaitHandle.OpenExisting(name);
                handle.Set();
                return;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                Thread.Sleep(100);
            }
            catch (Exception ex)
            {
                // 打不开又不是"不存在"（多半是权限）→ 放弃敲门，交给窗口判据决定
                Core.AppLog.Catch("single", "打开唤醒事件", ex, Core.LogLevel.Debug);
                return;
            }
        }
    }

    /// <summary>
    /// 在 GUI 版里也必须把话说到 —— 单实例冲突是"双击了但什么都没发生"的头号原因，
    /// 让程序静默退出等于又把用户推回猜谜。
    /// </summary>
    private static void WarnUser(string message)
    {
#if CSH_CONSOLE
        // 控制台版：调用方紧接着会 NoteExit + Pause 把内容呈现出来，
        // 这里再弹系统对话框反而会挡住控制台，所以只交给控制台。
        _ = message;
#else
        try
        {
            MessageBoxW(IntPtr.Zero, message, "ClassSoftwareHub", MB_OK | MB_ICONWARNING | MB_SETFOREGROUND);
        }
        catch (Exception __ex) { AppLog.Catch("app", "App.SingleInstance", __ex, LogLevel.Debug); }
#endif
    }

    /// <summary>
    /// 给主窗口用的"必须让用户看到"的提示（托盘挂不上、关闭不生效这类）。
    /// 与单实例冲突共用同一个 MessageBox，避免各写一套 P/Invoke。
    /// </summary>
    internal static void WarnUserVisible(string message) => WarnUser(message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    private const uint MB_OK = 0x00000000;
    private const uint MB_ICONWARNING = 0x00000030;
    private const uint MB_SETFOREGROUND = 0x00010000;
}
