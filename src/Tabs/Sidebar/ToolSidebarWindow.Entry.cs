using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class ToolSidebarWindow : Window
{
    // ── 对外入口 ─────────────────────────────────────────────

    /// <summary>显示侧边栏（托盘菜单等入口调用；并同步打开设置中的开关）。</summary>
    public static void ShowSidebar()
    {
        if (!App.Settings.Current.SidebarEnabled)
        {
            App.Settings.Current.SidebarEnabled = true;
            App.Settings.Save();
        }
        foreach (var w in SyncInstances()) w.Present();
        ApplyTopmostSetting();
    }

    /// <summary>
    /// 课件续页卡片出现时把侧边栏展开（卡片贴靠时侧边栏跟着撑开，见 SidebarResumePanel.AnchorFor）。
    /// 展开期间由 VolumeFlyoutGroup.HoldSidebar() 持续压住自动收起，直到卡片隐藏。
    /// </summary>
    public static void ExpandForCard()
    {
        foreach (var w in _pool.Values)
        {
            try { if (w._visible) w.Expand(); }
            catch (Exception ex) { Core.AppLog.Catch("sidebar", "为课件续页卡展开侧边栏", ex, Core.LogLevel.Debug); }
        }
    }
    /// <summary>隐藏：连同侧边栏里点开的附属悬浮窗一起收起；启用状态不变，下次启动仍会自动打开。</summary>
    public static void HideSidebar()
    {
        Services.FloatingWindowCoordinator.HideDetachedWindows();
        HideSidebarOnly();
    }

    private static void HideSidebarOnly()
    {
        foreach (var w in _pool.Values) w.HideSelf();
        _topmostWatch?.Stop();
    }

    /// <summary>
    /// 退出应用时把实例池里的窗口**真正关掉**（平时只是显隐，从不销毁）。
    /// 为什么必须有：desktop.Shutdown() 会漏窗口 ——
    ///    托盘「退出」后侧边栏常常是唯一活下来的那个窗口，把消息循环撑住、进程退不掉。
    /// </summary>
    public static void CloseForExit()
    {
        foreach (var w in _pool.Values.ToList())
        {
            try { w.Close(); } catch (Exception __ex) { AppLog.Catch("ui", "侧栏入口", __ex, LogLevel.Debug); }
        }
        _pool.Clear();
        _topmostWatch?.Stop();
        _topmostWatch = null;
        Core.AppLog.Info("window", "窗口关闭请求｜窗口=工具侧边栏｜触发=程序化 Close");
    }

    /// <summary>
    /// 按设置把实例集合对齐到"该有哪几条边"：该显示的建出来/显示，不该显示的藏起来。
    /// 返回**本次该显示的那些实例**（顺序：左 → 右；单条就是一个）。
    /// </summary>
    /// <param name="ratioEdge">
    /// 需要在显示之前就把沿边比例准备好的那条边（换边时用）。
    /// 先按旧比例 Present 再挪走会露出中间态（出现位置突变），所以要在实例
    /// "建出来 / 从池里取出来"的瞬间就写好吃到的比例。
    /// </param>
    /// <param name="ratio">与 <paramref name="ratioEdge"/> 配套的比例值。</param>
    private static List<ToolSidebarWindow> SyncInstances(string? ratioEdge = null, double ratio = -1)
    {
        var want = DesiredEdges();

        foreach (var kv in _pool)
            if (!want.Contains(kv.Key)) kv.Value.HideSelf();

        var list = new List<ToolSidebarWindow>();
        foreach (var e in want)
        {
            if (!_pool.TryGetValue(e, out var w))
            {
                w = new ToolSidebarWindow(e);
                _pool[e] = w;
            }

            // 新建的和复用的都要覆盖 —— 复用那条带着它上次的比例，正是"跳一下"的另一个来源
            if (ratioEdge == e && ratio >= 0)
                w._liveRatio = ratio;

            list.Add(w);
        }

        // 调用方没给比例（启动 / 重建 / 从侧边布局页回来）→ 用存档里那份。
        // 双边模式下两边共用同一个比例（存档里只有一份，拖动时本来就靠 _liveRatio 互相同步）。
        if (ratioEdge is null && App.Settings.Current.SidebarPosRatio >= 0)
        {
            foreach (var w in list) w._liveRatio = App.Settings.Current.SidebarPosRatio;
        }

        return list;
    }

    /// <summary>
    /// 设置说该有哪几条边。
    ///   · 贴靠模式（<c>dock</c>）：**只有左右两条边** —— <c>both</c> 拆成 left + right。
    ///   · 自由模式（<c>free</c>）：用户选的那**一条边**，左/右/上/下都行（<see cref="FreeEdgeSetting"/>），
    ///     贴上/下边时是横条（<see cref="IsFlat"/>）。自由模式**不提供「左右两边」**。
    /// </summary>
    private static List<string> DesiredEdges()
    {
        if (IsFreeMode) return new List<string> { FreeEdgeSetting };

        return App.Settings.Current.SidebarEdge switch
        {
            "left" => new List<string> { "left" },
            "both" => new List<string> { "left", "right" },
            // 贴靠模式只认左右。老设置里如果留着 top/bottom（那时贴靠也能贴上下边），这里一律归到右边 ——
            //    想贴上下边得切到自由模式。
            _ => new List<string> { "right" },
        };
    }

    /// <summary>自由模式贴的那条边（设置值认不出就退回 right）。</summary>
    private static string FreeEdgeSetting => App.Settings.Current.SidebarFreeEdge switch
    {
        "left" or "top" or "bottom" => App.Settings.Current.SidebarFreeEdge,
        _ => "right",
    };

    /// <summary>
    /// 音量浮窗（主音量 + 合成器）**全部收干净了**叫一声：边条这时候也该跟着收回去。
    ///
    /// 为什么必须有它：点「音量」时我们压住了自动收起（不然浮窗一抢焦点边条就缩），
    /// 那份压制一旦放开，边条自己的"失焦收起"**早就在被压制时错过了**，
    /// 结果就是"浮窗收了两键也缩了、边条却赖着不动"。所以在这儿显式叫它收。
    /// 钉了常驻（SidebarPinned）的不收 —— 用户明确要它留着。
    /// </summary>
    public static void CollapseAfterPopupsClosed()
    {
        foreach (var w in _pool.Values)
        {
            try
            {
                if (!w._visible || !w._expanded) continue;
                if (App.Settings.Current.SidebarPinned) continue;
                w.Collapse();
            }
            catch (Exception __ex) { AppLog.Catch("ui", "侧栏入口", __ex, LogLevel.Debug); }
        }
    }

    /// <summary>
    /// 「截屏」专用的收起：把边条收成那条细把手（**不是隐藏**），免得它被照进截图里。
    /// 边条展开着的时候才需要收；已经收着就啥也不做。
    /// </summary>
    public static void CollapseForCapture()
    {
        foreach (var w in _pool.Values)
        {
            try
            {
                if (!w._expanded) continue;
                w.Collapse(animate: false);               // 截图前必须当帧收干净，不然把淡出中的边条也照进去
            }
            catch (Exception __ex) { AppLog.Catch("ui", "侧栏入口", __ex, LogLevel.Debug); }
        }
    }

    public static bool IsSidebarVisible
    {
        get
        {
            foreach (var w in _pool.Values) if (w._visible) return true;
            return false;
        }
    }

    /// <summary>设置里的开关/边选项变了：开就显示、关就藏起来；边变了重新贴过去。</summary>
    /// <param name="ratioEdge">换边时：需要在建/取实例瞬间就吃到的沿边比例的那条边。</param>
    /// <param name="ratio">与 <paramref name="ratioEdge"/> 配套的比例值。</param>

    /// <summary>设置改完之后统一刷一遍：样式视图（含快捷行）+ 底排可见性 + 尺寸。</summary>
    private void RefreshAfterSettings()
    {
        try
        {
            SyncStyleViews();
            // ⚠️ 2026-12-06：底排逐颗显隐是在 ApplyEdgeLayout 里做的，以前这里不调它 ——
            //    于是设置页改了「底部按钮」开关后，已展开的侧边栏不会跟着变。
            ApplyEdgeLayout();
            ApplySize();
            MoveToEdge();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "刷新设置后的视图", ex, Core.LogLevel.Debug);
        }
    }

    public static void ApplySetting(string? ratioEdge = null, double ratio = -1)
    {
        if (!App.Settings.Current.SidebarEnabled) { HideSidebarOnly(); return; }
        foreach (var w in SyncInstances(ratioEdge, ratio))
        {
            w.Present();
            w.SnapToSetting();
            w.RefreshAfterSettings();
        }
        ApplyTopmostSetting();
    }
}
