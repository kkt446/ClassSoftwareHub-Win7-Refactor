using System;
using System.Collections.Generic;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    public sealed partial class SessionEngine : IDisposable
    {
        // ---- 「记录里的指纹 == 磁盘上的指纹」的短缓存（见 TrustedFingerprint）----
        readonly object fpGate = new object();
        string fpPath = "";
        string fpStamp = "";
        bool fpTrusted;
        bool fpValid;
        DateTime fpAt = DateTime.MinValue;
        const double FingerprintCacheSeconds = 10;

        /// <summary>
        /// 记录里的指纹和磁盘上的是不是还一致。
        ///
        /// 为什么要缓存：BuildState 被三条线程按 250ms~2s 的节奏调用（引擎线程每拍一次 Push、
        /// 服务线程每 2 秒一次、卡片被点击时 UI 线程再来一次），而"校验指纹"要打开课件读
        /// 头尾各 64KB 算一遍 SHA256。一节 40 分钟的课等于把同一个文件读几百遍；机械盘或
        /// 网络盘上还会和 PowerPoint 自己的保存抢文件锁（用户报过"放映时保存变卡"）。
        /// 这个判断只用来决定卡片上那句「文件在那之后被改过，页码可能已偏移」的提示，
        /// 晚十秒发现完全无害，所以按"路径 + 记录里的指纹"缓存 10 秒：换了一条记录
        /// （指纹不同）立刻重算，同一个文件被原地改写也会在 10 秒内被发现。
        /// </summary>
        bool TrustedFingerprint(SessionRecord r)
        {
            string path = r.FilePath ?? "";
            string stamp = r.Fingerprint ?? "";
            var now = DateTime.UtcNow;
            lock (fpGate)
            {
                if (fpValid && fpPath == path && fpStamp == stamp &&
                    (now - fpAt).TotalSeconds < FingerprintCacheSeconds) return fpTrusted;
            }
            // 读文件放在锁外：算一次指纹可能要几百毫秒（网络盘更久），不该把别的线程卡住。
            var fpFile = Ledger.Fingerprint(path);
            bool trusted = fpFile.Length > 0 && fpFile == stamp;
            lock (fpGate)
            {
                fpPath = path;
                fpStamp = stamp;
                fpTrusted = trusted;
                fpValid = true;
                fpAt = now;
            }
            return trusted;
        }

        static double Age(SessionRecord r)
        {
            DateTime t;
            if (!DateTime.TryParse(r.EndedAt ?? r.StartedAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out t)) return -1;
            return (DateTime.Now - t).TotalDays;
        }

        internal static string ShortAge(double days)
        {
            if (days < 0) return "刚刚";
            if (days < 1.0 / 24) return "刚刚";
            if (days < 1) return (int)(days * 24) + " 小时前";
            if (days < 30) return (int)days + " 天前";
            return (int)(days / 30) + " 个月前";
        }

        // 历史行的文字 2026-10-24 搬到 Core\HistoryLine.cs（功能3）：原来这里拼的是
        // "第 N 页 · MM-dd HH:mm · 讲了 M 分钟"，看不出是哪一节课记的；现在要有周几和
        // 第几节，而且"放不下时先砍哪一段"的逻辑要能离线测，所以整块挪出去成纯函数。

        /// <summary>
        /// 台账键既可能是真实路径，也可能是「希沃:课件名」。后者直接取冒号后的名字，
        /// 不能走 Path.GetFileName（它会把整串当文件名，某些非法字符组合还会抛异常）。
        /// </summary>
        static string FileLabel(string key)
        {
            if (string.IsNullOrEmpty(key)) return "";
            if (SeewoBridge.IsSeewoKey(key)) return SeewoBridge.DisplayName(key);
            try
            {
                string name = System.IO.Path.GetFileName(key);

                // 2026-10-24：WPS 在**没有打开任何文档**时，Presentation.Name 会返回软件自己的名字
                // （"WPS 演示" / "WPS Office" / "PowerPoint"），它没有扩展名、也不像路径。以前这里
                // 原样收下，卡片就显示「WPS 演示」并当成一份课件去记，日志里
                // `card: show=True deck=True file=WPS 演示` 就是它。认不出文件名就当作没认出课件，
                // 交给标题兜底或下一轮 COM 再说。
                if (name.IndexOf('.') < 0 && name.IndexOf('\\') < 0 && name.IndexOf('/') < 0)
                {
                    return "";
                }

                return name;
            }
            catch { return key; }
        }

        public void Stop()
        {
            stop = true;
            var t = thread;
            bool joined = true;
            if (t != null && t.IsAlive) { try { joined = t.Join(1500); } catch { joined = false; } }

            // 2026-10-17：线程还卡在 COM 里的时候**绝不能**去释放它的 RCW —— 一边有调用在飞、
            // 一边 ReleaseComObject/终结器把接口指针放掉，轻则调用失败，重则访问违例、把整个
            // ClassIsland 进程 FailFast。这种情况宁可把这几组 RCW 留给 GC（进程退出前不会出乱子），
            // 也不要为了"关 WPS 更干净"去冒崩进程的险。
            if (joined) DropBridge();
            else { try { ledger.Log("engine thread still busy in COM -- 这次不释放 COM 引用，避免释放竞态"); } catch (Exception __ex) { AppLog.Catch("ppt", "SessionEngine.State", __ex, LogLevel.Debug); } }

            // HTTP 客户端没有 COM 的释放竞态问题，无论线程是否退出都可以安全关闭。
            try { seewo.Dispose(); } catch (Exception __ex) { AppLog.Catch("ppt", "SessionEngine.State", __ex, LogLevel.Debug); }
        }

        public void Dispose() { Stop(); }
    }
}
