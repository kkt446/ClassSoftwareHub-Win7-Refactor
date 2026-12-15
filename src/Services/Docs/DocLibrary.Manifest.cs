using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.Services.Docs;

public static partial class DocLibrary
{
    // ── 内部：清单 ───────────────────────────────────────────────

    private static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_articles is not null) return;
            _articles = LoadCatalog();
        }
    }

    private static List<DocArticle> LoadCatalog()
    {
        try
        {
            if (!File.Exists(CatalogPath)) return new List<DocArticle>();

            using var doc = JsonDocument.Parse(File.ReadAllText(CatalogPath, Encoding.UTF8));
            if (doc.RootElement.TryGetProperty("syncedAt", out var at)
                && DateTime.TryParse(at.GetString(), out var parsed))
                _lastSync = parsed.ToUniversalTime();

            // CNEL 水位（自上游 dv1.2.3-insider1.2 移植）
            if (doc.RootElement.TryGetProperty("cnelSyncedAt", out var cnelAt)
                && DateTime.TryParse(cnelAt.GetString(), out var cnelParsed))
                _cnelSyncedAt = cnelParsed.ToUniversalTime();

            if (!doc.RootElement.TryGetProperty("articles", out var list)
                || list.ValueKind != JsonValueKind.Array)
                return new List<DocArticle>();

            var result = JsonSerializer.Deserialize<List<DocArticle>>(list.GetRawText(), JsonIn)
                         ?? new List<DocArticle>();
            return result.Where(a => IsSafeId(a.Id)).ToList();
        }
        catch (Exception ex)
        {
            AppLog.Warn("docs", "读取本机文档清单失败：" + ex.Message);
            return new List<DocArticle>();
        }
    }

    private static void SaveCatalog()
    {
        try
        {
            Directory.CreateDirectory(RootDir);
            var payload = new
            {
                syncedAt = _lastSync.ToUniversalTime().ToString("O"),
                cnelSyncedAt = _cnelSyncedAt == DateTime.MinValue
                    ? ""
                    : _cnelSyncedAt.ToUniversalTime().ToString("O"),
                articles = _articles,
            };
            WriteAtomic(CatalogPath, JsonSerializer.Serialize(payload, JsonOut));
        }
        catch (Exception ex)
        {
            AppLog.Warn("docs", "保存本机文档清单失败：" + ex.Message);
        }
    }

    private static (HashSet<string> Folders,
                    Dictionary<string, List<(string Path, string Sha)>> Files,
                    bool Truncated)
        ParseTree(string json)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, List<(string Path, string Sha)>>(StringComparer.OrdinalIgnoreCase);

        using var doc = JsonDocument.Parse(json);
        var truncated = doc.RootElement.TryGetProperty("truncated", out var tr)
                        && tr.ValueKind == JsonValueKind.True;

        if (!doc.RootElement.TryGetProperty("tree", out var tree) || tree.ValueKind != JsonValueKind.Array)
            return (folders, files, truncated);

        var prefix = RepoDir + "/";
        foreach (var item in tree.EnumerateArray())
        {
            if (!item.TryGetProperty("type", out var type) || type.GetString() != "blob") continue;
            if (!item.TryGetProperty("path", out var pathProp)) continue;

            var path = pathProp.GetString() ?? "";
            if (!path.StartsWith(prefix, StringComparison.Ordinal)) continue;

            var rest = path[prefix.Length..];
            var slash = rest.IndexOf('/');
            if (slash <= 0 || slash == rest.Length - 1) continue;

            var id = rest[..slash];
            var relative = rest[(slash + 1)..];
            if (!IsSafeId(id) || relative.Contains("..", StringComparison.Ordinal)) continue;

            var sha = item.TryGetProperty("sha", out var shaProp) ? shaProp.GetString() ?? "" : "";

            folders.Add(id);
            if (!files.TryGetValue(id, out var list))
                files[id] = list = new List<(string, string)>();
            list.Add((relative, sha));
        }

        return (folders, files, truncated);
    }

    private static DocArticle? ParseMeta(string id, string text, List<string> files)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;

            string Str(string name) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? ""
                    : "";

            var title = Str("title").Trim();
            if (title.Length == 0) return null;

            var file = DocContent.NormalizeRelative(Str("file"));
            if (file.Length == 0 || !files.Any(f => string.Equals(f, file, StringComparison.OrdinalIgnoreCase)))
                file = PickMainFile(files);
            if (file.Length == 0) return null;

            var actual = files.FirstOrDefault(f => string.Equals(f, file, StringComparison.OrdinalIgnoreCase)) ?? file;
            var type = NormalizeType(Str("type"));
            if (type.Length == 0) type = TypeFromExtension(actual);
            if (type.Length == 0) return null;

            var order = 1000;
            if (root.TryGetProperty("order", out var orderProp)
                && orderProp.ValueKind == JsonValueKind.Number
                && orderProp.TryGetInt32(out var parsedOrder))
                order = parsedOrder;

            var tags = new List<string>();
            if (root.TryGetProperty("tags", out var tagProp) && tagProp.ValueKind == JsonValueKind.Array)
                tags.AddRange(tagProp.EnumerateArray()
                    .Where(t => t.ValueKind == JsonValueKind.String)
                    .Select(t => (t.GetString() ?? "").Trim())
                    .Where(t => t.Length > 0));

            return new DocArticle
            {
                Id = id,
                Title = title,
                Author = Str("author").Trim(),
                Contact = Str("contact").Trim(),
                Summary = Str("summary").Trim(),
                Date = Str("date").Trim(),
                Type = type,
                File = actual,
                Order = order,
                Tags = tags,
            };
        }
        catch (Exception ex)
        {
            AppLog.Warn("docs", $"文章 {id} 的 meta.json 无法解析：{ex.Message}");
            return null;
        }
    }

    private static string PickMainFile(List<string> files) =>
        files.FirstOrDefault(f => string.Equals(f, "article" + Path.GetExtension(f), StringComparison.OrdinalIgnoreCase)
                                  && SupportedExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
        ?? files.FirstOrDefault(f => SupportedExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
        ?? "";

    internal static string NormalizeType(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        "markdown" or "md" => "markdown",
        "txt" or "text" => "txt",
        "docx" or "word" => "docx",
        "pdf" => "pdf",
        _ => "",
    };

    internal static string TypeFromExtension(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".md" or ".markdown" => "markdown",
        ".txt" => "txt",
        ".docx" => "docx",
        ".pdf" => "pdf",
        _ => "",
    };

}
