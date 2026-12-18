using System;

namespace ClassSoftwareHub.Desktop.SlideSync.Ui;

/// <summary>
/// 课件卡片进度相关的**纯几何计算**（从 <c>NativeOverlayCard</c> 抽出，2026-12-17 评审 B6）。
///
/// <para>
/// 为什么单独成类而不是留在 NativeOverlayCard 的 partial 里：这三个函数只依赖入参，
/// 不碰卡片任何实例状态 / 句柄 / GDI，是真正的纯函数。抽出来之后 <c>SelfCheck</c> 能直接
/// <c>Compile Include</c> 这一个文件离线断言（⛔ 不必拖进整个 NativeOverlayCard 的 Win32 依赖），
/// 把「讲了几页画多长进度条」这类回归变成可机检的死约束。
/// </para>
///
/// <para>
/// 语义与抽出前一字不变，见各方法注释；改动请同步补 SelfCheck 里的
/// <c>CardGeometry</c> 断言组。
/// </para>
/// </summary>
public static class CardGeometry
{
    /// <summary>进度比例 = 已讲页数 / 总页数，夹到 0..1：超过总页数（老师手动翻到片尾）算 100%。</summary>
    public static double ProgressRatio(int page, int total)
    {
        if (total <= 0 || page <= 0) return 0;
        if (page >= total) return 1;
        return page / (double)total;
    }

    /// <summary>展开卡片底部那条横向进度条的填充宽度（从左往右）。</summary>
    public static int ProgressFillWidth(int width, int page, int total)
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
    public static int PillFillHeight(int height, int page, int total)
    {
        if (height <= 0) return 0;
        int hh = (int)Math.Round(height * ProgressRatio(page, total));
        if (hh < 0) hh = 0;
        if (hh > height) hh = height;
        if (hh == 0 && page > 0 && total > 0) hh = Math.Min(height, 2);
        return hh;
    }
}
