using System;
using System.IO;
using System.Text;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 一次运行的句柄：父进程拿它轮询输出 / 进度 / 结局，也可以请求中止。
/// ⚠️ 全部状态都在文件里，所以页面重新加载之后新建一个也能接上（见 <see cref="SystemRepair.FindUnfinished"/>）。
/// </summary>
public sealed class RepairSession
{
    private long _outPos;

    internal RepairSession(RepairTask task, string manifestPath)
    {
        Task = task;
        ManifestPath = manifestPath;
    }

    public RepairTask Task { get; }

    public string ManifestPath { get; }

    /// <summary>
    /// 命令真正开始的时间（本地时间）。
    /// <para>
    /// ⚠️ 优先读助手写的 <c>.start</c>（提权之后、真正起命令那一刻）；助手还没写出来时退回清单文件的
    /// 写入时间。**不能只**用清单时间：中间隔着 UAC 等待，用户按确认的早晚会被算进"用时"，
    /// 真机上就会出现"界面显示 8 分 33 秒，日志里的命令只跑了 7 分钟"这种对不上的情况。
    /// </para>
    /// </summary>
    public DateTime StartedAt
    {
        get
        {
            try
            {
                var path = ManifestPath + ".start";
                if (File.Exists(path)
                    && long.TryParse(File.ReadAllText(path).Trim(), out var ticks)
                    && ticks > 0)
                {
                    return new DateTime(ticks, DateTimeKind.Utc).ToLocalTime();
                }
            }
            catch
            {
                // 读不到就用清单时间兜底
            }

            return File.GetLastWriteTime(ManifestPath);
        }
    }

    private string OutPath => ManifestPath + ".out";

    private string PctPath => ManifestPath + ".pct";

    private string BeatPath => ManifestPath + ".beat";

    private string ResultPath => ManifestPath + ".result";

    /// <summary>心跳还新鲜 = 助手进程还活着。</summary>
    public bool IsAlive
    {
        get
        {
            try
            {
                return File.Exists(BeatPath)
                       && DateTime.UtcNow - File.GetLastWriteTimeUtc(BeatPath) < TimeSpan.FromSeconds(30);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>增量取新输出（每次只拿上次之后新增的部分）。</summary>
    public string ReadNewOutput()
    {
        try
        {
            if (!File.Exists(OutPath)) return "";

            using var stream = new FileStream(OutPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length < _outPos) _outPos = 0;      // 文件被换过
            if (stream.Length == _outPos) return "";

            stream.Seek(_outPos, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, new UTF8Encoding(false));
            var text = reader.ReadToEnd();
            _outPos = stream.Position;
            return text;
        }
        catch (Exception ex)
        {
            AppLog.Catch("repair", "读取运行输出", ex, LogLevel.Debug);
            return "";
        }
    }

    /// <summary>当前进度百分比；-1 = 还没拿到（界面用不确定进度条）。</summary>
    public int ReadPercent()
    {
        try
        {
            if (!File.Exists(PctPath)) return -1;
            return int.TryParse(File.ReadAllText(PctPath).Trim(), out var pct) ? pct : -1;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>结局；null = 还在跑。</summary>
    public RepairOutcome? ReadOutcome()
    {
        try
        {
            if (!File.Exists(ResultPath)) return null;
            return System.Text.Json.JsonSerializer.Deserialize<RepairOutcome>(File.ReadAllText(ResultPath));
        }
        catch (Exception ex)
        {
            AppLog.Catch("repair", "读取运行结局", ex, LogLevel.Debug);
            return null;
        }
    }

    /// <summary>
    /// 请求中止。
    /// ⛔ 只是**写一个哨兵文件** —— 真正杀子进程的是提权助手那边（普通权限杀不掉提权进程），
    /// 所以这里不能直接 Kill，也别以为写完就立刻停了。
    /// </summary>
    public void RequestCancel()
    {
        try
        {
            File.WriteAllText(ManifestPath + ".cancel", DateTime.UtcNow.Ticks.ToString());
            AppLog.Info("repair", $"已请求中止任务｜任务={Task.Name}");
        }
        catch (Exception ex)
        {
            AppLog.Exception("repair", ex, "写中止哨兵文件");
        }
    }
}
