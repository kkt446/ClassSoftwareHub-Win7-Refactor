using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// AnnounceLanService 的**入站协议处理**：公告/绑定/解绑消息、已存设备、回退解绑和极简 HTTP 响应。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public static partial class AnnounceLanService
{
    private static async Task OnAnnounceAsync(string json, NetworkStream stream, string remoteIp)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            await WriteResponseAsync(stream, 400, "{\"error\":\"bad_request\"}");
            return;
        }

        // 自检请求（进程内部发的）：只要收件链路通就回 200，不弹窗、不登记
        if (root.TryGetProperty("health", out var health) && health.ValueKind == JsonValueKind.True)
        {
            await WriteResponseAsync(stream, 200, "{\"ok\":true}");
            return;
        }

        if (IsPairLockedOut(remoteIp))
        {
            AppLog.Warn("announce-lan", $"收件被拒绝｜原因=配对码尝试次数超限｜来源={remoteIp}");
            await WriteResponseAsync(stream, 429, "{\"error\":\"too_many_attempts\"}");
            return;
        }

        var code = root.TryGetProperty("pairCode", out var c) ? c.GetString() ?? "" : "";
        if (code != AnnounceService.MyPairCode)
        {
            NotePairFailure(remoteIp);
            AppLog.Warn("announce-lan", "收件被拒绝｜原因=配对码不匹配");
            await WriteResponseAsync(stream, 403, "{\"error\":\"unknown_pair\"}");
            return;
        }
        ClearPairFailures(remoteIp);

        var text = root.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(text) || text.Length > 100)
        {
            await WriteResponseAsync(stream, 400, "{\"error\":\"bad_text\"}");
            return;
        }

        // 限流：与服务器同一口径（1 条 / 10 秒），局域网也不给刷屏的口子。
        // 用 UTC 时间：DateTime.Now 遇到系统对时/手动改钟回拨时，差值会变成负数，
        // 那之后每一轮都判「还在 10 秒内」—— 表现是局域网永久 429。
        bool rateLimited;
        lock (Gate)
        {
            rateLimited = DateTime.UtcNow - _lastAccepted < TimeSpan.FromMilliseconds(RateLimitMs);
            if (!rateLimited) _lastAccepted = DateTime.UtcNow;
        }
        if (rateLimited)
        {
            await WriteResponseAsync(stream, 429, "{\"error\":\"rate_limited\"}");
            return;
        }

        var msg = new AnnounceMessage
        {
            Id = root.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "",
            Text = text.Trim(),
            From = root.TryGetProperty("from", out var f) ? (f.GetString() ?? "") : "",
            Duration = root.TryGetProperty("duration", out var d) && d.TryGetInt32(out var dur) ? dur : 30,
            Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };

        await WriteResponseAsync(stream, 200, "{\"ok\":true}");
        AnnounceService.DispatchMessage(msg, "局域网");
    }

    // ════════════════════════ 登记：谁保存了本机配对码 ════════════════════════

    /// <summary>
    /// 处理对方的登记请求（<c>POST /bind</c>）：对方在发送端保存了本机的配对码，把它记下来，
    /// 供本机在「谁保存了本机配对码」里查看与删除（防滥用）。
    /// 仍然要求配对码正确 —— 不知道本机码的人连登记都做不了，名单不会被随便塞满。
    /// </summary>
    private static async Task OnBindAsync(string json, NetworkStream stream, string remoteIp)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            await WriteResponseAsync(stream, 400, "{\"error\":\"bad_request\"}");
            return;
        }

        if (IsPairLockedOut(remoteIp))
        {
            await WriteResponseAsync(stream, 429, "{\"error\":\"too_many_attempts\"}");
            return;
        }

        var code = root.TryGetProperty("pairCode", out var c) ? c.GetString() ?? "" : "";
        if (code != AnnounceService.MyPairCode)
        {
            NotePairFailure(remoteIp);
            await WriteResponseAsync(stream, 403, "{\"error\":\"unknown_pair\"}");
            return;
        }
        ClearPairFailures(remoteIp);

        var name = root.TryGetProperty("name", out var n) ? (n.GetString() ?? "") : "";
        var label = root.TryGetProperty("label", out var l) ? (l.GetString() ?? "") : "";
        if (name.Length > 64) name = name[..64];
        if (label.Length > 24) label = label[..24];

        await WriteResponseAsync(stream, 200, "{\"ok\":true}");
        RecordBinder(name, label, remoteIp);
    }

    /// <summary>把登记写进设置（回 UI 线程改，避免后台线程与页面同时写 settings.json）。</summary>
    private static void RecordBinder(string name, string label, string remoteIp)
    {
        PostToUi(() =>
        {
            try
            {
                var list = App.Settings.Current.AnnounceBinders;
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                var existing = list.FirstOrDefault(b =>
                    string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase));
                if (existing is null)
                {
                    list.Add(new AnnounceBinder
                    {
                        Code = AnnounceService.MyPairCode,
                        Name = name,
                        Label = label,
                        // ⛔ 必须落 IP：接收端删这条登记时要直连通知对方（TryUnbindAsync(ip, …)），
                        //    空 IP 会让「等它上线自动通知」变成永远补发不出去。
                        Ip = remoteIp,
                        Via = "lan",
                        SeenTicks = now,
                    });
                }
                else
                {
                    existing.Label = label;
                    existing.Ip = remoteIp;
                    existing.Via = "lan";
                    existing.SeenTicks = now;
                }

                while (list.Count > 30) list.RemoveAt(0);   // 只留最近 30 条，名单别无限长
                App.Settings.Save();
                AppLog.Step("announce-lan", $"新增已配对设备｜设备={(string.IsNullOrWhiteSpace(label) ? name : label)}");
                BindersChanged?.Invoke();
            }
            catch (Exception ex)
            {
                AppLog.Fail("announce-lan", ex, "写入配对登记");
            }
        });
    }

    /// <summary>
    /// 通知对方「我保存了你的配对码」（发送端保存时调用）。
    /// 只有对方此刻在同一局域网里才发得出去 —— 发不出去不算错，只是接收端的名单看不到这条。
    /// </summary>
    public static async Task TryBindAsync(LanPeer peer, string name, string label)
    {
        var payload = JsonSerializer.Serialize(new { pairCode = peer.PairCode, name, label });

        foreach (var ip in peer.Candidates.Take(2))
        {
            try
            {
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                using var content = new System.Net.Http.StringContent(payload, Encoding.UTF8, "application/json");
                using var resp = await http.PostAsync($"http://{ip}:{peer.Port}/bind", content);
                if (resp.IsSuccessStatusCode)
                {
                    AppLog.Step("announce-lan", $"配对登记通知已送达｜设备={peer.Display}");
                    return;
                }
            }
            catch (Exception ex)
            {
                AppLog.Catch("announce-lan", $"发送配对登记通知｜设备={peer.Display}｜端点={ip}:{peer.Port}", ex);
            }
        }
    }

    /// <summary>
    /// 处理对方的「解除登记」请求（<c>POST /unbind</c>）：对方（码的主人）把本机的登记删掉了，
    /// 本机也要把「已保存的电脑」里那条删掉 —— 单边删除会让两边对不上。
    /// </summary>
    private static async Task OnUnbindAsync(string json, NetworkStream stream, string remoteIp)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var code = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("pairCode", out var c)
            ? c.GetString() ?? ""
            : "";

        if (!AnnounceService.IsValidPairCode(code))
        {
            await WriteResponseAsync(stream, 400, "{\"error\":\"bad_request\"}");
            return;
        }

        // ⛔ 授权：只有「这个码的主人」才能让本机删掉已保存项。
        //    若只校验"是 6 位数字"，局域网里任何机器都能发一条随便的码删掉别人的记录。
        //    判据用发现表（心跳里的码 + 源 IP）：既证明知道码，也证明请求来自那台机器。
        //    码的主人不在广播（比如刚开机）时拒绝，等它下次心跳补发即可。
        LanPeer? peer = null;
        lock (Gate) if (_peers.TryGetValue(code, out var known)) peer = known;

        var fromOwner = peer is not null
                        && (peer.Ips.Contains(remoteIp)
                            || (peer.IsSelf && IsLoopback(remoteIp)));

        if (!fromOwner)
        {
            AppLog.Warn("announce-lan", $"解除登记被拒绝｜原因=请求方不是该配对码的持有者｜来源={remoteIp}");
            await WriteResponseAsync(stream, 403, "{\"error\":\"not_owner\"}");
            return;
        }

        await WriteResponseAsync(stream, 200, "{\"ok\":true}");
        RemoveSavedPeer(code);
    }

    private static bool IsLoopback(string ip)
        => ip is "127.0.0.1" or "::1" or "::ffff:127.0.0.1";

    /// <summary>把某个配对码从「已保存的电脑」移除（回 UI 线程改设置）。</summary>
    private static void RemoveSavedPeer(string code)
    {
        PostToUi(() =>
        {
            try
            {
                var removed = App.Settings.Current.AnnounceSavedPeers.RemoveAll(p => p.Code == code);
                if (removed == 0) return;

                App.Settings.Save();
                AppLog.Step("announce-lan", "对端删除了一条登记｜处置=从「已保存的电脑」移除");
                SavedPeersChanged?.Invoke();
            }
            catch (Exception ex)
            {
                AppLog.Fail("announce-lan", ex, "移除已保存的电脑");
            }
        });
    }

    /// <summary>
    /// 通知某台电脑「把我的登记删掉」（接收端删除时调用）。返回是否通知成功。
    /// 对方不在线就返回 false，调用方把它记进「待通知」，等对方下次出现再补发。
    /// </summary>
    public static async Task<bool> TryUnbindAsync(string ip, string code)
    {
        if (string.IsNullOrWhiteSpace(ip)) return false;

        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var content = new System.Net.Http.StringContent(
                JsonSerializer.Serialize(new { pairCode = code }), Encoding.UTF8, "application/json");
            using var resp = await http.PostAsync($"http://{ip}:{ReceivePort}/unbind", content);

            if (resp.IsSuccessStatusCode)
            {
                AppLog.Done("announce-lan", $"解除登记通知已送达｜端点={ip}");
                return true;
            }
        }
        catch (Exception ex)
        {
            AppLog.Catch("announce-lan", $"发送解除登记通知｜端点={ip}", ex);
        }

        return false;
    }

    /// <summary>对方下次广播心跳时，把攒下的「待通知移除」补发一次。</summary>
    private static void RetryPendingUnbind(string ip)
    {
        List<string> codes;
        try
        {
            codes = App.Settings.Current.AnnouncePendingUnbinds
                .Where(p => p.Ip == ip)
                .Select(p => p.Code)
                .ToList();
        }
        catch
        {
            return;   // 设置正在被 UI 线程改写时读到半成品，下一拍再试
        }

        if (codes.Count == 0) return;

        _ = Task.Run(async () =>
        {
            foreach (var code in codes)
            {
                if (!await TryUnbindAsync(ip, code)) continue;

                PostToUi(() =>
                {
                    App.Settings.Current.AnnouncePendingUnbinds.RemoveAll(p => p.Ip == ip && p.Code == code);
                    App.Settings.Save();
                });
            }
        });
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int status, string json)
    {
        var reason = status switch
        {
            200 => "OK",
            400 => "Bad Request",
            403 => "Forbidden",
            404 => "Not Found",
            405 => "Method Not Allowed",
            429 => "Too Many Requests",
            _ => "Error",
        };

        var bytes = Encoding.UTF8.GetBytes(json);
        var head = $"HTTP/1.1 {status} {reason}\r\n"
                   + "Content-Type: application/json; charset=utf-8\r\n"
                   + $"Content-Length: {bytes.Length}\r\n"
                   + "Connection: close\r\n\r\n";

        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }
}
