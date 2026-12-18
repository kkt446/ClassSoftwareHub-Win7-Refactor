using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    public sealed partial class SyncSettings : INotifyPropertyChanged
    {
        // ---- 药丸进度条配色（2026-10-25 用户第 9 条）------------------------------

        /// <summary>
        /// 两个科目名是否指同一科：先去空白精确比，再按课表分隔符两侧拆段求交集。
        /// 给 <see cref="DefaultColorSubjects"/> 的兜底查询和 Appearance 侧的色表查询共用。
        /// </summary>
        internal static bool SubjectNamesOverlap(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            if (string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
            return SegmentOverlap(SplitSubject(a), SplitSubject(b));
        }

        /// <summary>预设色表的科目名，顺序就是设置页里新装的显示顺序。</summary>
        internal static readonly string[] DefaultColorSubjects = new string[]
        {
            "语文", "数学", "英语", "物理", "化学", "生物", "政治", "历史",
            "地理", "科学", "信息", "音乐", "美术", "体育"
        };

        /// <summary>
        /// 和 <see cref="DefaultColorSubjects"/> 一一对应的一组协调预设色：同一明度/饱和度区间
        /// （Open Color 7 级），白底药丸上都能看清，彼此又不撞色。
        /// </summary>
        internal static readonly string[] DefaultColorHexes = new string[]
        {
            "#E03131", "#1971C2", "#7048E8", "#0CA678", "#F08C00", "#2F9E44", "#C2255C", "#8B5E34",
            "#0B7285", "#5C7CFA", "#3B5BDB", "#AE3EC9", "#A61E4D", "#66A80F"
        };

        /// <summary>
        /// 按科目名找药丸进度条的颜色（"#RRGGBB"）；找不到返回空串，调用方回退主题强调色。
        /// 匹配规则和 <see cref="FindSubjectFolder"/> 一致：先精确命中，再两侧拆段求交集
        /// （课表里"劳动/英语"这种复合科目名，配"劳动"或"英语"都能命中）。
        /// 条目非空时**不再**回落到内置表：用户把某科从表里删掉，就是想让那科用强调色。
        /// </summary>
        public string FindSubjectColor(string subjectName)
        {
            if (string.IsNullOrWhiteSpace(subjectName)) return "";
            string want = subjectName.Trim();

            if (subjectColors != null && subjectColors.Count > 0)
            {
                string[] wantParts = SplitSubject(want);
                string exact = "", loose = "";
                foreach (SubjectColor c in subjectColors)
                {
                    if (c == null) continue;
                    string name = c.Subject == null ? "" : c.Subject.Trim();
                    string color = c.Color == null ? "" : c.Color.Trim();
                    if (name.Length == 0 || color.Length == 0) continue;
                    if (string.Equals(name, want, StringComparison.OrdinalIgnoreCase))
                    {
                        if (exact.Length == 0) exact = color;
                        continue;
                    }
                    if (loose.Length == 0 && SegmentOverlap(wantParts, SplitSubject(name))) loose = color;
                }
                if (exact.Length > 0) return exact;
                return loose;
            }

            // 集合为空（用户全删了，或旧配置里根本没这个字段）：用内置预设色表兜底。
            for (int i = 0; i < DefaultColorSubjects.Length; i++)
                if (string.Equals(DefaultColorSubjects[i], want, StringComparison.OrdinalIgnoreCase))
                    return DefaultColorHexes[i];
            string[] parts = SplitSubject(want);
            for (int i = 0; i < DefaultColorSubjects.Length; i++)
                if (SegmentOverlap(parts, SplitSubject(DefaultColorSubjects[i])))
                    return DefaultColorHexes[i];
            return "";
        }

        /// <summary>
        /// 把预设色表灌进集合，好让设置页一打开就有 14 行可改的颜色。
        /// 只在集合为空时灌一次：用户自己把行删光是合法操作，查询侧还有内置表兜底。
        /// </summary>
        internal void SeedDefaultSubjectColors()
        {
            if (subjectColors == null || subjectColors.Count > 0) return;
            for (int i = 0; i < DefaultColorSubjects.Length && i < DefaultColorHexes.Length; i++)
                subjectColors.Add(new SubjectColor { Subject = DefaultColorSubjects[i], Color = DefaultColorHexes[i] });
        }

        void OnSubjectColorsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.NewItems != null) foreach (SubjectColor c in e.NewItems) HookColor(c, true);
            if (e.OldItems != null) foreach (SubjectColor c in e.OldItems) HookColor(c, false);
            Raise(nameof(SubjectColors));
        }

        void HookColor(SubjectColor c, bool on)
        {
            if (c == null) return;
            if (on) c.PropertyChanged += OnColorChanged;
            else c.PropertyChanged -= OnColorChanged;
        }

        void OnColorChanged(object? sender, PropertyChangedEventArgs e)
        {
            // 某一行改了科目名或颜色：也算"设置变了"，宿主会重算外观（卡片当场换色）并落盘。
            Raise(nameof(SubjectColors));
        }

        void OnFoldersChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.NewItems != null) foreach (SubjectFolder f in e.NewItems) Hook(f, true);
            if (e.OldItems != null) foreach (SubjectFolder f in e.OldItems) Hook(f, false);
            Raise(nameof(SubjectFolders));
        }

        void Hook(SubjectFolder f, bool on)
        {
            if (f == null) return;
            if (on) f.PropertyChanged += OnFolderChanged;
            else f.PropertyChanged -= OnFolderChanged;
        }

        void OnFolderChanged(object? sender, PropertyChangedEventArgs e)
        {
            // 某一行改了科目名或路径：也算"设置变了"，让宿主把配置存下来。
            Raise(nameof(SubjectFolders));
        }

        /// <summary>
        /// #RGB / #RRGGBB / #RRGGBBAA / 裸十六进制都接受，统一存成大写串。
        /// 8 位的 alpha 必须保留：2026-10-24 第二轮 F1 —— 以前一律截成 6 位，老师填
        /// #10203080 期望半透明，实际 alpha 被静默丢掉（TryParseColor 本身是认 8 位的）。
        /// 3 位按 CSS 简写规则展开（#FFF → #FFFFFF），不影响 6/8 位的原有行为。
        /// </summary>
        internal static string Normalize(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            string s = value.Trim();
            if (s.StartsWith("#")) s = s.Substring(1);
            if (s.Length != 3 && s.Length != 6 && s.Length != 8) return "";
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!hex) return "";
            }
            s = s.ToUpperInvariant();
            if (s.Length == 3)
            {
                // #RGB → #RRGGBB：每一位复制一遍，和浏览器/设置页的颜色输入习惯一致。
                char[] expanded = new char[6];
                for (int i = 0; i < 3; i++)
                {
                    expanded[i * 2] = s[i];
                    expanded[i * 2 + 1] = s[i];
                }
                s = new string(expanded);
            }
            return "#" + s;
        }

        static int Clamp(int v, int lo, int hi) { return v < lo ? lo : (v > hi ? hi : v); }

        public event PropertyChangedEventHandler? PropertyChanged;

        void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return;
            field = value;
            Raise(name);
        }

        void Raise(string? name)
        {
            var h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs(name));
        }

        /// <summary>Where the ledger and logs live. Overridable so tests can redirect it.</summary>
        [JsonIgnore]
        public string DataFolder { get; set; } = "";

        /// <summary>
        /// 写诊断日志的出口（由 <see cref="Services.SlideSyncService"/> 接到台账的 app.log）。
        /// 设置类本身不该持有 Ledger 实例，否则 JSON 往返和单元测试都得为它准备一个数据目录。
        /// </summary>
        [JsonIgnore]
        internal Action<string>? LogSink { get; set; }
    }
}
