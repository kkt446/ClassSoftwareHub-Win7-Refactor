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

/// <summary>同网段发现到的一台电脑。PairCode 是它自己广播出来的 6 位码，Ips 是它的候选收件地址。</summary>
public sealed record LanPeer(string Name, string Label, string PairCode,
                             IReadOnlyList<string> Ips, int Port, DateTime LastSeen)
{
    /// <summary>列表主行：有标识显示标识（高28班），没有就退回机器名。</summary>
    public string Display => string.IsNullOrWhiteSpace(Label) ? Name : Label;

    /// <summary>列表副行：机器名 + 配对码，用来区分同名班级的不同机器。</summary>
    public string Detail => string.IsNullOrWhiteSpace(Label)
        ? $"配对码 {PairCode}"
        : $"{Name} · 配对码 {PairCode}";

    /// <summary>
    /// 是不是本机自己。
    /// 注意：故意<b>不</b>把自己从列表里滤掉：只有一台机器时也需要能自测「直连 → 全屏」，
    /// 否则功能在装第二台机之前永远验证不了。列表上标「（本机）」免得用户误以为是别人。
    /// </summary>
    public bool IsSelf => string.Equals(PairCode, AnnounceService.MyPairCode, StringComparison.Ordinal);

    /// <summary>
    /// 实际要连的地址序列。
    /// 一台机器会有多块网卡（Wi-Fi / 有线 / WSL / Hyper-V 虚拟网卡），广播在每块网卡上各发一份，
    /// 收到的源地址各不相同 —— 曾因只存单一地址落到虚拟网卡上导致发送超时。
    /// 所以这里保留全部候选，逐个试；本机固定先走回环（回环不受防火墙入站规则影响）。
    /// </summary>
    public IReadOnlyList<string> Candidates
    {
        get
        {
            var list = new List<string>(Ips);
            if (IsSelf)
            {
                list.Remove("127.0.0.1");
                list.Insert(0, "127.0.0.1");
            }
            return list;
        }
    }
}

/// <summary>
/// 教室喊话的局域网通道：与服务器通道互补，避免过度依赖单一后端。
///
/// <para>
/// 三件事：
/// <list type="number">
///   <item><b>发现</b>：开了「局域网接收」的机器每 5 秒广播一条心跳
///     （应用标识 / 机器名 / 本机标识 / 配对码 / 收件端口）；所有客户端监听同一 UDP 端口，
///     维护一张 15 秒过期的设备表。</item>
///   <item><b>收件</b>：本机 TCP 端口上跑一个极简 HTTP，只认 <c>POST /announce</c>，
///     校验配对码 + 每 10 秒一条限流，然后交给与服务器通道同一个展示入口。</item>
///   <item><b>发送</b>：选中的局域网设备直接 HTTP 投递；失败由调用方回落服务器。</item>
/// </list>
/// </para>
///
/// <para>
/// 安全边界（写死，别扩）：只收固定格式的喊话，不传文件、不回传任何本机信息、不执行命令；
/// 配对码不符一律 403。监听端口只在「局域网接收」打开时存在。
/// </para>
///
/// <para>
/// 为何不用 mDNS：Windows 上要么引库要么自己写 responder，而这里只需要「同应用的机器 + 一个码」，
/// UDP 广播的报文完全可控，成本低一个数量级。
/// </para>
///
/// <para>Win7 版平台差异：UI 调度用 Avalonia <see cref="Dispatcher"/>（上游为 WinRT DispatcherQueue）。</para>
/// </summary>
public static partial class AnnounceLanService
{
    public const string AppTag = "ClassSoftwareHub.Announce";
    public const int DiscoveryPort = 47820;   // UDP 发现 / 心跳
    public const int ReceivePort = 47821;     // TCP 收件

    private const int BroadcastIntervalMs = 5000;
    private const int PeerTtlMs = 15000;
    private const int MaxBodyBytes = 8192;
    private const int RateLimitMs = 10_000;

    /// <summary>收件并发上限：连接风暴时最多同时处理这么多条，避免无限制起任务打满局域网通道。</summary>
    private const int MaxConcurrentClients = 12;
    private static readonly SemaphoreSlim ClientGate = new(MaxConcurrentClients, MaxConcurrentClients);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, LanPeer> _peers = new();   // key = pairCode
    private static readonly Dictionary<string, DateTime> _peerSeen = new();

    private static UdpClient? _udp;           // 收心跳
    private static UdpClient? _sender;        // 发心跳（独立实例，避免与接收端互相影响）
    private static Socket? _socket;
    private static CancellationTokenSource? _cts;

    private static DateTime _lastAccepted = DateTime.MinValue;

    // ── 配对码爆破防护 ────────────────────────────────────────────────────────
    //  6 位码只有 100 万种，而局域网里逐条试的成本极低。按来源 IP 计数：
    //  2 分钟内错 5 次就锁 2 分钟（正常发送方一次就对，不会被误伤）。
    //  ⛔ 只防枚举，不替代配对码本身 —— 配对码仍是唯一凭证。
    private const int PairFailLimit = 5;
    private static readonly TimeSpan PairFailWindow = TimeSpan.FromMinutes(2);
    private static readonly Dictionary<string, (int Count, DateTime Since)> _pairFails = new();

    private static bool IsPairLockedOut(string ip)
    {
        lock (Gate)
        {
            if (!_pairFails.TryGetValue(ip, out var f)) return false;
            if (DateTime.UtcNow - f.Since > PairFailWindow)
            {
                _pairFails.Remove(ip);
                return false;
            }
            return f.Count >= PairFailLimit;
        }
    }

    private static void NotePairFailure(string ip)
    {
        lock (Gate)
        {
            var now = DateTime.UtcNow;
            if (_pairFails.TryGetValue(ip, out var f) && now - f.Since <= PairFailWindow)
                _pairFails[ip] = (f.Count + 1, f.Since);
            else
                _pairFails[ip] = (1, now);

            // 表不能无限长：超过 256 个来源就把过期的清掉
            if (_pairFails.Count > 256)
            {
                foreach (var key in _pairFails.Where(kv => now - kv.Value.Since > PairFailWindow)
                                              .Select(kv => kv.Key).ToList())
                    _pairFails.Remove(key);
            }
        }
    }

    private static void ClearPairFailures(string ip)
    {
        if (string.IsNullOrEmpty(ip)) return;
        lock (Gate) _pairFails.Remove(ip);
    }

    /// <summary>最近一次给对方回单播心跳的时刻（key = 对方 IP），用于节流，见 <see cref="ReplyOnce"/>。</summary>
    private static readonly Dictionary<string, DateTime> _replyAt = new();

    /// <summary>同一个 IP 最多这么长时间回一次单播心跳。</summary>
    private const int ReplyIntervalSec = 30;

    /// <summary>设备表变化（发现/过期/信息更新）时触发；在后台线程上，订阅方要自己回 UI 线程。</summary>
    public static event Action? PeersChanged;

    /// <summary>「谁保存了本机配对码」的名单有变化（收到登记 / 被删除）。同样在后台线程上触发。</summary>
    public static event Action? BindersChanged;

    /// <summary>本机「已保存的电脑」被对方远程移除后触发（发送列表要跟着刷新）。</summary>
    public static event Action? SavedPeersChanged;

    public static bool IsRunning { get; private set; }

    /// <summary>最近一次启动失败的原因（端口被占 / 权限不足等），页面显示用。</summary>
    public static string? LastError { get; private set; }

    /// <summary>当前设备表快照（按机器名排序）。</summary>
    public static IReadOnlyList<LanPeer> Peers
    {
        get
        {
            lock (Gate) return _peers.Values.OrderBy(p => p.Display, StringComparer.CurrentCulture).ToList();
        }
    }

    // ════════════════════════ 启停 ════════════════════════

    public static void Start()
    {
        lock (Gate)
        {
            if (IsRunning) return;
            if (!App.Settings.Current.AnnounceLanEnabled)
            {
                AppLog.Info("announce-lan", "局域网通道未启动｜原因=设置中未启用");
                return;
            }

            _cts = new CancellationTokenSource();
            LastError = null;

            try
            {
                StartDiscovery(_cts.Token);
                StartReceiver(_cts.Token);
                IsRunning = true;
                AppLog.Begin("announce-lan", $"局域网通道启动｜发现端口={DiscoveryPort}｜收件端口={ReceivePort}｜本机标识={LabelOrDefault}");

                // 启动后同时检查防火墙：被拦时通道「启动成功、日志正常」但外面一个包都进不来，
                // 需要明确记录才能在现场区分开。⚠️ 只写日志，不弹任何窗口。
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var state = await FirewallGateway.CheckAsync();
                        if (state is FirewallState.PortRulesMissing or FirewallState.ProgramBlocked)
                            AppLog.Warn("announce-lan", "防火墙拦截局域网通道｜状态=" + FirewallGateway.Describe(state));
                        else if (state == FirewallState.Ok)
                            AppLog.Step("announce-lan", "防火墙检查通过｜入站规则=已覆盖公用网络，无拦截");
                    }
                    catch (Exception ex)
                    {
                        AppLog.Catch("announce-lan", "检查防火墙状态", ex);
                    }
                });
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                AppLog.Fail("announce-lan", ex, "启动局域网通道");
                Stop();   // 半开状态比不开更糟
            }
        }
    }

    public static void Stop()
    {
        lock (Gate)
        {
            if (!IsRunning && _cts is null) return;

            try { _cts?.Cancel(); } catch (Exception __ex) { AppLog.Catch("net", "局域网公告服务", __ex, LogLevel.Debug); }

            try { _udp?.Dispose(); } catch (Exception __ex) { AppLog.Catch("net", "局域网公告服务", __ex, LogLevel.Debug); }
            try { _sender?.Dispose(); } catch (Exception __ex) { AppLog.Catch("net", "局域网公告服务", __ex, LogLevel.Debug); }
            try { _socket?.Close(); } catch (Exception __ex) { AppLog.Catch("net", "局域网公告服务", __ex, LogLevel.Debug); }

            _udp = null;
            _sender = null;
            _socket = null;
            _cts = null;
            IsRunning = false;

            var hadPeers = _peers.Count > 0;
            _peers.Clear();
            _peerSeen.Clear();

            AppLog.Info("announce-lan", "局域网通道｜结果=已停止");
            if (hadPeers) PeersChanged?.Invoke();
        }
    }

    private static string LabelOrDefault => string.IsNullOrWhiteSpace(App.Settings.Current.AnnounceLabel)
        ? Environment.MachineName
        : App.Settings.Current.AnnounceLabel.Trim();

    /// <summary>回 UI 线程改设置（上游为 DispatcherQueue.TryEnqueue，Avalonia 用 Dispatcher.Post）。</summary>
    private static void PostToUi(Action action) => Dispatcher.UIThread.Post(action, DispatcherPriority.Background);


    // ════════════════════════ 收件（极简 HTTP） ════════════════════════

    private static void StartReceiver(CancellationToken token)
    {
        // 用裸 Socket 而非 TcpListener：后者在本机出现过「isBound=True 却连不上」的怪状，
        // 显式 bind/listen 状态一目了然，也少一层封装可怀疑。
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _socket.Bind(new IPEndPoint(IPAddress.Any, ReceivePort));
        _socket.Listen(16);

        AppLog.Step("announce-lan", $"收件端口监听中｜端点={_socket.LocalEndPoint}｜socket={_socket.Handle}");

        _ = Task.Run(() => AcceptLoopAsync(token));
        _ = Task.Run(() => SelfCheckAsync(token));   // 起来后自己打一条，确认收件链路真的通
    }

    /// <summary>
    /// 自检：从进程内部 POST 一条 health 请求到自己的收件端口。
    /// <para>
    /// 为什么需要它：外部探针会被沙箱网络隔离干扰，而用户的机器上又不能每次都靠人点一遍。
    /// 自检跑在同一进程、同一网络栈里，结果直接写日志 —— 收件链路坏没坏，一眼就能看出来。
    /// health 请求不会弹窗（处理器看到 health=true 直接回 200）。
    /// </para>
    /// </summary>
    private static async Task SelfCheckAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(1200, token);

            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            var payload = "{\"health\":true}";
            using var content = new System.Net.Http.StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await http.PostAsync($"http://127.0.0.1:{ReceivePort}/announce", content);

            if (resp.IsSuccessStatusCode)
                AppLog.Done("announce-lan", "收件自检通过｜方式=进程内 POST 到本机收件端口");
            else
                AppLog.Warn("announce-lan", $"收件自检未通过｜HTTP={(int)resp.StatusCode}");
        }
        catch (OperationCanceledException) { /* 通道被关掉，正常 */ }
        catch (Exception ex)
        {
            AppLog.Fail("announce-lan", ex, "收件自检失败｜说明=本机自身请求也无法建立连接");
        }
    }

    private static async Task AcceptLoopAsync(CancellationToken token)
    {
        AppLog.Step("announce-lan", $"收件循环启动｜端点={_socket?.LocalEndPoint}");

        while (!token.IsCancellationRequested)
        {
            // 并发闸：先占位再接连接。占满时新连接留在监听 backlog 里，不会无限起任务；
            // WaitAsync 用传入的 token，关闭 / 取消时抛 OperationCanceledException 正常退出，不死锁。
            try
            {
                await ClientGate.WaitAsync(token);
            }
            catch (OperationCanceledException)
            {
                AppLog.Step("announce-lan", "收件循环退出｜原因=已取消");
                return;
            }

            Socket client;
            try
            {
                client = await _socket!.AcceptAsync(token);
            }
            catch (OperationCanceledException)
            {
                ClientGate.Release();   // 没接到连接，归还占位
                AppLog.Step("announce-lan", "收件循环退出｜原因=已取消");
                return;
            }
            catch (ObjectDisposedException)
            {
                ClientGate.Release();
                AppLog.Step("announce-lan", "收件循环退出｜原因=监听套接字已关闭");
                return;
            }
            catch (Exception ex)
            {
                ClientGate.Release();
                // 持续抛错时必须记日志并退避，否则循环会静默空转
                AppLog.Fail("announce-lan", ex, "接受入站连接");
                try { await Task.Delay(300, token); } catch { return; }
                continue;
            }

            AppLog.Step("announce-lan", $"入站连接｜来源={SafeEndpoint(client)}");
            // 占位交给处理任务，由 HandleClientAsync 的 finally 归还
            _ = Task.Run(() => HandleClientAsync(client, token));
        }
    }

    private static string SafeEndpoint(Socket client)
    {
        try { return client.RemoteEndPoint?.ToString() ?? "?"; }
        catch { return "?"; }
    }

    /// <summary>
    /// 手写最小 HTTP：只认 POST /announce、/bind、/unbind。
    /// 故意不引 Kestrel / ASP.NET：这里只有三个路由，几百行架子换不来任何东西，还多一处攻击面。
    /// </summary>
    private static async Task HandleClientAsync(Socket client, CancellationToken token)
    {
        using (client)
        using (var stream = new NetworkStream(client, ownsSocket: false))
        {
            var remoteIp = RemoteIpOf(client);
            try
            {
                // 读请求头最多等 5 秒：不说话的连接不能把处理线程永久挂住
                using var headCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                headCts.CancelAfter(TimeSpan.FromSeconds(5));

                var (headBytes, leftover) = await Core.HttpHeadReader.ReadAsync(stream, headCts.Token);
                if (headBytes is null)
                {
                    AppLog.Warn("announce-lan", "请求头读取为空｜原因=连接空闲超时或对端未发送数据");
                    return;
                }

                var lines = Encoding.ASCII.GetString(headBytes).Split("\r\n");
                var requestLine = lines.FirstOrDefault() ?? "";
                AppLog.Step("announce-lan", $"入站请求｜请求行={requestLine}");
                var parts = requestLine.Split(' ');
                if (parts.Length < 2)
                {
                    await WriteResponseAsync(stream, 400, "{\"error\":\"bad_request\"}");
                    return;
                }

                var method = parts[0];
                var path = parts[1].Split('?')[0];

                // GET / 或 GET /test：返回内置的局域网发送页（自上游 1.8）。
                // 由收件端直接返回页面，手机访问时与 /announce 同源，fetch 不会因 file:// 不透明来源被拦。
                if (method.Equals("GET", StringComparison.OrdinalIgnoreCase)
                    && (path == "/" || path.Equals("/test", StringComparison.OrdinalIgnoreCase)))
                {
                    await WriteHtmlAsync(stream, TestPageHtml);
                    return;
                }

                var isBind = path.Equals("/bind", StringComparison.OrdinalIgnoreCase);
                var isUnbind = path.Equals("/unbind", StringComparison.OrdinalIgnoreCase);
                if (!isBind && !isUnbind && !path.Equals("/announce", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteResponseAsync(stream, 404, "{\"error\":\"not_found\"}");
                    return;
                }

                if (!method.Equals("POST", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteResponseAsync(stream, 405, "{\"error\":\"method_not_allowed\"}");
                    return;
                }

                var length = 0;
                foreach (var line in lines.Skip(1))
                {
                    var idx = line.IndexOf(':');
                    if (idx <= 0) continue;
                    if (!line[..idx].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!int.TryParse(line[(idx + 1)..].Trim(), out length)) length = 0;
                }

                if (length <= 0 || length > MaxBodyBytes)
                {
                    await WriteResponseAsync(stream, 400, "{\"error\":\"bad_length\"}");
                    return;
                }

                var body = new byte[length];
                // 先用请求头那一包里已经带进来的字节，再继续读剩下的（见 Core/HttpHeadReader 的说明）
                var read = Math.Min(leftover.Length, length);
                if (read > 0) Array.Copy(leftover, body, read);
                while (read < length)
                {
                    // 读 body 也用同一个 5 秒上限：只发头不发体的连接不能把 handler 永久挂住
                    var n = await stream.ReadAsync(body.AsMemory(read, length - read), headCts.Token);
                    if (n <= 0) return;
                    read += n;
                }

                var json = Encoding.UTF8.GetString(body);
                if (isBind) await OnBindAsync(json, stream, remoteIp);
                else if (isUnbind) await OnUnbindAsync(json, stream, remoteIp);
                else await OnAnnounceAsync(json, stream, remoteIp);
            }
            catch (Exception ex)
            {
                AppLog.Catch("announce-lan", "处理收件请求", ex);
            }
            finally
            {
                // 与 accept 循环里 WaitAsync 配对：无论正常结束 / 异常 / 取消都要归还，
                // 否则关闭后计数泄漏，下次启动会被旧任务占死。
                ClientGate.Release();
            }
        }
    }

    private static string RemoteIpOf(Socket client)
    {
        try { return (client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? ""; }
        catch { return ""; }
    }


    // ════════════════════════ 发送（直连） ════════════════════════

    /// <summary>
    /// 直接投递到某一台局域网设备。返回 true = 对方已收到（HTTP 200）；
    /// false = 连不上/被拒，调用方应回落服务器通道。
    /// <para>
    /// 逐个试对方的候选地址（多网卡机器会广播出多个源地址），单个地址超时 2 秒：
    /// 局域网内连不上就是连不上，不能让用户陪它等服务器那条路的 10 秒。
    /// 对方明确回 4xx（码不符 / 限流）时立刻放弃 —— 换个地址也是同样的结果。
    /// </para>
    /// </summary>
    public static async Task<bool> TrySendAsync(LanPeer peer, AnnounceMessage msg)
    {
        var payload = JsonSerializer.Serialize(new
        {
            pairCode = peer.PairCode,
            text = msg.Text,
            from = msg.From,
            duration = msg.Duration,
            id = msg.Id,
        });

        foreach (var ip in peer.Candidates.Take(3))
        {
            try
            {
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                using var content = new System.Net.Http.StringContent(payload, Encoding.UTF8, "application/json");
                using var resp = await http.PostAsync($"http://{ip}:{peer.Port}/announce", content);

                if (resp.IsSuccessStatusCode)
                {
                    AppLog.Done("announce-lan", $"局域网直达成功｜设备={peer.Display}｜端点={ip}:{peer.Port}");
                    return true;
                }

                AppLog.Warn("announce-lan", $"局域网直达被拒绝｜HTTP={(int)resp.StatusCode}｜设备={peer.Display}｜端点={ip}");
                return false;
            }
            catch (Exception ex)
            {
                AppLog.Catch("announce-lan", $"局域网直达｜端点={ip}:{peer.Port}", ex);
            }
        }

        return false;
    }

    // ════════════════════════ 防火墙 ════════════════════════
    //
    // 防火墙判定整体在 Services/FirewallGateway.cs：查询优先走 PowerShell（-EncodedCommand，
    // 与代码页无关），Win7 默认的 PS 2.0 没有 NetSecurity 模块时自动回落 netsh 启发式；
    // 判据是「存在 + 已启用 + Profile 含公用」，另外单独查本程序有没有入站 Block 规则
    // （Block 永远优先于 Allow，这条不查出来，端口规则再怎么对也收不到包）。
}
