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
/// 屏幕边缘侧边栏：贴在屏幕的某一条边上（上下左右都能放）。
/// 全屏放 PPT / 视频时够不到任务栏，从边上点一下就能用工具。
///   · 收起 = **两套样式**：grip 圆角抓手（20×110，紧凑 12×72）｜ line 细竖线（窗口缩成 6×220 的圆角细线）。
///     都是"点一下展开"，按住可自由拖动，松手后吸附到最近的屏幕边缘（见 <see cref="Strip_PointerMoved"/>）。
///   · 展开 = **两套样式**：classic 工具竖排列表 + 底排五颗（原版）｜
///     grid 图标网格（4 列一页 + 分页点）+ 快捷设置行。见 <see cref="SyncStyleViews"/>。
/// 位置（贴哪条边）会记在设置里；沿边位置同样记忆（松手落盘、启动恢复，见 <see cref="_liveRatio"/>）；
/// 「位置复原」= 回到右边的居中位置。
/// 置顶、不进任务栏、无标题栏、不能缩放/最大化/最小化。
///
/// **左右两边可以同时显示**（设置里选「左右两边」= <c>SidebarEdge</c> 为 "both"）。
/// 所以它不再是个单例 —— 见 <see cref="_pool"/>：一条边一个实例，设置里的 "both" 会被拆成 left + right 两条。
/// 两条在拖动过程中靠内存里的 <see cref="_liveRatio"/> 保持上下位置一致；拖任意一条时对面实时跟随（<see cref="FollowPartner"/>）。
/// 上边 / 下边**只有单条**。
///
/// 两种模式（<c>SidebarMode</c>）——
///   · <c>dock</c> 贴靠模式：**只贴左右两条边**（可选「左右两边」同时显示两条），沿边位置拖动时内存联动
///     （<see cref="_liveRatio"/>）；上/下边**不归它管**。
///   · <c>free</c> 自由模式：**四条边都能吸**（左/右/上/下），贴哪条边存 <c>SidebarFreeEdge</c>，
///     贴上/下边时是横条。它**不是**"浮在屏幕中间不吸边"—— 侧边栏永远吸在某条边上。
/// 两种模式走的是**同一套**实例池与吸附逻辑（<see cref="_pool"/> / <see cref="SyncInstances"/>），
/// 差别只在"允许哪几条边"（见 <see cref="DesiredEdges"/>）与"松手时把边存进哪个设置"（<see cref="DockToNearestEdge"/>）。
///
/// 用法：<c>ToolSidebarWindow.ShowSidebar()</c> / <c>HideSidebar()</c> / <c>ApplySetting()</c>。
///
/// ⚠️ 移植说明（WinUI → Avalonia）：
///   · AppWindow（Move/Resize/MoveAndResize/Position/Size，全是物理像素）→ 统一改走 Win32
///     <c>SetWindowPos / GetWindowRect</c>（无边框窗口外框 = 客户区，坐标语义与原版完全一致），
///     封成本类底部的 <c>MoveWin / ResizeWin / MoveResizeWin / WinPos / WinSizePx</c>；
///   · DisplayArea.Primary.WorkArea → Avalonia <c>Screens.Primary.WorkingArea</c>（同为物理像素）；
///   · DispatcherQueueTimer → Avalonia <see cref="DispatcherTimer"/>；
///   · ElementCompositionPreview 的透明度动画 → 普通 Opacity + 按帧计时器（见 SetPanelOpacity /
///     FadePanelOpacity 的移植注释）；
///   · 原生 Flyout → Avalonia <see cref="Flyout"/>（ShouldConstrainToRootBounds 在 Avalonia 没有
///     对应属性，Flyout 默认就不裁在宿主窗口里）；
///   · UISettings 取系统强调色 → Avalonia PlatformSettings.PlatformColorValues（取不到给兜底色）。
/// </summary>
public sealed partial class ToolSidebarWindow : Window
{
    // 收起时那条的厚度（竖条=宽，横条=高）—— 圆角抓手（grip）样式。
    // 与上游原版一致的尺寸口径：标准档 20×110、紧凑档 12×72，内芯 5×48 / 4×34（见 ApplyCollapsedGrip），
    //   收起态**不画 1px 描边**（见 FinishCollapse / Expand，上游同款）。
    //   注意：8dip 扁条属于**细竖线**样式，
    //   细竖线有自己的 LineThicknessDip（6×220），两套不要混用同一个值。
    private const int CollapsedThicknessDip = 20;
    private const int CollapsedCompactThicknessDip = 12;
    /// <summary>圆角抓手（grip）样式收起时的长度（竖条=高）。用户可在「侧边布局 → 收起条长度」里改，见 <see cref="CollapsedLenDip"/>。</summary>
    private const int CollapsedLengthDip = 110;
    private const int CollapsedCompactLengthDip = 72;
    // Win32 ShowWindow 的 nCmdShow 值（与 FlyoutChrome / ToolPaletteWindow 同一套私有常量；
    // Platform.NativeMethods 只收 int 参数，不在业务代码里另写 DllImport）
    private const int SW_SHOW = 5;
    private const int SW_HIDE = 0;
    private const int PanelThicknessDip = 92;       // 展开后的厚度（竖着放时=宽）
    /// <summary>
    /// <b>已不参与高度计算</b>（上游已改为按内容实测，见 <c>ExpandedHeight</c>）。
    /// 留着只是因为下面那段说明还在解释老算法为什么"模块少还空一大块"。
    /// </summary>
    private const int PanelLengthDip = 450;         // 展开后的长度（竖着放时=高）—— 旧算法的下限
    private const int PanelThicknessFlatDip = 112;  // 上/下边时：两行（工具一行、按钮一行）的高度
    private const int PanelLengthFlatDip = 470;     // 上/下边时：展开面板长度的**下限**（真实宽度按内容算，见 PlannedSize）

    /// <summary>展开面板高度占比的允许区间（「侧边布局」页那根滑块的上下限）。</summary>
    public const double MinHeightRatio = 0.45;
    public const double MaxHeightRatio = 0.95;
    /// <summary>没调过时的默认占比。</summary>
    public const double DefaultHeightRatio = 0.75;

    /// <summary>
    /// 单列（竖着一条）时，展开面板最多能占工作区高度的几成。
    ///
    /// 该值是用户可调项（0.45～0.95，默认 0.75，见「侧边布局 → 展开面板高度」），
    /// 不要改回 const。
    /// 存档字段 <c>AppSettings.SidebarHeightRatio</c>。
    ///
    /// 它**只是封顶，不是"给个固定高度"**：面板高度仍由 <c>ExpandedHeight</c> 按内容 Measure 实测，
    ///    模块少的时候该多矮就多矮。超出的部分交给工具区滚动：
    ///    <c>ApplyScrollLimit</c> 里的 <c>ToolsScroll.MaxHeight</c> 就是拿这个上限算出来的。
    /// </summary>
    private static double SingleColumnMaxHeightRatio
    {
        get
        {
            try
            {
                var v = App.Settings.Current.SidebarHeightRatio;
                // 存档里可能是 0（老档没这个键）、NaN、或者被人手改成离谱值 —— 一律夹回来
                if (double.IsNaN(v) || v <= 0) return DefaultHeightRatio;
                return Math.Clamp(v, MinHeightRatio, MaxHeightRatio);
            }
            catch
            {
                return DefaultHeightRatio;
            }
        }
    }

    /// <summary>
    /// 展开面板高度是否**跟随内容**（用户可调开关）。
    /// · true = 自适应：高度按里面模块实测，<see cref="SingleColumnMaxHeightRatio"/> 只当上限；
    /// · false = 锁定：高度就是「占比 × 工作区高度」，模块少时下面留白。
    /// 存档字段 <c>AppSettings.SidebarHeightAuto</c>，默认 true（= 保持"按内容实测"的行为）。
    /// </summary>
    private static bool HeightAuto
    {
        get
        {
            try { return App.Settings.Current.SidebarHeightAuto; }
            catch { return true; }
        }
    }

    /// <summary>
    /// 展开时面板的淡入时长（毫秒）—— 跟滑入同时进行，滑到一半内容已经全实。
    /// 面板从屏幕外滑入（见 <see cref="ExpandInPlace"/>），不做原地淡入。
    /// </summary>
    private const double ExpandFadeMs = 140;

    /// <summary>
    /// 展开滑入时长（毫秒）。220 ≈ 一眼看得出来在动、又不至于让人等 —— 触摸屏上这个速度也不拖沓。
    /// </summary>
    private const double ExpandSlideMs = 220;

    /// <summary>滑入每帧间隔（毫秒）。15ms ≈ 66fps，SetWindowPos 只改坐标，代价很低。</summary>
    private const int SlideFrameMs = 15;

    /// <summary>收起时"原地淡出"的时长（毫秒）—— 只在没有窗口可滑的兜底路径上用。</summary>
    private const double CollapseFadeMs = 110;

    /// <summary>
    /// 收起滑出时长（毫秒）。比展开（<see cref="ExpandSlideMs"/>）略短：收起要利落，
    /// 拖太久面板会一直糊在画面边上。
    /// </summary>
    private const double CollapseSlideMs = 200;

    /// <summary>
    /// 底部按钮那一排在竖条里的高度增量 —— 以原五颗全显为基数的经验值。
    /// 注意它**不是**按钮的真实高度：面板高度基数
    /// <see cref="PanelLengthDip"/>（450）里本来就已经含了标题和一段留白，这 94 只是把底排"补齐"。
    /// 底排为**逐颗开关**后，这里必须按**可见颗数**摊算（见 <see cref="FooterDipFor"/>），
    ///    不能写成 <c>n × 44</c> 这种"真实高度" —— 会跟 450 的基数重复计算，面板凭空长一截。
    /// </summary>
    private const int FooterBaseDip = 94;

    /// <summary>底排可见 <paramref name="visible"/> 颗时，竖条高度里的增量（0 颗 = 完全不留）。</summary>
    private static int FooterDipFor(int visible) =>
        visible <= 0 ? 0 : (int)Math.Round(FooterBaseDip * visible / 5.0);

    /// <summary>
    /// 上/下边（横条）下**只有工具那一行**时的高度（= 底排一颗都不显示）。
    /// 两行版是 <see cref="PanelThicknessFlatDip"/>（112）；底排一颗都没有时只剩一行，
    /// 面板上下的 padding（5+6）+ 外框（2）+ 工具按钮的行高（图标 20 + 间距 3 + 文字 11 ≈ 54）
    /// ≈ 67，给几像素余量取 72。不跟着缩的话底下会空出一大块；反过来给小了会把按钮裁掉。
    /// </summary>
    private const int PanelThicknessFlatBareDip = 72;

    // 上/下边（横条）时底排按钮的排版参数。
    // 横条宽度必须容得下**底排这一整排**（见 PlannedSize），不然最后一颗会被面板裁掉。
    private const int FooterFlatButtonWidthDip = 104;   // 底排每个按钮的最小宽度
    private const int FooterFlatSpacingDip = 8;         // 底排按钮之间的间距
    private const int FlatRowPadDip = 24;               // 横条里每一行的左右内边距 + 余量

    // ── 展开样式的第二套：图标网格（grid）───────────────────────
    // 尺寸全部按 dip 写，算式在 GridPanelDip() 里，改这里就整块跟着变。
    // 格子边长是**用户可调**的一项（SidebarGridCellSize）：格子是正方形，
    //   宽高共用同一个数，面板宽高由它乘列数 / 行数推出来（见 GridCellDip）。
    private const int GridCellDefaultDip = 60;          // 格子边长的默认值（与老版本观感一致）
    private const int GridCellMinDip = 48;              // 能缩到多小（再小图标与两字短名挤不下）
    private const int GridCellMaxDip = 96;              // 能放到多大（再大贴上下边时 8 列会超屏）
    private const int GridGapDip = 6;                   // 格子之间的缝
    private const int GridPadDip = 8;                   // 面板四周内边距（= GridPanel 的 Margin）
    private const int GridHeaderDip = 26;               // 顶条（标题 + 四颗小图标键）的高度
    private const int GridSectionGapDip = 6;            // 顶条 / 网格 / 分页点 / 快捷设置行 之间的间距
    private const int GridDotsDip = 28;                 // 分页行高度（◀ ● ● ● ▶ 一行；触摸靶需足够大）
    private const int GridQuickDip = 56;                // 快捷设置行的高度
    private const int GridColsSide = 4;                 // 贴左右边时一页几列
    private const int GridRowsSide = 2;                 // 贴左右边时一页几行
    private const int GridColsFlat = 8;                 // 贴上下边时一页几列（横条宽，一行铺开）
    private const int GridRowsFlat = 1;                 // 贴上下边时一页几行

    // 翻页过渡：当前页淡出 → 换内容 → 新页淡入（见 GoToPage / FadeGridTo）。
    // 只动 Opacity：教室里那批老机器滚不动逐帧位移，透明度是最廉价的一种。
    private const double GridFadeOutMs = 70;
    private const double GridFadeInMs = 100;

    // ── 收起样式的第二套：细竖线（line）─────────────────────────
    // 窗口厚度不能给到太细：RoundedCorners 的圆角半径固定 8dip，
    //    窗口比 16 还窄的话 GDI 区域裁剪会把两端裁成尖的（椭圆比矩形宽）。
    //    现取 6dip（药丸形）。窗口本身就是那条线，悬停反馈走 LineHover 整条亮。
    private const int LineThicknessDip = 6;             // 竖线样式：窗口厚度（竖条=宽，横条=高）
    private const int LineLengthDip = 220;              // 竖线样式：窗口长度（竖条=高）的默认值（可被「收起条长度」覆盖）

    /// <summary>
    /// 收起条长度（dip）—— 用户可调（「侧边布局 → 收起条长度」）。
    /// 设置里 <c>SidebarCollapsedLength</c> ≤ 0 = 用样式自带默认（抓手 <see cref="CollapsedLengthDip"/> /
    /// 细竖线 <see cref="LineLengthDip"/>）；&gt; 0 = 用户钉死的值（两个样式共用，越界值在
    /// <see cref="MinCollapsedLengthDip"/>~<see cref="MaxCollapsedLengthDip"/> 之间夹住）。
    /// </summary>
    private static double CollapsedLenDip(int styleDefault)
    {
        var v = App.Settings.Current.SidebarCollapsedLength;
        if (v <= 0) return styleDefault;
        return Math.Clamp(v, MinCollapsedLengthDip, MaxCollapsedLengthDip);
    }

    /// <summary>收起条长度可调范围（dip）。60 太短会点不着、400 已经比展开面板还长，都不合适。</summary>
    public const int MinCollapsedLengthDip = 60;
    public const int MaxCollapsedLengthDip = 400;

    // ── 大小样式（标准 / 紧凑）────────────
    //
    // 上游有两档：
    //   · SidebarDensity（收起态）：standard = 现在这套；compact = 细条 + 小图标小字，
    //     但**按钮点击区域不跟着缩到底**（细条上的键必须点得中）。
    //   · SidebarExpandedDensity（展开态）：same（默认）= 跟随收起态；标准 / 紧凑 = 固定。
    // 本移植版的收起条尺寸已有自己的一套（8dip 粗条 / 6dip 细线 + 长度可调），
    // 所以"紧凑"落地为**图标与文字缩放 + 面板厚度收窄**，点按区域仍保留原尺寸。

    /// <summary>收起态是不是紧凑（认不出的值一律当 standard）。</summary>
    public static bool CompactCollapsed =>
        string.Equals(App.Settings.Current.SidebarDensity, "compact", StringComparison.OrdinalIgnoreCase);

    /// <summary>展开态是不是紧凑。<c>same</c> = 跟随收起态。</summary>
    public static bool CompactBody =>
        (App.Settings.Current.SidebarExpandedDensity ?? "same").ToLowerInvariant() switch
        {
            "compact" => true,
            "standard" => false,
            _ => CompactCollapsed,   // same / 认不出的值
        };

    /// <summary>紧凑态下工具图标/文字的缩放（1 = 标准）。</summary>
    public const double CompactScale = 0.82;

    /// <summary>紧凑态下面板厚度收窄多少 dip（竖条=宽）。</summary>
    public const int CompactPanelShrinkDip = 16;

    /// <summary>
    /// 展开面板的厚度（dip）：标准 92，紧凑档再收 <see cref="CompactPanelShrinkDip"/>。
    /// 只改**厚度**、不改长度与按钮最小高度 —— 收窄是为了少占地方，不是为了把键变小。
    /// </summary>
    private static int ExpandedThicknessDip =>
        Math.Max(60, PanelThicknessDip - (CompactBody ? CompactPanelShrinkDip : 0));

    /// <summary>
    /// 某套收起样式**自带**的长度默认值（dip）——「侧边布局」页显示"默认（110）"用。
    /// 设置里 <c>SidebarCollapsedLength</c> 为 0 时实际就是它。
    /// </summary>
    public static int DefaultCollapsedLengthDip(bool line) => line ? LineLengthDip : GripDefaultLengthDip;

    /// <summary>收起条拖动判定阈值（dip）。小于它仍按点击展开。</summary>
    private const double DragThresholdDip = 4;

    /// <summary>收起条悬停提示；拖动期间临时拿掉，免得提示气泡跟着窗口跑。</summary>
    private const string CollapsedTip = "点一下展开，按住可拖动换边";

    /// <summary>
    /// 按边缓存的窗口实例（键 = left | right | top | bottom）。
    ///
    /// 竖直状态要能**左右同时**显示侧边栏，所以从"单例"改成了"一条边一个实例"。
    /// 建过的实例留着复用 —— 切边只是显隐，不反复建窗。当前该显示哪几条见 <see cref="SyncInstances"/>。
    /// 设置里的 "both" 在这儿会被拆成 left + right 两个实例，每个实例的边存 <see cref="_edge"/>（不读设置）。
    /// 换边 / 换模式都只是改这个字典里"该显示哪几条" —— 同一条路（<see cref="SyncInstances"/>）。
    /// </summary>
    private static readonly Dictionary<string, ToolSidebarWindow> _pool = new();
    private static DispatcherTimer? _topmostWatch;

    /// <summary>底排可见按钮签名的上一次值（只有变化时才写一条日志，避免重排时刷屏）。</summary>
    private static string _lastFooterSignature = "";
    private static IntPtr _lastTopmostForeground;

    /// <summary>这条实例贴的边：left | right | top | bottom。**实例级** —— 设置里那个 "both" 是拆出来的两条，不是它的值。</summary>
    private readonly string _edge;

    private bool _expanded;

    /// <summary>
    /// 沿边位置比例（0~1，-1 = 居中）。
    /// 内存里的实时值，拖动期间必须无条件更新（只更新双边模式会导致单边永远居中）。
    /// 存档那份在 <see cref="SettingsStore.SidebarPosRatio"/>：松手时写（<see cref="DockToNearestEdge"/>）、
    /// 启动/重建时读（<see cref="SyncInstances"/>）。
    /// </summary>
    private double _liveRatio = -1;

    private int _collapseEpoch;                            // 收起滑出/抓手淡入的批次号：展开、再次收起都能把它作废

    /// <summary>
    /// 正在走「面板淡出 → 变身竖线」这条路。
    /// 失焦（Deactivated）和进程内按下钩子常常接连触发两次 <see cref="Collapse"/>：
    /// 第二次会落到「没展开 → 直接 FinishCollapse」分支，把 110ms 淡出整个跳掉 ——
    /// 面板瞬间缩成线、竖线又落在另一个位置，表现为位置跳变。
    /// 因此淡出期间重复的收起请求一律忽略，交给在跑的那一次收尾。
    /// </summary>
    private bool _collapsing;

    private bool _shownOnce;
    private bool _visible;

    /// <summary>圆角（Win11 走 DWM，Win7/10 走窗口区域裁剪）。挂在 Resized 上跟着尺寸重算。</summary>
    private RoundedCorners? _corners;

    private readonly DispatcherTimer _idle;

    /// <summary>
    /// 「点别处就收起」的看守计时器。
    ///
    /// 为什么不能只靠 <c>Deactivated</c>：侧边栏是 Topmost 工具窗口，点别处时常常收不到可靠的失焦通知
    /// （或收到时 <see cref="SuppressAutoCollapse"/> 正立着），于是"没钉住"的展开面板会一直摊着。
    /// 这里每 150ms 看一眼前台窗口：只要不是自己、也不是自己的弹层（Flyout/Popup 都是
    /// 本进程里 owner 指向本窗口的子窗口）就收起。点主界面、点桌面、点别的程序都算"别处"。
    /// 钉住（常驻）/ 按住不放 / 有弹层挂着时一律不动，跟 <see cref="_idle"/> 的规矩一致。
    /// </summary>
    private DispatcherTimer? _outsideWatch;

    /// <summary>面板透明度过渡用的按帧计时器（展开淡入 / 收起淡出共用，一次只有一个）。</summary>
    private DispatcherTimer? _fadeTimer;

    /// <summary>展开滑入用的按帧计时器（只挪位置）。收起 / 隐藏 / 重排一律先 <see cref="StopSlide"/>。</summary>
    private DispatcherTimer? _slideTimer;

    /// <summary>滑入批次号：作废已经排上的那一拍（窗口被别的路挪过之后，计时器不能再把它拖回去）。</summary>
    private int _slideEpoch;

    /// <summary>最近一次滑入的目标落点：收起打断滑入时用来把面板先摆正（见 <see cref="Collapse"/>）。</summary>
    private PixelPoint _slideTarget;

    /// <summary><see cref="_slideTarget"/> 是否有效（没滑过就没有目标）。</summary>
    private bool _hasSlideTarget;

    /// <summary>展开面板里的工具按钮（按「侧边布局」的模块清单动态生成，见 BuildToolButtons）。</summary>
    private readonly List<Button> _toolButtons = new();

    // ── 快捷应用（自上游 dv1.2.4-insider1.4「Pinned 模块」移植）────────────

    /// <summary>
    /// 是否真的有一栏快捷应用要显示：pinned-apps 模块还在「侧边布局」清单里、
    /// 且至少添加过一个应用（与上游 ToolSidebarWindow.HasPinnedApps 同口径）。
    /// </summary>
    private static bool HasPinnedApps
    {
        get
        {
            var settings = App.Settings.Current;
            if ((settings.PinnedApps?.Count ?? 0) == 0) return false;

            return (settings.SidebarModuleIds ?? Array.Empty<string>())
                .Any(id => SidebarModules.Find(id)?.Kind == SidebarModuleKinds.Pinned);
        }
    }

    /// <summary>
    /// 按 <c>AppSettings.SidebarModuleIds</c> 取出 Pinned 模块（本地约定：一个就够）与对应的应用清单。
    /// 应用在这时补 Id（<see cref="PinnedAppLauncher.EnsureIds"/>，幂等）—— 磁贴的 Tag 靠它认。
    /// </summary>
    private static (SidebarModule? Module, List<PinnedApp> Apps) TakePinned()
    {
        var settings = App.Settings.Current;
        SidebarModule? module = null;
        foreach (var id in settings.SidebarModuleIds ?? Array.Empty<string>())
        {
            if (SidebarModules.Find(id)?.Kind == SidebarModuleKinds.Pinned) { module = SidebarModules.Find(id); break; }
        }

        if (module is null) return (null, new List<PinnedApp>());

        PinnedAppLauncher.EnsureIds();
        return (module, settings.PinnedApps ?? new List<PinnedApp>());
    }

    /// <summary>
    /// 「展开样式 = 图标网格」那一套的格子（模块 + 固定补的「主页 / 设置」两颗）。
    /// 只建一次、之后靠 <see cref="RenderGridPage"/> 搬进搬出 <c>ToolGrid</c> 翻页 ——
    ///    重建 Button 会让悬停动画、按住型（放大镜）的手势捕获全部断掉。
    /// </summary>
    private readonly List<Control> _gridCells = new();

    /// <summary>网格当前在第几页（0 起）。模块清单变少时会被 <see cref="RenderGridPage"/> 归零。</summary>
    private int _gridPage;

    /// <summary>网格翻页过渡用的按帧计时器（淡出 / 淡入共用，一次只有一个）。</summary>
    private DispatcherTimer? _gridFadeTimer;

    /// <summary>翻页过渡的批次号：新的翻页请求 / 取消会作废上一次还没跑完的那一段。</summary>
    private int _gridFadeEpoch;

    /// <summary>过渡收尾时要换到哪一页（-1 = 没有待换的页）。淡出期间连点只改这里，不重启动画。</summary>
    private int _gridFadeTarget = -1;

    /// <summary>过渡是不是正处在"淡出"这一段：只有这一段才适合把连点合并掉。</summary>
    private bool _gridFadingOut;

    /// <summary>收起条现在算不算"悬停中"（鼠标 / 手指搭在上面）。两套收起样式都用它换色。</summary>
    private bool _hover;

    /// <summary>
    /// 悬停的**两个来源**：直接搭在竖线上（Avalonia 指针事件）｜ 搭在隐形热区上（原生窗口，见 <see cref="_hitPad"/>）。
    /// 取"或"再统一刷 —— 从热区挪到竖线上时两边会先后收到进入/离开，直接各写 <see cref="_hover"/>
    /// 会让线闪一下。
    /// </summary>
    private bool _hoverStrip, _hoverPad;

    /// <summary>
    /// 收起条的**隐形点击/滑动热区**。线太细（8dip）+ 离屏幕边还留 5dip，
    /// 鼠标/手指"差一点点"就点空。做法见 <see cref="SidebarHitPad"/>：一扇 alpha=1 的原生分层窗口，
    /// 盖住「竖线 + 到屏幕边的空隙 + 内侧一条带」—— 看不见，但能接住点击和滑动。
    /// </summary>
    private SidebarHitPad? _hitPad;

    /// <summary>收起条按下时的屏幕坐标与窗口原点；拖动必须用屏幕坐标，窗口内坐标会随窗口移动而失真。</summary>
    private PixelPoint _pressScreen;
    private PixelPoint _dragAnchorScreen;
    private PixelPoint _dragStartWin;
    private bool _dragging;

    /// <summary>当前那个"要先问一句"的原生 Flyout（一次只有一个）。</summary>
    private Flyout? _confirmFlyout;

    /// <summary>「安全选项」菜单的 Flyout（一次只有一个）。</summary>
    private Flyout? _securityFlyout;
    private Flyout? _pptFlyout;                 // 「PPT 触控」二级菜单（自上游 dv1.2.1 移植）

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

    // 单击展开，移动超过阈值后拖动；松手吸附到最近边缘并保存沿边比例。
    private bool _pressed;

    private ToolSidebarWindow(string edge)
    {
        _edge = edge;
        InitializeComponent();

        // 展开后没人动 → 自己收回去（触屏没地方"点空白处收起"）
        _idle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _idle.Tick += (_, _) => { if (_expanded && !App.Settings.Current.SidebarPinned && !SuppressAutoCollapse) Collapse(); };

        Configure();

        Core.AppLog.Info("window", $"窗口已创建｜窗口=工具侧边栏｜贴边={_edge}");
        Closed += (_, _) =>
        {
            Core.AppLog.Info("window", $"窗口已关闭｜窗口=工具侧边栏｜贴边={_edge}");
            try { _hitPad?.Dispose(); } catch { }
            _hitPad = null;
        };
    }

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
            try { w.Close(); } catch { }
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
            catch { }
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
            catch { }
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


    // ── 窗口本身 ─────────────────────────────────────────────

    /// <summary>这条实例贴的边：left | right | top | bottom。实例级 —— 别改回"读设置"，那样两条实例会贴到同一条边上去。</summary>
    private string Edge => _edge;

    /// <summary>横条（贴上/下边）还是竖条（贴左/右边）。</summary>
    private bool IsFlat => _edge is "top" or "bottom";

    /// <summary>
    /// 「展开样式」选的是图标网格（第二套）。认不出的值一律当 classic（老存档/手改坏的设置不许崩）。
    /// </summary>
    private static bool UseGridStyle => App.Settings.Current.SidebarPanelStyle == "grid";

    /// <summary>「收起样式」选的是细竖线（第二套）。认不出的值一律当 grip。</summary>
    private static bool UseLineCollapsed => App.Settings.Current.SidebarCollapsedStyle == "line";

    // ── 网格面板的排版参数（都由上面那几个常量算出来）──────────

    /// <summary>
    /// 每颗格子的边长（dip）—— 宽高**同一个值**，因为格子是正方形（图标在上、短名在下）。
    ///
    /// <para>
    /// 「调整大小」只需要这一个数：面板宽 = 列数 × 它，面板高 = 行数 × 它 + 固定条，
    /// 所以设置页只放了一根「网格图标大小」滑杆，不用分别调宽高。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 存档里的值一律夹到 <see cref="GridCellMinDip"/>~<see cref="GridCellMaxDip"/>：
    /// 手改存档、或以后调小上限，都不该让面板算出负数或撑破屏幕。
    /// </para>
    /// </summary>
    private static int GridCellDip
    {
        get
        {
            var v = App.Settings.Current.SidebarGridCellSize;
            if (v <= 0) v = GridCellDefaultDip;           // 老存档没有这一项 → 0，用默认值
            return Math.Clamp(v, GridCellMinDip, GridCellMaxDip);
        }
    }

    /// <summary>一页几列：贴左右边 4 列、贴上下边 8 列（横条宽，一行铺开才不浪费）。</summary>
    private int GridCols => IsFlat ? GridColsFlat : Math.Clamp(App.Settings.Current.SidebarGridColumns, 2, 6);

    /// <summary>一页几行。</summary>
    private int GridRows => IsFlat ? GridRowsFlat : GridRowsSide;

    /// <summary>一共几页（向上取整）。一页放得下就是 1 —— 分页点这时**不显示**。</summary>
    private int GridPages
    {
        get
        {
            var per = GridCols * GridRows;
            if (per <= 0) return 1;
            var n = Math.Max(1, _gridCells.Count);
            return (n + per - 1) / per;
        }
    }

    /// <summary>
    /// 网格面板该多大（dip）。
    /// 宽度按"一页能铺开的列数"算死，**不随模块数变** —— 模块多了只加页，面板不会越撑越宽
    ///    （参考图里那个面板也是固定宽度 + 分页点）。高度只在"放得下两页"时多 16 给分页点。
    /// </summary>
    private (double W, double H) GridPanelDip()
    {
        var cols = GridCols;
        var rows = GridRows;
        var cell = GridCellDip;

        var w = cols * cell + (cols - 1) * GridGapDip + GridPadDip * 2;
        var h = GridPadDip * 2
                + GridHeaderDip + GridSectionGapDip
                + rows * cell + (rows - 1) * GridGapDip + GridSectionGapDip
                + (GridPages > 1 ? GridDotsDip + GridSectionGapDip : 0)
                + GridQuickDip;

        return (w, h);
    }

    // ── 收起态的 dip 尺寸（CollapsedSize 的 dip 版；圆角按它算）──

    /// <summary>圆角抓手样式自带的默认长度：标准档 110、紧凑档 72（上游同口径）。</summary>
    private static int GripDefaultLengthDip =>
        CompactCollapsed ? CollapsedCompactLengthDip : CollapsedLengthDip;

    /// <summary>圆角抓手样式自带的厚度：标准 20、紧凑 12（上游同口径）。</summary>
    private static int GripThicknessDip =>
        CompactCollapsed ? CollapsedCompactThicknessDip : CollapsedThicknessDip;

    /// <summary>收起态窗口宽度（dip）。</summary>
    private double CollapsedDipW => IsFlat
        ? (UseLineCollapsed ? CollapsedLenDip(LineLengthDip) : CollapsedLenDip(GripDefaultLengthDip))
        : (UseLineCollapsed ? LineThicknessDip : GripThicknessDip);

    /// <summary>收起态窗口高度（dip）。</summary>
    private double CollapsedDipH => IsFlat
        ? (UseLineCollapsed ? LineThicknessDip : GripThicknessDip)
        : (UseLineCollapsed ? CollapsedLenDip(LineLengthDip) : CollapsedLenDip(GripDefaultLengthDip));

    /// <summary>设置里选的是自由模式（能吸四条边）。认不出的值一律当贴靠模式。</summary>
    private static bool IsFreeMode => App.Settings.Current.SidebarMode == "free";

    /// <summary>左右两条同时显示（贴靠模式里选的 "both"）。拖动时靠它决定"锁竖直、不换边"以及要不要带对面一起动。</summary>
    private static bool IsDual => !IsFreeMode && App.Settings.Current.SidebarEdge == "both";

    /// <summary>对面那条实例（双边模式下用来做位置联动）；自由模式、单边模式都是 null。</summary>
    private ToolSidebarWindow? Partner()
    {
        if (!IsDual) return null;
        var other = _edge == "left" ? "right" : "left";
        return _pool.TryGetValue(other, out var w) ? w : null;
    }


    // ══════════════════════════════════════════════════════════════════
    //  点别处就收起（只认"真的点了外面"，不认焦点变化）
    //
    //  不能用"看前台窗口"的方案 —— 边条是 Topmost 工具窗口，点收起条展开时它
    //  根本拿不到前台（前台还是主界面），刚展开就会被判成"点了别处"直接收掉。
    //  现在改成只看**鼠标左键的新一次按下**：
    //   · 展开后先给 700ms 冷静期（展开那一下的按下不能算数）；
    //   · 之后每次检测到"左键从没按着 → 按着"，取光标下的窗口：
    //       是自己 / 自己的弹层（owner 链）→ 不管；否则才收起；
    //   · 光标只是移出去、或者焦点变了，都**不会**收 —— 只有真点下去才收。
    // ══════════════════════════════════════════════════════════════════

    /// <summary>展开后多久内不理会鼠标按下（dip/毫秒）：展开那一下的点击不能把自己收掉。</summary>
    private const int OutsideWatchGraceMs = 700;

    /// <summary>冷静期到期的时刻（Environment.TickCount64 毫秒）。</summary>
    private long _outsideWatchArmedAt;

    /// <summary>上一拍左键是否按着（用来识别"新的一次按下"）。</summary>
    private bool _lastLeftDown;

    /// <summary>上一拍的前台窗口（触摸不置 VK_LBUTTON，只能靠"前台变了"兜底，见 <see cref="CheckOutsideClick"/>）。</summary>
    private IntPtr _lastForeground;


}
