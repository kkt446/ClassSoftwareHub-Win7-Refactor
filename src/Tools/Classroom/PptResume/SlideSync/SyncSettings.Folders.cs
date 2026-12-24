using System;
using System.Collections.Generic;
using System.ComponentModel;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    public sealed partial class SyncSettings : INotifyPropertyChanged
    {
        /// <summary>
        /// 按科目名找课件文件夹；找不到返回空串。ClassIsland 的科目名可以是复合的
        /// （课表里写"劳动/英语"、简称"劳/英"），所以查询和配置条目**两侧都拆段**求交集。
        /// 2026-10-24 第二轮 F2：以前只拆查询侧，存"劳动/英语"时用"劳动"或"英语"查不到；
        /// 现在两个方向都能命中。多个条目同时命中时按配置顺序取第一个，并写一条 ambiguous
        /// 日志留痕（老师自己配了重复科目时，至少能从日志看出为什么打开了这个文件夹）。
        /// </summary>
        public string FindSubjectFolder(string subjectName)
        {
            if (string.IsNullOrWhiteSpace(subjectName) || subjectFolders == null) return "";
            string want = subjectName.Trim();
            string[] wantParts = SplitSubject(want);

            string chosen = "", chosenSubject = "";
            int hits = 0;
            foreach (SubjectFolder f in subjectFolders)
            {
                if (f == null) continue;
                string name = f.Subject == null ? "" : f.Subject.Trim();
                if (name.Length == 0) continue;
                string folder = f.Folder == null ? "" : f.Folder.Trim();
                if (folder.Length == 0) continue;   // 配了科目但没配路径：不算候选
                if (!SegmentOverlap(wantParts, SplitSubject(name))) continue;
                hits++;
                if (chosen.Length == 0) { chosen = folder; chosenSubject = name; }
            }

            if (chosen.Length == 0) return "";
            if (hits > 1 && LogSink != null)
            {
                try
                {
                    LogSink("ambiguous subject folder: " + want + " -> " + chosenSubject +
                        "（" + hits + " 个候选，按配置顺序取第一个）");
                }
                catch (Exception __ex) { AppLog.Catch("ppt", "SyncSettings.Folders", __ex, LogLevel.Debug); }
            }
            return chosen;
        }

        static readonly char[] SubjectSeps = new char[] { '/', '／', '\\', '、', '|', '｜', '+', '＋' };

        /// <summary>按课表里出现过的分隔符拆段并去空白；空串返回空数组。</summary>
        static string[] SplitSubject(string subject)
        {
            if (string.IsNullOrWhiteSpace(subject)) return new string[0];
            string[] raw = subject.Split(SubjectSeps);
            var parts = new List<string>(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                string t = raw[i].Trim();
                if (t.Length > 0) parts.Add(t);
            }
            return parts.ToArray();
        }

        static bool SegmentOverlap(string[] a, string[] b)
        {
            if (a == null || b == null || a.Length == 0 || b.Length == 0) return false;
            for (int i = 0; i < a.Length; i++)
                for (int j = 0; j < b.Length; j++)
                    if (string.Equals(a[i], b[j], StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

    }
}
