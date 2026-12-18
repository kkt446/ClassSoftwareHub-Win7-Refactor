using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

// SyncSettings 拆分：学科课件文件夹、学科配色、时机判定等配套类型。

namespace ClassSoftwareHub.Desktop.SlideSync
{
    /// <summary>
    /// 一条「科目 → 课件文件夹」映射（2026-10-16 用户第 1 条：上课时自动打开这个学科放 PPT 的文件夹）。
    /// ClassIsland 的科目名可以是复合的（课表里"劳动/英语"、简称"劳/英"），
    /// 匹配规则见 <see cref="SyncSettings.FindSubjectFolder"/>。
    /// </summary>
    public sealed class SubjectFolder : INotifyPropertyChanged
    {
        string subject = "";
        string folder = "";

        /// <summary>课表里的科目名，和 ClassIsland 科目列表里显示的一致（例：语文）。</summary>
        public string Subject
        {
            get { return subject; }
            set { Set(ref subject, value == null ? "" : value.Trim()); }
        }

        /// <summary>这个科目放课件的文件夹全路径。</summary>
        public string Folder
        {
            get { return folder; }
            set { Set(ref folder, value == null ? "" : value.Trim()); }
        }

        // ---- 下面两个是给设置页的行模板用的，只活在内存里，不参与 JSON 往返 ----

        bool useDropdown = true;

        /// <summary>
        /// 下拉选项（引用设置页那份共享列表，只增不删）。挂在行对象上而不是让模板去
        /// 往上找页面：插件是动态加载的，Avalonia 在模板里解析 <c>$parent[local:类型]</c>
        /// 这种写法要做运行时程序集加载（XamlTypeResolver.Resolve → Assembly.Load），
        /// 在 ClassIsland 里会抛 FileNotFoundException 把整个设置页打崩。
        /// 绑定到 <c>x:DataType</c> 指明的类型成员则是编译期绑定，不需要运行时解析。
        /// </summary>
        [JsonIgnore]
        internal ObservableCollection<string> Options { get; set; } = new();

        /// <summary>true = 科目这一列显示下拉；false = 退回可编辑文本框（课表没读出来时）。</summary>
        [JsonIgnore]
        public bool UseDropdown
        {
            get { return useDropdown; }
            set
            {
                if (useDropdown == value) return;
                useDropdown = value;
                var h = PropertyChanged;
                if (h == null) return;
                h(this, new PropertyChangedEventArgs(nameof(UseDropdown)));
                h(this, new PropertyChangedEventArgs(nameof(UseTextBox)));
            }
        }

        /// <summary>给 XAML 的 <c>IsVisible</c> 用，取反而已。</summary>
        [JsonIgnore]
        public bool UseTextBox { get { return !useDropdown; } }

        public event PropertyChangedEventHandler? PropertyChanged;

        void Set(ref string field, string value, [CallerMemberName] string? name = null)
        {
            if (string.Equals(field, value, StringComparison.Ordinal)) return;
            field = value;
            var h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs(name));
        }
    }

    /// <summary>
    /// 一条「科目 → 药丸进度条颜色」映射（2026-10-25 用户第 9 条：每科颜色自己调）。
    /// 匹配规则见 <see cref="SyncSettings.FindSubjectColor"/>。
    /// </summary>
    public sealed class SubjectColor : INotifyPropertyChanged
    {
        string subject = "";
        string color = "#1971C2";

        /// <summary>课表里的科目名，和 ClassIsland 科目列表里显示的一致（例：语文）。</summary>
        public string Subject
        {
            get { return subject; }
            set { Set(ref subject, value == null ? "" : value.Trim()); }
        }

        /// <summary>
        /// 这个科目在药丸里那道竖进度条用的颜色，只存 #RRGGBB（药丸本身才透，颜色永不透）。
        /// 非法串直接丢掉保留原值：ColorPicker 拖到一半偶尔回传空串，写进去等于把配置清空。
        /// </summary>
        public string Color
        {
            get { return color; }
            set
            {
                string v = SyncSettings.Normalize(value);
                if (v.Length == 0) return;
                // 8 位的 alpha 一律丢掉（这条条永远不透明），但两个来源的字节序不同：
                // ClassIsland 的配置串是 #RRGGBBAA（alpha 在尾），设置页 ColorPicker 的回传是
                // #AARRGGBB（alpha 在首）。两头都认——带 FF 的那一端就是 alpha。
                if (v.Length == 9)
                {
                    string hex = v.Substring(1);
                    v = hex.EndsWith("FF", StringComparison.OrdinalIgnoreCase)
                        ? "#" + hex.Substring(0, 6)
                        : "#" + hex.Substring(2);
                }
                Set(ref color, v);
            }
        }

        // ---- 下面两个是给设置页的行模板用的，只活在内存里，不参与 JSON 往返 ----
        // （和 SubjectFolder 的理由一样：插件动态加载，模板里不能用 $parent[] 往上找页面。）

        [JsonIgnore]
        internal ObservableCollection<string> Options { get; set; } = new();

        /// <summary>true = 科目这一列显示下拉；false = 退回可编辑文本框（课表没读出来时）。</summary>
        [JsonIgnore]
        public bool UseDropdown
        {
            get { return useDropdown; }
            set
            {
                if (useDropdown == value) return;
                useDropdown = value;
                var h = PropertyChanged;
                if (h == null) return;
                h(this, new PropertyChangedEventArgs(nameof(UseDropdown)));
                h(this, new PropertyChangedEventArgs(nameof(UseTextBox)));
            }
        }

        bool useDropdown = true;

        /// <summary>给 XAML 的 <c>IsVisible</c> 用，取反而已。</summary>
        [JsonIgnore]
        public bool UseTextBox { get { return !useDropdown; } }

        public event PropertyChangedEventHandler? PropertyChanged;

        void Set(ref string field, string value, [CallerMemberName] string? name = null)
        {
            if (string.Equals(field, value, StringComparison.Ordinal)) return;
            field = value;
            var h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs(name));
        }
    }

    /// <summary>
    /// 打开学科课件文件夹的时机（2026-10-31 用户要求可配置）。
    /// 值就是下拉框的顺序，别调：<see cref="SyncSettings.SubjectFolderMomentIndex"/> 直接拿它当 SelectedIndex。
    /// </summary>
    public enum SubjectFolderMoment
    {
        /// <summary>上课开始时：正课一开始就打开（默认，保持 1.2.2 之前的行为）。</summary>
        LessonStart = 0,
        /// <summary>上课前 N 分钟：打铃之前 N 分钟打开，同一节课只开一次。</summary>
        BeforeClass = 1,
        /// <summary>下课后 N 分钟：下课铃之后 N 分钟打开，同一节课只开一次。</summary>
        AfterClass = 2,
    }

    /// <summary>
    /// 打开课件时用哪个软件（2026-11-18 用户要求可配置）。值就是下拉框的顺序，
    /// <see cref="SyncSettings.DeckOpenAppIndex"/> 直接拿它当 SelectedIndex。
    /// </summary>
    public enum DeckOpenApp
    {
        /// <summary>自动：交给系统默认程序；跳页兜底时按屏幕上正在用的套件。</summary>
        Auto = 0,
        /// <summary>始终优先用微软 PowerPoint 打开。</summary>
        PowerPoint = 1,
        /// <summary>始终优先用 WPS 演示打开。</summary>
        Wps = 2,
    }

    /// <summary>
    /// 下拉框里的一项：只负责显示（文字 + 是不是出厂默认）。默认值仍然由
    /// <see cref="SyncSettings"/> 的字段初始值决定，这里不另存一份。
    /// </summary>
    public sealed class ChoiceOption
    {
        public ChoiceOption() { }

        public ChoiceOption(string label, bool isDefault)
        {
            Label = label;
            IsDefault = isDefault;
        }

        /// <summary>选项文字，例："上课开始时"。</summary>
        public string Label { get; set; } = "";

        /// <summary>true = 这一项是出厂默认值，界面上会在文字后面补一个强调色「（推荐）」。</summary>
        public bool IsDefault { get; set; }
    }

    /// <summary>课表里的一节课：第几节（1 起）+ 起止时间。只给 <see cref="SubjectFolderTiming"/> 用。</summary>
    public sealed class LessonPeriod
    {
        public LessonPeriod() { }

        public LessonPeriod(int period, TimeSpan start, TimeSpan end)
        {
            Period = period;
            Start = start;
            End = end;
        }

        /// <summary>第几节，1 起（和课表读出顺序一致）。</summary>
        public int Period { get; set; }

        public TimeSpan Start { get; set; }

        public TimeSpan End { get; set; }
    }

    /// <summary>一次「该不该打开文件夹」判定的结果。</summary>
    public sealed class FolderMomentHit
    {
        /// <summary>true = 这一刻正好落在打开窗口里。</summary>
        public bool Hit { get; set; }

        /// <summary>命中的是哪一档。</summary>
        public SubjectFolderMoment Moment { get; set; }

        /// <summary>命中的是第几节（1 起）；没命中是 0。</summary>
        public int Period { get; set; }

        /// <summary>
        /// 去重键：日期 + 档位 + 第几节 + 起止时间。同一节课同一个键，
        /// 所以「同一节课只开一次」；键里带日期，第二天同一节课照样能开。
        /// </summary>
        public string Key { get; set; } = "";

        /// <summary>写进 app.log 的中文说明，例："上课前 2 分钟 · 第3节 09:40 开始"。</summary>
        public string Reason { get; set; } = "";
    }

    /// <summary>
    /// 「什么时候打开学科课件文件夹」的时间判定（2026-10-31）。
    /// 纯计算：不碰 ClassIsland、不自己读系统时间（<c>now</c> 由调用方给），
    /// 所以离屏测试能把一天里的任意时刻直接喂进来。
    /// </summary>
    public static class SubjectFolderTiming
    {
        /// <summary>分钟数的上限，设置页 NumericUpDown 的 Maximum 也用这个（30）。</summary>
        public const int MaxOpenMinutes = 30;

        /// <summary>N = 0 时用的窗口长度：退化成"打铃那一刻之后的一分钟"，否则窗口是空的、永远不触发。</summary>
        static readonly TimeSpan ZeroMinuteWindow = TimeSpan.FromMinutes(1);

        /// <summary>
        /// 判定 <paramref name="now"/> 这一刻该不该打开文件夹。
        /// <list type="bullet">
        /// <item>上课开始时：[start, end]（和原来"正课一开始"完全一致）。</item>
        /// <item>上课前 N 分钟：N &gt; 0 时取 [start - N 分钟, start)，N = 0 时取 [start, start + 1 分钟)。</item>
        /// <item>下课后 N 分钟：N &gt; 0 时取 (end, end + N 分钟]，N = 0 时取 (end, end + 1 分钟]。</item>
        /// </list>
        /// 窗口左闭右开/左开右闭是为了让相邻两节的窗口不重叠（上一节的下课窗口 vs 下一节的上课窗口）。
        /// </summary>
        public static FolderMomentHit Evaluate(SubjectFolderMoment moment, DateTime now,
            IList<LessonPeriod> periods, int beforeMinutes, int afterMinutes)
        {
            var hit = new FolderMomentHit { Moment = moment };
            if (periods == null || periods.Count == 0) return hit;

            TimeSpan t = now.TimeOfDay;
            string day = now.ToString("yyyy-MM-dd");
            int n = moment == SubjectFolderMoment.BeforeClass ? beforeMinutes : afterMinutes;
            if (n < 0) n = 0;
            if (n > MaxOpenMinutes) n = MaxOpenMinutes;
            TimeSpan window = TimeSpan.FromMinutes(n);

            for (int i = 0; i < periods.Count; i++)
            {
                var p = periods[i];
                if (p == null) continue;
                switch (moment)
                {
                    case SubjectFolderMoment.LessonStart:
                        if (t >= p.Start && t <= p.End)
                        {
                            return Make(hit, p, day, "start",
                                "上课开始 · 第" + p.Period + "节 "
                                + LessonWindow.Fmt(p.Start) + "-" + LessonWindow.Fmt(p.End));
                        }
                        break;

                    case SubjectFolderMoment.BeforeClass:
                    {
                        TimeSpan lo = n == 0 ? p.Start : p.Start - window;
                        TimeSpan hi = n == 0 ? p.Start + ZeroMinuteWindow : p.Start;
                        if (t >= lo && t < hi)
                        {
                            return Make(hit, p, day, "before",
                                (n == 0 ? "上课前 0 分钟（打铃那一刻）" : "上课前 " + n + " 分钟")
                                + " · 第" + p.Period + "节 " + LessonWindow.Fmt(p.Start) + " 开始");
                        }
                        break;
                    }

                    case SubjectFolderMoment.AfterClass:
                    {
                        TimeSpan hi = n == 0 ? p.End + ZeroMinuteWindow : p.End + window;
                        if (t > p.End && t <= hi)
                        {
                            return Make(hit, p, day, "after",
                                (n == 0 ? "下课后 0 分钟（打铃那一刻）" : "下课后 " + n + " 分钟")
                                + " · 第" + p.Period + "节 " + LessonWindow.Fmt(p.End) + " 下课");
                        }
                        break;
                    }
                }
            }

            return hit;
        }

        static FolderMomentHit Make(FolderMomentHit hit, LessonPeriod p, string day, string kind, string reason)
        {
            hit.Hit = true;
            hit.Period = p.Period;
            hit.Key = day + "|" + kind + "|" + p.Period + "|"
                      + LessonWindow.Fmt(p.Start) + "-" + LessonWindow.Fmt(p.End);
            hit.Reason = reason;
            return hit;
        }

        /// <summary>
        /// 「同一节课只打开一次」：键和上一次开过的键一样就不再触发。
        /// 判定放在这里、而不是写在服务里，是为了离屏测试能直接断言（服务那边只是记一记 <c>lastKey</c>）。
        /// </summary>
        public static bool ShouldFire(string lastKey, FolderMomentHit hit)
        {
            return hit != null && hit.Hit && !string.IsNullOrEmpty(hit.Key) && !string.Equals(hit.Key, lastKey, StringComparison.Ordinal);
        }
    }
}
