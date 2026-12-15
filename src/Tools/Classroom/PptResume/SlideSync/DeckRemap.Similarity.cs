using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    public static partial class DeckRemap
    {

        /// <summary>单页相似度：正文占 75%，标题占 25%（标题变了但正文没变，仍然算同一页）。</summary>
        static double PageSim(PreparedPage a, PreparedPage b)
        {
            if (a.NText.Length == 0 || b.NText.Length == 0) return 0;
            if (string.Equals(a.NText, b.NText, StringComparison.Ordinal)) return 1.0;
            double full = Dice(a.NText, b.NText);
            double title = (a.NTitle.Length > 0 && b.NTitle.Length > 0) ? Dice(a.NTitle, b.NTitle) : full;
            return 0.75 * full + 0.25 * title;
        }

        /// <summary>
        /// 两份课件的"内容相似度"：从旧版均匀取最多 8 页，每页在新版里找最像的一页，取平均。
        /// 旧版有页在新版里找不到（被删了），那一页贡献接近 0 —— 这正是我们想要的惩罚。
        /// </summary>
        public static double ContentSimilarity(IList<DeckPage>? oldPages, IList<DeckPage>? newPages)
        {
            if (oldPages == null || newPages == null || oldPages.Count == 0 || newPages.Count == 0) return 0;
            var newP = Prepare(newPages);
            int samples = Math.Min(8, oldPages.Count);
            double total = 0;
            int used = 0;
            for (int k = 0; k < samples; k++)
            {
                int i = samples <= 1 ? 0 : (int)Math.Round((double)k * (oldPages.Count - 1) / (samples - 1));
                var a = Prepare(oldPages[i]);
                if (a.NText.Length == 0) continue;
                double best = 0;
                for (int j = 0; j < newP.Count; j++)
                {
                    double s = PageSim(a, newP[j]);
                    if (s > best) best = s;
                }
                total += best;
                used++;
            }
            return used == 0 ? 0 : total / used;
        }

        /// <summary>
        /// 文件名相似度：去掉目录、扩展名和"副本/(1)/- 拷贝/v2"这类另存为尾巴之后，
        /// 先比二元组 Dice；一份是另一份的子串（"课件" vs "课件 - 副本"）时给 0.75 起步。
        /// </summary>
        public static double NameSimilarity(string? a, string? b)
        {
            string x = NormalizeDeckName(a);
            string y = NormalizeDeckName(b);
            if (x.Length == 0 || y.Length == 0) return 0;
            if (string.Equals(x, y, StringComparison.Ordinal)) return 1.0;
            double dice = Dice(x, y);
            if (x.Contains(y, StringComparison.Ordinal) || y.Contains(x, StringComparison.Ordinal))
            {
                double ratio = (double)Math.Min(x.Length, y.Length) / Math.Max(x.Length, y.Length);
                dice = Math.Max(dice, 0.75 + 0.25 * ratio);
            }
            return dice;
        }

        public static string NormalizeDeckName(string? path)
        {
            string name;
            try { name = System.IO.Path.GetFileNameWithoutExtension(path ?? ""); } catch { name = path ?? ""; }
            name = (name ?? "").ToLowerInvariant();
            // "课件 - 副本"、"课件（1）"、"课件-拷贝"、"作业 copy"、"课件 v2" 都是另存为留下的尾巴。
            name = Regex.Replace(name, @"[\s\-_（(【\[]*(副本|拷贝|复件|copy)[\s\-_）)】\]]*", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            // 只剥「另存为」留下的编号尾巴：必须带分隔符（"课件 1"、"课件-2"）或被括号包住（"课件(1)"）。
            // 以前是无条件剥掉尾部 1~2 位数字，"第3课1" 和 "第3课2" 会被归一成同一个名字、
            // 相似度 1.0，于是一份课件的记录被关联到另一份上（老师会看到别人的页码）。
            name = Regex.Replace(name, @"[\s\-_・·]+\d{1,2}$", "", RegexOptions.CultureInvariant);
            name = Regex.Replace(name, @"[（(【\[]\s*\d{1,2}\s*[）)】\]]$", "", RegexOptions.CultureInvariant);
            name = Regex.Replace(name, @"[\s\-_]*v\d+$", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return Normalize(name);
        }
    }
}
