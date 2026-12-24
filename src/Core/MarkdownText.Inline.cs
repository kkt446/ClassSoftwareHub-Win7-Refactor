using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace ClassSoftwareHub.Desktop.Core;

public static partial class MarkdownText
{
    /// <summary>
    /// 行内解析：删除线 <c>~~…~~</c>、粗体 <c>**…**</c>、行内代码 <c>`…`</c>、链接 <c>[文字](地址)</c>。
    /// 用最简单的分隔符切分 —— 成对的星号交替出现即为粗体区间。
    /// </summary>
    private static void AppendInline(InlineCollection inlines, string text, double fontSize = 14)
    {
        if (text.Length == 0) return;

        // 删除线 ~~…~~ 先切一层（自上游 dv1.2.1 移植），交给下面继续处理粗体与代码。
        var parts = text.Split("~~");
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0) continue;

            var strike = i % 2 == 1;
            AppendBold(inlines, parts[i], strike, fontSize);
        }
    }

    /// <summary>再切一层粗体 **…**，带着删除线标记往下传。</summary>
    private static void AppendBold(InlineCollection inlines, string text, bool strike, double fontSize = 14)
    {
        var bold = text.Split("**");
        for (var i = 0; i < bold.Length; i++)
        {
            if (bold[i].Length == 0) continue;

            var isBold = i % 2 == 1;
            AppendCode(inlines, bold[i], isBold, strike, fontSize);
        }
    }

    /// <summary>段内再切一层反引号，代码片段用等宽字体；代码之外的部分再识别链接。</summary>
    private static void AppendCode(InlineCollection inlines, string text, bool isBold, bool isStrike,
        double fontSize = 14)
    {
        var parts = text.Split('`');
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0) continue;

            // 反引号之间是行内代码：不再解析其中的链接（地址里的下划线等原样显示）。
            if (i % 2 == 1)
            {
                var code = new Run { Text = parts[i] };
                if (isBold) code.FontWeight = FontWeight.SemiBold;
                if (isStrike) code.TextDecorations = Avalonia.Media.TextDecorations.Strikethrough;
                // 等宽：Avalonia 里直接用系统字体名，Win7 自带 Consolas（没有就落到默认等宽）
                code.FontFamily = new FontFamily("Consolas, Courier New, monospace");
                inlines.Add(code);
                continue;
            }

            AppendLinks(inlines, parts[i], isBold, isStrike, fontSize);
        }
    }

    /// <summary>行内链接：[文字](http/https 地址) 渲染成可点击的超链接，点击交给系统默认浏览器。</summary>
    private static readonly Regex LinkPattern = new(
        @"\[(?<text>[^\]]+)\]\((?<url>[^)\s]+)\)", RegexOptions.Compiled);

    /// <summary>
    /// 把普通文本里的 Markdown 链接切成「文字 Run + 超链接 + 文字 Run」。
    /// 只放行 http / https：其它地址（javascript: / file: / 自定义协议）只画文字，不给可点击控件，
    /// 因为外链最终走的是系统 shell，协议白名单与主窗口的 OpenExternal 保持同一口径（http/https）。
    /// </summary>
    private static void AppendLinks(InlineCollection inlines, string text, bool isBold, bool isStrike,
        double fontSize)
    {
        if (text.Length == 0) return;

        var last = 0;
        foreach (Match match in LinkPattern.Matches(text))
        {
            if (match.Index > last)
                inlines.Add(MakeRun(text[last..match.Index], isBold, isStrike));

            var label = match.Groups["text"].Value;
            var url = match.Groups["url"].Value.Trim();

            if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                // TextBlock.Inlines 是扁平的，没有 WinUI 的 Hyperlink 对象；
                // Avalonia 的 InlineCollection.Add(Control) 会把控件包成 InlineUIContainer 塞进行内，
                // 把 HyperlinkButton 加进去即可随行内文字一起换行。
                var link = new Avalonia.Controls.HyperlinkButton
                {
                    Content = label,
                    NavigateUri = uri,
                    Foreground = Services.ThemeBrush.Get(null, "AccentTextFillColorPrimaryBrush"),
                    FontSize = fontSize,
                    FontWeight = isBold ? FontWeight.SemiBold : FontWeight.Normal,
                    Padding = new Thickness(0),
                    Margin = new Thickness(0),
                    MinHeight = 0,
                    MinWidth = 0,
                    BorderThickness = new Thickness(0),
                    Background = null,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                };

                // ⚠️ Avalonia 的 InlineCollection 只收 string / Control（Add(Control) 内部包成
                //    InlineUIContainer），没有 WinUI 那样可直接放进 Paragraph 的 Hyperlink 对象。
                //    所以这里直接把 HyperlinkButton 当行内控件加进去 —— 它会随文字换行，
                //    点击由它自己走 Launcher.LaunchUriAsync（系统默认浏览器）。
                inlines.Add(link);
            }
            else
            {
                // 不安全的地址：只留下文字，保留蓝色下划线让人知道是链接但不提供点击。
                var plain = MakeRun(label, isBold, isStrike);
                plain.TextDecorations = isStrike
                    ? Avalonia.Media.TextDecorations.Strikethrough
                    : Avalonia.Media.TextDecorations.Underline;
                plain.Foreground = Services.ThemeBrush.Get(null, "AccentTextFillColorPrimaryBrush");
                inlines.Add(plain);
            }

            last = match.Index + match.Length;
        }

        if (last < text.Length) inlines.Add(MakeRun(text[last..], isBold, isStrike));
    }

    private static Run MakeRun(string text, bool isBold, bool isStrike)
    {
        var run = new Run { Text = text };
        if (isBold) run.FontWeight = FontWeight.SemiBold;
        if (isStrike) run.TextDecorations = Avalonia.Media.TextDecorations.Strikethrough;
        return run;
    }
}
