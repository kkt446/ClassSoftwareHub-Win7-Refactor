using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using ClassSoftwareHub.Desktop.Core;
using Microsoft.Win32;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 一条残留的「归属证据强度」。
///
/// 为什么要有这个：卸载前后求差集，只能说明"这条是这次卸载过程中新出现的"，
/// **不等于**"它就是被卸载的那个软件留下的"（卸载器可能写入了其他内容，
/// 甚至别的程序恰好在同一时间启动了）。所以还要过一遍名字/路径比对，
/// 按证据强弱分三档 —— 全部只显示、不预勾选，由用户逐项确认（宁可少清，不可错清）。
/// </summary>
public enum LeftoverEvidence
{
    /// <summary>弱：只是"卸载前后新出现"，名字/位置都对不上。默认不勾，摆出来让人自己判断。</summary>
    Weak = 0,

    /// <summary>中：名字与软件名/发布者/安装目录名其中一项吻合。</summary>
    Medium = 1,

    /// <summary>强：名字就是软件名、或者位置就在这个软件的安装目录里、或者注册表值的内容指向这个软件。</summary>
    Strong = 2,
}

/// <summary>一条待确认的残留。</summary>
public sealed class LeftoverItem
{
    public LeftoverItem(FootprintNode node)
    {
        Kind = node.Kind;
        Probe = node.Probe;
        Path = node.Path;
        Name = node.Name;
        ValueName = node.ValueName;
    }

    public FootprintKind Kind { get; }
    public string Probe { get; }
    public string Path { get; }
    public string Name { get; }
    public string ValueName { get; }

    /// <summary>归属证据强度。</summary>
    public LeftoverEvidence Evidence { get; set; } = LeftoverEvidence.Weak;

    /// <summary>为什么判成这一档（摆给人看的一句话，如「名字与软件名一致」）。</summary>
    public string Reason { get; set; } = "";

    /// <summary>默认勾不勾。⚠️ 弱证据一律不勾。</summary>
    public bool Selected { get; set; }

    /// <summary>占用字节数（注册表项为 0）。测不动就是 -1。</summary>
    public long SizeBytes { get; set; } = -1;

    /// <summary>目录里的文件数（注册表项为 0）。</summary>
    public int FileCount { get; set; }

    /// <summary>清理之后这一条还在不在（复扫结果，写进汇报）。</summary>
    public bool StillThere { get; set; } = true;

    public string DisplayPath => Compress(Path, ValueName);

    /// <summary>
    /// 只把**父级**位置摆出来（<c>%LOCALAPPDATA%\Foo</c>），末段单独由界面显示成主标题。
    /// 注册表值就直接给它的键。
    /// </summary>
    public string DisplayParent
    {
        get
        {
            try
            {
                return Kind switch
                {
                    FootprintKind.Path => Compress(System.IO.Path.GetDirectoryName(Path) ?? "", ""),
                    FootprintKind.RegistryKey => Compress(ParentKeyPath(Path), ""),
                    _ => Compress(Path, ""),
                };
            }
            catch
            {
                return Path;
            }
        }
    }

    /// <summary>末段名字（界面主标题用）。</summary>
    public string DisplayLeaf
    {
        get
        {
            if (Kind == FootprintKind.RegistryValue) return ValueName;

            var i = Path.LastIndexOf('\\');
            var leaf = i >= 0 ? Path[(i + 1)..] : Path;
            return leaf.Length > 0 ? leaf : Path;
        }
    }

    private static string ParentKeyPath(string keyPath)
    {
        var i = keyPath.LastIndexOf('\\');
        return i > 0 ? keyPath[..i] : keyPath;
    }

    public string EvidenceText => Evidence switch
    {
        LeftoverEvidence.Strong => "确定",
        LeftoverEvidence.Medium => "很可能",
        _ => "不确定",
    };

    public string SizeText => Kind != FootprintKind.Path || SizeBytes < 0
        ? ""
        : SizeBytes == 0
            ? "空"
            : HumanSize(SizeBytes);

    private static string HumanSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1048576.0:0.#} MB",
        _ => $"{bytes / 1073741824.0:0.##} GB",
    };

    /// <summary>种类 + 位置，摆成一行副标题（如「注册表项 · 开机自启(当前用户)」）。</summary>
    public string KindText => Kind switch
    {
        FootprintKind.Path => Directory.Exists(Path) ? "文件夹" : "文件",
        FootprintKind.RegistryKey => "注册表项",
        _ => "注册表值",
    };

    /// <summary>按类型排序用的权重：文件夹 → 文件 → 注册表值 → 注册表项。</summary>
    public int SortRank => Kind switch
    {
        FootprintKind.Path => Directory.Exists(Path) ? 0 : 1,
        FootprintKind.RegistryValue => 2,
        _ => 3,
    };

    /// <summary>
    /// 把长路径缩成能看的样子：换掉几个已知的环境变量前缀（<c>%LOCALAPPDATA%\Foo</c>）。
    /// ⚠️ 只换前缀，不改后面 —— 后半段才是"是哪个软件"的关键信息。
    /// </summary>
    private static string Compress(string path, string valueName)
    {
        var s = path;

        foreach (var (full, token) in ShortPrefixes)
        {
            if (s.StartsWith(full, StringComparison.OrdinalIgnoreCase))
            {
                s = token + s[full.Length..];
                break;
            }
        }

        return valueName.Length > 0 ? s + "  ▸  " + valueName : s;
    }

    private static readonly (string Full, string Token)[] ShortPrefixes = BuildShortPrefixes();

    private static (string, string)[] BuildShortPrefixes()
    {
        var list = new List<(string, string)>
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "%LOCALAPPDATA%"),
            (Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "%APPDATA%"),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "%PROGRAMDATA%"),
            (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "%ProgramFiles%"),
            (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "%ProgramFiles(x86)%"),
            (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "%USERPROFILE%"),
        };

        // 长的排前面：%LOCALAPPDATA% 在 %USERPROFILE% 底下，先匹配短的就会把
        // `%USERPROFILE%\AppData\Local\Foo` 缩成 `%USERPROFILE%\AppData\...`，长长一串没意义
        return list.Where(x => x.Item1.Length > 0)
                   .OrderByDescending(x => x.Item1.Length)
                   .ToArray();
    }
}

/// <summary>
/// 从"卸载后的现场"里拎出待确认的残留。
///
/// ⛔⛔ <b>先说清一个反直觉的地方（这是设计上最容易做错的一步）</b>：
///    残留的正确定义是「**卸载前就在、卸载后还在、本该被删掉**」。这种东西在前后两份快照里
///    <b>都存在</b> —— 所以"只求差集"是抓不到它的，能抓到的全是卸载器**新写**的东西，
///    而真正的重头戏「软件自己那个 AppData 文件夹没被删掉」会一条都抓不到。
///
///    ⇒ 所以判据是**两路并行**，各管一段：
///      ① **名字/位置吻合**（主路）：扫完卸载后的现场，凡是名字跟这个软件对得上、
///         或者位置就在它安装目录里的，就是候选 —— 不管它在卸载前存不存在。
///         这也正是 Geek / HiBit 那类工具干的事（它们没有安装前的基线，只有这条路）。
    ///      ② **卸载过程中新冒出来的**（辅路）：差集里那些名字对不上的，归到"不确定"档。
    ///         它们确实跟这次卸载有关，但没法确定归属，所以默认**不勾**。
///
///   ⛔ 名字对不上、而且卸载前就在的，一律**扔掉** —— 那是别的软件的东西，
///      （本机 <c>%LOCALAPPDATA%</c> 底下几百个目录，全摆出来只会淹掉真东西）。
///
/// 判完再过一遍**禁碰名单**：系统目录、系统注册表键、以及本程序自己的东西，
/// 不管证据多强都直接扔掉，⛔ 连摆都不摆出来（摆出来就会有人去勾）。
///
/// ⛔⛔ 这里最要紧的不是"能清多少"，而是"**绝不误伤**"：
///   · 判不准的一律降到弱证据 + 默认不勾；
///   · 禁碰名单是**硬编码的常量**，不读配置、不联网、不可绕过（<see cref="LeftoverCleaner"/> 里还会再判一次）；
///   · 名字比对上还要过长度与占比门槛（见 <see cref="Matches"/>），挡掉"短名字满世界命中"。
/// </summary>
public static partial class LeftoverResolver
{
    /// <summary>
    /// 从"卸载前后两份快照"里拎出待确认的残留清单。
    /// </summary>
    /// <param name="before">UAC 弹窗**之前**抓的那份（用来区分"新冒出来的"和"老早就在的"）。</param>
    /// <param name="after">卸载程序退出、稍等两拍之后复扫的那份（**候选就是从这一份里出的**）。</param>
    /// <param name="app">这次卸的是哪个软件（拿来比对名字/位置）。</param>


    // ══════════════════════════════════════════════════════════════════════════
    //  ③ 体积测算
    // ══════════════════════════════════════════════════════════════════════════

    /// <summary>单条测算的时间上限 —— 万一指到一个几万文件的目录，不能让界面干等。</summary>
    private const int MeasureBudgetMs = 1500;

    private static void Measure(List<LeftoverItem> items)
    {
        foreach (var item in items)
        {
            if (item.Kind != FootprintKind.Path) { item.SizeBytes = 0; continue; }

            var sw = Stopwatch.StartNew();
            long bytes = 0;
            var files = 0;

            try
            {
                if (File.Exists(item.Path))
                {
                    bytes = new FileInfo(item.Path).Length;
                    files = 1;
                }
                else if (Directory.Exists(item.Path))
                {
                    foreach (var f in Directory.EnumerateFiles(item.Path, "*", SearchOption.AllDirectories))
                    {
                        if (sw.ElapsedMilliseconds > MeasureBudgetMs) break;
                        try { bytes += new FileInfo(f).Length; files++; }
                        catch { /* 单个文件读不到就跳过 */ }
                    }
                }
                else
                {
                    item.SizeBytes = -1;   // 已经不在了
                    continue;
                }
            }
            catch (Exception ex)
            {
                AppLog.Info("leftover", $"测算体积失败｜路径={item.Path}｜原因={ex.GetType().Name}");
                item.SizeBytes = -1;
                continue;
            }

            item.SizeBytes = bytes;
            item.FileCount = files;
        }
    }

    // ══════════════════════════════════════════════════════════════════════════
    //  路径工具
    // ══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// <paramref name="child"/> 是不是 <paramref name="parent"/> 本身或它的后代。
    /// ⚠️ 必须补分隔符再比前缀 —— 否则 <c>C:\Foo</c> 会"包含" <c>C:\Foobar</c>（经典坑）。
    /// </summary>
    internal static bool IsInsideOrEqual(string child, string parent)
    {
        if (child.Length == 0 || parent.Length == 0) return false;

        string c, p;
        try
        {
            c = Path.GetFullPath(child).TrimEnd('\\');
            p = Path.GetFullPath(parent).TrimEnd('\\');
        }
        catch
        {
            return false;
        }

        if (c.Equals(p, StringComparison.OrdinalIgnoreCase)) return true;
        return c.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>这次卸载涉及的那个软件，预先算好要比对的各种名字。</summary>
    private sealed class AppProfile
    {
        public AppProfile(InstalledApp app)
        {
            NameKey = InstalledApps.Normalize(app.Name);

            // ⛔⛔ InstallLocation / InstallDir 是卸载登记里**不可信**的字符串：
            //    见过空串、相对路径、盘根（C:\）、整个用户目录，甚至直接是 C:\Users。
            //    一旦拿它当"强证据"的锚点，整盘或整个 profile 就会变成默认勾选的残留。
            //    这里不修数据，只把明显不合理的值当成"没有安装目录"，让判据退回到名字比对。
            Location = SanitizeLocation(app.Location);
            FolderKey = Location.Length > 0
                ? InstalledApps.Normalize(Path.GetFileName(Location.TrimEnd('\\')))
                : "";

            // ⛔⛔ 这里**没有**"发布者"这一项，而且是**故意**不要的。
            //    拿 Publisher 去比名字会把大量不相干的用户目录误判成残留：
            //    发布者是**品牌/公司名**，一个词能对上几十个不相干的目录
            //    （「Microsoft」「Tencent」底下什么都有）。这条判据的收益远小于它的风险。

            // 主程序名：从卸载命令里掏出来的 exe 文件名
            // ⛔⛔ 必须排掉"卸载器自己" —— `UninstallString` 指的**就是**卸载器
            //    （绝大多数是 `unins000.exe`），拿它归一化出来是「unins」，
            //    那会命中一大片带 unins 字样的东西，等于把闸门拆了。
            var exeKey = "";
            try
            {
                var raw = app.QuietUninstallString.Length > 0 ? app.QuietUninstallString : app.UninstallString;
                var (exe, _) = AppUninstaller.SplitCommand(raw);
                var stem = exe.Length > 0 ? Path.GetFileNameWithoutExtension(exe) : "";

                if (!LooksLikeUninstaller(stem)) exeKey = InstalledApps.Normalize(stem);
            }
            catch
            {
                // 卸载命令写得怪就不比这一项
            }

            ExeKey = exeKey;

            // 名字拆词：「ClassSoftwareHub Desktop」→ ["classsoftwarehub", "desktop"]
            var tokens = new List<string>();
            foreach (var part in app.Name.Split(
                         new[] { ' ', '-', '_', '·', '（', '）', '(', ')', '/', '\\', '.', ',' },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                var t = InstalledApps.Normalize(part);
                if (t.Length >= 5 && !tokens.Contains(t)) tokens.Add(t);
            }

            Tokens = tokens;
        }

        public string NameKey { get; }
        public string FolderKey { get; }
        public string ExeKey { get; }
        public string Location { get; }
        public List<string> Tokens { get; }

        /// <summary>
        /// 把登记里的安装目录过滤成"可以当锚点用"的绝对路径；不可信的一律当空。
        /// </summary>
        private static string SanitizeLocation(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            if (!Path.IsPathFullyQualified(raw)) return "";

            string full;
            try { full = Path.GetFullPath(raw).TrimEnd('\\'); }
            catch { return ""; }

            // 盘根本身（C:\）不是安装目录
            var root = Path.GetPathRoot(full);
            if (root is { Length: > 0 } &&
                root.TrimEnd('\\').Equals(full, StringComparison.OrdinalIgnoreCase))
                return "";

            // 用户目录本体，或用户目录的祖先（C:\Users、C:\）
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (profile.Length > 0 &&
                (string.Equals(full, profile.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
                 IsInsideOrEqual(profile, full)))
                return "";

            // Windows 目录、禁碰名单之下的位置（把程序"装"进系统目录的登记同样不可信）
            if (IsForbiddenPath(full)) return "";

            return full;
        }

        /// <summary>这个 exe 名字看着像不像"卸载程序"（`unins000` / `uninstall` / `卸载`…）。</summary>
        private static bool LooksLikeUninstaller(string stem)
        {
            if (stem.Length == 0) return true;
            var s = stem.ToLowerInvariant();

            return s.StartsWith("unins", StringComparison.Ordinal)
                || s.Contains("uninst", StringComparison.Ordinal)
                || s.Contains("卸载", StringComparison.Ordinal)
                || s.StartsWith("setup", StringComparison.Ordinal)
                || s.StartsWith("install", StringComparison.Ordinal);
        }

        /// <summary>
        /// 差的清单要不要收。目前一律收（弱证据摆出来但默认不勾），
        /// 留这个开关是为了以后要"只看确定的"时不用改一堆调用点。
        /// </summary>
        public bool AllowWeak => true;
    }
}
