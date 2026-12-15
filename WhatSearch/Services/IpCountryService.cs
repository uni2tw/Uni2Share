using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using NLog;
using WhatSearch.Utility;
using WhatSearch.Utilities;

namespace WhatSearch.Services
{
    public class IpCountryInfo
    {
        /// <summary>資料檔存在且讀得進來</summary>
        public bool Loaded { get; set; }
        /// <summary>資料檔產生的時間（本機時間）；沒有資料時是 null</summary>
        public DateTime? Updated { get; set; }
        public int V4Count { get; set; }
        public int V6Count { get; set; }
        /// <summary>正在更新中</summary>
        public bool Running { get; set; }
        /// <summary>最近一次更新失敗的原因；成功或還沒更新過是 null</summary>
        public string LastError { get; set; }
    }

    public interface IIpCountryService
    {
        /// <summary>IP 的國家碼（大寫兩碼，例如 TW）；內網／本機／查不到回傳 null</summary>
        string Lookup(string ip);
        /// <summary>是本機或內網位址（Lookup 對這類位址也回傳 null）</summary>
        bool IsPrivate(string ip);
        IpCountryInfo GetInfo();
        /// <summary>在背景開始更新資料；已經在更新中就回傳 false</summary>
        bool StartUpdate();
    }

    /// <summary>
    /// IP → 國家：用 DB-IP Lite 的國家資料（IP Geolocation by DB-IP，CC BY 4.0，https://db-ip.com，由 ip-location-db 以 CSV 公開）整理成 data/ip-country.json，
    /// 啟動時讀進記憶體，查詢只在本機做二分搜尋。這是地理位置的推測，不即時、也不保證每筆都對；只在管理者按「更新」時才去下載，不會自己定期更新。更新失敗會保留舊資料。
    /// 檔案格式：{ "updated": "...", "v4": [[起始位址(數字), "國碼"], ...], "v6": [["前 64 位元的十六進位，尾端的 0 省略", "國碼"], ...] }，
    /// 依起始位址排序，每一項管到下一項的起始位址之前；國碼是空字串表示這段沒有資料。IPv6 只精確到 /32（資料量太大，掃描器也很少走 IPv6）。
    /// </summary>
    public class IpCountryService : IIpCountryService
    {
        static ILogger logger = LogManager.GetCurrentClassLogger();
        static readonly object thisLock = new object();
        const string SourceV4 = "https://cdn.jsdelivr.net/npm/@ip-location-db/dbip-country/dbip-country-ipv4.csv";
        const string SourceV6 = "https://cdn.jsdelivr.net/npm/@ip-location-db/dbip-country/dbip-country-ipv6.csv";

        sealed class Table
        {
            public long[] Starts4 = new long[0];
            public string[] Codes4 = new string[0];
            public ulong[] Starts6 = new ulong[0];
            public string[] Codes6 = new string[0];
            public DateTime? Updated;
        }

        Table table;
        bool running;
        string lastError;

        static string DataPath()
        {
            return Helper.GetRelativePath("data", "ip-country.json");
        }

        Table GetTable()
        {
            Table t = table;
            if (t != null)
            {
                return t;
            }
            lock (thisLock)
            {
                if (table == null)
                {
                    table = LoadFile();
                }
                return table;
            }
        }

        static Table LoadFile()
        {
            Table t = new Table();
            try
            {
                string path = DataPath();
                if (File.Exists(path) == false)
                {
                    return t;
                }
                using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8)))
                {
                    JsonElement root = doc.RootElement;
                    JsonElement v;
                    DateTime updated;
                    if (root.TryGetProperty("updated", out v) && DateTime.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out updated))
                    {
                        t.Updated = updated.ToLocalTime();
                    }
                    if (root.TryGetProperty("v4", out v) && v.ValueKind == JsonValueKind.Array)
                    {
                        int n = v.GetArrayLength();
                        t.Starts4 = new long[n];
                        t.Codes4 = new string[n];
                        int i = 0;
                        foreach (JsonElement e in v.EnumerateArray())
                        {
                            t.Starts4[i] = e[0].GetInt64();
                            t.Codes4[i] = string.Intern(e[1].GetString() ?? "");
                            i++;
                        }
                    }
                    if (root.TryGetProperty("v6", out v) && v.ValueKind == JsonValueKind.Array)
                    {
                        int n = v.GetArrayLength();
                        t.Starts6 = new ulong[n];
                        t.Codes6 = new string[n];
                        int i = 0;
                        foreach (JsonElement e in v.EnumerateArray())
                        {
                            t.Starts6[i] = ulong.Parse(e[0].GetString().PadRight(16, '0'), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                            t.Codes6[i] = string.Intern(e[1].GetString() ?? "");
                            i++;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "讀取 ip-country.json 失敗，當作沒有資料");
                return new Table();
            }
            return t;
        }

        public string Lookup(string ip)
        {
            IPAddress addr;
            if (string.IsNullOrWhiteSpace(ip) || IPAddress.TryParse(ip.Trim(), out addr) == false)
            {
                return null;
            }
            if (addr.IsIPv4MappedToIPv6)
            {
                addr = addr.MapToIPv4();
            }
            if (IsPrivate(addr))
            {
                return null;
            }
            Table t = GetTable();
            string code;
            byte[] b = addr.GetAddressBytes();
            if (addr.AddressFamily == AddressFamily.InterNetwork)
            {
                long n = ((long)b[0] << 24) | ((long)b[1] << 16) | ((long)b[2] << 8) | b[3];
                int i = Array.BinarySearch(t.Starts4, n);
                if (i < 0)
                {
                    i = ~i - 1;
                }
                code = i >= 0 ? t.Codes4[i] : null;
            }
            else if (addr.AddressFamily == AddressFamily.InterNetworkV6)
            {
                ulong n = 0;
                for (int k = 0; k < 8; k++)
                {
                    n = (n << 8) | b[k];
                }
                int i = Array.BinarySearch(t.Starts6, n);
                if (i < 0)
                {
                    i = ~i - 1;
                }
                code = i >= 0 ? t.Codes6[i] : null;
            }
            else
            {
                return null;
            }
            return string.IsNullOrEmpty(code) ? null : code;
        }

        public bool IsPrivate(string ip)
        {
            IPAddress addr;
            if (string.IsNullOrWhiteSpace(ip) || IPAddress.TryParse(ip.Trim(), out addr) == false)
            {
                return false;
            }
            if (addr.IsIPv4MappedToIPv6)
            {
                addr = addr.MapToIPv4();
            }
            return IsPrivate(addr);
        }

        static bool IsPrivate(IPAddress addr)
        {
            if (IPAddress.IsLoopback(addr))
            {
                return true;
            }
            byte[] b = addr.GetAddressBytes();
            if (addr.AddressFamily == AddressFamily.InterNetwork)
            {
                return b[0] == 10
                    || b[0] == 0
                    || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                    || (b[0] == 192 && b[1] == 168)
                    || (b[0] == 169 && b[1] == 254)
                    || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
            }
            if (addr.AddressFamily == AddressFamily.InterNetworkV6)
            {
                return (b[0] & 0xFE) == 0xFC || (b[0] == 0xFE && (b[1] & 0xC0) == 0x80);
            }
            return false;
        }

        public IpCountryInfo GetInfo()
        {
            Table t = GetTable();
            return new IpCountryInfo
            {
                Loaded = t.Starts4.Length > 0 || t.Starts6.Length > 0,
                Updated = t.Updated,
                V4Count = t.Starts4.Length,
                V6Count = t.Starts6.Length,
                Running = running,
                LastError = lastError
            };
        }

        public bool StartUpdate()
        {
            lock (thisLock)
            {
                if (running)
                {
                    return false;
                }
                running = true;
                lastError = null;
            }
            Task.Run(async () =>
            {
                try
                {
                    await UpdateAsync();
                    logger.Info("IP 國家資料已更新");
                }
                catch (Exception ex)
                {
                    logger.Warn(ex, "IP 國家資料更新失敗，保留舊資料");
                    lastError = ex.Message;
                }
                finally
                {
                    running = false;
                }
            });
            return true;
        }

        sealed class Range4
        {
            public long Start;
            public long End; // 不含
            public string Code;
        }

        sealed class Range6
        {
            public ulong Start;
            public ulong End; // 不含；0 表示到最尾端
            public string Code;
        }

        async Task UpdateAsync()
        {
            List<Range4> v4 = new List<Range4>();
            List<Range6> v6 = new List<Range6>();
            using (HttpClient http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
            {
                await DownloadAsync(http, SourceV4, line => ParseLine(line, v4, null));
                await DownloadAsync(http, SourceV6, line => ParseLine(line, null, v6));
            }

            StringBuilder sb = new StringBuilder(2 * 1024 * 1024);
            int n4 = WriteV4(v4, sb, out string v4Json);
            int n6 = WriteV6(v6, out string v6Json);
            if (n4 < 1000)
            {
                throw new InvalidDataException("整理後的 IPv4 資料太少（" + n4 + " 段），不覆蓋舊資料");
            }
            string json = "{\"updated\":\"" + DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) + "\",\"v4\":" + v4Json + ",\"v6\":" + v6Json + "}";
            SafeFile.WriteAllTextAtomic(DataPath(), json);
            Table t = LoadFile();
            lock (thisLock)
            {
                table = t;
            }
        }

        static async Task DownloadAsync(HttpClient http, string url, Action<string> onLine)
        {
            using (HttpResponseMessage res = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                res.EnsureSuccessStatusCode();
                using (StreamReader reader = new StreamReader(await res.Content.ReadAsStreamAsync(), Encoding.UTF8))
                {
                    int lines = 0;
                    string line;
                    while ((line = await reader.ReadLineAsync()) != null)
                    {
                        onLine(line);
                        lines++;
                    }
                    if (lines < 1000)
                    {
                        throw new InvalidDataException("來源內容異常（幾乎沒有資料）：" + url);
                    }
                }
            }
        }

        static void ParseLine(string line, List<Range4> v4, List<Range6> v6)
        {
            // 起始位址,結束位址(含),國碼
            string[] f = line.Split(',');
            if (f.Length < 3 || f[2].Length != 2 || f[2] == "ZZ")
            {
                return;
            }
            IPAddress a, z;
            if (IPAddress.TryParse(f[0], out a) == false || IPAddress.TryParse(f[1], out z) == false || a.AddressFamily != z.AddressFamily)
            {
                return;
            }
            string code = f[2].ToUpperInvariant();
            byte[] b = a.GetAddressBytes();
            byte[] e = z.GetAddressBytes();
            if (a.AddressFamily == AddressFamily.InterNetwork && v4 != null)
            {
                long start = ((long)b[0] << 24) | ((long)b[1] << 16) | ((long)b[2] << 8) | b[3];
                long end = ((long)e[0] << 24) | ((long)e[1] << 16) | ((long)e[2] << 8) | e[3];
                v4.Add(new Range4 { Start = start, End = end + 1, Code = code });
            }
            else if (a.AddressFamily == AddressFamily.InterNetworkV6 && v6 != null)
            {
                ulong start = 0, end = 0;
                for (int k = 0; k < 8; k++)
                {
                    start = (start << 8) | b[k];
                    end = (end << 8) | e[k];
                }
                v6.Add(new Range6 { Start = start, End = unchecked(end + 1), Code = code });
            }
        }

        static int WriteV4(List<Range4> list, StringBuilder sb, out string json)
        {
            List<Range4> sorted = list.OrderBy(r => r.Start).ThenBy(r => r.End).ToList();
            List<KeyValuePair<long, string>> items = new List<KeyValuePair<long, string>>();
            long cursor = 0;
            string lastCode = null;
            foreach (Range4 r in sorted)
            {
                long start = Math.Max(r.Start, cursor);
                if (start >= r.End)
                {
                    continue;
                }
                if (start > cursor && lastCode != "")
                {
                    items.Add(new KeyValuePair<long, string>(cursor, ""));
                    lastCode = "";
                }
                if (lastCode != r.Code)
                {
                    items.Add(new KeyValuePair<long, string>(start, r.Code));
                    lastCode = r.Code;
                }
                cursor = r.End;
            }
            if (lastCode != "" && cursor < 4294967296L)
            {
                items.Add(new KeyValuePair<long, string>(cursor, ""));
            }
            sb.Clear();
            sb.Append('[');
            for (int i = 0; i < items.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }
                sb.Append('[').Append(items[i].Key).Append(",\"").Append(items[i].Value).Append("\"]");
            }
            sb.Append(']');
            json = sb.ToString();
            return items.Count;
        }

        /// <summary>前 64 位元轉十六進位，尾端的 0 省略（全 0 留一個 0）</summary>
        static string HexKey(ulong key)
        {
            string h = key.ToString("x16", CultureInfo.InvariantCulture).TrimEnd('0');
            return h.Length > 0 ? h : "0";
        }

        /// <summary>IPv6 只精確到 /32：在每個 /32 區塊的開頭取當時的國家，再把相鄰同國的合併（DB-IP 的 IPv6 切得很細，全留會有十幾 MB）</summary>
        static List<KeyValuePair<ulong, string>> Coarsen(List<KeyValuePair<ulong, string>> items)
        {
            const ulong unit = 1UL << 32;
            SortedSet<ulong> blocks = new SortedSet<ulong>();
            foreach (KeyValuePair<ulong, string> p in items)
            {
                ulong floor = p.Key / unit * unit;
                blocks.Add(floor);
                if (floor != p.Key && floor <= ulong.MaxValue - unit)
                {
                    blocks.Add(floor + unit);
                }
            }
            ulong[] keys = items.Select(p => p.Key).ToArray();
            List<KeyValuePair<ulong, string>> result = new List<KeyValuePair<ulong, string>>();
            string last = null;
            foreach (ulong block in blocks)
            {
                int i = Array.BinarySearch(keys, block);
                if (i < 0)
                {
                    i = ~i - 1;
                }
                string code = i >= 0 ? items[i].Value : "";
                if (code != last)
                {
                    result.Add(new KeyValuePair<ulong, string>(block, code));
                    last = code;
                }
            }
            return result;
        }

        static int WriteV6(List<Range6> list, out string json)
        {
            List<Range6> sorted = list.OrderBy(r => r.Start).ThenBy(r => r.End).ToList();
            List<KeyValuePair<ulong, string>> items = new List<KeyValuePair<ulong, string>>();
            bool haveCursor = false;
            ulong cursor = 0;
            string lastCode = null;
            foreach (Range6 r in sorted)
            {
                ulong start = r.Start;
                if (haveCursor && start < cursor)
                {
                    start = cursor;
                }
                if (r.End != 0 && start >= r.End)
                {
                    continue;
                }
                if (haveCursor && start > cursor && lastCode != "")
                {
                    items.Add(new KeyValuePair<ulong, string>(cursor, ""));
                    lastCode = "";
                }
                if (lastCode != r.Code)
                {
                    items.Add(new KeyValuePair<ulong, string>(start, r.Code));
                    lastCode = r.Code;
                }
                cursor = r.End;
                haveCursor = true;
            }
            if (haveCursor && lastCode != "" && cursor != 0)
            {
                items.Add(new KeyValuePair<ulong, string>(cursor, ""));
            }
            items = Coarsen(items);
            StringBuilder sb = new StringBuilder();
            sb.Append('[');
            for (int i = 0; i < items.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }
                sb.Append("[\"").Append(HexKey(items[i].Key)).Append("\",\"").Append(items[i].Value).Append("\"]");
            }
            sb.Append(']');
            json = sb.ToString();
            return items.Count;
        }
    }
}
