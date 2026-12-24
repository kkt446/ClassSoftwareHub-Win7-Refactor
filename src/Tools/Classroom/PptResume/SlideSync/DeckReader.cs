// 本文件移植自 ClassSlideSync（MIT License, Copyright (c) 2026 kkt446），原项目见 NOTICE.md。
// DeckRemap 拆分：.pptx 页面文字读取（DeckPage / DeckPages / DeckReader）。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    /// <summary>一页课件能拿到的东西：整页文字（若干段用 \n 连）+ 第一段（标题味儿的那行）。</summary>
    public sealed class DeckPage
    {
        public string Text { get; set; } = "";
        public string Title { get; set; } = "";
        public bool IsEmpty { get { return (Text ?? "").Trim().Length == 0; } }
    }

    /// <summary>一份课件的页面快照。Fingerprint 是 <see cref="Ledger.Fingerprint"/> 算的那个"头尾 + 长度"摘要。</summary>
    public sealed class DeckPages
    {
        public string Path { get; set; } = "";
        public string Fingerprint { get; set; } = "";
        public List<DeckPage> Pages { get; set; } = new List<DeckPage>();

        public int Count { get { return Pages == null ? 0 : Pages.Count; } }

        public DeckPage? Page(int slide)
        {
            if (Pages == null || slide < 1 || slide > Pages.Count) return null;
            return Pages[slide - 1];
        }
    }

    /// <summary>
    /// 读 .pptx 的每页文字。只用 System.IO.Compression + XmlReader，不引 OpenXML SDK，
    /// 也不启动 WPS/PPT（任务要求：两条 COM 路线一条都不许走）。
    /// </summary>
    public static class DeckReader
    {
        const string NsA = "http://schemas.openxmlformats.org/drawingml/2006/main";
        const string NsP = "http://schemas.openxmlformats.org/presentationml/2006/main";
        const string NsR = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

        static readonly XmlReaderSettings Settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = false,
            CloseInput = false,
            CheckCharacters = false,
        };

        /// <summary>能不能解析：只认 OOXML 压缩包；.ppt 是老二进制格式，这里不猜。</summary>
        public static bool CanParse(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string ext;
            try { ext = System.IO.Path.GetExtension(path).ToLowerInvariant(); } catch { return false; }
            return ext == ".pptx" || ext == ".pptm" || ext == ".ppsx" || ext == ".pptM".ToLowerInvariant();
        }

        /// <summary>
        /// 读出每页文字；读不到（不是 pptx、文件坏了、不存在）返回 null，不抛异常。
        /// 页序以 ppt/presentation.xml 的 &lt;p:sldIdLst&gt; 为准 —— 在 PowerPoint 里删过页的
        /// 课件，slideN.xml 的编号是稀疏的（1、3、4、7…），按文件名排序会把页序搞乱。
        /// </summary>
        public static DeckPages? Read(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            string full;
            try { full = System.IO.Path.GetFullPath(path); } catch { return null; }
            try
            {
                if (!File.Exists(full)) return null;
                if (!CanParse(full)) return null;
            }
            catch { return null; }

            try
            {
                using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Read, false))
                {
                    var map = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
                    foreach (var e in zip.Entries)
                    {
                        if (e == null) continue;
                        string name = (e.FullName ?? "").Replace('\\', '/');
                        if (name.Length == 0) continue;
                        map[name] = e;
                    }

                    var order = SlideOrder(map);
                    if (order.Count == 0) return null;

                    var pages = new List<DeckPage>(order.Count);
                    foreach (var name in order)
                    {
                        if (!map.TryGetValue(name, out var entry)) continue;
                        DeckPage page;
                        try
                        {
                            using (var s = entry.Open())
                            {
                                page = ReadSlide(s);
                            }
                        }
                        catch
                        {
                            // 单页 XML 坏掉不该让整份课件读不出来：留一个空页，页码不会错位。
                            page = new DeckPage();
                        }
                        pages.Add(page);
                    }
                    if (pages.Count == 0) return null;
                    return new DeckPages { Path = full, Fingerprint = Ledger.Fingerprint(full), Pages = pages };
                }
            }
            catch { return null; }
        }

        static DeckPage ReadSlide(Stream stream)
        {
            var paras = new List<string>();
            var cur = new StringBuilder();
            bool inText = false;
            try
            {
                using (var r = XmlReader.Create(stream, Settings))
                {
                    while (r.Read())
                    {
                        if (r.NodeType == XmlNodeType.Element)
                        {
                            if (r.LocalName == "t" && r.NamespaceURI == NsA) inText = true;
                            else if (r.LocalName == "br" || (r.LocalName == "tab" && r.NamespaceURI == NsA)) cur.Append(' ');
                            continue;
                        }
                        if (r.NodeType == XmlNodeType.EndElement)
                        {
                            if (r.LocalName == "t" && r.NamespaceURI == NsA) { inText = false; continue; }
                            if (r.LocalName == "p" && r.NamespaceURI == NsP)
                            {
                                if (cur.Length > 0) { paras.Add(cur.ToString()); cur.Clear(); }
                            }
                            continue;
                        }
                        if (inText && (r.NodeType == XmlNodeType.Text
                            || r.NodeType == XmlNodeType.Whitespace
                            || r.NodeType == XmlNodeType.SignificantWhitespace
                            || r.NodeType == XmlNodeType.CDATA))
                        {
                            cur.Append(r.Value);
                        }
                    }
                }
            }
            catch (Exception __ex) { AppLog.Catch("ppt", "DeckReader", __ex, LogLevel.Debug); }
            if (cur.Length > 0) paras.Add(cur.ToString());

            var page = new DeckPage();
            var all = new StringBuilder();
            for (int i = 0; i < paras.Count; i++)
            {
                string line = (paras[i] ?? "").Trim();
                if (line.Length == 0) continue;
                if (all.Length > 0) all.Append('\n');
                all.Append(line);
                if (page.Title.Length == 0) page.Title = line;
            }
            page.Text = all.ToString();
            return page;
        }

        static List<string> SlideOrder(Dictionary<string, ZipArchiveEntry> map)
        {
            var order = new List<string>();
            var rels = ReadRels(map, "ppt/presentation.xml");
            if (map.TryGetValue("ppt/presentation.xml", out var pres))
            {
                try
                {
                    using (var s = pres.Open())
                    using (var r = XmlReader.Create(s, Settings))
                    {
                        while (r.Read())
                        {
                            if (r.NodeType != XmlNodeType.Element || r.LocalName != "sldId") continue;
                            string rid = r.GetAttribute("id", NsR) ?? "";
                            if (rid.Length == 0) continue;
                            if (rels.TryGetValue(rid, out var part) && !order.Contains(part)) order.Add(part);
                        }
                    }
                }
                catch { order.Clear(); }
            }

            if (order.Count == 0)
            {
                // 兜底：presentation.xml 读不动时按 slideN.xml 的数字排；这时候稀疏编号会错位，
                // 但总比一页都拿不到强。
                var found = new List<KeyValuePair<int, string>>();
                var re = new Regex(@"^ppt/slides/slide(\d+)\.xml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                foreach (var kv in map)
                {
                    var m = re.Match(kv.Key);
                    if (!m.Success) continue;
                    if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num)) continue;
                    if (num <= 0) continue;
                    found.Add(new KeyValuePair<int, string>(num, kv.Key));
                }
                found.Sort((a, b) => a.Key.CompareTo(b.Key));
                foreach (var kv in found) order.Add(kv.Value);
            }
            return order;
        }

        static Dictionary<string, string> ReadRels(Dictionary<string, ZipArchiveEntry> map, string part)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            string dir = PartDir(part);
            string relName = dir + "_rels/" + System.IO.Path.GetFileName(part) + ".rels";
            if (!map.TryGetValue(relName, out var entry)) return dict;
            try
            {
                using (var s = entry.Open())
                using (var r = XmlReader.Create(s, Settings))
                {
                    while (r.Read())
                    {
                        if (r.NodeType != XmlNodeType.Element || r.LocalName != "Relationship") continue;
                        string id = r.GetAttribute("Id") ?? "";
                        string target = r.GetAttribute("Target") ?? "";
                        string mode = r.GetAttribute("TargetMode") ?? "";
                        if (id.Length == 0 || target.Length == 0) continue;
                        if (string.Equals(mode, "External", StringComparison.OrdinalIgnoreCase)) continue;
                        dict[id] = ResolvePart(dir, target);
                    }
                }
            }
            catch (Exception __ex) { AppLog.Catch("ppt", "DeckReader", __ex, LogLevel.Debug); }
            return dict;
        }

        static string PartDir(string part)
        {
            int slash = part.LastIndexOf('/');
            return slash < 0 ? "" : part.Substring(0, slash + 1);
        }

        static string ResolvePart(string baseDir, string target)
        {
            target = (target ?? "").Replace('\\', '/');
            string combined = target.StartsWith("/", StringComparison.Ordinal) ? target.TrimStart('/') : baseDir + target;
            var parts = new List<string>();
            foreach (var seg in combined.Split('/'))
            {
                if (seg.Length == 0 || seg == ".") continue;
                if (seg == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
                parts.Add(seg);
            }
            return string.Join("/", parts).ToLowerInvariant();
        }
    }

}
