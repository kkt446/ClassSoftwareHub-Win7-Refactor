using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using ClassSoftwareHub.Desktop.Core;
using Microsoft.Win32;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// LeftoverResolver 的**禁碰名单**：路径/注册表键/注册表值的保护边界、系统关键位置和强制排除项。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public static partial class LeftoverResolver
{
    // ══════════════════════════════════════════════════════════════════════════
    //  ② 禁碰名单
    // ══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// 这些位置**永不**进列表。
    /// ⛔⛔ 这是硬编码常量，不是配置项 —— 不读文件、不联网、界面上也没有开关。
    ///    清理器（<see cref="LeftoverCleaner"/>）动手前还会再判一次，两道闸。
    /// </summary>
    private static bool IsForbidden(FootprintNode node)
    {
        if (node.Kind == FootprintKind.Path) return IsForbiddenPath(node.Path);
        if (node.Kind == FootprintKind.RegistryKey) return IsForbiddenRegistryKey(node.Probe, node.Path);
        return IsForbiddenRegistryValue(node);
    }

    /// <summary>
    /// ⛔⛔ <b>第二道闸</b>：给 <see cref="LeftoverCleaner"/> 动手前再判一次用的。
    /// 界面上勾了什么不算数 —— 真正要删之前必须再过一遍这份禁碰名单。
    /// </summary>
    public static bool IsForbiddenPathPublic(string path) => IsForbiddenPath(path);

    /// <summary>
    /// ⛔⛔ 第二道闸（注册表版）。
    /// ⚠️ <b>必须区分"删整条键"和"删某个值"</b>：<c>HKCU\...\CurrentVersion\Run</c> 这条**键**
    ///    在禁碰名单里（它是系统固定结构，谁都不能删），但删它底下的**某一个值**
    ///    恰恰是最典型的残留清理。若不分类别一律按键判，自启项清理会被
    ///    误判成"受保护的注册表位置"直接跳过。
    /// </summary>
    public static bool IsForbiddenRegistryPublic(string probe, string path, string valueName)
        => IsForbidden(new FootprintNode(FootprintKind.RegistryValue, probe, path, path, valueName));

    /// <summary>同上，只是给"删整条键"用的（值名传空）。</summary>
    public static bool IsForbiddenKeyPublic(string probe, string path)
        => IsForbidden(new FootprintNode(FootprintKind.RegistryKey, probe, path, path, ""));

    private static bool IsForbiddenPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;

        string full;
        try { full = Path.GetFullPath(path); }
        catch { return true; }

        // ① 整个 Windows 目录之下（含 System32 / WinSxS / Fonts / 驱动库…）
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (windows.Length > 0 && IsInsideOrEqual(full, windows)) return true;

        // ② 逐个禁碰前缀
        foreach (var prefix in ForbiddenPathPrefixes)
            if (prefix.Length > 0 && IsInsideOrEqual(full, prefix)) return true;

        // ②.5 盘根 / 用户目录本体 / 用户目录的祖先：
        //     只要这些路径被当成「安装目录」，整盘或整个 profile 都会被当成强证据残留。
        var trimmed = full.TrimEnd('\\');
        if (Path.GetPathRoot(full)?.TrimEnd('\\').Equals(trimmed, StringComparison.OrdinalIgnoreCase) == true)
            return true;

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 0)
        {
            if (string.Equals(trimmed, profile.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return true;
            // full 是 profile 的祖先（C:\、C:\Users）同样禁止
            if (IsInsideOrEqual(profile, full)) return true;
        }

        // ②.6 AppData 三个本体目录（Local / Roaming / LocalLow）：
        //     卸载登记若把它们写成安装目录，其下整片目录都会被当成强证据残留。
        //     ⚠️ 只做「精确等于」匹配，不使用前缀 —— 否则会把本体之下所有残留扫描
        //        一并挡死（与 ② 故意不列 %USERPROFILE%\AppData 同理）。
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localLow = localAppData.Length > 0
            ? Path.Combine(Path.GetDirectoryName(localAppData) ?? "", "LocalLow")
            : "";
        if (localAppData.Length > 0 &&
            string.Equals(trimmed, localAppData.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return true;
        if (roamingAppData.Length > 0 &&
            string.Equals(trimmed, roamingAppData.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return true;
        if (localLow.Length > 0 &&
            string.Equals(trimmed, localLow.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return true;

        // ③ 叶子名命中禁碰名单（不管它在哪）
        var leaf = Path.GetFileName(full.TrimEnd('\\'));
        if (leaf.Length == 0) return true;
        if (ForbiddenLeafNames.Contains(leaf)) return true;

        // ④ 一切以点开头、且不是已知软件痕迹的（.ssh / .gnupg / .gitconfig 这类）
        //    ⚠️ 这条是有意保守：真正的软件残留目录极少以点开头，而点开头的目录里
        //       藏着密钥和凭据的概率不低 —— 宁可漏。
        if (leaf.StartsWith('.')) return true;

        return false;
    }

    /// <summary>
    /// 注册表项的禁碰判定。⚠️ 分两类体检点，规则不一样：
    ///
    ///   · **泛扫容器**（<c>HK* \SOFTWARE</c> 三个、<c>HK*\SOFTWARE\Classes</c> 两个）：
    ///     它们的子键里混着一整片系统区域，所以要连"整片禁碰前缀"一起判。
    ///   · **专门体检点**（卸载登记 / 路径登记 / 程序关联 / 文件关联 / 开自启 / 共享组件）：
    ///     父键是系统固定的，**父键本身绝不动**，我们只看它底下那一级 ——
    ///     所以这里⛔ 不能套前缀规则，否则「路径登记」那一整类会被
    ///     <c>HKCU\SOFTWARE\Microsoft</c> 这个前缀全部挡掉（这正是它的父键）。
    /// </summary>
    private static bool IsForbiddenRegistryKey(string probe, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;

        var i = path.LastIndexOf('\\');
        var leaf = i >= 0 ? path[(i + 1)..] : path;
        if (ForbiddenRegistryLeafNames.Contains(leaf)) return true;

        if (!GenericSoftwareKeyProbes.Contains(probe)) return false;

        foreach (var prefix in ForbiddenRegistryPrefixes)
            if (path.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }

    /// <summary>「泛扫容器」类体检点的标签（这几个的判定要走整片前缀规则）。</summary>
    private static readonly HashSet<string> GenericSoftwareKeyProbes = new(StringComparer.Ordinal)
    {
        "用户软件键", "机器软件键", "机器软件键(32位)",
        "文件夹联(机器)", "文件夹联(当前用户)",
    };

    /// <summary>
    /// 注册表里的"整片禁碰区"。⛔ 硬编码常量，不可配置。
    /// ⚠️ 只对<see cref="GenericSoftwareKeyProbes"/>生效 —— 原因见上面那段。
    /// </summary>
    private static readonly string[] ForbiddenRegistryPrefixes =
    {
        @"HKCU\SOFTWARE\Microsoft",
        @"HKLM\SOFTWARE\Microsoft",
        @"HKLM\SOFTWARE\WOW6432Node\Microsoft",
        @"HKCU\SOFTWARE\Policies",
        @"HKLM\SOFTWARE\Policies",
        @"HKLM\SOFTWARE\WOW6432Node\Policies",
        @"HKCU\SOFTWARE\Classes\CLSID",
        @"HKLM\SOFTWARE\Classes\CLSID",
        @"HKLM\SOFTWARE\WOW6432Node\Classes\CLSID",
    };

    private static bool IsForbiddenRegistryValue(FootprintNode node)
    {
        // 自启项里有一批"系统自己在用"的值名，⛔ 一个都不许动
        if (node.Probe.StartsWith("开机自启", StringComparison.Ordinal) ||
            node.Probe.StartsWith("一次性自启", StringComparison.Ordinal))
        {
            return ForbiddenRunValueNames.Contains(node.ValueName)
                || node.ValueName.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase);
        }

        // 共享组件登记：值名就是 DLL 的完整路径。指向系统目录的一律不动
        //（删掉会造成"系统 DLL 少了一个引用"的假象，InstallShield 那套会据此误删真文件）。
        if (node.Probe.StartsWith("共享组件", StringComparison.Ordinal))
        {
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (windows.Length > 0 && node.ValueName.Length > 0
                && IsInsideOrEqual(node.ValueName, windows))
                return true;
        }

        return false;
    }

    private static string[] ForbiddenPathPrefixes => _forbiddenPathPrefixes ??= BuildForbiddenPathPrefixes();

    private static string[]? _forbiddenPathPrefixes;

    private static string[] BuildForbiddenPathPrefixes()
    {
        var la = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var ra = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var up = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var list = new List<string>
        {
            // 程序目录里的"公共设施"
            Path.Combine(pf, "Common Files"),
            Path.Combine(pf, "WindowsApps"),
            Path.Combine(pf, "Windows Defender"),
            Path.Combine(pf, "Windows Defender Advanced Threat Protection"),
            Path.Combine(pf, "Windows NT"),
            Path.Combine(pf, "WindowsPowerShell"),
            Path.Combine(pf, "Windows Mail"),
            Path.Combine(pf, "Windows Media Player"),
            Path.Combine(pf, "Windows Multimedia Platform"),
            Path.Combine(pf, "Windows Photo Viewer"),
            Path.Combine(pf, "Windows Portable Devices"),
            Path.Combine(pf, "Windows Sidebar"),
            Path.Combine(pf, "Windows System Assessment Tool"),
            Path.Combine(pf, "Internet Explorer"),
            Path.Combine(pf, "ModifiableWindowsApps"),
            Path.Combine(pf, "Reference Assemblies"),
            Path.Combine(pf, "MSBuild"),
            Path.Combine(pf, "dotnet"),
            Path.Combine(pf, "Microsoft"),

            // 公共数据
            Path.Combine(pd, "Microsoft"),
            Path.Combine(pd, "Package Cache"),
            Path.Combine(pd, "Packages"),
            Path.Combine(pd, "Windows"),
            Path.Combine(pd, "Windows Defender"),
            Path.Combine(pd, "Desktop") ,

            // 用户数据（Local）
            Path.Combine(la, "Microsoft"),
            Path.Combine(la, "Packages"),
            Path.Combine(la, "Temp"),
            Path.Combine(la, "ClassSoftwareHub"),   // ⛔⛔ 本程序自己 —— 清到这儿就是把缓存/日志/隔离区全删了
            Path.Combine(la, "ConnectedDevicesPlatform"),
            Path.Combine(la, "CrashDumps"),
            Path.Combine(la, "D3DSCache"),
            Path.Combine(la, "GroupPolicy"),
            Path.Combine(la, "History"),
            Path.Combine(la, "INetCache"),
            Path.Combine(la, "INetCookies"),
            Path.Combine(la, "PlaceholderTileLogoFolder"),
            Path.Combine(la, "Publishers"),
            Path.Combine(la, "VirtualStore"),
            Path.Combine(la, "ElevatedDiagnostics"),
            Path.Combine(la, "Programs", "Common"),

            // 用户数据（Roaming）
            // ⛔⛔ 这里**故意不列** `%APPDATA%\Microsoft`：开始菜单的快捷方式目录就在它下面
            //     （`%APPDATA%\Microsoft\Windows\Start Menu\Programs`），列进去会把整个开始菜单
            //     体检点一并挡死 —— 而"开始菜单里留下的空文件夹"恰恰是最典型的残留之一。
            //     它真正的保护由**叶子名规则**提供（`%APPDATA%` 探测出的直接子项叫 `Microsoft`，
            //     命中禁碰叶子名，一样进不来）。
            Path.Combine(ra, "ClassSoftwareHub"),

            // 用户目录下的"当然是用户的东西"
            // ⛔⛔ 这里**故意不列** `%USERPROFILE%\AppData`：那是个"整片挡死"的前缀，
            //     而 `%LOCALAPPDATA%` / `%APPDATA%` / `%LOCALAPPDATA%\Programs` 全都长在它下面
            //     —— 列进去的话整个残留扫描会一条都扫不出来。
            //     AppData 自己那一层的保护同样由**叶子名规则**给（探测出的子项就叫 `AppData`，
            //     在禁碰叶子名里）。底下具体哪些系统目录要挡，由上面那批精确前缀负责。
            Path.Combine(up, "Desktop"),
            Path.Combine(up, "Documents"),
            Path.Combine(up, "Downloads"),
            Path.Combine(up, "Music"),
            Path.Combine(up, "Pictures"),
            Path.Combine(up, "Videos"),
            Path.Combine(up, "Favorites"),
            Path.Combine(up, "Links"),
            Path.Combine(up, "Contacts"),
            Path.Combine(up, "Saved Games"),
            Path.Combine(up, "Searches"),
            Path.Combine(up, "3D Objects"),
            Path.Combine(up, "OneDrive"),
            Path.Combine(up, "OneDrive - Personal"),
        };

        return list.Where(p => p.Length > 3).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static HashSet<string>? _forbiddenLeafNames;

    private static HashSet<string> ForbiddenLeafNames => _forbiddenLeafNames ??= new HashSet<string>(
        StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "Microsoft", "Common Files", "WindowsApps", "WinSxS",
        "System32", "SysWOW64", "System", "Assembly", "Fonts", "Inf",
        "AppData", "Local", "Roaming", "LocalLow",
        "ProgramData", "Users", "Program Files", "Program Files (x86)",
        "ClassSoftwareHub", "Package Cache", "Packages", "Temp", "Tmp",
        "desktop.ini", "ntuser.dat", "ntuser.ini", "NTUSER.DAT.LOG1", "NTUSER.DAT.LOG2",
        "bootmgr", "BOOTNXT", "pagefile.sys", "swapfile.sys", "hiberfil.sys", "DumpStack.log.tmp",
        "$Recycle.Bin", "System Volume Information", "Recovery", "PerfLogs",
        "config.msi", "$PatchCache$", "$WinREAgent", "$SysReset", "Intel", "AMD", "NVIDIA",
        "Realtek", "Common", "InstallShield", "Windows Kits", "Application Verifier",
    };

    private static HashSet<string>? _forbiddenRegistryLeafNames;

    /// <summary>
    /// 注册表里这些**直接子键**永不进列表。
    /// ⚠️ 它们多半挂在 <c>HKLM\SOFTWARE\Classes</c> 底下，而那个位置本身是允许扫的
    ///    （软件自己的 ProgID 就在那儿），所以要单独列一份子键黑名单。
    /// </summary>
    private static HashSet<string> ForbiddenRegistryLeafNames => _forbiddenRegistryLeafNames ??= new HashSet<string>(
        StringComparer.OrdinalIgnoreCase)
    {
        "CLSID", "AppID", "Interface", "TypeLib", "Wow6432Node", "Local Settings",
        "Installer", "Component Categories", "Extensions", "MIME", "PackagedCom",
        "ActivatableClasses", "Media Type", "VirtualStore", "Licenses", "CLSID\\{00000000-0000-0000-0000-000000000000}",
        "Microsoft", "Policies", "Windows", "Windows NT", "Classes", "RegisteredApplications",
        "OEM", "Setup", "SystemCertificates", "Cryptography", "ProtectedStorage",
        "CurrentVersion", "Explorer", "Run", "RunOnce", "App Paths", "Uninstall",
        "SharedDLLs", "FileExts", "Applications", "StartupApproved", "Shell Extensions",
        "*", ".exe", ".dll", ".com", ".bat", ".cmd", ".ps1",
    };

    /// <summary>自启项里"系统自己在用"的值名 —— 一个都不许删。</summary>
    private static HashSet<string>? _forbiddenRunValueNames;

    private static HashSet<string> ForbiddenRunValueNames => _forbiddenRunValueNames ??= new HashSet<string>(
        StringComparer.OrdinalIgnoreCase)
    {
        "SecurityHealth", "SecurityHealthSystray", "ctfmon", "OneDrive",
        "OneDriveSetup", "MicrosoftEdgeAutoLaunch", "WindowsDefender",
        "RTHDVCPL", "RtHDVBg", "IAStorIcon", "igfxTray", "Persistence",
        "Steam Client Bootstrapper", "RtkAudUService64_BG",
    };
}
