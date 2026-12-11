using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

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
    /// Save 会被 UI 线程和各种后台任务同时调用（主题切换、下载完成、语言设置……），
    /// 而它共用同一个 <c>settings.json.tmp</c>。两路同时写同一个临时文件会互相截断/占用，
    /// 轻则本次保存失败，重则把半个 JSON 换到正式文件上。整段串行化。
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
    ///   · revision 1（音量调节）：插在讲台动作类前面（工具 → 音量 → 动作），不打断用户已经排好的顺序；
    ///   · revision 2（屏幕亮度）：紧挨着音量后面放（这俩是一对儿），
    ///     用户如果自己把音量删了，就还是插在动作类前面。
    /// </summary>
    private void EnsureNewSidebarModules()
    {
        var changed = false;

        if (Current.SidebarModulesRevision < 1)
        {
            try
            {
                var list = (Current.SidebarModuleIds ?? Array.Empty<string>()).ToList();

                if (!list.Contains("volume"))
                {
                    var at = list.FindIndex(id => Data.SidebarModules.Find(id)?.Kind == Data.SidebarModuleKinds.Action);
                    if (at < 0) list.Add("volume");
                    else list.Insert(at, "volume");
                    Current.SidebarModuleIds = list.ToArray();
                }
            }
            catch (Exception ex)
            {
                Log($"补侧边栏新模块失败: {ex.Message}");
            }

            Current.SidebarModulesRevision = 1;
            changed = true;
        }

        if (Current.SidebarModulesRevision < 2)
        {
            try
            {
                var list = (Current.SidebarModuleIds ?? Array.Empty<string>()).ToList();

                if (!list.Contains("brightness"))
                {
                    var at = list.IndexOf("volume");                       // 有音量就跟它并排
                    if (at >= 0) list.Insert(at + 1, "brightness");
                    else
                    {
                        at = list.FindIndex(id => Data.SidebarModules.Find(id)?.Kind == Data.SidebarModuleKinds.Action);
                        if (at < 0) list.Add("brightness");
                        else list.Insert(at, "brightness");
                    }
                    Current.SidebarModuleIds = list.ToArray();
                }
            }
            catch (Exception ex)
            {
                Log($"补侧边栏新模块失败: {ex.Message}");
            }

            Current.SidebarModulesRevision = 2;
            changed = true;
        }

        if (Current.SidebarModulesRevision < 3)
        {
            // revision 3（虚拟键盘）：放在讲台动作类最前面 —— 键盘是上课最常用的那一下。
            try
            {
                var list = (Current.SidebarModuleIds ?? Array.Empty<string>()).ToList();

                if (!list.Contains("keyboard"))
                {
                    var at = list.FindIndex(id => Data.SidebarModules.Find(id)?.Kind == Data.SidebarModuleKinds.Action);
                    if (at < 0) list.Add("keyboard");
                    else list.Insert(at, "keyboard");
                    Current.SidebarModuleIds = list.ToArray();
                }
            }
            catch (Exception ex)
            {
                Log($"补侧边栏新模块失败: {ex.Message}");
            }

            Current.SidebarModulesRevision = 3;
            changed = true;
        }

        if (Current.SidebarModulesRevision < 4)
        {
            // revision 4（文件快搜）：插在工具类最后、讲台动作类最前，
            // 跟「图片取色 / 编码」这些一次性工具排在一起。
            try
            {
                var list = (Current.SidebarModuleIds ?? Array.Empty<string>()).ToList();

                if (!list.Contains("file-search"))
                {
                    var at = list.FindIndex(id => Data.SidebarModules.Find(id)?.Kind == Data.SidebarModuleKinds.Action);
                    if (at < 0) list.Add("file-search");
                    else list.Insert(at, "file-search");
                    Current.SidebarModuleIds = list.ToArray();
                }
            }
            catch (Exception ex)
            {
                Log($"补侧边栏新模块失败: {ex.Message}");
            }

            Current.SidebarModulesRevision = 4;
            changed = true;
        }

        // ⚠️ rev5（自上游 dv1.2.3-insider1.1 移植）：补入「二维码分享」侧边栏模块。
        //    ⛔ 迁移逻辑一次改不到位就补一个号，别指望重跑 —— 存档里已经记成 4 的用户
        //    不会再进 rev4 那段，改 rev4 是白改（上游在同一件事上返工过一次，见 AGENTS.md §1.6）。
        if (Current.SidebarModulesRevision < 5)
        {
            try
            {
                var list = (Current.SidebarModuleIds ?? Array.Empty<string>()).ToList();

                if (!list.Contains("tool-qrcode"))
                {
                    // 摆在学科工具之后、动作按钮之前：它跟学科工具一样是「单开一扇小窗」的用法
                    var at = list.FindIndex(id => Data.SidebarModules.Find(id)?.Kind == Data.SidebarModuleKinds.Action);
                    if (at < 0) list.Add("tool-qrcode");
                    else list.Insert(at, "tool-qrcode");
                    Current.SidebarModuleIds = list.ToArray();
                }
            }
            catch (Exception ex)
            {
                Log($"补侧边栏二维码分享模块失败: {ex.Message}");
            }

            Current.SidebarModulesRevision = 5;
            changed = true;
        }

        // ⚠️ rev6（自上游 dv1.2.3-insider1.1 移植）：补入「Markdown 工具」侧边栏模块。
        //    与 rev5 同理，必须单开一个号 —— 已经记成 5 的存档不会再进 rev5 那段。
        if (Current.SidebarModulesRevision < 6)
        {
            try
            {
                var list = (Current.SidebarModuleIds ?? Array.Empty<string>()).ToList();

                if (!list.Contains("tool-markdown"))
                {
                    var at = list.FindIndex(id => Data.SidebarModules.Find(id)?.Kind == Data.SidebarModuleKinds.Action);
                    if (at < 0) list.Add("tool-markdown");
                    else list.Insert(at, "tool-markdown");
                    Current.SidebarModuleIds = list.ToArray();
                }
            }
            catch (Exception ex)
            {
                Log($"补侧边栏 Markdown 模块失败: {ex.Message}");
            }

            Current.SidebarModulesRevision = 6;
            changed = true;
        }

        // ⚠️ rev7（自上游 dv1.2.3-insider1.2 移植）：补入「自由视角」侧边栏模块。
        //    同上，必须单开一个号。
        if (Current.SidebarModulesRevision < 7)
        {
            try
            {
                var list = (Current.SidebarModuleIds ?? Array.Empty<string>()).ToList();

                if (!list.Contains("free-view"))
                {
                    var at = list.FindIndex(id => Data.SidebarModules.Find(id)?.Kind == Data.SidebarModuleKinds.Action);
                    if (at < 0) list.Add("free-view");
                    else list.Insert(at, "free-view");
                    Current.SidebarModuleIds = list.ToArray();
                }
            }
            catch (Exception ex)
            {
                Log($"补侧边栏自由视角模块失败: {ex.Message}");
            }

            Current.SidebarModulesRevision = 7;
            changed = true;
        }

        // ⚠️ rev8（自上游 insider1.4 rev14 对齐）：补入「快捷应用」侧边栏模块。
        //    老存档里已经添加过快捷应用、但清单里没有 pinned-apps（那个年代本地还没有
        //    SidebarModuleKinds.Pinned，插入是悬空 id，见 SidebarAppsPage.AfterPinnedChanged 的旧注释）
        //    —— 现在模块存在了，照上游 rev14 的写法插在最前面；没添加过应用的不补，
        //    侧边栏位置很贵，空栏不占位。
        if (Current.SidebarModulesRevision < 8)
        {
            try
            {
                var list = (Current.SidebarModuleIds ?? Array.Empty<string>()).ToList();
                if (Current.PinnedApps is { Count: > 0 } && !list.Contains("pinned-apps"))
                {
                    list.Insert(0, "pinned-apps");
                    Current.SidebarModuleIds = list.ToArray();
                }
            }
            catch (Exception ex)
            {
                Log($"补侧边栏快捷应用模块失败: {ex.Message}");
            }

            Current.SidebarModulesRevision = 8;
            changed = true;
        }

        // ⚠️ rev9（自上游 insider1.5 rev19 对齐）：补入「重启资源管理器」侧边栏模块。
        //    上游把新模块按 revision 补给老存档；本地照同一机制插在 explorer 之后
        //    （上游 0f0f2d4 的对应段落）。已有该模块的不动，用户删了也尊重（revision 挡重跑）。
        if (Current.SidebarModulesRevision < 9)
        {
            try
            {
                var list = (Current.SidebarModuleIds ?? Array.Empty<string>()).ToList();
                if (!list.Contains("restart-explorer"))
                {
                    var at = list.FindIndex(id => id == "explorer");
                    if (at < 0) list.Add("restart-explorer");
                    else list.Insert(at + 1, "restart-explorer");
                    Current.SidebarModuleIds = list.ToArray();
                }
            }
            catch (Exception ex)
            {
                Log($"补侧边栏重启资源管理器模块失败: {ex.Message}");
            }

            Current.SidebarModulesRevision = 9;
            changed = true;
        }

        // 标记必须落盘，否则下次启动又会"补"一遍，用户删了也白删
        if (changed) Save();
    }

    /// <summary>
    /// 宽容读取：用 FileShare.ReadWrite 打开。
    /// 默认的 File.ReadAllText 只给 FileShare.Read，安全软件正在扫这个文件时会直接抛异常，
    /// 然后就被当成"设置坏了"退回默认值 —— 这个失败太容易发生了。
    /// </summary>
    private string? ReadTolerant()
    {
        if (!File.Exists(FilePath)) return null;

        using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(fs);
        return reader.ReadToEnd();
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
            var tmp = FilePath + ".tmp";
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
            if (!File.Exists(backup)) return false;

            var json = File.ReadAllText(backup);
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

    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.AppendAllText(Path.Combine(Dir, "settings.log"),
                $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] {message}\n");
        }
        catch
        {
            // 日志写不进去就算了
        }
    }
}
