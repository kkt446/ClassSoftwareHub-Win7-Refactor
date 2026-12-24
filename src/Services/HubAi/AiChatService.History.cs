using System;
using System.Collections.Generic;
using System.Linq;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services.HubAi;

public sealed partial class AiChatService
{
    /// <summary>
    /// 裁剪历史。
    /// <para>
    /// ⛔⛔ 必须**按回合裁剪**。逐条 <c>RemoveAt</c> 的落点可以正好切在
    /// 「assistant(tool_calls) → tool(result)」这一组中间：assistant 被删掉、tool 留下，
    /// 下一次请求服务端直接 400 ——`Messages with role 'tool' must be a response to a preceding
    /// message with 'tool_calls'`。这类错误只在"攒够消息 + 恰好调过工具"时才复现，
    /// 手测几乎撞不上，所以裁剪单位必须是**整个回合**，不能是单条消息。
    /// </para>
    /// <para>
    /// 回合 = 一条 user 起到下一条 user 之前（含中间所有 assistant / tool）。
    /// 永远保住 system 与**最后一个回合**（用户这次问的话），否则等于答非所问。
    /// </para>
    /// </summary>
    /// <param name="contextLimitChars">用户给这条模型设的近似字符预算，0 = 不限。</param>
    private void TrimHistory(int contextLimitChars = 0)
    {
        var system = _messages.Count > 0 && _messages[0].Role == "system" ? _messages[0] : null;
        var body = system is null ? _messages.ToList() : _messages.Skip(1).ToList();

        // 开头若有不以 user 起始的残段（历史被更早的版本裁过 / 手工改过），单独算作第 0 个回合
        var turns = new List<List<AiMessage>>();
        foreach (var message in body)
        {
            if (message.Role == "user" || turns.Count == 0) turns.Add(new List<AiMessage>());
            turns[^1].Add(message);
        }

        var drop = 0;
        while (turns.Count - drop > 1)
        {
            var count = (system is null ? 0 : 1) + turns.Skip(drop).Sum(t => t.Count);
            var chars = turns.Skip(drop).SelectMany(t => t).Sum(TokenChars);

            var overCount = count > MaxHistoryMessages;
            var overChars = contextLimitChars > 0 && chars > contextLimitChars;
            if (!overCount && !overChars) break;

            drop++;
        }

        if (drop > 0)
        {
            _messages.Clear();
            if (system is not null) _messages.Add(system);
            foreach (var turn in turns.Skip(drop)) _messages.AddRange(turn);

            // 丢掉的这部分不直接销毁：攒起来，够量了压成一段要点拼进 system。
            // ⚠️ 别在这里同步调模型 —— 本方法在每轮请求前都会跑，压一次就多一次往返。
            foreach (var turn in turns.Take(drop)) _pendingDrop.AddRange(turn);

            AppLog.Step("hubai", $"历史裁剪｜丢弃回合={drop}｜保留条数={_messages.Count}");
        }

        EnsureToolPairing();
    }

    /// <summary>一条消息占的近似字符数（思考过程也要算，它同样占上下文）。</summary>
    private static int TokenChars(AiMessage message) =>
        message.Content.Length + (message.Reasoning?.Length ?? 0);

    /// <summary>
    /// 兜底：保证 <c>tool</c> 消息永远有配对的 <c>assistant.tool_calls</c>，反之亦然。
    /// <para>
    /// 按回合裁剪本身不会产生孤儿；这里防的是**历史里本来就有的破损结构**
    /// （更早的版本逐条裁过、或存档来自旧格式）。OpenAI 兼容接口对这类结构一律直接 400，不容错。
    /// </para>
    /// <para>
    /// ⛔⛔ **摘除必须整组摘，这是这个函数最容易写错的地方**。
    /// 以前是「边遍历边把 tool 消息 <c>Add</c> 进结果，发现这组没答全再 <c>RemoveAt(owner)</c>」——
    /// 只摘掉发起方 assistant，已经加进去的那几条 tool 就留在了结果里，成了
    /// 「前面没有 tool_calls 的 tool 消息」，服务端照样 400（防 400 的函数自己制造 400）。
    /// 现在的做法：一组 <c>tool</c> 消息**先暂存在待定列表里**，
    /// 等这组关上且答全了才整体落进 rebuilt；没答全就整组丢弃，不需要算下标位移。
    /// </para>
    /// <para>
    /// 触发场景（用户侧看是"同一个会话突然每问必报错，只能新建对话"）：
    /// 模型一轮点了两个工具，第一个跑完、第二个没跑用户就点了「停止」，历史里留下半应答的工具组。
    /// </para>
    /// </summary>
    private void EnsureToolPairing()
    {
        // ⚠️ 这里**不能**再写「一条 tool 都没有就提前返回」。
        //    以前那行是为了省一次遍历，代价是漏掉了反方向：历史里可能有「assistant 带 tool_calls、
        //    后面一条 tool 都没有」的破损结构（存档裁在工具组中间、或旧版本写坏），
        //    它同样会被服务端 400 打回，而早退让这个函数对它视而不见。
        //    现在的循环方向本身就覆盖两侧，早退只会让说明与行为对不上，删掉即可。

        var rebuilt = new List<AiMessage>(_messages.Count);

        // ── 当前这一组 tool_calls 的状态 ──
        HashSet<string>? awaiting = null;        // 还没等到应答的调用 id；null = 当前不在组里
        var ownerIndex = -1;                      // 发起方 assistant 在 rebuilt 里的下标
        var pendingTools = new List<AiMessage>(); // ⚠️ 本组**已配上对**的 tool 消息，暂不落进 rebuilt
        var dropped = 0;

        void CloseToolGroup()
        {
            if (awaiting is null) return;

            var missing = awaiting;
            var index = ownerIndex;
            var tools = pendingTools;

            awaiting = null;
            ownerIndex = -1;
            pendingTools = new List<AiMessage>();

            // 防御：awaiting 与 ownerIndex 是同时设置/同时清空的一对，理论上走不到这里。
            // 真走到了也绝不能拿 -1 去索引 —— 一个 ArgumentOutOfRange 会把整轮对话打断，
            // 而工具结果本来就只是中间态，丢掉不影响后续。
            if (index < 0)
            {
                dropped += tools.Count;
                return;
            }

            // 答全了：发起方已经在 rebuilt 里（位置上也对），把它的 tool 结果按原顺序补在它后面。
            // 关闭只发生在遇到下一条非 tool 消息时，所以此刻 rebuilt 末尾正是这一组。
            // ⚠️ 只有这条分支会把 tool 消息落进 rebuilt —— 这就是"不会有孤儿 tool"的保证。
            if (missing.Count == 0)
            {
                rebuilt.AddRange(tools);
                return;
            }

            // 没答全 —— 这组留着服务端照样报错，**连发起方带工具结果整组摘掉**。
            // ⚠️ 工具结果停在 pendingTools 里、从来就没进过 rebuilt，所以"整组摘除"只需要处理
            //    发起方这一条，不需要算 RemoveAt 的下标位移（老代码正是在这里留下孤儿的）。
            //    而缺了应答的 assistant.tool_calls 本身也是硬错误：每个 tool_call id 都必须有一条 tool 回应。
            var owner = rebuilt[index];
            if (string.IsNullOrWhiteSpace(owner.Content))
            {
                // 这一轮本来就只是为了调工具、没说人话：整条删掉，否则服务端会报
                // `content or tool_calls must be set`。
                rebuilt.RemoveAt(index);
            }
            else
            {
                // 已经对用户说出口的话不能删（会让对话出现断层），只把 tool_calls 摘掉留正文。
                rebuilt[index] = new AiMessage(owner.Role, owner.Content) { Reasoning = owner.Reasoning };
            }

            // 只用于日志：发起方 1 条 + 它的工具结果若干条
            dropped += tools.Count + 1;
        }

        foreach (var message in _messages)
        {
            if (message.Role == "tool")
            {
                // 有主（id 在等待集合里）就先进暂存区；没主就是历史里天然的孤儿，直接丢
                if (awaiting is not null && message.ToolCallId is { } id && awaiting.Remove(id))
                    pendingTools.Add(message);
                else
                    dropped++;

                continue;
            }

            CloseToolGroup();

            if (message.Role == "assistant" && message.ToolCalls is { Count: > 0 } calls)
            {
                awaiting = new HashSet<string>(calls.Select(c => c.Id), StringComparer.Ordinal);
                // 先记下标、再 Add：ownerIndex 指向的就是下面这条 assistant
                ownerIndex = rebuilt.Count;
            }

            rebuilt.Add(message);
        }

        CloseToolGroup();

        if (dropped == 0) return;

        _messages.Clear();
        _messages.AddRange(rebuilt);
        AppLog.Step("hubai", $"历史修复｜动作=清除无法配对的工具调用/结果｜条数={dropped}");
    }

    private static string DescribeTool(string id) => id switch
    {
        "get_machine_snapshot" => "正在读取本机概况",
        "list_disk_folders" => "正在统计目录占用，可能需要一会儿",
        "search_software_library" => "正在检索软件库",
        "list_installed_apps" => "正在核对已安装的软件",
        "list_startup_items" => "正在读取开机启动项",
        "list_documents" => "正在浏览电教指南库",
        "read_document" => "正在阅读文档正文",
        _ => "正在处理",
    };

    /// <summary>工具跑完后留在对话流里的痕迹文案（过去式，和 <see cref="DescribeTool"/> 的进行式区分）。</summary>
    private static string DescribeToolDone(string id) => id switch
    {
        "get_machine_snapshot" => "已读取本机概况",
        "list_disk_folders" => "已统计目录占用",
        "search_software_library" => "已检索软件库",
        "list_installed_apps" => "已核对已安装软件",
        "list_startup_items" => "已读取开机启动项",
        "list_documents" => "已浏览电教指南库",
        "read_document" => "已阅读文档正文",
        _ => "已完成一次工具调用",
    };
}
