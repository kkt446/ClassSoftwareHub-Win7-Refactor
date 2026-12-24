using System;
using System.Collections.Generic;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Services.Updating;

public static partial class UpdateFlow
{
    // ── 更新说明提炼（自上游 SummarizeNotes 移植，2026-12-18）────────────────

    /// <summary>「本次更新内容」最多摆几条 —— 再多卡片就撑得没边了。</summary>
    private const int NoteItemsMax = 4;

    /// <summary>发版文档里小节的取用顺序（见 <see cref="SummarizeNotes"/>）。</summary>
    private static readonly string[] NoteSections = { "前言", "更新日志" };

    /// <summary>
    /// 把 Release 正文（Markdown）压成「本次更新内容」该有的样子。
    ///
    /// 只收**小节里的条目**，优先级：`前言`（发版文档开头那段给用户看的要点摘要）
    /// → `更新日志`（更早的文档体例 / 只有日志时）→ 全文洗干净取前几行。
    ///
    /// ⚠️ 卡片上要**前言**不要**更新日志** —— 前言三两句说完这一版干了什么，
    ///    更新日志是逐条流水账（每条还带 `（作者[@TinyNick](…)）`），摆在弹窗里太长、也没重点。
    /// ⚠️ 不要退回"把 Notes 原样摆出来"—— 正文里有配图语法、Markdown 标题、下载提示、
    ///    以及「## 其他内容」下面那一堆网站 / 爱发电 / 主页链接，用户看的是更新要点，不是发布页。
    /// </summary>
    private static List<string> SummarizeNotes(string? notes)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(notes)) return result;

        var lines = notes.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        // ① 首选「前言」；没有这一节（更早的文档体例）再试「更新日志」
        foreach (var section in NoteSections)
        {
            CollectSection(lines, section, result);
            if (result.Count > 0) break;
        }

        // ② 退路：两个小节都没有 —— 全文洗干净，跳过配图与「## 其他内容」之后的链接堆
        if (result.Count == 0)
        {
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.StartsWith("##") && line.Contains("其他内容")) break;
                if (line.Length == 0 || line.StartsWith("![")) continue;

                var text = CleanNoteLine(line);
                if (text.Length == 0) continue;

                result.Add(text);
                if (result.Count >= NoteItemsMax) break;
            }
        }

        if (result.Count > NoteItemsMax)
        {
            var total = result.Count;
            result = result.GetRange(0, NoteItemsMax);
            result.Add($"……本次共 {total} 条，其余可在更新日志页查看。");
        }

        return result;
    }

    /// <summary>
    /// 从 <paramref name="title"/> 这个小节里收条目，直到撞上下一个标题行（或「其他内容」那一段）。
    /// 收获直接追加进 <paramref name="result"/>；这一节不存在时什么也不做。
    ///
    /// ⚠️ 发版文档的小节标题有两种写法 —— `## 前言` 与 `前言` + 下一行 `--`（下划线式），
    ///    两种都要认，否则「更新日志」这四个字会被当成一条正文收进去。
    /// </summary>
    private static void CollectSection(string[] lines, string title, List<string> result)
    {
        var inSection = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            var bare = line.TrimStart('#').Trim();   // 剥掉开头的 # 再比标题

            if (!inSection)
            {
                if (bare.StartsWith(title, StringComparison.Ordinal)) inSection = true;
                continue;
            }

            // 小节到头了：下一个标题行（`## …` 或下划线式）/「其他内容」那一段
            if (line.StartsWith("##") || bare.StartsWith("其他内容", StringComparison.Ordinal)) break;
            if (IsHeadingUnderline(lines, i + 1)) break;
            if (line.Length == 0 || line.StartsWith("--")) continue;

            var text = CleanNoteLine(line);
            if (text.Length > 0) result.Add(text);
        }
    }

    /// <summary>
    /// 第 <paramref name="index"/> 行是不是 Markdown 的"标题下划线"（`--…` / `==…`）。
    /// ⚠️ 必须**紧邻**上一行才算 —— 分隔线 `---` 前面通常空一行，不能当标题。
    /// </summary>
    private static bool IsHeadingUnderline(string[] lines, int index)
    {
        if (index < 0 || index >= lines.Length) return false;

        var next = lines[index].Trim();
        if (next.Length < 2) return false;

        foreach (var c in next)
        {
            if (c != '-' && c != '=') return false;
        }
        return true;
    }

    /// <summary>
    /// 洗掉一行 Markdown：去图片、去作者署名、链接只留文字、去行首的项目符号 / 井号 / 引用号。
    /// 太长（发版文档里那些长句说明在卡片上摆不下）就截断。
    /// </summary>
    private static string CleanNoteLine(string line)
    {
        var s = line;

        s = System.Text.RegularExpressions.Regex.Replace(s, @"!\[[^\]]*\]\([^)]*\)", "");                  // 图片 → 去掉
        s = System.Text.RegularExpressions.Regex.Replace(s, @"（\s*作者\[[^\]]*\]\([^)]*\)\s*）", "");     // （作者[@xxx](url)）→ 去掉
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\[([^\]]*)\]\([^)]*\)", "$1");               // [文字](url) → 文字
        s = s.TrimStart('-', '*', ' ', '>', '#').Trim();

        // 发版文档「前言」的长条目在 90 字上下，上限给到 96 就能整条摆下、不截半句；
        // 「更新日志」那种 150+ 字的长句才需要截，且下面会尽量断在句末。
        const int MaxChars = 96;
        if (s.Length > MaxChars)
        {
            var cut = s.Substring(0, MaxChars);

            // 尽量断在句末标点，别把话截成半句（往回最多找 12 个字）
            var stop = cut.LastIndexOfAny(new[] { '。', '；', '！', '？' });
            s = stop >= MaxChars - 12 ? cut.Substring(0, stop + 1) : cut.TrimEnd() + "…";
        }

        return s;
    }

    private static void TryHide(ContentDialog dialog, bool alreadyClosed)
    {
        if (alreadyClosed) return;   // 用户已经关掉了，再 Hide 会抛
        try { dialog.Hide(); } catch { /* 已经关了就算了 */ }
    }
}
