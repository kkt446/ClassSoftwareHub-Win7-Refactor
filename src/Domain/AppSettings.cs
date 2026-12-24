// 从 SettingsStore.cs 抽出的**纯数据**设置类型（架构 Domain 层）。
// ⚠️ 命名空间故意仍是 Services —— 全项目 554 处引用按它认，改不得（阶段 5 再统一迁）。
// 这些类是 settings.json 的**存档格式**：加字段=默认值兜底，删/改名=老用户丢设置。
using System;
using System.Collections.Generic;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 侧边栏展开面板**底部那六个按钮**的稳定 key（数组顺序 = 显示顺序，跟侧边栏上排的先后一致）。
/// ⚠️ 这是**存档格式**的一部分（<see cref="AppSettings.SidebarFooterHidden"/> 按它记账）——
///    改名 / 换字面量等于让所有用户已经拨好的开关状态全部失效，别动。
/// </summary>
public static class SidebarFooterKeys
{
    public const string Fold = "fold";          // 收起
    public const string Pin = "pin";            // 常驻
    public const string Reset = "reset";        // 位置复原
    public const string Hide = "hide";          // 隐藏
    public const string OpenApp = "openapp";    // 打开应用

    public static readonly string[] All = { Fold, Pin, Reset, Hide, OpenApp };
}

/// <summary>可持久化的用户设置。</summary>
public sealed partial class AppSettings
{
    public string Backdrop { get; set; } = "acrylic";          // acrylic | mica | solid
    // ── 自定义背景图（Backdrop = "image" 时生效）──────────────────────────
    // 图片顶替亚克力：窗口自己把图画在底层，可选模糊 + 暗化保证前景可读。
    // 详见 Platform/BackdropImage.cs。
    /// <summary>浅色主题（或不分深浅时唯一）那张图的完整路径。</summary>
    public string BackdropImage { get; set; } = "";
    /// <summary>深色主题那张图；只有 <see cref="BackdropImageThemePair"/> 打开时才用。</summary>
    public string BackdropImageDark { get; set; } = "";
    /// <summary>深浅色各用一张图。</summary>
    public bool BackdropImageThemePair { get; set; }
    /// <summary>模糊强度 0~30（推荐 16，见 <see cref="Platform.BackdropImage.RecommendedBlur"/>）。</summary>
    public double BackdropImageBlur { get; set; } = 16;
    /// <summary>暗化比例 0~0.8（推荐 0.25）：把图压暗一层，保证文字对比度。</summary>
    public double BackdropImageDim { get; set; } = 0.25;
    /// <summary>铺法：cover（铺满裁边，默认）/ contain（整张可见）/ fill（拉伸）/ tile（平铺）。</summary>
    public string BackdropImageStretch { get; set; } = "cover";
    /// <summary>浮窗（常用工具、文件快搜、查阅单词、侧边栏…）也跟着用这张图。</summary>
    public bool BackdropImageOnFloating { get; set; }
    public string Theme { get; set; } = "system";              // system | light | dark
    /// <summary>分体：外部组件（侧边栏 / 常用工具浮窗 / 截图编辑窗）用**单独**的外观设置。</summary>
    public bool SplitTheme { get; set; }
    /// <summary>外部组件的外观（system | light | dark）；只有 <see cref="SplitTheme"/> 打开时才起作用。</summary>
    public string ExternalTheme { get; set; } = "system";

    public bool AlwaysOnTop { get; set; }

    /// <summary>
    /// 置顶守卫档位，取值见 <see cref="TopmostGuardModes"/>（2026-12-06 上游，Win7 版移植）。
    /// 默认「窗口层级变化时」：既不会每秒打扰系统，也能在别的东西抢顶层后立刻拉回来。
    /// </summary>
    public string TopmostGuardMode { get; set; } = TopmostGuardModes.ZOrder;

    public bool AutoStart { get; set; }
    /// <summary>开机启动时直接最小化（只有 AutoStart = true 时才有意义）。</summary>
    public bool MinimizeOnStart { get; set; }
    public bool TelemetryEnabled { get; set; }                 // 默认关闭
    public bool TelemetryAsked { get; set; }

    /// <summary>点关闭 = 收进托盘（不退出程序），默认开；关了就直接退出。</summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>
    /// 「收进托盘」的提示气泡是否已经出现过了（只提示一次）。
    ///
    /// 为什么要有：收进托盘后用户可能不知道程序还在后台跑，重启后点桌面图标
    /// 会以为程序"打不开"。托盘图标一旦被系统折进溢出区，更是一点线索都没有。
    /// </summary>
    public bool TrayHideHintShown { get; set; }

    /// <summary>
    /// 导航栏 New / Beta 角标的计时起点：**本版本第一次运行**的时间（UTC，ISO 8601）。
    /// <para>
    /// 为什么要有：角标是"刚装上新版本"那段时间的提示，装完十几天还不撤，
    /// 用户就把它当装饰看了，这条信息等于废掉（2026-11-04 Nick 定：装完 15 天后自动消失）。
    /// 版本号一变就重新起算，所以升级后新功能还能再提示一轮。
    /// </para>
    /// <para>⚠️ 这是存档格式：改字段名等于让所有人重新计时一次，别动。</para>
    /// </summary>
    public string BadgeSinceVersion { get; set; } = "";

    /// <summary>见 <see cref="BadgeSinceVersion"/>；跟它成对出现，一个是版本、一个是时间。</summary>
    public string BadgeSinceUtc { get; set; } = "";

    // ── 初次配置（OOBE，自上游 dv1.2.0-insider1.8 移植）──────────────

    /// <summary>
    /// 初次配置向导走到哪了，见 <see cref="OobeStates"/>。
    /// <para>
    /// ⚠️ 升级上来的老存档里没有这个字段 → 读出来是 <see cref="OobeStates.Unknown"/> → 不弹向导。
    ///    别改成"为假就弹"，那会把所有老用户都拽进一遍初次配置。
    /// </para>
    /// </summary>
    public int OobeState { get; set; }

    // ── 初次配置草稿 / 断点（自上游 dv1.2.5-insider1.1 移植，2026-12-19）──

    /// <summary>
    /// 向导中途关闭时保留下来的已填内容（JSON）。空串 = 没有草稿。
    /// <para>
    /// 下次打开向导时取回来，不丢已选项；完成后由向导清空。
    /// </para>
    /// </summary>
    public string OobeDraftJson { get; set; } = "";

    /// <summary>向导中断时停在的步骤序号；0 = 没有断点（从头开始）。</summary>
    public int OobePendingStep { get; set; }

    // ── 文件快搜（insider1.4）──────────────────────────────

    /// <summary>
    /// 「文件快搜」索引哪些磁盘（根路径，如 <c>C:\</c>）。空数组 = 所有已就绪的固定 / 可移动磁盘。
    /// 改选会在「文件快搜」页里触发一次重建（见 <see cref="FileSearchService.RebuildForScopeChange"/>）。
    /// </summary>
    public string[] FileSearchDrives { get; set; } = Array.Empty<string>();

    /// <summary>「文件快搜」浮窗是否始终置顶，默认开。</summary>
    public bool FileSearchOnTop { get; set; } = true;

    /// <summary>工具浮窗是否始终置顶，默认开。</summary>
    public bool PaletteOnTop { get; set; } = true;

    /// <summary>工具浮窗上次的位置（物理像素）；-99999 = 还没存过（那就默认右下角）。</summary>
    public int PaletteX { get; set; } = -99999;
    public int PaletteY { get; set; } = -99999;

    /// <summary>工具浮窗上次的客户区尺寸（dip）；0 = 还没存过（用默认 400×360）。
    /// 浮窗支持拖边缩放，尺寸跟位置一起记。</summary>
    public int PaletteW { get; set; }
    public int PaletteH { get; set; }

    /// <summary>
    /// 位置记忆的版本：老版本（没有这个字段 = 0）存在右下角的旧坐标会被忽略一次，
    /// 让浮窗按新默认值（屏幕正中间）摆一次。用户拖过之后就一直是他的位置了。
    /// </summary>
    public int PalettePosVersion { get; set; }

    /// <summary>工具浮窗上次停在哪个工具：pick-number | timer | clock</summary>
    public string PaletteTool { get; set; } = "pick-number";

    /// <summary>屏幕右边那条工具侧边栏要不要显示（默认开：全屏播放时也能点到工具）。</summary>
    public bool SidebarEnabled { get; set; } = true;

    /// <summary>悬浮窗置顶策略：startup = 仅启动时置顶；change = 层级变化时恢复（默认）；fast = 每 50ms 置顶。</summary>
    public string SidebarTopMostMode { get; set; } = "change";

    /// <summary>
    /// 是否启用「课件续页」（2026-12-08）。
    /// <para>
    /// 关掉后 CSH 启动时**完全不碰**这套东西：不建 worker 线程、不装窗口钩子、
    /// 不轮询希沃 MCP、不监听 127.0.0.1:47822 的本机 API，也不会往 ClassIsland 装插件。
    /// </para>
    /// <para>
    /// 以前这里是硬编码无条件的 —— 只要 CSH 一启动就在后台跑，用户没法关。
    /// 老师报的「课件续页插件无法关闭」就是指这个。
    /// </para>
    /// </summary>
    public bool PptResumeEnabled { get; set; } = true;

    /// <summary>
    /// ClassIsland 联动方式（2026-12-14 起仅保留自动 / 关闭；旧值 manual 按关闭处理）。
    /// <list type="bullet">
    ///   <item><c>auto</c>（默认）：发现 ClassIsland 就自动装精简版挂件、自动共用课件记录；</item>
    ///   <item><c>off</c>：完全关闭联动，CSH 不碰 ClassIsland 的任何文件。</item>
    /// </list>
    /// <para>课件续页面板里的 ClassIsland 页已删除，主设置是唯一入口。</para>
    /// ⚠️ 这是**存档格式**的一部分，别随手改字面量。
    /// </summary>
    public string ClassIslandLinkMode { get; set; } = "auto";

    /// <summary>
    /// **贴靠模式**下侧边栏贴哪条边：<c>left</c> | <c>right</c>，外加 <c>both</c>
    /// （= 左右两条同时显示，共用 <see cref="SidebarPosRatio"/> 所以上下位置天然联动）。
    /// ⚠️ 贴靠模式**只有左右两条边**（贴靠 = 左右模式）。
    ///    上/下边归属自由模式，见 <see cref="SidebarFreeEdge"/>。
    /// ⚠️ <c>both</c> 只是**设置层**的值：运行时会拆成 left + right 两个 ToolSidebarWindow 实例
    /// （见 <c>ToolSidebarWindow.SyncInstances</c>），每个实例自己的边存私有字段，不读这个。
    /// </summary>
    public string SidebarEdge { get; set; } = "right";

    /// <summary>
    /// 侧边栏的行为模式：
    /// <list type="bullet">
    ///   <item><c>dock</c>（默认）= 贴靠模式：只吸屏幕的**左右两条边**，可选「左右两边」同时显示两条，
    ///         沿边位置存 <see cref="SidebarPosRatio"/>。</item>
    ///   <item><c>free</c> = 自由模式：**四条边都能吸**（<c>left</c> / <c>right</c> / <c>top</c> / <c>bottom</c>，
    ///         贴上/下边时是横条），贴哪条边存 <see cref="SidebarFreeEdge"/>。
    ///         ⚠️ 它**不是**"浮在屏幕中间"—— 侧边栏永远吸在某条边上，只是可选范围比贴靠模式大。</item>
    /// </list>
    /// ⚠️ 认不出的值一律当 <c>dock</c>（见 <c>ToolSidebarWindow.IsFreeMode</c>）。
    /// </summary>
    public string SidebarMode { get; set; } = "dock";

    /// <summary>
    /// 侧边栏沿边位置（0~1）；-1 = 居中（默认）。两种模式共用。
    /// 写入时机只有一处：
    /// <c>ToolSidebarWindow.DockToNearestEdge()</c>（松手那一下），拖动过程中绝不写盘 ——
    /// 当初出问题正是拖动时反复 Save（卡顿 + 把启动早期的中间尺寸当成最终位置）。
    /// </summary>
    public double SidebarPosRatio { get; set; } = -1;

    /// <summary>
    /// **自由模式**下侧边栏贴哪条边：<c>left</c> | <c>right</c> | <c>top</c> | <c>bottom</c>（默认 right）。
    /// ⚠️ 只有一个值 —— 自由模式不提供「左右两边」，要双边请用贴靠模式。
    /// </summary>
    public string SidebarFreeEdge { get; set; } = "right";

    /// <summary>
    /// 常驻：展开之后**不自动收起**（鼠标移开不收、切窗口不收、也不会因为 10 秒没动就收）。
    /// 手动点「收起」照样能收。
    /// </summary>
    public bool SidebarPinned { get; set; }

    /// <summary>
    /// 快捷应用在侧边栏里的摆放位置（自上游 dv1.2.5-insider1.1 移植）：
    /// <c>left</c> = 独立一栏贯穿工具区左侧；<c>top</c> = 排在工具按钮上方。
    /// </summary>
    public string SidebarPinnedPosition { get; set; } = "left";

    /// <summary>
    /// 侧边栏按钮上写**长名**（最多四个字，便于辨认）而不是两三个字的短名。
    /// 由「初次配置 → 侧边工具栏」与「侧边布局」页共用，文案见 <c>SidebarModule.LongName</c>。
    /// </summary>
    public bool SidebarLongLabels { get; set; }

    /// <summary>
    /// 侧边栏里显示哪些模块（顺序 = 显示顺序），见 Data/SidebarModules.All —— 在「侧边布局」页里勾选/排序。
    /// 空数组 = 只留底下那排自己的按钮（收起 / 位置复原 / 隐藏）。
    /// </summary>
    public string[] SidebarModuleIds { get; set; } = { "pick-number", "timer", "stopwatch", "clock" };

    /// <summary>
    /// 侧边栏展开面板**底部那一排按钮**（收起 / 常驻 / 位置复原 / 隐藏 / 打开应用）里
    /// **被关掉**的那几颗，key 见 <see cref="SidebarFooterKeys"/>。空数组 = 五颗全显示（默认）。
    /// 在「侧边布局」页底部**逐颗**切换；关掉任意一颗后侧边栏按剩余内容收缩
    /// （竖条变矮、横条变窄 —— 见 <c>ToolSidebarWindow.PlannedSize</c>）。
    /// ⚠️ 记的是"关掉的"而不是"打开的"：这样以后往底排**加新按钮**时，老用户默认能看见它
    ///    （记"打开的"就得为每台老存档补一次迁移，漏了就是"新按钮永远不出现"）。
    /// </summary>
    public string[] SidebarFooterHidden { get; set; } = Array.Empty<string>();

    /// <summary>
    /// 「动画方案」：拖放卡片落位时的收尾效果 —— <c>plain</c> 平滑收势 | <c>dip</c> 轻落一下（默认）。
    /// 在「侧边布局」页选择，见 <c>SidebarLayoutPage.SettleGhost</c>。
    /// ⚠️ 认不出的值一律当 <c>dip</c>（见 <c>SidebarLayoutPage.DropDipScale</c>）。
    /// 自上游 dv1.1.0 同步加入（两种落位收尾都保留，交用户自选）。
    /// </summary>
    public string SidebarDropAnim { get; set; } = "dip";

    /// <summary>
    /// 「展开样式」：侧边栏展开之后用哪套外观 ——
    ///   <c>classic</c> 工具竖排列表（原版，默认）| <c>grid</c> 图标网格（4 列一页 + 分页点 + 快捷设置行）。
    /// 在「侧边布局」页选择。
    /// ⚠️ 认不出的值一律当 <c>classic</c>（见 <c>ToolSidebarWindow.UseGridStyle</c>）。
    /// <c>grid</c> 为后加的第二套展开面板。
    /// </summary>
    public string SidebarPanelStyle { get; set; } = "classic";

    /// <summary>
    /// 「收起样式」：侧边栏收起来之后留屏幕上那一小截长什么样 ——
    ///   <c>grip</c> 圆角抓手（默认）| <c>line</c> 细竖线（窗口本身缩成 6×220 的圆角细线）。
    /// 在「侧边布局」页选择。
    /// ⚠️ 认不出的值一律当 <c>grip</c>（见 <c>ToolSidebarWindow.UseLineCollapsed</c>）。
    /// </summary>
    public string SidebarCollapsedStyle { get; set; } = "grip";

    /// <summary>
    /// 侧边栏**收起条**的大小样式（自上游 1.2.0 移植）：
    /// <list type="bullet">
    ///   <item><c>standard</c>（默认）= 现在这套：抓手 20×110，展开后面板宽 92 dip，按钮 52 高、图标 20、图标下面带短名。</item>
    ///   <item><c>compact</c> = 紧凑：细条 + 小图标小字，但**按钮本身的点击区域不跟着缩到底**（细条上的键点不准）。</item>
    /// </list>
    /// ⚠️ 认不出的值一律当 <c>standard</c>（见 <c>ToolSidebarWindow.CompactCollapsed</c>）。
    ///
    /// ⚠️ 这项**只决定收起态**（那条小抓手），展开面板改由
    ///    <see cref="SidebarExpandedDensity"/> 决定 —— 有用户要「收起时紧凑省地方、展开后仍用标准」。
    ///    它的默认值 <c>same</c> 会让展开面板继续跟随本项，所以老用户升上来观感不变。
    /// </summary>
    public string SidebarDensity { get; set; } = "standard";

    /// <summary>
    /// 侧边栏**展开后**（面板态）的大小样式（自上游 1.2.0 移植）：
    /// <list type="bullet">
    ///   <item><c>same</c>（默认）= 跟随 <see cref="SidebarDensity"/>，上下两态一致。</item>
    ///   <item><c>standard</c> / <c>compact</c> = 无论收起态怎么设，展开面板固定用这一套。</item>
    /// </list>
    /// ⚠️ 只认这三个值，别的（含 <c>null</c>）一律当 <c>same</c>（见 <c>ToolSidebarWindow.CompactBody</c>）。
    /// </summary>
    public string SidebarExpandedDensity { get; set; } = "same";

    /// <summary>
    /// 「收起条长度」（dip，竖条=高 / 横条=宽）。<c>0</c> = 按样式自带默认
    /// （圆角抓手 110 / 细竖线 220）；&gt; 0 = 用户钉死的值，两个样式共用。
    /// 「侧边布局」页一个滑杆，拖动立即生效。
    /// ⚠️ 范围 60~400（见 <c>ToolSidebarWindow.MinCollapsedLengthDip</c>），进页面时会夹回范围内。
    /// </summary>
    public int SidebarCollapsedLength { get; set; }

    /// <summary>
    /// 「图标网格」样式下每颗格子的边长（dip）。
    ///
    /// <para>
    /// ⚠️ 只有一个值：格子是**正方形**（图标在上、短名在下），宽度与高度用同一个数，
    ///    面板尺寸由它乘列数/行数推出来，所以「调整大小」只需要调这一边。
    /// </para>
    ///
    /// <para>
    /// 默认 60（<c>ToolSidebarWindow.GridCellDefaultDip</c>），范围 44~96
    /// （<c>GridCellMinDip</c> / <c>GridCellMaxDip</c>，进设置页时会夹回范围内）。
    /// 只对 <c>SidebarPanelStyle == "grid"</c> 生效；经典竖排列表不吃这一项。
    /// </para>
    /// </summary>
    public int SidebarGridCellSize { get; set; } = 60;

    /// <summary>
    /// 图标网格一页几列（贴左右边时有效；2~6，默认 4）。
    /// 2026-11-29：用户要求可自定义，之前写死 4 列。
    /// </summary>
    public int SidebarGridColumns { get; set; } = 4;

    /// <summary>
    /// 网格样式底部那行快捷按钮：逗号分隔的 id，顺序即显示顺序。
    /// 可选：fold（收起）/ pin（常驻）/ hide（隐藏）/ openapp（打开应用）/
    ///       shutdown（关机）/ lock（锁定）/ restart（重启）。空 = 不显示这一行。
    /// </summary>
    public string SidebarQuickButtons { get; set; } = "fold,pin,hide,openapp";

    /// <summary>
    /// ⚠️ **已弃用**（已从"一个总开关"改成"逐颗一个开关"）：
    /// 老存档里 <c>false</c> = 底排全部隐藏。现在只用来做**一次性迁移**
    /// （见 <c>SettingsStore.MigrateSidebarFooter</c>，迁完就把它拨回 true 当"已迁"标记）。
    /// 留给老存档是为了不让用户"我明明全关了"这个状态在升级后丢掉。
    /// </summary>
    public bool SidebarFooterEnabled { get; set; } = true;

    /// <summary>
    /// 侧边栏「新模块补入」的批次号。
    /// 设置里存的是一份**用户自己勾选好的**模块清单，光在代码里加新模块它不会自己冒出来，
    /// 于是升级后用户会发现"我要的东西没在侧边栏上"。靠这个标记做**一次性**补入
    /// （见 <see cref="SettingsStore.EnsureNewSidebarModules"/>）。
    /// ⚠️ 有它才能保证「用户主动删掉的模块不会被下次启动又塞回来」。
    /// </summary>
    public int SidebarModulesRevision { get; set; }

    /// <summary>
    /// 导航栏里被用户**额外提到一级**的项（tag：页面 tag 或工具 Id）。
    ///
    /// <para>
    /// ⚠️ 与 <see cref="NavSecondLevel"/> 一起只存「与默认不同」的那部分，默认状态下两个都是空数组
    /// —— 这样以后往工具清单里加新工具，老用户升级后仍然按默认位置看到它，不会被一份旧快照挡住。
    /// 判定与读写全在 <c>Data/NavLayout.cs</c>，别在别处另算一套。
    /// </para>
    /// </summary>
    public string[] NavTopLevel { get; set; } = Array.Empty<string>();

    /// <summary>导航栏里被用户**收进二级分组**的项（目前是教室喊话 / 查阅单词 / 文档库）。</summary>
    public string[] NavSecondLevel { get; set; } = Array.Empty<string>();

}
