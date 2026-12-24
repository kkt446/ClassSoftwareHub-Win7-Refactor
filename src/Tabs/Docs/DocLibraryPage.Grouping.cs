using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using ClassSoftwareHub.Desktop.Services.Docs;

namespace ClassSoftwareHub.Desktop.Pages;

public sealed partial class DocLibraryPage
{
    // ── 章节分组与排序（CNEL） ──────────────────────────────────

    private static readonly Regex ChapterNumber = new("^第([零一二三四五六七八九十]+)章", RegexOptions.Compiled);
    private static readonly Regex LeadingNumber = new(@"^\s*(\d+(?:\.\d+)*)", RegexOptions.Compiled);

    /// <summary>
    /// 接口的 chapter 字段层级不齐：有时是「第三章：…」，有时是「0.12.2 Office办公套件」。
    /// 这里先归到顶层章，再按原 chapter 分小节；同一层内按标题开头的编号自然排序，
    /// 让 0.9 排在 0.12 前面（字符串比较会把 0.12 排前面）。
    /// </summary>
    /// <summary>章 → 小节 → 文章的分组。文章页左侧列表也用它，保证两处顺序一致。</summary>
    internal static List<DocNavItem> BuildGroups(IReadOnlyList<DocArticle> articles)
    {
        // 顶层章名以数据里出现过的为准（「第一章：开始接手一台设备」这类带副标题的写法比默认名好看）
        var explicitNames = new Dictionary<int, string>();
        foreach (var article in articles)
        {
            var chapter = article.Chapter.Trim();
            if (chapter.Length == 0 || !IsTopLevelChapter(chapter)) continue;

            var rank = ChapterRank(chapter);
            if (rank >= 0 && !explicitNames.ContainsKey(rank)) explicitNames[rank] = chapter;
        }

        var groups = new List<(int Rank, string Title, List<DocArticle> Items)>();
        var index = new Dictionary<int, int>();
        foreach (var article in articles)
        {
            var (rank, title) = GroupOf(article, explicitNames);
            if (!index.TryGetValue(rank, out var at))
            {
                at = groups.Count;
                index[rank] = at;
                groups.Add((rank, title, new List<DocArticle>()));
            }
            groups[at].Items.Add(article);
        }

        var result = new List<DocNavItem>();
        foreach (var group in groups.OrderBy(g => g.Rank))
        {
            group.Items.Sort(CompareArticles);

            var node = new DocNavItem
            {
                Key = "g:" + group.Rank,
                Label = group.Title,
                Glyph = "\uE8B7",
                Count = group.Items.Count.ToString(),
                Articles = group.Items,
            };

            // 每一行要么是直挂的文章、要么是一个小节，按首篇的编号交错排
            var subgroups = new Dictionary<string, List<DocArticle>>(StringComparer.Ordinal);
            var rows = new List<(int[]? Sort, string Title, DocArticle? Leaf, List<DocArticle>? Items)>();

            foreach (var article in group.Items)
            {
                var chapter = article.Chapter.Trim();
                if (chapter.Length == 0 || string.Equals(chapter, group.Title, StringComparison.Ordinal))
                {
                    rows.Add((NumberKey(article.Title), article.Title, article, null));
                }
                else
                {
                    if (!subgroups.TryGetValue(chapter, out var list))
                    {
                        list = new List<DocArticle>();
                        subgroups[chapter] = list;
                    }
                    list.Add(article);
                }
            }

            foreach (var pair in subgroups)
            {
                var items = pair.Value;
                items.Sort(CompareArticles);
                rows.Add((NumberKey(items[0].Title), pair.Key, null, items));
            }

            rows.Sort((a, b) =>
            {
                var byNumber = CompareKeys(a.Sort, b.Sort);
                return byNumber != 0 ? byNumber : string.CompareOrdinal(a.Title, b.Title);
            });

            foreach (var row in rows)
            {
                if (row.Leaf is DocArticle leaf)
                {
                    node.Children.Add(LeafOf(leaf));
                    continue;
                }

                var section = new DocNavItem
                {
                    Key = "g:" + group.Rank + "/c:" + row.Title,
                    Label = row.Title,
                    Glyph = "\uE8B7",
                    Count = row.Items!.Count.ToString(),
                    Articles = row.Items,
                };
                foreach (var article in row.Items)
                    section.Children.Add(LeafOf(article));

                node.Children.Add(section);
            }

            result.Add(node);
        }

        return result;
    }

    private static DocNavItem LeafOf(DocArticle article) => new()
    {
        Key = "a:" + article.Id,
        Label = article.Title,
        Glyph = "\uE8A5",
        Article = article,
        Articles = new[] { article },
    };

    private static (int Rank, string Title) GroupOf(
        DocArticle article, IReadOnlyDictionary<int, string> explicitNames)
    {
        var chapter = article.Chapter.Trim();
        if (chapter.StartsWith("【Community】", StringComparison.Ordinal))
            return (200, "【Community】");

        var rank = ChapterRank(chapter);
        if (rank < 0) rank = ChapterRank(article.Title);
        if (rank < 0) return (100, "附录");

        return (rank, explicitNames.TryGetValue(rank, out var title) ? title : DefaultChapterName(rank));
    }

    private static bool IsTopLevelChapter(string chapter) =>
        ChapterNumber.IsMatch(chapter) || chapter.StartsWith("【EXTRA】", StringComparison.Ordinal);

    /// <summary>「第零章 / 【EXTRA】第四章 / 0.12.2 …」都折成一个章号；认不出来返回 -1。</summary>
    private static int ChapterRank(string text)
    {
        var value = (text ?? "").Trim();
        if (value.Length == 0) return -1;

        var match = ChapterNumber.Match(value);
        if (match.Success) return Numeral(match.Groups[1].Value);

        if (value.StartsWith("【EXTRA】", StringComparison.Ordinal)) return 4;

        match = LeadingNumber.Match(value);
        if (match.Success && int.TryParse(match.Groups[1].Value.Split('.')[0], out var number))
            return number;

        return -1;
    }

    private static int Numeral(string text)
    {
        var value = 0;
        foreach (var ch in text)
        {
            var digit = ch switch
            {
                '零' => 0, '一' => 1, '二' => 2, '三' => 3, '四' => 4,
                '五' => 5, '六' => 6, '七' => 7, '八' => 8, '九' => 9,
                '十' => 10,
                _ => -1,
            };
            if (digit < 0) continue;
            if (digit == 10) value = (value == 0 ? 1 : value) * 10;
            else value += digit;
        }
        return value;
    }

    private static string DefaultChapterName(int rank) => rank switch
    {
        0 => "第零章",
        1 => "第一章",
        2 => "第二章",
        3 => "第三章",
        4 => "第四章",
        5 => "第五章",
        6 => "第六章",
        7 => "第七章",
        8 => "第八章",
        9 => "第九章",
        10 => "第十章",
        _ => "第" + rank + "章",
    };

    private static int CompareArticles(DocArticle left, DocArticle right)
    {
        var byNumber = CompareKeys(NumberKey(left.Title), NumberKey(right.Title));
        return byNumber != 0 ? byNumber : string.CompareOrdinal(left.Title, right.Title);
    }

    private static int[]? NumberKey(string text)
    {
        var match = LeadingNumber.Match(text ?? "");
        if (!match.Success) return null;

        var parts = match.Groups[1].Value.Split('.');
        var values = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
            values[i] = int.TryParse(parts[i], out var number) ? number : 0;
        return values;
    }

    private static int CompareKeys(int[]? left, int[]? right)
    {
        if (left is null || right is null)
            return left is null ? (right is null ? 0 : 1) : -1;

        var length = Math.Min(left.Length, right.Length);
        for (var i = 0; i < length; i++)
            if (left[i] != right[i]) return left[i].CompareTo(right[i]);

        return left.Length.CompareTo(right.Length);
    }

}
