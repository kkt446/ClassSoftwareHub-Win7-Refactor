// 本文件移植自 ClassSlideSync（MIT License, Copyright (c) 2026 kkt446），原项目见 NOTICE.md。
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    /// <summary>One recorded slideshow session -- one lesson's progress through one deck.</summary>
    public sealed class SessionRecord
    {
        public string FilePath { get; set; } = "";   // original path as reported by the suite
        public string StartedAt { get; set; } = "";  // local time, ISO-ish
        public string EndedAt { get; set; } = "";
        public int StartSlide { get; set; }
        public int EndSlide { get; set; }
        public int SlideCount { get; set; }
        public string Fingerprint { get; set; } = ""; // changes when the deck is edited
        public int Seconds { get; set; }
        public string Subject { get; set; } = "";    // the ClassIsland subject, when we know it
        public string LessonName { get; set; } = ""; // the time point's name, when we know it

        // 2026-10-24 功能3：历史里要能看出"是哪一节课记的"，所以把课表读数一起存下来。
        // 老台账里没有这三个字段，System.Text.Json 读不到就留默认值（0 / null），
        // 不能让 Load() 因此进 catch —— 那会把整本台账改名成 .corrupt 再清空。
        public int Weekday { get; set; }             // 1 = 周一 … 7 = 周日，0 = 不知道（老记录）
        public int Period { get; set; }              // 当天第几节（1 起），0 = 数不出来（课间/没排课）
        public string PeriodName { get; set; } = ""; // 时段的自己的名字（课间名/午休…），没有就是空
    }

    /// <summary>
    /// Where the deck was left last time, plus enough history to explain it.
    ///
    /// The fingerprint exists because page numbers drift: if the teacher inserts a slide
    /// before the one they stopped on, "slide 17" silently becomes a different slide. We
    /// keep the fingerprint of the deck as it was when the page was recorded, so the card can
    /// say "this file changed since then" instead of jumping to a confidently wrong page.
    /// </summary>
    public sealed partial class Ledger
    {
        readonly string dir;
        readonly string fileName;

        /// <summary>
        /// The ledger lives in the plugin's own config folder, which ClassIsland creates and
        /// backs up. It must never live in the plugin install folder: that gets replaced on
        /// update. Tests redirect it through <see cref="SyncSettings.DataFolder"/>.
        /// </summary>
        /// <summary>
        /// 反序列化用的无参构造。没有它 System.Text.Json 会因为找不到公开无参构造而抛异常，
        /// Load() 的 catch 又把异常吞掉 → 每次启动都读到一本空台账（老师会看到“没有记录”）。
        /// </summary>
        public Ledger() : this("data") { }

        public Ledger(string dataFolder)
        {
            dir = string.IsNullOrWhiteSpace(dataFolder) ? "data" : Path.GetFullPath(dataFolder);
            fileName = Path.Combine(dir, "ledger.json");
        }

        public string Root { get { return dir; } }

        /// <summary>
        /// 保护 <see cref="ByFile"/> 这本字典、以及里面每个 List 的结构（加键/删键/Add/RemoveAll）。
        ///
        /// 为什么需要它：写方只有引擎线程，读方却有三条 ——
        ///   · 服务线程的定时推送（每 2 秒 PushCheapState → SessionEngine.Push → BuildState
        ///     → Last/Count/Recent/FindByName/FindByFingerprint + CardFileList.Build）；
        ///   · 卡片被点击时的 UI 线程（RequestJump → SetStatus → Push，同一条路径）；
        ///   · 服务线程的 Prune()（删记录、删键）。
        /// 不加锁的真实现象有两个，都是"偶发、现场没法复现"的那种：
        ///   1. 枚举撞上结构变化 → InvalidOperationException「Collection was modified」。
        ///      从 SetStatus 抛出去会直接打断卡片的点击处理；从后台推送抛出去，那一次刷新
        ///      就静默少了。
        ///   2. Save() 里 JsonSerializer 正枚举 List，引擎线程刚好 Add 了一条（List 的版本号
        ///      一变，枚举器立刻抛）→ 整次落盘被 catch 吞掉：内存里有、ledger.json 上没有，
        ///      重启后那节课的记录就没了。
        /// 锁顺序固定为 saveLock → Sync（Save 先拿 saveLock 再拿 Sync；Prune 先改内存、
        /// 出了 Sync 才进 Save），两条线程不会反向持锁互等。锁只保护内存结构，
        /// 读写文件都放在 Sync 之外做。
        /// </summary>
        internal readonly object Sync = new object();

        Dictionary<string, List<SessionRecord>> byFile = new Dictionary<string, List<SessionRecord>>();

        /// <summary>
        /// 台账本体：键是 <see cref="Key"/> 归出来的桶名，值是按写入顺序排的记录。
        ///
        /// 加键/删键一律换成一本新字典（见 Add/Adopt/Prune），不在旧字典上就地改：
        /// Automation\UnfinishedDecks.cs、Services\SlideSyncService.cs、Ui\ControlPanel.axaml.cs
        /// 都直接 <c>foreach (ledger.ByFile)</c> 遍历（它们拿不到这把锁，也不该为了读一条记录
        /// 去改别人的线程模型）。换字典能让这些遍历永远踩不到结构变化，最多少看一条刚出现的记录。
        /// </summary>
        public Dictionary<string, List<SessionRecord>> ByFile
        {
            get { lock (Sync) return byFile; }
            set { lock (Sync) byFile = value ?? new Dictionary<string, List<SessionRecord>>(); }
        }

        /// <summary>这次没能读成磁盘上的台账（IO 失败或真损坏）。只读模式下永不覆盖它。</summary>
        bool readOnly;

        public static Ledger Load(string dataFolder)
        {
            var l = new Ledger(dataFolder);
            string json;
            try
            {
                if (!File.Exists(l.fileName)) return l;
                json = File.ReadAllText(l.fileName, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                // 读不到 ≠ 文件坏了。多开、杀软扫描、网盘/同步盘瞬时锁文件抛的都是 IO 异常；
                // 旧代码在同一段 catch 里也走「改名 + 空台账」，紧随其后的 Save 会把真数据整本覆盖，
                // 讲了一学期的历史就这么没了。IO 失败一律当作「这次先不读」，并禁止本次运行写盘。
                l.readOnly = true;
                l.Log("ledger load failed (io): " + ex.GetType().Name + " " + ex.Message
                    + " -- 本次不覆盖台账文件");
                return l;
            }
            try
            {
                var loaded = JsonSerializer.Deserialize<Ledger>(json);
                if (loaded != null && loaded.ByFile != null) l.ByFile = loaded.ByFile;
                else if (json.Trim().Length > 0) throw new JsonException("deserialized to null");
            }
            catch (Exception ex)
            {
                l.Log("ledger load failed (parse): " + ex.GetType().Name + " " + ex.Message);
                l.QuarantineCorrupt();
            }
            return l;
        }

        /// <summary>
        /// 把坏台账改名留档。名字带毫秒：旧代码只精确到秒，同一秒内触发两次时 File.Move 撞名失败，
        /// 被空 catch 吞掉后坏文件留在原位、紧接着被 Save 覆盖。改名失败就退成只读模式。
        /// </summary>
        void QuarantineCorrupt()
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            for (int i = 0; i < 4; i++)
            {
                try
                {
                    if (!File.Exists(fileName)) return;
                    string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", inv);
                    string target = fileName + ".corrupt-" + stamp
                        + (i == 0 ? "" : "-" + i.ToString(inv));
                    if (File.Exists(target)) continue;
                    File.Move(fileName, target);
                    Log("ledger quarantined: " + Path.GetFileName(target));
                    return;
                }
                catch (Exception ex)
                {
                    Log("ledger quarantine failed: " + ex.GetType().Name + " " + ex.Message);
                    readOnly = true;
                    return;
                }
            }
            readOnly = true;
            Log("ledger quarantine failed: name collision, staying read-only");
        }

        static readonly object saveLock = new object();

        public void Save()
        {
            if (readOnly)
            {
                Log("ledger save skipped (read-only: 上次加载失败，不能覆盖磁盘上的台账)");
                return;
            }
            // saveLock 守"同一进程内两次落盘交错"；跨进程靠下面每次落盘一个独一无二的临时文件名。
            // 顺序固定 saveLock → Sync，和 Prune 的顺序一致（Prune 不持 Sync 调 Save）。
            lock (saveLock)
            {
                string json;
                try
                {
                    // 序列化必须和 Add/Adopt/Prune 互斥：JsonSerializer 枚举 List/Dictionary 时
                    // 结构一变就抛 InvalidOperationException，整次落盘白做（内存有、盘上没有）。
                    lock (Sync)
                        json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
                }
                catch (Exception ex)
                {
                    // 以前这里是 catch (Exception __ex) { AppLog.Catch("ppt", "课件台账", __ex, LogLevel.Debug); }，连序列化失败都是无声的。至少在 app.log 留一条：
                    // 老师报"记录丢了"时，才能分清是根本没写下去、还是被别的实例覆盖了。
                    Log("ledger save failed (serialize): " + ex.GetType().Name + " " + ex.Message);
                    return;
                }
                // 临时文件名必须每次唯一：旧代码恒用 ledger.tmp，两个实例（或多开的教学端）
                // 交错时，A 的 File.Replace 会把 B 写了一半的内容换装成 ledger.json，
                // B 自己的 Replace 又因目标被换走抛 FileNotFoundException，两次落盘全废。
                string tmp = Path.Combine(dir, "ledger."
                    + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp");
                try
                {
                    Directory.CreateDirectory(dir);
                    // Write-then-rename: an interrupted save must not leave a half-written ledger.
                    File.WriteAllText(tmp, json, new UTF8Encoding(false));
                    try
                    {
                        if (File.Exists(fileName)) File.Replace(tmp, fileName, null);
                        else File.Move(tmp, fileName);
                    }
                    catch (FileNotFoundException)
                    {
                        // 另一个实例刚好把 ledger.json 挪走/删掉：Replace 要求目标存在，退成 Move。
                        File.Move(tmp, fileName);
                    }
                }
                catch (Exception ex)
                {
                    // 磁盘满、目标被别的程序独占、ledger.json 被设成只读 —— 这些都会让这次落盘
                    // 失败而内存里一切正常，重启后整本台账回到上一次成功的状态。留日志是唯一线索。
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception __ex) { AppLog.Catch("ppt", "课件台账", __ex, LogLevel.Debug); }
                    Log("ledger save failed (write): " + ex.GetType().Name + " " + ex.Message);
                }
            }
        }

        public void Log(string message)
        {
            // 统一写到 CSH 自己的 app.log，不要把日志散落到数据目录里。
            try { ClassSoftwareHub.Desktop.Core.AppLog.Info("ppt-resume", message); } catch (Exception __ex) { AppLog.Catch("ppt", "课件台账", __ex, LogLevel.Debug); }
        }

        public static string Key(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            string t = path.Trim();
            // 「希沃:课件名」是插件自己造的伪键，不是磁盘路径：交给 GetFullPath 会按进程当前
            // 目录拼出一个和启动方式有关的假键（真实台账里出现过
            // …\classisland\app-2.1.0.1-0\希沃:csp-seewo-test）。换个启动目录就再也查不到这份
            // 课件的记录，卡片上的「历史 · N 次」入口会直接消失。伪键必须原样保存。
            if (t.StartsWith(SeewoBridge.KeyPrefix, StringComparison.Ordinal)) return t.ToLowerInvariant();
            try { return Path.GetFullPath(t).TrimEnd('\\').ToLowerInvariant(); }
            catch { return t.ToLowerInvariant(); }
        }

        /// <summary>
        /// 台账里实际存放这条记录的桶名。<see cref="Key"/> 以前把伪键拼上了进程当前目录，老台账
        /// 里就留着那种键；精确查不到时再按“以伪键结尾”回头找一次，找到哪个桶就继续写进那个桶，
        /// 这样升级后旧记录照样看得见，也不会把同一份课件的历史拆成两半。
        /// </summary>
        string Bucket(string path)
        {
            // 这里要遍历整本字典，是最容易撞上并发加键的地方（见 Sync 的注释）。
            lock (Sync)
            {
                string k = Key(path);
                if (k.Length == 0 || byFile.ContainsKey(k)) return k;
                string suffix = "\\" + k;
                // 旧版本保存“裸文件名”时，Key() 会用当时的进程工作目录把名字补成绝对路径
                // （例如 …\app-2.1.0.1-0\演示文稿1）。那个工作目录现在无从得知，
                // 只能退一步按相对路径尾部认领；否则这批旧记录永远读不出来（页数、历史全丢）。
                string bare = "";
                string raw = (path ?? "").Trim();
                // 只认「裸文件名」这种历史遗留（早期版本把演示文稿1 这种名字直接当键存过）。
                // 带目录的相对路径不再参与后缀匹配：否则 …\A\第3课.pptx 的查询会认领 …\B\第3课.pptx
                // 那个桶，两份不同课件从此共用一本台账。
                if (raw.Length > 0 && !Path.IsPathRooted(raw) &&
                    raw.IndexOf('\\') < 0 && raw.IndexOf('/') < 0 &&
                    !raw.StartsWith(SeewoBridge.KeyPrefix, StringComparison.Ordinal))
                {
                    bare = "\\" + raw.Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
                    if (bare == "\\") bare = "";
                }
                string bestKey = k;
                List<SessionRecord>? best = null;
                foreach (var kv in byFile)
                {
                    bool hit = kv.Key.EndsWith(suffix, StringComparison.Ordinal) ||
                               (bare.Length > 0 && kv.Key.EndsWith(bare, StringComparison.Ordinal));
                    if (!hit) continue;
                    var list = kv.Value;
                    if (list == null || list.Count == 0) continue;
                    var a = list[list.Count - 1];
                    var b = best == null ? null : best[best.Count - 1];
                    if (best == null || (a != null && (b == null ||
                        string.CompareOrdinal(a.StartedAt ?? "", b.StartedAt ?? "") > 0)))
                    {
                        best = list;
                        bestKey = kv.Key;
                    }
                }
                return bestKey;
            }
        }


    }
}
