using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>一次探测出来的 ClassIsland 现状。字段都取自磁盘 / 进程，不缓存。</summary>
public sealed class CiInstallInfo
{
    public string Root { get; init; } = "";
    public string DataRoot { get; init; } = "";
    public string Version { get; init; } = "";
    public bool Running { get; init; }
    public string PluginDir { get; init; } = "";
    public string ConfigDir { get; init; } = "";
    public string PluginVersion { get; init; } = "";

    public bool Found => Root.Length > 0;

    public bool PluginInstalled =>
        PluginVersion.Length > 0 || (PluginDir.Length > 0 && File.Exists(Path.Combine(PluginDir, "ClassSlideSync.Plugin.dll")));

    /// <summary>ClassIsland 2.2 起插件要求 .NET 10，安装包分两种。</summary>
    public bool UsesNet10
    {
        get
        {
            var v = ClassIslandLink.ParseVersion(Version);
            return v != null && (v.Major > 2 || (v.Major == 2 && v.Minor >= 2));
        }
    }
}

/// <summary>
/// ClassIsland 联动：找安装位置、往它里面装「课件续页」插件，以及让 CSH 的课件库
/// 和插件共用同一份台账。
///
/// <para>
/// ── 目录约定（都是 ClassIsland 自己的，不是 CSH 的）──────────────
/// 便携版：<c>&lt;root&gt;\ClassIsland.exe</c>；2.x 的数据在 <c>&lt;root&gt;\data\</c>
/// （1.x 直接在 root 下）。插件本体装到 <c>&lt;data&gt;\Plugins\ClassSlideSync.Plugin</c>，
/// 插件的台账 / 设置 / 停留时间在 <c>&lt;data&gt;\Config\Plugins\ClassSlideSync.Plugin</c>。
/// 两处必须分开：装插件那层升级时会被整目录替换，台账放进去就会丢（Ledger 自己的注释也这么说）。
/// </para>
///
/// <para>
/// ── 为什么要有「共用台账」开关 ──────────────────────────────
/// 插件没有对外 IPC / HTTP 接口，CSH 没法直接叫它做事。能共享的是文件：两边的 Ledger
/// 本来就是同一份代码（见 NOTICE.md），文件锁与跨进程替换都做过了。开关打开后，
/// CSH 的引擎读写的 ledger.json 直接落在插件配置目录里 —— 老师在 ClassIsland 那边记的进度，
/// CSH 课件库立刻能看到，反过来也一样。设置和外观仍然各用各的，避免两边互相覆盖。
/// </para>
///
/// <para>
/// ── Win7 ───────────────────────────────────────────────────
/// 不碰新 API：解包用 <see cref="ZipFile"/>，下载走 <see cref="HttpTls"/>（显式 TLS 1.2）。
/// 在线安装失败时，页面上永远留着「从安装包安装…」这条路。
/// </para>
/// </summary>
public static class ClassIslandLink
{
    /// <summary>
    /// 随 CSH 一起分发的「课件续页（精简）」CI 插件（2026-11-29）。
    /// 只有一个小挂件，页码与时间都从 CSH 本机接口取 —— 完整版仍在 CSH 本体里。
    /// </summary>
    public const string CiWidgetPluginId = "ClassSoftwareHub.CiWidget";

    private const string CiWidgetPackageName = "ClassSoftwareHub.CiWidget.cipx";
    private const string CiWidgetPackage17 = "ClassSoftwareHub.CiWidget.1.7.cipx";   // CI 1.x（WPF）
    /// <summary>CI 2.2+（跑 net10）用的精简版包（2026-12-08 新增，与 net8 那份并存）。</summary>
    private const string CiWidgetPackageNet10 = "ClassSoftwareHub.CiWidget.net10.cipx";

    public const string PluginId = "ClassSlideSync.Plugin";
    public const string PluginName = "课件续页";

    private const string StandardAsset = "ClassSlideSync.Plugin.cipx";
    private const string Net10Asset = "ClassSlideSync.Plugin.net10.cipx";
    private const string LatestBase = "https://github.com/KKT446/ClassSlideSync/releases/latest/download/";

    private static readonly object Gate = new();
    private static LinkState? _state;

    private static string BaseDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClassSoftwareHub");

    private static string StatePath => Path.Combine(BaseDir, "classisland.json");

    // ── 记住的位置 / 开关 ──────────────────────────────────────────────

    private sealed class LinkState
    {
        public string CiRoot { get; set; } = "";
        public bool ShareLedger { get; set; }
    }

    private static LinkState State
    {
        get
        {
            lock (Gate)
            {
                if (_state != null) return _state;
                try
                {
                    if (File.Exists(StatePath))
                        _state = JsonSerializer.Deserialize<LinkState>(File.ReadAllText(StatePath)) ?? new LinkState();
                    else
                        _state = new LinkState();
                }
                catch (Exception ex)
                {
                    AppLog.Catch("classisland", "读取联动配置", ex, LogLevel.Debug);
                    _state = new LinkState();
                }
                return _state;
            }
        }
    }

    private static void SaveState()
    {
        try
        {
            Directory.CreateDirectory(BaseDir);
            File.WriteAllText(StatePath, JsonSerializer.Serialize(State, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            AppLog.Catch("classisland", "保存联动配置", ex, LogLevel.Debug);
        }
    }

    /// <summary>记住的 ClassIsland 根目录（没记住 / 失效时为空）。</summary>
    public static string SavedRoot { get { lock (Gate) return State.CiRoot; } }

    /// <summary>CSH 课件库是否和插件共用台账。改完需要重启 CSH。</summary>
    public static bool ShareLedger
    {
        get { lock (Gate) return State.ShareLedger; }
        set
        {
            lock (Gate) State.ShareLedger = value;
            SaveState();
        }
    }

    /// <summary>
    /// 启动时给 Ledger 用的目录：没开共用、没找到 ClassIsland、插件没装，都返回空，
    /// 调用方退回 CSH 自己的目录。只在启动时读一次（运行中切换要重启）。
    /// </summary>
    public static string? SharedLedgerDir()
    {
        if (!ShareLedger) return null;
        var ci = Detect();
        if (!ci.PluginInstalled || ci.ConfigDir.Length == 0) return null;
        return ci.ConfigDir;
    }

    // ── 探测 ──────────────────────────────────────────────────────────

    public static CiInstallInfo Detect()
    {
        var running = IsRunning();
        var root = PickRoot();
        if (root.Length == 0)
            return new CiInstallInfo { Running = running };

        var dataRoot = ResolveDataRoot(root);
        var pluginDir = Path.Combine(dataRoot, "Plugins", PluginId);
        var configDir = Path.Combine(dataRoot, "Config", "Plugins", PluginId);

        return new CiInstallInfo
        {
            Root = root,
            DataRoot = dataRoot,
            Version = ReadCiVersion(root),
            Running = running,
            PluginDir = pluginDir,
            ConfigDir = configDir,
            PluginVersion = ReadManifestVersion(pluginDir),
        };
    }

    /// <summary>用户手动指定位置；接受 ClassIsland 根目录、data 目录或 exe 所在的目录。</summary>
    public static bool SetRoot(string path, out string message)
    {
        var root = NormalizeRoot(path);
        if (root.Length == 0 || !IsRoot(root))
        {
            message = "这个文件夹里没有 ClassIsland.exe，也没有 Config / Plugins 数据目录。";
            return false;
        }

        lock (Gate) State.CiRoot = root;
        SaveState();
        message = "已记住 ClassIsland 位置。";
        return true;
    }

    public static bool IsRoot(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
        if (File.Exists(Path.Combine(dir, "ClassIsland.exe"))) return true;
        if (Directory.Exists(Path.Combine(dir, "Config")) && Directory.Exists(Path.Combine(dir, "Plugins"))) return true;

        var data = Path.Combine(dir, "data");
        return Directory.Exists(Path.Combine(data, "Config")) || Directory.Exists(Path.Combine(data, "Plugins"));
    }

    private static string PickRoot()
    {
        var saved = SavedRoot;
        if (IsRoot(saved)) return saved;

        var running = RunningRoot();
        if (IsRoot(running)) return running;

        foreach (var guess in Guesses())
        {
            if (IsRoot(guess)) return guess;
        }
        return "";
    }

    private static string NormalizeRoot(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            var dir = Path.GetFullPath(path.Trim().Trim('"'));
            if (File.Exists(dir)) dir = Path.GetDirectoryName(dir) ?? "";

            // 选到 data / Config / Plugins 层时往上退到带 exe 的根。
            if (IsRoot(dir)) return dir;
            for (var i = 0; i < 3; i++)
            {
                var parent = Directory.GetParent(dir)?.FullName ?? "";
                if (parent.Length == 0) break;
                if (IsRoot(parent)) return parent;
                dir = parent;
            }
            return path;
        }
        catch
        {
            return path;
        }
    }

    private static string ResolveDataRoot(string root)
    {
        var data = Path.Combine(root, "data");
        if (Directory.Exists(Path.Combine(data, "Config")) || Directory.Exists(Path.Combine(data, "Plugins")))
            return data;
        return root;
    }

    private static IEnumerable<string> Guesses()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

        yield return Path.Combine(local, "Programs", "ClassIsland");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ClassIsland");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "ClassIsland");
        yield return Path.Combine(desktop, "ClassIsland");
        yield return Path.Combine(downloads, "ClassIsland");

        // 桌面上常放的是「ClassIsland-2.1.0」这种带版本号的文件夹，扫一层就够，不递归。
        // yield 不能写在带 catch 的 try 里，所以先把命中的目录收进列表。
        List<string> desktopHits = new();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(desktop))
            {
                var name = Path.GetFileName(dir);
                if (name.IndexOf("classisland", StringComparison.OrdinalIgnoreCase) >= 0)
                    desktopHits.Add(dir);
            }
        }
        catch (Exception __ex) { AppLog.Catch("svc", "ClassIsland 联动", __ex, LogLevel.Debug); }
        foreach (var dir in desktopHits) yield return dir;
    }

    private static bool IsRunning()
    {
        try { return Process.GetProcessesByName("ClassIsland").Length > 0; }
        catch { return false; }
    }

    private static string RunningRoot()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("ClassIsland"))
            {
                try
                {
                    var file = p.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(file)) return Path.GetDirectoryName(file) ?? "";
                }
                catch (Exception __ex) { AppLog.Catch("svc", "ClassIsland 联动", __ex, LogLevel.Debug); }
                finally { p.Dispose(); }
            }
        }
        catch (Exception __ex) { AppLog.Catch("svc", "ClassIsland 联动", __ex, LogLevel.Debug); }
        return "";
    }

    private static string ReadCiVersion(string root)
    {
        try
        {
            var exe = Path.Combine(root, "ClassIsland.exe");
            if (File.Exists(exe))
            {
                // 2026-12-11：先取 FileVersion，取不到再退 ProductVersion。
                //   有些构建把 FileVersion 固定在 1.0.0.0（Windows 资源里两个字段本来就独立），
                //   而 ProductVersion 才是真实版本。只读 FileVersion 会把它误判成 CI 1.x，
                //   于是给 2.x 装 1.7 那份 WPF 包 —— 插件加载失败，报错在 ClassIsland 那边。
                var info = FileVersionInfo.GetVersionInfo(exe);
                var v = info.FileVersion;
                if (string.IsNullOrWhiteSpace(v) || ParseVersion(v) is null || ParseVersion(v)!.Major <= 1)
                {
                    var product = info.ProductVersion;
                    if (!string.IsNullOrWhiteSpace(product) && ParseVersion(product) is { } pv && pv.Major > 1)
                        return product.Trim();
                }
                if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
            }

            // 更新器布局：根目录只有启动器，真正的版本号在 app-2.1.0.1-0 这种目录名里。
            foreach (var dir in Directory.EnumerateDirectories(root, "app-*"))
            {
                var v = Path.GetFileName(dir).Substring(4);
                var dash = v.IndexOf('-');
                if (dash > 0) v = v.Substring(0, dash);
                if (ParseVersion(v) != null) return v;
            }
        }
        catch (Exception __ex) { AppLog.Catch("svc", "ClassIsland 联动", __ex, LogLevel.Debug); }
        return "";
    }

    internal static Version? ParseVersion(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim().TrimStart('v', 'V');
        var dash = s.IndexOf('-');
        if (dash > 0) s = s.Substring(0, dash);
        return Version.TryParse(s, out var v) ? v : null;
    }

    /// <summary>
    /// 从 manifest.yml 文本里取一个顶层字段的值（只认 <c>key: value</c> 这种简单行，
    /// ClassIsland 的清单就是这种扁平结构，不引 YAML 解析器）。
    /// 取不到返回空串。
    /// </summary>
    private static string ReadManifestField(string manifestText, string key)
    {
        try
        {
            var prefix = key + ":";
            foreach (var raw in manifestText.Split('\n'))
            {
                var line = raw.Trim();
                if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                return line.Substring(prefix.Length).Trim().Trim('"', '\'');
            }
        }
        catch (Exception __ex) { AppLog.Catch("svc", "ClassIsland 联动", __ex, LogLevel.Debug); }
        return "";
    }

    private static string ReadManifestVersion(string pluginDir)
    {
        try
        {
            var file = Path.Combine(pluginDir, "manifest.yml");
            if (!File.Exists(file)) return "";
            foreach (var raw in File.ReadAllLines(file))
            {
                var line = raw.Trim();
                if (!line.StartsWith("version:", StringComparison.OrdinalIgnoreCase)) continue;
                return line.Substring("version:".Length).Trim().Trim('"', '\'');
            }
        }
        catch (Exception __ex) { AppLog.Catch("svc", "ClassIsland 联动", __ex, LogLevel.Debug); }
        return "";
    }

    /// <summary>
    /// 从随包的 .cipx（zip）里读 manifest.yml 的 version，用于和已装版本比对。
    /// 只读不展开到磁盘（避免在启动路径上做整包解压）；失败一律返回空串，
    /// 调用方按「版本未知」处理 —— 会走重装分支，宁可多装一次也不要卡住不更新。
    /// </summary>
    private static string ReadManifestVersionInPackage(string packagePath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(packagePath);
            // manifest.yml 通常在包根；个别打包工具会塞进一层目录，所以按文件名找。
            var entry = zip.Entries.FirstOrDefault(e =>
                string.Equals(e.Name, "manifest.yml", StringComparison.OrdinalIgnoreCase));
            if (entry is null) return "";

            using var stream = entry.Open();
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
            while (reader.ReadLine() is { } raw)
            {
                var line = raw.Trim();
                if (!line.StartsWith("version:", StringComparison.OrdinalIgnoreCase)) continue;
                return line.Substring("version:".Length).Trim().Trim('"', '\'');
            }
        }
        catch (Exception ex)
        {
            AppLog.Catch("classisland", "读取安装包内插件版本", ex, LogLevel.Debug);
        }
        return "";
    }

    // ── 安装 ──────────────────────────────────────────────────────────

    public static string AssetName(bool net10) => net10 ? Net10Asset : StandardAsset;

    /// <summary>从 GitHub 的 latest release 下载对应安装包，返回临时文件路径（调用方负责删）。</summary>
    public static async Task<string> DownloadLatestAsync(CiInstallInfo ci, Action<string>? progress,
                                                         CancellationToken ct = default)
    {
        var asset = AssetName(ci.UsesNet10);
        var url = LatestBase + asset;
        var dest = Path.Combine(Path.GetTempPath(), "csh-" + asset);

        progress?.Invoke("正在连接 GitHub…");
        using var http = new HttpClient(HttpTls.Handler()) { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ClassSoftwareHub");

        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException("下载失败（HTTP " + (int)resp.StatusCode + "）。可以在浏览器里下载安装包，再用「从安装包安装…」。");

        var total = resp.Content.Headers.ContentLength ?? 0;
        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = File.Create(dest);

        var buffer = new byte[81920];
        long read = 0;
        int n;
        while ((n = await src.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
        {
            await dst.WriteAsync(buffer, 0, n, ct);
            read += n;
            if (total > 0) progress?.Invoke("正在下载 " + (read * 100 / total) + "%");
        }
        return dest;
    }

    /// <summary>
    /// 把 .cipx 解到插件安装目录。ClassIsland 必须已退出（dll 被占用时解不进去）。
    /// 旧的主 dll 会改名成 .old-HHmmss.dll，和插件自己升级时的做法一致，方便回退。
    /// </summary>
    public static string Install(string packagePath)
    {
        var ci = Detect();
        if (!ci.Found) throw new InvalidOperationException("还没找到 ClassIsland，先在上面选一下它的安装目录。");
        if (ci.Running) throw new InvalidOperationException("ClassIsland 正在运行，先退出再安装。");
        if (!File.Exists(packagePath)) throw new InvalidOperationException("安装包不存在：" + packagePath);

        var temp = Path.Combine(Path.GetTempPath(), "csh-cipx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            ZipFile.ExtractToDirectory(packagePath, temp);

            var manifest = Path.Combine(temp, "manifest.yml");
            if (!File.Exists(manifest) || !File.ReadAllText(manifest).Contains("id: " + PluginId, StringComparison.Ordinal))
                throw new InvalidOperationException("这个文件不是「" + PluginName + "」的安装包。");

            // 2026-12-11：校验 apiVersion 与目标 ClassIsland 主版本是否匹配。
            //   三份包长得几乎一样（同 id、同 version 1.0.0.0），唯一区别就是 apiVersion：
            //     1.7 包 = 1.0.0.0（WPF 时代）   net8 / net10 包 = 2.0.0.0
            //   以前只校验 id，插件作者手工选错包（比如给 CI 2.x 装了 1.7 包）会被静默装进去，
            //   然后 ClassIsland 启动时加载失败 —— 报错在 CI 那边，跟 CSH 毫无关联，极难排查。
            //   现在装之前就拦住，并说清楚该用哪份。
            var manifestText = File.ReadAllText(manifest);
            var pkgApi = ReadManifestField(manifestText, "apiVersion");
            var ciMajor = (ci.Version ?? "").StartsWith("1.", StringComparison.Ordinal) ? 1 : 2;
            var pkgApiMajor = ParseVersion(pkgApi)?.Major;
            if (pkgApiMajor is not null && pkgApiMajor != ciMajor)
            {
                throw new InvalidOperationException(
                    "安装包与 ClassIsland 版本不匹配：这个包是给 " + pkgApiMajor + ".x 用的（apiVersion=" + pkgApi
                    + "），当前 ClassIsland 是 " + (ci.Version?.Length > 0 ? ci.Version : "未知") + "。"
                    + (ciMajor == 1 ? "请改用 1.7 版安装包。" : "请改用普通版 / net10 版安装包。"));
            }

            Directory.CreateDirectory(ci.PluginDir);

            var mainDll = Path.Combine(ci.PluginDir, PluginId + ".dll");
            if (File.Exists(mainDll))
            {
                var backup = Path.Combine(ci.PluginDir, PluginId + ".old-" + DateTime.Now.ToString("HHmmss") + ".dll");
                try { File.Copy(mainDll, backup, true); } catch (Exception __ex) { AppLog.Catch("svc", "ClassIsland 联动", __ex, LogLevel.Debug); }
            }

            CopyTree(temp, ci.PluginDir);
            var version = ReadManifestVersion(ci.PluginDir);
            AppLog.Info("classisland", "插件已安装｜目录=" + ci.PluginDir + "｜版本=" + (version.Length > 0 ? version : "未知"));
            return version.Length > 0 ? version : "未知版本";
        }
        catch (InvalidDataException)
        {
            throw new InvalidOperationException("安装包不是有效的 .cipx（zip）文件，可能没下载完整。");
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (Exception __ex) { AppLog.Catch("svc", "ClassIsland 联动", __ex, LogLevel.Debug); }
        }
    }

    /// <summary>
    /// 把随 CSH 分发的「精简版」插件装进 ClassIsland（幂等：已装且版本不旧就跳过）。
    /// 装的是 <c>ci-widget/ClassSoftwareHub.CiWidget.cipx</c>（跟主程序同目录）。
    /// </summary>
    public static bool EnsureCiWidget(out string message)
    {
        message = "";
        try
        {
            var ci = Detect();
            if (!ci.Found) { message = "没找到 ClassIsland，跳过精简版插件"; return false; }

            var pluginDir = Path.Combine(ci.DataRoot, "Plugins", CiWidgetPluginId);
            var installedDll = Path.Combine(pluginDir, CiWidgetPluginId + ".dll");

            // CI 1.x 是 WPF 时代，组件必须用 1.7 那份包；
            // 2.x 分两种运行时：2.2+ 跑 net10，2.0/2.1 跑 net8 —— 各用各的包（2026-12-08）。
            // ⚠️ 两个包都随 CSH 分发，所以这里**不需要联网下载**。
            var asset =
                (ci.Version ?? "").StartsWith("1.", StringComparison.Ordinal) ? CiWidgetPackage17
                : ci.UsesNet10 ? CiWidgetPackageNet10
                : CiWidgetPackageName;
            var package = Path.Combine(AppContext.BaseDirectory, "ci-widget", asset);

            // 2026-12-11：这里原来只判断「dll 存不存在」就 return true，与上面注释承诺的
            //   「已装且版本不旧就跳过」不符 —— 后果是 CSH 升级带来新版精简插件后，
            //   老用户永远拿不到更新。对正在开发插件的场景尤其致命：改了插件重装 CSH，
            //   机器上跑的还是旧版，日志却说「已存在」，看起来一切正常。
            //
            //   ⚠️ 但也不能只比版本号：实测三个 .cipx（1.7 / net8 / net10）的 manifest
            //      version **全是 1.0.0.0**，靠它分不出内容差别。所以只有「已装版本严格大于
            //      随包版本」才跳过；相等或更旧都重装（幂等覆盖，代价很小，换来「改了就能生效」）。
            if (File.Exists(installedDll) && File.Exists(package))
            {
                var installedVer = ParseVersion(ReadManifestVersion(pluginDir));
                var packageVer = ParseVersion(ReadManifestVersionInPackage(package));
                if (installedVer is not null && packageVer is not null && installedVer > packageVer)
                {
                    message = "精简版插件已存在且不旧｜" + pluginDir + "｜版本=" + installedVer;
                    return true;
                }
                AppLog.Info("classisland",
                    "精简版插件将重装｜已装=" + (installedVer?.ToString() ?? "未知")
                    + "｜随包=" + (packageVer?.ToString() ?? "未知"));
            }

            if (!File.Exists(package))
            {
                message = "安装包不在： " + package;
                return false;
            }

            var temp = Path.Combine(Path.GetTempPath(), "csh-ciwidget-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                ZipFile.ExtractToDirectory(package, temp);

                // 2026-12-11：重装前先清空旧插件目录。
                //   三份包的内容集不同（1.7 带 README-1.7.md、标准版带 README.md、
                //   net10 版两者都不带，deps.json 大小也差很多）。只做覆盖式拷贝的话，
                //   换包（如 CI 从 1.x 升到 2.x）会把上一份包独有的文件留在目录里，
                //   ClassIsland 加载时可能读到不该存在的 dll/描述文件。
                //   先清再拷 = 目录内容严格等于当前包，符合「幂等安装」的直觉。
                if (Directory.Exists(pluginDir))
                {
                    try { Directory.Delete(pluginDir, true); }
                    catch (Exception ex)
                    {
                        // 插件目录被占用（CI 正在跑 / 文件被锁）时不强删，
                        // 退回覆盖式拷贝：功能仍可用，只是可能残留旧文件。
                        AppLog.Catch("classisland", "清空旧插件目录（将改为覆盖式安装）", ex, LogLevel.Debug);
                    }
                }

                Directory.CreateDirectory(pluginDir);
                CopyTree(temp, pluginDir);
            }
            finally
            {
                try { Directory.Delete(temp, true); } catch (Exception __ex) { AppLog.Catch("svc", "ClassIsland 联动", __ex, LogLevel.Debug); }
            }

            message = "精简版插件已安装｜" + pluginDir;
            AppLog.Info("classisland", message);
            return true;
        }
        catch (Exception ex)
        {
            message = "安装精简版插件失败：" + ex.Message;
            AppLog.Catch("classisland", "安装精简版插件", ex, LogLevel.Debug);
            return false;
        }
    }

    private static void CopyTree(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var rel = file.Substring(from.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var dest = Path.Combine(to, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest) ?? to);
            File.Copy(file, dest, true);
        }
    }
}