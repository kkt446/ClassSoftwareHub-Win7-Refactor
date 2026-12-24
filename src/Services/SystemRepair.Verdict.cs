using System;
using System.IO;
using System.Text;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services;

public static partial class SystemRepair
{
    /// <summary>
    /// 复查这次到底修好没有。<b>不靠退出码单独下结论</b>（2026-12-19 对齐上游 main-patch 的
    /// <c>AssessVerdict</c>；⛔ **按 Win7 的 chkdsk / sfc 输出另写**，不是照抄上游：
    /// Win7 的 chkdsk 没有 /scan，中文版措辞是「未发现任何问题 / 发现了问题」。
    /// 手段按可靠性排：① 读命令输出里的结论行（中英文都匹配）；② 退出码只当兜底。
    /// </summary>
    private static (RepairVerdict Verdict, string Text) AssessVerdict(
        RepairTask task, int exitCode, string outPath)
    {
        var output = ReadOutput(outPath);

        try
        {
            switch (task.Id)
            {
                case "chkdsk-scan":
                    // Win7 中文版：「Windows 已检查文件系统，且未发现任何问题。」
                    // 中文版带错误：「Windows 已检查文件系统并发现错误。」/「发现了问题。」
                    // 英文版：「Windows has checked the file system and found no problems.」/「found problems」
                    // ⚠️ 只认这些结论句；别拿「错误」「损坏」这类泛词当判据（进度/警告里也可能出现）。
                    if (Has(output, "未发现任何问题", "没有发现任何问题", "found no problems", "no problems"))
                        return (RepairVerdict.Succeeded, "扫描完成，文件系统没有发现问题。");

                    if (Has(output, "已发现问题", "发现错误", "errors found", "found problems"))
                        return (RepairVerdict.FoundButUnrepaired, "扫描发现了文件系统错误，需要安排一次修复。");

                    break;

                case "dism-scan":
                    // ⚠️ Win7 没有这条卡（dism 参数是 Win8 才加的，见 Tasks）；留着只为 Win8+ 机器。
                    if (Has(output, "未检测到组件存储损坏", "no component store corruption"))
                        return (RepairVerdict.Succeeded, "组件存储完好，没有检测到损坏。");

                    if (Has(output, "组件存储可修复", "component store is repairable", "是可以修复的"))
                        return (RepairVerdict.FoundButUnrepaired, "组件存储有损坏，但可以修复，执行「组件存储修复」即可。");

                    break;

                case "sfc":
                    // Win7 中文版：「Windows 资源保护未发现任何完整性冲突。」
                    // 英文版：「Windows Resource Protection did not find any integrity violations.」
                    if (Has(output, "未发现完整性冲突", "没有发现完整性冲突",
                            "did not find any integrity violations"))
                        return (RepairVerdict.Succeeded, "系统文件完好，没有发现损坏。");

                    // 中文：「…找到了损坏文件并成功修复了它们。」英文：「…successfully repaired them.」
                    if (Has(output, "已成功修复", "成功修复了它们", "successfully repaired"))
                        return (RepairVerdict.Succeeded, "发现并修复了损坏的系统文件。");

                    // 中文：「…找到了损坏文件但无法修复其中某些文件。」英文：「…unable to fix some of them.」
                    if (Has(output, "无法修复", "unable to fix"))
                        return (RepairVerdict.FoundButUnrepaired,
                            "发现了损坏的文件，但这次没能修好。可以再执行一次「组件存储修复」后重试。");

                    // Win7：「Windows 资源保护无法执行请求的操作。」—— 通常是另一个 sfc 正在跑，属于明确失败。
                    if (Has(output, "无法执行请求的操作", "could not perform the requested operation"))
                        return (RepairVerdict.Failed, "系统文件检查没能执行：通常是有另一次扫描正在进行，稍后再试。");

                    break;

                case "dism-restore":
                    if (Has(output, "操作成功完成", "operation completed successfully", "还原操作已成功完成"))
                        return (RepairVerdict.Succeeded, "组件存储已修复完成。");

                    if (Has(output, "0x800f081f", "找不到源文件", "source files could not be found"))
                        return (RepairVerdict.Failed, "找不到修复用的源文件，需要插入系统安装介质或联机修复。");

                    break;

                case "dism-cleanup":
                    if (Has(output, "操作成功完成", "operation completed successfully"))
                        return (RepairVerdict.Succeeded, "组件存储清理完成。");

                    break;

                case "net-reset":
                    if (exitCode == 0)
                        return (RepairVerdict.Succeeded, "网络栈已重置，需要重启电脑后生效。");

                    break;
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("repair", $"判定结论失败：{ex.Message}");
        }

        if (exitCode == 0) return (RepairVerdict.Unknown, "命令正常结束，具体结论见上面的输出。");
        return (RepairVerdict.Failed, $"命令返回代码 {exitCode}，具体错误见上面的输出。");
    }

    /// <summary>读助手写的整份输出（供结论判定；读不到就返回空串，走退出码兜底）。</summary>
    private static string ReadOutput(string outPath)
    {
        try
        {
            if (!File.Exists(outPath)) return "";
            using var stream = new FileStream(outPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, new UTF8Encoding(false));
            return reader.ReadToEnd();
        }
        catch
        {
            return "";
        }
    }

    /// <summary>输出里是否出现任一个关键词（忽略大小写）。</summary>
    private static bool Has(string text, params string[] needles)
    {
        foreach (var needle in needles)
            if (text.Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
