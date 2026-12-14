using System;
using System.Text.RegularExpressions;

namespace WhatSearch.Utilities
{
    /// <summary>
    /// 從電影資料夾的名稱取出「片名」與「年份」，給 TMDB 找圖用。
    /// 名稱的樣子不固定，所以用寬鬆的規則：括號裡的年份（鐵達尼號 (1997)）優先，其次是名稱結尾的年份，
    /// 再來是上一層資料夾剛好是 4 位數年份（Movie\1997\鐵達尼號）；點號或底線分隔的名稱（Titanic.1997.1080p.BluRay）會在年份、畫質標記前截斷。
    /// 取不到年份就只用片名搜尋。
    /// </summary>
    public static class MovieNameParser
    {
        static readonly Regex BracketYear = new Regex(@"[\(（\[【]\s*((?:19|20)\d{2})\s*[\)）\]】]", RegexOptions.Compiled);
        static readonly Regex TrailingYear = new Regex(@"^(.*?\S)[\s\.\-_]+((?:19|20)\d{2})\s*$", RegexOptions.Compiled);
        static readonly Regex DottedYear = new Regex(@"(?<![0-9])((?:19|20)\d{2})(?![0-9])", RegexOptions.Compiled);
        static readonly Regex QualityTag = new Regex(@"\b(?:480p|576p|720p|1080p|1080i|2160p|4k|uhd|blu-?ray|bdrip|brrip|web-?dl|webrip|hdtv|dvdrip|remux|x264|x265|h\.?264|h\.?265|hevc)\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        static readonly Regex BracketGroup = new Regex(@"[\[【][^\]】]*[\]】]", RegexOptions.Compiled);
        static readonly Regex ParentYear = new Regex(@"^\s*((?:19|20)\d{2})\s*$", RegexOptions.Compiled);
        static readonly Regex Spaces = new Regex(@"\s+", RegexOptions.Compiled);
        static readonly Regex KeywordYear = new Regex(@"^(.*?\S)[\s\(（\[【]+((?:19|20)\d{2})[\)）\]】]?\s*$", RegexOptions.Compiled);

        /// <summary>資料夾名稱 → 片名與年份；parentName 是上一層資料夾名稱（可為 null），年份取不到時才看它</summary>
        public static void Parse(string folderName, string parentName, out string title, out int? year)
        {
            title = string.Empty;
            year = null;
            string name = (folderName ?? string.Empty).Trim();
            if (name.Length == 0)
            {
                return;
            }
            // 沒有空白、用點或底線分隔的名稱（Titanic.1997.1080p.BluRay）：先換成空白
            if (name.IndexOf(' ') < 0 && (name.IndexOf('.') >= 0 || name.IndexOf('_') >= 0))
            {
                name = name.Replace('.', ' ').Replace('_', ' ');
            }

            Match m = BracketYear.Match(name);
            if (m.Success)
            {
                year = int.Parse(m.Groups[1].Value);
                name = name.Remove(m.Index, m.Length);
            }
            else if ((m = TrailingYear.Match(name)).Success)
            {
                year = int.Parse(m.Groups[2].Value);
                name = m.Groups[1].Value;
            }
            else
            {
                // 名稱中間的年份（Titanic 1997 1080p）：年份前面有字才當成年份，並丟掉年份之後的部分
                MatchCollection all = DottedYear.Matches(name);
                foreach (Match d in all)
                {
                    if (d.Index > 0 && name.Substring(0, d.Index).Trim().Length > 0)
                    {
                        year = int.Parse(d.Groups[1].Value);
                        name = name.Substring(0, d.Index);
                        break;
                    }
                }
            }
            // 方括號裡的是壓制組、畫質之類的標記（[Group]、[1080p]），不是片名
            name = BracketGroup.Replace(name, " ");
            // 畫質、編碼之類的標記之後都不是片名
            Match q = QualityTag.Match(name);
            if (q.Success && q.Index > 0)
            {
                name = name.Substring(0, q.Index);
            }
            name = Spaces.Replace(name.Trim(' ', '.', '-', '_', '[', ']', '(', ')', '（', '）', '【', '】'), " ");
            if (name.Length == 0)
            {
                name = (folderName ?? string.Empty).Trim();
            }
            title = name;

            if (year == null && string.IsNullOrEmpty(parentName) == false)
            {
                Match p = ParentYear.Match(parentName);
                if (p.Success)
                {
                    year = int.Parse(p.Groups[1].Value);
                }
            }
        }

        /// <summary>片名與年份 → 搜尋框裡的預設文字（鐵達尼號 1997）</summary>
        public static string BuildKeyword(string title, int? year)
        {
            return year.HasValue ? (title + " " + year.Value).Trim() : (title ?? string.Empty).Trim();
        }

        /// <summary>搜尋框的文字 → 片名與年份：結尾是 4 位數年份（可以有括號）而且前面還有字，才當成年份；整串就是年份（例如電影《2012》）算片名</summary>
        public static void ParseKeyword(string keyword, out string title, out int? year)
        {
            title = (keyword ?? string.Empty).Trim();
            year = null;
            Match m = KeywordYear.Match(title);
            if (m.Success)
            {
                title = m.Groups[1].Value.Trim();
                year = int.Parse(m.Groups[2].Value);
            }
        }
    }
}
