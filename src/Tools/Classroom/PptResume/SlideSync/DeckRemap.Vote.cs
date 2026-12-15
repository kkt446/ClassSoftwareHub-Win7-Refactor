// 本文件移植自 ClassSlideSync（MIT License, Copyright (c) 2026 kkt446），原项目见 NOTICE.md。
using System.Collections.Generic;
using System.Globalization;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    public static partial class DeckRemap
    {
        // ---- 上下文投票 ----

        struct Vote
        {
            public bool Has;
            public int Offset;
            public double Mean;
            public int Count;
        }

        static Vote VoteFor(List<PreparedPage> oldP, List<PreparedPage> newP, int n)
        {
            var weights = new Dictionary<int, double>();
            var counts = new Dictionary<int, int>();
            var sums = new Dictionary<int, double>();

            for (int k = -3; k <= 3; k++)
            {
                if (k == 0) continue;
                int i = n + k;
                if (i < 0 || i >= oldP.Count) continue;
                var a = oldP[i];
                if (a.NText.Length == 0) continue;

                int best = -1;
                double bestS = 0;
                int lo = Math.Max(0, i - 8);
                int hi = Math.Min(newP.Count - 1, i + 8);
                for (int j = lo; j <= hi; j++)
                {
                    double s = PageSim(a, newP[j]);
                    if (s > bestS) { bestS = s; best = j; }
                }
                if (best < 0 || bestS < ContextFloor) continue;

                int off = best - i;
                weights[off] = weights.TryGetValue(off, out double w) ? w + bestS : bestS;
                counts[off] = counts.TryGetValue(off, out int c) ? c + 1 : 1;
                sums[off] = sums.TryGetValue(off, out double sm) ? sm + bestS : bestS;
            }

            // 偏移量范围锁在 ±8（再多就不像"删了两页"，而像"换了课件"），顺序遍历保证结果稳定。
            int pick = 0;
            double pickW = 0;
            for (int off = -8; off <= 8; off++)
            {
                if (weights.TryGetValue(off, out double w) && w > pickW + 1e-9) { pickW = w; pick = off; }
            }
            var vote = new Vote { Offset = pick };
            if (pickW <= 0) return vote;
            vote.Has = counts[pick] >= 2 && pickW >= 1.1;
            vote.Count = counts[pick];
            vote.Mean = sums[pick] / counts[pick];
            return vote;
        }

        static bool InRange(int index, int count)
        {
            return index >= 0 && index < count;
        }

        static double Clamp(double v, double lo, double hi)
        {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }

        static string Percent(double v)
        {
            if (v < 0) return "?";
            return ((int)Math.Round(v * 100)).ToString(CultureInfo.InvariantCulture) + "%";
        }

        static string NotFoundNote()
        {
            return "找不到文件";
        }

        static string MovedNote(int oldSlide, int newSlide, int shift)
        {
            if (shift == 0)
            {
                return "课件改过了：" + oldSlide + " 页还在第 " + newSlide + " 页（内容有改动）";
            }
            string dir = shift > 0 ? "后移" : "前移";
            return "课件改过了：第 " + oldSlide + " 页对应新版第 " + newSlide + " 页（" + dir + " " + Math.Abs(shift) + " 页）";
        }

        static string ShiftOnlyNote(int oldSlide, int newSlide, int shift)
        {
            string dir = shift > 0 ? "后移" : "前移";
            return "课件改过了：整套课件" + dir + " " + Math.Abs(shift) + " 页，第 " + oldSlide + " 页对应第 " + newSlide + " 页";
        }

        static string DuplicateNote(int oldSlide, int newSlide, int hits)
        {
            return "课件改过了，页码可能不准：新版里有 " + hits + " 页和第 " + oldSlide
                + " 页内容相同（约第 " + newSlide + " 页）";
        }

        static string WeakNote(int oldSlide, int newSlide, double score)
        {
            return "课件改过了，页码可能不准：第 " + oldSlide + " 页 ≈ 新版第 " + newSlide
                + " 页（相似度 " + Percent(score) + "）";
        }

        static string ReplacedNote(int oldSlide)
        {
            return "课件改过了，页码可能不准：新版里找不到第 " + oldSlide + " 页的内容";
        }

        static string NoBaselineNote(int oldSlide)
        {
            return "课件改过了，页码可能不准：没有旧版第 " + oldSlide + " 页的留底";
        }

        static string BlankPageNote(int oldSlide)
        {
            return "课件改过了，页码可能不准：第 " + oldSlide + " 页没有文字";
        }
    }
}
