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
/// AnnounceLanService 的**局域网发现**：UDP 心跳收发、广播目标、本地地址、配对回复与超时清理。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public static partial class AnnounceLanService
{
    // ════════════════════════ 发现（UDP） ════════════════════════

    private static void StartDiscovery(CancellationToken token)
    {
        // 收心跳：ReuseAddress 让同机多进程/重启后立刻可绑
        _udp = new UdpClient();
        _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udp.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));

        // 发心跳：独立实例，只负责发
        _sender = new UdpClient { EnableBroadcast = true };
        _sender.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _sender.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

        _ = Task.Run(() => ReceiveLoopAsync(token));
        _ = Task.Run(() => BroadcastLoopAsync(token));
        _ = Task.Run(() => PruneLoopAsync(token));
    }

    private static async Task ReceiveLoopAsync(CancellationToken token)
    {
        var client = _udp;
        if (client is null) return;

        int errorStreak = 0;
        while (!token.IsCancellationRequested)
        {
            UdpReceiveResult packet;
            try
            {
                packet = await client.ReceiveAsync();
                errorStreak = 0;
            }
            catch (ObjectDisposedException) { return; }
            catch (SocketException)
            {
                // 连续失败多为适配器变动/端口被占，退避一下避免空转烧 CPU
                if (++errorStreak >= 5)
                {
                    try { await Task.Delay(1000, token); } catch (OperationCanceledException) { return; }
                }
                continue;
            }
            catch (Exception ex)
            {
                AppLog.Fail("announce-lan", ex, "接收心跳包");
                return;
            }

            try
            {
                OnHeartbeat(packet.Buffer, packet.RemoteEndPoint);
            }
            catch (Exception ex)
            {
                // 单条脏包不该打断整个发现循环
                AppLog.Catch("announce-lan", "解析心跳报文", ex);
            }
        }
    }

    private static void OnHeartbeat(byte[] buffer, IPEndPoint from)
    {
        using var doc = JsonDocument.Parse(buffer);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        if (!root.TryGetProperty("app", out var app) || app.GetString() != AppTag) return;

        var code = root.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
        if (!AnnounceService.IsValidPairCode(code)) return;
        // 不跳过自己：单机也要能在列表里看到自己并自测（见 LanPeer.IsSelf 的注释）

        var peerName = root.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
        var label = root.TryGetProperty("label", out var l) ? l.GetString() ?? "" : "";
        var port = root.TryGetProperty("port", out var p) && p.TryGetInt32(out var pt) ? pt : ReceivePort;
        if (port <= 0 || port > 65535) port = ReceivePort;

        // 对方出现了：把之前没发出去的「解除登记」补发一次
        RetryPendingUnbind(from.Address.ToString());

        lock (Gate)
        {
            _peers.TryGetValue(code, out var old);

            // 合并候选地址：同一台机每块网卡各广播一份，源地址都不一样（Wi-Fi / 有线 / 虚拟网卡）
            var ips = old is null ? new List<string>() : new List<string>(old.Ips);
            var ip = from.Address.ToString();
            var isNewIp = !ips.Contains(ip);
            if (isNewIp && ips.Count < 12) ips.Add(ip);

            // 对方心跳里自带的本机地址列表也一并收下。
            // 只靠「包的源地址」推断对方可连地址，在交换机端口隔离 / 双网卡 / 中间设备
            // 转发的情况下会拿到一个连不通的地址 —— 现象就是「列表里看得到它，但发过去超时」。
            if (root.TryGetProperty("ips", out var ipsEl) && ipsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in ipsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    var candidate = item.GetString();
                    if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > 45) continue;
                    if (ips.Contains(candidate) || ips.Count >= 12) continue;
                    ips.Add(candidate);
                    isNewIp = true;
                }
            }

            var peer = new LanPeer(peerName, label, code, ips, port, DateTime.Now);
            var changed = old is null || old.Name != peer.Name || old.Label != peer.Label || isNewIp;

            _peers[code] = peer;
            _peerSeen[code] = peer.LastSeen;

            if (changed) PeersChanged?.Invoke();
        }

        // 收到谁的心跳就回谁一条（单播，30 秒一次）：
        // 有些交换机/AP 只允许一侧主动发包，单向广播通的时候，对方列表里就一直看不到本机。
        ReplyOnce(from.Address);
    }

    /// <summary>
    /// 给对方回一条单播心跳。节流到 <see cref="ReplyIntervalSec"/> 秒一次，避免多机互回形成风暴。
    /// 用单独的发包实例（<see cref="_sender"/>），不进接收循环。
    /// </summary>
    private static void ReplyOnce(IPAddress address)
    {
        var key = address.ToString();

        lock (Gate)
        {
            if (_replyAt.TryGetValue(key, out var last) && (DateTime.Now - last).TotalSeconds < ReplyIntervalSec)
                return;

            _replyAt[key] = DateTime.Now;

            if (_replyAt.Count > 128)
            {
                var cutoff = DateTime.Now.AddMinutes(-10);
                foreach (var stale in _replyAt.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
                    _replyAt.Remove(stale);
            }
        }

        SendRaw(BuildHeartbeat(), new IPEndPoint(address, DiscoveryPort));
    }

    private static async Task BroadcastLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var payload = BuildHeartbeat();
                foreach (var target in BroadcastTargets())
                    SendRaw(payload, new IPEndPoint(target, DiscoveryPort));
            }
            catch (Exception ex)
            {
                AppLog.Catch("announce-lan", "广播心跳", ex);
            }

            try
            {
                await Task.Delay(BroadcastIntervalMs, token);
            }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>
    /// 一条心跳的内容。
    /// <para>
    /// <c>ips</c> 是本机全部 IPv4：对方据此得到一组「能直接连」的地址候选，
    /// 不再只依赖广播包的源地址 —— 多网卡、交换机端口隔离、中间设备转发的情况下，
    /// 源地址经常不是可连地址，症状是「列表里看得到它，发过去却超时」。
    /// </para>
    /// </summary>
    private static byte[] BuildHeartbeat() => JsonSerializer.SerializeToUtf8Bytes(new
    {
        app = AppTag,
        name = Environment.MachineName,
        label = App.Settings.Current.AnnounceLabel ?? "",
        code = AnnounceService.MyPairCode,
        port = ReceivePort,
        ips = LocalIPv4(),
    });

    /// <summary>本机全部 IPv4（跳过回环与未启用的网卡）。</summary>
    private static List<string> LocalIPv4()
    {
        var list = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(ua.Address)) continue;

                    var text = ua.Address.ToString();
                    if (!list.Contains(text) && list.Count < 12) list.Add(text);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Catch("announce-lan", "枚举本机地址（心跳将不带地址列表）", ex);
        }

        return list;
    }

    /// <summary>
    /// 发一个 UDP 包（心跳用）。同步发送、失败一律吞掉 —— 某块网卡不通不能影响其它网卡。
    /// ⚠️ 加锁：广播循环和「收到心跳后的回包」会同时用同一个 socket。
    /// </summary>
    private static void SendRaw(byte[] payload, IPEndPoint to)
    {
        var sender = _sender;
        if (sender is null) return;

        try
        {
            lock (Gate) sender.Send(payload, payload.Length, to);
        }
        catch
        {
            // 单个目标不可达：跳过
        }
    }

    /// <summary>
    /// 广播目标：全局广播 + 每块网卡的定向广播地址。
    /// 只有全局广播时，部分路由/AP 会直接丢掉，定向广播能让局域网内的机器收到。
    /// </summary>
    private static IEnumerable<IPAddress> BroadcastTargets()
    {
        var set = new HashSet<string> { IPAddress.Broadcast.ToString() };
        var list = new List<IPAddress> { IPAddress.Broadcast };

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (ua.IPv4Mask is null) continue;

                    var ip = ua.Address.GetAddressBytes();
                    var mask = ua.IPv4Mask.GetAddressBytes();
                    var broadcast = new byte[4];
                    for (var i = 0; i < 4; i++) broadcast[i] = (byte)(ip[i] | ~mask[i]);

                    var addr = new IPAddress(broadcast);
                    if (set.Add(addr.ToString())) list.Add(addr);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Catch("announce-lan", "枚举网卡（将只用全局广播地址）", ex);
        }

        return list;
    }

    private static async Task PruneLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(3000, token);
            }
            catch (OperationCanceledException) { return; }

            var changed = false;
            lock (Gate)
            {
                var cutoff = DateTime.Now.AddMilliseconds(-PeerTtlMs);
                foreach (var code in _peerSeen.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
                {
                    _peerSeen.Remove(code);
                    _peers.Remove(code);
                    changed = true;
                }
            }

            if (changed)
            {
                AppLog.Step("announce-lan", "设备心跳超时｜处置=从在线列表移除");
                PeersChanged?.Invoke();
            }
        }
    }
}
