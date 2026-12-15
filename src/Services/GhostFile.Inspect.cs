using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Platform;

namespace ClassSoftwareHub.Desktop.Services;

public static partial class GhostFile
{

    // ── 内部 ────────────────────────────────────────────────

    /// <summary>判断单个条目是不是幽灵；是就返回描述，不是返回 null。</summary>
    private static GhostEntry? Inspect(string parent, string longParent, string name, GhostNative.Win32FindData data)
    {
        var normalPath = Path.Combine(parent, name);

        // 正常路径打得开 → 普通条目，不看
        if (GhostNative.GetFileAttributesW(normalPath) != GhostNative.InvalidFileAttributes) return null;

        // 保留名特殊处理：GetFileAttributesW("C:\dir\NUL") 会去打开设备并"成功"，
        // 不特判的话 NUL / CON 这类会被当成正常文件。
        var reserved = IsReservedName(name);

        // 正常路径打不开，再用长路径确认一次：连 \\?\ 都打不开的，不是幽灵（大概率是权限）
        var longPath = longParent.TrimEnd('\\') + "\\" + name;
        var attr = GhostNative.GetFileAttributesW(longPath);
        if (attr == GhostNative.InvalidFileAttributes && !reserved) return null;

        var isDir = attr != GhostNative.InvalidFileAttributes
                    && (attr & GhostNative.FileAttributeDirectory) != 0;

        var size = isDir ? -1L : ((long)data.FileSizeHigh << 32) | data.FileSizeLow;

        var display = Visualize(name, out var spaces, out var dots);

        var reasons = new List<string>();
        if (spaces > 0) reasons.Add($"末尾有 {spaces} 个空格");
        if (dots > 0) reasons.Add($"末尾有 {dots} 个点");
        if (reserved) reasons.Add("是系统保留名");
        if (reasons.Count == 0) reasons.Add("名字含系统不接受的字符");

        return new GhostEntry
        {
            Parent = parent,
            Name = name,
            LongPath = longPath,
            ShortName = data.AlternateFileName ?? "",
            IsDirectory = isDir,
            Size = size,
            DisplayName = display,
            Reason = string.Join("、", reasons),
        };
    }

    /// <summary>Win32 保留设备名。这类名字正常路径访问会落到设备上，必须单独认。</summary>
    private static bool IsReservedName(string name)
    {
        var dot = name.IndexOf('.');
        var stem = (dot >= 0 ? name[..dot] : name).TrimEnd(' ').ToUpperInvariant();

        if (stem is "CON" or "PRN" or "AUX" or "NUL") return true;

        return stem.Length == 4
               && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
               && stem[3] is >= '1' and <= '9';
    }

    /// <summary>
    /// 这个名字交给 Shell（回收站 / <c>SHFileOperation</c>）解析安不安全。
    /// 保留名会落到设备上，含非法字符的会被当成通配符 / 数据流 —— 都不行。
    /// </summary>
    private static bool ShellCanResolve(string name)
    {
        if (name.Length == 0 || IsReservedName(name)) return false;

        foreach (var c in name)
        {
            if (c < 32) return false;
            if (c is '<' or '>' or ':' or '"' or '|' or '?' or '*') return false;
        }

        return true;
    }

    /// <summary>
    /// 先把它改成同目录下一个合法名字，再送进回收站。
    ///
    /// <para>
    /// 为什么要绕这一圈：<c>SHFileOperation</c> 只认 Shell 能解析的路径（它内部要先把字符串
    /// 转成 PIDL），名字末尾带空格 / 是保留名 / 含 <c>: | ? *</c> 时它一律返回
    /// <c>DE_INVALIDFILES</c>(2) —— 实测**连 8.3 短名也不收**。而改名走 <c>\\?\</c> 长路径，
    /// 文件系统层不看名字规矩，改完之后 Shell 就认得这个新名字了。
    /// </para>
    ///
    /// <para>
    /// 代价：从回收站还原出来的名字是那个临时名（<c>~ghost-xxxxxxxx</c> + 原后缀），
    /// 内容原样。比起「永久删除、不可还原」，这个代价值得。
    /// 改名成功但回收站仍不收时，**把名字改回去**，不留下改了一半的现场。
    /// </para>
    /// </summary>
    private static bool TryRenameAndRecycle(GhostEntry entry, out string error)
    {
        error = "";

        var tempName = SuggestLegalName(entry);
        var tempLong = ToLongPath(Normalize(entry.Parent)).TrimEnd('\\') + "\\" + tempName;
        var tempPlain = Path.Combine(entry.Parent, tempName);

        if (!GhostNative.MoveFileW(entry.LongPath, tempLong))
        {
            error = DescribeWin32(Marshal.GetLastWin32Error());
            return false;
        }

        if (TryRecycle(tempPlain, out var why))
            return true;

        // 回收站还是不收：改回原名，交给上层硬删（否则文件会以临时名留在原地）
        if (!GhostNative.MoveFileW(tempLong, entry.LongPath))
        {
            AppLog.Warning("ghost",
                $"「{entry.Name}」已改名为「{tempName}」但改不回去（{DescribeWin32(Marshal.GetLastWin32Error())}），"
                + "它会以这个临时名留在原目录。");
        }

        error = why;
        return false;
    }

    /// <summary>
    /// 给幽灵条目起一个合法临时名：<c>~ghost-xxxxxxxx</c>，原后缀能留就留（还原后还认得出是什么文件）。
    /// </summary>
    private static string SuggestLegalName(GhostEntry entry)
    {
        var suffix = "";

        var name = entry.Name.TrimEnd(' ', '.');
        var dot = name.LastIndexOf('.');
        if (dot > 0 && dot < name.Length - 1)
        {
            var ext = name[dot..];
            var legal = ext.Length <= 12;
            for (var i = 1; legal && i < ext.Length; i++)
            {
                var c = ext[i];
                if (!char.IsLetterOrDigit(c)) legal = false;
            }
            if (legal) suffix = ext;
        }

        // GUID 前 8 位：同目录内撞名概率可以忽略，真撞上就让系统返回「已存在」，上层会改回原名
        return "~ghost-" + Guid.NewGuid().ToString("N")[..8] + suffix;
    }

    /// <summary>
    /// 走回收站（<c>SHFileOperation</c> + <c>FOF_ALLOWUNDO</c>）。返回 true 只表示
    /// Shell 调用未报错，**不表示**条目确实进了回收站。
    ///
    /// <para>
    /// ⚠️ 回收站被关掉（组策略 / 「不将文件移到回收站」勾上）或文件超过配额时，
    /// Shell 会**直接永久删除**，<c>fAnyOperationsAborted</c> 体现不出区别。
    /// 因此调用方一律按「无法确认、可能不可还原」处理（<c>permanent = true</c>），
    /// 页面确认文案与删完提示都不得承诺「可还原」。
    /// </para>
    /// </summary>
    private static bool TryRecycle(string path, out string error)
    {
        error = "";

        try
        {
            var op = new GhostNative.ShFileOpStruct
            {
                hwnd = IntPtr.Zero,
                wFunc = GhostNative.FoDelete,

                // 结构体封送 string 会补一个 \0，这里再补一个 → 凑成双 null 结尾
                pFrom = path + "\0",
                pTo = null,
                fFlags = GhostNative.FofAllowUndo
                         | GhostNative.FofNoConfirmation
                         | GhostNative.FofNoConfirmMkDir
                         | GhostNative.FofSilent
                         | GhostNative.FofNoErrorUi,
            };

            var code = GhostNative.SHFileOperationW(ref op);

            if (code == 0 && !op.fAnyOperationsAborted) return true;

            error = code != 0 ? DescribeWin32(code) : "操作被中止";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 真正执行删除（上游口径：长路径直接删，**不可还原**）。目录走自己写的递归 ——
    /// .NET 的递归删除碰到这些怪名字和只读属性容易半途而废，而且失败了也说不清是哪一个删不掉。
    /// </summary>
    private static bool TryDelete(string path, bool isDirectory, out string error)
    {
        error = "";

        try
        {
            if (!isDirectory)
            {
                MakeWritable(path);
                if (GhostNative.DeleteFileW(path)) return true;

                var code = Marshal.GetLastWin32Error();
                error = DescribeWin32(code);
                return false;
            }

            // 目录：先把里面的东西删干净
            var pattern = path.TrimEnd('\\') + @"\*";
            var handle = GhostNative.FindFirstFileW(pattern, out var data);
            if (handle != GhostNative.InvalidHandleValue)
            {
                try
                {
                    do
                    {
                        var child = data.cFileName;
                        if (child is "." or "..") continue;

                        var childPath = path.TrimEnd('\\') + "\\" + child;
                        var childIsDir = (data.FileAttributes & GhostNative.FileAttributeDirectory) != 0
                                         && (data.FileAttributes & GhostNative.FileAttributeReparsePoint) == 0;

                        TryDelete(childPath, childIsDir, out _);   // 单个删不掉不阻断整体
                    }
                    while (GhostNative.FindNextFileW(handle, out data));
                }
                finally
                {
                    GhostNative.FindClose(handle);
                }
            }

            if (GhostNative.RemoveDirectoryW(path)) return true;

            error = DescribeWin32(Marshal.GetLastWin32Error());
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void MakeWritable(string path)
    {
        var attr = GhostNative.GetFileAttributesW(path);
        if (attr == GhostNative.InvalidFileAttributes) return;
        if ((attr & GhostNative.FileAttributeReadOnly) == 0) return;

        GhostNative.SetFileAttributesW(path, GhostNative.FileAttributeNormal);
    }

    /// <summary>普通路径 → <c>\\?\</c> 长路径（UNC 走 <c>\\?\UNC\</c>）。</summary>
    private static string ToLongPath(string full)
    {
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + full[2..];
        return @"\\?\" + full;
    }

    /// <summary>把 Win32 错误码翻成能看懂的一句话（常见那几个手写，其余交给系统）。</summary>
    private static string DescribeWin32(int code) => code switch
    {
        2 => "找不到路径",
        3 => "找不到路径",
        5 => "没有权限",
        32 => "文件正被别的程序占用",
        123 => "名字格式不正确",
        _ => new Win32Exception(code).Message,
    };
}
