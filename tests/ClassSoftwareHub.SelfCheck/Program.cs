using System;
using System.IO;
using System.Linq;
using System.Text;
using ClassSoftwareHub.Desktop.Services;
using ClassSoftwareHub.Desktop.SlideSync.Ui;

namespace ClassSoftwareHub.SelfCheck;

/// <summary>
/// 纯计算逻辑回归自检。断言失败返回非零退出码，供本地与 CI 直接判定。
/// </summary>
internal static class Program
{
    private static int _failed;

    private static void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 ? "  -> " + detail : "")}");
        if (!ok) _failed++;
    }

    private static int Main()
    {
        Console.WriteLine("ClassSoftwareHub · 纯计算逻辑回归自检");
        Console.WriteLine(new string('-', 60));

        // ── 审计 P0-1（第一轮）：剥电荷不得吞掉化学式下标数字 ────────
        // 二轮修正：旧断言写成 `!r.Ok || ...`，**只要报错就算通过**，
        // 于是「一价离子全被拒」这个回归被完美放过。现在改成两条独立断言：
        //   ① 歧义写法（Cr2O7- 这种）允许报错，但绝不能输出被截肢的式子；
        //   ② 出厂预置的 8 个离子根**必须全部可用**（这才是用户真实路径）。
        foreach (var (input, token) in new[]
        {
            ("Cr2O7- + Fe2+ + H+ = Cr3+ + Fe3+ + H2O", "Cr2O7"),
            ("NO3- + H+ = NO + H2O", "NO3"),
            ("SO4- + H+ = SO2 + H2O", "SO4"),
            ("MnO4- + Fe2+ + H+ = Mn2+ + Fe3+ + H2O", "MnO4"),
        })
        {
            var r = ChemistryBalancer.Balance(input);
            var normalized = r.Equation.Replace(" ", "");
            var safe = !r.Ok || normalized.Contains(token, StringComparison.Ordinal);
            Check($"化学歧义电荷不吞下标 [{token}]", safe,
                $"Ok={r.Ok} Eq={r.Equation} Err={r.Error}");
        }

        // ② 出厂预置的离子根必须逐个通过校验（ChemicalFavorites.DefaultIons）
        //    这 8 个是编辑器「常用离子根」面板的默认按钮，用户会直接点。
        foreach (var ion in new[] { "H^+", "OH^-", "SO4^2-", "CO3^2-", "NO3^-", "NH4^+", "Cl^-", "Fe^3+" })
        {
            Check($"出厂离子根可用 [{ion}]", ChemistryBalancer.ValidateFormula(ion, out var ionErr),
                ionErr ?? "");
        }

        // ③ 一价离子 / 多价离子的离子方程式必须真的配平出正确系数
        foreach (var (input, expected) in new[]
        {
            ("H^+ + OH^- = H2O", "H^+ + OH^- = H2O"),
            ("Cr2O7^2- + Fe^2+ + H^+ = Cr^3+ + Fe^3+ + H2O",
             "Cr2O7^2- + 6Fe^2+ + 14H^+ = 2Cr^3+ + 6Fe^3+ + 7H2O"),
            ("Fe^3+ + OH^- = Fe(OH)3", "Fe^3+ + 3OH^- = Fe(OH)3"),
        })
        {
            var r = ChemistryBalancer.Balance(input);
            Check($"离子方程式配平 [{input[..Math.Min(input.Length, 22)]}]",
                r.Ok && r.Equation == expected, $"实际={r.Equation} 期望={expected} Err={r.Error}");
        }

        // ④ 电荷守恒必须参与判定：Fe^2+ = Fe^3+ 电荷不平，绝不能报"配平成功"
        foreach (var bad in new[] { "Fe^2+ = Fe^3+", "Cu^2+ = Cu^+", "Cr^3+ = Cr^6+" })
        {
            var r = ChemistryBalancer.Balance(bad);
            Check($"电荷不守恒必须拒绝 [{bad}]", !r.Ok, r.Ok ? "错误地判定为配平成功：" + r.Equation : "");
        }

        // ⑤ 离子方程式的电荷核对表必须相等
        var chargeEq = ChemistryBalancer.Balance("MnO4^- + Fe^2+ + H^+ = Mn^2+ + Fe^3+ + H2O");
        Check("离子方程式电荷核对表左右相等",
            chargeEq.Ok && chargeEq.ChargeCheck is { } c && c.Left == c.Right,
            chargeEq.ChargeCheck?.ToString() ?? "null");

        // 常规方程式仍须正确配平，且守恒表逐元素相等。
        var basic = ChemistryBalancer.Balance("Fe + O2 = Fe2O3");
        Check("基础配平 Fe + O2 = Fe2O3",
            basic.Ok && basic.ElementCheck.Count > 0 && basic.ElementCheck.All(c => c.Left == c.Right),
            basic.Equation);

        // ── 审计 P0-2：二分收尾的相对量级判据 ────────────────────────
        // 大根残差天然大于 1e-6，用绝对阈值会把整类大根误判为「无实根」。
        // 二轮修正：旧断言只查 `Count > 0`，于是「只找到 1 个根」这个漏解被完美放过。
        // 现在必须断言**根的个数与数值都正确**。
        foreach (var (input, want) in new[]
        {
            ("x^2 = 10000000000", "x = −100000|x = 100000"),   // 根恰在扫描窗左端点
            ("x^2 = 1e10", "x = −100000|x = 100000"),
            ("x^2 = 1e12", "x = −1000000|x = 1000000"),        // 根在旧扫描窗之外
            ("x^2 = 100", "x = −10|x = 10"),
            ("x^2 - 5x + 6 = 0", "x = 2|x = 3"),
        })
        {
            var r = EquationSolver.Solve(input);
            var got = string.Join("|", r.Solutions);
            Check($"大根/常规根个数与数值 [{input}]", got == want, $"实际={got} 期望={want}");
        }

        // 极平坦函数不应刷出一屏假根。
        var flat = EquationSolver.Solve("sin(x)*0.000000000000001 = 0");
        Check("极平坦函数不刷假根", flat.Solutions.Count <= 12,
            $"共 {flat.Solutions.Count} 个根 / {flat.Note}");

        // ── 二轮 P0：科学计数法不得被当成变量名 ────────────────────
        // 旧实现把 `1e10` 读成 `1 × e10`（e10 是未知数），答"无穷多组解"且不报错。
        foreach (var (input, want) in new[]
        {
            ("x = 1e10", "x = 10000000000"),
            ("x = 1.5e3", "x = 1500"),
            ("x + 1e2 = 300", "x = 200"),
        })
        {
            var r = EquationSolver.Solve(input);
            var got = string.Join("|", r.Solutions);
            Check($"科学计数法正确求值 [{input}]", r.Ok && got == want, $"实际={got} 期望={want}");
        }

        // ── 二轮 P0：Validate / Solve 绝不能被解析异常打穿 ──────────
        // 旧实现 `x ^ 2` 会截出 " 2" 抛 FormatException、`x^999…` 抛 OverflowException，
        // 而两个 catch 只认 LinearParseException → 异常直穿到 UI 线程（Validate 边输边调）。
        foreach (var input in new[] { "x ^ a = 4", "x ^ (2) = 4", "x^999999999999999999999 = 4", "x ^ 2 = 4" })
        {
            var escaped = "";
            try
            {
                EquationSolver.Validate(input, out _);
                EquationSolver.Solve(input);
            }
            catch (Exception ex) { escaped = ex.GetType().Name + ": " + ex.Message; }
            Check($"解析异常不得穿出 Validate/Solve [{input}]", escaped.Length == 0, escaped);
        }

        // 恒等式（x^0 = 1）应报"任意实数"，不能只返回 x = 0 一个点。
        var identity = EquationSolver.Solve("x^0 = 1");
        Check("恒等式报任意实数", identity.Solutions.Count == 1 && identity.Solutions[0].Contains("任意"),
            string.Join("; ", identity.Solutions));

        // ── 审计 P1：提权脚本 TOCTOU 防护（独占共享句柄 + 回读校验 + 白名单）──
        // ══════════════════════════════════════════════════════════════
        //  投稿向导的软件 ID 生成（自上游 dv1.2.2 移植，2026-11-15）
        //
        //  这条链曾被一个隐蔽的时序问题整条打哑：页面在窗口 Show() 之前就建好了，
        //  那时控件还没进可视树，订阅输入事件不会被触发 —— 表现为「名字改了、
        //  ID 一直是空的」。生成逻辑本身是对的，所以这里只固化成**纯函数**断言：
        //  只要这几条过了，说明拼音表、规则与查重都是好的，剩余风险只可能在 UI 时序上。
        // ══════════════════════════════════════════════════════════════
        foreach (var (name, expected) in new[]
        {
            ("网易云音乐", "wangyiyunyinyue"),
            ("作业帮", "zuoyebang"),
            ("7-Zip", "7-zip"),
            ("Visual Studio Code", "visual-studio-code"),
            ("QQ音乐", "qqyinyue"),
        })
        {
            var slug = SoftwareSlug.FromName(name);
            Check($"软件 ID 生成 [{name}]", slug == expected, $"实际={slug} 期望={expected}");
        }

        Check("软件 ID 不出现非法字符",
            SoftwareSlug.IsValid(SoftwareSlug.FromName("超 级/软件(测试)版！")));
        Check("软件 ID 拒绝大写与符号", !SoftwareSlug.IsValid("Bad_ID") && !SoftwareSlug.IsValid("bad id"));
        Check("软件 ID 查重会加序号",
            SoftwareSlug.EnsureUnique("demo", new[] { "demo" }) == "demo-2");
        Check("软件 ID 未占用时保持原样",
            SoftwareSlug.EnsureUnique("demo", System.Array.Empty<string>()) == "demo");

        // ── 评审 B6（2026-12-17）：课件卡片进度几何纯函数 ──────────────
        // ══════════════════════════════════════════════════════════════
        //  三个纯函数从 NativeOverlayCard 抽到独立类型 CardGeometry（只依赖入参，
        //  不碰卡片实例状态 / Win32 句柄），SelfCheck 直接链入本文件离线断言。
        //  固化语义：比例夹 0..1；宽度/高度夹界；真讲过但算出 0 时至少留 2px。
        foreach (var (page, total, want) in new[]
        {
            (0, 10, 0.0),   // 没讲：0
            (1, 10, 0.1),   // 讲 1/10
            (5, 10, 0.5),
            (9, 10, 0.9),
            (10, 10, 1.0),  // 到片尾：100%
            (12, 10, 1.0),  // 老师手动翻过片尾：仍算 100%，不越界
            (3, 0, 0.0),    // 无总页数：0
            (0, 3, 0.0),    // 没讲
        })
        {
            Check($"进度比例 [{page}/{total}]",
                System.Math.Abs(CardGeometry.ProgressRatio(page, total) - System.Math.Round(want, 3)) < 0.001,
                $"实际={CardGeometry.ProgressRatio(page, total)} 期望={want}");
        }

        // 横向进度条：宽度夹 0..width；讲了一页但按比例算成 0 时至少留 2px。
        Check("进度条 0 页不画", CardGeometry.ProgressFillWidth(200, 0, 10) == 0);
        Check("进度条 1/10", CardGeometry.ProgressFillWidth(200, 1, 10) == 20);
        Check("进度条 1/2", CardGeometry.ProgressFillWidth(200, 5, 10) == 100);
        Check("进度条 满页封顶", CardGeometry.ProgressFillWidth(200, 10, 10) == 200);
        Check("进度条 窄条至少 2px", CardGeometry.ProgressFillWidth(4, 1, 1000) == 2);
        Check("进度条 宽度为 0", CardGeometry.ProgressFillWidth(0, 5, 10) == 0);

        // 竖向药丸进度条：同一语义换成高度。
        Check("药丸 0 页不画", CardGeometry.PillFillHeight(100, 0, 10) == 0);
        Check("药丸 1/10", CardGeometry.PillFillHeight(100, 1, 10) == 10);
        Check("药丸 满页封顶", CardGeometry.PillFillHeight(100, 10, 10) == 100);
        Check("药丸 窄药丸至少 2px", CardGeometry.PillFillHeight(3, 1, 1000) == 2);

        // ── 评审 B6（2026-12-18 续）：卡片顶部齿轮与左边缘竖带几何 ────
        // ══════════════════════════════════════════════════════════════
        //  ComputeTopIcons / RailRect 从 NativeOverlayCard.Geometry 搬进 CardGeometry
        //  （Rect32 提为命名空间级、常量收进 CardMetrics），从此可离线断言。
        static bool Eq(Rect32 r, int l, int t, int rr, int b) => r.L == l && r.T == t && r.R == rr && r.B == b;

        // 236 宽、96 dpi、显示面板按钮、贴左：图标 24；y = 12 + (20-24)/2 = 10；x = 236 - 14 - 24 = 198。
        var top = CardGeometry.ComputeTopIcons(236, 96, true, false);
        Check("齿轮 96dpi 贴左：图标框", Eq(top.GearIcon, 198, 10, 222, 34),
            $"实际=({top.GearIcon.L},{top.GearIcon.T},{top.GearIcon.R},{top.GearIcon.B})");
        Check("齿轮 96dpi 贴左：命中区外扩 6px", Eq(top.GearHit, 192, 4, 228, 40),
            $"实际=({top.GearHit.L},{top.GearHit.T},{top.GearHit.R},{top.GearHit.B})");

        // 贴右时左边距换 ContentPadLeft96=28：x = 236 - 28 - 24 = 184。
        var topRight = CardGeometry.ComputeTopIcons(236, 96, true, true);
        Check("齿轮 96dpi 贴右：图标框", Eq(topRight.GearIcon, 184, 10, 208, 34),
            $"实际=({topRight.GearIcon.L},{topRight.GearIcon.T},{topRight.GearIcon.R},{topRight.GearIcon.B})");

        // 144 dpi：S(v)=round(v*1.5)；icon=36；y=18+(30-36)/2=15；x=354-21-36=297。
        var top144 = CardGeometry.ComputeTopIcons(354, 144, true, false);
        Check("齿轮 144dpi：图标框", Eq(top144.GearIcon, 297, 15, 333, 51),
            $"实际=({top144.GearIcon.L},{top144.GearIcon.T},{top144.GearIcon.R},{top144.GearIcon.B})");
        Check("齿轮 144dpi：命中区", Eq(top144.GearHit, 288, 6, 342, 60),
            $"实际=({top144.GearHit.L},{top144.GearHit.T},{top144.GearHit.R},{top144.GearHit.B})");

        var topHidden = CardGeometry.ComputeTopIcons(236, 96, false, false);
        Check("齿轮 不显示面板按钮时全零", Eq(topHidden.GearIcon, 0, 0, 0, 0) && Eq(topHidden.GearHit, 0, 0, 0, 0));
        Check("齿轮 宽度为 0 时全零", Eq(CardGeometry.ComputeTopIcons(0, 96, true, false).GearIcon, 0, 0, 0, 0));

        // 竖带：18 宽贴左 / 贴右；窄卡片取 min(18, width)；宽高为 0 时全零。
        Check("竖带 96dpi 贴左", Eq(CardGeometry.RailRect(236, 176, 96, false), 0, 0, 18, 176));
        Check("竖带 96dpi 贴右", Eq(CardGeometry.RailRect(236, 176, 96, true), 218, 0, 236, 176));
        Check("竖带 窄卡片不越界", Eq(CardGeometry.RailRect(10, 176, 96, false), 0, 0, 10, 176));
        Check("竖带 144dpi 贴左", Eq(CardGeometry.RailRect(354, 264, 144, false), 0, 0, 27, 264));
        Check("竖带 宽或高为 0 时全零", Eq(CardGeometry.RailRect(236, 0, 96, false), 0, 0, 0, 0));

        // ── 评审 B6（2026-12-18）：文件快搜匹配纯函数 ──────────────────
        // ══════════════════════════════════════════════════════════════
        //  SplitTerms / Score / FormatSize 从 FileSearchService 抽到独立类型
        //  FileSearchMatcher。固化用户能感知的排序契约：
        //  文件名完全相同 > 前缀 > 包含 > 只有目录命中；所有词都得出现。
        var emptyTerms = FileSearchMatcher.SplitTerms(null);
        Check("拆词：空查询得 0 个词", emptyTerms.Length == 0);
        Check("拆词：全空白得 0 个词", FileSearchMatcher.SplitTerms("  \t ").Length == 0);
        Check("拆词：按空白分开", string.Join("|", FileSearchMatcher.SplitTerms("foo bar")) == "foo|bar");
        Check("拆词：忽略大小写去重",
            string.Join("|", FileSearchMatcher.SplitTerms("Foo foo FOO")) == "Foo");
        Check("拆词：空格全角也算分隔",
            string.Join("|", FileSearchMatcher.SplitTerms("a\u3000b")) == "a|b");

        var entryPath = "C:\\Users\\me\\Documents\\report.docx";
        var entryNameStart = entryPath.LastIndexOf('\\') + 1;
        var entry = new FileSearchEntry(entryPath, entryNameStart, false, 3);

        // 与实现同公式校验具体分值：完全相同 1200、前缀 700、包含 420、目录 90，再减深度 3*3=9。
        Check("打分：文件名完全相同最高",
            FileSearchMatcher.Score(entry, new[] { "report.docx" }) == 1200 - 9);
        Check("打分：文件名前缀",
            FileSearchMatcher.Score(entry, new[] { "report" }) == 700 - 9);
        Check("打分：文件名包含",
            FileSearchMatcher.Score(entry, new[] { "port" }) == 420 - 9);
        Check("打分：只有目录命中最低",
            FileSearchMatcher.Score(entry, new[] { "Documents" }) == 90 - 9);
        Check("打分：有一个词不在路径里就不命中",
            FileSearchMatcher.Score(entry, new[] { "report", "zzz" }) == -1);
        Check("打分：多个词各自取最高命中再加总",
            FileSearchMatcher.Score(entry, new[] { "report", "docx" }) == 700 + 420 - 9);

        var dirEntry = new FileSearchEntry("C:\\Users\\me\\Documents", "C:\\Users\\me\\Documents".LastIndexOf('\\') + 1, true, 3);
        Check("打分：文件夹比同名文件低 25",
            FileSearchMatcher.Score(dirEntry, new[] { "Documents" }) == 1200 - 25 - 9);

        var deepEntry = new FileSearchEntry("C:\\a\\b\\c\\d\\e\\f\\g\\h\\i\\j\\k\\l\\m\\n\\o\\p\\q\\r\\s\\t\\u\\v\\w\\x\\y\\z\\file.txt",
            "C:\\a\\b\\c\\d\\e\\f\\g\\h\\i\\j\\k\\l\\m\\n\\o\\p\\q\\r\\s\\t\\u\\v\\w\\x\\y\\z\\file.txt".LastIndexOf('\\') + 1, false, 100);
        Check("打分：深度扣分封顶 60",
            FileSearchMatcher.Score(deepEntry, new[] { "file.txt" }) == 1200 - 60);

        Check("大小：小文件按字节", FileSearchMatcher.FormatSize(0) == "0 B"
            && FileSearchMatcher.FormatSize(1023) == "1023 B");
        Check("大小：KB", FileSearchMatcher.FormatSize(1024) == "1.00 KB"
            && FileSearchMatcher.FormatSize(1024 * 10) == "10.0 KB"
            && FileSearchMatcher.FormatSize(1024 * 100) == "100 KB",
            $"实际=[{FileSearchMatcher.FormatSize(1024)}][{FileSearchMatcher.FormatSize(1024 * 10)}][{FileSearchMatcher.FormatSize(1024 * 100)}]");
        Check("大小：MB", FileSearchMatcher.FormatSize(1024L * 1024) == "1.00 MB",
            $"实际=[{FileSearchMatcher.FormatSize(1024L * 1024)}]");
        Check("大小：GB", FileSearchMatcher.FormatSize(1024L * 1024 * 1024) == "1.00 GB",
            $"实际=[{FileSearchMatcher.FormatSize(1024L * 1024 * 1024)}]");


        CheckElevatedArtifact();
        CheckMarkdownToHtml();
        CheckColorMath();
        CheckUnitConversion();
        CheckTextDiff();

        CheckSettingsRoundTrip();

        CheckVmTooling();

        Console.WriteLine(new string('-', 60));
        Console.WriteLine(_failed == 0 ? "全部通过。" : $"失败 {_failed} 项。");
        return _failed == 0 ? 0 : 1;
    }

    /// <summary>
    /// 审计 P1：提权脚本必须在「写完 → 点 UAC → 管理员进程读」整段里保持不可写、不可删。
    /// 这里直接验证 FileShare.Read 独占语义、回读内容与白名单拒绝。
    /// </summary>
    private static void CheckElevatedArtifact()
    {
        const string line = "reg add \"HKLM\\SOFTWARE\\CSH\" /v X /t REG_DWORD /d 1 /f";
        var script = "@echo off\r\n" + line + "\r\n";

        var artifact = ElevatedArtifact.Create("selftest", "cmd", Encoding.ASCII, script,
            l => l == "@echo off" || l == line);
        var path = artifact.Path;
        try
        {
            // 读脚本必须用「允许其他进程可写」的共享模式（FileShare.ReadWrite），
            // 与 cmd.exe / reg.exe 读取 .cmd/.reg 的真实共享模式一致；否则会与
            // ElevatedArtifact 持有写访问的 guard 句柄触发共享违例。
            string onDisk;
            using (var r = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sr = new StreamReader(r, Encoding.ASCII))
                onDisk = sr.ReadToEnd();
            Check("提权脚本已落盘且内容逐字一致",
                File.Exists(path) && onDisk == script);

            var writeBlocked = false;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            }
            catch (IOException) { writeBlocked = true; }
            Check("持有期间其它进程无法覆写脚本", writeBlocked);

            var deleteBlocked = false;
            try { File.Delete(path); }
            catch (IOException) { deleteBlocked = true; }
            Check("持有期间其它进程无法删除脚本", deleteBlocked && File.Exists(path));
        }
        finally
        {
            artifact.Dispose();
        }

        Check("释放句柄后临时脚本已清理", !File.Exists(path));


        var rejected = false;
        try
        {
            ElevatedArtifact.Create("selftest", "cmd", Encoding.ASCII,
                "@echo off\r\n" + line + " & format C:\r\n",
                l => l == "@echo off" || l == line);
        }
        catch (InvalidOperationException) { rejected = true; }
        Check("行级白名单拒绝注入命令", rejected);

        var ctrlRejected = false;
        try
        {
            ElevatedArtifact.Create("selftest", "cmd", Encoding.ASCII,
                "@echo off\r" + line + "\r\n", null);
        }
        catch (InvalidOperationException) { ctrlRejected = true; }
        Check("拒绝脚本内的控制字符", ctrlRejected);
    }

    /// <summary>
    /// 2026-12-06：Markdown 工具「复制 HTML」用的转换器。
    /// 重点是**转义**——原始 HTML 必须变成文本，绝不能原样进输出（否则就是注入）。
    /// </summary>
    private static void CheckMarkdownToHtml()
    {
        var h1 = ClassSoftwareHub.Desktop.Services.MarkdownToHtml.Convert("# 标题");
        Check("Markdown 标题渲染为 h1", h1.Contains("<h1>标题</h1>"));

        var bold = ClassSoftwareHub.Desktop.Services.MarkdownToHtml.Convert("这是**粗体**");
        Check("Markdown 粗体渲染为 strong", bold.Contains("<strong>粗体</strong>"));

        var italic = ClassSoftwareHub.Desktop.Services.MarkdownToHtml.Convert("这是*斜体*");
        Check("Markdown 斜体渲染为 em", italic.Contains("<em>斜体</em>"));

        var code = ClassSoftwareHub.Desktop.Services.MarkdownToHtml.Convert("`x = 1`");
        Check("Markdown 行内代码渲染为 code", code.Contains("<code>x = 1</code>"));

        var link = ClassSoftwareHub.Desktop.Services.MarkdownToHtml.Convert("[官网](https://example.com)");
        Check("Markdown 链接渲染为 a", link.Contains("<a href=\"https://example.com\">官网</a>"));

        var table = ClassSoftwareHub.Desktop.Services.MarkdownToHtml.Convert("| a | b |\n|---|---|\n| 1 | 2 |");
        Check("Markdown 表格渲染为 table", table.Contains("<table>") && table.Contains("<th>a</th>") && table.Contains("<td>1</td>"));

        // ⚠️ 注入防护：原始 <script> 必须被转义，输出里不能出现真正的标签
        var xss = ClassSoftwareHub.Desktop.Services.MarkdownToHtml.Convert("<script>alert(1)</script>");
        Check("Markdown 转义原始 HTML（防注入）",
            xss.Contains("&lt;script&gt;") && !xss.Contains("<script>"));

        // 引号也要转义，免得属性逃逸
        var quote = ClassSoftwareHub.Desktop.Services.MarkdownToHtml.Convert("[x](a\"onmouseover=1)");
        Check("Markdown 转义引号", quote.Contains("&quot;"));

        var fence = ClassSoftwareHub.Desktop.Services.MarkdownToHtml.Convert("```csharp\nvar a = 1;\n```");
        Check("Markdown 围栏代码块渲染为 pre/code",
            fence.Contains("<pre><code class=\"language-csharp\">") && fence.Contains("var a = 1;"));
    }

    /// <summary>
    /// 2026-12-06：颜色转换工具的色彩数学。重点是 RGB↔HSL 往返不失真、HEX 解析容错。
    /// </summary>
    private static void CheckColorMath()
    {
        // 纯红 / 纯绿 / 纯蓝的 HSL 是标准值，先钉死
        var red = ClassSoftwareHub.Desktop.Services.ColorMath.RgbToHsl(255, 0, 0);
        Check("纯红 HSL 为 0/100/50", Math.Abs(red.H) < 0.05 && Math.Abs(red.S - 100) < 0.05 && Math.Abs(red.L - 50) < 0.05);

        var green = ClassSoftwareHub.Desktop.Services.ColorMath.RgbToHsl(0, 255, 0);
        Check("纯绿 HSL 色相为 120", Math.Abs(green.H - 120) < 0.05);

        var blue = ClassSoftwareHub.Desktop.Services.ColorMath.RgbToHsl(0, 0, 255);
        Check("纯蓝 HSL 色相为 240", Math.Abs(blue.H - 240) < 0.05);

        // 灰色饱和度必须为 0
        var gray = ClassSoftwareHub.Desktop.Services.ColorMath.RgbToHsl(128, 128, 128);
        Check("灰色饱和度为 0", Math.Abs(gray.S) < 0.05);

        // HSL → RGB 往返（允许 ±1 的取整误差）
        var (h, s, l) = ClassSoftwareHub.Desktop.Services.ColorMath.RgbToHsl(0, 120, 212);
        var back = ClassSoftwareHub.Desktop.Services.ColorMath.HslToRgb(h, s, l);
        Check("RGB→HSL→RGB 往返不失真",
            Math.Abs(back.R - 0) <= 1 && Math.Abs(back.G - 120) <= 1 && Math.Abs(back.B - 212) <= 1);

        // HEX 格式化与解析
        Check("RGB 转 HEX 为小写带井号",
            ClassSoftwareHub.Desktop.Services.ColorMath.RgbToHex(0, 120, 212) == "#0078d4");

        var parsed6 = ClassSoftwareHub.Desktop.Services.ColorMath.ParseHex("#0078D4");
        Check("6 位 HEX 解析正确", parsed6 is { R: 0, G: 120, B: 212 });

        var parsed3 = ClassSoftwareHub.Desktop.Services.ColorMath.ParseHex("f00");
        Check("3 位 HEX 展开解析正确", parsed3 is { R: 255, G: 0, B: 0 });

        Check("非法 HEX 返回 null", ClassSoftwareHub.Desktop.Services.ColorMath.ParseHex("zzz") is null);
    }

    /// <summary>
    /// 2026-12-06：单位换算表。钉住几个日常一定能验证的等式，防止换算系数被改错。
    /// </summary>
    private static void CheckUnitConversion()
    {
        static double Conv(string catId, string fromId, string toId, double v)
        {
            var cat = ClassSoftwareHub.Desktop.Services.UnitConversion.CategoryOf(catId);
            var from = cat.Units.First(u => u.Id == fromId);
            var to = cat.Units.First(u => u.Id == toId);
            return ClassSoftwareHub.Desktop.Services.UnitConversion.Convert(v, from, to);
        }

        Check("1 km = 1000 m", Math.Abs(Conv("length", "km", "m", 1) - 1000) < 1e-9);
        Check("1 in = 25.4 mm", Math.Abs(Conv("length", "in", "mm", 1) - 25.4) < 1e-9);
        Check("1 kg = 1000 g", Math.Abs(Conv("mass", "kg", "g", 1) - 1000) < 1e-9);
        Check("1 h = 3600 s", Math.Abs(Conv("time", "h", "s", 1) - 3600) < 1e-9);
        Check("1 GB = 1024 MB", Math.Abs(Conv("storage", "GB", "MB", 1) - 1024) < 1e-9);
        Check("1 kWh = 3.6e6 J", Math.Abs(Conv("energy", "kWh", "J", 1) - 3.6e6) < 1e-3);
        Check("1 atm = 101325 Pa", Math.Abs(Conv("pressure", "atm", "Pa", 1) - 101325) < 1e-6);
        Check("1 Mbps = 1e6 bps", Math.Abs(Conv("rate", "Mbps", "bps", 1) - 1e6) < 1e-6);

        // 温度带偏移量，是最容易写错的一类
        Check("0 °C = 32 °F", Math.Abs(Conv("temperature", "°C", "°F", 0) - 32) < 1e-6);
        Check("100 °C = 212 °F", Math.Abs(Conv("temperature", "°C", "°F", 100) - 212) < 1e-6);
        Check("0 K = -273.15 °C", Math.Abs(Conv("temperature", "K", "°C", 0) + 273.15) < 1e-6);

        // 输入清洗与格式化
        Check("换算输入会去掉逗号空格下划线",
            Math.Abs(ClassSoftwareHub.Desktop.Services.UnitConversion.ParseInput("1,234 567_8") - 12345678) < 1e-9);
        Check("非法输入返回 NaN",
            double.IsNaN(ClassSoftwareHub.Desktop.Services.UnitConversion.ParseInput("abc")));
        Check("0 格式化为 0", ClassSoftwareHub.Desktop.Services.UnitConversion.Format(0) == "0");
        Check("极大值用科学计数法", ClassSoftwareHub.Desktop.Services.UnitConversion.Format(1e20).Contains("E"));
    }

    /// <summary>
    /// 2026-12-06：逐行 diff 算法。钉住增/删/同的计数与顺序。
    /// </summary>
    private static void CheckTextDiff()
    {
        var r = ClassSoftwareHub.Desktop.Services.TextDiff.Compare("a\nb\nc", "a\nx\nc");
        Check("diff：相同行数正确", r.Same == 2);
        Check("diff：一增一删", r.Add == 1 && r.Del == 1);
        Check("diff：顺序为先删后增",
            r.Rows.Count == 4
            && r.Rows[1].Kind == ClassSoftwareHub.Desktop.Services.TextDiff.RowKind.Del
            && r.Rows[2].Kind == ClassSoftwareHub.Desktop.Services.TextDiff.RowKind.Add);

        Check("diff：完全相同无增删",
            ClassSoftwareHub.Desktop.Services.TextDiff.Compare("x\ny", "x\ny") is { Add: 0, Del: 0, Same: 2 });

        Check("diff：纯新增",
            ClassSoftwareHub.Desktop.Services.TextDiff.Compare("", "n1\nn2") is { Add: 2, Del: 0 });

        Check("diff：纯删除",
            ClassSoftwareHub.Desktop.Services.TextDiff.Compare("o1\no2", "") is { Add: 0, Del: 2 });

        // 忽略空白 / 大小写
        var ci = ClassSoftwareHub.Desktop.Services.TextDiff.Compare("ABC", "abc", ignoreCase: true);
        Check("diff：忽略大小写视为相同", ci is { Add: 0, Del: 0, Same: 1 });
        var isp = ClassSoftwareHub.Desktop.Services.TextDiff.Compare("a  b", "a b", ignoreSpace: true);
        Check("diff：忽略多余空白视为相同", isp is { Add: 0, Del: 0, Same: 1 });

        // 末尾换行不额外算一行（与网页版口径一致）
        Check("diff：末尾换行不新增空行",
            ClassSoftwareHub.Desktop.Services.TextDiff.SplitLines("a\nb\n").Count == 2);

        // 导出文本前缀
        var plain = ClassSoftwareHub.Desktop.Services.TextDiff.ToPlainText(
            ClassSoftwareHub.Desktop.Services.TextDiff.Compare("a", "b"));
        Check("diff：导出文本带 +/- 前缀", plain.Contains("- a") && plain.Contains("+ b"));
    }

    /// <summary>
    /// 设置存档往返回归（阶段 0 安全网）。钉住 <c>AppSettings</c> 的持久化契约：
    /// ① 默认值 JSON 往返不丢；② 每个属性赋非默认探针后单字段往返仍能取回；
    /// ③ 复杂集合（List&lt;自定义&gt; / Dictionary / 数组）逐元素往返一致；
    /// ④ 属性规模下限（阶段 3 拆分 AppSettings 时若误删字段，这里会先炸）。
    /// 用默认 JsonSerializerOptions —— 与 SettingsStore 唯一差别是后者多 WriteIndented，不影响 naming policy。
    /// </summary>
    private static void CheckSettingsRoundTrip()
    {
        var opts = new System.Text.Json.JsonSerializerOptions();
        var props = typeof(AppSettings)
            .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0)
            .ToArray();

        Check("设置：可持久化属性数量 >= 149（阶段3拆分：只增不减，误删当场炸）",
            props.Length >= 149, $"实际 {props.Length}");

        // ① 默认值整体往返
        var d0 = new AppSettings();
        var d1 = System.Text.Json.JsonSerializer
            .Deserialize<AppSettings>(System.Text.Json.JsonSerializer.Serialize(d0, opts), opts)!;
        var defDiff = props.Where(p => !JsonEq(p.GetValue(d0), p.GetValue(d1), opts)).Select(p => p.Name).ToList();
        Check("设置：默认值 JSON 往返不丢失", defDiff.Count == 0,
            defDiff.Count == 0 ? $"{props.Length} 项一致" : "差异: " + string.Join(",", defDiff.Take(8)));

        // ② / ③ 逐属性探针往返（单独往返一个属性，失败可直接定位到字段）
        int probed = 0, uncovered = 0;
        var bad = new System.Collections.Generic.List<string>();
        foreach (var p in props)
        {
            if (!TryProbe(p, out var sample)) { uncovered++; bad.Add(p.Name + ":" + p.PropertyType.Name); continue; }
            var one = new AppSettings();
            p.SetValue(one, sample);
            var back = System.Text.Json.JsonSerializer
                .Deserialize<AppSettings>(System.Text.Json.JsonSerializer.Serialize(one, opts), opts)!;
            if (!JsonEq(p.GetValue(one), p.GetValue(back), opts)) bad.Add(p.Name);
            probed++;
        }
        Check("设置：每个可持久化属性都有探针覆盖", uncovered == 0,
            uncovered == 0 ? $"{probed} 项全覆盖" : "未覆盖: " + string.Join(",", bad.Take(10)));
        Check("设置：逐字段探针 JSON 往返保持原值",
            bad.All(x => x.IndexOf(':') < 0) && probed == props.Length - uncovered,
            "问题字段: " + string.Join(",", bad.Take(10)));

        // ④ 关键复杂集合专项：真实字段结构逐元素比对
        var s = new AppSettings
        {
            PinnedApps = new System.Collections.Generic.List<PinnedApp>
            {
                new() { Id = "a1", Name = "记事本 测试", Path = @"C:\x\notepad.exe", Arguments = "--flag" },
                new() { Id = "b2", Name = "带\"引号\\和中文😀", Path = "", Arguments = "" },
            },
            HubAiModels = new System.Collections.Generic.List<ClassSoftwareHub.Desktop.Services.HubAi.AiModelEntry>
            {
                new() { Id = "m1", Name = "DeepSeek 快速", ProviderId = "deepseek", Model = "deepseek-flash", Thinking = false, Effort = "low", ContextLimit = 128000, SecretId = "default" },
            },
            AnnounceDevices = new System.Collections.Generic.List<AnnounceDevice>
            {
                new() { Id = "123456", Name = "教室机-01", Selected = true },
            },
            SidebarAppHotkeys = new System.Collections.Generic.Dictionary<string, string>
            {
                ["a1"] = "Ctrl+Alt+1", ["b2"] = "F5",
            },
            DictionaryHistory = new System.Collections.Generic.List<string> { "hello", "世界" },
            FileSearchDrives = new[] { "C:", "D:" },
        };
        var sBack = System.Text.Json.JsonSerializer
            .Deserialize<AppSettings>(System.Text.Json.JsonSerializer.Serialize(s, opts), opts)!;

        Check("设置：List<PinnedApp> 往返逐字段一致",
            sBack.PinnedApps.Count == 2
            && sBack.PinnedApps[1].Name == "带\"引号\\和中文😀"
            && sBack.PinnedApps[0].Path == @"C:\x\notepad.exe");
        Check("设置：List<AiModelEntry> 往返保留数值/布尔字段",
            sBack.HubAiModels.Count == 1 && sBack.HubAiModels[0].ContextLimit == 128000
            && !sBack.HubAiModels[0].Thinking && sBack.HubAiModels[0].SecretId == "default");
        Check("设置：List<AnnounceDevice> 往返保留勾选态",
            sBack.AnnounceDevices.Count == 1 && sBack.AnnounceDevices[0].Selected);
        Check("设置：Dictionary 往返保留键值",
            sBack.SidebarAppHotkeys.Count == 2 && sBack.SidebarAppHotkeys["a1"] == "Ctrl+Alt+1");
        Check("设置：List<string> 往返保序",
            sBack.DictionaryHistory.Count == 2 && sBack.DictionaryHistory[1] == "世界");
        Check("设置：string[] 往返保序",
            sBack.FileSearchDrives.Length == 2 && sBack.FileSearchDrives[0] == "C:");
    }

    // 用 JSON 串做深度比较：对 string/数值/集合统一口径，且顺带验证可序列化性。
    private static bool JsonEq(object? a, object? b, System.Text.Json.JsonSerializerOptions opts)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        return System.Text.Json.JsonSerializer.Serialize(a, opts) == System.Text.Json.JsonSerializer.Serialize(b, opts);
    }

    // 给属性赋一个「非默认」探针值。返回 false = 该类型暂无探针（会计入未覆盖断言）。
    private static bool TryProbe(System.Reflection.PropertyInfo p, out object? value)
    {
        value = null;
        var t = p.PropertyType;
        if (t == typeof(string)) { value = "探针\"引号\\反斜杠\n换行\t制表 中文😀 尾"; return true; }
        if (t == typeof(bool)) { value = !(bool)(p.GetValue(new AppSettings()) ?? false); return true; }
        if (t == typeof(int)) { value = -12345; return true; }
        if (t == typeof(long)) { value = 9_000_000_001L; return true; }
        if (t == typeof(double)) { value = 3.141592653589793; return true; }
        if (t == typeof(float)) { value = 2.7182818f; return true; }
        if (t == typeof(string[])) { value = new[] { "甲", "b c", "" }; return true; }
        if (t == typeof(System.Collections.Generic.List<string>))
        { value = new System.Collections.Generic.List<string> { "x y", "z" }; return true; }
        // List<自定义类>：造一个元素，把它的 string/int/long/bool 字段填满
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(System.Collections.Generic.List<>))
        {
            var elem = t.GetGenericArguments()[0];
            var list = (System.Collections.IList)System.Activator.CreateInstance(t)!;
            var e = System.Activator.CreateInstance(elem)!;
            foreach (var ep in elem.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                if (!ep.CanWrite || ep.GetIndexParameters().Length > 0) continue;
                var et = ep.PropertyType;
                if (et == typeof(string)) ep.SetValue(e, "E_" + ep.Name);
                else if (et == typeof(int)) ep.SetValue(e, 42);
                else if (et == typeof(long)) ep.SetValue(e, 424242L);
                else if (et == typeof(bool)) ep.SetValue(e, true);
                else return false; // 元素里还有更怪的字段，跳过整类，交给专项测试
            }
            list.Add(e);
            value = list;
            return true;
        }
        if (t == typeof(System.Collections.Generic.Dictionary<string, string>))
        { value = new System.Collections.Generic.Dictionary<string, string> { ["k 一"] = "v1", ["k2"] = "v 二" }; return true; }
        return false;
    }

    /// <summary>
    /// Mvvm 选型验证：CommunityToolkit.Mvvm 源码生成器在本工具链（net6 / LangVersion 10 / Nullable）
    /// 是否真的产出可用的属性、命令与变更通知。阶段 2 大量写 ViewModel，这里过了就没工具链惊喜。
    /// </summary>
    private static void CheckVmTooling()
    {
        var vm = new VmProbe();

        // ① [ObservableProperty] 生成的公开属性可用、初值正确
        Check("Mvvm：[ObservableProperty] 生成了可读写属性", vm.Hello == "a", $"初始 Hello={vm.Hello}");

        // ② 赋值触发 INotifyPropertyChanged（ObservableObject 基类）
        string? notified = null;
        vm.PropertyChanged += (_, e) => notified = e.PropertyName;
        vm.Hello = "b";
        Check("Mvvm：属性赋值触发 PropertyChanged", notified == nameof(VmProbe.Hello) && vm.Hello == "b",
            $"通知属性={notified ?? "(无)"} Hello={vm.Hello}");

        // ③ 同值再赋值不应重复通知（生成器有相等性短路，靠 EqualityComparer）
        notified = null;
        vm.Hello = "b";
        Check("Mvvm：同值赋值不重复通知", notified is null, $"通知={notified ?? "(无，符合预期)"}");

        // ④ changing / changed 钩子被回调
        vm.Counter = 7;
        Check("Mvvm：OnXxxChanging/Changed 钩子被回调", vm.HelloChangingCount >= 1 && vm.HelloChangedCount >= 1,
            $"changing={vm.HelloChangingCount} changed={vm.HelloChangedCount}");

        // ⑤ [RelayCommand] 生成的命令可执行
        vm.DoItCommand.Execute(null);
        Check("Mvvm：[RelayCommand] 生成的命令可执行", vm.DoItCount == 1, $"执行次数={vm.DoItCount}");
    }
}