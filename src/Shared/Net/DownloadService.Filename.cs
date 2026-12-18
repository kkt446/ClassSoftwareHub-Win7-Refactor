using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ClassSoftwareHub.Desktop.Services;

public static partial class DownloadService
{
    // ────────────────────────── 文件名解析 ──────────────────────────

    /// <summary>
    /// 「这是不是一个能下载的文件」的判定已统一到 <see cref="Data.DownloadLinkKind"/>（与站点
    /// src/gallery/downloadLink.ts 同源，含 kind 显式声明、商店页、网盘页三类）。
    /// 这里不保留只看扩展名的旧 IsDirectFileUrl，两套判据会漂移（对齐上游 1.2.0）——
    /// 判定请调 <c>DownloadLinkKind.Of(url) == DownloadKind.File</c>。
    /// </summary>

    private static readonly HashSet<string> FileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msix", ".appx", ".appxbundle", ".msixbundle",
        ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".xz", ".bz2", ".zst",
        ".cab", ".iso", ".img", ".bin", ".dmg", ".pkg", ".deb", ".rpm", ".apk",
        ".apks", ".jar", ".whl", ".crx",
    };

    /// <summary>
    /// 文件名确定规则：
    ///   1) 优先使用链接中的原始文件名；
    ///   2) 链接文件名不可靠（无扩展名、hash 命名、通用占位名）时，使用调用方提供的建议名称；
    ///   3) 扩展名按白名单识别，避免将「…v0.2.8」中的「.8」误判为扩展名。
    /// </summary>
    public static string ResolveFileName(string url, string? suggestedName)
    {
        var fromUrl = Sanitize(FileNameFromUrl(url));
        var urlHasRealExt = HasKnownExtension(fromUrl);

        if (fromUrl.Length > 0 && urlHasRealExt && !LooksLikeJunk(fromUrl))
            return fromUrl;

        if (!string.IsNullOrWhiteSpace(suggestedName))
        {
            var name = Sanitize(suggestedName!);
            if (name.Length > 0)
                // ⚠️ 必须传完整 url：WithKnownExtension 内部执行 new Uri(source).AbsolutePath，
                //    传入裸文件名会抛 UriFormatException 并被上层吞掉，导致扩展名无法补全，
                //    最终保存的文件缺少 .zip/.exe 等扩展名。
                return WithKnownExtension(name, url);
        }

        return fromUrl.Length > 0 ? fromUrl : "download.bin";
    }

    /// <summary>URL 末段（URL 解码后）当文件名。</summary>
    private static string FileNameFromUrl(string url)
    {
        try
        {
            var path = new Uri(url).AbsolutePath.TrimEnd('/');
            var last = path.Split('/')[^1];
            return Uri.UnescapeDataString(last);
        }
        catch
        {
            return "";
        }
    }

    /// <summary>判断扩展名是否在白名单内。</summary>
    public static bool HasKnownExtension(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var ext = Path.GetExtension(fileName);
        return ext.Length > 1 && FileExtensions.Contains(ext);
    }

    /// <summary>文件名缺少已知扩展名时，从 URL 或原始文件名中补全。</summary>
    private static string WithKnownExtension(string name, string source)
    {
        if (HasKnownExtension(name)) return name;

        var ext = Path.GetExtension(FileNameFromUrl(source));
        return ext.Length > 1 && FileExtensions.Contains(ext) ? name + ext : name;
    }

    /// <summary>判断文件名是否为 hash 命名或通用占位名。</summary>
    private static bool LooksLikeJunk(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        if (stem.Length < 2) return true;
        if (stem.Equals("download", StringComparison.OrdinalIgnoreCase)) return true;
        if (stem.Equals("file", StringComparison.OrdinalIgnoreCase)) return true;
        if (stem.Equals("setup", StringComparison.OrdinalIgnoreCase)) return false;

        // 长十六进制/数字串，通常是 CDN 或 Release 的 hash 文件名
        return stem.Length >= 24 && stem.All(c => Uri.IsHexDigit(c) || c == '-' || c == '_');
    }

    private static string Sanitize(string name)
    {
        name = name.Trim().Trim('"');
        foreach (var bad in Path.GetInvalidFileNameChars())
            name = name.Replace(bad, '_');
        return name.Trim(' ', '.');
    }

    /// <summary>
    /// 取一个可用文件名并立即创建 0 字节占位文件，返回完整路径。
    ///
    /// ⚠️ 不能只做存在性检查：目标文件要等下载结束才由 File.Move 产生，
    ///    两次调用之间隔着网络往返；并发下载同一文件名时会得到同一个 .part，
    ///    第二个独占打开的 FileStream 将抛 IOException。
    ///    FileMode.CreateNew 独占创建可保证文件名只被首个任务占用。
    /// </summary>
    private static string ReserveUniquePath(string dir, string fileName)
    {
        var path = Path.Combine(dir, fileName);
        if (TryReserve(path)) return path;

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 1; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (TryReserve(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{stem} ({Guid.NewGuid():N}){ext}");
    }

    private static bool TryReserve(string path)
    {
        try
        {
            using var slot = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            return true;
        }
        catch (IOException) { return false; }          // 文件已存在或被占用
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>删除仍为空的占位文件（下载失败或文件名变更时调用）；有内容的文件不做处理。</summary>
    private static void ReleaseIfEmpty(string? path)
    {
        try
        {
            if (string.IsNullOrEmpty(path)) return;
            if (!File.Exists(path)) return;
            if (new FileInfo(path).Length > 0) return;
            File.Delete(path);
        }
        catch { /* 删不掉就留个空文件，不影响功能 */ }
    }

    /// <summary>删除未完成的 .part 文件（下载失败重试时调用）。</summary>
    private static void TryDelete(string? path)
    {
        try
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path);
        }
        catch { /* 删除失败时忽略 */ }
    }
}
