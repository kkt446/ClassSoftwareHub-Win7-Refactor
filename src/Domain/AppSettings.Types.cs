// 从 AppSettings.cs 拆出的关联存档类型（PinnedApp / AnnounceDevice / TopmostGuardModes）。
namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 侧边栏「快捷应用」里的一条（自上游 dv1.2.3-insider1.1 移植）。
/// <para>
/// <c>Id</c> 是稳定标识：快捷键绑定、移除、按项查找全都按它认。
/// 老存档里没有这个字段，<see cref="PinnedAppLauncher.EnsureIds"/> 会在首次读取时补一个。
/// </para>
/// </summary>
public sealed class PinnedApp
{
    public string Id { get; set; } = "";

    /// <summary>显示名。空则退回文件名（见 <see cref="PinnedAppLauncher.DisplayName"/>）。</summary>
    public string Name { get; set; } = "";

    /// <summary>程序路径，或 <c>shell:AppsFolder\&lt;AUMID&gt;</c> 形式的商店应用标识。</summary>
    public string Path { get; set; } = "";

    /// <summary>启动参数（可空）。</summary>
    public string Arguments { get; set; } = "";
}

/// <summary>教室喊话发送端的已配对设备（一台电脑一个码）。</summary>
public sealed class AnnounceDevice
{
    /// <summary>目标机的 6 位配对码。</summary>
    public string Id { get; set; } = "";

    /// <summary>目标机轮询时上报的机器名（如"教室机-01"），纯展示，可空。</summary>
    public string Name { get; set; } = "";

    /// <summary>是否勾选为本次发送目标（勾选状态也持久化 —— "下次打开勾一下就行"再进一步：连勾都记着）。</summary>
    public bool Selected { get; set; }
}

/// <summary>置顶守卫的四档（2026-12-06）。存字符串不存枚举序号 —— 序号一变老配置就错位。</summary>
public static class TopmostGuardModes
{
    public const string Off = "off";
    public const string ZOrder = "zorder";
    public const string Foreground = "foreground";
    public const string Timer = "timer";

    public static string Normalize(string? value) => value switch
    {
        ZOrder => ZOrder,
        Foreground => Foreground,
        Timer => Timer,
        _ => Off,
    };
}
