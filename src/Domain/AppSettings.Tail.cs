using System.Collections.Generic;

namespace ClassSoftwareHub.Desktop.Services;

public sealed partial class AppSettings
{
    // ── 查阅单词（自上游 dv1.2.0-insider1.8 移植）────────────

    /// <summary>
    /// 词源优先级：<c>offline-first</c>（默认）/ <c>online-first</c> / <c>offline-only</c> / <c>online-only</c>。
    /// 见 <c>Core.Dictionary.DictSourceModes</c>；老存档或手改坏的值由它归一。
    /// </summary>
    public string DictionarySource { get; set; } = Core.Dictionary.DictSourceModes.OfflineFirst;

    /// <summary>查词历史（最近在前，最多十条）。由查阅页自己裁剪，存档里不夹长度。</summary>
    public System.Collections.Generic.List<string> DictionaryHistory { get; set; } = new();

    // ── 快捷应用（自上游 dv1.2.3-insider1.1 移植）────────────

    /// <summary>
    /// 侧边栏「快捷应用」栏里的程序。
    /// <para>
    /// 每条可以是文件路径，也可以是 <c>shell:AppsFolder\&lt;AUMID&gt;</c>（商店应用）——
    /// 两种都由 <see cref="PinnedAppLauncher"/> 启动，⛔ 别在这里做路径合法性校验：
    /// 用户可能先加了一项、过几天才装上那个程序。
    /// </para>
    /// </summary>
    public System.Collections.Generic.List<PinnedApp> PinnedApps { get; set; } = new();

    /// <summary>快捷应用的全局快捷键表：<c>PinnedApp.Id</c> → 组合键字符串（如 <c>Ctrl+Alt+5</c>）。</summary>
    public System.Collections.Generic.Dictionary<string, string> SidebarAppHotkeys { get; set; } = new();

    /// <summary>
    /// 资源管理器右键菜单开关（自上游 dv1.2.3-insider1.1 移植）。
    /// <para>
    /// 默认<b>关</b>：注册表项一旦写进去，用户在任何文件上右键都会看到多出来的一行，
    /// 这属于「没问过我就在系统里加东西」—— 要用户自己在设置里打开。
    /// </para>
    /// </summary>
    public bool ShellMenuEnabled { get; set; }

    // ── 全局快捷键（自上游 dv1.2.3-insider1.2 移植）────────────

    /// <summary>全局快捷键总开关。默认关：不经用户同意不占系统级组合键。</summary>
    public bool HotkeysEnabled { get; set; }

    public string HotkeyShow { get; set; } = "Ctrl+Alt+1";

    public string HotkeyAnnounce { get; set; } = "Ctrl+Alt+2";

    public string HotkeyTimer { get; set; } = "Ctrl+Alt+3";

    public string HotkeyPptTouch { get; set; } = "Ctrl+Alt+0";

    public string HotkeyFileSearch { get; set; } = "Ctrl+Alt+4";

    // ── Markdown 写作（自上游 dv1.2.4 移植）────────────

    /// <summary>Markdown 编辑区字体族（照上游 <c>MarkdownEditorFont</c> 口径）。默认跟全站内嵌字体。</summary>
    public string MarkdownEditorFontFamily { get; set; } = "HarmonyOS Sans SC";

    /// <summary>Markdown 编辑区字号（像素，与预览正文同一把尺）。照上游 8 档之一。</summary>
    public double MarkdownEditorFontSize { get; set; } = 15;
}
