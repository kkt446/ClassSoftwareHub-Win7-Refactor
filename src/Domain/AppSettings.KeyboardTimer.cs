using System;
using System.Collections.Generic;

namespace ClassSoftwareHub.Desktop.Services;

public sealed partial class AppSettings
{
    // ── 虚拟键盘（实验性功能）──────────
    // ⚠️ 总开关默认**关**：它要装全局触摸钩子、跑 UIA 探测，属于"用户明确想要才开"的功能，
    //    不能替所有人默认打开。关着的时候整套东西一行系统 API 都不会碰。

    /// <summary>启用虚拟键盘（会装触摸监听 + 落点判定）。</summary>
    public bool VirtualKeyboardEnabled { get; set; }

    /// <summary>
    /// 接管系统触摸键盘：写 <c>HKCU\...\TabletTip\1.7\EnableDesktopModeAutoInvoke = 0</c>，
    /// 让系统那个别在桌面模式下自动弹。
    /// ⛔ **默认关** —— 它是这套功能里**唯一会动注册表**的地方，得用户显式同意；
    ///    开启前会自动备份原值，关掉功能或取消勾选时原样还原。
    /// </summary>
    public bool VirtualKeyboardCaptureSystem { get; set; }

    /// <summary>布局模式：<c>full</c>（完整，**默认**）/ <c>compact</c>（精简）。见 <c>Data.KeyboardLayouts</c>。</summary>
    public string VirtualKeyboardMode { get; set; } = "full";

    /// <summary>当前层：letters / symbols / numpad。</summary>
    public string VirtualKeyboardLayer { get; set; } = "letters";

    /// <summary>键帽缩放（0.7 ~ 1.6），连续可调。</summary>
    public double VirtualKeyboardScale { get; set; } = 1.0;

    /// <summary>键盘宽度占工作区的比例（0.35 ~ 1.0）。</summary>
    public double VirtualKeyboardWidthRatio { get; set; } = 1.0;
    /// <summary>
    /// 虚拟键盘面板的透明度：1 = 不透明，越小越透（0.2 起，再低就看不清键帽了）。
    /// 只有面板底色跟着变，键帽保持系统实色 —— 整块都透会把字糊掉。
    /// </summary>
    public double VirtualKeyboardOpacity { get; set; } = 0.75;

    /// <summary>键帽文字缩放（0.8 ~ 1.3）。</summary>
    public double VirtualKeyboardFontScale { get; set; } = 1.0;

    /// <summary>键盘底色：<c>system</c>（跟随系统）/ <c>light</c> / <c>dark</c>。颜色本体一律走主题画刷。</summary>
    public string VirtualKeyboardTheme { get; set; } = "system";

    /// <summary>排列方式：true = 自由悬浮（位置记在下面两个），false = 贴屏幕底边。</summary>
    public bool VirtualKeyboardFloating { get; set; }

    /// <summary>悬浮时的窗口左上角（物理像素）；负值 = 还没摆过，按贴底算。</summary>
    public double VirtualKeyboardFloatX { get; set; } = -1;
    public double VirtualKeyboardFloatY { get; set; } = -1;

    /// <summary>截图后自动存一份原图（默认开）。目录见 ShotSaveDir，空 = 桌面。</summary>
    public bool ShotAutoSave { get; set; } = true;
    /// <summary>截图自动保存目录；空 = 系统桌面。</summary>
    public string ShotSaveDir { get; set; } = "";

    /// <summary>更新通道：stable（正式版）| insider（预览版）。默认值跟着构建走（见 ShellConfig.DefaultUpdateChannel）。</summary>
    public string UpdateChannel { get; set; } = Core.ShellConfig.DefaultUpdateChannel;

    /// <summary>用户是否在设置页亲手选过通道（没选过就按构建默认，选过就完全听用户的）。</summary>
    public bool UpdateChannelSetByUser { get; set; }

    /// <summary>上次检查更新的时间（Unix 秒；0 = 没检查过）。</summary>
    public long LastUpdateCheck { get; set; }

    /// <summary>跳过/忽略的版本（不再提示这个版本）。</summary>
    public string SkipUpdateVersion { get; set; } = "";

    /// <summary>自动检查更新（启动时静默查一次，默认开）。</summary>
    public bool AutoCheckUpdate { get; set; } = true;

    /// <summary>
    /// 发现更新后在后台静默下载，不再弹询问窗（自上游 1.2.4 移植）。
    /// 下载仍然走「任务进行」页，可随时取消；下完是否自动装由 <see cref="UpdateInstallMode"/> 决定。
    /// </summary>
    public bool AutoDownloadUpdate { get; set; } = true;

    /// <summary>
    /// 下载完成后的安装时机，取值见 <see cref="Updating.UpdateInstallModes"/>（自上游 1.2.4 移植）。
    /// 默认下次启动时安装：装的时候不显示窗口，也不打断正在做的事。
    /// </summary>
    public string UpdateInstallMode { get; set; } = Updating.UpdateInstallModes.OnNextLaunch;

    /// <summary>软件下载页的卡片视图：tile（磁贴，3 列带简介）| grid（网格，5 列紧凑）。</summary>
    public string AppCardView { get; set; } = "tile";
    public bool WebTransparent { get; set; } = true;
    public int WindowWidth { get; set; } = 1280;
    public int WindowHeight { get; set; } = 820;

    /// <summary>
    /// 上次退出时窗口左上角的位置（屏幕坐标）。<c>int.MinValue</c> = 没记过。
    /// （自上游 1.2.0 移植：记住窗口位置与大小，换台机器/换分辨率要按屏幕夹一趟。）
    /// </summary>
    public int WindowLeft { get; set; } = int.MinValue;
    public int WindowTop { get; set; } = int.MinValue;

    /// <summary>上次退出时是不是最大化（下次启动照旧最大化）。</summary>
    public bool WindowMaximized { get; set; }

    /// <summary>
    /// 记住上次窗口大小/位置（默认开）。关掉就每次启动都直接最大化，不还原窗口态。
    /// </summary>
    public bool RememberWindowBounds { get; set; } = true;

    public double WebZoom { get; set; } = 1.0;
    public string LastUrl { get; set; } = "";

    /// <summary>站点上报的顶栏底色（#RRGGBB），用于纯色兜底时的对齐。</summary>
    public string TitleBarTint { get; set; } = "";

    /// <summary>
    /// true = 把网页上报的标题栏拖动区注册成原生 caption 区域（手感更跟手，但拖动不经过桥接消息）；
    /// false = 按规格书走「网页判断 → 桥接消息 → 原生拖动」。
    /// </summary>
    public bool NativeCaptionRegions { get; set; } = false;

    /// <summary>
    /// 本地安装包保留数量（1~10，默认 3）：启动时自动清理 <c>updates</c> 目录，
    /// 按修改时间从新到旧留 N 个、其余删掉。留着的包给「装回旧版本」用 —— 本地有就不再下载。
    /// 使用处会自行夹取（见 InstallerCleanup.Clean），存档里不夹是为了老档里出现怪值时也不至于越界。
    /// </summary>
    public int InstallerKeepCount { get; set; } = 3;

    /// <summary>
    /// 后台下载完成的更新安装包绝对路径（空 = 没有）。下载校验通过就记下，
    /// 通知里的「稍后安装」和首页横幅都认它；装好新版本启动后由首页自检清掉。
    /// </summary>
    public string UpdatePendingPath { get; set; } = "";

    /// <summary>后台下载完成的版本号（配 UpdatePendingPath，仅供展示）。</summary>
    public string UpdatePendingTag { get; set; } = "";

    /// <summary>
    /// 待装包下载时记下的校验值。⛔ 安装前必须据此**重新核验**：
    /// 下载那一刻校验通过，不代表几天后这个文件还是同一个 —— 它可能被磁盘错误写坏、
    /// 被同名文件覆盖、被人替换。执行安装包是整条链路里破坏性最大的一步，不能只看文件存在。
    /// </summary>
    public string UpdatePendingMd5 { get; set; } = "";
    public string UpdatePendingSha256 { get; set; } = "";

    // ── 更新日志「已看过」版本 / WebView2 缺失选择（自上游 dv1.2.5-insider1.1 移植，2026-12-19）──

    /// <summary>
    /// 上次弹过更新日志窗时的版本号。启动时版本变了且向导未在待完成状态 → 弹更新日志并写回。
    /// </summary>
    public string LastChangelogVersion { get; set; } = "";

    /// <summary>
    /// 缺 WebView2 时的选择（记忆「不再提示」）；空 = 还没选过。
    /// </summary>
    public string WebView2MissingChoice { get; set; } = "";

    /// <summary>
    /// 素材缓存保留数量（1~10，默认 3）：启动时自动清理 <c>cache</c> 下「按版本分的子目录」，
    /// 按目录名里的时间从新到旧留 N 个、其余删掉。**当前正在用的那个版本目录永不删**。
    /// 使用处会自行夹取（见 CacheHome.Clean），存档里不夹是为了老档出现怪值时不至于越界。
    /// </summary>
    public int CacheKeepCount { get; set; } = 3;

    /// <summary>
    /// 日志保留天数（默认 7；<c>0</c> = 永不删除）：启动时自动清理 <c>logs</c> 下
    /// 「启动时间早于 今天-N 天」的会话目录。**当前正在运行的那个会话目录永不删**。
    /// 会话化日志见 <see cref="LogHome"/>：一次启动一个目录，所以"过期"就是整目录一起收。
    /// </summary>
    public int LogKeepDays { get; set; } = 7;

    /// <summary>GitHub 下载取用路径：auto（自动）/ selfhosted（自建加速服务）/ github（GitHub 源）。
    /// 默认 auto，与上游设置页「GitHub 应用更新加速源」一致。由设置页选择；
    /// <see cref="Services.GithubRoute"/> 据此把软件下载链接翻译成实际要抓的链接。</summary>
    public string GithubDownloadRoute { get; set; } = "auto";

    /// <summary>
    /// 下载**存到哪个文件夹**（自上游 insider1.8 移植）。
    ///
    /// <para>
    /// 空串 = 跟着系统「下载」文件夹走（<see cref="Services.DownloadService.DefaultDir"/>，用户改过系统
    /// 下载位置也照样生效）。填了就用这个目录。
    /// </para>
    /// <para>
    /// ⚠️ 与上面 <see cref="GithubDownloadRoute"/> 是两回事：那条决定「从哪儿取」，这条决定「放哪儿」。
    /// 也不影响应用自身的更新包 —— 更新包必须留在已知位置，装完才好收拾。
    /// </para>
    /// </summary>
    public string DownloadFolder { get; set; } = "";

    /// <summary>
    /// 「安装或解压完成后自动删除安装包或压缩包」（自上游 1.2.0 移植，默认关）。
    /// ⚠️ 默认关：删掉的是用户刚下到硬盘上的那个文件，不能替人做主。
    /// </summary>
    public bool AutoDeletePackage { get; set; }

    /// <summary>
    /// 「解压完成后自动打开所在文件夹」（自上游 1.2.0 移植，默认开）：
    /// 解压这个动作的目的就是去拿里面的东西，解完直接把产物目录摆到眼前最省事。
    /// </summary>
    public bool AutoOpenExtractFolder { get; set; } = true;

    /// <summary>
    /// 课堂计时器到点的自定义铃声（完整路径；空 = 用内嵌的默认铃声）。
    /// ⚠️ 只存路径不存副本：这是本地工具，用户自己挑的文件放在他自己知道的地方；
    ///    哪天文件没了由 <c>TimerAlarm.ResolvePath</c> 退回默认，不会静默哑掉。
    /// </summary>
    public string TimerAlarmPath { get; set; } = "";

    /// <summary>
    /// 全屏倒计时 / 全屏秒表的背景是否沿用「全屏时钟」那套外观（背景图、蒙版、底色、字色）。
    /// 开着的场合，投影出来的计时盘跟教室那块全屏时钟长一样，不会一边一个画风。
    /// </summary>
    public bool TimerUseClockBackground { get; set; }

}
