using System;
using Avalonia;
using Avalonia.Controls;
using FluentAvalonia.UI.Controls;


namespace ClassSoftwareHub.Desktop.Views;

public sealed partial class ToolSidebarWindow : Window
{

    /// <summary>「收起」键的那个图标（内容会按贴边重建，所以要留住当前这个实例才好换箭头方向）。</summary>
    private FontIcon? _foldIcon;

    /// <summary>「常驻」键的图标（同上，钉住/松开要换样子）。</summary>
    private FontIcon? _pinIcon;

    /// <summary>网格面板顶条上那两颗的图标（跟 <see cref="_foldIcon"/> / <see cref="_pinIcon"/> 同步换样子）。</summary>
    private FontIcon? _gridFoldIcon;
    private FontIcon? _gridPinIcon;

    /// <summary>
    /// 暂时压住"自动收起"（按住型动作、以及"还有话要问用户"的确认面板期间）。
    ///
    /// 该状态必须**自己会过期**：若为普通 bool，一旦设了 true 而对面又没回来清（比如面板没弹出来、
    /// 用户没响应），侧边栏就**永远不再自动收起**。
    /// 现在本质是"压到某个时间点为止"，最长 `SuppressMaxSeconds`，到点自己恢复。
    /// </summary>
    public static bool SuppressAutoCollapse
    {
        get => DateTime.Now < _suppressUntil;
        set => _suppressUntil = value ? DateTime.Now.AddSeconds(SuppressMaxSeconds) : DateTime.MinValue;
    }

    private static DateTime _suppressUntil = DateTime.MinValue;

    /// <summary>压住自动收起的最长时间（秒）。确认面板活 10 秒，这里给够余量。</summary>
    private const int SuppressMaxSeconds = 15;

    /// <summary>
    /// 侧边栏当前在屏幕上的矩形（给"挨着它弹浮窗 / 弹提示"用）；还没建/拿不到就返回 null。
    ///
    /// **优先"刚被点出浮窗的那一条"**（见 <see cref="AnchorInstance"/>），
    ///    不是"一律优先右边那条"。左右两边同时显示时要贴着被点的那条弹，否则浮窗会跑到对面去。
    /// </summary>
    public static PixelRect? CurrentRect
    {
        get
        {
            var w = AnchorInstance();
            if (w is null) return null;
            try
            {
                var pos = w.WinPos();
                var size = w.WinSizePx();
                return new PixelRect(pos.X, pos.Y, size.Width, size.Height);
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// 挑一条"可见的"实例当锚点。
    ///
    /// **优先"刚被点出浮窗的那一条"**：只认右边那条时，侧边栏在左边（或「左右两边」时点左边）
    ///    弹出的浮窗会跑到屏幕右侧。哪条被点就跟哪条，上下边（自由模式）同理。
    /// </summary>
    private static ToolSidebarWindow? AnchorInstance()
    {
        if (_flyoutAnchor is { _visible: true }) return _flyoutAnchor;
        if (_pool.TryGetValue("right", out var r) && r._visible) return r;
        foreach (var w in _pool.Values) if (w._visible) return w;
        return null;
    }

    /// <summary>最近一次点出浮窗的那条边条（音量 / 亮度模块所在的那一条）。</summary>
    private static ToolSidebarWindow? _flyoutAnchor;

    /// <summary>把某条边条记为浮窗锚点 —— 在"点音量 / 点亮度"的那一刻调用。</summary>
    private static void SetFlyoutAnchor(ToolSidebarWindow window) => _flyoutAnchor = window;

    /// <summary>
    /// 浮窗该贴在屏幕哪条边（左/右/上/下）—— 跟着**被点击的那条边条**走。
    /// 一条边条都没有时返回 null，由调用方退回"读设置"。
    /// </summary>
    public static string? AnchorEdge => AnchorInstance()?._edge;

    /// <summary>
    /// 侧边栏**当前实际**贴的那条边（音量浮窗按它决定往哪边排）。
    ///
    /// 绝不能用 <c>App.Settings.Current.SidebarEdge</c> 代替：那是**停靠模式**的设置，
    ///    **自由模式**下它可能还是老值（`SidebarFreeEdge` 才是真身），用户还能把边条拖到任意一边。
    ///    读错方向时浮窗会被摆到边条的**另一侧**（等于屏幕外），又被 ClampToWork 夹回屏幕边缘，
    ///    正好压在边条（乃至合成器）身上，表现为"三个窗叠一起"。
    /// 移植说明：逻辑照搬上游（本仓库自由模式的真身在 SidebarFreeEdge / 实例 _edge）。
    /// </summary>
    public static string CurrentEdge
    {
        get
        {
            try
            {
                var inst = AnchorInstance();
                if (inst is not null) return inst._edge;

                // 没有可见实例：按设置推一个（音量浮窗一直挂右边，双双模式也取右）
                var want = DesiredEdges();
                return want.Contains("right") ? "right" : want[0];
            }
            catch
            {
                return "right";
            }
        }
    }

}
