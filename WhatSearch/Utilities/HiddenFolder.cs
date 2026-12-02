using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WhatSearch.Core;

namespace WhatSearch.Services
{
    /// <summary>
    /// 隱藏資料夾：名稱以 . 或 $ 開頭、或帶有 Windows「隱藏」屬性的資料夾（例如 .backup）。列表不列出、搜尋不建索引、監看與新上架不處理，
    /// 而且不能用網址或 id 取用（含管理者）：路徑轉換（PathUtility.TryGetAbsolutePath）會把它當成找不到。
    /// 用途是放備份檔，例如轉檔前的原檔。程式自己用磁碟路徑讀寫（例如轉檔搬進 .backup）不受影響。
    /// </summary>
    public static class HiddenFolder
    {
        /// <summary>系統自動備份（例如 MKV 轉檔前的原檔）固定放的資料夾名稱</summary>
        public const string BackupName = ".backup";

        public static bool IsHiddenName(string name)
        {
            return string.IsNullOrEmpty(name) == false && (name[0] == '.' || name[0] == '$');
        }

        /// <summary>資料夾是否為隱藏資料夾：名稱以 . 或 $ 開頭，或帶有 Windows 隱藏屬性（DirectoryInfo 列舉時屬性已經讀好，不用再多一次磁碟存取）</summary>
        public static bool IsHiddenDir(DirectoryInfo dir)
        {
            if (IsHiddenName(dir.Name))
            {
                return true;
            }
            try
            {
                return (dir.Attributes & FileAttributes.Hidden) != 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // 祖先資料夾的「隱藏屬性」查詢結果短暫快取（串流會一直送 Range 請求，不要每次都對每一層做磁碟存取）
        static readonly ConcurrentDictionary<string, KeyValuePair<bool, long>> attrCache = new ConcurrentDictionary<string, KeyValuePair<bool, long>>(StringComparer.OrdinalIgnoreCase);
        const long AttrCacheMs = 30000;

        static bool HasHiddenAttr(string path, bool useCache)
        {
            long now = Environment.TickCount64;
            KeyValuePair<bool, long> hit;
            if (useCache && attrCache.TryGetValue(path, out hit) && now - hit.Value < AttrCacheMs)
            {
                return hit.Key;
            }
            bool hidden = false;
            try
            {
                FileAttributes a = File.GetAttributes(path);
                hidden = (a & FileAttributes.Directory) != 0 && (a & FileAttributes.Hidden) != 0;
            }
            catch (Exception)
            {
                // 不存在或讀不到：當作不隱藏，由後面的流程回報找不到
            }
            if (useCache)
            {
                if (attrCache.Count > 5000)
                {
                    attrCache.Clear();
                }
                attrCache[path] = new KeyValuePair<bool, long>(hidden, now);
            }
            return hidden;
        }

        /// <summary>
        /// 這個路徑不能對外取用：在隱藏資料夾裡面，或它本身就是隱藏資料夾（名稱以 . 或 $ 開頭，或帶 Windows 隱藏屬性）。
        /// 只檢查分享根底下的各層；分享根本身與它的上層不算。檔案本身的隱藏屬性不看（列表本來就不列出隱藏檔案）
        /// </summary>
        public static bool IsBlockedPath(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath))
            {
                return false;
            }
            if (IsHiddenPath(fullPath))
            {
                return true;
            }
            string root = null;
            foreach (var sf in Ioc.GetConfig().Folders)
            {
                string p = (sf.Path ?? string.Empty).TrimEnd('\\', '/');
                if (p.Length > 0 && fullPath.Length > p.Length && fullPath.StartsWith(p, StringComparison.OrdinalIgnoreCase)
                    && (fullPath[p.Length] == '\\' || fullPath[p.Length] == '/'))
                {
                    root = p;
                    break;
                }
            }
            if (root == null)
            {
                return false;
            }
            string cur = fullPath.TrimEnd('\\', '/');
            bool self = true;
            while (cur != null && cur.Length > root.Length)
            {
                // 路徑本身每次都實際讀一次（可能是剛改過屬性的資料夾或檔案）；上層資料夾用短暫快取
                if (HasHiddenAttr(cur, useCache: self == false))
                {
                    return true;
                }
                self = false;
                cur = Path.GetDirectoryName(cur);
            }
            return false;
        }

        /// <summary>
        /// 這個路徑在隱藏資料夾裡面，或它本身就是隱藏資料夾（只看名稱，不看 Windows 隱藏屬性；索引與監看用）。
        /// 只看分享根底下的路徑（分享根本身的上層路徑有 . 或 $ 開頭的資料夾不算）；檔案本身的名稱不算，所以 .gitignore 這類檔案不受影響
        /// </summary>
        public static bool IsHiddenPath(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath))
            {
                return false;
            }
            string rel;
            if (PathUtility.TryGetRelPath(fullPath, out rel) == false)
            {
                return false;
            }
            // segs[0] 是分享根的名稱；最後一段是檔案或資料夾本身，只有它是資料夾時才檢查
            string[] segs = rel.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 1; i < segs.Length - 1; i++)
            {
                if (IsHiddenName(segs[i]))
                {
                    return true;
                }
            }
            return segs.Length > 1 && IsHiddenName(segs[segs.Length - 1]) && Directory.Exists(fullPath);
        }
    }
}
