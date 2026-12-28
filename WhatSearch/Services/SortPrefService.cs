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
    public class SortPrefEntry
    {
        [JsonPropertyName("folder")]
        public string Folder { get; set; }
        [JsonPropertyName("sort")]
        public string Sort { get; set; }
    }

    public interface ISortPrefService
    {
        /// <summary>這位會員在這個資料夾選的排序；沒選過回傳 null</summary>
        string Get(string member, string folder);
        /// <summary>記下選擇（含「預設」，之後匯入才不會被別台裝置的舊值蓋掉）；參數不合法回傳 false</summary>
        bool Set(string member, string folder, string sort);
        /// <summary>匯入瀏覽器原本記的選擇：只補還沒有的資料夾。回傳這些資料夾目前生效的排序</summary>
        Dictionary<string, string> Import(string member, IDictionary<string, string> items);
        /// <summary>整份移除某個會員的排序偏好（刪除會員時用）</summary>
        void RemoveMember(string member);
    }

    /// <summary>
    /// 會員各資料夾的排序方式，存在 data/userData/sortprefs.json，格式 { 會員名稱: [{ folder, sort }…] }（越後面越新）。
    /// folder 是資料夾的相對路徑（與 api/folder 回傳的 url 相同），資料夾改名後就對不上。
    /// </summary>
    public class SortPrefService : ISortPrefService
    {
        public const int MaxPerMember = 300;
        const int MaxFolderLength = 1000;
        static readonly string[] ValidSorts = { "default", "name", "time_desc", "time_asc", "rating_desc", "rating_asc" };

        static ILogger logger = LogManager.GetCurrentClassLogger();
        readonly object gate = new object();
        Dictionary<string, List<SortPrefEntry>> cache;

        static string DataPath()
        {
            return Helper.GetRelativePath("data", "userData", "sortprefs.json");
        }

        // 呼叫端已持有 gate
        Dictionary<string, List<SortPrefEntry>> Load()
        {
            if (cache != null)
            {
                return cache;
            }
            cache = new Dictionary<string, List<SortPrefEntry>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string path = DataPath();
                if (File.Exists(path))
                {
                    var loaded = JsonHelper.Deserialize<Dictionary<string, List<SortPrefEntry>>>(File.ReadAllText(path));
                    if (loaded != null)
                    {
                        foreach (var kv in loaded)
                        {
                            cache[kv.Key] = kv.Value ?? new List<SortPrefEntry>();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "讀取 sortprefs.json 失敗，以空白資料開始");
            }
            return cache;
        }

        // 呼叫端已持有 gate
        void Save()
        {
            SafeFile.WriteAllTextAtomic(DataPath(), JsonHelper.Serialize(cache, indented: true));
        }

        static bool IsValid(string folder, string sort)
        {
            return string.IsNullOrEmpty(folder) == false && folder.Length <= MaxFolderLength && ValidSorts.Contains(sort);
        }

        static SortPrefEntry Find(List<SortPrefEntry> list, string folder)
        {
            return list.FirstOrDefault(e => string.Equals(e.Folder, folder, StringComparison.OrdinalIgnoreCase));
        }

        List<SortPrefEntry> ListOf(string member)
        {
            var all = Load();
            if (all.TryGetValue(member, out List<SortPrefEntry> list) == false)
            {
                list = new List<SortPrefEntry>();
                all[member] = list;
            }
            return list;
        }

        public string Get(string member, string folder)
        {
            if (string.IsNullOrEmpty(member) || string.IsNullOrEmpty(folder))
            {
                return null;
            }
            lock (gate)
            {
                return Load().TryGetValue(member, out List<SortPrefEntry> list) ? Find(list, folder)?.Sort : null;
            }
        }

        public bool Set(string member, string folder, string sort)
        {
            if (string.IsNullOrEmpty(member) || IsValid(folder, sort) == false)
            {
                return false;
            }
            lock (gate)
            {
                List<SortPrefEntry> list = ListOf(member);
                SortPrefEntry old = Find(list, folder);
                if (old != null)
                {
                    list.Remove(old);
                }
                list.Add(new SortPrefEntry { Folder = folder, Sort = sort });
                if (list.Count > MaxPerMember)
                {
                    list.RemoveRange(0, list.Count - MaxPerMember);
                }
                Save();
                return true;
            }
        }

        public Dictionary<string, string> Import(string member, IDictionary<string, string> items)
        {
            var result = new Dictionary<string, string>();
            if (string.IsNullOrEmpty(member) || items == null)
            {
                return result;
            }
            lock (gate)
            {
                List<SortPrefEntry> list = ListOf(member);
                bool changed = false;
                foreach (var pair in items.Take(MaxPerMember))
                {
                    if (IsValid(pair.Key, pair.Value) == false)
                    {
                        continue;
                    }
                    SortPrefEntry old = Find(list, pair.Key);
                    if (old == null && list.Count < MaxPerMember)
                    {
                        old = new SortPrefEntry { Folder = pair.Key, Sort = pair.Value };
                        list.Add(old);
                        changed = true;
                    }
                    if (old != null)
                    {
                        result[pair.Key] = old.Sort;
                    }
                }
                if (changed)
                {
                    Save();
                }
                return result;
            }
        }

        public void RemoveMember(string member)
        {
            if (string.IsNullOrEmpty(member))
            {
                return;
            }
            lock (gate)
            {
                if (Load().Remove(member))
                {
                    Save();
                }
            }
        }
    }
}
