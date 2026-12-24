// 本文件移植自 ClassSlideSync（MIT License, Copyright (c) 2026 kkt446），原项目见 NOTICE.md。
// SeewoBridge 拆分：MCP 会话握手、JSON-RPC 调用、响应解析与状态解析。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    public sealed partial class SeewoBridge
    {
        // ------------------------------------------------------------------ MCP transport

        bool EnsureSessionForCall()
        {
            if (disposedFlag) return false;

            // 两条线程同时看到 initialized==false 时，会各发一次 initialize：后一条的
            // Mcp-Session-Id 覆盖前一条，前一条还在途的请求就被服务端判成 400，
            // HandleCallFailure 顺手把刚建好的端点整个 drop —— 表现是"希沃时好时坏、
            // 日志里成对出现 initialize / drop"。握手整段串行化，进闸后再复查一次状态。
            lock (initGate)
            {
                if (disposedFlag) return false;
                if (baseUrl.Length == 0 && !EnsureEndpoint()) return false;
                if (initialized) return true;
                if (!Initialize())
                {
                    DropEndpoint("initialize failed");
                    return false;
                }
                return true;
            }
        }

        bool Initialize()
        {
            try
            {
                var payload = new Dictionary<string, object>
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = NextId(),
                    ["method"] = "initialize",
                    ["params"] = new Dictionary<string, object>
                    {
                        ["protocolVersion"] = ProtocolVersion,
                        ["capabilities"] = new Dictionary<string, object>(),
                        ["clientInfo"] = new Dictionary<string, object>
                        {
                            ["name"] = "ClassSoftwareHub",
                            ["version"] = "1.0"
                        }
                    }
                };

                // baseUrl 可能刚被另一个线程的 DropEndpoint 清掉（引擎有多个地方并发来问希沃，
                // 一个超时正在 DropEndpoint，另一个已经走到这里）。拿局部变量再判一次：
                // 否则 Post("") 会抛 InvalidOperationException，日志里一串 fake 错误很误导。
                var url = baseUrl;
                if (url.Length == 0) return false;
                var r = Post(url, JsonSerializer.Serialize(payload), false);
                if (!r.Ok)
                {
                    LogError("seewo: initialize post failed: " + Short(r.Error));
                    return false;
                }
                if (r.SessionId.Length > 0) sessionId = r.SessionId;

                bool hasResult = false;
                using (var doc = JsonDocument.Parse(r.Body))
                {
                    JsonElement result;
                    hasResult = doc.RootElement.ValueKind == JsonValueKind.Object
                        && doc.RootElement.TryGetProperty("result", out result);
                }
                if (!hasResult)
                {
                    LogError("seewo: initialize response has no result: " + Short(r.Body));
                    return false;
                }

                initialized = true;

                // Notification: no id, server normally answers 202 with an empty body.
                var note = new Dictionary<string, object>
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "notifications/initialized"
                };
                // 同样用局部 url：这一步是 best-effort，baseUrl 被清空时直接跳过，
                // 不要再制造一条"InvalidOperationException"的假错误日志。
                try { if (url.Length > 0) Post(url, JsonSerializer.Serialize(note), true); } catch (Exception __ex) { AppLog.Catch("ppt", "希沃桥接 RPC", __ex, LogLevel.Debug); }

                LoadTools();
                return true;
            }
            catch (Exception ex)
            {
                LogError("seewo: initialize failed: " + Short(ex.Message));
                return false;
            }
        }

        void LoadTools()
        {
            if (!initialized) return;
            var r = CallRpc("tools/list", null, false);
            if (!r.Ok)
            {
                LogError("seewo: tools/list: " + Short(r.Error));
                return;
            }

            try
            {
                using (var doc = JsonDocument.Parse(r.Body))
                {
                    JsonElement result;
                    if (doc.RootElement.ValueKind != JsonValueKind.Object
                        || !doc.RootElement.TryGetProperty("result", out result)
                        || result.ValueKind != JsonValueKind.Object) return;

                    JsonElement arr;
                    if (!result.TryGetProperty("tools", out arr) || arr.ValueKind != JsonValueKind.Array) return;

                    // 先建新表，解析完成后再整体换引用（中途抛异常时旧表仍然完整可用）。
                    var list = new List<ToolDef>();
                    foreach (var item in arr.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        JsonElement nameEl;
                        if (!item.TryGetProperty("name", out nameEl) || nameEl.ValueKind != JsonValueKind.String) continue;
                        string? name = nameEl.GetString();
                        if (string.IsNullOrEmpty(name)) continue;

                        string schema = "";
                        JsonElement schemaEl;
                        if (item.TryGetProperty("inputSchema", out schemaEl)) schema = schemaEl.GetRawText();
                        list.Add(new ToolDef { Name = name, SchemaJson = schema });
                    }
                    tools = list;
                }
            }
            catch (Exception ex)
            {
                LogError("seewo: tools/list parse failed: " + Short(ex.Message));
            }
        }

        RpcResult CallTool(string name, Dictionary<string, object> args)
        {
            var prms = new Dictionary<string, object>
            {
                ["name"] = name,
                ["arguments"] = args ?? new Dictionary<string, object>()
            };

            var r = CallRpc("tools/call", prms, true);
            if (!r.Ok) return r;

            try
            {
                using (var doc = JsonDocument.Parse(r.Body))
                {
                    JsonElement result;
                    string error;
                    if (!TryGetResult(doc.RootElement, out result, out error))
                        return RpcResult.Fail(false, error, 200);

                    JsonElement isError;
                    if (result.ValueKind == JsonValueKind.Object
                        && result.TryGetProperty("isError", out isError)
                        && isError.ValueKind == JsonValueKind.True)
                    {
                        string text = CollectText(result).Trim();
                        return RpcResult.Fail(false, text.Length > 0 ? text : "tool returned isError", 200);
                    }

                    return RpcResult.Success(result.GetRawText());
                }
            }
            catch (Exception ex)
            {
                return RpcResult.Fail(false, "bad tool response: " + Short(ex.Message), 200);
            }
        }

        RpcResult CallRpc(string method, object? prms, bool allowReinit)
        {
            var payload = new Dictionary<string, object>
            {
                ["jsonrpc"] = "2.0",
                ["id"] = NextId(),
                ["method"] = method
            };
            if (prms != null) payload["params"] = prms;
            string json = JsonSerializer.Serialize(payload);

            // baseUrl 只读一次：另一个线程可能正好 DropEndpoint 把它清空，
            // Post("") 会抛 InvalidOperationException，被上层当成"传输失败"，
            // 顺手把整个端点又 drop 一遍。
            var url = baseUrl;
            if (url.Length == 0) return RpcResult.Fail(true, "no endpoint");

            var r = Post(url, json, true);
            if (!r.Ok && allowReinit && (r.Transport || r.Status == 400 || r.Status == 404 || LooksLikeSessionError(r.Body)))
            {
                initialized = false;
                sessionId = "";
                if (Initialize())
                {
                    url = baseUrl;
                    if (url.Length > 0) r = Post(url, json, true);
                }
            }
            return r;
        }

        RpcResult Post(string url, string payload, bool withSession)
        {
            if (disposedFlag) return RpcResult.Fail(true, "client disposed");

            HttpRequestMessage? req = null;
            try
            {
                req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                req.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
                req.Headers.TryAddWithoutValidation("User-Agent", "ClassSoftwareHub/1.0 SeewoMCP");
                // 注意：不要在 initialize 上带 MCP-Protocol-Version。实测 EasiNote 5.2.4
                // 会用它去校验协议版本并直接 400 "Unsupported protocol version"，
                // 而它协商出来的版本（2025-11-25）又比我们请求的 2024-11-05 新。
                // 会话建立后服务端也不要求这个头，带 Mcp-Session-Id 就够了。
                if (withSession && sessionId.Length > 0)
                    req.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);

                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(disposed.Token))
                {
                    cts.CancelAfter(RequestTimeoutMs);

                    HttpResponseMessage resp;
                    try
                    {
                        resp = Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                            .GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException)
                    {
                        return RpcResult.Fail(true, "timeout after " + RequestTimeoutMs + " ms");
                    }
                    catch (Exception ex)
                    {
                        return RpcResult.Fail(true, ex.GetType().Name + ": " + Short(ex.Message));
                    }

                    using (resp)
                    {
                        int status = (int)resp.StatusCode;
                        string sess = "";
                        IEnumerable<string>? vals;
                        if (resp.Headers.TryGetValues("Mcp-Session-Id", out vals) && vals != null)
                        {
                            foreach (var v in vals) { sess = v; break; }
                        }

                        string body;
                        try
                        {
                            body = resp.Content == null
                                ? ""
                                : resp.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
                        }
                        catch (OperationCanceledException)
                        {
                            return RpcResult.Fail(true, "timeout reading body after " + RequestTimeoutMs + " ms");
                        }
                        catch (Exception ex)
                        {
                            return RpcResult.Fail(true, "read failed: " + Short(ex.Message));
                        }

                        if (body.Length > MaxBodyBytes) body = body.Substring(0, MaxBodyBytes);
                        string mediaType = "";
                        try { mediaType = resp.Content?.Headers.ContentType?.MediaType ?? ""; } catch (Exception __ex) { AppLog.Catch("ppt", "希沃桥接 RPC", __ex, LogLevel.Debug); }

                        var result = new RpcResult
                        {
                            Status = status,
                            SessionId = sess,
                            Body = ExtractJson(body, mediaType)
                        };

                        if (status >= 200 && status < 300)
                        {
                            result.Ok = true;
                            return result;
                        }

                        result.Error = "http " + status + (result.Body.Length > 0 ? ": " + Short(result.Body) : "");
                        return result;
                    }
                }
            }
            catch (Exception ex)
            {
                return RpcResult.Fail(true, ex.GetType().Name + ": " + Short(ex.Message));
            }
            finally
            {
                if (req != null) { try { req.Dispose(); } catch (Exception __ex) { AppLog.Catch("ppt", "希沃桥接 RPC", __ex, LogLevel.Debug); } }
            }
        }

        /// <summary>
        /// Streamable HTTP servers answer either application/json or text/event-stream.
        /// For SSE, concatenate each event's data: lines and return the first JSON object.
        /// </summary>
        static string ExtractJson(string body, string mediaType)
        {
            if (string.IsNullOrEmpty(body)) return "";
            string trimmed = body.Trim();
            bool sse = (!string.IsNullOrEmpty(mediaType)
                        && mediaType.IndexOf("event-stream", StringComparison.OrdinalIgnoreCase) >= 0)
                       || trimmed.StartsWith("data:", StringComparison.Ordinal)
                       || trimmed.IndexOf("\ndata:", StringComparison.Ordinal) >= 0;
            if (!sse) return trimmed;

            var events = new List<string>();
            var sb = new StringBuilder();
            string[] lines = body.Replace("\r", "").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(line.Substring(5).TrimStart());
                }
                else if (line.Length == 0)
                {
                    if (sb.Length > 0) { events.Add(sb.ToString()); sb.Clear(); }
                }
            }
            if (sb.Length > 0) events.Add(sb.ToString());

            // 先从后往前挑"真正的响应"：MCP 的 SSE 流里经常先推一条 notifications/... 再给响应，
            // 旧的"取第一条 JSON"会拿到通知，于是报 "response has no result"，表现为偶发的
            // "希沃里没有打开课件"。带 result/error 的那条才是我们要的。
            for (int i = events.Count - 1; i >= 0; i--)
            {
                string ev = events[i].Trim();
                if (!IsJsonValue(ev)) continue;
                if (ev.IndexOf("\"result\"", StringComparison.Ordinal) >= 0
                    || ev.IndexOf("\"error\"", StringComparison.Ordinal) >= 0) return ev;
            }
            for (int i = 0; i < events.Count; i++)
            {
                string ev = events[i].Trim();
                if (IsJsonValue(ev)) return ev;
            }
            if (events.Count > 0) return events[events.Count - 1].Trim();
            return trimmed;   // server claimed SSE but sent plain JSON
        }

        static bool IsJsonValue(string s)
        {
            return s.Length > 0
                && (s[0] == '{' || s[0] == '[');
        }

        static bool LooksLikeSessionError(string body)
        {
            return !string.IsNullOrEmpty(body)
                && body.IndexOf("session", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static bool TryGetResult(JsonElement root, out JsonElement result, out string error)
        {
            result = default(JsonElement);
            error = "";
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "response is not a JSON object";
                return false;
            }

            JsonElement err;
            if (root.TryGetProperty("error", out err))
            {
                string msg = "";
                JsonElement m;
                if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out m)
                    && m.ValueKind == JsonValueKind.String) msg = m.GetString() ?? "";
                if (string.IsNullOrEmpty(msg)) msg = err.GetRawText();
                error = "rpc error: " + Short(msg);
                return false;
            }

            if (!root.TryGetProperty("result", out result))
            {
                error = "no result in response";
                return false;
            }
            return true;
        }

        void HandleCallFailure(RpcResult r)
        {
            if (r.Transport || r.Status == 400 || r.Status == 404) DropEndpoint("request failed");
            LogError("seewo: " + Short(r.Error));
        }

        int NextId() { return Interlocked.Increment(ref nextId); }

        // ------------------------------------------------------------------ parsing

        static void ParseShells(JsonElement root, SeewoState st)
        {
            // Measured shape: result.structuredContent.shells = [{id, coursewareName, workingMode}].
            // Parse that first; the generic walk below is only a fallback for other builds.
            string pickId = "";
            string pickName = "";
            string pickMode = "";

            JsonElement sc;
            if (TryStructured(root, out sc))
            {
                JsonElement arr;
                if (sc.TryGetProperty("shells", out arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    string firstId = "", firstName = "", firstMode = "";
                    bool haveFirst = false;
                    foreach (var sh in arr.EnumerateArray())
                    {
                        if (sh.ValueKind != JsonValueKind.Object) continue;
                        string id = Str(sh, "id");
                        string name = Clean(Str(sh, "coursewareName"));
                        string mode = Str(sh, "workingMode");
                        if (name.Length == 0) continue;

                        if (!haveFirst)
                        {
                            firstId = id; firstName = name; firstMode = mode; haveFirst = true;
                        }
                        if (pickId.Length == 0 && ModeIsDisplay(mode))
                        {
                            pickId = id; pickName = name; pickMode = mode;
                        }
                    }
                    if (pickId.Length == 0 && firstId.Length > 0)
                    {
                        pickId = firstId; pickName = firstName; pickMode = firstMode;
                    }

                    if (pickName.Length > 0)
                    {
                        st.ShellId = pickId;
                        if (st.Title.Length == 0) st.Title = pickName;
                        if (st.WorkingMode.Length == 0) st.WorkingMode = pickMode;
                        if (ModeIsDisplay(pickMode)) st.Showing = true;
                        return;
                    }
                }
            }

            // Fallback: any coursewareName anywhere in the payload.
            string first = "";
            WalkFields(root, delegate (string name, JsonElement value)
            {
                if (value.ValueKind != JsonValueKind.String) return;
                if (name.Equals("coursewareName", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("coursewareTitle", StringComparison.OrdinalIgnoreCase))
                {
                    string s = Clean(value.GetString() ?? "");
                    if (s.Length > 0 && first.Length == 0) first = s;
                }
            }, 0);

            if (st.Title.Length == 0 && first.Length > 0) st.Title = first;
        }
    }
}
