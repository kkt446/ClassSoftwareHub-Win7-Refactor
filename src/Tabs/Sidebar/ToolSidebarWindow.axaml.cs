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

    /// <summary>
    /// 应用「悬浮窗置顶方式」：
    ///
    /// <para>
    /// <b>2026-12-06 重做</b>（用户反馈「置顶挡不住崩铁这类全屏游戏」）。原来三档的含义与缺陷：
    /// </para>
    /// <list type="bullet">
    ///   <item><c>startup</c> = 只置顶一次 —— 任何程序抢了层级就永久失效；</item>
    ///   <item><c>change</c> = 前台窗口变化时补 —— ⛔ <b>真 bug</b>：只在 <c>foreground != last</c> 时才补。
    ///     全屏游戏抢走顶层之后，前台一直是那个游戏、不再变化，于是**永远不补**，
    ///     表现为「一开始在上面，进游戏就没了、退出游戏也不回来」；</item>
    ///   <item><c>fast</c> = 每 50ms 硬补 —— 能盖住窗口化的游戏，但常态轮询白耗 CPU。</item>
    /// </list>
    ///
    /// <para>
    /// 现在改为：<b>定期校验「我还在不在顶层」</b>，不在就补 —— 不再依赖前台是否变化。
    /// 校验间隔 400ms（比原 fast 的 50ms 省得多，又足够快），只在侧边栏可见时才跑。
    /// 另加一个「全屏前台」判定：检测到前台是全屏窗口时改用更短的 200ms，
    /// 因为游戏更容易抢层。
    /// </para>
    ///
    /// <para>
    /// ⚠️ <b>技术边界</b>：真·独占全屏（DirectX 独占模式，游戏里画面设置选「全屏」）时，
    /// 系统把显示器交给该进程直接输出，**任何**普通窗口都盖不上去 —— 这是 OS 的设计，
    /// 不是本程序能绕过的。要能盖住，游戏需设为「无边框窗口 / 窗口化全屏」。
    /// 本改动保证：无边框窗口化时能稳定盖住，且被抢层后会自动补回来。
    /// </para>
    /// </summary>
    public static void ApplyTopmostSetting()
    {
        _topmostWatch?.Stop();
        if (_topmostWatch is null)
        {
            _topmostWatch = new DispatcherTimer();
            _topmostWatch.Tick += (_, _) => TopmostWatchTick();
        }
        // 统一 400ms 校验一次；发现前台是全屏窗口时在 Tick 里临时缩短（见 TopmostWatchTick）
        _topmostWatch.Interval = TimeSpan.FromMilliseconds(400);
        _lastTopmostForeground = NativeMethods.GetForegroundWindow();

        if (_pool.Values.Any(w => w._visible)) _topmostWatch.Start();
        BringToFront();
    }

    /// <summary>
    /// 校验并补回顶层。
    ///
    /// <para>
    /// 与旧实现的区别：不再「前台没变就直接 return」。改成**每次都检查自己还在不在顶层**，
    /// 不在就补 —— 这样游戏抢层后即使前台一直不变（一直是那个游戏），也能补回来。
    /// </para>
    /// <para>
    /// 例外：<c>startup</c> 模式仍然遵守"只置顶一次"的语义（用户明确选了这一档）。
    /// 「常用工具」浮窗的置顶由它自己的 <c>Topmost</c> 属性负责，不在这里处理。
    /// </para>
    /// </summary>
    private static void TopmostWatchTick()
    {
        try
        {
            var mode = App.Settings.Current.SidebarTopMostMode;
            if (mode == "startup") return;                  // 这一档就是"别一直补"

            var foreground = NativeMethods.GetForegroundWindow();

            // 前台换成了全屏窗口（多半是全屏游戏 / 播放器）→ 缩短校验间隔，抢层更凶。
            // 「加急」档（fast）不论前台是什么都按 120ms 跑 —— 用户选它就是明确表示"宁可多耗点也要压住"。
            var fullscreen = IsForegroundFullscreen(foreground);
            var wantInterval = mode == "fast" ? 120 : (fullscreen ? 200 : 400);
            if (_topmostWatch is { } t && Math.Abs(t.Interval.TotalMilliseconds - wantInterval) > 1)
                t.Interval = TimeSpan.FromMilliseconds(wantInterval);

            _lastTopmostForeground = foreground;

            // 只看「可见的」实例；藏在托盘时不必抢层级
            var anyVisible = false;
            foreach (var w in _pool.Values)
            {
                if (!w._visible) continue;
                anyVisible = true;
                var hwnd = w.Hwnd();
                if (hwnd == IntPtr.Zero) continue;

                // 已经在顶层且没被压下去 → 什么都不做（避免无意义的 SetWindowPos 引发重绘）
                if (IsTopmostAndOnTop(hwnd)) continue;
                NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }

            // 「常用工具」浮窗也一起守（用户开了置顶时）。它跟侧边栏是两个独立窗口，
            // 全屏游戏抢层同样会把它压下去，光靠 Avalonia 的 Topmost 属性不会自己补回来。
            var paletteHwnd = ToolPaletteWindow.VisibleTopmostHwnd;
            if (paletteHwnd != IntPtr.Zero)
            {
                anyVisible = true;
                if (!IsTopmostAndOnTop(paletteHwnd))
                    NativeMethods.SetWindowPos(paletteHwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }

            // 一个可见的都没有 → 停表，别空转
            if (!anyVisible) _topmostWatch?.Stop();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "顶层校验", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 该窗口是否「已经在置顶层，且没有被**外部**窗口压住」。
    ///
    /// <para>
    /// 判据：带 <c>WS_EX_TOPMOST</c>，并且沿 Z 序往前找不到「不属于本进程、又不是置顶」的窗口。
    /// </para>
    /// <para>
    /// ⚠️ 为什么不能只看 <c>GetWindow(GW_HWNDPREV) == 0</c>：本程序自己就有多个置顶窗口
    /// （侧边栏 + <c>SidebarHitPad</c> 命中垫 + 常用工具浮窗），它们互为前后，
    /// 那样判会永远判成"被压住"，于是每次轮询都白做一次 <c>SetWindowPos</c> ——
    /// 既费 CPU 又可能让命中垫和侧边栏的相对顺序反复抖动。所以要跳过自家窗口。
    /// </para>
    /// </summary>
    private static bool IsTopmostAndOnTop(IntPtr hwnd)
    {
        try
        {
            var exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            if ((exStyle & NativeMethods.WS_EX_TOPMOST) == 0) return false;   // 压根没置顶，直接该补

            var selfPid = (uint)Environment.ProcessId;
            var cur = NativeMethods.GetWindow(hwnd, NativeMethods.GW_HWNDPREV);
            var guard = 0;
            while (cur != IntPtr.Zero && guard++ < 64)
            {
                NativeMethods.GetWindowThreadProcessId(cur, out var pid);
                if (pid != selfPid)
                {
                    // 遇到第一个外部窗口：它也是置顶的，才说明我们被合理排队在后面；
                    // 它不是置顶的 → 我们在它上面，层级正常。
                    var otherEx = NativeMethods.GetWindowLongPtr(cur, NativeMethods.GWL_EXSTYLE).ToInt64();
                    return (otherEx & NativeMethods.WS_EX_TOPMOST) != 0;
                }
                cur = NativeMethods.GetWindow(cur, NativeMethods.GW_HWNDPREV);
            }
            return true;      // 走到头都没碰到外部窗口 → 我们就在最前
        }
        catch
        {
            return false;      // 判不出来就当作"没在顶层"，补一次总比不补好
        }
    }

    /// <summary>
    /// 前台窗口是不是"铺满整个屏幕"的窗口（全屏游戏 / 全屏播放器）。
    ///
    /// <para>
    /// 判据：其矩形覆盖所在显示器的完整区域，且不是桌面/任务栏这类系统窗口。
    /// 只用于调节校验频率，判错也不致命（最坏是频率不合适）。
    /// </para>
    /// </summary>
    private static bool IsForegroundFullscreen(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            if (!NativeMethods.GetWindowRect(hwnd, out var r)) return false;
            var screenW = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSCREEN);
            var screenH = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSCREEN);
            if (screenW <= 0 || screenH <= 0) return false;
            // 允许 2px 误差（部分全屏窗口会略微外扩）
            return r.Left <= 2 && r.Top <= 2
                && r.Right >= screenW - 2 && r.Bottom >= screenH - 2;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 「常用工具」浮窗的置顶开关变了 → 让校验循环重新决定要不要跑。
    ///
    /// <para>
    /// 之前校验表只在侧边栏可见时才启动；现在浮窗开了置顶也需要它守，
    /// 所以浮窗那边改完要来这里提一句，否则表可能停着、浮窗被压下去没人补。
    /// </para>
    /// </summary>
    public static void NotifyPaletteTopmostChanged()
    {
        try
        {
            var needed = _pool.Values.Any(w => w._visible) || ToolPaletteWindow.VisibleTopmostHwnd != IntPtr.Zero;
            if (!needed) { _topmostWatch?.Stop(); return; }

            if (_topmostWatch is null) ApplyTopmostSetting();
            else if (!_topmostWatch.IsEnabled) _topmostWatch.Start();

            BringToFront();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "同步浮窗置顶", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>把当前可见的侧边栏抬到最前；仅改层级、不激活、不挪位置。</summary>
    public static void BringToFront()
    {
        foreach (var w in _pool.Values)
        {
            if (!w._visible) continue;
            var hwnd = w.Hwnd();
            if (hwnd == IntPtr.Zero) continue;
            NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }

    private void SnapToSetting()
    {
        StopSlide();                                      // 尺寸/位置要重算：滑入半路就先停，别两条路一起挪窗口
        ApplyEdgeLayout();
        ApplySize();
        MoveToEdge();
    }

    /// <summary>
    /// 「收起时离屏幕边缘」改了：只要**重新落位**，不用重建按钮 ——
    /// 按钮的行列结构一点没变，走 <see cref="ApplySetting"/> 那条重建的路反而会把边条当前状态打断。
    ///
    /// 展开态不吃这个值（展开面板跟屏幕边的间距固定是 <see cref="ExpandedGapDip"/>），
    ///    所以展开着的边条调完看不出变化，收起后才看得出来。
    /// </summary>
    public static void ApplyCollapsedGap()
    {
        foreach (var w in _pool.Values)
        {
            try { w.SnapToSetting(); }
            catch { }
        }
    }

    /// <summary>
    /// 「展开面板高度」占比改了：重新量一遍尺寸再贴边，**不重建按钮**。
    ///
    /// 走 <c>SnapToSetting</c> 那条轻路（= 算布局 + 改尺寸 + 重新贴边），不要用
    ///    <c>ApplySetting</c> —— 那是整条重建（拆按钮、重排、重新显示），只为改个高度不值当，
    ///    而且滑块是**拖动时连续触发**的，重建会一路闪。
    /// 只有展开着的实例才看得出变化；收起态的抓手尺寸与这个值无关。
    /// </summary>
    public static void ApplyHeightRatio()
    {
        foreach (var w in _pool.Values)
        {
            try
            {
                if (!w._expanded) continue;
                w.SnapToSetting();
            }
            catch { }
        }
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

    private void Configure()
    {
        try
        {
            Title = "工具侧边栏";
            ShowInTaskbar = false;          // 不进任务栏、不进 Alt+Tab（SystemDecorations=None 已去掉标题栏/边框）
            Topmost = false;                // 置顶层由 ApplyTopmostSetting 按用户选的三种策略管理
            CanResize = false;

            // 退出追踪：上游原版挂在 AppWindow.Closing 上；本仓库无 AppWindow，挂 Avalonia 窗口的 Closing。
            Closing += (_, _) => Core.AppLog.Info("window", $"窗口关闭请求｜窗口=工具侧边栏｜贴边={_edge}");

            // 亚克力底（模糊背后的画面）；机器不支持的话会自动退回纯色，不会崩。
            // 材质要等窗口真显示出来再上（Present 里走 Backdrop.Apply），构造期拿不到 HWND。
            // Apply 必须排在 ApplyPanelBrush **前面**：面板底色是按 ActualThemeVariant 取的，
            //    先取色后设主题的话，取到的是还没传播的默认浅色（白面板），而文字/图标资源
            //    却按深色渲染 → 白底白字。
            ThemeCompat.Apply(Root, external: true);                        // 桌面悬浮件：跟「外部组件外观」（分体关着时跟主界面）
            ApplyPanelBrush();
            BuildToolButtons();                             // 按「侧边布局」的模块清单生成工具按钮
            BuildGridButtons();                             // 同一份清单，给「展开样式 = 图标网格」那套用
            SyncStyleViews();                               // 两套展开样式 / 两套收起样式先摆好

            // 触屏滑动翻页：按在格子上也能滑出去。
            // 必须 handledEventsToo=true：格子的 PointerReleased 会被 Button 标 handled。
            // 挂在 **Root** 上而不是 ToolGrid 上：Win7 触屏上格子的指针捕获可能中途丢，
            //    丢了以后事件按命中目标冒泡，手指滑到格缝/分页行时就到不了 ToolGrid 了。
            //    按下的位置另做一次"必须落在网格里"的判定（见 ToolGrid_PointerPressed）。
            Root.AddHandler(InputElement.PointerPressedEvent,
                new EventHandler<PointerPressedEventArgs>(ToolGrid_PointerPressed),
                RoutingStrategies.Bubble, true);
            Root.AddHandler(InputElement.PointerMovedEvent,
                new EventHandler<PointerEventArgs>(ToolGrid_PointerMoved),
                RoutingStrategies.Bubble, true);
            Root.AddHandler(InputElement.PointerReleasedEvent,
                new EventHandler<PointerReleasedEventArgs>(ToolGrid_PointerReleasedTunnel),
                RoutingStrategies.Tunnel, true);
            Root.AddHandler(InputElement.PointerReleasedEvent,
                new EventHandler<PointerReleasedEventArgs>(ToolGrid_PointerReleased),
                RoutingStrategies.Bubble, true);
            Root.PointerMoved += (_, _) => Touch();
            Root.PointerPressed += (_, _) => Touch();

            Deactivated += (_, _) =>
            {
                // 常驻时：失焦也不收（鼠标点去别处、切到别的窗口都保持展开）
                if (_expanded && !_pressed && !App.Settings.Current.SidebarPinned && !SuppressAutoCollapse)
                    Collapse();
            };

            // 换显示器 / 改分辨率 / 改缩放：窗口尺寸 Avalonia 会按 DIP 自己跟，
            // 但贴边位置和那个**独立原生窗口**做的隐形热区是拿 Scale() 换算物理像素的，
            // 不会自己跟 —— 不重算就会停在旧位置/旧大小。
            ScalingChanged += (_, _) => OnScalingChanged();
            Root.ActualThemeVariantChanged += (_, _) =>
            {
                ApplyPanelBrush();
                UpdatePinVisual();                         // 常驻块的图标颜色也跟主题（钉住=主题色，松开=默认前景）
                // 收起条的悬停色、网格分页点的圆点色都是**按当时的深浅色算出来写死**的，
                // 换主题不会自己跟着变 —— 这里重刷一遍（分页点只在真的显示着网格面板时才重建）。
                _hover = false;
                UpdateCollapsedLook();
                if (UseGridStyle && GridPanel.IsVisible) RenderGridPageNow();
                // 窗口那圈边的颜色也是跟着深浅色走的，换主题得重画一次
                try
                {
                    WindowChrome.RemoveBorder(Backdrop.TryGetHwnd(this), rounded: true,
                                              dark: Root.ActualThemeVariant == ThemeVariant.Dark);
                }
                catch { }
            };

            ApplyEdgeLayout();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "初始化工具侧栏", ex, Core.LogLevel.Debug);
        }
    }

    private void Present()
    {
        try
        {
            ApplyEdgeLayout();
            ApplySize();

            var hwnd = Backdrop.TryGetHwnd(this);

            if (!_shownOnce)
            {
                _shownOnce = true;
                // 显示前先把窗口底色定成成品色 —— 否则 Show() 那一帧是"不透明的默认白"，
                // 每次弹出都白闪一下。
                PrimeOpaqueBackdrop();
                Show();

                // Configure 里那次主题/取色发生在窗口还没显示时 —— RequestedThemeVariant 刚设上，
                //    ActualThemeVariant 未必传播到位，面板可能按默认浅色画成白的，而文字/图标资源
                //    却按深色渲染（白底白字）。现在窗口已进视觉树，重设主题会真正触发
                //    ActualThemeVariantChanged → 整套配色（面板、钉住图标、窗口边）跟着重刷；
                //    再 Dispatcher 补一拍，兜住"变体传播要等一轮布局"的情况。
                ThemeCompat.Apply(Root, external: true);
                ApplyPanelBrush();
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    ThemeCompat.Apply(Root, external: true);
                    ApplyPanelBrush();
                    PrimeOpaqueBackdrop();
                }, Avalonia.Threading.DispatcherPriority.Loaded);
            }
            else
            {
                // 之前被「隐藏」或收起过 → 得显式再显示出来，否则窗口一直藏着
                PrimeOpaqueBackdrop();      // 每次重新显形都要，不然同样会白闪
                NativeMethods.ShowWindow(hwnd, SW_SHOW);
                NativeMethods.SetForegroundWindow(hwnd);
            }

            _visible = true;
            Collapse(animate: false);                      // 每次出现都从收起状态开始（不挡画面）

            BringToFront();

            MoveToEdge();
            // 外观要等窗口真显示出来之后再收尾（构造期改窗口样式会让窗口显示不出来）
            WindowChrome.RemoveBorder(hwnd, rounded: true, dark: Root.ActualThemeVariant == ThemeVariant.Dark);
            // 别让任务管理器把侧边栏单列成一条「应用」（ShowInTaskbar=false 只管任务栏/Alt+Tab）
            WindowChrome.MarkToolWindow(hwnd);
            // 亚克力底（Win7 → Aero 毛玻璃 → 纯色兜底），也是显示之后才能上。
            // alphaCorners: Win10 上 GPU 渲染同样带 WS_EX_NOREDIRECTIONBITMAP，DWM 无视
            //    SetWindowRgn —— 这和 Win11 是同一个坑，圆角一律改由内容 alpha 抠。
            BackdropTheme.Apply(this, null, "acrylic", alphaCorners: true);

            // 圆角：Win8+（DWM 合成 → 内容 alpha 抠角）不再走区域裁剪 ——
            //    SetWindowRgn 本来就被 DWM 无视，而它挂在 Resized 上会在展开/收起改尺寸的那一帧
            //    白做一次全窗重设/重画，动画起步会顿一下。只在 Win7 / 无 DWM 时保留区域裁剪。
            if (!BackdropTheme.SupportsAlphaCorners)
            {
                try { _corners ??= RoundedCorners.Attach(this, RoundedCorners.DefaultCornerRadiusDip, force: true); } catch { }
                _corners?.Refresh();
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "显示工具侧栏", ex, Core.LogLevel.Debug);
        }
    }

    private void HideSelf()
    {
        if (!_visible) return;
        _visible = false;
        StopSlide();                                      // 已隐藏，停止滑入计时器对窗口的移动
        HideHitPad();                                     // 整条都藏了，热区更不能留着挡点击

        // 音量浮窗（主音量 + 合成器）跟着一起收
        VolumeFlyoutGroup.CloseAll();

        try { NativeMethods.ShowWindow(Backdrop.TryGetHwnd(this), SW_HIDE); } catch { }
    }

    /// <summary>亚克力上面再压一层很淡的色：深色主题压深、浅色主题压白，保证字看得清。
    /// 色值跟 FlyoutChrome.ApplyMaterial 逐字一致，改就一起改。</summary>
    private void ApplyPanelBrush()
    {
        // 全不透明强制色，与 FlyoutChrome.ApplyMaterial 逐字一致：
        //    深色黑面板 #202020、浅色白面板 #FCFCFC；毛玻璃再灰也透不上来。
        var dark = Root.ActualThemeVariant == ThemeVariant.Dark;
        Panel.Background = new SolidColorBrush(dark
            ? Color.FromRgb(0x20, 0x20, 0x20)
            : Color.FromRgb(0xFC, 0xFC, 0xFC));
    }

    /// <summary>
    /// 每次显形**之前**把窗口自己的底色定成成品色。
    ///
    /// <para>
    /// <c>Show()</c> / <c>ShowWindow(SW_SHOW)</c> 只是让 Win32 窗口可见，
    /// 视效树的第一帧要等下一轮渲染 —— 中间那一帧窗口是**不透明但空白**的，
    /// 系统给的默认底色是**白的**。侧边栏弹出/收起非常频繁，所以这个白闪特别显眼。
    /// 显形前把底色设成成品色，闪的就变成"成品色 → 成品色"，看不出来了。
    /// </para>
    ///
    /// <para>
    /// 只在**没有模糊支持**的环境做（<see cref="OsInfo.SupportsAcrylicBlur"/> 为假）：
    ///    能透视时窗口本来就能透出桌面、不会白闪，这时设成不透明反而会盖掉亚克力。
    /// 色值跟 <see cref="Views.FlyoutChrome"/> 里那套**逐字一致**，改就一起改。
    /// </para>
    /// </summary>
    private void PrimeOpaqueBackdrop()
    {
        if (OsInfo.SupportsAcrylicBlur) return;

        try
        {
            var dark = Root.ActualThemeVariant == ThemeVariant.Dark;
            Background = new SolidColorBrush(dark
                ? Color.FromRgb(0x20, 0x20, 0x20)
                : Color.FromRgb(0xF3, 0xF3, 0xF3));
        }
        catch
        {
            // 设不上就算了：顶多还是白闪一下，不影响功能
        }
    }

    private void OnScalingChanged()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (Hwnd() == IntPtr.Zero) return;

                StopSlide();                     // 缩放变了：滑入的旧坐标全作废，下面按新缩放重新落位
                ApplySize();
                MoveToEdge();                    // 末尾会 UpdateHitPad；展开态热区自己收走
                ApplyCornerRadius();             // 圆角上限跟收起条厚度走（dip 不变，兜一次）
                ResetPanelOpacity();             // 变身中途切缩放：别把面板留在半透明
                InvalidateVisual();              // 让整窗按新缩放重画一遍，别停在旧像素/旧形状

                Log($"缩放变化重排｜贴边={_edge}｜缩放={Scale():0.##}｜展开={_expanded}");
            }
            catch (Exception ex)
            {
                Core.AppLog.Catch("sidebar", "缩放变化后重排", ex, Core.LogLevel.Debug);
            }
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void Touch()
    {
        if (!_expanded || _pressed) return;
        if (App.Settings.Current.SidebarPinned) return;    // 常驻：不启动自动收起计时
        _idle.Stop();
        _idle.Start();
    }

    private void Collapse_Click(object? sender, RoutedEventArgs e) => Collapse();

    /// <summary>常驻开关：钉住 = 展开后不自动收起（手动「收起」还是能收）。</summary>
    private void Pin_Click(object? sender, RoutedEventArgs e)
    {
        var pinned = !App.Settings.Current.SidebarPinned;
        App.Settings.Current.SidebarPinned = pinned;
        App.Settings.Save();

        _idle.Stop();                       // 先把已经排队的自动收起取消掉
        UpdatePinVisual();
        Touch();                            // 松开时重新起计时；钉住时 Touch 自己会跳过
        if (pinned) StopOutsideWatch();      // 钉住 = 点别处也不收
        else if (_expanded) StartOutsideWatch();
        Log($"常驻模式｜状态={(pinned ? "开" : "关")}");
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

    private void StartOutsideWatch()
    {
        if (App.Settings.Current.SidebarPinned) return;   // 钉住：不看守

        _outsideWatchArmedAt = Environment.TickCount64 + OutsideWatchGraceMs;
        _lastLeftDown = IsLeftButtonDown();               // 展开时如果正按着，别把这一下算成"点外面"
        _lastForeground = ForegroundOrZero();             // 展开这一刻的前台不算"变了"

        if (_outsideWatch is null)
        {
            _outsideWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _outsideWatch.Tick += (_, _) => CheckOutsideClick();
        }

        _outsideWatch.Stop();
        _outsideWatch.Start();
    }

    private static IntPtr ForegroundOrZero()
    {
        try { return NativeMethods.GetForegroundWindow(); }
        catch { return IntPtr.Zero; }
    }

    // ══════════════════════════════════════════════════════════════════
    //  进程内的"按下"通知
    //
    //  为什么需要：触摸输入在 Windows 上走 WM_POINTER，**不会**把 VK_LBUTTON 置成按下状态，
    //     所以 <see cref="CheckOutsideClick"/> 里那套 GetAsyncKeyState 轮询在触摸屏上永远看不到"按下"。
    //  做法：App 给每个 Window 挂一个隧道阶段的 PointerPressed 钩子（触摸/鼠标都有），
    //     按下时通知这里。点在侧边栏自己的窗口 / 它的弹层上不算，其余窗口（主界面、工具窗…）都算"别处"。
    //     别的程序 / 桌面上的触摸点击不在本进程里，仍然由 CheckOutsideClick 的"前台变了"兜底。
    // ══════════════════════════════════════════════════════════════════

    /// <summary>给一个应用窗口挂"按下就通知侧边栏"的钩子。App 在 OnFrameworkInitializationCompleted 里统一注册。</summary>
    public static void TrackWindowForOutsideClick(Window window)
    {
        try
        {
            window.AddHandler(InputElement.PointerPressedEvent,
                (_, _) => NotifyPointerPressedInApp(window),
                RoutingStrategies.Tunnel, handledEventsToo: true);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "挂载窗口鼠标按下钩子", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>应用内任意窗口收到按下：通知所有没钉住的展开面板"是不是该收了"。</summary>
    public static void NotifyPointerPressedInApp(Window source)
    {
        if (_pool.Count == 0) return;
        foreach (var w in _pool.Values)
        {
            try { w.OnAppPointerPressed(source); }
            catch (Exception ex) { Core.AppLog.Catch("sidebar", "进程内点别处处理", ex, Core.LogLevel.Debug); }
        }
    }

    private void OnAppPointerPressed(Window source)
    {
        if (!_visible || !_expanded) return;
        if (App.Settings.Current.SidebarPinned || _pressed || SuppressAutoCollapse) return;
        if (Environment.TickCount64 < _outsideWatchArmedAt) return;   // 展开那一下自己的按下不算

        if (ReferenceEquals(source, this)) return;                    // 点在面板里

        var self = Backdrop.TryGetHwnd(this);
        var other = Backdrop.TryGetHwnd(source);
        if (self != IntPtr.Zero && other != IntPtr.Zero && IsSelfOrOwnedBy(other, self)) return;  // 自己的弹层

        Log("收起展开面板｜触发=进程内点击外部｜常驻=否");
        Collapse();
    }

    private void StopOutsideWatch()
    {
        _outsideWatch?.Stop();
    }

    private static bool IsLeftButtonDown()
    {
        try { return (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0; }
        catch { return false; }
    }

    /// <summary>检测"新的按下"落在外面 → 收起（钉住 / 按住 / 有弹层 / 冷静期内都不动）。</summary>
    private void CheckOutsideClick()
    {
        try
        {
            if (!_expanded || !_visible)
            {
                StopOutsideWatch();
                return;
            }

            var down = IsLeftButtonDown();
            var freshPress = down && !_lastLeftDown;      // 这一拍刚按下去
            _lastLeftDown = down;

            // 触摸按下不置 VK_LBUTTON（WM_POINTER 路线）—— 再补一条"前台窗口变了"：
            // 本进程内的窗口按下由 TrackWindowForOutsideClick 直接通知（见 NotifyPointerPressedInApp），
            // 这里只管**别的程序 / 桌面**：新前台不属于本进程才算点了外面。
            var fg = ForegroundOrZero();
            var fgChanged = fg != IntPtr.Zero && fg != _lastForeground;
            _lastForeground = fg;

            if (!freshPress && !fgChanged) return;        // 只认真按下 / 前台真的换了；移出去、焦点在被自己抢走都不算

            // 钉住（常驻）/ 正按着边条 / 有弹层挂着（Flyout、确认框、模块库菜单…）→ 都不收
            if (App.Settings.Current.SidebarPinned || _pressed || SuppressAutoCollapse) return;

            // 冷静期：刚刚才展开（那一下的按下不算）
            if (Environment.TickCount64 < _outsideWatchArmedAt) return;

            var self = Backdrop.TryGetHwnd(this);
            if (self == IntPtr.Zero) return;

            bool outside;
            if (freshPress)
            {
                if (!NativeMethods.GetCursorPos(out var pt)) return;

                // 光标落在哪个窗口上：自己 → 点在面板里，不是"别处"；
                // 自己的弹层（owner 链能走到自己）→ 也不收；其余（主界面/桌面/别的程序）才算。
                var target = NativeMethods.WindowFromPoint(pt);
                if (target == IntPtr.Zero) return;
                outside = !IsSelfOrOwnedBy(target, self);
            }
            else
            {
                _ = NativeMethods.GetWindowThreadProcessId(fg, out var fgPid);
                outside = fgPid != (uint)Environment.ProcessId;   // 本进程的窗口另有通知钩子，这里不重复处理
            }

            if (!outside) return;

            Log($"收起展开面板｜触发={(freshPress ? "进程内点击外部" : "前台切换到其他程序（触摸兜底）")}｜常驻=否");
            Collapse();
        }
        catch (Exception ex)
        {
            // 看守本身挂了不该影响边条使用：停掉它，退回原来的 10 秒自动收起
            StopOutsideWatch();
            Log("点别处看守异常，已停用: " + ex.Message);
        }
    }

    /// <summary>窗口 <paramref name="hwnd"/> 是不是 <paramref name="owner"/> 自己，或者它 owner 链上的子窗口。</summary>
    private static bool IsSelfOrOwnedBy(IntPtr hwnd, IntPtr owner)
    {
        var w = hwnd;
        for (var depth = 0; depth < 8 && w != IntPtr.Zero; depth++)
        {
            if (w == owner) return true;
            w = NativeMethods.GetWindow(w, NativeMethods.GW_OWNER);
        }
        return false;
    }

    /// <summary>「常驻」键的样子：钉住 = 实心钉 + 主题色；松开 = 空心钉。</summary>
    private void UpdatePinVisual()
    {
        try
        {
            var pinned = App.Settings.Current.SidebarPinned;
            if (_pinIcon is not null)
            {
                _pinIcon.Glyph = pinned ? "\uE840" : "\uE718";      // Pinned / Pin
                if (pinned)
                {
                    _pinIcon.Foreground = new SolidColorBrush(AccentColor());
                }
                else
                {
                    // 松开状态**清掉本地值、跟着主题走**：写死颜色（暗色白/亮色黑）在换主题时
                    //    不会跟着重刷（ActualThemeVariantChanged 只刷面板底色），暗色下启动再切亮色
                    //    会变成「白钉子压白底」，整颗图标消失。
                    //    清掉本地值后它回到 IconElement 默认前景（主题画刷），深浅色都自动对。
                    // 移植说明：FontIcon（FluentAvalonia）继承 IconElement，ForegroundProperty 走同一个。
                    _pinIcon.ClearValue(FontIcon.ForegroundProperty);
                }
            }

            // 网格面板顶条那颗「常驻」跟着一起换样子（两套展开样式共用同一个设置）
            if (_gridPinIcon is not null)
            {
                _gridPinIcon.Glyph = pinned ? "\uE840" : "\uE718";
                if (pinned) _gridPinIcon.Foreground = new SolidColorBrush(AccentColor());
                else _gridPinIcon.ClearValue(FontIcon.ForegroundProperty);   // 回到主题画刷，深浅色都对
            }

            if (_quickPinIcon is not null)
            {
                _quickPinIcon.Glyph = pinned ? "\uE840" : "\uE718";
                if (pinned) _quickPinIcon.Foreground = new SolidColorBrush(AccentColor());
                else _quickPinIcon.ClearValue(FontIcon.ForegroundProperty);
            }

            if (PinButton is not null)
                ToolTip.SetTip(PinButton, pinned
                    ? "常驻中：展开后不会自动收起（再点一下松开）"
                    : "常驻：展开后不自动收起（手动点「收起」还是能收）");
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "常驻外观更新", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 系统强调色。原版走 WinRT UISettings.GetColorValue(Accent)；
    /// Avalonia 对应 PlatformSettings.GetColorValues()（Win 上就是系统强调色），拿不到给经典蓝兜底。
    /// </summary>
    private static Color AccentColor()
    {
        try
        {
            var v = Application.Current?.PlatformSettings?.GetColorValues();
            if (v is not null) return v.AccentColor1;
        }
        catch { }
        return Color.FromArgb(255, 0, 120, 212);
    }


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
        catch { }
    }


    /// <summary>
    /// 网格样式底部那行快捷按钮：按设置 <c>SidebarQuickButtons</c> 动态生成。
    /// 2026-11-29（用户：下面这排也要能自定义）：原来是写死的四颗，现在顺序/数量都能改。
    /// </summary>
    private void BuildQuickBar()
    {
        try
        {
            if (QuickGrid is null || QuickBar is null) return;

            var ids = (App.Settings.Current.SidebarQuickButtons ?? "")
                .Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim().ToLowerInvariant())
                .Where(x => x.Length > 0)
                .Distinct()          // 老存档里可能有重复项（写入端以前没去重），这里再兜一道
                .ToList();

            QuickGrid.Children.Clear();
            QuickGrid.ColumnDefinitions.Clear();

            if (ids.Count == 0)
            {
                QuickBar.IsVisible = false;
                return;
            }

            QuickBar.IsVisible = true;
            for (var i = 0; i < ids.Count; i++)
                QuickGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));

            for (var i = 0; i < ids.Count; i++)
            {
                var (glyph, text, handler) = QuickButtonSpec(ids[i]);
                if (handler is null) continue;

                var icon = new FontIcon { Glyph = glyph, FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center };
                if (ids[i] == "pin") _quickPinIcon = icon;

                var btn = new Button
                {
                    MinWidth = 0,
                    MinHeight = 46,
                    Padding = new Thickness(2, 4),
                    Margin = new Thickness(2, 0),
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    Content = new StackPanel
                    {
                        Spacing = 2,
                        Children =
                        {
                            icon,
                            new TextBlock { Text = text, FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center },
                        },
                    },
                };
                ToolTip.SetTip(btn, text);
                btn.Tag = ids[i];                 // 模块类按钮靠 Tag 走 Tool_Click
                btn.Click += handler;

                Grid.SetColumn(btn, i);
                QuickGrid.Children.Add(btn);
            }
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "生成快捷按钮行", ex, Core.LogLevel.Debug);
        }
    }

    private FontIcon? _quickPinIcon;

    private (string Glyph, string Text, EventHandler<RoutedEventArgs>? Handler) QuickButtonSpec(string id)
    {
        // 2026-11-29（用户：快捷按钮要能加所有组件）：先按侧栏模块表查，查到就用模块自己的图标/名字，
        // 点击等同点侧栏里那一颗（见 InvokeModule）。
        var m = SidebarModules.Find(id);
        if (m is not null)
        {
            var module = m;
            return (module.Glyph, SidebarModule.LabelOf(module), (s2, e) => Tool_Click(s2, e));
        }
        return id switch
        {
            "fold" => ("\uE76B", "收起", (_, e) => Collapse_Click(this, e)),
            "pin" => ("\uE718", "常驻", (_, e) => Pin_Click(this, e)),
            "hide" => ("\uED1A", "隐藏", (_, e) => Hide_Click(this, e)),
            "openapp" => ("\uE80F", "打开应用", (_, e) => QuickOpenApp_Click(this, e)),
            "shutdown" => ("\uE7E8", "关机", (_, e) => QuickShutdown_Click(this, e)),
            "lock" => ("\uE72E", "锁定", (_, e) => QuickLock_Click(this, e)),
            "restart" => ("\uE72C", "重启", (_, e) => QuickRestart_Click(this, e)),
            _ => ("", "", null),
        };
    }


    // ── 网格样式：拉左边缘改列数（2026-11-29）──────────────────────
    // 侧栏贴右边时，左边那条缝就是"多宽"，宽度换算成列数即时生效，
    // 拖的过程中就能看到格子数量变化（松手不用再做别的）。

    private bool _gridColDrag;
    private const double GridColDragEdgeDip = 12;

    private void GridPanel_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        try
        {
            if (!UseGridStyle) return;
            var p = e.GetPosition(this);              // 窗口坐标
            var left = GridPanel.Bounds.X - 4;         // 面板左缘（窗口坐标）
            if (p.X > left + GridColDragEdgeDip) return;

            _gridColDrag = true;
            e.Pointer.Capture(GridPanel);
            e.Handled = true;
        }
        catch { }
    }

    private void GridPanel_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_gridColDrag) return;
        try
        {
            var p = e.GetPosition(this);
            var widthDip = Math.Max(80, Bounds.Width - p.X);      // 从指针到窗口右缘 = 想要的面板宽
            var cell = GridCellDip;
            var target = (int)Math.Round((widthDip - 16) / cell);
            target = Math.Clamp(target, 2, 6);

            if (target != App.Settings.Current.SidebarGridColumns)
            {
                App.Settings.Current.SidebarGridColumns = target;
                App.Settings.Save();
                ApplySize();
                RenderGridPageNow();
                Core.AppLog.Info("sidebar", "拖拽改列数｜列=" + target + "｜宽=" + (int)widthDip + "dip");
            }
            e.Handled = true;
        }
        catch { }
    }

    private void GridPanel_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_gridColDrag) return;
        _gridColDrag = false;
        try { e.Pointer.Capture(null); ApplySize(); MoveToEdge(); ApplyCornerRadius(); } catch { }
    }

    private void SyncStyleViews()
    {
        try
        {
            var grid = UseGridStyle;

            GridPanel.IsVisible = grid;
            ExpandedStack.IsVisible = !grid;

            if (grid) RenderGridPageNow();
            UpdateStyleToggleIcon();
            BuildQuickBar();   // 快捷行按设置重建（原来只在改长度时才建，导致一开始是空条）

            // 收起样式的内芯：只有「圆角抓手」画那截 5×48，细竖线保持光溜溜（见 ApplyCollapsedGrip）。
            ApplyCollapsedGrip();
            ApplyCornerRadius();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "切换样式", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 收起态的内芯小条（上游原版那个「圆角抓手」）：标准档 5×48 dip、紧凑档 4×34，
    /// 圆角 3、透明度 0.6，竖条时竖着、横条时横着。窗口尺寸仍由
    /// <see cref="CollapsedDipW"/> / <see cref="CollapsedDipH"/> 决定，这里只摆内芯、按样式决定显不显。
    /// 只在 grip 样式画内芯，line 样式保持无内芯（细竖线的既定外观）。
    /// </summary>
    private void ApplyCollapsedGrip()
    {
        try
        {
            // 尺寸照抄上游：标准档 5×48，紧凑档 4×34
            var flat = IsFlat;
            var gripLong = CompactCollapsed ? 34 : 48;
            var gripStub = CompactCollapsed ? 4 : 5;
            GripStack.Orientation = flat ? Orientation.Horizontal : Orientation.Vertical;
            Grip.Width = flat ? gripLong : gripStub;
            Grip.Height = flat ? gripStub : gripLong;
            GripStack.IsVisible = !UseLineCollapsed;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "摆放收起抓手", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 窗口圆角不能超过**半宽**：收起成细竖线后窗口只有 6dip 宽，
    /// 还按 XAML 里写死的 8 裁，GDI 区域就会把两端裁成尖的（椭圆比矩形宽）。
    /// 展开态一律用默认 8，别跟着网格面板的尺寸缩。
    /// </summary>
    private void ApplyCornerRadius()
    {
        try
        {
            double minDip;
            if (_expanded)
            {
                minDip = UseGridStyle
                    ? Math.Min(GridPanelDip().W, GridPanelDip().H)
                    : Math.Min(ExpandedThicknessDip, PanelLengthDip);
            }
            else
            {
                minDip = Math.Min(CollapsedDipW, CollapsedDipH);
            }

            var r = Math.Min(RoundedCorners.DefaultCornerRadiusDip, Math.Max(1, minDip / 2.0));
            Panel.CornerRadius = new CornerRadius(r);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "计算侧栏圆角", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 按 AppSettings.SidebarModuleIds（= 「侧边布局」页里勾选+排序的结果）生成工具按钮。
    /// 清单里认不出来的 id（老设置里存了后来删掉的模块）直接跳过，不会崩。
    /// </summary>
    private void BuildToolButtons()
    {
        ToolStack.Children.Clear();
        _toolButtons.Clear();

        // 快捷应用（自上游 dv1.2.4-insider1.4 移植）：模块单独取出，渲染成应用磁贴而不是模块按钮
        //（磁贴插在工具按钮前面 —— 上游也是把 pinned 拆出主按钮流）。
        var (pinnedModule, pinnedApps) = TakePinned();
        var pinnedUsed = pinnedModule is not null && pinnedApps.Count > 0
            ? AddPinnedTiles(pinnedApps) : 0;

        foreach (var id in App.Settings.Current.SidebarModuleIds ?? Array.Empty<string>())
        {
            var m = SidebarModules.Find(id);
            if (m is null) continue;
            if (m.Kind == SidebarModuleKinds.Pinned) continue;   // 已按应用磁贴渲染，跳过模块位本身

            var content = new StackPanel { Spacing = 3 };
            content.Children.Add(new FontIcon
            {
                Glyph = m.Glyph,
                // 紧凑档（SidebarExpandedDensity = compact）图标按 CompactScale 缩一点；
                // 按钮本身的最小尺寸（MinHeight 52）不跟着缩 —— 细条上的键必须点得中。
                FontSize = CompactBody ? 20 * CompactScale : 20,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
            });
            content.Children.Add(new TextBlock
            {
                Text = SidebarModule.LabelOf(m),
                FontSize = CompactBody ? 11 * CompactScale : 11,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
            });

            var btn = new Button
            {
                Tag = m.Id,
                MinWidth = 0,
                MinHeight = 52,
                Padding = new Thickness(0, 8, 0, 8),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                Content = content
            };
            // **故意不给模块按钮挂 ToolTip**：展开面板上本来就显示模块名，tooltip 纯冗余；
            //    且 tooltip 是 Popup，弹出后按下去那一下会被 Popup 的轻 dismiss 吃掉，
            //    表现为「按钮点第一次没反应需要点第二次」。模块按钮是高频点击件，
            //    宁可没有提示也不能丢点击。

            if (m.Kind == SidebarModuleKinds.Action && TeachingActions.IsHold(m.Id))
            {
                // 按住型（放大镜）：按下开始 → 松手结束。按住期间别让侧边栏自动收起，
                // 否则按钮被一起收走、指针捕获也会断，放大镜就"按两下才亮"了。
                var holdId = m.Id;
                // handledEventsToo: true —— Button 内部会把 PointerPressed 标成 handled
                //（WinUI 的 UIElement 路由事件 → Avalonia 挂在控件实例上：control.AddHandler(event, handler, route, handledEventsToo)）
                btn.AddHandler(InputElement.PointerPressedEvent,
                    new EventHandler<PointerPressedEventArgs>((_, _) =>
                    {
                        SuppressAutoCollapse = true;
                        TeachingActions.Begin(holdId);
                    }), RoutingStrategies.Bubble, true);
                btn.AddHandler(InputElement.PointerReleasedEvent,
                    new EventHandler<PointerReleasedEventArgs>((_, _) => EndHold(holdId)), RoutingStrategies.Bubble, true);
                btn.AddHandler(InputElement.PointerCaptureLostEvent,
                    new EventHandler<PointerCaptureLostEventArgs>((_, _) => EndHold(holdId)), RoutingStrategies.Bubble, true);
            }
            else
            {
                btn.Click += Tool_Click;
            }

            ToolStack.Children.Add(btn);
            _toolButtons.Add(btn);
        }

        // 一个模块都没选：面板里给一句说明，别让用户以为坏了
        // （快捷应用磁贴也算内容：只添加了应用、没勾任何模块时不再弹这句）
        if (_toolButtons.Count == 0 && pinnedUsed == 0)
        {
            ToolStack.Children.Add(new TextBlock
            {
                Text = "还没选模块\n去「侧边布局」挑几个",
                FontSize = 11,
                Opacity = 0.7,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                Margin = new Thickness(2, 6, 2, 6)
            });
        }
    }

    // ── 快捷应用磁贴（自上游 dv1.2.4-insider1.4 移植）──────────────────────

    /// <summary>
    /// 把应用铺成磁贴，插在工具按钮前面；返回铺下的颗数（给「还没选模块」提示做判断）。
    ///
    /// <para>
    /// 与上游的差别（取舍）：上游把快捷应用拆成独立栏（SoftwarePane，按
    /// <c>SidebarPinnedPosition</c> 摆左列 / 上方 / 横条三段）；本地侧边栏是单列 / 横排的
    /// 自绘按钮流（<c>ToolsScroll &gt; ToolStack</c>），没有那个三栏结构，
    ///    新增该设置还牵扯设置页，超出本次移植范围 —— 故磁贴直接进本地已有的按钮流，
    ///    外观与模块按钮同款（图标 + 短名，尺寸/间距随贴边自动跟，见 ApplyEdgeLayout 对
    ///    <see cref="_toolButtons"/> 的统一处理）。
    /// </para>
    ///
    /// <para>
    /// 图标走 <see cref="AppIconService.Get"/>（shell 取图标，带缓存），⛔ 别用文件缩略图：
    /// 开始菜单的 .lnk 用缩略图接口取不到，只剩通用字形（上游同一条踩坑结论）。
    /// </para>
    /// </summary>
    private int AddPinnedTiles(List<PinnedApp> apps)
    {
        foreach (var app in apps)
        {
            var btn = BuildPinnedTile(app);
            ToolStack.Children.Add(btn);
            _toolButtons.Add(btn);
        }

        return apps.Count;
    }

    /// <summary>一颗应用磁贴：图标（取不到退回 E731 字形）+ 显示名。单击启动，右键「打开 / 移除」。</summary>
    private Button BuildPinnedTile(PinnedApp app)
    {
        // 图标宿主：字形垫底、取到真图标就盖上（与上游 BuildSoftwareTile / AddPinnedButton 同思路）
        var iconHost = new Grid
        {
            Width = CompactBody ? 20 * CompactScale + 4 : 24,
            Height = CompactBody ? 20 * CompactScale + 4 : 24,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
        };
        var glyph = new FontIcon
        {
            Glyph = "\uE731",
            FontSize = CompactBody ? 20 * CompactScale : 20,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        var image = new Image
        {
            Width = CompactBody ? 16 * CompactScale : 16,
            Height = CompactBody ? 16 * CompactScale : 16,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            IsVisible = false,
        };
        iconHost.Children.Add(glyph);
        iconHost.Children.Add(image);
        LoadPinnedIcon(image, glyph, app.Path);

        var content = new StackPanel { Spacing = 3 };
        content.Children.Add(iconHost);
        content.Children.Add(new TextBlock
        {
            Text = PinnedAppLauncher.DisplayName(app),
            FontSize = CompactBody ? 11 * CompactScale : 11,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var btn = new Button
        {
            Tag = $"pinapp:{app.Id}",
            MinWidth = 0,
            MinHeight = 52,
            Padding = new Thickness(0, 8, 0, 8),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Content = content,
        };
        // 与模块按钮同一条结论：不给磁贴挂 ToolTip（Popup 会吃掉点击，见 BuildToolButtons 注释）。

        btn.Click += PinnedApp_Click;

        // 右键菜单：打开 / 移除（菜单项照上游；本仓库 MenuFlyout+MenuItem 的写法见 UninstallPage.ShowAppMenu）
        var openItem = new MenuItem { Header = "打开", Tag = $"pinapp:{app.Id}" };
        openItem.Click += PinnedApp_Click;
        var removeItem = new MenuItem { Header = "移除", Tag = $"pinapp:{app.Id}" };
        removeItem.Click += PinnedApp_Remove_Click;
        var flyout = new MenuFlyout();
        flyout.Items.Add(openItem);
        flyout.Items.Add(removeItem);
        btn.ContextFlyout = flyout;

        return btn;
    }

    /// <summary>
    /// 快捷应用的图标。走 shell 取图标而不是文件缩略图 ——
    /// 开始菜单里的 .lnk 用缩略图接口多半取不到，只剩一个通用字形（上游同款结论）。
    /// </summary>
    private static void LoadPinnedIcon(Image image, FontIcon fallback, string path)
    {
        try
        {
            var source = AppIconService.Get(path);
            if (source is null) return;

            image.Source = source;
            image.IsVisible = true;
            fallback.IsVisible = false;
        }
        catch
        {
            // 取不到就留着字形垫底，不提示
        }
    }

    private void PinnedApp_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control element || element.Tag is not string tag) return;
        if (!tag.StartsWith("pinapp:", StringComparison.Ordinal)) return;

        var app = PinnedAppLauncher.FindById(tag["pinapp:".Length..]);
        if (app is null) return;

        if (PinnedAppLauncher.Launch(app) is { } error)
        {
            // 启动失败：本地没有上游的 ShowPinnedError 弹层分支，借用「要先问一句」那套
            // 原生 Flyout 当提示通道（不弹确认、只给「知道了」）。
            ShowPinnedError(element as Button, error);
            return;
        }

        Collapse();                                        // 成功启动才收起边条，别挡住刚开的程序
    }

    private void PinnedApp_Remove_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control element || element.Tag is not string tag) return;
        if (!tag.StartsWith("pinapp:", StringComparison.Ordinal)) return;
        if (!PinnedAppLauncher.RemoveById(tag["pinapp:".Length..])) return;

        // 清单变了：重建磁贴 + 重新量尺寸（与模块清单变更同一条路）
        RebuildModules();
    }

    /// <summary>磁贴启动失败的提示：借确认 Flyout 的皮，只给「知道了」，不摆红键。</summary>
    private void ShowPinnedError(Button? anchor, string message)
    {
        SuppressAutoCollapse = true;
        ShowConfirmFlyout(anchor, "快捷应用", message, "知道了", () => { },
            onClosed: () => { SuppressAutoCollapse = false; }, dangerStyle: false);
    }

    // ── 展开样式的第二套：图标网格 ──────────────────────────

    /// <summary>网格里固定补的两颗格子的 id（**不是模块 id**，只活在内存里，不进设置存档）。</summary>
    private const string GridHomeId = "__home";
    private const string GridSettingsId = "__settings";

    /// <summary>
    /// 「展开样式 = 图标网格」那一套的格子：**同一份模块清单**（用户在「侧边布局」勾的那些），
    /// 末尾固定补「主页」「设置」两颗 —— 跟参考图里的 主页 / 设置 对应。
    ///
    /// <para>
    /// 这里只把格子建出来放进 <see cref="_gridCells"/>；摆到 <c>ToolGrid</c> 上、翻页都归
    ///    <see cref="RenderGridPage"/> 管。为什么不每页重建 Button：重建会把按住型模块（放大镜）
    ///    的指针捕获、以及按钮的悬停/回弹动画全部弄断。
    /// </para>
    /// </summary>

    // ── 触屏滑动翻页 ──
    //
    //  做法：**完全不抢指针**。不把指针从格子的 Button 上抢走 ——
    //  在 Win7 上无边框浮窗自己做的指针捕获会立刻丢（PointerCaptureLost），
    //  捕获一丢状态就被清空，抬手时的位移算不出来，表现为"滑了没反应"。
    //  格子 Button 自己捕获指针时，移动/抬手事件照样会从
    //  Button 沿视觉树冒泡到 Root（挂的是 handledEventsToo=true，见构造区），位移一直能算；
    //  唯一要解决的是"滑完抬手，Button 还会照常算一次点击" —— 用 _gridSwiping 标记：
    //  横滑一过锁判就在 Button 的 Click 之前置位（Click 在 Button 自己的 PointerReleased
    //  里同步触发，先于冒泡到 Root 的处理器），GridCell_Click 看到标记直接吞掉这一下。

    /// <summary>横向位移到这里就判成"要翻页"：本轮之后格子的 Click 一律作废（dip）。</summary>
    private const double GridSwipeLockDip = 12;

    /// <summary>判成滑动之后，抬手时横向位移到这里就翻页（dip）。</summary>
    private const double GridSwipeFlipDip = 24;

    /// <summary>没来得及在移动中判成滑动、只在抬手时才发现是横滑的，仍要这么多位移才算（dip）。</summary>
    private const double GridSwipeLooseDip = 40;

    /// <summary>触屏滑动翻页的起点（PointerPressed 时记下，Released 时算位移）。</summary>
    private Avalonia.Point? _gridSwipeStart;

    /// <summary>这一轮按下已经判成横向滑动 —— 抬手时按"滑动"算，且这一轮格子的 Click 作废。</summary>
    private bool _gridSwiping;

    private void ToolGrid_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _gridSwiping = false;
        _gridSwipeStart = null;

        // 单页没什么可翻的：一律不接管，免得这点逻辑掺和到"点格子"里
        if (!UseGridStyle || !GridPanel.IsVisible || GridPages <= 1) return;

        // 只认"从网格里按下去"的手势：分页行、快捷行、标题条上按下都不算（那里有自己的点击）
        var p = e.GetPosition(ToolGrid);
        if (p.X < 0 || p.Y < 0 || p.X > ToolGrid.Bounds.Width || p.Y > ToolGrid.Bounds.Height) return;
        _gridSwipeStart = p;
    }

    private void ToolGrid_PointerMoved(object? sender, PointerEventArgs e)
    {
        try
        {
            if (_gridSwiping || _gridSwipeStart is null) return;

            var now = e.GetPosition(ToolGrid);
            var dx = now.X - _gridSwipeStart.Value.X;
            var dy = now.Y - _gridSwipeStart.Value.Y;

            // 必须"横向明显占优"才判：纵向挪动（比如想滚动、或手指歪了）不能当成翻页
            if (Math.Abs(dx) < GridSwipeLockDip || Math.Abs(dx) < Math.Abs(dy) * 1.2) return;

            _gridSwiping = true;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格滑动跟踪", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 抬手前先判一次"这是不是滑动"（隧道阶段，跑在格子 Button 的 Click 之前）。
    /// 手快的时候按下到抬手之间可能一个 PointerMoved 都没有，只在移动里判会漏；
    /// 这里按抬手位置补一刀，命中就把格子的 Click 作废（见 <see cref="GridCell_Click"/>）。
    /// </summary>
    private void ToolGrid_PointerReleasedTunnel(object? sender, PointerReleasedEventArgs e)
    {
        if (_gridSwiping || _gridSwipeStart is null) return;

        try
        {
            var end = e.GetPosition(ToolGrid);
            var dx = end.X - _gridSwipeStart.Value.X;
            var dy = end.Y - _gridSwipeStart.Value.Y;
            if (Math.Abs(dx) < GridSwipeFlipDip || Math.Abs(dx) < Math.Abs(dy) * 1.2) return;
            _gridSwiping = true;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格滑动判定", ex, Core.LogLevel.Debug);
        }
    }

    private void ToolGrid_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var start = _gridSwipeStart;
        var swiping = _gridSwiping;
        _gridSwipeStart = null;
        _gridSwiping = false;

        try
        {
            if (start is null) return;
            if (!UseGridStyle || GridPages <= 1) return;

            var end = e.GetPosition(ToolGrid);
            var dx = end.X - start.Value.X;
            var dy = end.Y - start.Value.Y;

            // 已经判成横滑的只要 24dip；只在抬手时才看出来的按老规矩 40dip、且要明显比纵向大
            var need = swiping ? GridSwipeFlipDip : GridSwipeLooseDip;
            var dominance = swiping ? 1.0 : 1.4;
            if (Math.Abs(dx) < need || Math.Abs(dx) <= Math.Abs(dy) * dominance) return;

            FlipPage(dx < 0 ? 1 : -1);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格滑动翻页", ex, Core.LogLevel.Debug);
        }
    }

    // ── 网格面板的「快捷」行（关机 / 锁定 / 重启 / 打开应用）────────
    //
    // 关机 / 重启 = 走系统 shutdown 命令（/t 0 立即执行，不弹确认）；
    // 锁定       = user32 LockWorkStation —— 回到登录界面，本会话和本程序都继续活着；
    // 打开应用   = 底排「打开应用」同一条路（不收边条）。

    private void QuickShutdown_Click(object? sender, RoutedEventArgs e) => RunPowerCommand("/s /t 0", "关机");

    private void QuickRestart_Click(object? sender, RoutedEventArgs e) => RunPowerCommand("/r /t 0", "重启");

    private void QuickLock_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            Log("网格动作｜动作=锁定｜系统调用=LockWorkStation");
            Platform.NativeMethodsShell.LockWorkStation();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "网格动作｜动作=锁定", ex, Core.LogLevel.Debug);
        }
    }

    private void QuickOpenApp_Click(object? sender, RoutedEventArgs e) => OpenApp_Click(sender, e);

    /// <summary>执行 shutdown 命令（关机 / 重启共用）。Window 隐藏、不抢焦点。</summary>
    private void RunPowerCommand(string args, string what)
    {
        try
        {
            Log("网格动作｜动作=" + what);
            using var p = new System.Diagnostics.Process();
            p.StartInfo = new System.Diagnostics.ProcessStartInfo("shutdown", args)
            {
                UseShellExecute = true,
                CreateNoWindow = true
            };
            p.Start();
        }
        catch (Exception ex)
        {
            Log(what + "失败: " + ex.Message);
        }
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

    // ── 收起状态：点一下展开 / 按住拖动 ──────────────────────

    private void Strip_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _pressed = true;
        _idle.Stop();                                    // 按住期间别自动收起
        _pressScreen = ((IRenderRoot)this).PointToScreen(e.GetPosition(this));
        _dragAnchorScreen = _pressScreen;
        _dragging = false;
        _dragStartWin = WinPos();

        Log($"收起条｜事件=按下｜指针类型={e.Pointer.Type}");
        // 捕获目标**必须是 CollapsedView 自己**（不能用祖先 Root）：
        //    Avalonia 的指针捕获会把后续事件**路由到被捕获的那个控件**
        //    （Root 是 CollapsedView 的祖先，事件只会从 Root 往上冒泡，永远回不到 CollapsedView）——
        //    捕获 Root 时 PointerMoved / PointerReleased 全都收不到，只有 PointerCaptureLost 会来。
        //    捕获自己之后 Moved/Released 才真正到手，拖动才有意义。
        e.Pointer.Capture(CollapsedView);
        e.Handled = true;
    }

    /// <summary>
    /// 拖动只依赖「按下时的窗口原点 + 屏幕坐标差」，绝不读取当前窗口位置。
    /// 否则窗口每移动一像素，窗口内坐标也跟着变，下一帧会反向修正，表现为持续抽搐。
    /// </summary>
    private static PixelPoint ComputeDragPosition(
        PixelPoint startWin, PixelPoint anchorScreen, PixelPoint currentScreen,
        PixelSize size, PixelRect work)
    {
        var x = startWin.X + currentScreen.X - anchorScreen.X;
        var y = startWin.Y + currentScreen.Y - anchorScreen.Y;
        x = Math.Clamp(x, work.X - size.Width * 3 / 4, work.X + work.Width - size.Width / 4);
        y = Math.Clamp(y, work.Y - size.Height * 3 / 4, work.Y + work.Height - size.Height / 4);
        return new PixelPoint(x, y);
    }

    private void Strip_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_pressed) return;

        try
        {
            var screen = ((IRenderRoot)this).PointToScreen(e.GetPosition(this));

            if (_dragging)
            {
                var size = WinSizePx();
                var target = ComputeDragPosition(_dragStartWin, _dragAnchorScreen, screen, size, WorkAreaRect());
                MoveWin(target);
                if (IsDual) FollowPartner(target.Y, size.Height);
                e.Handled = true;
                return;
            }

            if (_expanded) return;

            var threshold = (int)Math.Round(DragThresholdDip * Math.Max(1, Scale()));
            var dx = screen.X - _pressScreen.X;
            var dy = screen.Y - _pressScreen.Y;
            if (Math.Abs(dx) < threshold && Math.Abs(dy) < threshold) return;

            // 越过阈值才开始拖：把起点重置到当前位置，避免第一帧突然跳 4dip。
            _dragStartWin = WinPos();
            _dragAnchorScreen = screen;
            _dragging = true;
            HideHitPad();
            try
            {
                ToolTip.SetIsOpen(CollapsedView, false);
                ToolTip.SetTip(CollapsedView, null);
            }
            catch { }
            e.Handled = true;
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "收起条移动处理", ex, Core.LogLevel.Debug);
        }
    }

    private void Strip_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_pressed) return;
        _pressed = false;
        var wasDragging = _dragging;
        _dragging = false;
        try { e.Pointer.Capture(null); } catch { }

        if (wasDragging)
        {
            try { ToolTip.SetTip(CollapsedView, CollapsedTip); } catch { }
            DockToNearestEdge();
            e.Handled = true;
            return;
        }

        Log("收起条｜手势=单击｜处置=展开");
        Expand();
        e.Handled = true;
    }

    private void Strip_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_pressed) return;
        _pressed = false;
        if (_dragging)
        {
            _dragging = false;
            try { ToolTip.SetTip(CollapsedView, CollapsedTip); } catch { }
            DockToNearestEdge();
            return;
        }

        // 未激活的工具窗口上，按下常常只换来一次捕获丢失（没有正常的 Released）——
        // 这里若不展开，那一下点击就彻底丢了。
        Log("收起条｜事件=捕获丢失｜处置=按单击处理并展开");
        Expand();
    }

    /// <summary>收起条的悬停高亮（鼠标搭上去就亮一下，触屏不会触发）。</summary>
    private void Strip_PointerEntered(object? sender, PointerEventArgs e)
    {
        _hoverStrip = true;
        ApplyHover();
    }

    private void Strip_PointerExited(object? sender, PointerEventArgs e)
    {
        // 按着的时候不熄：捕获还在手上，指针挪出条外是常事，这时熄掉看着像"闪一下"
        if (_pressed) return;
        _hoverStrip = false;
        ApplyHover();
    }

    /// <summary>两个悬停来源取"或"后统一刷一次（避免从热区挪到线上时来回闪）。</summary>
    private void ApplyHover()
    {
        var on = _hoverStrip || _hoverPad;
        if (on == _hover) return;
        _hover = on;
        UpdateCollapsedLook();
    }

    // ── 收起条隐形热区（线太细点不着 / 手指滑不开）─────────

    /// <summary>热区朝**屏幕里**多让出来的带宽（dip）。18 ≈ 鼠标"差一点点"也中、手指也能落进来。</summary>
    private const int HitPadInwardDip = 18;

    /// <summary>热区沿线的两端各延伸多少（dip）—— 长度方向也留点容错。</summary>
    private const int HitPadEndDip = 12;

    /// <summary>热区里悬停：把那条线点亮（跟鼠标直接搭在线上同一个效果）。</summary>
    private void SetPadHover(bool on)
    {
        _hoverPad = on;
        ApplyHover();
    }

    /// <summary>
    /// 按当前状态摆/收隐形热区。收起且可见 → 摆到「竖线 + 到屏幕边的空隙 + 内侧容错带」；
    /// 展开 / 隐藏 → 收走，一像素输入都不多占。
    /// </summary>
    private void UpdateHitPad()
    {
        try
        {
            if (!_visible || _expanded)
            {
                _hitPad?.Hide();
                return;
            }

            _hitPad ??= SidebarHitPad.TryCreate(_edge, Expand, SetPadHover);
            if (_hitPad is null) return;                       // 创建失败 = 没有容错区，点击照旧走 Avalonia

            var size = CollapsedSize();
            var at = EdgePosition(size.Width, size.Height);
            var scale = Scale();
            var padIn = (int)Math.Round(HitPadInwardDip * scale);
            var padEnd = (int)Math.Round(HitPadEndDip * scale);
            var gap = (int)Math.Round(CollapsedGapDip * scale);

            int x, y, w, h;
            switch (_edge)
            {
                case "left":
                    x = at.X - gap; y = at.Y - padEnd;
                    w = size.Width + gap + padIn; h = size.Height + padEnd * 2;
                    break;
                case "top":
                    x = at.X - padEnd; y = at.Y - gap;
                    w = size.Width + padEnd * 2; h = size.Height + gap + padIn;
                    break;
                case "bottom":
                    x = at.X - padEnd; y = at.Y - padIn;
                    w = size.Width + padEnd * 2; h = size.Height + padIn + gap;
                    break;
                default: // right：外侧要盖住到屏幕边的空隙（把指针怼到屏幕边也点得中），内侧多让一条容错带
                    x = at.X - padIn; y = at.Y - padEnd;
                    w = size.Width + padIn + gap; h = size.Height + padEnd * 2;
                    break;
            }

            _hitPad.Place(new PixelRect(x, y, Math.Max(8, w), Math.Max(8, h)),
                Hwnd(),                                        // z 序：排在收起条下面一层
                (int)Math.Round(14 * scale),                   // 点击容错
                (int)Math.Round(10 * scale));                  // 朝屏幕里滑的阈值
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "摆放边缘热区", ex, Core.LogLevel.Debug);
        }
    }

    private void HideHitPad() => _hitPad?.Hide();

    /// <summary>
    /// 收起条的悬停效果：整条铺一层半透明强调色（两套收起样式一致）。
    /// 只动这一层，**绝不碰 Panel 底色 / 窗口背景** —— 那套是防白闪的（见 ApplyPanelBrush）。
    /// </summary>
    private void UpdateCollapsedLook()
    {
        try
        {
            // 悬停时整条铺一层半透明强调色当反馈；熄掉时清掉本地画刷，回到主题那支
            LineHover.Opacity = _hover ? 1.0 : 0;
            if (_hover) LineHover.Background = new SolidColorBrush(AccentColor(), 0.35);
            else LineHover.ClearValue(Border.BackgroundProperty);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "收起条悬停效果", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 松手时定位置：看窗口中心离哪条边最近就吸过去，沿边的位置按松手处记下来。
    ///   · 自由模式：左/右/上/下**四条边**都参与吸附，吸到哪条边存进 <c>SidebarFreeEdge</c>。
    ///   · 贴靠模式：**只吸左右两条** —— 松手时中心若更靠上下，也按左右就近归位（贴靠 = 左右模式）。
    ///     双边模式（设置 = both）下**不许换边** —— 换边就等于把"两边都有"拆成单边了。
    /// </summary>
    private void DockToNearestEdge()
    {
        try
        {
            var work = WorkAreaRect();
            var size = WinSizePx();
            var pos = WinPos();

            double cx = pos.X + size.Width / 2.0;
            double cy = pos.Y + size.Height / 2.0;

            var dl = Math.Abs(cx - work.X);
            var dr = Math.Abs(work.X + work.Width - cx);

            string edge;
            if (IsDual)
            {
                edge = _edge;                            // 留在自己这条边，只挪上下
            }
            else
            {
                var dt = Math.Abs(cy - work.Y);
                var db = Math.Abs(work.Y + work.Height - cy);
                var min = Math.Min(Math.Min(dl, dr), Math.Min(dt, db));
                edge = min == dl ? "left" : min == dr ? "right" : min == dt ? "top" : "bottom";

                if (IsFreeMode)
                {
                    App.Settings.Current.SidebarFreeEdge = edge;    // 四条边都收
                }
                else
                {
                    // 贴靠模式没有上下边：更靠上/下时按左右就近归位
                    if (edge is "top" or "bottom") edge = dl <= dr ? "left" : "right";
                    App.Settings.Current.SidebarEdge = edge;
                }
            }

            // 松手这一刻把沿边比例落盘。
            // 只在松手写，拖动过程中绝不写 —— 拖动时反复 Save 既卡，
            //    又会把「开机最小化」启动早期"窗口尺寸还没定"的中间态当成最终位置存下来。
            var along = edge is "left" or "right"
                ? pos.Y + size.Height / 2.0 - work.Y
                : pos.X + size.Width / 2.0 - work.X;
            var span = edge is "left" or "right"
                ? Math.Max(1, work.Height)
                : Math.Max(1, work.Width);
            _liveRatio = Math.Clamp(along / span, 0, 1);
            App.Settings.Current.SidebarPosRatio = _liveRatio;

            App.Settings.Save();

            // 单边模式换边必须走 ApplySetting()：实例化之后 _edge 是**实例级只读**字段，
            //   只改设置再 SnapToSetting() 没用 —— 这条实例仍按自己那条老边走，松手一贴就弹回原边。
            //   ApplySetting() 按新设置重建实例集合（新的那条建出来、这条藏起来）再贴过去。
            if (edge != _edge)
            {
                Log("换边｜原贴边=" + _edge + "｜新贴边=" + edge);

                // 比例已在松手时按目标边算好，交给 ApplySetting 在建/取实例时就写好。
                ApplySetting(edge, _liveRatio);
                return;
            }

            SnapToSetting();

            // 双边：比例共享，让对面那条也落回同一高度收尾
            Partner()?.SnapToSetting();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "切换侧栏贴边方向", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 双边模式的位置联动：把自己当前的沿边位置算成 0~1 比例甩给对面那条，让它立刻贴到同一高度。
    ///
    /// 拖动中每帧都会调，所以**故意不落盘** —— 每帧写一次 settings.json 会顿；
    /// 沿边比例统一在松手时落盘（<see cref="DockToNearestEdge"/>），启动 / 重建时恢复（<see cref="SyncInstances"/>）。
    /// 用 <c>verify: false</c> 挪对面：跟着走的东西要跟手，别一帧里读回位置纠偏好几次。
    /// </summary>
    private void FollowPartner(int myY, int myHeight)
    {
        var other = Partner();
        if (other is null) return;
        try
        {
            var work = WorkAreaRect();
            // 比例记「沿边中心」（见 EdgePosition），与对面窗口的长度无关
            var span = Math.Max(1, work.Height);
            _liveRatio = Math.Clamp((myY + myHeight / 2.0 - work.Y) / span, 0, 1);
            other.MoveToEdge(verify: false);
            other.UpdateHitPad();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "联动对面侧栏", ex, Core.LogLevel.Debug);
        }
    }

    // ── 动画 ─────────────────────────────────────────────────

    // ── 排版 / 位置 / 尺寸 ───────────────────────────────────

    /// <summary>按贴的边决定排版：贴左右 = 一列；贴上/下 = 两行（工具一行、按钮一行）。</summary>
    private void ApplyEdgeLayout()
    {
        try
        {
            var edge = Edge;
            var flat = edge is "top" or "bottom";

            // 收起状态：窗口本身就是那条边条（厚/长见 CollapsedDipW/H），内芯只在
            // 「圆角抓手」样式里画（见 ApplyCollapsedGrip）。
            ApplyCollapsedGrip();

            // 展开面板：工具区滚动，底栏固定停靠，避免按钮增多后把「隐藏 / 打开应用」裁掉。
            TitleRow.IsVisible = !flat;

            ToolStack.Orientation = flat ? Orientation.Horizontal : Orientation.Vertical;
            ToolStack.Spacing = flat ? 8 : 3;
            ToolStack.HorizontalAlignment = flat ? Avalonia.Layout.HorizontalAlignment.Center : Avalonia.Layout.HorizontalAlignment.Stretch;

            Sep.Margin = flat ? new Thickness(10, 4, 10, 4) : new Thickness(2, 3, 2, 3);

            FooterStack.Orientation = flat ? Orientation.Horizontal : Orientation.Vertical;
            FooterStack.Spacing = flat ? FooterFlatSpacingDip : 2;
            FooterStack.HorizontalAlignment = flat ? Avalonia.Layout.HorizontalAlignment.Center : Avalonia.Layout.HorizontalAlignment.Stretch;

            // 底部那排按钮是**逐颗**开关（「侧边布局」页底部那六个开关，key 见 SidebarFooterKeys）。
            // 关掉的那颗用 Collapsed —— StackPanel 不吃折叠子项，整排自己跟着收；一颗都不剩时连分隔线一起收。
            // 但**别靠 Visibility 反推高度**：尺寸那几处都有独立的"可见颗数"分支
            //    （<see cref="PlannedSize"/> / <see cref="ExpandedLimits"/> / <see cref="ApplyScrollLimit"/>），
            //    靠 Visibility 算会在"重排前先量尺寸"的顺序上算错。
            // 可见判定统一走 FooterButtonVisible：同时认 SidebarFooterHidden 与 SidebarQuickButtons
            // （设置页那几个开关写的是后者，以前只看前者 → 改了没反应，2026-12-06 修）。
            foreach (var (key, btn) in FooterItems())
                btn.IsVisible = FooterButtonVisible(key);

            var footerCount = VisibleFooterCount();
            FooterStack.IsVisible = footerCount > 0;
            Sep.IsVisible = footerCount > 0;

            // 排障用：底排到底显示了哪几颗（只在变化时记一条，别在拖动/重排时刷屏）。
            // 设置页「底部按钮」那排开关是否真的生效，看这条日志即可。
            var visibleKeys = string.Join(",", FooterItems().Where(i => i.Btn.IsVisible).Select(i => i.Key));
            if (visibleKeys != _lastFooterSignature)
            {
                _lastFooterSignature = visibleKeys;
                Core.AppLog.Debug("sidebar", $"底排按钮可见=[{visibleKeys}] 共{footerCount}颗");
            }

            // 贴上下边时为按钮留出宽度，避免堆叠
            foreach (var b in _toolButtons)
            {
                b.MinWidth = flat ? 64 : 0;
                b.MinHeight = flat ? 48 : 52;
                b.Padding = flat ? new Thickness(4, 6, 4, 6) : new Thickness(0, 8, 0, 8);

                // 快捷应用磁贴（Tag = pinapp:…）：横条时跟模块按钮一个体格，
                // 竖排时按模块按钮的同款尺寸走（磁贴内容自带图标 + 短名，同一套观感）。
                if (b.Tag is string t && t.StartsWith("pinapp:", StringComparison.Ordinal))
                {
                    b.MinWidth = flat ? 64 : 0;
                    b.MinHeight = flat ? 48 : 52;
                    b.Padding = flat ? new Thickness(4, 6, 4, 6) : new Thickness(0, 8, 0, 8);
                }
            }
            foreach (var (_, b) in FooterItems())
            {
                b.MinWidth = flat ? FooterFlatButtonWidthDip : 0;
                // 横条时矮一点，不然两行加起来超出面板高度，下面一排会被裁掉
                b.MinHeight = flat ? 32 : 44;
                b.Padding = flat ? new Thickness(6, 2, 6, 2) : new Thickness(8, 4, 8, 4);
                b.HorizontalContentAlignment = flat ? Avalonia.Layout.HorizontalAlignment.Center : Avalonia.Layout.HorizontalAlignment.Stretch;
            }

            ApplyFooterContent(flat);

            // 模块多了就让工具区自己滚动（贴上下边时改成左右滚）
            // WinUI 的 Vertical/HorizontalScrollMode（触摸平移开关）在 Avalonia 的 ScrollViewer
            //    上没有对应 API；滚动方向的启停已由下面两行 ScrollBarVisibility 完整控制，故降级丢弃。
            ToolsScroll.VerticalScrollBarVisibility = flat ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            ToolsScroll.HorizontalScrollBarVisibility = flat ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            ApplyScrollLimit();

            // ── 网格面板：顶条那四颗小键也按「侧边布局 → 侧边栏底部按钮」的开关逐颗显隐
            //    （两套展开样式共用同一份设置，免得"设置里关掉了、网格上还在"）。
            //    「打开应用」那颗没进来 —— 网格末尾固定补的「主页」格子干的就是同一件事。
            if (GridHideButton is not null) GridHideButton.IsVisible = FooterButtonVisible(SidebarFooterKeys.Hide);
            if (GridPinButton is not null) GridPinButton.IsVisible = FooterButtonVisible(SidebarFooterKeys.Pin);
            if (GridFoldButton is not null) GridFoldButton.IsVisible = FooterButtonVisible(SidebarFooterKeys.Fold);

            // 箭头 = "点了会往哪边收"：贴着哪条边就朝哪边收（网格顶条那颗同理）
            var dir = edge;
            var foldGlyph = dir switch
            {
                "left" => "\uE76C",      // 往左收
                "top" => "\uE70D",       // 往下收
                "bottom" => "\uE70E",    // 往上收
                _ => "\uE76B",           // 往右收
            };
            if (_foldIcon is not null) _foldIcon.Glyph = foldGlyph;
            if (_gridFoldIcon is not null) _gridFoldIcon.Glyph = foldGlyph;

            ApplyCornerRadius();
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "侧栏排版", ex, Core.LogLevel.Debug);
        }
    }

    /// <summary>
    /// 底下**五颗**按钮（收起 / 常驻 / 位置复原 / 隐藏 / 打开应用）的内容：
    /// 贴左右边是**竖条** → 图标在上、文字在下（跟工具块一个样式）；
    /// 贴上/下边是**横条**（面板只有 112 高）→ 左图标、右文字，竖排会被裁掉。
    /// 「打开应用」那颗是**图片图标**（软件自己的图标），走 SetFooterImageButton，别跟字形混。
    /// </summary>
    private void ApplyFooterContent(bool flat)
    {
        // 网格面板顶条那两颗的图标：XAML 里只把 FontIcon 当成 Content 摆着，这里把实例抓出来存住。
        //
        // 不能指望在 FontIcon 上写 x:Name 让字段自动赋值：Avalonia 的 x:Name 只往 XAML
        //    编译出来的那个同名字段里写，与手声明的 _gridFoldIcon / _gridPinIcon 不是同一个字段
        //    （CS0649：两个字段永远为 null，顶条的钉住状态、箭头方向不再跟着变）。
        //    所以照经典那套的路子 —— 从内容里取实例（经典那套是 SetFooterButton 的 out 参数）。
        _gridFoldIcon = GridFoldButton?.Content as FontIcon;
        _gridPinIcon = GridPinButton?.Content as FontIcon;

        SetFooterButton(FoldButton, "\uE76C", "收起", flat, out _foldIcon);
        SetFooterButton(PinButton, "\uE718", "常驻", flat, out _pinIcon);
        SetFooterButton(HideButton, "\uED1A", "隐藏", flat, out _);
        SetFooterImageButton(OpenAppButton, "打开应用", flat);
        UpdatePinVisual();
    }

    /// <summary>
    /// 底排那颗「打开应用」：版式跟 SetFooterButton 一模一样，只是把字形换成**软件自己的图标**
    /// （Assets\AppIcon-512.png，内嵌资源）。
    /// </summary>
    private static void SetFooterImageButton(Button b, string label, bool flat)
    {
        var text = new TextBlock
        {
            Text = label,
            FontSize = flat ? 11 : 10.5,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        var img = new Image
        {
            Source = AppIconImage(),
            Width = flat ? 14 : 17,
            Height = flat ? 14 : 17,
            Stretch = Stretch.Uniform,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };

        if (flat)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            row.Children.Add(img);
            row.Children.Add(text);
            b.Content = row;
        }
        else
        {
            text.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
            var col = new StackPanel { Spacing = 2 };
            col.Children.Add(img);
            col.Children.Add(text);
            b.Content = col;
        }
    }

    private static IImage? _appIconImage;

    /// <summary>软件自己的图标（内嵌 AppIcon-512.png，只解一次、缓存住）。解不开就返回 null（那颗按钮只剩文字，不会崩）。</summary>
    private static IImage? AppIconImage()
    {
        if (_appIconImage is not null) return _appIconImage;
        try
        {
            var path = EmbeddedAssets.ExtractToCache("AppIcon-512.png", "AppIcon-512.png");
            if (string.IsNullOrEmpty(path)) return null;
            // 移植说明：原版用 BitmapImage.DecodePixelWidth=64 省内存；Avalonia 的 Bitmap 没有
            //    解码尺寸选项，直接整张解（PNG 512² 解一次就缓存，代价可接受）。
            using var fs = System.IO.File.OpenRead(path);
            _appIconImage = new Bitmap(fs);
        }
        catch (Exception ex)
        {
            Core.AppLog.Catch("sidebar", "解析应用图标", ex, Core.LogLevel.Debug);
        }
        return _appIconImage;
    }

    private static void SetFooterButton(Button b, string glyph, string label, bool flat, out FontIcon icon)
    {
        var text = new TextBlock
        {
            Text = label,
            FontSize = flat ? 11 : 10.5,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        icon = new FontIcon
        {
            Glyph = glyph,
            FontSize = flat ? 13 : 15,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };

        if (flat)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            row.Children.Add(icon);
            row.Children.Add(text);
            b.Content = row;
        }
        else
        {
            text.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
            var col = new StackPanel { Spacing = 2 };
            col.Children.Add(icon);
            col.Children.Add(text);
            b.Content = col;
        }
    }

    /// <summary>
    /// 底排五颗按钮 + 各自的设置 key（顺序 = 在侧边栏上的先后）。
    /// key 是**存档格式**的一部分（<see cref="SidebarFooterKeys"/>），别随手改字面量。
    /// </summary>
    private (string Key, Button Btn)[] FooterItems() => new (string, Button)[]
    {
        (SidebarFooterKeys.Fold, FoldButton),
        (SidebarFooterKeys.Pin, PinButton),
        (SidebarFooterKeys.Hide, HideButton),
        (SidebarFooterKeys.OpenApp, OpenAppButton),
    };

    /// <summary>
    /// 底排当前**可见**几颗（0~4）。
    ///
    /// <para>
    /// 尺寸处处用它，不要写死颗数：逐颗开关之后，少一颗面板就得少一截。
    /// </para>
    /// <para>
    /// ⚠️ 2026-12-06 修：以前按 <see cref="SidebarFooterKeys.All"/> 数（5 个，含没有对应按钮的
    /// <c>reset</c>），于是默认状态下算成 5 颗、实际只有 4 颗 —— 面板每次多留一颗按钮的高度。
    /// 现在只数**真实存在**的按钮（<see cref="FooterItems"/>）+ 同一套可见判定。
    /// </para>
    /// </summary>
    private int VisibleFooterCount()
        => FooterItems().Count(item => FooterButtonVisible(item.Key));

    /// <summary>
    /// 底排某一颗按钮该不该显示。
    ///
    /// <para>
    /// 2026-12-06 修：以前这里**只看** <c>SidebarFooterHidden</c>，而设置页里那几个
    /// 「底部按钮」开关写的是 <c>SidebarQuickButtons</c> —— 两套设置互不相通，
    /// 于是用户在设置里关掉一颗，竖排样式下面那颗照样在（「能改，但改不了」）。
    /// 现在两个都认：任一为"关"就不显示，两套设置谁写都生效。
    /// </para>
    /// <para>⚠️ <c>SidebarQuickButtons</c> 为空时按"全显示"处理 —— 老存档没这一项，别把底排整个弄没。</para>
    /// </summary>
    private static bool FooterButtonVisible(string key)
    {
        var hidden = App.Settings.Current.SidebarFooterHidden ?? Array.Empty<string>();
        if (hidden.Contains(key)) return false;

        var quick = (App.Settings.Current.SidebarQuickButtons ?? "")
            .Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim().ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);
        if (quick.Count == 0) return true;
        return quick.Contains(key);
    }


    // ── 日志 ─────────────────────────────────────────────────

    private static void Log(string message)
    {
        try
        {
            // 移植说明：上游 dv1.1.0 起日志统一走 Core.AppLog（带级别、写 logs\ 子目录）。
            Core.AppLog.Info("sidebar", message);
        }
        catch { }
    }
}
