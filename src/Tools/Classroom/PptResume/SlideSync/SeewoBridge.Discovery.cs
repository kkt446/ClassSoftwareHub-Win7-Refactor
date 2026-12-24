// 本文件移植自 ClassSlideSync（MIT License, Copyright (c) 2026 kkt446），原项目见 NOTICE.md。
// SeewoBridge 拆分：MCP 端点发现、配置解析、进程检测与键名工具。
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
        // ------------------------------------------------------------------ discovery

        bool EnsureEndpoint()
        {
            if (baseUrl.Length > 0) return true;
            if (DateTime.UtcNow < nextProbeAt) return false;

            nextProbeAt = DateTime.UtcNow.AddMilliseconds(ProbeTtlMs);
            return Discover();
        }

        bool Discover()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // 探测必须有总时长上限：每个候选都是一次完整的 initialize 握手（最长 1.5 s），
            // 配置里的若干条 + 5 个候选端口串行跑下来要 9 s 以上，而这条路径是在引擎线程上
            // 同步跑的。超了预算就放弃这一轮（30 s 后再全量试），宁可这一拍不认希沃。
            var probe = System.Diagnostics.Stopwatch.StartNew();

            foreach (var cfg in ReadConfigEndpoints())
            {
                if (cfg.Url.Length == 0 || !seen.Add(cfg.Url)) continue;
                if (probe.ElapsedMilliseconds >= DiscoverBudgetMs) { Log("seewo: probe budget " + DiscoverBudgetMs + " ms used up"); break; }
                if (TryEndpoint(cfg.Url)) return true;
            }

            for (int i = 0; i < CandidatePorts.Length; i++)
            {
                string url = "http://127.0.0.1:" + CandidatePorts[i] + "/mcp";
                if (!seen.Add(url)) continue;
                if (probe.ElapsedMilliseconds >= DiscoverBudgetMs) { Log("seewo: probe budget " + DiscoverBudgetMs + " ms used up"); break; }
                if (TryEndpoint(url)) return true;
            }

            nextProbeAt = DateTime.UtcNow.AddMilliseconds(ProbeTtlMs);
            Log("seewo: no mcp server");
            return false;
        }

        bool TryEndpoint(string url)
        {
            baseUrl = url;
            sessionId = "";
            initialized = false;
            tools = new List<ToolDef>();   // 换新表而不是 Clear：别的线程可能正拿着旧表遍历

            if (Initialize())
            {
                Log("seewo: mcp at " + HostPort(url));
                lastError = "";
                return true;
            }

            baseUrl = "";
            sessionId = "";
            initialized = false;
            return false;
        }

        void DropEndpoint(string why)
        {
            baseUrl = "";
            sessionId = "";
            initialized = false;
            tools = new List<ToolDef>();   // 同上：整表换引用，不原地清空
            nextProbeAt = DateTime.UtcNow.AddMilliseconds(RetryProbeMs);
            LogError("seewo: " + Short(why));
        }

        /// <summary>
        /// EasiNote's pid/url file. It is only a hint: the service may be starting or may
        /// have crashed, so every URL from here is still handshaken before it is trusted.
        /// </summary>
        static List<McpConfig> ReadConfigEndpoints()
        {
            var list = new List<McpConfig>();
            try
            {
                string? appData = Environment.GetEnvironmentVariable("APPDATA");
                if (string.IsNullOrEmpty(appData))
                    appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (string.IsNullOrEmpty(appData)) return list;

                string path = Path.Combine(appData, "Seewo", "SeewoAIVoiceAssistant", "McpServers", "EasiNote.mcp.json");
                if (!File.Exists(path)) return list;

                string text = File.ReadAllText(path, Encoding.UTF8);
                if (text.Trim().Length == 0) return list;
                using (var doc = JsonDocument.Parse(text, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                }))
                {
                    WalkConfig(doc.RootElement, list, 0);
                }
            }
            catch
            {
                // A half-written config while EasiNote starts up must be ignored, not logged
                // every two seconds. The candidate ports still get probed.
            }
            return list;
        }

        static void WalkConfig(JsonElement e, List<McpConfig> list, int depth)
        {
            if (depth > 8) return;

            if (e.ValueKind == JsonValueKind.Object)
            {
                string url = "";
                string proc = "";
                int pid = 0;

                foreach (var p in e.EnumerateObject())
                {
                    string n = p.Name;
                    if (p.Value.ValueKind == JsonValueKind.String)
                    {
                        string s = p.Value.GetString() ?? "";
                        if (IsUrlName(n)) url = s;
                        else if (n.Equals("processName", StringComparison.OrdinalIgnoreCase)
                              || n.Equals("process", StringComparison.OrdinalIgnoreCase)) proc = s;
                        else if (n.Equals("pid", StringComparison.OrdinalIgnoreCase))
                        {
                            int v;
                            if (int.TryParse(s, out v)) pid = v;
                        }
                    }
                    else if (p.Value.ValueKind == JsonValueKind.Number && n.Equals("pid", StringComparison.OrdinalIgnoreCase))
                    {
                        int v;
                        if (p.Value.TryGetInt32(out v)) pid = v;
                    }

                    WalkConfig(p.Value, list, depth + 1);
                }

                string normalized = NormalizeUrl(url);
                if (normalized.Length > 0)
                {
                    bool dup = false;
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (list[i].Url.Equals(normalized, StringComparison.OrdinalIgnoreCase)) { dup = true; break; }
                    }
                    if (!dup) list.Add(new McpConfig { Url = normalized, Pid = pid, ProcessName = proc });
                }
            }
            else if (e.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in e.EnumerateArray()) WalkConfig(item, list, depth + 1);
            }
        }

        static bool IsUrlName(string n)
        {
            return n.Equals("url", StringComparison.OrdinalIgnoreCase)
                || n.Equals("serverUrl", StringComparison.OrdinalIgnoreCase)
                || n.Equals("endpoint", StringComparison.OrdinalIgnoreCase)
                || n.Equals("address", StringComparison.OrdinalIgnoreCase);
        }

        static string NormalizeUrl(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            raw = raw.Trim();
            if (raw.IndexOf("://", StringComparison.Ordinal) < 0) raw = "http://" + raw;

            Uri? uri;
            if (!Uri.TryCreate(raw, UriKind.Absolute, out uri) || uri == null) return "";
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return "";
            if (!uri.IsLoopback) return "";   // never talk to a remote "MCP" server

            var b = new UriBuilder(uri);
            if (string.IsNullOrEmpty(b.Path) || b.Path == "/") b.Path = "/mcp";
            return b.Uri.AbsoluteUri;
        }

        static string HostPort(string url)
        {
            try
            {
                var u = new Uri(url);
                return u.IsDefaultPort ? u.Host : u.Host + ":" + u.Port;
            }
            catch { return url; }
        }

        // ------------------------------------------------------------------ process check

        static readonly object RunGate = new object();
        static DateTime runCheckedAt = DateTime.MinValue;
        static bool runCached;
        // Some hosts (and our own sandboxed test process) deny cross-process enumeration,
        // even though Get-Process in a shell sees EasiNote. A recently successful MCP call
        // is then the strongest available "it is running" signal; it self-expires, so a
        // closed whiteboard still flips to false within a few seconds.
        static long lastMcpSeenTicks;

        /// <summary>
        /// Cheap, non-blocking "is EasiNote running" for the 2-second scheduler. Uses the
        /// pid/processName from the config file when possible, then a small name list.
        /// </summary>
        public static bool LooksRunning()
        {
            lock (RunGate)
            {
                if ((DateTime.UtcNow - runCheckedAt).TotalSeconds < 3) return runCached;
                runCheckedAt = DateTime.UtcNow;
                runCached = DetectRunning();
                if (!runCached)
                {
                    long seen = Interlocked.Read(ref lastMcpSeenTicks);
                    if (seen != 0 && (DateTime.UtcNow.Ticks - seen) < TimeSpan.TicksPerSecond * 5)
                        runCached = true;
                }
                return runCached;
            }
        }

        static bool DetectRunning()
        {
            try
            {
                foreach (var cfg in ReadConfigEndpoints())
                {
                    if (cfg.Pid > 0)
                    {
                        try
                        {
                            using (var p = Process.GetProcessById(cfg.Pid))
                            {
                                if (!p.HasExited) return true;
                            }
                        }
                        catch (Exception __ex) { AppLog.Catch("ppt", "希沃桥接发现", __ex, LogLevel.Debug); }
                    }
                }
            }
            catch (Exception __ex) { AppLog.Catch("ppt", "希沃桥接发现", __ex, LogLevel.Debug); }

            string[] names = { "EasiNote", "EasiNote5", "SeewoEasiNote", "SeewoWhiteboard", "ENB5", "ENBoard" };
            for (int i = 0; i < names.Length; i++)
            {
                try
                {
                    var procs = Process.GetProcessesByName(names[i]);
                    try
                    {
                        for (int j = 0; j < procs.Length; j++)
                        {
                            if (procs[j] != null && !procs[j].HasExited) return true;
                        }
                    }
                    finally
                    {
                        for (int j = 0; j < procs.Length; j++) { try { procs[j].Dispose(); } catch (Exception __ex) { AppLog.Catch("ppt", "希沃桥接发现", __ex, LogLevel.Debug); } }
                    }
                }
                catch (Exception __ex) { AppLog.Catch("ppt", "希沃桥接发现", __ex, LogLevel.Debug); }
            }
            return false;
        }

        public static bool IsSeewoKey(string key)
        {
            return !string.IsNullOrEmpty(key) && key.StartsWith(KeyPrefix, StringComparison.Ordinal);
        }

        public static string KeyFor(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return "";
            string t = title.Trim();
            return t.StartsWith(KeyPrefix, StringComparison.Ordinal) ? t : KeyPrefix + t;
        }

        public static string DisplayName(string key)
        {
            if (string.IsNullOrEmpty(key)) return "";
            return IsSeewoKey(key) ? key.Substring(KeyPrefix.Length) : key;
        }
    }
}
