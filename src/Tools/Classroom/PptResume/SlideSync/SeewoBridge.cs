// 本文件移植自 ClassSlideSync（MIT License, Copyright (c) 2026 kkt446），原项目见 NOTICE.md。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    /// <summary>
    /// One reading of 希沃白板5's MCP service. Values are deliberately "best effort":
    /// a failed call leaves Showing=false and puts the reason in Diag, but never throws.
    /// </summary>
    public sealed class SeewoState
    {
        public bool Found;              // the MCP server answered at least one request
        public bool Showing;            // shellContext.workingMode says Display
        public string Title = "";       // courseware name
        public int Current;             // 1-based page, 0 when unknown
        public int SlideCount;          // 0 when unknown
        public string WorkingMode = ""; // raw workingMode ("Display" / "Edit" / ...)
        public string ShellId = "";     // en_find_shells[].id, needed by the other tools
        public string Endpoint = "";    // http://127.0.0.1:7916/mcp
        public string Diag = "";        // one line, already prefixed with "seewo:"
        public bool Running;            // EasiNote process is alive
    }

    /// <summary>
    /// Reads 希沃白板5 (EasiNote) through its in-process MCP server.
    ///
    /// This is a pure external client: it never loads an EasiNote plugin, never starts
    /// EasiNote, and never writes to its install folder. The server is discovered from
    /// %APPDATA%\Seewo\SeewoAIVoiceAssistant\McpServers\EasiNote.mcp.json first, then by
    /// probing a small candidate port list. Nothing is hard-coded as "the" port: a failed
    /// endpoint is forgotten and the whole discovery is repeated later.
    ///
    /// The protocol is MCP's "streamable HTTP" JSON-RPC transport:
    ///   initialize -> notifications/initialized -> tools/list -> tools/call
    /// with Accept: application/json, text/event-stream and Mcp-Session-Id on later calls.
    /// Responses may be plain JSON or SSE; both are accepted.
    ///
    /// All network calls are capped at 1.5 s. Every public method swallows its exceptions
    /// and reports through the return value / Diag instead, because the engine thread must
    /// never die because a whiteboard was updating itself.
    /// </summary>
    public sealed partial class SeewoBridge : IDisposable
    {
        public const string KeyPrefix = "希沃:";

        const string ProtocolVersion = "2024-11-05";
        const int RequestTimeoutMs = 1500;
        const int ProbeTtlMs = 30000;      // a failed discovery is not repeated for 30 s
        const int RetryProbeMs = 1000;     // a working endpoint that failed is re-probed soon
        const int MaxBodyBytes = 512 * 1024;
        // 一轮端口探测的总预算（含配置里给的 URL）。串行握手最多 2.5 s，
        // 再久就不如让这一拍直接报"没找到"——引擎线程在等它。
        const int DiscoverBudgetMs = 2500;

        static readonly int[] CandidatePorts = { 7916, 7917, 13247, 19463, 27733 };

        static readonly HttpClient Http = CreateHttp();

        readonly Ledger ledger;
        readonly CancellationTokenSource disposed = new CancellationTokenSource();

        string baseUrl = "";
        string sessionId = "";
        bool initialized;
        bool disposedFlag;
        // 工具表不再原地 Clear+Add：GotoSlide 在另一条线程上遍历它，
        // List 的版本号一变就抛 "Collection was modified"（被上层吞成"希沃跳页出错"）。
        // 现在改成"新建一张表 → 整体换引用"，读过引用的线程手里永远是完整的一张旧表。
        List<ToolDef> tools = new List<ToolDef>();

        // 握手闸：同一时刻只允许一条线程 initialize。
        readonly object initGate = new object();

        DateTime nextProbeAt = DateTime.MinValue;
        int nextId;
        string lastDiag = "";
        string lastError = "";
        string lastSeewoTitle = "";
        string lastShellId = "";

        public SeewoBridge(Ledger ledger)
        {
            this.ledger = ledger;
        }

        public bool Diag { get; set; }

        // 状态缓存：GetState() 被引擎的高频循环调用，见方法头的节流说明。
        SeewoState? cachedState;
        DateTime cachedAt = DateTime.MinValue;

        // 上一次成功的页数：MCP 短暂丢壳时用来兜住卡片，别让"希沃闪了一下"变成"课件关了"。
        int lastSlideCount;

        // 熔断：希沃卡死（TCP 连着但不应答）时一次 GetState 最坏 3 x 1500ms = 4.5 秒，
        // 足够把引擎线程拖住、卡片跟着不刷新。对照 COM 那条路的 NoteComCost。
        const int SlowStateMs = 1200;
        const int CooldownSeconds = 6;
        DateTime cooldownUntil = DateTime.MinValue;

        /// <summary>
        /// Ask EasiNote for its current state. Never throws; on any failure the returned
        /// object simply has Showing=false and a human-readable Diag.
        /// </summary>
        public SeewoState GetState()
        {
            // 节流：一次取状态要发 3 个 HTTP 请求（en_find_shells / courseware_info /
            // slide_info），而引擎每 250 毫秒走一步、有 7 个地方会来问希沃。不拦一下就是
            // 每秒 12 个请求打在本机 MCP 上，白烧 CPU 还把日志刷满。500 毫秒的缓存对翻页
            // 来说是看不出来的延迟，只有"课件刚打开"那一瞬间可能慢半拍。
            var now = DateTime.UtcNow;
            // 熔断期间一个 HTTP 都不发，直接拿上一次的结果顶着（卡片不卡，页码暂停刷新）。
            if (now < cooldownUntil) return cachedState != null ? cachedState : new SeewoState();
            if (cachedState != null && (now - cachedAt).TotalMilliseconds < 500) return cachedState;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var st = GetStateUncached();
            sw.Stop();
            cachedState = st;
            cachedAt = DateTime.UtcNow;
            if (sw.ElapsedMilliseconds > SlowStateMs) NoteSlowState(sw.ElapsedMilliseconds);
            return st;
        }

        void NoteSlowState(long ms)
        {
            cooldownUntil = DateTime.UtcNow.AddSeconds(CooldownSeconds);
            lastError = "希沃响应慢（" + ms + " ms）";
            try { ledger.Log("seewo: GetState took " + ms + " ms -- cooldown " + CooldownSeconds + "s"); }
            catch { }
        }

        /// <summary>一次真正的取数：可能发 3 个 HTTP 请求，任何失败都折成 Diag。</summary>
        SeewoState GetStateUncached()
        {
            var st = new SeewoState();
            if (disposedFlag) { st.Diag = "seewo: client disposed"; return st; }

            try
            {
                st.Running = LooksRunning();
                if (!EnsureSessionForCall())
                {
                    st.Diag = "seewo: no mcp server";
                    return st;
                }

                st.Found = true;
                st.Endpoint = baseUrl;
                Interlocked.Exchange(ref lastMcpSeenTicks, DateTime.UtcNow.Ticks);

                // 1) en_find_shells gives us the shell id and the authoritative workingMode.
                //    searchingMode=All so edit-mode courseware is visible too; a Display shell
                //    wins over an edit shell when the teacher has several tabs open.
                var shells = CallTool("en_find_shells", new Dictionary<string, object> { ["searchingMode"] = "All" });
                if (shells.Ok)
                {
                    using (var doc = JsonDocument.Parse(shells.Body)) ParseShells(doc.RootElement, st);
                }
                else
                {
                    HandleCallFailure(shells);   // not fatal by itself; the info call may still work
                }
                if (st.ShellId.Length > 0) lastShellId = st.ShellId;
                else if (lastShellId.Length > 0) st.ShellId = lastShellId;   // 壳重建时别把自己认识的壳丢了

                // 2) Title / slide count / shellContext.workingMode. shellId is required in the
                //    measured build; when discovery somehow missed it, try without and let the
                //    server decide (never assume the call succeeded).
                var infoArgs = new Dictionary<string, object>();
                if (st.ShellId.Length > 0) infoArgs["shellId"] = st.ShellId;
                var info = CallTool("get_current_courseware_info", infoArgs);
                if (info.Ok)
                {
                    using (var doc = JsonDocument.Parse(info.Body)) ParseCourseware(doc.RootElement, st);
                }
                else
                {
                    HandleCallFailure(info);
                    if (st.Title.Length == 0)
                    {
                        // MCP 偶尔会短暂丢掉 shell（实测：退出授课的一瞬间 en_find_shells 返回空、
                        // get_current_courseware_info 报"没有绑定 shellId"）。这时候不能当成
                        // "课件关了"，否则卡片被清空、这堂课也没法收尾 —— 沿用上一次的课件名与页数。
                        if (lastSeewoTitle.Length > 0 && !shells.Ok)
                        {
                            st.Title = lastSeewoTitle;
                            st.SlideCount = lastSlideCount;
                            st.ShellId = lastShellId;
                            st.Diag = "seewo: " + Short(info.Error);
                        }
                        else
                        {
                            st.Diag = "seewo: " + Short(info.Error);
                            return st;
                        }
                    }
                }
                if (st.ShellId.Length > 0) lastShellId = st.ShellId;

                // 3) Current page. get_slide_info returns Markdown; the measured line is
                //    "- 序号(1-base): 4" plus "- 工作模式: Edit|Display".
                var slideArgs = new Dictionary<string, object>();
                if (st.ShellId.Length > 0) slideArgs["shellId"] = st.ShellId;
                var slide = CallTool("get_slide_info", slideArgs);
                if (slide.Ok)
                {
                    using (var doc = JsonDocument.Parse(slide.Body)) ParseSlideInfo(doc.RootElement, st);
                }
                else
                {
                    // A missing get_slide_info is not fatal: title/count from the first call
                    // still let the card show a useful state.
                    HandleCallFailure(slide);
                }

                lastError = "";
                Normalize(st);

                if (st.Title.Length == 0)
                {
                    st.Showing = false;
                    st.Diag = "seewo: no courseware open (" + Mode(st) + ")";
                    LogDiag(st.Diag);
                    return st;
                }

                lastSeewoTitle = st.Title;
                if (st.SlideCount > 0) lastSlideCount = st.SlideCount;
                if (st.Showing)
                {
                    // 实测要求的格式：seewo: <课件名> page 4/10 (Display)
                    st.Diag = "seewo: " + st.Title + " page " + (st.Current > 0 ? st.Current.ToString() : "?")
                        + "/" + (st.SlideCount > 0 ? st.SlideCount.ToString() : "?")
                        + " (" + Mode(st) + ")";
                }
                else
                {
                    st.Diag = "seewo: " + st.Title + " idle "
                        + (st.SlideCount > 0 ? st.SlideCount.ToString() : "?")
                        + " pages (" + Mode(st) + ")";
                }
                LogDiag(st.Diag);
            }
            catch (Exception ex)
            {
                DropEndpoint("state failed");
                LogError("seewo: state failed: " + ex.GetType().Name + " " + Short(ex.Message));
                st.Diag = "seewo: no mcp server";
            }

            return st;
        }

        /// <summary>
        /// Try to jump the current EasiNote show. Returns "" on success, or a short Chinese
        /// message suitable for the card's status line. Never throws.
        /// </summary>
        public string GotoSlide(int index)
        {
            if (index <= 0) return "页码无效";
            if (disposedFlag) return "希沃白板连接已关闭";

            try
            {
                if (!EnsureSessionForCall()) return "希沃白板没有响应";
                // 取一次工具表快照：LoadTools 会在另一条线程上整表换引用。
                var tl = tools;
                if (tl.Count == 0) { LoadTools(); tl = tools; }

                // 台账里只有「希沃:课件名」，没有 shellId；跳页前先读一次当前壳。
                // 这里必须绕过 500ms 缓存：缓存里很可能正是“上一次没找到壳”的结论，
                // 老师刚在希沃里点开课件，缓存就会让跳页继续报“没有绑定 shellId”。
                if (lastShellId.Length == 0)
                {
                    var cur = GetStateUncached();
                    if (cur.ShellId.Length > 0) lastShellId = cur.ShellId;
                }
                if (lastShellId.Length == 0)
                {
                    // 希沃的跳页接口只能作用在“已经打开的课件”上（shellId 来自 en_find_shells），
                    // 没有能力替用户启动一份云课件。与其把 MCP 的英文报错甩给老师，不如说清楚。
                    ledger.Log("seewo: goto ignored -- no shell open");
                    return "希沃里还没打开这份课件：先在希沃白板里打开它，再点跳转";
                }

                // 用户 2026-10-18：在希沃的编辑视图（还没进全屏授课）里点卡片跳转，
                // 结果只切了页、人还留在编辑界面。先让希沃进授课视图，再跳页。
                var before = GetState();
                if (before.Found && before.Title.Length > 0 && !before.Showing
                    && tl.Exists(t => t.Name == "en_goto_app_ui"))
                {
                    var ui = CallTool("en_goto_app_ui", new Dictionary<string, object> { ["ui"] = "Display" });
                    if (ui.Ok)
                    {
                        System.Threading.Thread.Sleep(400);
                        cachedAt = DateTime.MinValue;   // 让下一次 GetState 读到真正的授课态
                        ledger.Log("seewo: enter display before jump");
                    }
                }

                ToolDef? tool = FindJumpTool();
                if (tool == null) return "希沃白板没有提供跳页接口";

                var args = BuildJumpArgs(tool, index, lastShellId);
                if (args == null) return "希沃白板的跳页接口参数不兼容";

                var r = CallTool(tool.Name, args);
                if (!r.Ok)
                {
                    HandleCallFailure(r);
                    return "希沃跳页失败：" + Short(r.Error);
                }
                return "";
            }
            catch (Exception ex)
            {
                return "希沃跳页出错：" + Short(ex.Message);
            }
        }



        static void ParseCourseware(JsonElement root, SeewoState st)
        {
            // shellContext carries the display flag and a second copy of the title/id.
            JsonElement sc;
            if (TryStructured(root, out sc))
            {
                JsonElement ctx;
                if (sc.TryGetProperty("shellContext", out ctx) && ctx.ValueKind == JsonValueKind.Object)
                {
                    string id = Str(ctx, "id");
                    string name = Clean(Str(ctx, "coursewareName"));
                    string mode = Str(ctx, "workingMode");
                    if (st.ShellId.Length == 0 && id.Length > 0) st.ShellId = id;
                    if (st.Title.Length == 0 && name.Length > 0) st.Title = name;
                    if (st.WorkingMode.Length == 0 && mode.Length > 0) st.WorkingMode = mode;
                }
            }

            string text = CollectText(root);
            WalkFields(root, delegate (string name, JsonElement value) { ApplyField(name, value, st); }, 0);

            string trimmed = text.Trim();
            if (trimmed.StartsWith("{", StringComparison.Ordinal) || trimmed.StartsWith("[", StringComparison.Ordinal))
            {
                try
                {
                    using (var doc = JsonDocument.Parse(trimmed))
                        WalkFields(doc.RootElement, delegate (string name, JsonElement value) { ApplyField(name, value, st); }, 0);
                }
                catch { }
            }
            else
            {
                ParseMarkdown(text, st, true);
            }
            Normalize(st);
        }

        static void ParseSlideInfo(JsonElement root, SeewoState st)
        {
            string text = CollectText(root);
            WalkFields(root, delegate (string name, JsonElement value) { ApplyField(name, value, st); }, 0);

            string trimmed = text.Trim();
            if (trimmed.StartsWith("{", StringComparison.Ordinal) || trimmed.StartsWith("[", StringComparison.Ordinal))
            {
                try
                {
                    using (var doc = JsonDocument.Parse(trimmed))
                        WalkFields(doc.RootElement, delegate (string name, JsonElement value) { ApplyField(name, value, st); }, 0);
                }
                catch { }
            }
            else
            {
                ParseMarkdown(text, st, false);
            }
            Normalize(st);
        }

        /// <summary>result.structuredContent, when the server sent one.</summary>
        static bool TryStructured(JsonElement result, out JsonElement structured)
        {
            structured = default(JsonElement);
            if (result.ValueKind != JsonValueKind.Object) return false;
            return result.TryGetProperty("structuredContent", out structured)
                && structured.ValueKind == JsonValueKind.Object;
        }

        static string Str(JsonElement obj, string name)
        {
            JsonElement v;
            if (!obj.TryGetProperty(name, out v)) return "";
            if (v.ValueKind == JsonValueKind.String) return (v.GetString() ?? "").Trim();
            if (v.ValueKind == JsonValueKind.Number) return v.GetRawText();
            return "";
        }

        static void ApplyField(string name, JsonElement value, SeewoState st)
        {
            if (string.IsNullOrEmpty(name)) return;
            string n = name.ToLowerInvariant();

            if (value.ValueKind == JsonValueKind.String)
            {
                string? s = value.GetString();
                if (string.IsNullOrEmpty(s)) return;
                s = s.Trim();

                if (n == "title" || n == "coursewarename" || n == "coursewaretitle" || n == "coursename")
                {
                    if (st.Title.Length == 0) st.Title = Clean(s);
                }
                else if (n == "workingmode" || n == "workmode" || n == "shellworkingmode")
                {
                    if (st.WorkingMode.Length == 0) st.WorkingMode = s;
                }
                else if (n == "shellid")
                {
                    if (st.ShellId.Length == 0) st.ShellId = s;
                }
                else if (n == "currentslide" || n == "currentpage" || n == "pagenumber" || n == "page")
                {
                    int v;
                    if (int.TryParse(s, out v)) st.Current = v;
                }
                else if (n == "slidecount" || n == "pagecount" || n == "totalpages" || n == "totalslides")
                {
                    int v;
                    if (int.TryParse(s, out v)) st.SlideCount = v;
                }
            }
            else if (value.ValueKind == JsonValueKind.Number)
            {
                int v = Number(value);
                if (n == "slidecount" || n == "pagecount" || n == "totalpages" || n == "totalslides")
                    st.SlideCount = v;
                else if (n == "currentslide" || n == "currentpage" || n == "pagenumber" || n == "page")
                    st.Current = v;
                else if (n == "slideindex")
                    st.Current = v + 1;   // 0-based; many MCP servers expose this name
            }
            else if (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False)
            {
                if (n == "isshowing" || n == "showing" || n == "presenting" || n == "ispresenting")
                    st.Showing = value.GetBoolean();
            }
        }

        static void ParseMarkdown(string text, SeewoState st, bool courseware)
        {
            if (string.IsNullOrEmpty(text)) return;

            string[] lines = text.Replace("\r", "").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line.StartsWith("```", StringComparison.Ordinal)) continue;
                line = line.TrimStart('#', '-', '*', '>', ' ').Trim();
                line = line.Replace("**", "").Replace("__", "").Replace("`", "").Trim();
                if (line.Length == 0) continue;

                if (courseware)
                {
                    if (st.Title.Length == 0)
                    {
                        var m = Regex.Match(line, @"(?:课件名称|课件名|课程名称|标题|courseware\s*name|title)\s*[:：]\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                        if (!m.Success)
                            m = Regex.Match(line, @"^(?:课件|courseware)\s*[:：]\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                        if (m.Success) st.Title = Clean(m.Groups[1].Value);
                    }

                    if (st.SlideCount <= 0)
                    {
                        var m = Regex.Match(line, @"(?:总页数|幻灯片总数|页数|共)\s*[:：]?\s*(\d+)\s*页?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                        if (m.Success) st.SlideCount = ParseInt(m.Groups[1].Value);
                    }
                }

                if (st.WorkingMode.Length == 0)
                {
                    var m = Regex.Match(line, @"(?:workingMode|工作模式|当前模式)\s*[:：]\s*([A-Za-z\u4e00-\u9fa5]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    if (m.Success)
                    {
                        st.WorkingMode = m.Groups[1].Value.Trim();
                        if (ModeIsDisplay(st.WorkingMode)) st.Showing = true;
                    }
                }

                if (st.Current <= 0)
                {
                    // 实测 get_slide_info 的关键行：`- 序号(1-base): 4`
                    var m = Regex.Match(line, @"序号\s*\(\s*1\s*-\s*base\s*\)\s*[:：]\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    if (!m.Success)
                        m = Regex.Match(line, @"(?:当前页码|当前页|页码|current\s*page|page\s*number|page)\s*[:：]?\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    if (m.Success) st.Current = ParseInt(m.Groups[1].Value);
                    else
                    {
                        m = Regex.Match(line, @"第\s*(\d+)\s*页", RegexOptions.CultureInvariant);
                        if (m.Success) st.Current = ParseInt(m.Groups[1].Value);
                    }
                }

                if (st.SlideCount <= 0)
                {
                    var m = Regex.Match(line, @"(\d+)\s*/\s*(\d+)", RegexOptions.CultureInvariant);
                    if (m.Success)
                    {
                        if (st.Current <= 0) st.Current = ParseInt(m.Groups[1].Value);
                        st.SlideCount = ParseInt(m.Groups[2].Value);
                    }
                    else
                    {
                        m = Regex.Match(line, @"(?:共|总页数|总页)\s*[:：]?\s*(\d+)\s*页?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                        if (m.Success) st.SlideCount = ParseInt(m.Groups[1].Value);
                    }
                }
            }
        }

        static void WalkFields(JsonElement e, Action<string, JsonElement> visit, int depth)
        {
            if (depth > 12) return;
            if (e.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in e.EnumerateObject())
                {
                    visit(p.Name, p.Value);
                    WalkFields(p.Value, visit, depth + 1);
                }
            }
            else if (e.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in e.EnumerateArray()) WalkFields(item, visit, depth + 1);
            }
        }

        static string CollectText(JsonElement e)
        {
            var sb = new StringBuilder();
            CollectText(e, sb, 0);
            return sb.ToString();
        }

        static void CollectText(JsonElement e, StringBuilder sb, int depth)
        {
            if (depth > 12) return;
            if (e.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in e.EnumerateObject())
                {
                    if (p.Name.Equals("text", StringComparison.OrdinalIgnoreCase)
                        && p.Value.ValueKind == JsonValueKind.String)
                    {
                        string? s = p.Value.GetString();
                        if (!string.IsNullOrEmpty(s)) sb.AppendLine(s);
                    }
                    else
                    {
                        CollectText(p.Value, sb, depth + 1);
                    }
                }
            }
            else if (e.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in e.EnumerateArray()) CollectText(item, sb, depth + 1);
            }
        }

        static void Normalize(SeewoState st)
        {
            if (st.Current < 0) st.Current = 0;
            if (st.SlideCount < 0) st.SlideCount = 0;
            if (st.SlideCount > 0 && st.Current > st.SlideCount) st.Current = st.SlideCount;

            // The known API puts the display flag in shellContext.workingMode ("Display").
            // If it is absent, an explicit isShowing=true (handled in ApplyField) is the only
            // evidence we accept; guessing from "a page number exists" would record edit-mode
            // browsing as a lesson.
            if (ModeIsDisplay(st.WorkingMode)) st.Showing = true;
            if (string.IsNullOrEmpty(st.WorkingMode)) st.WorkingMode = st.Showing ? "Display" : "";
        }

        static bool ModeIsDisplay(string mode)
        {
            if (string.IsNullOrWhiteSpace(mode)) return false;
            string m = mode.ToLowerInvariant();
            return m.Contains("display") || m.Contains("show") || m.Contains("present")
                || m.Contains("fullscreen") || mode.Contains("放映");
        }

        static string Mode(SeewoState st)
        {
            return st.WorkingMode.Length > 0 ? st.WorkingMode : "unknown";
        }

        static int Number(JsonElement v)
        {
            int i;
            if (v.TryGetInt32(out i)) return i;
            double d;
            if (v.TryGetDouble(out d)) return (int)Math.Round(d);
            return 0;
        }

        static int ParseInt(string s)
        {
            int v;
            return int.TryParse(s, out v) ? v : 0;
        }

        static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Trim().Trim('"', '\'', '“', '”', '`').Trim();
            return s.Length > 200 ? s.Substring(0, 200) : s;
        }

        static string Short(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length > 300 ? s.Substring(0, 300) : s;
        }

        // ------------------------------------------------------------------ jump tool lookup

        ToolDef? FindJumpTool()
        {
            // 只读一次引用：LoadTools 在另一条线程上换表时，这里手里仍然是一张不会变的旧表。
            var list = tools;

            // The measured build exposes goto_slide(shellId, slideNumber). Prefer it over
            // goto_next_slide / goto_prev_slide, which have no page argument.
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Name.Equals("goto_slide", StringComparison.OrdinalIgnoreCase)) return list[i];
            }

            for (int i = 0; i < list.Count; i++)
            {
                string n = list[i].Name.ToLowerInvariant();
                if (n.Contains("get") || n.Contains("list") || n.Contains("info")) continue;
                if ((n.Contains("goto") || n.Contains("go_to") || n.Contains("jump")
                     || n.Contains("navigate") || n.Contains("seek")
                     || (n.Contains("slide") && (n.Contains("show") || n.Contains("set") || n.Contains("select"))))
                    && !n.Contains("next") && !n.Contains("prev"))
                {
                    return list[i];
                }
            }
            return null;
        }

        static Dictionary<string, object>? BuildJumpArgs(ToolDef tool, int index, string shellId)
        {
            string[] candidates = { "slideNumber", "page", "pageNumber", "index", "slide", "number", "slideIndex" };

            if (!string.IsNullOrEmpty(tool.SchemaJson))
            {
                try
                {
                    using (var doc = JsonDocument.Parse(tool.SchemaJson))
                    {
                        JsonElement props;
                        if (doc.RootElement.ValueKind == JsonValueKind.Object
                            && doc.RootElement.TryGetProperty("properties", out props)
                            && props.ValueKind == JsonValueKind.Object)
                        {
                            string pageName = "";
                            for (int i = 0; i < candidates.Length; i++)
                            {
                                JsonElement ignored;
                                if (props.TryGetProperty(candidates[i], out ignored)) { pageName = candidates[i]; break; }
                            }
                            if (pageName.Length == 0) return null;   // schema exists but no page-like argument

                            var args = new Dictionary<string, object> { [pageName] = index };
                            // goto_slide in the measured build needs shellId as well.
                            JsonElement ignoredShell;
                            if (shellId.Length > 0 && props.TryGetProperty("shellId", out ignoredShell))
                                args["shellId"] = shellId;
                            return args;
                        }
                    }
                }
                catch { }
            }

            var fallback = new Dictionary<string, object> { ["page"] = index };
            if (shellId.Length > 0) fallback["shellId"] = shellId;
            return fallback;
        }

        // ------------------------------------------------------------------ logging

        void Log(string msg)
        {
            if (ledger == null) return;
            try { ledger.Log(msg); } catch { }
        }

        void LogDiag(string msg)
        {
            if (msg == lastDiag) return;
            lastDiag = msg;
            Log(msg);
        }

        void LogError(string msg)
        {
            if (msg == lastError) return;
            lastError = msg;
            Log(msg);
        }

        // ------------------------------------------------------------------ plumbing

        static HttpClient CreateHttp()
        {
            var handler = new SocketsHttpHandler
            {
                UseProxy = false,                       // loopback must never go through a proxy
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromMilliseconds(500),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                MaxConnectionsPerServer = 4
            };
            return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }

        public void Dispose()
        {
            if (disposedFlag) return;
            disposedFlag = true;
            try { disposed.Cancel(); } catch { }
            try { disposed.Dispose(); } catch { }
        }

        sealed class ToolDef
        {
            public string Name = "";
            public string SchemaJson = "";
        }

        sealed class McpConfig
        {
            public string Url = "";
            public int Pid;
            public string ProcessName = "";
        }

        sealed class RpcResult
        {
            public bool Ok;
            public bool Transport;
            public int Status;
            public string Body = "";
            public string Error = "";
            public string SessionId = "";

            public static RpcResult Success(string body)
            {
                return new RpcResult { Ok = true, Status = 200, Body = body ?? "" };
            }

            public static RpcResult Fail(bool transport, string error, int status = 0)
            {
                return new RpcResult { Ok = false, Transport = transport, Error = error ?? "", Status = status };
            }
        }
    }
}
