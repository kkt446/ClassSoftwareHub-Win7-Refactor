using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering;
using Avalonia.Styling;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// ToolSidebarWindow 的**工具按钮与模块刷新**：打开主界面、应用模块、主题样式切换、工具点击分发、音量亮度长按和日志。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public sealed partial class ToolSidebarWindow
{
    /// <summary>隐藏：收起悬浮窗和附属工具；下次启动仍按启用设置自动打开。</summary>
    private void Hide_Click(object? sender, RoutedEventArgs e) => HideSidebar();

    /// <summary>
    /// 打开应用：把**主窗口**叫出来（可能收在托盘里、也可能只是最小化了）。
    /// 侧边栏是独立小窗，经常是屏幕上唯一露着的东西 —— 给老师留一条回主界面的近路。
    /// </summary>
    private void OpenApp_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            App.MainWindow?.ShowFromTray();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "打开主界面", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>设置里的模块清单变了（侧边布局页改完调它）：重建按钮 + 重新量尺寸贴边（左右两条都要）。</summary>
    public static void ApplyModules()
    {
        if (!App.Settings.Current.SidebarEnabled) return;
        foreach (var w in _pool.Values) w.RebuildModules();
    }

    /// <summary>
    /// 底排那几颗按钮（收起 / 常驻 / 位置复原 / 隐藏 / 打开应用）的显示开关变了
    /// （「侧边布局」页底部那六个开关，逐颗）。
    /// 跟换模块清单走同一条路：重排 + 重新量尺寸 —— 面板高矮、横条宽窄都跟着**可见颗数**变。
    /// </summary>
    public static void ApplyFooterSetting() => ApplyModules();

    private void RebuildModules()
    {
        try
        {
            BuildToolButtons();
            BuildGridButtons();
            SyncStyleViews();
            ApplyEdgeLayout();
            ApplySize();
            MoveToEdge();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "重建模块", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 「侧边布局」页改了**展开样式 / 收起样式** → 所有实例重排（跟换模块清单同一条路）。
    ///
    /// <para>
    /// 收起样式换的是**窗口尺寸**（grip 20×110 / 紧凑 12×72 → line 6×220），所以不能只换视图，
    ///    必须走完整的 ApplySize + MoveToEdge，否则收起条会按老尺寸贴边、看着就歪。
    /// </para>
    /// </summary>
    public static void ApplyStyle()
    {
        if (!App.Settings.Current.SidebarEnabled) return;
        foreach (var w in _pool.Values) w.RebuildModules();
    }

    /// <summary>
    /// 「侧边布局 → 收起条长度」滑杆动了 → 只把收起尺寸重算一遍（不重建模块按钮）。
    ///
    /// <para>
    /// 跟 <see cref="ApplyStyle"/> 的分工：那边是换**样式**（要重建按钮、换视图），
    ///    这边只动 <c>CollapsedDipW/H</c> 的两个长度值，滑杆拖动会连发很多次，
    ///    所以走这条轻路子（ApplySize + MoveToEdge + 圆角，不碰视图）。
    ///    展开态下改它没有可见变化（收起尺寸只在收起时用），但也不会出错。
    /// </para>
    /// </summary>
    public static void ApplyCollapsedLength()
    {
        if (!App.Settings.Current.SidebarEnabled) return;
        foreach (var w in _pool.Values) w.RefreshCollapsedMetrics();
    }

    /// <summary>收起条长度变了：重算尺寸 + 重新贴边（含圆角，长度短了圆角半径也会跟着缩）。</summary>
    private void RefreshCollapsedMetrics()
    {
        try
        {
            ApplySize();
            MoveToEdge();
            ApplyCornerRadius();
            BuildQuickBar();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "改收起条长度", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 按设置把四块视图摆好：两套展开样式（经典竖排 / 图标网格）二选一，
    /// 两套收起样式（抓手 / 细竖线）二选一。
    ///
    /// <para>
    /// ⚠️ 切换是**纯 IsVisible**，不动事件接线：CollapsedView 无论哪种收起样式都是同一层、
    ///    挂同一套按下/抬起/滑动处理器；GridPanel 与 ExpandedStack 同在一个 Grid 里，
    ///    可见的那块盖住另一块。
    /// </para>
    /// </summary>
    /// <summary>
    /// 标题行那颗「&lt;」：在「竖排列表」和「网格」之间切换（对应设置项 SidebarPanelStyle）。
    /// 2026-11-29：竖排工具一多就得滚动，用户要求给个一键切换。
    /// </summary>
    private void StyleToggle_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var toGrid = !UseGridStyle;
            App.Settings.Current.SidebarPanelStyle = toGrid ? "grid" : "classic";
            App.Settings.Save();
            SyncStyleViews();
            UpdateStyleToggleIcon();

            // 样式变了窗口宽高也得跟着变（网格是 3 列，比竖排宽），否则格子会挤在一起。
            ApplySize();
            MoveToEdge();
            ApplyCornerRadius();
            Core.AppLog.Info("sidebar", "展开样式切换｜样式=" + (toGrid ? "grid" : "classic"));
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "切换展开样式", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>「&lt;」在竖排时指向网格、在网格时指回竖排。</summary>
    private void UpdateStyleToggleIcon()
    {
        try
        {
            if (StyleToggleIcon is null) return;
            StyleToggleIcon.Glyph = UseGridStyle ? "\uE76B" : "\uE76B";
            if (StyleToggleButton is not null)
                Avalonia.Controls.ToolTip.SetTip(StyleToggleButton, UseGridStyle ? "切回竖排列表" : "切换成网格");
        }
        catch (Exception __ex) { AppLog.Catch("ui", "ToolSidebarWindow.Tools", __ex, LogLevel.Debug); }
    }



    private void Tool_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string id) return;
        try
        {
            var m = SidebarModules.Find(id);
            if (m is null) return;

            // 快捷应用的模块位本身没有动作（渲染时已换成应用磁贴；快捷行里若被选中，
            // 点它等同没点）—— 必须在落到下面的小浮窗分支之前拦住，否则会按 id 去开
            // 一个不存在的「pinned-apps」浮窗。
            if (m.Kind == SidebarModuleKinds.Pinned) return;

            // 讲台动作：按一下就干活（放大镜是"按住"型，走的是按下/松手那条路，不走这里）
            if (m.Kind == SidebarModuleKinds.Action)
            {
                // 「安全选项」= 弹一个三行小菜单（锁定 / 切换用户 / 注销），不直接干活
                if (m.Id == "security")
                {
                    ShowSecurityFlyout(b);
                    return;
                }

                // 「PPT 触控」= 弹二级菜单（两个开关），不直接切换
                // （自上游 dv1.2.1 移植；为什么是弹菜单而不是一按就切，见 ShowPptTouchFlyout 的注释）
                if (m.Id == "ppttouch")
                {
                    ShowPptTouchFlyout(b);
                    return;
                }

                // 「要先问一句」的动作（关全部）不能按老办法在 Run 之后就还焦点：
                //    侧边栏一失活，刚弹出来的确认面板就会被系统按"点了别处"关掉。
                //    Run 里已经按 AsksFirst 区分过了，这里只管把面板弹出来。
                var asks = TeachingActions.AsksFirst(m.Id);
                var hint = TeachingActions.Run(m.Id);

                if (hint is { Length: > 0 })
                {
                    // ① 边条**不许收**（失焦/空闲两条自动收起路都要压住，否则他还得重新点开）；
                    // ② 用**原生 Flyout** 弹确认（框架自带的描边/圆角/投影 + 点别处自动收）。
                    SuppressAutoCollapse = true;
                    var lines = hint.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    var title = lines.Length > 0 ? lines[0].Trim() : hint;
                    var body = lines.Length > 1 ? lines[1].Trim() : null;

                    var confirmed = false;

                    // 不只是"待确认"能走到这儿：出错时也会有提示（例如"截屏启动失败，看日志"）。
                    //    那种没什么可确认的，给个「知道了」就行 —— 不摆红色危险键、也不执行。
                    ShowConfirmFlyout(b, title, body, asks ? TeachingActions.ConfirmLabel(m.Id) : "知道了", () =>
                    {
                        if (!asks) return;                 // 纯提示：按掉就完事
                        confirmed = true;
                        SuppressAutoCollapse = false;
                        TeachingActions.ConfirmPending(m.Id);
                        Touch();
                    },
                    onClosed: () =>
                    {
                        // 面板没了：只有"没真执行"（取消 / 超时 / 点别处）才把焦点还给用户原来的窗口，
                        // 别打断讲课。真执行了就不还 —— 那些窗口刚被关掉，还给谁都不对。
                        if (!confirmed) TeachingActions.RefocusPrevious();
                    },
                    dangerStyle: asks);

                    // 这里**绝不能**再调 RefocusPrevious()：那会立刻把侧边栏踢下台，
                    //    刚弹出的面板当场被关掉 —— 这正是"前台有窗口时按了没反应"的直接原因。
                }
                else
                {
                    HideConfirmFlyout();
                    Collapse();
                }
                return;
            }

            // 贴边展开的常驻面板（音量 / 屏幕亮度）：挨着边条长一栏，不跳窗口、不开新窗
            if (m.Kind == SidebarModuleKinds.Panel)
            {
                if (m.Id == "brightness") ToggleBrightness();
                else ToggleVolume();
                return;
            }

            Collapse();                                        // 先把边条收起来，别挡着工具窗口
            if (m.Kind == SidebarModuleKinds.Page && m.Page is not null)
                App.MainWindow?.OpenToolSettings(m.Page);      // 拉出主窗口并跳到那一页
            else if (m.Kind == SidebarModuleKinds.Window)
            {
                // 独立窗口：文件快搜自己一扇浮窗，其余三件学科工具共用学科工具窗
                if (string.Equals(m.WindowTool, "file-search", StringComparison.Ordinal))
                    FileSearchWindow.ShowWindow();
                else if (string.Equals(m.WindowTool, "quick-lookup", StringComparison.Ordinal))
                    QuickLookupWindow.ShowWindow();               // 查阅单词小浮窗（1.8）
                else if (string.Equals(m.WindowTool, "ppt-resume", StringComparison.Ordinal))
                    PptResumeService.Current.OpenPanel();
                else if (string.Equals(m.WindowTool, "hash-check", StringComparison.Ordinal))
                    HashCheckWindow.Show();                       // 哈希校验小浮窗（1.8）
                else if (string.Equals(m.WindowTool, "image-color", StringComparison.Ordinal))
                    ImageColorWindow.Show();                      // 图片取色小浮窗（1.10）
                else if (string.Equals(m.WindowTool, "qrcode", StringComparison.Ordinal))
                    QrShareWindow.Show();                         // 二维码分享小浮窗（1.2.3-insider1.1）
                else if (string.Equals(m.WindowTool, "markdown", StringComparison.Ordinal))
                    MarkdownWindow.Show();                        // Markdown 写作窗（1.2.3-insider1.1）
                else if (string.Equals(m.WindowTool, "free-view", StringComparison.Ordinal))
                    FreeViewWindow.Show();                        // 自由视角（1.2.3-insider1.2）
                else
                    SubjectToolsWindow.ShowTool(m.WindowTool);   // 单开一扇轻量窗，不碰主界面
            }
            else
                ToolPaletteWindow.ShowTool(m.Id);              // 小浮窗
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "打开工具", ex, Core.LogLevel.Debug);
        }
    }


    // ── 贴边面板（音量 / 屏幕亮度）──────────────────────────────────────────

    /// <summary>
    /// 「音量」模块的入口：**边条不收**（浮窗是挨着边条长出来的一栏，边条留着才像一个整体），
    /// 直接把主音量浮窗开在边条内侧；浮窗里再点「展开」看合成器。
    /// 必须先把自动收起压住：浮窗一显形就抢焦点，边条会以为自己"失焦"当场缩回去。
    /// </summary>
    private void ToggleVolume()
    {
        SuppressAutoCollapse = true;
        SetFlyoutAnchor(this);          // 必须在这之前：浮窗的边/锚点都看它（点左条就贴左边弹）
        Log("模块点击｜模块=音量｜动作=开合音量浮窗｜锚点=" + _edge);
        try
        {
            VolumeWindow.Toggle(VolumeWindow.Target.Volume);
            Log($"模块结果｜模块=音量｜浮窗可见={(VolumeWindow.IsVisible ? "是" : "否")}"
                + (VolumeWindow.IsVisible ? "" : "｜提示=点击开但浮窗未显示，详见 app.log"));
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "开合音量浮窗｜模块=音量", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 「屏幕亮度」模块：跟音量**同一个浮窗**（换成亮度那一栏：下面那颗键是自动亮度，没有二级浮窗）。
    /// 其余（挨着边条、边条不收）完全一样。
    /// </summary>
    private void ToggleBrightness()
    {
        SuppressAutoCollapse = true;
        SetFlyoutAnchor(this);          // 同音量：亮度的浮窗也必须贴在被点的那条边条上
        Log("模块点击｜模块=屏幕亮度｜动作=开合亮度栏｜锚点=" + _edge);
        try
        {
            VolumeWindow.Toggle(VolumeWindow.Target.Brightness);
            Log($"模块结果｜模块=屏幕亮度｜浮窗可见={(VolumeWindow.IsVisible ? "是" : "否")}"
                + (VolumeWindow.IsVisible ? "" : "｜提示=点击开但浮窗未显示，详见 app.log"));
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "开合亮度浮窗｜模块=屏幕亮度", ex, Core.LogLevel.Debug);
        }
    }

    private void EndHold(string id)
    {
        try { TeachingActions.End(id); }
        finally { SuppressAutoCollapse = false; }
    }

    // ── "要先问一句"的原生 Flyout ────────────────────────────
    //
    // 为什么是原生 Flyout（而不是自己开个小窗口）：自己开窗要自己管窗口边框/背景/置顶/圆角。
    // 用框架的 Flyout：描边/圆角/投影/主题全归系统，点别处自动收（light dismiss），也不用管 z 序。
    //
    // 移植说明：原版那句 `ShouldConstrainToRootBounds = false`（不把 Flyout 裁在 92dip 宽的
    //    边条窗口里）在 Avalonia 没有 —— Avalonia 的 Popup/Flyout 天生就是独立弹层，不裁边。
    //    资源键 ButtonBackground* / ButtonForeground* / ButtonBorderBrush* 在 Avalonia Fluent
    //    主题里同名存在，红底危险键那套写法可以原样照搬。

    /// <summary>
    /// 在边条旁边弹一个原生确认 Flyout（红底确定键）。
    /// `onClosed`：面板消失后调（不管用户是按了红键、按取消、点别处还是超时自动收）。
    /// </summary>



    // ── 日志 ─────────────────────────────────────────────────

    private static void Log(string message)
    {
        try
        {
            // 移植说明：上游 dv1.1.0 起日志统一走 Core.AppLog（带级别、写 logs\ 子目录）。
            Core.AppLog.Info("sidebar", message);
        }
        catch (Exception __ex) { AppLog.Catch("ui", "ToolSidebarWindow.Tools", __ex, LogLevel.Debug); }
    }
}
