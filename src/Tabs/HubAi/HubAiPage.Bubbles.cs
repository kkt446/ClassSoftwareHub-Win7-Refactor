using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Services.HubAi;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// <see cref="HubAiPage"/> 的**消息气泡渲染**：把一条 AI 回复画成卡片 ——
/// 头部、深度思考折叠区、工具步骤、正文、末尾元数据（模型/token/耗时/复制/重试）。
///
/// <para>
/// 从 2249 行主文件拆出的第一块（2026-12-11）。这块是纯 UI 构造：
/// 输入是消息数据，输出是控件树，不碰会话存储、不发网络请求。
/// </para>
/// <para>
/// ⛔⛔ 取主题色**一律走 <c>ThemeBrush</c>**，别查 <c>Application.Current.Resources</c>：
/// 后者认的是应用级主题（跟系统定死那个），而本应用主题设在 MainWindow.RootGrid 上。
/// 两者不一致时（应用浅色 + 系统深色）会刷出反色文字 —— 这是踩过的坑。
/// </para>
public sealed partial class HubAiPage
{
    /// <summary>动态气泡用的一套颜色。</summary>
    /// <remarks>
    /// ⛔⛔ **代码里取主题色一律走 <see cref="ThemeBrush"/>**，别查 <c>Application.Current.Resources</c>：
    /// 后者认的是**应用级**主题（跟着系统定死那个），而本应用的主题是设在 <c>MainWindow.RootGrid</c> 上的，
    /// 两者不一致时（应用浅色 + 系统深色）就会刷出反色的文字。
    /// </remarks>
    private (Brush Background, Brush Border, Brush Text, Brush SubText) BubblePalette()
        => (ThemeBrush.Get(this, "CardBackgroundFillColorDefault"),
            ThemeBrush.Get(this, "CardStrokeColorDefault"),
            ThemeBrush.Get(this, "TextFillColorPrimary"),
            ThemeBrush.Get(this, "TextFillColorSecondary"));

    /// <summary>
    /// 新建一个 AI 回合的外壳。
    /// ⚠️ 先隐藏：从建出来到第一个 token 之间是空的，直接显示会留下一块空白。
    /// </summary>
    private Bubble NewAssistantBubble()
    {
        var palette = BubblePalette();

        // ── 头部：图标 + 名字 + 状态行 ──
        var headIcon = new FontIcon
        {
            Glyph = "\uE8F2",
            FontSize = 14,
            Foreground = palette.Text,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var nameText = new TextBlock
        {
            Text = "Hub AI",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = palette.Text,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(7, 0, 0, 0),
        };

        var status = new TextBlock
        {
            Text = "思考中",
            FontSize = 12.5,
            Foreground = palette.SubText,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };

        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        head.Children.Add(headIcon);
        head.Children.Add(nameText);
        head.Children.Add(status);

        // ── 步骤区：深度思考（可展开）+ 工具条目 ──
        var steps = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 10) };

        // ── 正文（Avalonia 没有 RichTextBlock：一段 = 一个 TextBlock，塞进 StackPanel）──
        var body = new StackPanel();

        // ── 末尾元数据：模型 · token · 参考价 · 耗时，右側跟复制/重试图标 ──
        // 元数据一排放在正文末尾下方（与主流聊天界面一致）。
        var metaText = new TextBlock
        {
            FontSize = 14,
            Foreground = palette.SubText,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };

        var metaActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };

        // 复制/重试靠左（紧跟正文末尾），模型与用量文字靠右；图标与字号放大一档保证可点击。
        // ⚠️ 上游 Grid ColumnSpacing="12" → Avalonia 的 Grid 没有间距属性，用 metaText 的左边距模拟。
        var metaRow = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metaRow.Children.Add(metaActions);
        metaText.Margin = new Thickness(12, 0, 0, 0);
        Grid.SetColumn(metaText, 1);
        metaRow.Children.Add(metaText);

        var content = new StackPanel();
        content.Children.Add(head);
        content.Children.Add(steps);
        content.Children.Add(body);
        content.Children.Add(metaRow);

        var box = new Border
        {
            Child = content,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0, 4, 0, 12),
            IsVisible = false,
        };

        HubAiMessages.Children.Add(box);
        ScrollToBottom();

        return new Bubble
        {
            Box = box,
            Status = status,
            Steps = steps,
            Body = body,
            MetaActions = metaActions,
            MetaText = metaText,
        };
    }

    /// <summary>
    /// 一个回合收尾：状态行改成「已完成 Ns」、左列填上模型与用量、挂上复制/重试图标。
    /// ⚠️ 状态行可点 —— 点开能看到这一回合的思考与工具调用全过程。
    /// </summary>
    private void FinishBubble(Bubble bubble, AiUsage usage, string markdown)
    {
        var palette = BubblePalette();

        bubble.Status.Text = $"已完成 {bubble.Clock.Elapsed.TotalSeconds:0}s";
        bubble.Status.PointerPressed += (_, _) =>
        {
            bubble.Steps.IsVisible = !bubble.Steps.IsVisible;
        };
        ToolTip.SetTip(bubble.Status, "展开或收起本回合的思考与工具调用");

        // 没有步骤内容就别留一个空行
        if (bubble.Steps.Children.Count == 0) bubble.Steps.IsVisible = false;

        var modelName = AiModelStore.Active?.Name ?? App.Settings.Current.HubAiModel;
        var cost = EstimateCost(usage);

        // 「已完成 Ns」状态行里已有，不重复写。
        bubble.MetaText.Text =
            $"{modelName} · {usage.TotalTokens:N0} tokens" + (cost.Length > 0 ? $" · {cost}" : "");

        bubble.MetaActions.Children.Add(MakeIconButton("\uE8C8", "复制", palette.SubText, () => CopyText(markdown)));
        bubble.MetaActions.Children.Add(MakeIconButton("\uE72C", "重试", palette.SubText, RetryLast));
    }

    /// <summary>元数据行里的图标按钮（复制 / 重试）。⛔ 不用文字按钮 —— 会跟正文抢注意力。</summary>
    private Button MakeIconButton(string glyph, string tooltip, Brush foreground, Action onClick)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 16, Foreground = foreground },
            Padding = new Thickness(8, 6, 8, 6),
            Background = null,
            BorderThickness = new Thickness(0),
        };

        ToolTip.SetTip(button, tooltip);
        button.Click += (_, _) => onClick();

        return button;
    }

    /// <summary>
    /// 造一个「可折叠的小标题行」（深度思考 / 工具调用用同一个样式）。
    ///
    /// ⚠️ 换掉 Expander：Expander 自带一整条系统 header 底色 + 大块留白，放在消息流里像块控件；
    /// 这里是一枚**透明按钮**：左侧一个小箭头 + 一行小字，点一下展开下面的正文。
    /// </summary>
    /// <returns>Body 是**容器**（StackPanel）：里面按时间顺序排「思考段落 → 工具调用行 → …」。</returns>
    private (StackPanel Root, StackPanel Body, FontIcon Chevron, TextBlock Caption) MakeCollapsible(
        string title, string? subtitle)
    {
        var palette = BubblePalette();
        var chevron = new FontIcon
        {
            Glyph = "\uE76C",            // 右向小箭头（收起）
            FontSize = 10,
            Foreground = palette.SubText,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var caption = new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            Foreground = palette.SubText,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(chevron);
        row.Children.Add(caption);

        if (!string.IsNullOrEmpty(subtitle))
        {
            row.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 11.5,
                Opacity = 0.7,
                Foreground = palette.SubText,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        var toggle = new Button
        {
            // ⛔ 必须是"看起来不像按钮"的按钮：透明底、无边框、无最小高度
            Background = null,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0, 2, 0, 2),
            MinHeight = 0,
            HorizontalAlignment = HorizontalAlignment.Left,
            Content = row,
        };

        var body = new StackPanel
        {
            Spacing = 4,
            IsVisible = false,
            Margin = new Thickness(16, 4, 0, 0),   // 与标题缩进对齐（箭头那点宽度）
        };

        toggle.Click += (_, _) =>
        {
            var expand = !body.IsVisible;
            body.IsVisible = expand;
            chevron.Glyph = expand ? "\uE70D" : "\uE76C";   // 下 / 右
        };

        var root = new StackPanel { Spacing = 2 };
        root.Children.Add(toggle);
        root.Children.Add(body);
        return (root, body, chevron, caption);
    }

    /// <summary>折叠块里的一段思考文字（颜色跟随气泡副文字色）。</summary>
    private TextBlock MakeThinkSegment(string text) => new()
    {
        Text = text,
        FontSize = 13,
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 21,
        Foreground = BubblePalette().SubText,
    };

    /// <summary>建「深度思考」折叠块（已经有了就跳过）。内容容器见 <see cref="Bubble.ThinkBody"/>。</summary>
    private void EnsureThinkContainer(Bubble bubble)
    {
        if (bubble.ThinkBody is not null) return;

        var (root, body, chevron, caption) = MakeCollapsible("深度思考", null);

        bubble.ThinkBody = body;
        bubble.ThinkChevron = chevron;
        bubble.ThinkCaption = caption;
        bubble.ThinkText = null;

        bubble.Steps.Children.Add(root);
    }

    /// <summary>
    /// 把思考过程画进「深度思考」折叠块。
    /// ⚠️ 工具调用也排在这条时间线里：运行时每调完一个工具就会清空思考缓冲，
    ///    这里的 <see cref="Bubble.ThinkText"/> 被置空 —— 下一段思考会新起一个文字块，
    ///    而不是覆写到工具行上面那一段。
    /// </summary>
    private void EnsureThinkBlock(Bubble bubble, string reasoning)
    {
        EnsureThinkContainer(bubble);

        if (bubble.ThinkText is null)
        {
            bubble.ThinkText = MakeThinkSegment("");
            bubble.ThinkBody!.Children.Add(bubble.ThinkText);
        }

        bubble.ThinkText.Text = reasoning;
        bubble.ThinkBuffer.Clear();
        bubble.ThinkBuffer.Append(reasoning);
    }

    /// <summary>
    /// 往「深度思考」里追加一条工具调用记录。与思考段落按真实发生顺序排列：
    /// 想一段 → 调一个工具 → 再想一段 → …
    /// </summary>
    private void AddToolStep(Bubble bubble, string note)
    {
        EnsureThinkContainer(bubble);

        var palette = BubblePalette();

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(0, 1, 0, 1),
        };

        row.Children.Add(new FontIcon
        {
            Glyph = "\uE90F",              // 工具/扳手
            FontSize = 11,
            Foreground = palette.SubText,
            VerticalAlignment = VerticalAlignment.Center,
        });

        row.Children.Add(new TextBlock
        {
            Text = note,
            FontSize = 12.5,
            Foreground = palette.SubText,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        });

        bubble.ThinkBody!.Children.Add(row);

        bubble.ToolSteps++;
        bubble.ThinkCaption!.Text = $"深度思考 · {bubble.ToolSteps} 次工具调用";

        // 下一段思考另起一块，别把工具行上面那段覆写掉
        bubble.ThinkText = null;
    }

    /// <summary>本轮工具命中过的软件，渲染成可点的卡片，点进详情页。</summary>
    private void RenderSoftwareHits()
    {
        var hits = Chat.Session.SoftwareHits;
        if (hits.Count == 0) return;

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = "相关软件",
            FontSize = 12,
            Opacity = 0.6,
        });

        foreach (var hit in hits)
        {
            var button = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(12, 9, 12, 9),
                Content = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = hit.Name,
                            FontSize = 13,
                            FontWeight = FontWeight.SemiBold,
                        },
                        new TextBlock
                        {
                            Text = hit.Tagline,
                            FontSize = 11.5,
                            Opacity = 0.7,
                            TextWrapping = TextWrapping.Wrap,
                        },
                    },
                },
            };

            var id = hit.Id;
            // ⚠️ 移植：WinUI Page 的 Frame 属性 → 从视觉树向上找 FA Frame（与 SoftwarePage 同款写法）。
            button.Click += (_, _) => this.FindAncestorOfType<Frame>()?.Navigate(typeof(DetailPage), id);
            panel.Children.Add(button);
        }

        HubAiMessages.Children.Add(panel);
        ScrollToBottom();
    }

    /// <summary>
    /// 回答末尾「可以直接点」的按钮（需求 27）：换主题当场生效，其余只把用户送到对应页面。
    /// <para>
    /// ⚠️ 读的是**这一轮运行时**的会话（<paramref name="rt"/>），不是页面上的字段 ——
    ///    这一轮可能在用户切走之后才收尾，两个值那时已经不一样了（同 <see cref="FinishRun"/> 的说明）。
    /// </para>
    /// </summary>
    private void RenderActions(HubAiRuntime rt)
    {
        var actions = rt.Chat.Session.Actions;
        if (actions.Count == 0) return;

        // ⚠️ 上游同样写 Controls.AiActionBar：Pages 与 Controls 同属 ClassSoftwareHub.Desktop，
        //    "Controls." 这个限定就落在 ClassSoftwareHub.Desktop.Controls 上。
        var panel = Controls.AiActionBar.Build(actions, AiActionRunner.Run);
        if (panel is null) return;

        HubAiMessages.Children.Add(panel);
        ScrollToBottom();
    }

    private void AddNotice(string text)
        => HubAiMessages.Children.Add(MakeBubble(text, alignRight: false));

    /// <summary>上一次提问的原文，「重试」用它重发。</summary>
    private string? _lastUserText;

    /// <summary>
    /// 回答下方的脚注：用的哪个模型、花了多少、以及复制 / 重试。
    /// 模型名要显示出来 —— 用户切过模型后，光看回答分不出是谁答的。
    /// </summary>
    /// <summary>复制到剪贴板。复制的是**原始 Markdown**，粘到别处还能保住格式。</summary>
    private void CopyText(string text)
    {
        try
        {
            // ⚠️ 移植：WinRT DataPackage/Clipboard → Avalonia 的 TopLevel.Clipboard（异步接口）。
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null) return;
            _ = clipboard.SetTextAsync(text);
        }
        catch (Exception ex)
        {
            AppLog.Exception("hubai", ex, $"复制回答｜字符数={text.Length}");
        }
    }

    private void RetryLast()
    {
        if (_busy || string.IsNullOrEmpty(_lastUserText)) return;

        HubAiInput.Text = _lastUserText;
        _ = SendAsync();
    }


    /// <summary>
    /// 花费估算。
    /// ⚠️ 单价是**参考价**，服务商随时会调，这里只用于让用户对量级有个概念，⛔ 不能当账单。
    /// 单位：元 / 百万 tokens。
    /// </summary>
    private static string EstimateCost(AiUsage usage)
    {
        var (inputRate, outputRate) = App.Settings.Current.HubAiProvider switch
        {
            "deepseek" => (2.0, 8.0),
            "tongyi" => (0.8, 2.0),
            "zhipu" => (0.0, 0.0),    // glm-4-flash 免费档
            "local" => (0.0, 0.0),
            _ => (2.0, 8.0),
        };

        if (inputRate <= 0 && outputRate <= 0) return "本地或免费额度";

        var cost = usage.PromptTokens / 1_000_000.0 * inputRate
                 + usage.CompletionTokens / 1_000_000.0 * outputRate;

        return cost < 0.01 ? "约 ¥0.01 以内（参考价）" : $"约 ¥{cost:0.0000}（参考价）";
    }

    private void ShowStatus(string? status)
    {
        ChatStatus.Text = status ?? string.Empty;
        ChatStatus.IsVisible = !string.IsNullOrEmpty(status);
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;

        HubAiInput.IsEnabled = !busy;
        SendGlyph.IsVisible = !busy;                   // 纸飞机 / 停止方块（矢量，不依赖图标字体）
        StopGlyph.IsVisible = busy;
        ToolTip.SetTip(SendButton, busy ? "停止" : "发送");

        ShowStatus(busy ? "正在思考" : null);

        if (!busy) HubAiInput.Focus();
    }

    /// <summary>贴底才跟随滚动。用户往上翻的时候不能硬拽回底部。</summary>
    private void ScrollToBottom()
    {
        // ⚠️ 移植：WinUI 的 ScrollableHeight/VerticalOffset/ChangeView →
        //    Avalonia 的 ScrollBarMaximum.Y/Offset.Y/ScrollToEnd()。
        if (ChatScroll.ScrollBarMaximum.Y - ChatScroll.Offset.Y > 120) return;
        ChatScroll.ScrollToEnd();
    }

    private void OnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    /// <summary>
    /// 造一条消息气泡。背景走系统的次级填充画刷，不另立品牌色 ——
    /// 气泡本来就该跟系统"次级填充"一致（和软件下载页浮层里的那份实现保持一致）。
    /// </summary>
    private Border MakeBubble(string text, bool alignRight)
    {
        var box = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 11, 14, 11),
            MaxWidth = 620,
            HorizontalAlignment = alignRight ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            BorderThickness = new Thickness(1),
        };

        var label = new TextBlock
        {
            Text = text,
            FontSize = 15,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 25,
        };

        if (alignRight)
        {
            // 用户消息：强调色底 + **强调色背景上的文字色**。
            // ⛔ 别用 ThemeBrush.AccentText —— 那是"把强调色当文字颜色"（链接色），
            //    叠在强调色背景上对比度极低，深色下就是一片糊。
            box.Background = ThemeBrush.Accent(this);
            label.Foreground = ThemeBrush.Get(this, "TextOnAccentFillColorPrimary");
            box.BorderThickness = new Thickness(0);
        }
        else
        {
            // 提示条：与 AI 气泡同一套配色，保证浅深两色下都读得清
            var palette = BubblePalette();
            box.Background = palette.Background;
            box.BorderBrush = palette.Border;
            label.Foreground = palette.Text;
        }

        box.Child = label;
        PlayEnter(box);
        return box;
    }
}
