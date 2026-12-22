using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using NLog;
using WhatSearch.Core;
using WhatSearch.Utility;
using WhatSearch.Utilities;

namespace WhatSearch.Services
{
    /// <summary>黑名單的一筆規則</summary>
    public class BlacklistEntry
    {
        /// <summary>規則：單一 IP（1.2.3.4）、CIDR（45.144.52.0/24）或含 * 的萬用字元（45.144.*、2402:7500:*）；存的是整理過的小寫寫法</summary>
        [JsonPropertyName("pattern")] public string Pattern { get; set; }
        [JsonPropertyName("note")] public string Note { get; set; }
        /// <summary>加入時間（UTC 毫秒）</summary>
        [JsonPropertyName("added")] public long Added { get; set; }
        [JsonPropertyName("addedBy")] public string AddedBy { get; set; }
        /// <summary>擋掉的連線次數</summary>
        [JsonPropertyName("hits")] public long Hits { get; set; }
        /// <summary>最後一次擋掉的時間（UTC 毫秒）；0 = 還沒擋過</summary>
        [JsonPropertyName("last")] public long Last { get; set; }
    }

    public interface IBlacklistService
    {
        /// <summary>目前有幾筆規則（沒有規則時攔截程序直接放行，不用解析 IP）</summary>
        int Count { get; }
        /// <summary>這個 IP 是不是被黑名單擋住；本機（127.0.0.1、::1）永遠不擋。擋住時順便記一次次數</summary>
        bool IsBlockedAndRecord(string ip);
        /// <summary>只問符不符合，不記次數（給管理頁標示「已封鎖」）</summary>
        bool IsBlocked(string ip);
        List<BlacklistEntry> GetAll();
        /// <summary>加一筆規則。失敗回傳 false 並說明原因；currentIp 是管理者目前的連線 IP，規則若涵蓋到它就拒絕（避免把自己鎖在外面）</summary>
        bool TryAdd(string pattern, string note, string by, string currentIp, out string message);
        bool Remove(string pattern);
        /// <summary>把還沒寫檔的擋住次數存起來（正常關閉時呼叫）</summary>
        void Flush();
    }

    /// <summary>
    /// IP 黑名單：規則存在 data/blacklist.json，管理者在「異常請求」頁新增／移除，立即生效；符合的連線由 BlacklistMiddleware 回 403。
    /// 擋住的次數與最後時間只在記憶體累加，最多每 10 秒寫檔一次（正常關閉時補存）。
    /// </summary>
    public class BlacklistService : IBlacklistService
    {
        const int MaxPatternLength = 45;
        const int MaxNoteLength = 100;
        const int MaxEntries = 2000;
        const long SaveIntervalMs = 10 * 1000;
        static ILogger logger = LogManager.GetCurrentClassLogger();
        static readonly object thisLock = new object();

        sealed class Rule
        {
            public BlacklistEntry Entry;
            public Func<IPAddress, bool> Match;
        }

        List<Rule> rules;
        bool dirty;
        long lastSave;

        static string DataPath()
        {
            return Helper.GetRelativePath("data", "blacklist.json");
        }

        List<Rule> Load()
        {
            if (rules != null)
            {
                return rules;
            }
            rules = new List<Rule>();
            try
            {
                string path = DataPath();
                if (File.Exists(path))
                {
                    List<BlacklistEntry> list = JsonHelper.Deserialize<List<BlacklistEntry>>(File.ReadAllText(path));
                    if (list != null)
                    {
                        foreach (BlacklistEntry e in list)
                        {
                            string normalized;
                            Func<IPAddress, bool> match;
                            string error;
                            if (e != null && TryCompile(e.Pattern, out normalized, out match, out error))
                            {
                                e.Pattern = normalized;
                                rules.Add(new Rule { Entry = e, Match = match });
                            }
                            else
                            {
                                logger.Warn("blacklist.json 有無法解析的規則，已略過：{0}", e == null ? "(null)" : e.Pattern);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "讀取 blacklist.json 失敗，以空白名單開始");
            }
            return rules;
        }

        void Save()
        {
            try
            {
                SafeFile.WriteAllTextAtomic(DataPath(), JsonHelper.Serialize(rules.Select(r => r.Entry).ToList(), indented: true));
                dirty = false;
                lastSave = Environment.TickCount64;
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "寫入 blacklist.json 失敗");
            }
        }

        public int Count
        {
            get
            {
                lock (thisLock)
                {
                    return Load().Count;
                }
            }
        }

        static IPAddress Parse(string ip)
        {
            IPAddress addr;
            if (string.IsNullOrWhiteSpace(ip) || IPAddress.TryParse(ip.Trim(), out addr) == false)
            {
                return null;
            }
            return addr.IsIPv4MappedToIPv6 ? addr.MapToIPv4() : addr;
        }

        public bool IsBlockedAndRecord(string ip)
        {
            IPAddress addr = Parse(ip);
            if (addr == null || IPAddress.IsLoopback(addr))
            {
                return false;
            }
            lock (thisLock)
            {
                foreach (Rule r in Load())
                {
                    if (r.Match(addr))
                    {
                        r.Entry.Hits++;
                        r.Entry.Last = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        dirty = true;
                        if (Environment.TickCount64 - lastSave > SaveIntervalMs)
                        {
                            Save();
                        }
                        return true;
                    }
                }
            }
            return false;
        }

        public bool IsBlocked(string ip)
        {
            IPAddress addr = Parse(ip);
            if (addr == null || IPAddress.IsLoopback(addr))
            {
                return false;
            }
            lock (thisLock)
            {
                return Load().Any(r => r.Match(addr));
            }
        }

        public List<BlacklistEntry> GetAll()
        {
            lock (thisLock)
            {
                return Load().Select(r => r.Entry).Select(e => new BlacklistEntry
                {
                    Pattern = e.Pattern, Note = e.Note, Added = e.Added, AddedBy = e.AddedBy, Hits = e.Hits, Last = e.Last
                }).OrderByDescending(e => e.Added).ToList();
            }
        }

        public bool TryAdd(string pattern, string note, string by, string currentIp, out string message)
        {
            string normalized;
            Func<IPAddress, bool> match;
            if (TryCompile(pattern, out normalized, out match, out message) == false)
            {
                return false;
            }
            string cleanNote = (note ?? string.Empty).Trim();
            if (cleanNote.Length > MaxNoteLength)
            {
                cleanNote = cleanNote.Substring(0, MaxNoteLength);
            }
            cleanNote = new string(cleanNote.Where(c => char.IsControl(c) == false).ToArray());
            IPAddress self = Parse(currentIp);
            if (self != null && IPAddress.IsLoopback(self) == false && match(self))
            {
                message = "這條規則會把你目前的連線 IP（" + self + "）也擋掉，沒有加入";
                return false;
            }
            lock (thisLock)
            {
                List<Rule> all = Load();
                if (all.Any(r => string.Equals(r.Entry.Pattern, normalized, StringComparison.Ordinal)))
                {
                    message = "這條規則已經在黑名單裡";
                    return false;
                }
                if (all.Count >= MaxEntries)
                {
                    message = "黑名單已達上限（" + MaxEntries + " 筆），請先移除不需要的";
                    return false;
                }
                all.Add(new Rule
                {
                    Entry = new BlacklistEntry
                    {
                        Pattern = normalized,
                        Note = cleanNote,
                        Added = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        AddedBy = by
                    },
                    Match = match
                });
                Save();
            }
            message = null;
            return true;
        }

        public bool Remove(string pattern)
        {
            string normalized;
            Func<IPAddress, bool> match;
            string error;
            if (TryCompile(pattern, out normalized, out match, out error) == false)
            {
                return false;
            }
            lock (thisLock)
            {
                List<Rule> all = Load();
                int n = all.RemoveAll(r => string.Equals(r.Entry.Pattern, normalized, StringComparison.Ordinal));
                if (n > 0)
                {
                    Save();
                }
                return n > 0;
            }
        }

        public void Flush()
        {
            lock (thisLock)
            {
                if (rules != null && dirty)
                {
                    Save();
                }
            }
        }

        /// <summary>
        /// 把使用者輸入的規則轉成比對函式。接受：單一 IP、CIDR（a.b.c.d/nn）、含 * 的萬用字元（* 可代表任意字元，例如 45.144.*、1.2.*.5、2402:7500:*）。
        /// 只有 * 和分隔符的規則（會擋所有人）不接受。回傳的 normalized 是整理過的小寫寫法，用來比對重複
        /// </summary>
        public static bool TryCompile(string input, out string normalized, out Func<IPAddress, bool> match, out string message)
        {
            normalized = null;
            match = null;
            message = null;
            string text = (input ?? string.Empty).Trim().ToLowerInvariant();
            if (text.Length == 0)
            {
                message = "請輸入 IP 或規則";
                return false;
            }
            if (text.Length > MaxPatternLength || text.Any(c => (c >= '0' && c <= '9') == false && (c >= 'a' && c <= 'f') == false && c != ':' && c != '.' && c != '*' && c != '/'))
            {
                message = "格式不對：只能有數字、a～f、. : * /，長度不超過 " + MaxPatternLength;
                return false;
            }
            if (text.Contains('*'))
            {
                if (text.Contains('/'))
                {
                    message = "萬用字元（*）不能和 / 一起用";
                    return false;
                }
                if (text.Trim('*', '.', ':').Length == 0)
                {
                    message = "這條規則會擋掉所有人，不接受";
                    return false;
                }
                bool v6 = text.Contains(':');
                if (v6)
                {
                    if (text.Contains("::"))
                    {
                        message = "IPv6 的萬用字元請寫前幾組完整的位址，例如 2402:7500:*";
                        return false;
                    }
                    text = string.Join(":", text.Split(':').Select(g => g.Contains('*') || g.Length == 0 ? g : g.PadLeft(4, '0')));
                }
                else if (text.Any(c => c >= 'a' && c <= 'f'))
                {
                    message = "IPv4 的規則只能有數字、. 和 *";
                    return false;
                }
                Regex re;
                try
                {
                    re = new Regex("^" + Regex.Escape(text).Replace("\\*", ".*") + "$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
                }
                catch (ArgumentException)
                {
                    message = "格式不對";
                    return false;
                }
                normalized = input.Trim().ToLowerInvariant();
                match = ip =>
                {
                    if (v6)
                    {
                        return ip.AddressFamily == AddressFamily.InterNetworkV6 && re.IsMatch(Expand(ip));
                    }
                    return ip.AddressFamily == AddressFamily.InterNetwork && re.IsMatch(ip.ToString());
                };
                return true;
            }
            if (text.Contains('/'))
            {
                int slash = text.IndexOf('/');
                IPAddress net = IsLooseIpv4(text.Substring(0, slash)) ? null : Parse(text.Substring(0, slash));
                int bits;
                if (net == null || int.TryParse(text.Substring(slash + 1), out bits) == false
                    || bits < 0 || bits > (net.AddressFamily == AddressFamily.InterNetwork ? 32 : 128))
                {
                    message = "CIDR 格式不對，例如 45.144.52.0/24";
                    return false;
                }
                if (bits == 0)
                {
                    message = "這條規則會擋掉所有人，不接受";
                    return false;
                }
                normalized = net + "/" + bits;
                string cidr = normalized;
                match = ip => ClientIpResolver.InList(ip.ToString(), new List<string> { cidr });
                return true;
            }
            IPAddress single = IsLooseIpv4(text) ? null : Parse(text);
            if (single == null)
            {
                message = "不是有效的 IP";
                return false;
            }
            normalized = single.ToString();
            IPAddress target = single;
            match = ip => ip.Equals(target);
            return true;
        }

        /// <summary>沒有冒號、卻不是「四段 0～255」的寫法（例如 1.2.3、127.1）：IPAddress 會自作聰明補成別的 IP，一律當成格式不對</summary>
        static bool IsLooseIpv4(string text)
        {
            if (text.Contains(':'))
            {
                return false;
            }
            string[] parts = text.Split('.');
            if (parts.Length != 4)
            {
                return true;
            }
            foreach (string part in parts)
            {
                int n;
                if (part.Length == 0 || part.Length > 3 || int.TryParse(part, out n) == false || n > 255)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 由一個來源 IP 產生黑名單規則：scope = "ip" 只封這個 IP；scope = "range" 封同一段（IPv4 是 a.b.c.*，也就是同一個 /24；IPv6 是前 48 位元，a:b:c:*）。
        /// 管理頁只透過這個方法加規則，不讓使用者自己打規則
        /// </summary>
        public static bool TryBuildPattern(string ip, string scope, out string pattern, out string message)
        {
            pattern = null;
            message = null;
            string text = (ip ?? string.Empty).Trim();
            IPAddress addr = text.Length == 0 || IsLooseIpv4(text) ? null : Parse(text);
            if (addr == null)
            {
                message = "不是有效的 IP";
                return false;
            }
            if (IPAddress.IsLoopback(addr))
            {
                message = "本機位址不會被擋，不需要加入";
                return false;
            }
            if (string.Equals(scope, "ip", StringComparison.Ordinal))
            {
                pattern = addr.ToString();
                return true;
            }
            if (string.Equals(scope, "range", StringComparison.Ordinal))
            {
                if (addr.AddressFamily == AddressFamily.InterNetwork)
                {
                    byte[] b = addr.GetAddressBytes();
                    pattern = b[0] + "." + b[1] + "." + b[2] + ".*";
                }
                else
                {
                    pattern = string.Join(":", Expand(addr).Split(':').Take(3)) + ":*";
                }
                return true;
            }
            message = "參數錯誤";
            return false;
        }

        /// <summary>IPv6 展開成 8 組各 4 位的十六進位（xxxx:xxxx:...），給萬用字元比對</summary>
        static string Expand(IPAddress ip)
        {
            byte[] b = ip.GetAddressBytes();
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < 16; i += 2)
            {
                if (i > 0)
                {
                    sb.Append(':');
                }
                sb.Append(b[i].ToString("x2")).Append(b[i + 1].ToString("x2"));
            }
            return sb.ToString();
        }
    }
}
