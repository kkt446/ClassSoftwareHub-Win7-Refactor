using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services;



/// <summary>设置存储：%LOCALAPPDATA%\ClassSoftwareHub\settings.json。实现 <see cref="ISettingsStore"/> 供注入（架构接缝）。</summary>
public sealed class SettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string Dir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClassSoftwareHub");

    public string FilePath { get; } = Path.Combine(Dir, "settings.json");

    public AppSettings Current { get; private set; } = new();

    /// <summary>
    /// 上次 Load 是不是因为「非 JSON 问题」失败了（多半是文件被临时占用 / 权限）。
    ///
    /// 为什么要记这一笔：Load 失败时内存里是默认值，若放任下一次 Save() 写盘，
    /// 就会把用户**完好的**旧设置永久覆盖掉 —— 而且用户只是想切个主题而已。
    /// 所以失败之后，Save() 会先尝试把文件读回来，读得到才允许写。
    /// </summary>
    private bool _loadFailed;

    /// <summary>
    /// Save 会被 UI 线程和各种后台任务同时调用（主题切换、下载完成、语言设置……）。
    /// 整段串行化，避免本进程内两路同时改写临时文件 / 同时 File.Replace。
    ///
    /// <para>
    /// ⚠️ 跨进程不受这把锁保护 —— 那一路由「临时文件名带 GUID」解决，见 <see cref="SaveCore"/>。
    /// </para>
    /// </summary>
    private readonly object _saveGate = new();

    public void Load()
    {
        try
        {
            var json = ReadTolerant();
            if (json is not null)
                Current = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts) ?? new AppSettings();
            _loadFailed = false;
        }
        catch (JsonException)
        {
            // 只有「内容真的坏了」才退回默认值。坏文件先留一份 .bad ——
            // 用户可能想找回里面的设置，直接覆盖就再也拿不回来了。
            KeepCorruptCopy();

            // ⚠️ 自上游 dv1.2.3-insider1.2 移植：主文件坏了先别急着退回默认值 ——
            //    SaveCore 每次写盘都用 File.Replace 留了一份 .bak，那份通常就是上一次
            //    完好的设置。原来这里直接 new AppSettings()，等于把用户的全部设置清零。
            //    先拿备份顶上去，备份也没有（或也坏了）才真的退回默认值。
            if (!TryRestoreFromBackup()) Current = new AppSettings();
            _loadFailed = false;
        }
        catch (Exception ex)
        {
            // IO / 权限类异常：**不动**内存里的值，也标记住不让后面盲目写盘
            _loadFailed = true;
            Log($"读取设置失败，本次不覆盖原文件: {ex.Message}");
        }

        // 用户没自己挑过通道时，通道跟着「这个安装包是哪条线」走
        // （预览版安装包默认收预发布，正式版安装包默认收 Latest；老 settings.json 从这里也能纠正过来）
        if (!Current.UpdateChannelSetByUser)
            Current.UpdateChannel = Core.ShellConfig.DefaultUpdateChannel;

        // 读盘失败时内存里是默认值，这时候别去动用户文件（Save 自己也会拦一道）
        if (!_loadFailed)
        {
            EnsureNewSidebarModules();
            MigrateSidebarFooter();
            MigrateAlwaysOnTop();
        }
    }

    /// <summary>
    /// 一次性迁移：主窗口不再支持置顶（2026-12-05）。
    /// 老存档里若开着 <see cref="AppSettings.AlwaysOnTop"/>，启动时清掉 —— 否则每次升级都会看到
    /// "主界面又压在所有窗口最前面"，而设置页里已经没有那个开关了，用户无处可关。
    /// 存档字段本身保留（Web 壳还在读写它，删字段会让旧壳报错）。
    /// </summary>
    private void MigrateAlwaysOnTop()
    {
        if (!Current.AlwaysOnTop) return;

        Current.AlwaysOnTop = false;
        Save();
        Core.AppLog.Info("settings", "迁移｜主窗口置顶已关闭（该项已从设置页移除）");
    }

    /// <summary>
    /// 一次性迁移：老存档只有一个总开关（<see cref="AppSettings.SidebarFooterEnabled"/>），
    /// <c>false</c> = 底排五颗全隐藏。改成"逐颗一个开关"后，把这个状态搬进
    /// <see cref="AppSettings.SidebarFooterHidden"/>。
    /// ⚠️ 迁完把总开关拨回 <c>true</c> 当"已迁"标记 —— 否则每次启动都会重迁一遍，
    ///    把用户后来打开的那几颗又按回去。
    /// </summary>
    private void MigrateSidebarFooter()
    {
        if (Current.SidebarFooterEnabled) return;      // 开着 = 全显示 = 新默认值，无事可做

        var hidden = (Current.SidebarFooterHidden ?? Array.Empty<string>()).ToList();
        foreach (var key in SidebarFooterKeys.All)
            if (!hidden.Contains(key)) hidden.Add(key);

        Current.SidebarFooterHidden = hidden.ToArray();
        Current.SidebarFooterEnabled = true;           // 已迁
        Save();
    }

    /// <summary>
    /// 把「后来才加进侧边栏的模块」补给老用户，每批只补一次（用 <see cref="AppSettings.SidebarModulesRevision"/> 记账）。
    ///
    /// <para>
    /// 记账机制说明：<c>SidebarModulesRevision</c> 是单调递增的版本号，<c>&lt; N</c> 才执行第 N 批。
    /// <b>已经记成 N 的存档不会再进第 N 批</b>，所以迁移逻辑一旦发出去就改不动了 ——
    /// 要改只能新开一个号。这不是洁癖：老代码里真的因为「直接改 rev4」而返工过一次（见下方表格注释）。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 这张表就是全部迁移逻辑。以前是 9 段各约 25 行的复制粘贴（每加一个模块就再抄一段），
    /// 加模块的人要在九段几乎一样的代码里找到"该照哪段改"，改错一次就是一次发版事故。
    /// 现在只加一行数据：<c>(版本号, 模块 id, 摆放规则, 附加条件)</c>。
    /// </para>
    /// </summary>
    private void EnsureNewSidebarModules()
    {
        // 列定义：版本号 | 模块 id | 锚点（null = 不用锚点）| 锚点缺席时的落位 | 附加条件（null = 无条件）
        //
        // ⚠️ 「锚点缺席时的落位」必须**逐行显式写出来**，不要靠某一行的隐含默认：
        //    rev2（亮度）锚点是 volume，音量被删了就退回「动作类之前」；
        //    rev9（重启资源管理器）锚点是 explorer，没有 explorer 时原逻辑是**追加到末尾**。
        //    这两行的备用落位本来就不同 —— 共用一个默认值就会把其中一个改错。
        var steps = new (int Revision, string Id, string? Anchor, Placement Fallback, Func<bool>? When)[]
        {
            // rev1（音量）：插在讲台动作类前面（工具 → 音量 → 动作），不打断用户已排好的顺序
            (1, "volume", null, Placement.BeforeFirstAction, null),

            // rev2（屏幕亮度）：紧挨着音量后面（这俩是一对儿）；用户把音量删了，就退回插在动作类前
            (2, "brightness", "volume", Placement.BeforeFirstAction, null),

            // rev3（虚拟键盘）：放在讲台动作类最前面 —— 键盘是上课最常用的那一下
            (3, "keyboard", null, Placement.BeforeFirstAction, null),

            // rev4（文件快搜）：跟「图片取色 / 编码」这些一次性工具排在一起，插在动作类最前
            (4, "file-search", null, Placement.BeforeFirstAction, null),

            // rev5（二维码分享）：摆在学科工具之后、动作按钮之前，跟学科工具一样是单开小窗的用法。
            //    ⛔ 别指望重跑 —— 存档里已经记成 4 的用户不会再进 rev4 那段，改 rev4 是白改。
            (5, "tool-qrcode", null, Placement.BeforeFirstAction, null),

            // rev6（Markdown 工具）：与 rev5 同理，必须单开一个号
            (6, "tool-markdown", null, Placement.BeforeFirstAction, null),

            // rev7（自由视角）：同上
            (7, "free-view", null, Placement.BeforeFirstAction, null),

            // rev8（快捷应用）：只有真的添加过应用才补 —— 侧边栏位置很贵，空栏不占位。
            //    老存档里加过快捷应用但清单里没有 pinned-apps（那个年代本地还没有
            //    SidebarModuleKinds.Pinned，插入是悬空 id），照上游 rev14 的写法插在最前面。
            (8, "pinned-apps", null, Placement.AtStart, () => HasPinnedApps()),

            // rev9（重启资源管理器）：插在 explorer 之后（上游 0f0f2d4 的对应段落）。
            //    ⚠️ 原逻辑是「没有 explorer 就 Add 到末尾」，不是"挪到动作类前面"——别改。
            //    已有该模块的不动，用户删了也尊重（revision 挡重跑）。
            (9, "restart-explorer", "explorer", Placement.Append, null),

            // rev10（课件续页悬浮卡）：2026-12-20 悬浮卡从 Win32 原生窗改成侧边栏旁的 Avalonia 卡，
            //    侧边栏里给它一个一级入口（Kind=Panel，点一下在边条旁弹出），老用户升级后也直接能看到。
            //    原来那个「课件库」（id=ppt-resume，打开控制面板）保持不变。
            (10, "ppt-card", null, Placement.BeforeFirstAction, null),
        };

        var changed = false;

        foreach (var step in steps)
        {
            if (Current.SidebarModulesRevision >= step.Revision) continue;

            try
            {
                if (step.When is not { } when || when())
                    InsertModule(step.Id, step.Anchor, step.Fallback);
            }
            catch (Exception ex)
            {
                // 单批出错不影响后续批次：宁可少补一个模块，也别让整段迁移中断
                Log($"补侧边栏模块失败｜模块={step.Id}｜版本={step.Revision}｜{ex.Message}");
            }

            Current.SidebarModulesRevision = step.Revision;
            changed = true;
        }

        // 标记必须落盘，否则下次启动又会"补"一遍，用户删了也白删
        if (changed) Save();
    }

    /// <summary>rev8 的附加条件：用户确实添加过快捷应用。</summary>
    private bool HasPinnedApps() => Current.PinnedApps is { Count: > 0 };

    /// <summary>模块的摆放规则。取代原先九段各写一遍的「FindIndex + Insert / Add」四行样板。</summary>
    private enum Placement
    {
        /// <summary>插在最前面（等同原先的 <c>list.Insert(0, id)</c>）。</summary>
        AtStart,

        /// <summary>追加到末尾（等同原先的 <c>list.Add(id)</c>）。</summary>
        Append,

        /// <summary>插在第一个「讲台动作类」模块之前；没有动作类就追加。</summary>
        BeforeFirstAction,
    }

    /// <summary>
    /// 按规则把模块 id 插进用户当前的侧边栏清单（幂等：已在清单里就什么都不做）。
    ///
    /// <para>
    /// <paramref name="anchor"/> 非空时优先「插在锚点之后」；锚点在清单里找不到（用户把它删了）
    /// 就退回 <paramref name="fallback"/>。这个"退回哪"必须由调用方逐条给出 ——
    /// rev2 与 rev9 的备用落位不同（前者动作类之前、后者末尾），不能共用一个默认值。
    /// </para>
    /// </summary>
    private void InsertModule(string id, string? anchor, Placement fallback)
    {
        var list = (Current.SidebarModuleIds ?? Array.Empty<string>()).ToList();
        if (list.Contains(id)) return;

        // 锚点优先
        if (anchor is not null)
        {
            var at = list.IndexOf(anchor);
            if (at >= 0)
            {
                list.Insert(at + 1, id);
                Current.SidebarModuleIds = list.ToArray();
                return;
            }
        }

        switch (fallback)
        {
            case Placement.AtStart:
                list.Insert(0, id);
                break;

            case Placement.Append:
                list.Add(id);
                break;

            case Placement.BeforeFirstAction:
                {
                    var at = FirstActionIndex(list);
                    if (at < 0) list.Add(id); else list.Insert(at, id);
                    break;
                }
        }

        Current.SidebarModuleIds = list.ToArray();
    }

    /// <summary>第一个「讲台动作类」模块在清单里的下标；没有则返回 -1。</summary>
    private static int FirstActionIndex(List<string> list)
        => list.FindIndex(id => Data.SidebarModules.Find(id)?.Kind == Data.SidebarModuleKinds.Action);

    /// <summary>
    /// 宽容读取：用 FileShare.ReadWrite 打开。
    /// 默认的 File.ReadAllText 只给 FileShare.Read，安全软件正在扫这个文件时会直接抛异常，
    /// 然后就被当成"设置坏了"退回默认值 —— 这个失败太容易发生了。
    ///
    /// <para>
    /// ⛔ 不要再写成 <c>if (!File.Exists(p)) return null;</c> 再 Open 的两步式：
    ///    那是 TOCTOU —— 文件在这两步之间消失（另一实例 File.Replace、清理工具）时
    ///    <see cref="FileNotFoundException"/> 会冒到 <see cref="Load"/> 的通用 catch，
    ///    把 <c>_loadFailed</c> 置真，于是**这一整次运行都不再落盘**，用户改设置毫无反应。
    ///    这里直接 Open，按异常种类判定「没有这个文件」。
    /// </para>
    /// </summary>
    private string? ReadTolerant() => ReadTolerant(FilePath);

    /// <summary>同 <see cref="ReadTolerant()"/>，但读指定文件（恢复 .bak 时也要走同一条宽容路径）。</summary>
    private static string? ReadTolerant(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs);
            return reader.ReadToEnd();
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public void Save()
    {
        lock (_saveGate)
        {
            SaveCore();
        }
    }

    /// <summary>
    /// 整份换成新的设置并落盘（设置迁移导入用，自上游 dv1.2.3-insider1.1 移植）。
    /// <para>
    /// ⚠️ 只有 <see cref="ConfigMigration"/> 该调它：其余地方一律改 <see cref="Current"/> 再 Save，
    /// 整份替换会把调用方没准备的那部分一起换掉。
    /// </para>
    /// </summary>
    public void Replace(AppSettings settings)
    {
        Current = settings ?? throw new ArgumentNullException(nameof(settings));
        Save();
    }

    private void SaveCore()
    {
        try
        {
            // 上次没读成功：写盘前再试一次。读得到说明文件其实是好的，先用它覆盖内存，
            // 免得把用户的旧设置冲掉；还是读不到就这轮先不写。
            if (_loadFailed)
            {
                try
                {
                    var existing = ReadTolerant();
                    if (existing is not null)
                    {
                        var saved = JsonSerializer.Deserialize<AppSettings>(existing, JsonOpts);
                        // ⚠️ 不能直接 Current = saved：启动后用户可能已经改过设置（比如刚切的主题），
                        //    直接换掉就把这些改动吞了。以旧存档为底，只把「与默认值不同」的字段盖上去。
                        if (saved is not null) Current = MergePendingOnto(saved);
                        _loadFailed = false;
                    }
                }
                catch
                {
                    Log("设置文件仍然读不到，跳过本次保存");
                    return;
                }
            }

            Directory.CreateDirectory(Dir);

            // 原子替换：先写临时文件，再整体换过去。
            // 直接 File.WriteAllText 会**先截断原文件**，写到一半断电 / 崩溃就留下半截 JSON，
            // 下次启动直接解析失败、设置全丢 —— 这个窗口必须堵掉。
            // 快照式序列化：一次性把 Current 固化成字符串，再写临时文件。
            // ⚠️ Save 已持有 _saveGate，但改 Current 的 UI 线程不持这把锁；集合恰在遍历期间被改动
            //    会抛 InvalidOperationException，被外层 catch 吞成「保存设置失败」丢掉本次全部改动。
            //    这里只在锁内有限重试取快照，绝不等待 UI 线程（Save 可能正由 UI 线程调用，等它会死锁）。
            string json = "";
            for (var attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    json = JsonSerializer.Serialize(Current, JsonOpts);
                    break;
                }
                catch (InvalidOperationException)
                {
                    if (attempt == 3) throw;
                    System.Threading.Thread.Sleep(10);
                }
            }
            // ⚠️ 临时文件名必须**每次唯一**：`_saveGate` 只串行化本进程；便携版/更新器会在
            //    同一用户下起第二个实例，两个进程共用同一个 `settings.json.tmp` 就会互相截断，
            //    然后 File.Replace 把半截 JSON 换到正式文件上 —— 用户设置直接清空。
            //    （同一个坑 Ledger 已经踩过并按 GUID 命名修掉了，这里照同一套做法。）
            var tmp = FilePath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                File.WriteAllText(tmp, json);

                if (File.Exists(FilePath))
                {
                    // File.Replace 是原子的，并且会保留一份 .bak（出问题时可人工找回）
                    File.Replace(tmp, FilePath, FilePath + ".bak", ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tmp, FilePath);
                }
            }
            catch
            {
                // 中途失败要把自己的临时文件收掉，否则每次失败都在数据目录里留一份残渣
                try { File.Delete(tmp); } catch (Exception __ex) { AppLog.Catch("svc", "SettingsStore", __ex, LogLevel.Debug); }
                throw;
            }
        }
        catch (Exception ex)
        {
            // 设置写失败不影响主流程
            Log("保存设置失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 把内存里「改过的」设置合并到刚读回来的旧存档上（读盘失败后的补救路径）。
    /// 判据是「与 <see cref="AppSettings"/> 的默认值不同」—— 读盘失败时 Current 就是默认值，
    /// 所以不同的那些字段只可能是用户后来改的。合并失败就保守地用旧存档。
    /// </summary>
    private AppSettings MergePendingOnto(AppSettings saved)
    {
        try
        {
            var defaults = JsonSerializer.SerializeToNode(new AppSettings(), JsonOpts)!.AsObject();
            var pending = JsonSerializer.SerializeToNode(Current, JsonOpts)!.AsObject();
            var target = JsonSerializer.SerializeToNode(saved, JsonOpts)!.AsObject();

            foreach (var (key, value) in pending)
            {
                // .NET 6 没有 JsonNode.DeepEquals / DeepClone，比较/复制都走一次 JSON 文本
                if (string.Equals(value?.ToJsonString(), defaults[key]?.ToJsonString(),
                        StringComparison.Ordinal))
                    continue;
                target[key] = value is null ? null : System.Text.Json.Nodes.JsonNode.Parse(value.ToJsonString());
            }

            return target.Deserialize<AppSettings>(JsonOpts) ?? saved;
        }
        catch (Exception ex)
        {
            Log("合并设置失败，沿用旧存档: " + ex.Message);
            return saved;
        }
    }

    private void KeepCorruptCopy()
    {
        try
        {
            if (File.Exists(FilePath))
                File.Copy(FilePath, FilePath + ".bad", overwrite: true);
        }
        catch
        {
            // 留不下副本也不能影响启动
        }
    }

    /// <summary>
    /// 主存档解析失败时，用 <c>settings.json.bak</c> 顶上（自上游 dv1.2.3-insider1.2 移植）。
    ///
    /// <para>
    /// <see cref="SaveCore"/> 每次都是 <c>File.Replace(tmp, FilePath, FilePath + ".bak")</c> 落盘，
    /// 所以 <c>.bak</c> 恒为**上一次写完的完好内容**。主文件因为断电 / 磁盘满 / 手工编辑
    /// 变成半截 JSON 时，这份备份就是用户全部设置的最后一道保险。
    /// </para>
    ///
    /// <para>
    /// 恢复到内存后立刻重写一次主文件：否则下次启动还会再走一遍恢复流程，而用户这期间
    /// 新改的设置要等下一次 Save 才落地。重写放在 <c>_loadFailed = false</c> 之后由调用方触发，
    /// 这里只负责把内容读出来。
    /// </para>
    /// </summary>
    /// <returns>备份可用并成功解析时返回 true。</returns>
    private bool TryRestoreFromBackup()
    {
        var backup = FilePath + ".bak";
        try
        {
            // ⛔ 必须走 ReadTolerant：.bak 就在 .json 旁边，同样会被安全软件实时扫描占用。
            //    这里若是 File.ReadAllText（只给 FileShare.Read），恢复会以 IOException 失败，
            //    然后落回 new AppSettings() —— 用户全部设置静默清零。
            //    这个失败模式正是 ReadTolerant 存在的理由（见 Load 里的注释），恢复路径不能例外。
            var json = ReadTolerant(backup);
            if (json is null) return false;

            var restored = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts);
            if (restored is null) return false;

            Current = restored;
            Log("设置文件损坏，已从 settings.json.bak 恢复上一份完好设置");
            return true;
        }
        catch (Exception ex)
        {
            Log($"设置备份也读不出来，退回默认值: {ex.Message}");
            return false;
        }
    }

    /// <summary>settings.log 的大小上限（256 KB）。超出就只保留最后一段。</summary>
    /// <remarks>
    /// 为什么要设上限：这份日志**不走** <see cref="LogHome"/> 的会话目录与保留策略，
    /// 而是从安装那天起一直追加。教室机一开一学期，每次迁移 / 每次保存失败都写一行，
    /// 又没有轮转 —— 属于「没人清、没人看、只涨不跌」的文件。
    /// 256 KB 足够容纳几千行诊断信息，超出后按「留后一半」截断，不引入额外文件。
    /// </remarks>
    private const long LogMaxBytes = 256 * 1024;

    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var path = Path.Combine(Dir, "settings.log");

            // 先判大小再追加：小文件只多一次 stat，代价可以忽略
            try
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length > LogMaxBytes) TrimLog(path);
            }
            catch { /* 量不到大小就照常写，别因为日志把设置流程带崩 */ }

            File.AppendAllText(path, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] {message}\n");
        }
        catch
        {
            // 日志写不进去就算了
        }
    }

    /// <summary>把超限的 settings.log 截成「后一半」，只留最近的记录。</summary>
    private static void TrimLog(string path)
    {
        try
        {
            var all = File.ReadAllLines(path);
            var keep = all.Length / 2;
            if (keep <= 0) { File.WriteAllText(path, ""); return; }

            var sb = new StringBuilder();
            sb.Append("[日志已按大小上限截断，以下为最近记录]\n");
            for (var i = keep; i < all.Length; i++) sb.Append(all[i]).Append('\n');
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }
        catch { /* 截断失败就让它继续涨，不能因此丢了本次这条记录 */ }
    }
}
