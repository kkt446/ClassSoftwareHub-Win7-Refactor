using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services.Docs;

public static partial class DocLibrary
{
    // ── 内部：缓存 ───────────────────────────────────────────────

    private sealed class CacheIndex
    {
        public Dictionary<string, CachedDoc> Articles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static CacheIndex GetCache()
    {
        lock (Gate)
        {
            if (_cache is not null) return _cache;
            try
            {
                if (File.Exists(CachePath))
                {
                    _cache = JsonSerializer.Deserialize<CacheIndex>(File.ReadAllText(CachePath, Encoding.UTF8), JsonIn);
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("docs", "读取正文缓存索引失败：" + ex.Message);
            }

            return _cache ??= new CacheIndex();
        }
    }

    private static void SaveCache(CacheIndex cache)
    {
        try
        {
            Directory.CreateDirectory(RootDir);
            string json;
            // 序列化会遍历 Articles，统一在 ArticlesGate 下取一致快照
            lock (ArticlesGate) json = JsonSerializer.Serialize(cache, JsonOut);
            WriteAtomic(CachePath, json);
        }
        catch (Exception ex)
        {
            AppLog.Warn("docs", "保存正文缓存索引失败：" + ex.Message);
        }
    }

    private static DocContent BuildContent(DocArticle article, CachedDoc entry) => new()
    {
        Article = article,
        FilePath = entry.File,
        Type = TypeFromExtension(article.File) is { Length: > 0 } type ? type : article.Type,
        Resources = entry.Resources,
    };

    /// <summary>缓存里"这篇文章现在由哪些文件组成"的指纹：文件集合或任一处内容变化都会变。</summary>
    private static string Fingerprint(DocArticle article)
    {
        var text = new StringBuilder(article.Id);
        foreach (var pair in article.FileShas.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            text.Append('\n').Append(pair.Key).Append('|').Append(pair.Value);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
    }

    /// <summary>清单同步后清掉已下架 / 内容已变的旧缓存，免得缓存目录越攒越大。</summary>
    private static void PruneCache()
    {
        var cache = GetCache();

        // 统一在 ArticlesGate 下快照字典，避免与写路径（ContentGate）并发读写同一 Dictionary。
        // 先收集待删项，再统一删，不在枚举字典时改动它。
        List<KeyValuePair<string, CachedDoc>> snapshot;
        lock (ArticlesGate) snapshot = cache.Articles.ToList();

        var stale = new List<KeyValuePair<string, CachedDoc>>();
        foreach (var pair in snapshot)
        {
            var article = Find(pair.Key);
            if (article is not null && pair.Value.Fingerprint == Fingerprint(article)) continue;
            stale.Add(pair);
        }

        if (stale.Count == 0) return;

        lock (ArticlesGate)
        {
            foreach (var pair in stale) cache.Articles.Remove(pair.Key);
        }
        SaveCache(cache);   // 内部会在 ArticlesGate 下序列化字典

        foreach (var pair in stale) RemoveOrphanFiles(pair.Value);
    }

    private static void RemoveOrphanFiles(CachedDoc? entry)
    {
        if (entry is null) return;
        foreach (var path in entry.AllFiles) TryDelete(path);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            AppLog.Warn("docs", "删除缓存文件失败：" + ex.Message);
        }
    }

    /// <summary>64 位十六进制、无扩展名 —— 文件本身看不出是什么，也打不开。</summary>
    private static string NewCacheName() =>
        Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

    private static void WriteAtomic(string path, string content)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, content, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    private static bool IsSafeId(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (id.StartsWith("_", StringComparison.Ordinal) || id.StartsWith(".", StringComparison.Ordinal)) return false;
        if (id.Contains('/') || id.Contains('\\') || id.Contains("..", StringComparison.Ordinal)) return false;
        return id.All(ch => !char.IsControl(ch));
    }
}
