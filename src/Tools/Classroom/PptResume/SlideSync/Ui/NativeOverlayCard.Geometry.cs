using System;
using ClassSoftwareHub.Desktop.SlideSync;

namespace ClassSoftwareHub.Desktop.SlideSync.Ui
{
    public sealed partial class NativeOverlayCard : IDisposable, ICardSink
    {
        // 注：ProgressRatio / ProgressFillWidth / PillFillHeight 三个纯函数已于 2026-12-17
        //     抽到同命名空间的独立类型 <see cref="CardGeometry"/>（脱离卡片 Win32 依赖，
        //     SelfCheck 可直接链入离线断言）。
        // 2026-12-18 再把右上角齿轮几何 ComputeTopIcons、左边缘竖带 RailRect（连同
        // TopIconLayout / Rect32 / CardMetrics 常量）一并搬去 CardGeometry——
        // 它们同样是只依赖入参的纯函数，此前只因「需要 Rect32 与类内 const」留在卡片类里。
        // 此处不再保留任何几何计算。

        /// <summary>
        /// 药丸里画不画那两行竖排数字（2026-10-25 用户第 3 条「设置里记得加悬浮窗缩成药丸时页码关闭」）。
        /// textLines 是两行页码的字符总数：一页都没打开时当然也不画。
        /// 单独抽成纯函数，好让离线 harness 直接断言"开关关掉就一个字都不画"。
        /// </summary>
        internal static bool PillPageTextEnabled(CardAppearance look, int textLines)
        {
            if (look == null || !look.ShowPillPageNumbers) return false;
            return textLines > 0;
        }

        /// <summary>
        /// 这一帧药丸进度条该用哪个颜色：返回 {r,g,b}；返回 null = 没有匹配到科目，
        /// 调用方用主题强调色。2026-10-25 用户第 9 条「每科改颜色」。
        /// </summary>
        internal static int[]? PillBarAccent(CardAppearance look, CardState? st)
        {
            if (look == null || st == null) return null;
            int r, g, b;
            if (!look.PillAccentFor(PillSubject(st), out r, out g, out b)) return null;
            return new int[] { r, g, b };
        }

        /// <summary>
        /// 当前课件属于哪一科。不改 SessionEngine 的字段（别的改动正在动它），只用现成的两处信息：
        /// 1) CardState.Files 里 IsCurrent 的那一项 —— Subject 是台账里可靠的科目名；
        /// 2) 退一步用 CardState.Context —— LessonTag 拼的「科目 · 第 N 节」，取 " · " 之前那截。
        /// 都拿不到就返回空串，调用方回退主题强调色（"未标注科目"也算拿不到）。
        /// </summary>
        internal static string PillSubject(CardState st)
        {
            if (st == null) return "";
            var files = st.Files;
            if (files != null)
            {
                for (int i = 0; i < files.Count; i++)
                {
                    CardFileItem f = files[i];
                    if (f == null || !f.IsCurrent) continue;
                    string subject = f.Subject == null ? "" : f.Subject.Trim();
                    // "未标注科目"是 CardFileGroups 的占位名，不是一个真的科目，别拿它染色；
                    // 但也别就此放弃 —— 往下走，Context 里可能还带着真正的科目名。
                    if (string.Equals(subject, CardFileGroups.Unmarked, StringComparison.Ordinal)) break;
                    if (subject.Length > 0) return subject;
                }
            }
            string ctx = st.Context == null ? "" : st.Context.Trim();
            int cut = ctx.IndexOf(" · ", StringComparison.Ordinal);
            if (cut > 0) return ctx.Substring(0, cut).Trim();
            // 课表没排到节次时 Context 就是光秃秃的科目名（LessonTag.Context 只有 Subject 时才非空），
            // 这时整串就是科目；"第 3 节"这种时段名会被 LooksLikeSubject 挡掉。
            if (ctx.Length > 0 && CardFileList.LooksLikeSubject(ctx)) return ctx;
            return "";
        }
    }
}
