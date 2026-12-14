using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ClassSoftwareHub.Desktop.Core;
using Microsoft.Win32;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// LeftoverCleaner 的**注册表清理**：删除注册表键/值、导出 .reg 备份、字符串与十六进制值编码和根键名映射。
///
/// <para>从大文件拆出的 partial（2026-12-15），只搬代码、不改调用点。</para>
/// </summary>
public static partial class LeftoverCleaner
{
    // ══════════════════════════════════════════════════════════════════════════
    //  注册表
    // ══════════════════════════════════════════════════════════════════════════

    private static CleanupItemResult CleanRegistry(LeftoverItem item)
    {
        // ⛔ 第二道闸：进场再判一次禁碰。⚠️ 修键和修值走**不同**的判据 ——
        //    Run 那条**键**不能删，但它底下的某个**值**正是要删的东西。
        var forbidden = item.Kind == FootprintKind.RegistryKey
            ? LeftoverResolver.IsForbiddenKeyPublic(item.Probe, item.Path)
            : LeftoverResolver.IsForbiddenRegistryPublic(item.Probe, item.Path, item.ValueName);

        if (forbidden)
        {
            AppLog.Warning("cleanup", $"清理项被拒绝｜原因=注册表位置受保护｜项={item.Path} ▸ {item.ValueName}");
            return new CleanupItemResult(item, CleanStatus.Blocked, "受保护的注册表位置，已跳过");
        }

        if (!RegistryPath.TryParse(item.Path, out var hive, out var subPath))
            return new CleanupItemResult(item, CleanStatus.Failed, "注册表路径解析不了");

        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Default);

        try
        {
            if (item.Kind == FootprintKind.RegistryKey)
            {
                using var parent = OpenParent(root, subPath, out var leaf);
                if (parent is null || leaf.Length == 0)
                    return new CleanupItemResult(item, CleanStatus.Removed, "已经不在了");

                parent.DeleteSubKeyTree(leaf, throwOnMissingSubKey: false);
                return new CleanupItemResult(item, CleanStatus.Removed, "已移除（已备份至 .reg）");
            }

            using var key = root.OpenSubKey(subPath, writable: true);
            if (key is null)
                return new CleanupItemResult(item, CleanStatus.Removed, "已经不在了");

            if (Array.IndexOf(key.GetValueNames(), item.ValueName) < 0)
                return new CleanupItemResult(item, CleanStatus.Removed, "已经不在了");

            key.DeleteValue(item.ValueName, throwOnMissingValue: false);
            return new CleanupItemResult(item, CleanStatus.Removed, "已删除（备份在 .reg 里）");
        }
        catch (UnauthorizedAccessException)
        {
            throw;   // → NeedsAdmin → 提权补刀
        }
        catch (System.Security.SecurityException)
        {
            throw;
        }
    }

    /// <summary>打开一个键的**父键**，并给出最后一段名字（删除只能从父键下手）。</summary>
    private static RegistryKey? OpenParent(RegistryKey root, string subPath, out string leaf)
    {
        leaf = "";
        var i = subPath.LastIndexOf('\\');
        if (i <= 0) return null;

        leaf = subPath[(i + 1)..];
        return root.OpenSubKey(subPath[..i], writable: true);
    }

    /// <summary>
    /// 把要删的注册表项序列化成**标准 <c>.reg</c> 文本**（UTF-16LE）。
    /// ⚠️ 导出是**递归**的：删的是整棵子树，导的也必须整棵，否则导回来是残缺的。
    /// ⛔ 别用 <c>reg export</c> —— 本机安全策略硬拦 <c>reg.exe</c>，而且是不可绕过的。
    /// </summary>
    private static string WriteRegistryBackup(string dir, IReadOnlyList<LeftoverItem> items, string appName)
    {
        var regItems = items.Where(i => i.Kind != FootprintKind.Path).ToList();
        if (regItems.Count == 0 || dir.Length == 0) return "";

        var sb = new StringBuilder();
        sb.Append("Windows Registry Editor Version 5.00\r\n\r\n");
        sb.Append($"; ClassSoftwareHub · 卸载残留清理的注册表备份\r\n");
        sb.Append($"; 软件：{appName}\r\n");
        sb.Append($"; 时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n");
            sb.Append("; 说明：下列各项于本程序清理前原样导出。双击本文件即可导入注册表；\r\n");
            sb.Append(";       导入为「合并」而非「还原」：若同名项已存在，将以本文件内容为准。\r\n\r\n");

        foreach (var item in regItems)
        {
            try
            {
                if (!RegistryPath.TryParse(item.Path, out var hive, out var subPath)) continue;
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Default);

                if (item.Kind == FootprintKind.RegistryValue)
                {
                    // 只备份"这一个值"：把它的键连同这一个值写出来
                    using var key = root.OpenSubKey(subPath, writable: false);
                    if (key is null) continue;

                    var names = key.GetValueNames();
                    if (Array.IndexOf(names, item.ValueName) < 0) continue;

                    sb.Append('[').Append(FullHiveName(hive)).Append('\\').Append(subPath).Append("]\r\n");
                    sb.Append(FormatValue(key, item.ValueName));
                    sb.Append("\r\n");
                }
                else
                {
                    using var key = root.OpenSubKey(subPath, writable: false);
                    if (key is null) continue;
                    ExportKey(sb, key, FullHiveName(hive) + "\\" + subPath);
                }
            }
            catch (Exception ex)
            {
                AppLog.Exception("cleanup", ex, $"备份注册表项｜项={item.Path}");
            }
        }

        var file = Path.Combine(dir, "registry-backup.reg");
        File.WriteAllText(file, sb.ToString(), new UnicodeEncoding(bigEndian: false, byteOrderMark: true));

        AppLog.Info("cleanup", $"注册表备份已写出｜文件={file}");
        return file;
    }

    private static void ExportKey(StringBuilder sb, RegistryKey key, string fullPath)
    {
        sb.Append('[').Append(fullPath).Append("]\r\n");

        foreach (var name in key.GetValueNames())
            sb.Append(FormatValue(key, name));

        sb.Append("\r\n");

        foreach (var sub in key.GetSubKeyNames())
        {
            try
            {
                using var child = key.OpenSubKey(sub, writable: false);
                if (child is not null) ExportKey(sb, child, fullPath + "\\" + sub);
            }
            catch (Exception ex)
            {
                AppLog.Info("cleanup", $"备份子键失败｜子键={fullPath}\\{sub}｜原因={ex.GetType().Name}");
            }
        }
    }

    /// <summary>
    /// 一个值 → <c>.reg</c> 的一行（长的十六进制会自动折行）。
    /// 值的类型必须**原样保留**，否则导回去会变成字符串 —— 那就不是"还原"了。
    /// </summary>
    private static string FormatValue(RegistryKey key, string name)
    {
        // ⛔ 值名在 .reg 里也要转义引号和反斜杠，否则名字里有引号的项会写出一个坏文件
        var label = name.Length == 0 ? "@" : "\"" + Escape(name) + "\"";

        object? raw;
        RegistryValueKind kind;
        try
        {
            raw = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            kind = key.GetValueKind(name);
        }
        catch (Exception ex)
        {
            AppLog.Info("cleanup", $"读取注册表值失败｜项={key.Name} ▸ {name}｜原因={ex.GetType().Name}");
            return "";
        }

        switch (kind)
        {
            case RegistryValueKind.String:
            case RegistryValueKind.ExpandString:
                var s = raw as string ?? "";
                var text = kind == RegistryValueKind.ExpandString
                    ? "hex(2):" + HexOfUtf16(s, terminate: true)
                    : "\"" + Escape(s) + "\"";
                return label + "=" + text + "\r\n";

            case RegistryValueKind.MultiString:
                return label + "=hex(7):" + HexOfMultiString(raw as string[] ?? Array.Empty<string>()) + "\r\n";

            case RegistryValueKind.DWord:
                return label + "=dword:" + ((raw as int?) ?? 0).ToString("x8") + "\r\n";

            case RegistryValueKind.QWord:
                return label + "=hex(b):" + HexOfBytes(BitConverter.GetBytes((raw as long?) ?? 0)) + "\r\n";

            case RegistryValueKind.Binary:
                return label + "=hex:" + HexOfBytes(raw as byte[] ?? Array.Empty<byte>()) + "\r\n";

            case RegistryValueKind.None:
                return label + "=hex(0):\r\n";

            default:
                return label + "=\"" + Escape(raw?.ToString() ?? "") + "\"\r\n";
        }
    }

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    /// <summary>UTF-16LE 的十六进制（字符串值，末尾带双字节 0）。EXPAND_SZ 用。</summary>
    private static string HexOfUtf16(string s, bool terminate)
        => HexOfBytes(Encoding.Unicode.GetBytes(s + (terminate ? "\0" : "")));

    /// <summary>MULTI_SZ：每个串各带一个 0，整组结束再来一个 0。</summary>
    private static string HexOfMultiString(string[] parts)
    {
        var bytes = new List<byte>();
        foreach (var p in parts) bytes.AddRange(Encoding.Unicode.GetBytes(p + "\0"));
        bytes.AddRange(new byte[] { 0, 0 });
        return HexOfBytes(bytes.ToArray());
    }

    /// <summary>
    /// 字节数组 → <c>a1,b2,...</c>，每 25 个字节一行，续行末尾加反斜杠（<c>.reg</c> 的规定）。
    /// </summary>
    private static string HexOfBytes(byte[] bytes)
    {
        if (bytes.Length == 0) return "";

        var sb = new StringBuilder(bytes.Length * 3 + 8);
        for (var i = 0; i < bytes.Length; i++)
        {
            sb.Append(bytes[i].ToString("x2"));
            var last = i == bytes.Length - 1;
            if (!last) sb.Append(',');
            if ((i + 1) % 25 == 0 && !last) sb.Append("\\\r\n  ");
        }

        return sb.ToString();
    }

    private static string FullHiveName(RegistryHive hive) => hive switch
    {
        RegistryHive.LocalMachine => "HKEY_LOCAL_MACHINE",
        RegistryHive.CurrentUser => "HKEY_CURRENT_USER",
        RegistryHive.ClassesRoot => "HKEY_CLASSES_ROOT",
        RegistryHive.Users => "HKEY_USERS",
        _ => "HKEY_LOCAL_MACHINE",
    };
}
