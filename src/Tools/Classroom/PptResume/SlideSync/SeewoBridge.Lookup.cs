// 本文件移植自 ClassSlideSync（MIT License, Copyright (c) 2026 kkt446），原项目见 NOTICE.md。
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    public sealed partial class SeewoBridge : IDisposable
    {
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
                catch (Exception __ex) { AppLog.Catch("ppt", "希沃桥接查找", __ex, LogLevel.Debug); }
            }

            var fallback = new Dictionary<string, object> { ["page"] = index };
            if (shellId.Length > 0) fallback["shellId"] = shellId;
            return fallback;
        }

        // ------------------------------------------------------------------ logging

        void Log(string msg)
        {
            if (ledger == null) return;
            try { ledger.Log(msg); } catch (Exception __ex) { AppLog.Catch("ppt", "希沃桥接查找", __ex, LogLevel.Debug); }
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
            try { disposed.Cancel(); } catch (Exception __ex) { AppLog.Catch("ppt", "希沃桥接查找", __ex, LogLevel.Debug); }
            try { disposed.Dispose(); } catch (Exception __ex) { AppLog.Catch("ppt", "希沃桥接查找", __ex, LogLevel.Debug); }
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
