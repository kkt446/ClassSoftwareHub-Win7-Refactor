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
/// 讲台动作：侧边栏里那几个"按一下就干活"的模块都调这里。
///
/// 原则（老师上课的命脉）：
///   · **能调系统 API 就调 API，模拟按键只当兜底**（模拟按键拿不到结果、可能被安全策略拦、会抢焦点）
///   · **关窗口一律优雅关闭**（等于点 ×），绝不硬杀 —— 老师没保存的 PPT 不能没
///   · 动作做完**把焦点还回去**，别把全屏 PPT 的焦点抢走
///
/// ⚠️ Win7 移植说明：原版用 WinUI 的 <c>Microsoft.UI.Dispatching.DispatcherQueue</c> /
///    <c>DispatcherQueueTimer</c>，移植版改成 Avalonia 的 <c>Dispatcher.UIThread</c> + <c>DispatcherTimer</c>；
///    所有 Win32 调用收进 <c>Platform.NativeMethods*</c>。Win32 语义完全一致，Win7 完整可用。
/// </summary>
public static partial class TeachingActions
{
    /// <summary>按住型动作（现在只有放大镜）：按下开始、松手结束。</summary>
    /// <summary>有没有"按住型"动作（按下开始、松手结束）。当前没有 —— 放大镜已改成点一下开、再点一下关。</summary>
    public static bool IsHold(string id) => false;

    /// <summary>记着"上一次不在我们自己家里"的前台窗口（见 StartFocusWatcher）。</summary>
    private static IntPtr _lastForeign = IntPtr.Zero;

    /// <summary>「关全部」的待确认清单：点一下先攒好，用户在确认面板上按了红键才真关。</summary>
    private static readonly List<IntPtr> _pendingCloseAll = new();

    private static DispatcherTimer? _focusWatcher;

    /// <summary>按下/单击：开始干活。返回"要不要顺便给界面上留一句话"（比如两下确认的提示）。</summary>
    public static string? Begin(string id)
    {
        try
        {
            switch (id)
            {
                // 系统快捷三件套（自上游 dv1.1.3 移植）：任务管理器 / 剪贴板历史 /
                // 安全选项里的那几项（锁定 / 切换用户 / 注销）
                case "taskmgr": OpenTaskManager(); break;
                case "clipboard": return ClipboardHistory();
                case "lock": LockScreen(); break;
                case "switchuser": SwitchUser(); break;
                case "logout": return PrepareLogout();
                case "mag": ToggleSystemMagnifier(); break;
    
                // 常用系统入口四件套（自上游 dv1.2.1 移植）：
                // 文件资源管理器 / 运行 / 屏幕键盘 / 锁定电脑。
                // 「锁定电脑」复用上面已有的 lock 分支，这里只补另外三个。
                // ⚠️ 屏幕键盘用的是**系统自带**的 osk.exe，不是本程序画的虚拟键盘
                //    （本程序自己的虚拟键盘走 "keyboard" 分支，两者是不同东西）。
                case "explorer": OpenExplorer(); break;
                case "restart-explorer": return PrepareRestartExplorer();
                case "run": OpenRunDialog(); break;
                case "keyboard": Views.VirtualKeyboardWindow.Toggle(); break;
            case "osk": OpenOnScreenKeyboard(); break;

                case "taskview": TaskView(); break;
                case "showdesktop": ShowDesktop(); break;
                case "minall": MinimizeAll(); break;
                case "closefg": CloseForegroundApp(); break;
                case "closeall": return PrepareCloseAll();
                case "screenshot": return StartScreenshot();
                // 取消关机：返回值就是给用户看的一句话（「已取消」或「当前没有待执行的关机」），
                // 侧边栏会拿它弹一个原生提示浮层（见 ToolSidebarWindow 的 hint 那一段）。
                case "cancelshutdown": return Data.AutoShutdown.CancelPending();
                // 杀希沃（自上游 1.2.0 移植）：立刻清一次白板5 的残留进程，不带时间点。
                // ⚠️ 安全闸在 EasiNoteGuard.RunOnce 里 —— **有可见窗口的一律放过**（老师正开着白板讲课）。
                case "killseewo": return KillEasiNote();
                case "shutdown": return PrepareShutdown();
                default: Log($"教学动作｜结果=忽略｜原因=未知动作｜动作={id}", Core.LogLevel.Warning); break;
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("teaching", $"执行教学动作｜动作={id}", ex);
            return "操作失败，详见日志";
        }

        return null;
    }

    /// <summary>松手：结束按住型动作。</summary>
    public static void End(string id)
    {
        if (!IsHold(id)) return;
        // 现阶段没有"按住型"动作（放大镜改成调系统那个了），留着这个入口给以后的动作。
    }

    /// <summary>
    /// 一次性动作：先把"用户正在用的那个窗口"记下来，做完再把焦点还回去（别打断讲课）。
    ///
    /// ⚠️ 例外：「要先问一句」的动作（见 `AsksFirst`）**先不还焦点** —— 侧边栏一旦失活，
    /// 刚弹出来的确认面板会被系统按"点了别处"关掉，用户看到的就是
    /// "前台有窗口时这按钮点了没反应"。
    /// 这类动作由调用方在面板关掉后自己还焦点，见 `ToolSidebarWindow.Tool_Click`。
    /// </summary>
    public static string? Run(string id)
    {
        var previous = TargetForeground();
        var hint = Begin(id);

        if (!AsksFirst(id)) ReturnFocus(previous);

        return hint;
    }

    /// <summary>
    /// 哪些动作"按下去要先问用户一句"（`Begin` 会返回非空提示，由调用方弹确认面板）。
    ///
    /// ⚠️ 判据不能写成"Begin 返回了非空提示"：出错时也会返回提示
    /// （比如截屏启动失败 `return "截屏启动失败，看日志"`），那种没什么可确认的。
    /// 以后再加"要先问一句"的动作，记得往这里补 id。
    /// </summary>
    public static bool AsksFirst(string id) => id is "closeall" or "logout" or "shutdown" or "restart-explorer";

    /// <summary>
    /// 二次确认里那颗红色按钮的文字。默认「确定关闭」，重启类动作用自己的词，
    /// 免得点下去是重启、按钮却写「关闭」（2026-12-06 自上游 dv1.2.3-insider1.5 移植）。
    /// </summary>
    public static string ConfirmLabel(string id) => id switch
    {
        "restart-explorer" => "确定重启",
        "logout" => "确定注销",
        "shutdown" => "确定关机",
        _ => "确定关闭",
    };


    /// <summary>把焦点还回"用户刚才在用的那个窗口"（面板之类的显示后调用，别打断讲课）。</summary>
    public static void RefocusPrevious()
    {
        var back = TargetForeground();
        if (back != IntPtr.Zero) ReturnFocus(back);
    }

    /// <summary>
    /// 系统放大镜（Windows 自带那个 `Magnify.exe`）：
    /// 没开就调起来（起来后自动切到"镜头"模式 = 跟着鼠标跑的那块），开着就**优雅关掉**（发关闭消息，不硬杀）。
    /// ⚠️ 自研那版（自抓屏 + 自绘控制条）已封存到 `_csh_scratch\magnifier-v3-archive\`，可随时取回。
    /// </summary>
    private static void ToggleSystemMagnifier()
    {
        try
        {
            var running = System.Diagnostics.Process.GetProcessesByName("Magnify");
            if (running.Length > 0)
            {
                var ok = 0;
                foreach (var p in running)
                {
                    try
                    {
                        if (p.CloseMainWindow()) ok++;
                    }
                    catch (Exception __ex) { AppLog.Catch("svc", "教学操作", __ex, LogLevel.Debug); }
                    finally { p.Dispose(); }
                }
                Log($"系统放大镜｜动作=关闭｜已处理窗口={ok}/{running.Length}");
                return;
            }

            var exe = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "Magnify.exe");
            if (!System.IO.File.Exists(exe))
            {
                Log($"系统放大镜｜结果=跳过｜原因=文件不存在｜路径={exe}", Core.LogLevel.Warning);
                return;
            }

            _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
            Log("系统放大镜｜结果=已调起｜下一步=切换镜头模式");

            // 它起来默认可能是"全屏"模式，压屏幕就太野了 → 等它出来按 Ctrl+Alt+L 切"镜头"（跟着鼠标）
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            timer.Tick += (_, _) =>
            {
                try
                {
                    timer.Stop();
                    var sent = SendChord(VkControl, VkMenu, VkL);
                    Log($"系统放大镜｜阶段=切镜头模式 SendInput｜事件数={sent}"
                + (sent == 0 ? "｜结果=被拦截" : "｜结果=已下发"));
                }
                catch (Exception __ex) { AppLog.Catch("svc", "教学操作", __ex, LogLevel.Debug); }
            };
            timer.Start();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("teaching", "启动系统放大镜", ex);
        }
    }

    /// <summary>
    /// 「关全部」第一步：**只点数**，把清单攒起来，返回要问用户的那句话（两行：标题 + 说明）。
    /// 真正的关闭在 `ConfirmPending("closeall")` 里做（= 用户在浮出面板上按了红按钮）。
    /// ⚠️ 和「关前台」的区别：这里**连最小化的窗口也算**（最小化 = 还在任务栏里开着）。
    /// </summary>
    private static string? PrepareCloseAll()
    {
        var found = new List<IntPtr>();
        _ = NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (EligibleForBulkClose(hwnd)) found.Add(RootWindowOf(hwnd));
            return true;
        }, IntPtr.Zero);

        found = found.Distinct().ToList();
        _pendingCloseAll.Clear();

        if (found.Count == 0)
        {
            Log("关闭全部窗口｜结果=跳过｜原因=没有可关的窗口");
            return "无可关闭的窗口";
        }

        _pendingCloseAll.AddRange(found);

        var titles = found.Select(TitleOf).Where(t => t.Length > 0).ToList();
        var sample = string.Join("、", titles.Take(3));
        if (titles.Count > 3) sample += " 等";

        Log($"关闭全部窗口｜阶段=盘点待关窗口｜数量={found.Count}｜前 12 个=" + string.Join(" / ", found.Take(12).Select(TitleOf)));
        return $"将关闭 {found.Count} 个窗口\n含最小化的窗口：{sample}";
    }

    /// <summary>执行关闭（面板上按了红按钮之后）。</summary>
    private static string? ExecuteCloseAll()
    {
        var list = _pendingCloseAll.ToList();
        _pendingCloseAll.Clear();

        if (list.Count == 0) return null;

        var ok = 0;
        foreach (var h in list)
        {
            try
            {
                if (NativeMethodsShell.PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero)) ok++;
            }
            catch (Exception __ex) { AppLog.Catch("svc", "教学操作", __ex, LogLevel.Debug); }
        }

        Log($"关闭全部窗口｜阶段=发送关闭消息｜已发={ok}/{list.Count}");
        return null;
    }

    /// <summary>用户在确认面板上按了「确定」——执行这个动作攒着的那件事。</summary>
    public static string? ConfirmPending(string id)
    {
        try
        {
            return id switch
            {
                "closeall" => ExecuteCloseAll(),
                "logout" => ExecuteLogout(),
                "shutdown" => ExecuteShutdown(),
                "restart-explorer" => ExecuteRestartExplorer(),
                _ => null,
            };
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("teaching", $"确认执行教学动作｜动作={id}", ex);
            return null;
        }
    }

}
