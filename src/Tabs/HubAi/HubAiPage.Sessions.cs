using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.Services.HubAi;
using FluentAvalonia.UI.Controls;

namespace ClassSoftwareHub.Desktop.Pages;

/// <summary>
/// <see cref="HubAiPage"/> 的**会话管理**：会话列表、新建/删除、分支切换、
/// 分叉重试、以及把一轮对话落进存档。
///
/// <para>
/// 从 2249 行主文件拆出的第二块（2026-12-11）。这块管的是**数据**不是像素：
/// 它决定"这一轮属于哪个会话、挂在哪个节点下、失败时怎么回滚"。
/// </para>
/// <para>
/// ⚠️ <c>HubAiRuntime.DraftKey</c> 是"还没落盘的草稿会话"的哨兵 id：
/// 草稿不写存档，第一次真正发送时才创建正式会话。分支操作里所有
/// <c>IsNullOrEmpty(sessionId) || sessionId == DraftKey</c> 的判断都源于此，别简化。
/// </para>
public sealed partial class HubAiPage
{
    /// <summary>存档节点 → 上下文消息（分支切换、分叉前置恢复都用它）。</summary>
    private static AiMessage ToMessage(SessionEntry entry) =>
        entry.Role == "user"
            ? AiMessage.User(entry.Content)
            : AiMessage.Assistant(entry.Content) with { Reasoning = entry.Reasoning };

    /// <summary>会话当前分支的叶子节点 id（发起新一轮时新节点挂它下面）。draft / 不存在返回 null。</summary>
    private static string? CurrentLeafId(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId) || sessionId == HubAiRuntime.DraftKey) return null;
        try { return ChatSessionStore.Load(sessionId)?.CurrentId; }
        catch { return null; }
    }

    private void LoadSessions()
    {
        _sessions = ChatSessionStore.LoadAll();

        // ⛔ 页面被重建时 _currentSessionId 是空的 —— 从存档把「上次看的会话」捡回来，
        //    否则列表里没有选中项，回来的是一张空白页。
        if (string.IsNullOrEmpty(_currentSessionId))
        {
            var last = App.Settings.Current.HubAiLastSessionId;
            if (!string.IsNullOrEmpty(last) && _sessions.Any(s => s.Id == last))
                _currentSessionId = last;
        }

        _switchingSession = true;
        try
        {
            SessionList.ItemsSource = null;
            SessionList.ItemsSource = _sessions;

            if (_currentSessionId is not null)
                SessionList.SelectedItem = _sessions.FirstOrDefault(s => s.Id == _currentSessionId);
        }
        finally
        {
            _switchingSession = false;
        }

        // ⛔ 上面那段是在 _switchingSession=true 下选中会话的，事件被守卫吃掉了 ——
        //    于是「列表里选中了、消息区却是空的」（分支切换后的整页重画也靠这里触发）。
        //    这里清一下再设回去，让 SelectionChanged 真正跑一遍。
        if (SessionList.SelectedItem is ChatSession restored)
        {
            SessionList.SelectedItem = null;
            SessionList.SelectedItem = restored;
        }
    }

    /// <summary>
    /// 按 id 切到某条会话（浮层问完之后跳回来用）。
    /// ⚠️ 走 <c>SessionList.SelectedItem</c> 而不是自己 Restore + 重画：
    /// 会话切换的全部善后（绑定运行时、编辑态复位、支线选择）都在 SelectionChanged 里。
    /// </summary>
    private void SelectSessionById(string id)
    {
        try
        {
            _sessions = ChatSessionStore.LoadAll();
            SessionList.ItemsSource = _sessions;

            var match = _sessions.FirstOrDefault(x => x.Id == id);
            if (match is null)
            {
                AppLog.Info("hubai", $"切换会话｜结果=跳过｜原因=会话不在列表（可能已删除）｜会话={id}");
                return;
            }

            SessionList.SelectedItem = match;
        }
        catch (Exception ex)
        {
            AppLog.Catch("hubai", $"切换会话｜会话={id}", ex);
        }
    }

    private void NewChat_Click(object? sender, RoutedEventArgs e)
    {
        BindRuntime(HubAiRuntime.For(null));   // 新对话 = 干净的 draft 运行时
        _liveBubble = null;

        // 「↑ 编辑上一条」的状态必须在这里断掉：
        // 否则用户拉回上一条后改主意点了"新对话"，下一条消息会去截断一个已经空了的会话。
        _editingFromHistory = false;

        _runtime.Reset();
        _currentSessionId = null;
        App.Settings.Current.HubAiLastSessionId = "";
        App.Settings.Save();

        _switchingSession = true;
        try { SessionList.SelectedItem = null; }
        finally { _switchingSession = false; }

        ClearConversation();
        WelcomePanel.IsVisible = true;   // 回到空对话 ⇒ 欢迎屏重新露出
        HubAiInput.Focus();
    }

    /// <summary>
    /// 历史项右键 → 删除。
    /// ⚠️ 走列表的 PointerPressed 右键分支手动弹，不用 <c>ContextFlyout</c> ——
    ///    挂到 DataTemplate 的元素上会被列表项吞掉，右键毫无反应（实测过）。
    /// ⚠️ 移植：WinUI 的 <c>RightTapped</c>/<c>FlyoutShowOptions</c> → Avalonia 的
    ///    <c>PointerPressed</c> + <c>MenuFlyout.ShowAt(anchor, showAtPointer: true)</c>。
    /// </summary>
    private void SessionList_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(SessionList).Properties.IsRightButtonPressed) return;
        if (SessionOf(e.Source) is not { } session) return;

        var flyout = new MenuFlyout();
        var delete = new MenuItem { Header = "删除这次对话", Tag = session.Id };
        delete.Click += DeleteSession_Click;
        flyout.Items.Add(delete);

        flyout.ShowAt(SessionList, true);

        e.Handled = true;
    }

    /// <summary>从被点中的元素往上找它属于哪条会话（点在文字上时 DataContext 在祖先上）。</summary>
    private static ChatSession? SessionOf(object? source)
    {
        var element = source as Control;

        while (element is not null)
        {
            if (element.DataContext is ChatSession session) return session;
            element = element.GetVisualParent() as Control;
        }

        return null;
    }

    /// <summary>右键历史项 → 删除。删的是自己那条，如果正在看它，顺手开个新对话。</summary>
    private void DeleteSession_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || item.Tag is not string id) return;

        ChatSessionStore.Delete(id);
        HubAiRuntime.Drop(id);   // 上下文别挂在内存里；正在生成也会被顺手停掉

        if (_currentSessionId == id)
            NewChat_Click(sender, e);

        LoadSessions();
        AppLog.Step("hubai", $"删除历史对话｜会话={id}｜结果=已删除并丢弃运行时");
    }

    private void SessionList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_switchingSession) return;
        if (SessionList.SelectedItem is not ChatSession session) return;

        // 重画还没落地用户就切走了：那份按钮属于原来那条会话，别补到这条上
        if (_repaintAfterTheme && session.Id != _repaintSessionId)
        {
            _repaintAfterTheme = false;
            _repaintActions = null;
            _repaintSessionId = null;
        }

        // ⛔ 方案 B：切会话**不再被拦住**。每个会话有独立的运行时，正在跑的那条会在后台继续，
        //    不会被这里的 Restore 覆盖。这里只把自己切到目标会话的运行时上，并把它现有的内容画出来。
        BindRuntime(HubAiRuntime.For(session.Id));
        _liveBubble = null;

        // 换了会话 / 重新进页，「↑ 编辑上一条」的状态就作废 ——
        // 否则下一条消息会把这段会话的最后一轮误删。
        _editingFromHistory = false;

        // ⚠️ 这行必须在判断 IsRunning 之前落定：等那一轮跑完，存档要写进**这个**会话。
        _currentSessionId = session.Id;

        var running = _runtime.IsRunning;

        // ⚠️ 正在生成时**不能 Restore**：运行中的上下文归它自己管，拿存档覆盖等于把在飞的那一轮抹掉。
        // ⭐ 用 Branch() 而不是 Entries —— 上下文必须与界面上显示的那一支一致，
        //    否则切到 ‹1/2› 的另一支、上下文还是原来那支，模型会"答非所见"。
        session.EnsureTree();
        if (!running) Chat.Restore(session.Branch().Select(ToMessage));

        ClearConversation();

        // 看历史会话时不出现欢迎屏，但本机概况要在（它是这段对话的第一条信息）
        WelcomePanel.IsVisible = false;
        SidePanel.IsVisible = true;

        // 相邻的 assistant 记录必须合并成一个气泡：
        //    一次工具调用会存下两条 assistant（“想一段” + “结论”），
        //    若逐条渲染，历史里就会出现两个「已完成」两段深度思考，中间还夹着一大块空白。
        // ⭐ 数据源用 Branch() —— 只画**当前那一支**；
        //    同一位置的多个版本（编辑 / 重试产生的兄弟节点）用 ‹1/2› 切换。
        var branch = session.Branch();
        _branch = branch;

        var index = 0;
        while (index < branch.Count)
        {
            var entry = branch[index];

            if (entry.Role == "user")
            {
                HubAiMessages.Children.Add(MakeBubble(entry.Content, alignRight: true));
                AddBranchSwitcher(session, entry);
                index++;
                continue;
            }

            var head = entry;      // 这一坨的起点：切分支 / 重试都以它为准
            var mergedContent = new StringBuilder();
            var mergedReasoning = new StringBuilder();

            while (index < branch.Count && branch[index].Role != "user")
            {
                var part = branch[index];

                if (!string.IsNullOrWhiteSpace(part.Content))
                {
                    if (mergedContent.Length > 0) mergedContent.Append("\n\n");
                    mergedContent.Append(part.Content);
                }

                if (!string.IsNullOrEmpty(part.Reasoning))
                {
                    if (mergedReasoning.Length > 0) mergedReasoning.Append("\n\n");
                    mergedReasoning.Append(part.Reasoning);
                }

                index++;
            }

            // 正文和思考都空的一轮（旧存档里出现过：只存下角色、什么都没存到）——
            // 画出来就是一个没有内容的「已完成」气泡，直接跳过。
            if (mergedContent.Length == 0 && mergedReasoning.Length == 0) continue;

            var bubble = NewAssistantBubble();
            bubble.Box.IsVisible = true;

            // ⚠️ 只有真的攒到思考内容才画折叠块 —— 空的一块展开后什么都没有。
            // ⚠️ 历史回放与实时气泡共用同一套轻量折叠（MakeCollapsible）；
            //    存档里只存了思考文本、没有工具调用记录 ⇒ 回放只有一段思考，这属于正常。
            if (mergedReasoning.Length > 0)
            {
                var think = MakeCollapsible("深度思考", null);
                think.Body.Children.Add(MakeThinkSegment(mergedReasoning.ToString()));
                bubble.Steps.Children.Add(think.Root);
            }

            bubble.Status.Text = "已完成";
            MarkdownText.Apply(bubble.Body, mergedContent.ToString());

            // 历史里只存了文本，但元数据行不能少：没有复制/重试和模型用量，记录就不完整。
            var histPalette = BubblePalette();
            var copyText = mergedContent.ToString();

            // 格式必须与实时对话完全一致：
            //    `模型名 · N tokens · 参考价`。历史里存的是模型 **Id**，要反查成展示名。
            if (!string.IsNullOrWhiteSpace(session.Model))
            {
                var displayName = AiModelStore.All
                    .FirstOrDefault(m => string.Equals(m.Id, session.Model, StringComparison.OrdinalIgnoreCase))
                    ?.Name ?? session.Model;

                // AiUsage 是 record，只能走三参构造（输入 / 输出 / 合计）
                var cost = EstimateCost(new AiUsage(
                    session.Tokens * 7 / 10,
                    session.Tokens * 3 / 10,
                    session.Tokens));

                bubble.MetaText.Text = session.Tokens > 0
                    ? $"{displayName} · {session.Tokens:N0} tokens · {cost}"
                    : displayName;
            }

            bubble.MetaActions.Children.Add(MakeIconButton("\uE8C8", "复制", histPalette.SubText, () => CopyText(copyText)));

            // ⭐「重试」改成**在这一轮的提问下面长出一个兄弟回答**，
            //    不再以"再问一遍"的方式追加一条新提问（那样两个回答会串在一条线上）。
            var retryHead = head;
            bubble.MetaActions.Children.Add(MakeIconButton("\uE72C", "重试", histPalette.SubText, () => RetryFrom(retryHead)));
            AddBranchSwitcher(session, head);
        }

        // 页脚属于"这一段对话的存档"，正在生成时不能压在实时气泡上面
        if (!running && !string.IsNullOrEmpty(session.Model) && session.Tokens > 0)
            AddHistoryFooter(session.Model, session.Tokens);

        if (running)
        {
            // 在飞的那一轮的**提问**还没进存档（新对话的首轮尤其明显）—— 补一个用户气泡，
            // 否则切回来只能看到一段光秃秃的回答，不知道自己问的是什么。
            var asked = _runtime.Chat.Snapshot().LastOrDefault(m => m.Role == "user");
            if (asked?.Content is { Length: > 0 } question
                && _branch.LastOrDefault(x => x.Role == "user")?.Content != question)
            {
                HubAiMessages.Children.Add(MakeBubble(question, alignRight: true));
            }

            // 这段正在后台生成：历史照常画，末尾再接一个实时气泡。
            var resumed = NewAssistantBubble();
            _liveBubble = resumed;
            resumed.Box.IsVisible = true;
            SetBusy(true);
            PaintLive(force: true);
        }
        else if (_busy)
        {
            // ⚠️ 必须复位：从"生成中的会话"切到空闲会话时，否则输入框一直灰着、按钮还显示"停止"。
            SetBusy(false);
        }

        ScrollToBottom();

        if (_repaintAfterTheme)
        {
            _repaintAfterTheme = false;

            // 重画只回放存档，前一回答末尾那排按钮不在存档里（而且刚被 Restore 清空了）—— 放回去再画
            if (_repaintActions is { Count: > 0 })
            {
                _runtime.Chat.Session.Actions.Clear();
                _runtime.Chat.Session.Actions.AddRange(_repaintActions);
            }

            _repaintActions = null;
            _repaintSessionId = null;
            RenderActions(_runtime);

            // 重画后滚动上限还是旧的，上面那次 ScrollToBottom 的距离判据会误判成
            // "用户在看上面"而跳过；这里用户刚点完底部的按钮，直接落到最底。
            // ⚠️ 移植：WinUI 的 UpdateLayout + ChangeView → Avalonia 的 UpdateLayout + ScrollToEnd。
            HubAiMessages.UpdateLayout();
            ChatScroll.ScrollToEnd();
        }
    }

    /// <summary>
    /// 在气泡下面挂一条「‹ 1/2 ›」—— 同一个位置有多个版本时才出现。
    /// ⛔ 别自作主张把旧版本删掉：那是用户"编辑 / 重试"之前的内容，删了就找不回来。
    /// </summary>
    private void AddBranchSwitcher(ChatSession session, SessionEntry entry)
    {
        var siblings = session.Siblings(entry);
        if (siblings.Count < 2) return;

        var position = siblings.FindIndex(e => e.Id == entry.Id);
        if (position < 0) return;

        var palette = BubblePalette();

        Button MakeArrow(string glyph) => new()
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 10 },
            Background = null,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4, 1, 4, 1),
            MinHeight = 0,
            MinWidth = 0,
            Foreground = palette.SubText,
        };

        var prev = MakeArrow("\uE76B");   // ChevronLeft
        var next = MakeArrow("\uE76C");   // ChevronRight

        prev.IsEnabled = position > 0;
        next.IsEnabled = position < siblings.Count - 1;

        prev.Click += (_, _) => SwitchBranch(session, siblings[Math.Max(0, position - 1)]);
        next.Click += (_, _) => SwitchBranch(session, siblings[Math.Min(siblings.Count - 1, position + 1)]);

        var label = new TextBlock
        {
            Text = $"{position + 1}/{siblings.Count}",
            FontSize = 11,
            Foreground = palette.SubText,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = entry.Role == "user" ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Margin = new Thickness(entry.Role == "user" ? 0 : 8, 0, entry.Role == "user" ? 8 : 0, 4),
        };

        row.Children.Add(prev);
        row.Children.Add(label);
        row.Children.Add(next);

        HubAiMessages.Children.Add(row);
    }

    /// <summary>
    /// 切到同一位置的另一个版本：把 currentId 挪到那一支的**叶子**上再整页重画。
    /// ⚠️ 必须落到叶子，否则只显示半截，后面的回合看起来像"没了"。
    /// 整页重画靠 LoadSessions 末尾「重设选中项」触发 SelectionChanged 完成。
    /// </summary>
    private void SwitchBranch(ChatSession session, SessionEntry target)
    {
        ChatSessionStore.SetCurrent(session.Id, session.LeafOf(target.Id));
        LoadSessions();
        AppLog.Step("hubai", $"切换历史分支｜会话={session.Id}｜目标节点={target.Id}｜叶子节点={session.LeafOf(target.Id)}");
    }

    /// <summary>
    /// 「重试」：以这条回答的**提问**为父节点，重新生成一个兄弟回答。
    /// 旧回答不删 —— 它变成同一位置的另一个版本，用 ‹1/2› 切回来。
    /// </summary>
    private void RetryFrom(SessionEntry assistant)
    {
        if (_busy) return;

        var user = _branch.FirstOrDefault(e => e.Id == assistant.ParentId);
        if (user is null || user.Role != "user") return;

        ForkForRetry(user);
        HubAiInput.Text = user.Content;
        _ = SendAsync();
    }

    /// <summary>编辑重发：新的提问挂在**旧提问的父节点**下（与旧提问并列成两支）。</summary>
    private void ForkForEdit(SessionEntry oldUser)
    {
        var index = _branch.FindIndex(e => e.Id == oldUser.Id);

        _forkPending = true;
        _forkAppendUser = true;
        _forkParentId = oldUser.ParentId;
        _forkKeep = index < 0 ? 0 : index;
    }

    /// <summary>重新生成：新的回答挂在**同一个提问**下（与旧回答并列成两支）。</summary>
    private void ForkForRetry(SessionEntry user)
    {
        var index = _branch.FindIndex(e => e.Id == user.Id);

        _forkPending = true;
        _forkAppendUser = false;             // 提问已经在上下文里，别再加一遍
        _forkParentId = user.Id;
        _forkKeep = index < 0 ? _branch.Count : index + 1;
    }

    /// <summary>清掉对话气泡，**保留开头那两张卡**（本机概况 / 初步判断）。</summary>
    /// <summary>
    /// 清掉对话气泡，**保留欢迎屏**。
    /// 诊断卡在右栏，消息流里只剩「欢迎屏（静态）+ 动态消息」，所以保留 1 个。
    /// </summary>
    private void ClearConversation()
    {
        while (HubAiMessages.Children.Count > 1)
            HubAiMessages.Children.RemoveAt(HubAiMessages.Children.Count - 1);
    }

    /// <summary>
    /// 回答结束后存档：
    /// 只把本轮新增的轮次（<paramref name="before"/> 之后的）挂到发起时的叶子
    /// （<paramref name="forkParentId"/>）下面，而不是整篇覆盖 ——
    /// 「生成中切走、回头再切回来」这类多入口才不会把同一段存两遍。
    /// 没等到回答（如刚发就取消）时快照里没有 assistant 轮次，不落盘。
    /// </summary>
    private void PersistSession(HubAiRuntime rt, string? sessionId, string? forkParentId, int before, AiUsage usage)
    {
        var snapshot = rt.Chat.Snapshot();

        // 这一轮真正新增的部分（用户的那条提问 + 模型的回答，含工具往返产生的中间 assistant）
        var turns = snapshot.Skip(Math.Min(before, snapshot.Count)).ToList();
        if (turns.Count == 0) return;

        // ⛔ 判据是「**有正文的**助手回合」，不是「有 assistant 角色」——
        //    否则"只出了思考、正文一个字没回来"的那一轮也会被存档，
        //    历史里就留下一个展开只有思考、正文空白的「已完成」气泡。
        if (!turns.Any(m => m.Role == "assistant" && !string.IsNullOrWhiteSpace(m.Content))) return;

        var firstUser = turns.FirstOrDefault(m => m.Role == "user")?.Content ?? "未命名对话";

        var id = ChatSessionStore.SaveBranch(
            sessionId == HubAiRuntime.DraftKey ? null : sessionId,
            forkParentId,
            turns,
            firstUser,
            App.Settings.Current.HubAiModel,
            usage.TotalTokens);

        // 新对话第一次存档才生成真实 id：把 draft 运行时挂过去（上下文不断档），页面状态同步。
        // 只在用户还停在这条会话上时才动 _currentSessionId（生成期间切走了就别越权）。
        if (id is not null && id != sessionId)
        {
            HubAiRuntime.AdoptDraft(id);
            if (ReferenceEquals(_runtime, rt) && _currentSessionId is null)
                _currentSessionId = id;
        }

        if (id is { Length: > 0 })
        {
            App.Settings.Current.HubAiLastSessionId = id;
            App.Settings.Save();
        }

        LoadSessions();
    }

    /// <summary>恢复历史时，把这次对话的模型与累计用量也补在底下。</summary>
    /// <summary>历史页脚的标记，发送新消息时按它清掉。</summary>
    private const string HistoryFooterTag = "history-footer";

    private void AddHistoryFooter(string model, int tokens)
    {
        var palette = BubblePalette();

        HubAiMessages.Children.Add(new TextBlock
        {
            Text = $"{model} · 本次对话共 {tokens:N0} tokens",
            FontSize = 11,
            Foreground = palette.SubText,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 4, 0),
            Tag = HistoryFooterTag,
        });

        ScrollToBottom();
    }
}
