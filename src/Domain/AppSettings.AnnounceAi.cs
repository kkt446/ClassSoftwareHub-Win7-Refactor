using System;
using System.Collections.Generic;

namespace ClassSoftwareHub.Desktop.Services;

public sealed partial class AppSettings
{
    // ── 教室喊话（自建 Worker 中继，设计稿 docs/教室喊话功能设计.md）──
    // ⚠️ 总开关默认**关**：它要后台轮询外网接口，属于"用户明确想要才开"的功能，
    //    不能替所有人默认打开；关着的时候一行网络请求都不会发。

    /// <summary>启用教室喊话（后台轮询 + 全屏弹窗）。</summary>
    public bool AnnounceEnabled { get; set; }

    /// <summary>
    /// 兼容字段（历史遗留）：本机配对码现由设备指纹确定性导出（<see cref="AnnounceService.MyPairCode"/>），不再落盘。
    /// </summary>
    public string AnnouncePairCode { get; set; } = "";

    /// <summary>轮询间隔秒数（10~120，默认 30；实际每次带 ±20% 抖动）。</summary>
    public int AnnounceIntervalSec { get; set; } = 30;

    /// <summary>安静模式：只展示不出声（提示音、朗读全免）。</summary>
    public bool AnnounceQuietMode { get; set; }

    /// <summary>朗读正文（非安静模式下生效；关了就只有一声提示音）。</summary>
    public bool AnnounceSpeakText { get; set; } = true;

    /// <summary>
    /// 已配对设备（互填配对码即配对，名单与勾选状态本地持久化）：{"id":"对方 6 位配对码","name":"对方机器名"}。
    /// 空 = 尚未添加 —— 发送须先在喊话页勾选目标设备（一码一机，无广播语义）。
    /// </summary>
    public List<AnnounceDevice> AnnounceDevices { get; set; } = new();

    /// <summary>
    /// 打开教室喊话页时默认展开哪一栏：<c>receive</c> | <c>send</c>
    /// （有些用户主要是发，不该每次都先看到接收）。认不出的值按接收处理。
    /// </summary>
    public string AnnounceDefaultView { get; set; } = "receive";

    /// <summary>
    /// 本机标识：例如「高28班」「三楼办公室」。
    /// 随局域网心跳广播出去，发送端的设备列表直接显示它 —— 老师一眼知道这台机是哪里的。
    /// 空 = 显示机器名。
    /// </summary>
    public string AnnounceLabel { get; set; } = "";

    /// <summary>局域网接收开关（默认关：开了会占用 UDP/TCP 两个端口并接受同网段的喊话）。</summary>
    public bool AnnounceLanEnabled { get; set; }

    /// <summary>发送端「已保存的电脑」（手动填过的配对码，勾选即发）。</summary>
    public List<AnnounceSavedPeer> AnnounceSavedPeers { get; set; } = new();

    /// <summary>
    /// 接收端「谁保存了本机配对码」（对方保存时经局域网登记的）。
    /// ⚠️ 只是登记记录，不是白名单：删掉它不等于对方失去发送能力（见页面上的说明）。
    /// </summary>
    public List<AnnounceBinder> AnnounceBinders { get; set; } = new();

    /// <summary>删除登记时对方不在线、还没通知到它的移除请求（等它下次出现再补发）。</summary>
    public List<PendingUnbind> AnnouncePendingUnbinds { get; set; } = new();

    /// <summary>
    /// 全屏喊话的出场方式：<c>typewriter</c> 打字机 / <c>slide</c> 按行交错划入 /
    /// <c>pop</c> 弹入 / <c>none</c> 不做动画（兜底，给不喜欢动画的人）。认不出的值按 none 处理。
    /// </summary>
    public string AnnounceAnimation { get; set; } = "typewriter";

    /// <summary>提示音路径；空 = 用内嵌的 announce-alert.wav。文件不存在时自动退回内嵌。</summary>
    public string AnnounceSoundPath { get; set; } = "";

    // ══ Hub AI / 学科工具 等新设置（自上游 1.2.0-insider1.3 移植）

    /// <summary>
    /// Hub AI **上次停留的那个会话 id**（空 = 新对话）。
    /// 对话到一半切到别的页面再回来时，页面一旦因任何原因被重建
    /// （缓存被顶掉 / 导航栈清理），内存里的会话与当前 id 全丢；把 id 落到存档，重建后能自动选回那一段。
    /// </summary>
    public string HubAiLastSessionId { get; set; } = "";
/// <summary>
    /// 学科工具窗上次停在哪个工具（<c>function-plot</c> / <c>equation</c> / <c>chemistry</c>）。
    /// 侧边栏那颗「学科」只传 null，窗口就按这个值恢复 —— 上次算化学，下次点开还是化学。
    /// 认不出的值由 <c>SubjectToolsWindow.Normalize</c> 兜回第一件，不用在这里校验。
    /// </summary>
    public string SubjectToolsLastTool { get; set; } = "function-plot";


    /// <summary>
    /// 侧边栏工具区**每行摆几个**（单列排下来太占地方，支持折行）：
    /// <c>1</c>（默认）= 单列竖着排；<c>3</c> = 每行三个、满了自动折行。
    /// ⚠️ 只对**贴左右两边**（竖条）生效 —— 贴上/下边是横条，本来就是横向排一排，这个值不参与。
    /// ⚠️ 只认 1 / 3，别的值一律当 1（见 <c>ToolSidebarWindow.Columns</c>）。
    /// </summary>
    public int SidebarColumns { get; set; } = 1;


    /// <summary>
    /// 侧边栏**收起**时那条小抓手离屏幕边缘留多少 dip。
    /// <c>0</c> = 紧贴屏幕边缘；默认 <c>6</c>（与 <c>ToolSidebarWindow.CollapsedGapDip</c> 的默认值一致）。
    ///
    /// ⚠️ 只在**收起态**生效 —— 展开态的面板跟屏幕边也有间距，但那是写死的 5 dip
    ///    （<c>ToolSidebarWindow.ExpandedGapDip</c>），不跟这一项走。
    /// ⚠️ 值会被夹到 0~24（见 <c>ToolSidebarWindow.CollapsedGapDip</c>）：存档里万一存了离谱的数，
    ///    边条会被推到屏幕中间去，那就不是"贴边"了。
    /// </summary>
    public int SidebarCollapsedGap { get; set; } = 6;


    /// <summary>
    /// 侧边栏展开面板的高度上限占工作区高度的几成（交用户自己拖）。
    /// 取值 <c>0.45</c>～<c>0.95</c>，默认 <c>0.75</c>。对应「侧边布局 → 展开面板高度」那根滑块。
    ///
    /// ⚠️ 它只是**封顶**，不是"给个固定高度"：面板仍按内容实测，模块少时该多矮就多矮
    ///    （见 <c>ToolSidebarWindow.ExpandedHeight</c> / <c>ApplyScrollLimit</c>）。
    /// ⚠️ 只在**单列**（「工具排列模式 → 紧凑模式」）生效；每行三个时行数天然少、不受这一项约束。
    /// ⚠️ 用的人自行夹取（<c>ToolSidebarWindow.SingleColumnMaxHeightRatio</c>），存档里出现怪值也不会撑爆屏幕。
    /// </summary>
    public double SidebarHeightRatio { get; set; } = 0.75;


    /// <summary>
    /// 展开面板的高度是否**跟随内容**（默认开）。
    /// · <c>true</c>（自适应）= 高度由里面模块的数量决定，<see cref="SidebarHeightRatio"/> 只当**上限**；
    ///   只有两个模块时面板就矮矮的，下面不留白。
    /// · <c>false</c>（锁定）= 高度固定为 <see cref="SidebarHeightRatio"/> × 工作区高度，
    ///   模块少时下面会留白。两者用「侧边布局 → 自适应高度」切换。
    /// ⚠️ 都只在单列（紧凑模式）下有意义；横条是固定厚度，不参与。
    /// </summary>
    public bool SidebarHeightAuto { get; set; } = true;


    /// <summary>
    /// 侧边栏「关机」按钮的关机方式：
    /// <list type="bullet">
    ///   <item><c>slide</c>（**默认**）= 手动关机：调系统的 <c>SlideToShutDown.exe</c>，弹出「下滑关机」界面，
    ///         下滑滑块才真正关机；不滑就一直停着，本身即确认步骤。</item>
    ///   <item><c>shutdown</c> = 直接关机：直接执行 <c>shutdown /s /f /t 0</c>，立即关闭计算机。</item>
    /// </list>
    /// ⚠️ 认不出的值一律当 <c>slide</c>（见 <c>TeachingActions</c> 的归一化）。
    /// </summary>
    public string ShutdownMode { get; set; } = "slide";


    /// <summary>
    /// Hub AI 的**总闸**。
    ///
    /// <para>
    /// 闸门关闭后的表现：
    /// <list type="bullet">
    ///   <item>软件下载页的**入口卡隐藏**（不占位、不留灰块）；</item>
    ///   <item>导航里的「Hub AI」**保留**，点进去给一张"去启用"的引导，而不是直接报错；</item>
    ///   <item>已经填过的配置全部保留。</item>
    /// </list>
    /// </para>
    /// <para>
    /// 默认 <c>true</c>：先让人看见有这么个东西，再用引导带他去配置。
    /// ⚠️ 模型服务商 / 模型名 / Base URL / 参数这些**不放这里**：密钥要单独走 DPAPI 加密存文件，
    /// 其余配置等二级设置页做的时候另开一组字段，⛔ 别把密钥塞进 settings.json。
    /// </para>
    /// </summary>
    public bool HubAiEnabled { get; set; } = true;


    /// <summary>
    /// 模型服务商预设 id（见 <c>AiProviders</c>）：deepseek / tongyi / zhipu / openai / local / custom。
    /// ⚠️ 只是"预设"不是"事实" —— 用户改过服务地址后，这里仍然记着当初选的预设，
    /// 界面按 <see cref="HubAiBaseUrl"/> 的实际值显示，别拿预设去覆盖用户填的地址。
    /// </summary>
    public string HubAiProvider { get; set; } = "deepseek";


    /// <summary>兼容 OpenAI 协议的服务根地址，例如 <c>https://api.deepseek.com/v1</c>。</summary>
    public string HubAiBaseUrl { get; set; } = "https://api.deepseek.com/v1";


    /// <summary>模型名。<see cref="HubAiProvider"/> 换了预设时由界面带出默认值，用户可改。</summary>
    public string HubAiModel { get; set; } = "deepseek-v4-flash";


    /// <summary>
    /// 是否开启思考模式。默认开 —— 主流思考模型现在都默认开，关掉反而要额外解释。
    /// ⚠️ 各家写法不同（<c>thinking.type</c> / <c>enable_thinking</c> / 仅 <c>reasoning_effort</c>），
    /// 由 <c>AiClient.ApplyThinking</c> 按服务商翻译，⛔ 别在这里存"最终发给服务商的字段"。
    /// </summary>
    public bool HubAiThinking { get; set; } = true;


    /// <summary>思考强度：<c>low</c> / <c>high</c> / <c>max</c>。服务商不支持时会被忽略。</summary>
    public string HubAiEffort { get; set; } = "high";


    /// <summary>
    /// 用户希望 AI 怎么称呼自己。空 = 未设置，AI 就用「你」。
    /// ⚠️ 只进 prompt，**不进日志**、不参与统计。
    /// </summary>
    public string UserDisplayName { get; set; } = "";


    /// <summary>
    /// 已配置的模型列表。同一个服务商可以配多条。
    /// ⚠️ 上面的 <c>HubAiProvider/HubAiBaseUrl/HubAiModel/HubAiThinking/HubAiEffort</c> 现在只是
    /// **当前那条的镜像**，供尚未改造的代码读取；真正的数据源是这里 + <see cref="HubAiActiveModelId"/>。
    /// </summary>
    public System.Collections.Generic.List<HubAi.AiModelEntry> HubAiModels { get; set; } = new();


    /// <summary>当前使用哪一条模型（对应 <see cref="HubAiModels"/> 里的 Id）。</summary>
    public string? HubAiActiveModelId { get; set; }


    /// <summary>Hub AI 左侧历史栏是否收起。</summary>
    public bool HubAiHistoryCollapsed { get; set; }


    /// <summary>
    /// Hub AI 是否允许联网检索（输入框上的「联网」开关）。
    /// ⚠️ 只有开启且工具总闸也开着时，搜索工具才会交给模型。
    /// </summary>
    public bool HubAiWebEnabled { get; set; }


    /// <summary>
    /// 是否启用 AI 工具包。
    ///
    /// <para>
    /// 工具包是**可选安装**：不装就不占空间，装了才有"查磁盘明细 / 检索软件库"这些能力。
    /// ⚠️ 开关关掉只是不把工具交给模型，**不删已下载的包** —— 用户可能只是想暂时不用，
    /// 下次打开不该再等一次下载。真要删走「移除」按钮。
    /// </para>
    /// </summary>
    public bool HubAiToolsEnabled { get; set; }

    /// <summary>Hub AI 助手模板（自上游 dv1.2.4 移植）：<c>default</c> / <c>course</c> / <c>solver</c> / <c>coder</c>。</summary>
    public string HubAiTemplate { get; set; } = "default";

}
