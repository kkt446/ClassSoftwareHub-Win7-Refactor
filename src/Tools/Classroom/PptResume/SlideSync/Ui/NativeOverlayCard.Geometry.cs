using System;
using ClassSoftwareHub.Desktop.SlideSync;

namespace ClassSoftwareHub.Desktop.SlideSync.Ui
{
    public sealed partial class NativeOverlayCard : IDisposable, ICardSink
    {
        internal struct TopIconLayout
        {
            public Rect32 GearIcon, GearHit;
        }

        /// <summary>
        /// 右上角齿轮（控制面板入口）的几何（纯函数；测试工程反射调用，在 96/144 dpi 下验命中区）。
        /// 2026-10-24 改版：文件夹图标删了（卡片上不再有「课件库」入口，代码保留但暂时不可达），
        /// 齿轮占它原来的右上角位置；右上角那个收起箭头也搬去了左边缘的竖带（见 RailRect）。
        /// 图标顶端对齐标题行中线，命中区四周外扩 6px 免瞄准，但顶端仍压在客户区里（144 dpi 也不为负）。
        /// </summary>
        internal static TopIconLayout ComputeTopIcons(int width, int dpi, bool showPanel, bool onRight = false)
        {
            int S(int v) { return (int)Math.Round(v * dpi / 96.0); }
            var layout = new TopIconLayout();
            if (!showPanel || width <= 0) return layout;
            int icon = S(FolderIconSize);
            int iconY = S(CardPadTop96) + (S(TitleStep96) - icon) / 2;
            int iconX = width - S(onRight ? ContentPadLeft96 : ContentPadRight96) - icon;
            layout.GearIcon = new Rect32(iconX, iconY, iconX + icon, iconY + icon);
            layout.GearHit = new Rect32(iconX - S(6), iconY - S(6), iconX + icon + S(6), iconY + icon + S(6));
            return layout;
        }

        /// <summary>
        /// 贴着卡片左边缘、竖贯整张卡片的那条收起把手，也是「缩小成药丸」的按钮
        /// （老师原话：「把他放在悬浮窗最左边竖着跟悬浮窗的宽一样长」）。
        /// 整条高度都能点；拖动位置仍然是移动窗口的手势（超过 4px 就算拖动，不算点击）。
        /// </summary>
        internal static Rect32 RailRect(int width, int height, int dpi, bool onRight = false)
        {
            int S(int v) { return (int)Math.Round(v * dpi / 96.0); }
            if (width <= 0 || height <= 0) return new Rect32(0, 0, 0, 0);
            int railW = Math.Min(S(HandleWidth96), width);
            // 2026-10-24：竖带放在卡片「靠屏幕外侧」那条边上——贴右时贴右边缘、贴左时贴左边缘。
            // 这样收起后的药丸既能和竖带落在同一条竖线，又能紧贴屏幕边（老师的两条要求同时成立）。
            return onRight
                ? new Rect32(width - railW, 0, width, height)
                : new Rect32(0, 0, railW, height);
        }

        /// <summary>进度比例 = 已讲页数 / 总页数，夹到 0..1：超过总页数（老师手动翻到片尾）算 100%。</summary>
        internal static double ProgressRatio(int page, int total)
        {
            if (total <= 0 || page <= 0) return 0;
            if (page >= total) return 1;
            return page / (double)total;
        }

        /// <summary>展开卡片底部那条横向进度条的填充宽度（从左往右）。</summary>
        internal static int ProgressFillWidth(int width, int page, int total)
        {
            if (width <= 0) return 0;
            int w = (int)Math.Round(width * ProgressRatio(page, total));
            if (w < 0) w = 0;
            if (w > width) w = width;
            // 讲了一页也要看得见：算出 0 但确实讲过时至少留 2px，否则会被圆角整段吃掉。
            if (w == 0 && page > 0 && total > 0) w = Math.Min(width, 2);
            return w;
        }

        /// <summary>收起药丸里那条竖向进度条的填充高度（从下往上）。</summary>
        internal static int PillFillHeight(int height, int page, int total)
        {
            if (height <= 0) return 0;
            int hh = (int)Math.Round(height * ProgressRatio(page, total));
            if (hh < 0) hh = 0;
            if (hh > height) hh = height;
            if (hh == 0 && page > 0 && total > 0) hh = Math.Min(height, 2);
            return hh;
        }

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
