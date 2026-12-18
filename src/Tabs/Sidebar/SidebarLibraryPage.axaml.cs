using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Data;
using ClassSoftwareHub.Desktop.Platform;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Views;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// 「侧边布局 · 模块库」：搭积木那样拼侧边栏（2026-12-05 按 Win10 版拆页，本页只管模块与预览）。
/// 左 = 模块库（卡片），右 = 按真实侧边栏比例画的预览条。
/// 加点：把卡片拖进右边 / 点一下卡片（放到末尾）；排序：在右边拖；移除：拖出右边松手，或格子上的 ×。
/// 拖动是**自己画的**（Pointer 捕获 + 浮在上面的替身卡片），所以卡片会跟着指针走、
/// 预览里的模块会实时"让开位置"，松手才落位。结果存在 AppSettings.SidebarModuleIds，改完立刻生效。
///
/// ⚠️ 触摸和鼠标在这里是**两套启动规则**（这是必须的，别为了"统一"改回去）：
///    · 鼠标 = 按下即拖。鼠标没有"上下滑页面"这个手势，按下就是想拖东西。
///    · 触摸 = 先按住 400ms 再拖。手指落在卡片上时，人可能只是想滚页面；
///      如果我们一按下就抢走指针，页面就再也滚不动了（只能在空白处滑）—— 群里反馈过这个。
///      位移超过 12px 更是直接判定为"想滚"，把手势原封不动还给 ScrollViewer。
///
/// ⚠️ 移植说明（WinUI → Avalonia）：
///    · Page → <see cref="PageBase"/>；FrameworkElement → Avalonia 的 Control。
///    · WinUI 的 DispatcherQueueTimer → Avalonia 的 DispatcherTimer。
///    · WinUI 的 Storyboard/DoubleAnimation 在 Avalonia 没有 → 全部并进本页自己的
///      补间引擎（SlideTween，见「位移补间」一节）：尺寸、透明度、垫片高度都走它，
///      语义与原版一致（EaseOut cubic、时长不变）。
///    · 指针捕获：src.CapturePointer(e.Pointer) → e.Pointer.Capture(src)；
///      ReleasePointerCapture → Capture(null)；PointerDeviceType → e.Pointer.Type。
///    · ScrollViewer.ChangeView / VerticalOffset → Avalonia 只有 Offset（Vector），直接赋值。
///    · 主题：ActualTheme/ElementTheme → ActualThemeVariant/ThemeVariant。
/// </summary>
public sealed partial class SidebarLibraryPage : PageBase
{
    /// <summary>指针挪过这么多像素才算"在拖"，否则当点击。</summary>
    private const double DragSlop = 4;

    /// <summary>让位开的那条缝 = 格子高 56 + 间距 3。</summary>
    private const double GapDip = 59;

    /// <summary>触摸按下后，按住这么久才可能进入拖动模式。太短会误吞滚动，太长会觉得"点了没反应"。</summary>
    private const int TouchHoldMs = 400;

    /// <summary>闸门期间手指挪过这么多像素，就认定是"想滚页面"，直接放弃拖动。</summary>
    private const double TouchSlop = 12;

    /// <summary>
    /// 接管前额外要求：最近这么多毫秒内手指是**静止**的。
    /// ⚠️ 这条不是"手感微调"，是正确性所需：让 ScrollViewer 松手（WinUI 的 CancelDirectManipulations）
    ///    是在 DirectManipulation 线程上做的，落地要几十毫秒。如果手指在那一瞬间正好在滑，
    ///    DM 会先一步把这个触点判成"开始平移"，我们的捕获当场被抢走 —— 拖拽还是断。
    ///    所以等手指真的定住了再接管：定住期间那几十毫秒足够它松手落地。
    ///    （Avalonia 没有 DirectManipulation 这一套，但"等定住"仍能显著减少误判，保留。）
    /// </summary>
    private const int TouchStillMs = 150;

    /// <summary>"手指还在动"的判定容差：位移比之前多出这么多像素才算动了（忽略触摸自身的抖动）。</summary>
    private const double StillSlop = 3;

    /// <summary>
    /// 「等定住」的兜底上限：按够这么久就不再等了。
    /// 指尖慢慢漂移时"定住"可能永远不成立，但慢速漂移也抢不过我们 —— 几十毫秒里挪不到 1px。
    /// </summary>
    private const int TouchHoldMaxMs = 900;

    /// <summary>闸门检查的节拍。</summary>
    private const int GateTickMs = 60;

    /// <summary>ghost 收缩 / 展开的时长（卡片尺寸 ↔ 预览格子尺寸）。</summary>
    private const int MorphMs = 150;

    /// <summary>↑/↓ 交换动画的时长。</summary>
    private const int SwapMs = 210;

    /// <summary>让位（行跟着空档挪）的时长。跟空档的上下出现同一档，看着才是"一起动"。</summary>
    private const int SlotMs = 145;

    /// <summary>预览格子的尺寸，和真侧边栏一致。</summary>
    private const double TileW = 96;
    private const double TileH = 56;

    /// <summary>落位后"收势"的时长（装饰退场 + 「轻落一下」的收缩一起走完）。</summary>
    private const int SettleMs = 190;

    /// <summary>「轻落一下」那一下的最低点（时间进度 0~1）。</summary>
    private const double DipAt = 0.38;

    /// <summary>「轻落一下」的收缩幅度；1 = 不缩。</summary>
    private const double DipScale = 0.972;

    /// <summary>当前拼好的模块 id，顺序 = 侧边栏上从上到下。</summary>
    private readonly List<string> _ids = new();

    /// <summary>预览条里的模块格子（顺序同上）。⚠️ 拖动过程中**这个列表不变** ——
    /// 让位不靠真实布局，靠每行的 TranslateY，所以顺序一乱就对不上了。</summary>
    private readonly List<Control> _tiles = new();

    private string? _dragId;                // 正被按住的模块
    private bool _dragFromPreview;          // 是从预览里拖的，还是从库里拖的
    private bool _dragging;                 // 已越过阈值，真在拖了
    private IPointer? _heldPointer;         // 本轮按下的指针（原版记 PointerId，Avalonia 直接留引用比对）
    private Point _pressInRoot;
    private Control? _pressSource;
    private Border? _ghost;                 // 跟着指针跑的那张卡
    private Border? _hole;                  // 浮层里画的那个"空档"提示框
    private Border? _pad;                   // 末尾的垫片：空档打开时它长一格高，预览条跟着变长
    private Control? _hiddenRow;            // 从预览里拿起来后暂时收起来的那一行
    private int _holeSlot = -1;             // 空档开在第几个可见位置（-1 = 合上）
    private int _dragSrcIndex = -1;         // 拿起来的那一行在 _tiles 里的下标（-1 = 从模块库拖的）
    private double _rowsTop;                // 第一行在 PreviewPanel 里的 Y（按下那一刻量的）
    private bool _swapping;                 // ↑/↓ 的滑动动画正在进行（这段时间别再点）
    // ⚠️ 2026-12-08：原先这里还有 _toolSync「回声」闸门；设置页那几张卡片整组搬走后
    //    已经没有任何控件由本页托管，这个字段只剩注释在描述它，编译器 CS0414 也报了死字段。
    //    真需要闸门时再加回来，别留个"看着在用"的假守卫。

    /// <summary>
    /// 「展开面板高度」滑块的落盘防抖（2026-10-18 上游；2026-10-22 移植）。拖动一次会连着触发几十次 ValueChanged，
    /// 每次写一遍 settings.json 太浪费 —— 停手 350ms 再写。
    /// 必须挂字段：局部变量会被 GC 回收，timer 就再也不 tick 了。
    /// ⚠️ 移植说明：Avalonia 的 DispatcherTimer 没有 IsRepeating，单发靠 Tick 里 Stop()。
    ///
    /// ⛔ 2026-12-08：本字段连同它的实现一起是**死代码**（构建时 CS0169 直接指出）。
    ///    滑块搬走后没人再启停它，留着只会让人以为这里有防抖。已删除；
    ///    将来若在别处需要，照着 SidebarLookPage.DebouncedSave 那套现成写法加。
    /// </summary>
    private bool _flying;                   // 落位后的"收势"正在进行（这段时间别让新的拖动插进来）

    /// <summary>落位收缩幅度：1 = 平滑收势，<see cref="DipScale"/> = 轻落一下（「动画方案」卡切）。</summary>
    private double _dropDip = DipScale;
    private double _pageScrollOffset;       // 拖起来之前的滚动位置（拖的时候要把整页滚动锁掉）
    private double _maxMove;                // 按下之后指针走过的最大直线距离（用来看"这是想滚还是想拖"）

    // ── 触摸闸门 ──────────────────────────────────────────────────────────

    private bool _isTouch;                  // 这一轮按下是不是手指
    private bool _armed;                    // 指针已被我们接管（真能拖了）
    private bool _ending;                   // 正在自己收尾（此时 CaptureLost 是预期内的，别当"被打断"）
    private bool _latchScroll;              // 被意外打断后，滚动锁一直扣到手指抬起为止（别让页面顺着手跳）
    private DispatcherTimer? _holdTimer;    // 留住指针，闸门到点时才去 Capture
    private DateTime _downAt;               // 按下的时刻
    private DateTime _lastMoveAt;           // 手指最后一次"真的动了"的时刻（闸门靠它判断"定住没有"）

    // ── ghost 的形状（拖动时会从"库卡片"大小平滑变成"预览格子"大小）────────

    private double _srcW, _srcH;            // 按下时源元素的实际尺寸
    private Point _grabRatio;               // 抓点在源元素内的相对位置（0~1），换尺寸时按它保持跟手
    private Point _pointerInLayer;          // 最近一次指针位置（DragLayer 坐标）
    private Control? _ghostCard;            // ghost 里"库卡片"那一层
    private Control? _ghostTile;            // ghost 里"预览格子"那一层（两层交叉淡入淡出）
    private bool _ghostTileMode;            // ghost 现在是不是格子形态
    private bool _ghostFrameHooked;         // 是否已订阅每帧回调



    /// <summary>
    /// 侧边栏底部那排按钮里**某一颗**的显示开关（收起 / 常驻 / 位置复原 / 隐藏 / 打开应用，五颗各自一个）。
    /// 落设置后立刻让真侧边栏重排 —— 竖条的高矮、横条（贴上/下边）的宽窄都跟着**可见颗数**变
    /// （见 <c>ToolSidebarWindow.PlannedSize</c>）。
    /// ⚠️ 原版 ToggleSwitch.IsOn → Avalonia 的 ToggleSwitch.IsChecked（bool?）。
    /// </summary>

    // ── 常用工具 / 侧边栏开关 ─────────────────────────────────────────────
    // 2026-10-07 从「设置 → 常用工具」整块搬来（上游 2026-10-01 的改动：浮窗置顶 / 屏幕边缘侧边栏 /
    // 放置模式 / 贴哪条边）。逻辑原样保留，只把"加载中"的守卫从设置页的 _loading 换成这一页的 _toolSync。





    // ── 侧边栏放置模式 / 贴在哪条边 ───────────────────────────────────────
    // 这两项本质是"多个互斥选项里选一个"，跟「颜色模式」「更新通道」同类，
    // 一律做成下拉；不做成一排单选按钮（会把 Header 和控件挤到卡片两端，中间空出一大片）。







    // ── 动画方案（2026-10-01：两种落位收尾都挺好，留给用户自己挑） ──────────



    // ── 侧边栏样式（2026-10-11：展开 / 收起各留两套外观）───────────



    // ── 大小样式（2026-10-18 自上游 1.2.0 移植） ──────────────────────



    // ── 收起条长度（2026-10-17 用户要求"再加个长短调整功能"）────────────




    // ── 展开面板高度 / 自适应高度（2026-10-18 上游；2026-10-22 移植） ──────────────





    // ── 收起时离屏幕边缘（2026-10-11 上游；2026-10-22 移植） ──────────────────



    // ── 关机方式 ──────────────────────


    // ── 截图（2026-10-07 整组从「设置」页搬来，逻辑原样） ────────────────
    // 守卫从设置页那套 _loading 换成 _toolSync：这页的"回声"闸门就这一个。






    // ── 网格列数 / 布局切换 / 快捷按钮（2026-11-29）────────────────────

    private static readonly (string Id, string Name)[] QuickActions =
    {
        ("fold", "收起"), ("pin", "常驻"), ("hide", "隐藏"), ("openapp", "打开应用"),
        ("shutdown", "关机"), ("lock", "锁定"), ("restart", "重启"),
    };



    /// <summary>
    /// 快捷入口改成"点开弹窗选"（2026-11-29）：这里只刷新一句摘要。
    /// </summary>
    private void OnPageSizeChanged(object? sender, SizeChangedEventArgs e) => BuildLibrary();


    // ── 「侧边栏底部按钮」改成所有组件都能加（2026-11-29）──────────────
    // 数据源和快捷行是同一份 SidebarQuickButtons：这里勾上就等于加到快捷行，取消就移出。












    private static (string Glyph, string Name, string Id) QuickButtonSpecForPreview(string id)
        => id switch
        {
            "fold" => ("‹", "收起", id),
            "pin" => ("⊕", "常驻", id),
            "hide" => ("⊘", "隐藏", id),
            "openapp" => ("⌂", "打开应用", id),
            "shutdown" => ("⏻", "关机", id),
            "lock" => ("🔒", "锁定", id),
            "restart" => ("↻", "重启", id),
            _ => ("·", "", id),
        };


    public SidebarLibraryPage()
    {
        InitializeComponent();
        LoadFromSettings();
        Core.AppLog.Info("ui", "侧边布局子页｜模块库 已加载");

        // ⚠️ 挂在根上、并且 handledEventsToo: true —— 触摸闸门要判断"手指到底动没动"，
        //    而那时我们**还没捕获指针**，卡片自己的 PointerMoved 在手指滑出去之后就收不到了。
        WorkspaceRoot.AddHandler(InputElement.PointerMovedEvent, OnRootPointerMoved, RoutingStrategies.Bubble, true);
        WorkspaceRoot.AddHandler(InputElement.PointerReleasedEvent, OnRootPointerReleased, RoutingStrategies.Bubble, true);
        WorkspaceRoot.AddHandler(InputElement.PointerPressedEvent, OnRootPointerPressed, RoutingStrategies.Bubble, true);

        Loaded += (_, _) =>
        {
            Services.ThemeBrush.Probe(this, "SidebarLibraryPage.Loaded");
            Refresh();
        };
        ActualThemeVariantChanged += (_, _) => Refresh();
    }

    /// <summary>重建模块库与预览。外观类设置不在这里管（见 SidebarLookPage）。</summary>
    private void Refresh()
    {
        BuildLibrary();
        BuildPreview();

        if (SidebarButton is not null)
            SidebarButton.Content = ToolSidebarWindow.IsSidebarVisible ? "隐藏侧边栏" : "显示侧边栏";
    }
}
