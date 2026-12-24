// 本文件移植自 ClassSlideSync（MIT License, Copyright (c) 2026 kkt446），原项目见 NOTICE.md。
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    public sealed partial class Ledger
    {
        public SessionRecord? Last(string path)
        {
            lock (Sync)
            {
                var k = Bucket(path);
                if (k.Length == 0) return null;
                List<SessionRecord>? list;
                if (!byFile.TryGetValue(k, out list) || list == null || list.Count == 0) return null;
                return list[list.Count - 1];
            }
        }

        /// <summary>
        /// 这份课件最近几次讲到哪儿，新的在前。卡片上的“历史”面板只放得下几行，
        /// 所以这里按时间排完再截断，而不是直接取列表尾部——台账被手工改过或导入过时，
        /// 文件里的顺序未必等于时间顺序。
        /// </summary>
        public List<SessionRecord> Recent(string filePath, int max)
        {
            var result = new List<SessionRecord>();
            lock (Sync)
            {
                var k = Bucket(filePath);
                if (k.Length == 0 || max <= 0) return result;
                List<SessionRecord>? list;
                if (!byFile.TryGetValue(k, out list) || list == null) return result;

                // 跳到一条坏记录（没有结束页）比不跳更糟，先剔掉。
                var idx = new List<int>();
                for (int i = 0; i < list.Count; i++)
                {
                    var r = list[i];
                    if (r == null || r.EndSlide <= 0) continue;
                    idx.Add(i);
                }
                idx.Sort((x, y) =>
                {
                    int c = string.CompareOrdinal(list[y].StartedAt ?? "", list[x].StartedAt ?? "");
                    // 同一秒里记下的两条，后写入的是更新的那条。
                    return c != 0 ? c : y.CompareTo(x);
                });
                for (int i = 0; i < idx.Count && result.Count < max; i++) result.Add(list[idx[i]]);
            }
            return result;
        }

        /// <summary>这份课件在台账里的总记录数（历史入口上显示的 N，不截断）。</summary>
        public int Count(string filePath)
        {
            lock (Sync)
            {
                var k = Bucket(filePath);
                if (k.Length == 0) return 0;
                List<SessionRecord>? list;
                if (!byFile.TryGetValue(k, out list) || list == null) return 0;
                int n = 0;
                for (int i = 0; i < list.Count; i++) if (list[i] != null) n++;
                return n;
            }
        }

        /// <summary>
        /// The most recently started session across every deck. Needed when the plugin has just
        /// started (or the show has already ended) and there is no current file to look up by —
        /// the teacher still expects to see where they left off.
        /// </summary>
        public SessionRecord? Newest()
        {
            SessionRecord? best = null;
            lock (Sync)
            {
                foreach (var kv in byFile)
                {
                    var list = kv.Value;
                    if (list == null) continue;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var r = list[i];
                        if (r == null) continue;
                        if (best == null || string.CompareOrdinal(r.StartedAt ?? "", best.StartedAt ?? "") > 0) best = r;
                    }
                }
            }
            return best;
        }

        /// <summary>
        /// 只拿得到“文档名”（窗口标题里的，比如“测试课件.pptx”）时按文件名找最近一条记录。
        /// 2026-10-17 加：WPS 打开文件的头十几秒 COM 不回话，用标题里的名字就能立刻把卡片点亮。
        /// 同名不同目录时取最近用过的那份（老师刚打开的多半就是它）。
        /// </summary>
        public SessionRecord? FindByName(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return null;
            string want = fileName.Trim();
            SessionRecord? best = null;
            lock (Sync)
            {
                foreach (var kv in byFile)
                {
                    var list = kv.Value;
                    if (list == null) continue;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var r = list[i];
                        if (r == null || string.IsNullOrEmpty(r.FilePath)) continue;
                        string name;
                        try { name = Path.GetFileName(r.FilePath); } catch { name = r.FilePath; }
                        if (!string.Equals(name, want, StringComparison.OrdinalIgnoreCase)) continue;
                        if (best == null || string.CompareOrdinal(r.StartedAt ?? "", best.StartedAt ?? "") > 0)
                            best = r;
                    }
                }
            }
            return best;
        }

        /// <summary>
        /// 台账里所有记录的列表快照。列表本身是新的（记录对象仍是台账里那些），
        /// 任务 10 要扫"路径已经失效"的记录，不能直接拿 <see cref="ByFile"/> 的字典去遍历 ——
        /// 别的线程可能在同一个字典上换键。
        /// </summary>
        public List<SessionRecord> AllRecords()
        {
            var all = new List<SessionRecord>();
            lock (Sync)
            {
                foreach (var kv in byFile)
                {
                    var list = kv.Value;
                    if (list == null) continue;
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (list[i] != null) all.Add(list[i]);
                    }
                }
            }
            return all;
        }

        /// <summary>
        /// 按文件内容指纹找最近一条记录。课件被改名或挪了目录之后文件名对不上，
        /// 但内容没变 —— 页码仍然可信，历史也不该忽然消失。
        /// </summary>
        public SessionRecord? FindByFingerprint(string path)
        {
            // 指纹是纯文件读取（可能几百毫秒），放在锁外面算，别把引擎线程的落盘堵住。
            string fp = Fingerprint(path);
            if (fp.Length == 0) return null;
            SessionRecord? best = null;
            lock (Sync)
            {
                foreach (var kv in byFile)
                {
                    var list = kv.Value;
                    if (list == null) continue;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var r = list[i];
                        if (r == null || string.IsNullOrEmpty(r.Fingerprint) || r.Fingerprint != fp) continue;
                        if (best == null || string.CompareOrdinal(r.StartedAt ?? "", best.StartedAt ?? "") > 0) best = r;
                    }
                }
            }
            return best;
        }

        /// <summary>
        /// 功能7（2026-10-24）：找这一科「上次那份」课件，并且它没讲完、还在保留期内。
        /// 判据是这门课最近用过的那条记录（不是最近一条"没讲完"的）：老师上周用另一份
        /// 讲完了，这周不该还把更早那份没讲完的翻出来让他接着讲。
        /// 页数未知（SlideCount&lt;=0）或一页都没翻过（EndSlide&lt;=0）的记录不算，
        /// 否则预备态会写「上次停在第 0 页」。
        /// </summary>
        public SessionRecord? LastUnfinishedForSubject(string subject, int withinDays)
        {
            if (string.IsNullOrWhiteSpace(subject) || withinDays <= 0) return null;
            string want = subject.Trim();
            var cutoff = DateTime.Now.AddDays(-withinDays);

            SessionRecord? latest = null;
            lock (Sync)
            {
                foreach (var kv in byFile)
                {
                    var list = kv.Value;
                    if (list == null) continue;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var r = list[i];
                        if (r == null || string.IsNullOrEmpty(r.FilePath)) continue;
                        string subj = (r.Subject ?? "").Trim();
                        if (!string.Equals(subj, want, StringComparison.OrdinalIgnoreCase)) continue;
                        if (LastUsed(r) < cutoff) continue;
                        if (latest == null || string.CompareOrdinal(r.StartedAt ?? "", latest.StartedAt ?? "") > 0) latest = r;
                    }
                }
            }
            if (latest == null) return null;
            if (latest.SlideCount <= 0 || latest.EndSlide <= 0 || latest.EndSlide >= latest.SlideCount) return null;
            return latest;
        }

        public void Add(SessionRecord r)
        {
            if (r == null) return;
            lock (Sync)
            {
                // 写和读用同一个桶：老台账里伪键带着旧的进程目录，继续往那个桶里追加，
                // 历史才不会被拆成"升级前 8 条 + 升级后 N 条"两半。
                var k = Bucket(r.FilePath);
                if (k.Length == 0) return;
                List<SessionRecord>? list;
                if (!byFile.TryGetValue(k, out list) || list == null)
                {
                    list = new List<SessionRecord>();
                    // 新增一把键要换一本新字典，不能就地加（理由见 ByFile 的注释）：
                    // 另外三条线程正在 foreach 这本字典，就地加键会让它们立刻抛
                    // "Collection was modified"。
                    var next = new Dictionary<string, List<SessionRecord>>(byFile);
                    next[k] = list;
                    byFile = next;
                }
                list.Add(r);
                // Keep the file small: a term of lessons is plenty of history.
                const int keep = 200;
                if (list.Count > keep) list.RemoveRange(0, list.Count - keep);
            }
        }

        /// <summary>
        /// 改名/挪目录续接：把旧路径的整段历史迁到新路径名下。调用方先用
        /// <see cref="FindByFingerprint"/> 确认内容没变（课件真被编辑过就不该继承页码）。
        /// 2026-10-24 第二轮 F3：以前 BeginSession 对改名后的路径直接另起一条，同一份课件
        /// 在台账里拆成两条互不相干的记录，卡片也就不再提示"上次停在第 5 页"。
        /// </summary>
        internal bool Adopt(string oldPath, string newPath)
        {
            lock (Sync)
            {
                string oldKey = Bucket(oldPath);
                string newKey = Key(newPath);
                if (oldKey.Length == 0 || newKey.Length == 0 || oldKey == newKey) return false;

                List<SessionRecord>? moving;
                if (!byFile.TryGetValue(oldKey, out moving) || moving == null || moving.Count == 0) return false;

                List<SessionRecord>? dest;
                if (byFile.TryGetValue(newKey, out dest) && dest != null)
                {
                    dest.AddRange(moving);
                }
                else
                {
                    dest = moving;
                }
                // FilePath 也要改到新路径：卡片和历史面板靠它取显示名，不改会一直挂着旧文件名。
                // 先改对象、再发布新字典：发布之后另一个线程可能立刻按新键取这条记录。
                for (int i = 0; i < dest.Count; i++)
                {
                    if (dest[i] != null) dest[i].FilePath = newPath;
                }
                // 加 newKey + 删 oldKey 分两次就地改，会让别人的 foreach 抛
                // "Collection was modified"；一次换掉整本字典（理由见 ByFile 的注释）。
                var next = new Dictionary<string, List<SessionRecord>>(byFile);
                next[newKey] = dest;
                next.Remove(oldKey);
                byFile = next;
                return true;
            }
        }

        /// <summary>
        /// 任务 10（2026-10-25）：课件被移动/改名后，把旧路径的整段历史接到新路径上。
        /// 与 <see cref="Adopt"/> 的区别只在"多落一次盘、多记一行日志"，迁移语义完全一样：
        /// 调用方（<c>DeckRemap.Relink</c>）必须已经确认新文件就是同一份课件。
        /// 返回 true 表示台账里确实有这段历史并且已经迁过去了。
        /// </summary>
        public bool Relink(string oldPath, string newPath)
        {
            if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath)) return false;
            try
            {
                if (!Adopt(oldPath, newPath)) return false;
                Save();
                Log("relink: history moved " + DisplayName(oldPath) + " -> " + DisplayName(newPath));
                return true;
            }
            catch (Exception ex)
            {
                Log("relink failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 历史保留期清理。**2026-11-11 用户第 7 条：缓存区不自动清空** —— 本方法现在恒为 no-op。
        /// 课件记录（含「已讲到最后一页」这种状态，见功能 6）要一直留着，老师下次打开才认得回来；
        /// 按时间自动删会让这些记忆过几周就消失。想清的人走手动清空（<see cref="RemoveMany"/> /
        /// 自动化「清空课件历史」），那条路不受影响。
        /// 保留签名与返回值（清掉条数，恒 0）是为了让既有调用点（启动/每日/设置变更）不用改。
        /// </summary>
        public int Prune(int retentionDays)
        {
            return 0;
        }

        /// <summary>
        /// 删掉若干份课件的记录（控制面板「管理」里用）。参数可以是台账键（希沃伪键）或文件路径，
        /// 内部两种形式都试一遍。返回真正删掉的条数；只动台账，不碰课件文件。
        /// </summary>

        /// <summary>
        /// 把桶键 / 路径归一成「老师看到的课件名」：去掉目录、去掉希沃伪键前缀、trim。
        /// 只用于比较，不参与存储。
        /// </summary>
        internal static string DisplayName(string keyOrPath)
        {
            if (string.IsNullOrWhiteSpace(keyOrPath)) return "";
            string s = keyOrPath.Trim();
            int cut = s.LastIndexOfAny(new[] { '\\', '/' });
            if (cut >= 0 && cut + 1 < s.Length) s = s.Substring(cut + 1);
            if (s.StartsWith("希沃:", StringComparison.Ordinal)) s = s.Substring(3);
            return s.Trim();
        }

        public int RemoveMany(IEnumerable<string> keysOrPaths)
        {
            if (keysOrPaths == null) return 0;
            var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in keysOrPaths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string one = raw.Trim();
                wanted.Add(one);
                try
                {
                    string k = Key(one);
                    if (k.Length > 0) wanted.Add(k);
                }
                catch (Exception __ex) { AppLog.Catch("ppt", "Ledger.Query", __ex, LogLevel.Debug); }
            }
            if (wanted.Count == 0) return 0;

            // 2026-10-25 用户报「删记录没删好」：面板给的是课件路径，而台账桶键可能是希沃伪键
            // （希沃:课件名）或被 CWD 污染过的绝对路径，精确匹配会落到别的桶上、只删掉一两条。
            // 这里补一层「按显示名匹配」：两边都去掉目录、去掉「希沃:」前缀、trim 后不区分大小写比较。
            var wantedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var one in wanted)
            {
                string n = DisplayName(one);
                if (n.Length > 0) wantedNames.Add(n);
            }

            int removed = 0;
            try
            {
                lock (Sync)
                {
                    // 同名多桶（不同目录里各有一个「第3课.pptx」）不能按显示名一锅端：
                    // 那会把老师没勾的那份一起删掉，而且没有撤销入口。只在显示名唯一时才按名字兜底。
                    var nameCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in byFile)
                    {
                        string n = DisplayName(kv.Key);
                        if (n.Length == 0) continue;
                        int c;
                        nameCount.TryGetValue(n, out c);
                        nameCount[n] = c + 1;
                    }

                    Dictionary<string, List<SessionRecord>>? next = null;
                    foreach (var kv in byFile)
                    {
                        bool exact = wanted.Contains(kv.Key);
                        if (!exact)
                        {
                            string n = DisplayName(kv.Key);
                            int c = 0;
                            exact = n.Length > 0 && wantedNames.Contains(n)
                                && nameCount.TryGetValue(n, out c) && c == 1;
                        }
                        if (!exact) continue;
                        next = next ?? new Dictionary<string, List<SessionRecord>>(byFile);
                        next.Remove(kv.Key);
                        removed += kv.Value == null ? 0 : kv.Value.Count;
                    }
                    if (next != null) byFile = next;
                }
                if (removed > 0)
                {
                    Save();
                    Log("history: removed " + removed + " record(s) by hand");
                }
            }
            catch (Exception __ex) { AppLog.Catch("ppt", "Ledger.Query", __ex, LogLevel.Debug); }
            return removed;
        }
    }
}
