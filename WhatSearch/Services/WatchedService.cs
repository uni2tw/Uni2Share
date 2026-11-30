using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using NLog;
using WhatSearch.Utility;
using WhatSearch.Utilities;

namespace WhatSearch.Services
{
    /// <summary>「最近看過」的一筆：以作品（動畫資料夾）為單位，沒有作品資料夾的單支影片就以檔案為單位</summary>
    public class WatchedEntry
    {
        /// <summary>作品 key：動畫資料夾的 id；單支影片是檔案 id</summary>
        [JsonPropertyName("key")] public string Key { get; set; }
        /// <summary>最後看的那支影片檔的 id</summary>
        [JsonPropertyName("file")] public string FileId { get; set; }
        /// <summary>作品名稱（動畫資料夾名稱；單支影片是檔名不含副檔名）</summary>
        [JsonPropertyName("work")] public string Work { get; set; }
        /// <summary>最後看的那支影片的檔名</summary>
        [JsonPropertyName("title")] public string Title { get; set; }
        /// <summary>目前進度（秒）；看完為 0</summary>
        [JsonPropertyName("t")] public int Seconds { get; set; }
        /// <summary>總長（秒）</summary>
        [JsonPropertyName("d")] public int Duration { get; set; }
        /// <summary>1 = 這集已看完</summary>
        [JsonPropertyName("w")] public int Done { get; set; }
        [JsonPropertyName("time")] public DateTime Time { get; set; }
    }

    public interface IWatchedService
    {
        /// <summary>記一筆：同一部作品只留一筆，移到最前面；超過上限的舊紀錄捨棄</summary>
        void Record(string member, WatchedEntry entry);
        /// <summary>這位會員的紀錄，最新的在前</summary>
        List<WatchedEntry> Get(string member);
        /// <summary>移除一部作品的紀錄，回傳有沒有移除</summary>
        bool Remove(string member, string key);
    }

    /// <summary>每位會員最近看過的影片／動畫，存在 data/userData/watched.json（{ 會員: [紀錄, ...] }），最新的在前</summary>
    public class WatchedService : IWatchedService
    {
        public const int MaxEntries = 30;
        static ILogger logger = LogManager.GetCurrentClassLogger();
        static readonly object thisLock = new object();
        Dictionary<string, List<WatchedEntry>> cache;

        static string DataPath()
        {
            return Helper.GetRelativePath("data", "userData", "watched.json");
        }

        Dictionary<string, List<WatchedEntry>> Load()
        {
            if (cache != null)
            {
                return cache;
            }
            cache = new Dictionary<string, List<WatchedEntry>>(StringComparer.Ordinal);
            try
            {
                string path = DataPath();
                if (File.Exists(path))
                {
                    var loaded = JsonHelper.Deserialize<Dictionary<string, List<WatchedEntry>>>(File.ReadAllText(path));
                    if (loaded != null)
                    {
                        cache = loaded;
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "讀取 watched.json 失敗，以空白資料開始");
            }
            return cache;
        }

        void Save()
        {
            SafeFile.WriteAllTextAtomic(DataPath(), JsonHelper.Serialize(cache, indented: true));
        }

        public void Record(string member, WatchedEntry entry)
        {
            if (string.IsNullOrEmpty(member) || entry == null || string.IsNullOrEmpty(entry.Key) || string.IsNullOrEmpty(entry.FileId))
            {
                return;
            }
            lock (thisLock)
            {
                var all = Load();
                List<WatchedEntry> list;
                if (all.TryGetValue(member, out list) == false)
                {
                    list = new List<WatchedEntry>();
                    all[member] = list;
                }
                list.RemoveAll(e => string.Equals(e.Key, entry.Key, StringComparison.Ordinal));
                entry.Time = DateTime.Now;
                list.Insert(0, entry);
                if (list.Count > MaxEntries)
                {
                    list.RemoveRange(MaxEntries, list.Count - MaxEntries);
                }
                try
                {
                    Save();
                }
                catch (Exception ex)
                {
                    logger.Warn(ex, "寫入 watched.json 失敗");
                }
            }
        }

        public List<WatchedEntry> Get(string member)
        {
            lock (thisLock)
            {
                List<WatchedEntry> list;
                if (string.IsNullOrEmpty(member) || Load().TryGetValue(member, out list) == false)
                {
                    return new List<WatchedEntry>();
                }
                return list.ToList();
            }
        }

        public bool Remove(string member, string key)
        {
            lock (thisLock)
            {
                List<WatchedEntry> list;
                if (string.IsNullOrEmpty(member) || Load().TryGetValue(member, out list) == false)
                {
                    return false;
                }
                bool removed = list.RemoveAll(e => string.Equals(e.Key, key, StringComparison.Ordinal)) > 0;
                if (removed)
                {
                    try
                    {
                        Save();
                    }
                    catch (Exception ex)
                    {
                        logger.Warn(ex, "寫入 watched.json 失敗");
                    }
                }
                return removed;
            }
        }
    }
}
