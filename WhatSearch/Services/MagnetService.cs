using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NLog;
using WhatSearch.Core;
using WhatSearch.Utilities;
using WhatSearch.Utility;

namespace WhatSearch.Services
{
    public interface IMagnetService
    {
        /// <summary>有設定 magnet.python 才算啟用；沒啟用時前端不顯示入口、API 一律拒絕</summary>
        bool Enabled { get; }
        /// <summary>站台啟動時呼叫：讀回上次沒做完的任務，排隊繼續下載</summary>
        void Start();
        /// <summary>站台關閉時呼叫：停掉下載程序（任務留著，下次啟動接著下載）</summary>
        void Stop();
        /// <summary>新增一個下載任務；失敗回傳 null 並說明原因</summary>
        MagnetJob Enqueue(string folderId, string folderPath, string magnet, string by, out string error);
        /// <summary>任務清單（新的在前）；folderPath 有值就只取那個資料夾的（用實際路徑比對：同一個資料夾的 id 字串可能因網址進入的方式不同而不一樣）</summary>
        List<MagnetJob> GetJobs(string folderPath);
        /// <summary>取消（下載中就停掉程序並清掉暫存）或移除已結束的紀錄</summary>
        bool Cancel(string id);
    }

    public static class MagnetState
    {
        public const string Queued = "queued";
        public const string Metadata = "metadata";
        public const string Checking = "checking";
        public const string Downloading = "downloading";
        public const string Moving = "moving";
        public const string Done = "done";
        public const string Failed = "failed";
        public const string Canceled = "canceled";
    }

    public class MagnetJob
    {
        [JsonPropertyName("id")] public string Id { get; set; }
        [JsonPropertyName("folderId")] public string FolderId { get; set; }
        [JsonPropertyName("folderPath")] public string FolderPath { get; set; }
        [JsonPropertyName("hash")] public string Hash { get; set; }
        [JsonPropertyName("magnet")] public string Magnet { get; set; }
        [JsonPropertyName("state")] public string State { get; set; }
        [JsonPropertyName("name")] public string Name { get; set; }
        [JsonPropertyName("progress")] public double Progress { get; set; }
        [JsonPropertyName("done")] public long DoneBytes { get; set; }
        [JsonPropertyName("total")] public long TotalBytes { get; set; }
        [JsonPropertyName("rate")] public long Rate { get; set; }
        [JsonPropertyName("peers")] public int Peers { get; set; }
        [JsonPropertyName("error")] public string Error { get; set; }
        /// <summary>搬進資料夾的檔名</summary>
        [JsonPropertyName("moved")] public List<string> Moved { get; set; } = new List<string>();
        [JsonPropertyName("by")] public string By { get; set; }
        [JsonPropertyName("created")] public long Created { get; set; }
        [JsonPropertyName("finished")] public long Finished { get; set; }
        /// <summary>下載程序的 pid（站台被硬關時，下次啟動用來清掉殘留的程序）</summary>
        [JsonPropertyName("pid")] public int Pid { get; set; }

        [JsonIgnore] public volatile bool CancelRequested;
        /// <summary>腳本回報過 completed 事件</summary>
        [JsonIgnore] public volatile bool ScriptCompleted;
        [JsonIgnore] public Process Proc;
    }

    /// <summary>
    /// 磁力下載：每個任務啟動一次 Scripts\magnet_downloader.py（libtorrent），下載到暫存資料夾，完成後把影片、字幕搬進動畫資料夾的最外層。
    /// 進度由腳本用 --json 在標準輸出每秒印一行 JSON（JSON Lines）讀來；任務存在 data/magnet-jobs.json，站台重啟後沒做完的會重新排隊（腳本會檢查現有檔案續傳）。
    /// 只有管理者能新增；磁力連結以參數陣列傳給腳本，不經過命令列字串。
    /// </summary>
    public class MagnetService : IMagnetService
    {
        static ILogger logger = LogManager.GetCurrentClassLogger();
        static readonly Regex MagnetRegex = new Regex(@"^magnet:\?(?:.*&)?xt=urn:btih:(?<h>[0-9a-fA-F]{40}|[A-Za-z2-7]{32})(?:&|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        static readonly HashSet<string> MoveExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mkv", ".mp4", ".ass", ".srt", ".vtt" };
        const int KeepFinished = 50;

        readonly object gate = new object();
        List<MagnetJob> jobs = new List<MagnetJob>();
        SemaphoreSlim slots;
        bool started;
        bool stopping;

        SystemConfig Config { get { return Ioc.GetConfig(); } }

        public bool Enabled { get { return string.IsNullOrWhiteSpace(Config.Magnet?.Python) == false; } }

        static string DataPath() { return Helper.GetRelativePath("data", "magnet-jobs.json"); }

        string TempRoot()
        {
            string t = Config.Magnet.TempFolder;
            return string.IsNullOrWhiteSpace(t) ? Helper.GetRelativePath("data", "magnet") : t;
        }

        string ScriptPath()
        {
            string s = Config.Magnet.Script;
            if (string.IsNullOrWhiteSpace(s))
            {
                s = "Scripts\\magnet_downloader.py";
            }
            return Path.IsPathRooted(s) ? s : Path.Combine(Helper.GetRootPath(), s);
        }

        public void Start()
        {
            if (Enabled == false || started)
            {
                return;
            }
            started = true;
            slots = new SemaphoreSlim(Math.Max(1, Config.Magnet.MaxConcurrent));
            Load();
            List<MagnetJob> resume;
            lock (gate)
            {
                // 上次沒做完的：先清掉可能殘留的下載程序，再重新排隊
                resume = jobs.Where(j => IsActive(j.State)).ToList();
            }
            foreach (MagnetJob j in resume)
            {
                KillStale(j);
                j.State = MagnetState.Queued;
                j.Pid = 0;
                j.Rate = 0;
                j.Peers = 0;
                RunInBackground(j);
            }
            Save();
            logger.Info("磁力下載啟用，接回 {0} 個未完成的任務", resume.Count);
        }

        public void Stop()
        {
            stopping = true;
            List<MagnetJob> running;
            lock (gate)
            {
                running = jobs.Where(j => j.Proc != null).ToList();
            }
            foreach (MagnetJob j in running)
            {
                try { j.Proc.Kill(true); } catch { }
            }
            if (started)
            {
                Save();
            }
        }

        static bool IsActive(string state)
        {
            return state == MagnetState.Queued || state == MagnetState.Metadata || state == MagnetState.Checking || state == MagnetState.Downloading || state == MagnetState.Moving;
        }

        public MagnetJob Enqueue(string folderId, string folderPath, string magnet, string by, out string error)
        {
            error = null;
            if (Enabled == false)
            {
                error = "還沒啟用磁力下載（config 的 magnet.python）";
                return null;
            }
            if (File.Exists(ScriptPath()) == false)
            {
                error = "找不到下載腳本：" + ScriptPath();
                return null;
            }
            magnet = (magnet ?? string.Empty).Trim();
            if (magnet.Length > 4000 || magnet.Any(c => char.IsControl(c)))
            {
                error = "磁力連結格式不對";
                return null;
            }
            Match m = MagnetRegex.Match(magnet);
            if (m.Success == false)
            {
                error = "請貼上 magnet:?xt=urn:btih:… 開頭的磁力連結";
                return null;
            }
            if (string.IsNullOrEmpty(folderPath) || Directory.Exists(folderPath) == false)
            {
                error = "找不到目的資料夾";
                return null;
            }
            string hash = m.Groups["h"].Value.ToLowerInvariant();
            MagnetJob job = new MagnetJob
            {
                Id = Guid.NewGuid().ToString("N"),
                FolderId = folderId,
                FolderPath = folderPath,
                Hash = hash,
                Magnet = magnet,
                State = MagnetState.Queued,
                By = by,
                Created = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            lock (gate)
            {
                if (jobs.Any(j => IsActive(j.State) && j.Hash == hash))
                {
                    error = "這個連結已經在下載了";
                    return null;
                }
                jobs.Add(job);
            }
            Save();
            RunInBackground(job);
            return job;
        }

        static string NormPath(string p)
        {
            return (p ?? string.Empty).TrimEnd('\\', '/');
        }

        public List<MagnetJob> GetJobs(string folderPath)
        {
            lock (gate)
            {
                return jobs.Where(j => string.IsNullOrEmpty(folderPath) || string.Equals(NormPath(j.FolderPath), NormPath(folderPath), StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(j => j.Created).ToList();
            }
        }

        public bool Cancel(string id)
        {
            MagnetJob job;
            lock (gate)
            {
                job = jobs.FirstOrDefault(j => j.Id == id);
            }
            if (job == null)
            {
                return false;
            }
            if (IsActive(job.State))
            {
                job.CancelRequested = true;
                try { job.Proc?.Kill(true); } catch { }
                if (job.State == MagnetState.Queued)
                {
                    Finish(job, MagnetState.Canceled, null);
                }
            }
            else
            {
                lock (gate)
                {
                    jobs.Remove(job);
                }
                Save();
            }
            return true;
        }

        void RunInBackground(MagnetJob job)
        {
            Task.Run(async () =>
            {
                try
                {
                    await RunJobAsync(job);
                }
                catch (Exception ex)
                {
                    logger.Error(ex, "磁力任務失敗 id=" + job.Id);
                    Finish(job, MagnetState.Failed, "內部錯誤：" + ex.Message);
                }
            });
        }

        async Task RunJobAsync(MagnetJob job)
        {
            await slots.WaitAsync();
            try
            {
                if (job.CancelRequested || stopping || job.State == MagnetState.Canceled)
                {
                    return;
                }
                string root = Path.Combine(TempRoot(), job.Id);
                string dl = Path.Combine(root, "dl");
                Directory.CreateDirectory(dl);

                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = Config.Magnet.Python,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                psi.Environment["PYTHONIOENCODING"] = "utf-8";
                foreach (string a in Config.Magnet.PythonArgs ?? new List<string>())
                {
                    psi.ArgumentList.Add(a);
                }
                psi.ArgumentList.Add(ScriptPath());
                psi.ArgumentList.Add(job.Magnet);
                psi.ArgumentList.Add("-o");
                psi.ArgumentList.Add(dl);
                psi.ArgumentList.Add("--json");
                psi.ArgumentList.Add("--idle-timeout");
                psi.ArgumentList.Add((Math.Max(1, Config.Magnet.IdleTimeoutMinutes) * 60).ToString());

                StringBuilder tail = new StringBuilder();
                Process p;
                try
                {
                    p = Process.Start(psi);
                }
                catch (Exception ex)
                {
                    Finish(job, MagnetState.Failed, "無法啟動 Python（" + Config.Magnet.Python + "）：" + ex.Message);
                    CleanDir(root);
                    return;
                }
                using (p)
                {
                    job.Proc = p;
                    job.Pid = p.Id;
                    job.State = MagnetState.Metadata;
                    Save();
                    p.OutputDataReceived += (s, e) => HandleLine(job, e.Data, tail);
                    p.ErrorDataReceived += (s, e) => AppendTail(tail, e.Data);
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    int saveTick = 0;
                    while (p.HasExited == false)
                    {
                        await Task.Delay(1000);
                        if (++saveTick % 10 == 0)
                        {
                            Save();
                        }
                    }
                    p.WaitForExit();        // 等標準輸出讀完，最後一行事件才不會漏
                    job.Proc = null;
                    job.Pid = 0;
                    job.Rate = 0;
                    job.Peers = 0;
                    if (stopping)
                    {
                        return;        // 站台關閉：任務維持原狀，下次啟動接著下載
                    }
                    if (job.CancelRequested)
                    {
                        Finish(job, MagnetState.Canceled, null);
                        CleanDir(root);
                        return;
                    }
                    if (job.ScriptCompleted == false)
                    {
                        string err = job.Error;
                        if (string.IsNullOrEmpty(err))
                        {
                            err = tail.Length > 0 ? tail.ToString().Trim() : "下載程式結束了（代碼 " + p.ExitCode + "）";
                        }
                        Finish(job, MagnetState.Failed, err);
                        CleanDir(root);        // 失敗的任務不會自動重試，留著半成品只是佔空間；要重試就重新貼一次連結
                        return;
                    }
                }
                job.State = MagnetState.Moving;
                Save();
                MoveResults(job, dl);
                CleanDir(root);
            }
            finally
            {
                slots.Release();
            }
        }

        static void AppendTail(StringBuilder sb, string line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }
            lock (sb)
            {
                if (sb.Length > 1500)
                {
                    sb.Remove(0, sb.Length - 800);
                }
                sb.AppendLine(line.Trim());
            }
        }

        /// <summary>腳本 --json 輸出的一行：{"event":"progress|started|completed|error|cancelled", ...}；其他非 JSON 的輸出（例如 Python 的錯誤訊息）記進尾端供失敗時顯示</summary>
        void HandleLine(MagnetJob job, string line, StringBuilder tail)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(line);
            }
            catch
            {
                AppendTail(tail, line);
                return;
            }
            using (doc)
            {
                JsonElement e = doc.RootElement;
                if (e.ValueKind != JsonValueKind.Object)
                {
                    return;
                }
                string kind = Str(e, "event");
                string name = Str(e, "name");
                if (string.IsNullOrEmpty(name) == false)
                {
                    job.Name = name;
                }
                if (kind == "progress")
                {
                    string state = Str(e, "state");
                    job.State = state == "metadata" ? MagnetState.Metadata : state == "checking" ? MagnetState.Checking : MagnetState.Downloading;
                    job.Progress = Math.Min(1, Math.Max(0, Num(e, "progress") / 100.0));
                    job.DoneBytes = (long)Num(e, "downloaded_bytes");
                    job.TotalBytes = (long)Num(e, "total_bytes");
                    job.Rate = (long)Num(e, "download_bps");
                    job.Peers = (int)Num(e, "peers");
                }
                else if (kind == "completed")
                {
                    job.Progress = 1;
                    job.ScriptCompleted = true;
                }
                else if (kind == "error")
                {
                    string code = Str(e, "code");
                    string msg = Str(e, "message");
                    job.Error = code == "idle_timeout" ? "一直沒有進度（可能沒人在分享），已放棄" : (string.IsNullOrEmpty(msg) ? code : msg);
                }
            }
        }

        static string Str(JsonElement e, string key)
        {
            return e.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        }

        static double Num(JsonElement e, string key)
        {
            return e.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
        }

        void MoveResults(MagnetJob job, string dl)
        {
            if (Directory.Exists(job.FolderPath) == false)
            {
                Finish(job, MagnetState.Failed, "目的資料夾不見了：" + job.FolderPath);
                return;
            }
            List<string> moved = new List<string>();
            List<string> skipped = new List<string>();
            foreach (string file in Directory.EnumerateFiles(dl, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                string name = Path.GetFileName(file);
                if (MoveExts.Contains(Path.GetExtension(name)) == false)
                {
                    continue;
                }
                string target = Path.Combine(job.FolderPath, name);
                if (File.Exists(target))
                {
                    skipped.Add(name);        // 同名已存在：不覆蓋
                    continue;
                }
                // 先搬成不認得的副檔名再改名，檔案監看器不會先看到搬到一半的檔案
                string part = target + ".uni2part";
                try
                {
                    File.Move(file, part);
                    File.Move(part, target);
                    moved.Add(name);
                }
                catch (Exception ex)
                {
                    logger.Warn(ex, "搬檔失敗 " + name);
                    try { if (File.Exists(part)) { File.Delete(part); } } catch { }
                    skipped.Add(name);
                }
            }
            job.Moved = moved;
            if (moved.Count == 0)
            {
                string why = skipped.Count > 0 ? "檔案都已存在或搬不進去：" + string.Join("、", skipped.Take(5)) : "下載的內容裡沒有影片或字幕檔";
                Finish(job, MagnetState.Failed, why);
                return;
            }
            Finish(job, MagnetState.Done, skipped.Count > 0 ? "略過已存在的檔案：" + string.Join("、", skipped.Take(5)) : null);
            logger.Info("磁力下載完成 {0}，搬入 {1} 個檔案到 {2}", job.Name, moved.Count, job.FolderPath);
        }

        void Finish(MagnetJob job, string state, string note)
        {
            job.State = state;
            job.Error = note;
            job.Finished = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            job.Rate = 0;
            job.Peers = 0;
            Save();
        }

        static void CleanDir(string dir)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, true);
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "清除暫存失敗 " + dir);
            }
        }

        /// <summary>站台被硬關時下載程序可能還在跑：確認 pid 還是 Python 程序才清掉，避免 pid 被別的程式重用而誤殺</summary>
        static void KillStale(MagnetJob job)
        {
            if (job.Pid <= 0)
            {
                return;
            }
            try
            {
                Process p = Process.GetProcessById(job.Pid);
                string n = p.ProcessName.ToLowerInvariant();
                if (n.StartsWith("python") || n == "py" || n == "pythonw")
                {
                    p.Kill(true);
                    logger.Info("清掉殘留的下載程序 pid=" + job.Pid);
                }
            }
            catch
            {
            }
        }

        void Load()
        {
            try
            {
                string path = DataPath();
                if (File.Exists(path))
                {
                    List<MagnetJob> loaded = JsonHelper.Deserialize<List<MagnetJob>>(File.ReadAllText(path));
                    if (loaded != null)
                    {
                        lock (gate)
                        {
                            jobs = loaded;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "讀取 magnet-jobs.json 失敗，以空白資料開始");
            }
        }

        void Save()
        {
            try
            {
                List<MagnetJob> copy;
                lock (gate)
                {
                    // 已結束的只留最近 KeepFinished 筆
                    List<MagnetJob> finished = jobs.Where(j => IsActive(j.State) == false).OrderByDescending(j => j.Created).ToList();
                    foreach (MagnetJob old in finished.Skip(KeepFinished))
                    {
                        jobs.Remove(old);
                    }
                    copy = jobs.ToList();
                }
                Directory.CreateDirectory(Path.GetDirectoryName(DataPath()));
                SafeFile.WriteAllTextAtomic(DataPath(), JsonHelper.Serialize(copy, indented: true));
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "寫入 magnet-jobs.json 失敗");
            }
        }
    }
}
