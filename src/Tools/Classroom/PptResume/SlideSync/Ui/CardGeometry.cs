using System;

namespace ClassSoftwareHub.Desktop.SlideSync.Ui;

/// <summary>卡片版式在 96 dpi 稿上的尺寸常量（图标 / 内边距 / 左竖带）。</summary>
public static class CardMetrics
{
    /// <summary>右上角那个图标（原来是文件夹，2026-10-24 换成齿轮）的稿子尺寸（96 dpi）。</summary>
    public const int FolderIconSize = 24;
    /// <summary>卡片顶内边距（96 dpi）。</summary>
    public const int CardPadTop96 = 12;
    /// <summary>标题行步进（96 dpi）；图标与标题行中线对齐用。</summary>
    public const int TitleStep96 = 20;
    /// <summary>卡片左边缘那条竖向收起把手的宽度（96 dpi）。它整条高度都能点，18 宽并不难点。</summary>
    public const int HandleWidth96 = 18;
    /// <summary>正文左边距 = 把手宽 + 10 空隙。</summary>
    public const int ContentPadLeft96 = HandleWidth96 + 10;
    /// <summary>正文右边距（96 dpi）。</summary>
    public const int ContentPadRight96 = 14;
}

/// <summary>右上角齿轮（控制面板入口）的几何：图标框与命中框。</summary>
public struct TopIconLayout
{
    public Rect32 GearIcon, GearHit;
}

/// <summary>
/// 课件卡片进度与顶部图标相关的**纯几何计算**（从 <c>NativeOverlayCard</c> 抽出，2026-12-17/18 评审 B6）。
///
/// <para>
/// 为什么单独成类而不是留在 NativeOverlayCard 的 partial 里：这些函数只依赖入参，
/// 不碰卡片任何实例状态 / 句柄 / GDI，是真正的纯函数。抽出来之后 <c>SelfCheck</c> 能直接
/// <c>Compile Include</c> 离线断言（⛔ 不必拖进整个 NativeOverlayCard 的 Win32 依赖），
/// 把「讲了几页画多长进度条」「齿轮落在右上角哪」这类回归变成可机检的死约束。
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

    /// <summary>
    /// 右上角齿轮（控制面板入口）的几何（纯函数，只依赖入参与 <see cref="CardMetrics"/> 常量）。
    /// 2026-10-24 改版：文件夹图标删了（卡片上不再有「课件库」入口，代码保留但暂时不可达），
    /// 齿轮占它原来的右上角位置；右上角那个收起箭头也搬去了左边缘的竖带（见 <see cref="RailRect"/>）。
    /// 图标顶端对齐标题行中线，命中区四周外扩 6px 免瞄准，但顶端仍压在客户区里（144 dpi 也不为负）。
    /// </summary>
    public static TopIconLayout ComputeTopIcons(int width, int dpi, bool showPanel, bool onRight = false)
    {
        int S(int v) { return (int)Math.Round(v * dpi / 96.0); }
        var layout = new TopIconLayout();
        if (!showPanel || width <= 0) return layout;
        int icon = S(CardMetrics.FolderIconSize);
        int iconY = S(CardMetrics.CardPadTop96) + (S(CardMetrics.TitleStep96) - icon) / 2;
        int iconX = width - S(onRight ? CardMetrics.ContentPadLeft96 : CardMetrics.ContentPadRight96) - icon;
        layout.GearIcon = new Rect32(iconX, iconY, iconX + icon, iconY + icon);
        layout.GearHit = new Rect32(iconX - S(6), iconY - S(6), iconX + icon + S(6), iconY + icon + S(6));
        return layout;
    }

    /// <summary>
    /// 贴着卡片左边缘、竖贯整张卡片的那条收起把手，也是「缩小成药丸」的按钮
    /// （老师原话：「把他放在悬浮窗最左边竖着跟悬浮窗的宽一样长」）。
    /// 整条高度都能点；拖动位置仍然是移动窗口的手势（超过 4px 就算拖动，不算点击）。
    /// </summary>
    public static Rect32 RailRect(int width, int height, int dpi, bool onRight = false)
    {
        int S(int v) { return (int)Math.Round(v * dpi / 96.0); }
        if (width <= 0 || height <= 0) return new Rect32(0, 0, 0, 0);
        int railW = Math.Min(S(CardMetrics.HandleWidth96), width);
        // 2026-10-24：竖带放在卡片「靠屏幕外侧」那条边上——贴右时贴右边缘、贴左时贴左边缘。
        // 这样收起后的药丸既能和竖带落在同一条竖线，又能紧贴屏幕边（老师的两条要求同时成立）。
        return onRight
            ? new Rect32(width - railW, 0, width, height)
            : new Rect32(0, 0, railW, height);
    }
}
