using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

using ClassSoftwareHub.Desktop.Core;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    public sealed partial class PageDwell
    {
        // ------------------------------------------------------------------ disk

        sealed class Wire
        {
            public int Version { get; set; }
            public Dictionary<string, DeckDwell> Decks { get; set; } = new Dictionary<string, DeckDwell>();
        }

        void ReadFromDisk()
        {
            if (!File.Exists(fileName)) return;
            try
            {
                string json = File.ReadAllText(fileName, Encoding.UTF8);
                var wire = JsonSerializer.Deserialize<Wire>(json, Options);
                if (wire == null || wire.Decks == null) return;

                var loaded = new Dictionary<string, DeckDwell>(StringComparer.Ordinal);
                foreach (var kv in wire.Decks)
                {
                    string key = (kv.Key ?? "").Trim();
                    if (key.Length == 0) continue;
                    var deck = SanitizeDeck(key, kv.Value);
                    if (deck != null) loaded[key] = deck;
                }
                lock (sync) decks = loaded;
            }
            catch (Exception ex)
            {
                // 坏文件不能一上来就覆盖：先改名留档，再空着开始（和 Ledger.Load 一个思路）。
                string why = ex.GetType().Name + " " + ex.Message;
                try
                {
                    File.Move(fileName, fileName + ".corrupt-"
                        + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
                }
                catch (Exception __ex) { AppLog.Catch("ppt", "PageDwell.Disk", __ex, LogLevel.Debug); }
                lock (sync) lastError = "read: " + why;
                WriteLog("dwell load failed (" + why + "), starting empty");
            }
        }

        /// <summary>读到的每一份课件都洗一遍：页号/秒数/次数为脏的直接丢，空壳课件不留。</summary>
        static DeckDwell? SanitizeDeck(string key, DeckDwell? deck)
        {
            if (deck == null) return null;
            var pages = new Dictionary<int, DwellPage>();
            if (deck.Pages != null)
            {
                foreach (var kv in deck.Pages)
                {
                    int pageNo = kv.Key;
                    var p = kv.Value;
                    if (pageNo <= 0 || p == null) continue;
                    int seconds = p.Seconds;
                    if (seconds <= 0) continue;                       // 负秒/0 秒 = 脏数据
                    if (seconds > MaxPageSeconds) seconds = MaxPageSeconds;
                    int visits = p.Visits;
                    if (visits <= 0) visits = 1;                      // 有秒数没次数：当成停过 1 次
                    if (visits > MaxPageVisits) visits = MaxPageVisits;
                    if (pages.Count >= MaxPagesPerDeck && !pages.ContainsKey(pageNo)) break;
                    pages[pageNo] = new DwellPage { Seconds = seconds, Visits = visits };
                }
            }
            if (pages.Count == 0) return null;                        // 一页有效停留都没有，不留空壳

            deck.Pages = pages;
            if (deck.Sessions < 0) deck.Sessions = 0;
            deck.Subject = (deck.Subject ?? "").Trim();
            deck.Name = string.IsNullOrEmpty(deck.Name) ? Ledger.DisplayName(key) : deck.Name.Trim();
            deck.UpdatedAt = deck.UpdatedAt ?? "";
            return deck;
        }

        /// <summary>最多留 MaxDecks 份：丢最久没用的那份（UpdatedAt 是 yyyy-MM-dd HH:mm:ss，直接比字符串）。</summary>
        void TrimDecksLocked()
        {
            if (decks.Count <= MaxDecks) return;
            while (decks.Count > MaxDecks)
            {
                string? oldestKey = null;
                string oldestAt = "";
                string oldestName = "";
                foreach (var kv in decks)
                {
                    string at = kv.Value == null ? "" : (kv.Value.UpdatedAt ?? "");
                    string nm = kv.Value == null ? "" : (kv.Value.Name ?? "");
                    if (oldestKey == null
                        || string.CompareOrdinal(at, oldestAt) < 0
                        || (at == oldestAt && string.CompareOrdinal(nm, oldestName) < 0))
                    {
                        oldestKey = kv.Key;
                        oldestAt = at;
                        oldestName = nm;
                    }
                }
                if (oldestKey == null) break;
                decks.Remove(oldestKey);
            }
        }

        static int CompareRecent(DeckDwell a, DeckDwell b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a == null) return 1;
            if (b == null) return -1;
            int c = string.CompareOrdinal(b.UpdatedAt ?? "", a.UpdatedAt ?? "");
            if (c != 0) return c;
            return string.CompareOrdinal(a.Name ?? "", b.Name ?? "");
        }

        static DeckDwell Clone(DeckDwell src)
        {
            var copy = new DeckDwell
            {
                Subject = src.Subject ?? "",
                Name = src.Name ?? "",
                UpdatedAt = src.UpdatedAt ?? "",
                Sessions = src.Sessions
            };
            if (src.Pages != null)
                foreach (var kv in src.Pages)
                {
                    if (kv.Value == null) continue;
                    copy.Pages[kv.Key] = new DwellPage { Seconds = kv.Value.Seconds, Visits = kv.Value.Visits };
                }
            return copy;
        }

        void WriteLog(string message)
        {
            try { if (log != null) log(message); } catch (Exception __ex) { AppLog.Catch("ppt", "PageDwell.Disk", __ex, LogLevel.Debug); }
        }
    }
}
