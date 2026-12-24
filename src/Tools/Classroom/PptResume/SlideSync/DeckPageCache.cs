// 本文件移植自 ClassSlideSync（MIT License, Copyright (c) 2026 kkt446），原项目见 NOTICE.md。
// DeckRemap 拆分：页面文字缓存（deckpages.json，key 为文件指纹）。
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
    // ======================================================================================
    // 页面文字缓存：ledger.Root 旁边的 deckpages.json，key 是文件指纹。
    // 台账里只有指纹、没有每页文字；旧版被改掉之后原文件就没了，所以只能提前留一份。
    // ======================================================================================

    public sealed class DeckPageCachePage
    {
        public string T { get; set; } = "";
        public string H { get; set; } = "";
    }

    public sealed class DeckPageCacheEntry
    {
        public string Fp { get; set; } = "";
        public string Path { get; set; } = "";
        public string At { get; set; } = "";
        public List<DeckPageCachePage> Pages { get; set; } = new List<DeckPageCachePage>();
    }

    public sealed class DeckPageCacheFile
    {
        public int Version { get; set; } = 1;
        public List<DeckPageCacheEntry> Entries { get; set; } = new List<DeckPageCacheEntry>();
    }

    public sealed class DeckPageCache
    {
        public const int MaxEntries = 80;
        public const int MaxTextChars = 600;
        public const int MaxTitleChars = 200;

        readonly string dir;
        readonly string file;
        readonly string temp;
        readonly object gate = new object();
        readonly Dictionary<string, DeckPages> map = new Dictionary<string, DeckPages>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, DateTime> at = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        bool loaded;

        public DeckPageCache(string dataFolder)
        {
            dir = string.IsNullOrWhiteSpace(dataFolder) ? "." : dataFolder;
            try { dir = System.IO.Path.GetFullPath(dir); } catch (Exception __ex) { AppLog.Catch("ppt", "课件页面缓存", __ex, LogLevel.Debug); }
            file = System.IO.Path.Combine(dir, "deckpages.json");
            temp = file + ".tmp";
        }

        public string Root { get { return dir; } }
        public string FilePath { get { return file; } }

        public int Count
        {
            get { lock (gate) { Ensure(); return map.Count; } }
        }

        public DeckPages? Get(string fingerprint)
        {
            if (string.IsNullOrWhiteSpace(fingerprint)) return null;
            lock (gate)
            {
                Ensure();
                return map.TryGetValue(fingerprint, out var deck) ? deck : null;
            }
        }

        /// <summary>记下一页文字并按指纹存档；同一个指纹重复写没关系（内容一样）。</summary>
        public void Put(DeckPages deck)
        {
            if (deck == null || string.IsNullOrEmpty(deck.Fingerprint) || deck.Count == 0) return;
            lock (gate)
            {
                Ensure();
                map[deck.Fingerprint] = Trim(deck);
                at[deck.Fingerprint] = DateTime.Now;
                PruneLocked();
                SaveLocked();
            }
        }

        /// <summary>读一份课件并记住它；读不出来返回 null。</summary>
        public DeckPages? Remember(string deckPath)
        {
            var deck = DeckReader.Read(deckPath);
            if (deck != null) Put(deck);
            return deck;
        }

        /// <summary>清空内存和磁盘（测试用；正常流程不会调）。</summary>
        public void Clear()
        {
            lock (gate)
            {
                map.Clear();
                at.Clear();
                loaded = true;
                try { if (File.Exists(file)) File.Delete(file); } catch (Exception __ex) { AppLog.Catch("ppt", "课件页面缓存", __ex, LogLevel.Debug); }
            }
        }

        void Ensure()
        {
            if (loaded) return;
            loaded = true;
            try
            {
                if (!File.Exists(file)) return;
                var doc = JsonSerializer.Deserialize<DeckPageCacheFile>(File.ReadAllText(file, Encoding.UTF8));
                if (doc == null || doc.Entries == null) return;
                foreach (var e in doc.Entries)
                {
                    if (e == null || string.IsNullOrEmpty(e.Fp) || e.Pages == null || e.Pages.Count == 0) continue;
                    var deck = new DeckPages { Path = e.Path ?? "", Fingerprint = e.Fp };
                    foreach (var p in e.Pages)
                    {
                        if (p == null) continue;
                        deck.Pages.Add(new DeckPage { Text = p.T ?? "", Title = p.H ?? "" });
                    }
                    map[e.Fp] = deck;
                    if (!string.IsNullOrEmpty(e.At)
                        && DateTime.TryParse(e.At, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime t))
                    {
                        at[e.Fp] = t;
                    }
                }
            }
            catch (Exception __ex) { AppLog.Catch("ppt", "课件页面缓存", __ex, LogLevel.Debug); }
        }

        void PruneLocked()
        {
            if (map.Count <= MaxEntries) return;
            var drop = map.Keys
                .OrderBy(k => at.TryGetValue(k, out DateTime t) ? t : DateTime.MinValue)
                .Take(map.Count - MaxEntries)
                .ToList();
            foreach (var k in drop)
            {
                map.Remove(k);
                at.Remove(k);
            }
        }

        void SaveLocked()
        {
            try
            {
                Directory.CreateDirectory(dir);
                var doc = new DeckPageCacheFile();
                foreach (var kv in map)
                {
                    var e = new DeckPageCacheEntry
                    {
                        Fp = kv.Key,
                        Path = kv.Value.Path ?? "",
                        At = (at.TryGetValue(kv.Key, out DateTime t) ? t : DateTime.Now)
                            .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    };
                    foreach (var p in kv.Value.Pages)
                    {
                        e.Pages.Add(new DeckPageCachePage
                        {
                            T = Clip(p.Text, MaxTextChars),
                            H = Clip(p.Title, MaxTitleChars),
                        });
                    }
                    doc.Entries.Add(e);
                }
                string json = JsonSerializer.Serialize(doc);
                File.WriteAllText(temp, json, Encoding.UTF8);
                if (File.Exists(file)) File.Replace(temp, file, null);
                else File.Move(temp, file);
            }
            catch
            {
                // 缓存写不进去只是"下次没法对齐"，不该影响上课。
            }
        }

        static DeckPages Trim(DeckPages deck)
        {
            var copy = new DeckPages { Path = deck.Path, Fingerprint = deck.Fingerprint };
            foreach (var p in deck.Pages)
            {
                copy.Pages.Add(new DeckPage { Text = Clip(p.Text, MaxTextChars), Title = Clip(p.Title, MaxTitleChars) });
            }
            return copy;
        }

        static string Clip(string? s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s!.Length <= max ? s : s.Substring(0, max);
        }
    }

}
