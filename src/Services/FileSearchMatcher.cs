using System;
using System.Linq;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 内存里的一条索引记录：只存路径与文件名起点，大小/时间按需现取。
/// （从 FileSearchService 抽出并公开，2026-12-18 评审 B6，供匹配核心与 SelfCheck 使用。）
/// </summary>
public readonly struct FileSearchEntry
{
    public FileSearchEntry(string path, int nameStart, bool isDir, int depth)
    {
        Path = path;
        NameStart = nameStart < 0 ? 0 : nameStart;
        IsDir = isDir;
        Depth = depth;
    }

    public readonly string Path;
    public readonly int NameStart;
    public readonly bool IsDir;
    /// <summary>相对根目录的深度（根 = 0），打分的浅层加权用。</summary>
    public readonly int Depth;
}

/// <summary>
/// 「文件快搜」的**纯匹配核心**（从 <c>FileSearchService</c> 抽出，2026-12-18 评审 B6）。
///
/// <para>
/// 为什么单独成类：SplitTerms / Score / FormatSize 只依赖入参，不碰索引状态、磁盘与线程，
/// 是真正的纯函数。抽出来之后 <c>SelfCheck</c> 能直接链入本文件离线断言——
/// 「文件名完全相同 &gt; 前缀 &gt; 包含 &gt; 只有目录命中」「所有关键词都得出现」这些
/// 用户能感知的排序契约从此变成可机检的死约束，而不是只在注释里承诺。
/// </para>
///
/// <para>
/// SplitTerms / Score / Materialize 之外——本类只收纯函数：SplitTerms / Score / FormatSize。
/// 其中 FormatSize 抽出时由断言抓出一个既有 off-by-one（1024 B 显示成 1.00 MB），已一并修正；
/// 其余语义与抽出前一字不变。改动请同步补 SelfCheck 里的 FileSearchMatcher 断言组。
/// </para>
/// </summary>
public static class FileSearchMatcher
{
    /// <summary>查询串拆成关键词：空白分隔、去重（忽略大小写）、剔除空段。</summary>
    public static string[] SplitTerms(string? query) =>
        string.IsNullOrWhiteSpace(query)
            ? Array.Empty<string>()
            : query.Split(new[] { ' ', '\t', '\u3000' }, StringSplitOptions.RemoveEmptyEntries)
                   .Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
                   .ToArray();

    /// <summary>
    /// 打分：文件名命中（完全相同 &gt; 前缀 &gt; 包含）远高于只有目录名命中；
    /// 浅层路径、名字更短的结果略微靠前。所有关键词都得在完整路径里出现，
    /// 否则返回 -1（不命中）。
    /// </summary>
    public static int Score(in FileSearchEntry entry, string[] terms)
    {
        var path = entry.Path;
        var name = path.AsSpan(entry.NameStart);
        var score = 0;

        foreach (var term in terms)
        {
            if (path.IndexOf(term, StringComparison.OrdinalIgnoreCase) < 0) return -1;

            if (name.Equals(term, StringComparison.OrdinalIgnoreCase))
                score += 1200;
            else if (name.StartsWith(term, StringComparison.OrdinalIgnoreCase))
                score += 700;
            else if (name.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0)
                score += 420;
            else
                score += 90;
        }

        if (entry.IsDir) score -= 25;
        score -= Math.Min(60, entry.Depth * 3);
        return score;
    }

    /// <summary>字节数转可读大小（B / KB / MB / GB，三位以内不带小数）。</summary>
    /// <remarks>
    /// 2026-12-18 抽出时由 SelfCheck 断言抓出一个既有 off-by-one：
    /// 原实现 units 从 "KB" 起、unit 却按「除以 1024 的次数」计（第一次除法后 unit=1 → 取到 "MB"），
    /// 于是 1024 B 会显示成 "1.00 MB"、所有 ≥1 KB 的结果都大一档。这里改为先除一次再进循环，
    /// 使 unit 与 units 下标对齐。
    /// </remarks>
    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        double v = bytes / 1024.0;
        string[] units = { "KB", "MB", "GB", "TB" };
        var unit = 0;
        while (v >= 1024 && unit < units.Length - 1)
        {
            v /= 1024;
            unit++;
        }
        return v.ToString(v >= 100 ? "0" : v >= 10 ? "0.0" : "0.00") + " " + units[unit];
    }
}
