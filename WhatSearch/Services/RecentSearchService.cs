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
    /// <summary>「最近搜尋」的一筆</summary>
    public class RecentSearchEntry
    {
        [JsonPropertyName("q")] public string Query { get; set; }
        [JsonPropertyName("time")] public DateTime Time { get; set; }
    }

    public interface IRecentSearchService
    {
        /// <summary>記一筆：相同的字（不分大小寫）只留一筆，移到最前面；超過上限的舊紀錄捨棄</summary>
        void Record(string member, string query);
        /// <summary>這位會員的最近搜尋，最新的在前</summary>
        List<RecentSearchEntry> Get(string member);
        /// <summary>移除一筆，回傳有沒有移除</summary>
        bool Remove(string member, string query);
        /// <summary>清掉這位會員全部的最近搜尋</summary>
        void Clear(string member);
        /// <summary>整理使用者輸入的字：連續空白合成一個、去頭尾；空的或太長回傳 null</summary>
        string Normalize(string query);
    }

    /// <summary>每位會員的最近搜尋，存在 data/userData/searches.json（{ 會員: [{ q, time }, ...] }），最新的在前</summary>
    public class RecentSearchService : IRecentSearchService
    {
        public const int MaxEntries = 10;
        public const int MaxLength = 60;
        static ILogger logger = LogManager.GetCurrentClassLogger();
        static readonly object thisLock = new object();
        Dictionary<string, List<RecentSearchEntry>> cache;

        static string DataPath()
        {
            return Helper.GetRelativePath("data", "userData", "searches.json");
        }

        Dictionary<string, List<RecentSearchEntry>> Load()
        {
            if (cache != null)
            {
                return cache;
            }
            cache = new Dictionary<string, List<RecentSearchEntry>>(StringComparer.Ordinal);
            try
            {
                string path = DataPath();
                if (File.Exists(path))
                {
                    var loaded = JsonHelper.Deserialize<Dictionary<string, List<RecentSearchEntry>>>(File.ReadAllText(path));
                    if (loaded != null)
                    {
                        cache = loaded;
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "讀取 searches.json 失敗，以空白資料開始");
            }
            return cache;
        }

        void Save()
        {
            try
            {
                SafeFile.WriteAllTextAtomic(DataPath(), JsonHelper.Serialize(cache, indented: true));
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "寫入 searches.json 失敗");
            }
        }

        public string Normalize(string query)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return null;
            }
            string text = string.Join(" ", query.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
            if (text.Length == 0 || text.Length > MaxLength || text.Any(char.IsControl))
            {
                return null;
            }
            return text;
        }

        public void Record(string member, string query)
        {
            string text = Normalize(query);
            if (string.IsNullOrEmpty(member) || text == null)
            {
                return;
            }
            lock (thisLock)
            {
                var all = Load();
                List<RecentSearchEntry> list;
                if (all.TryGetValue(member, out list) == false)
                {
                    list = new List<RecentSearchEntry>();
                    all[member] = list;
                }
                list.RemoveAll(e => string.Equals(e.Query, text, StringComparison.OrdinalIgnoreCase));
                list.Insert(0, new RecentSearchEntry { Query = text, Time = DateTime.Now });
                if (list.Count > MaxEntries)
                {
                    list.RemoveRange(MaxEntries, list.Count - MaxEntries);
                }
                Save();
            }
        }

        public List<RecentSearchEntry> Get(string member)
        {
            lock (thisLock)
            {
                List<RecentSearchEntry> list;
                if (string.IsNullOrEmpty(member) || Load().TryGetValue(member, out list) == false)
                {
                    return new List<RecentSearchEntry>();
                }
                return list.ToList();
            }
        }

        public bool Remove(string member, string query)
        {
            string text = Normalize(query);
            lock (thisLock)
            {
                List<RecentSearchEntry> list;
                if (string.IsNullOrEmpty(member) || text == null || Load().TryGetValue(member, out list) == false)
                {
                    return false;
                }
                bool removed = list.RemoveAll(e => string.Equals(e.Query, text, StringComparison.OrdinalIgnoreCase)) > 0;
                if (removed)
                {
                    Save();
                }
                return removed;
            }
        }

        public void Clear(string member)
        {
            lock (thisLock)
            {
                var all = Load();
                if (string.IsNullOrEmpty(member) || all.Remove(member) == false)
                {
                    return;
                }
                Save();
            }
        }
    }
}
