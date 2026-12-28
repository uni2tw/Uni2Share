using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using NLayer;
using NLog;
using WhatSearch.Core;
using WhatSearch.Models;
using WhatSearch.Utilities;
using WhatSearch.Utility;

namespace WhatSearch.Services
{
    public interface ILoudnessService
    {
        /// <summary>把響度、調整量與標籤提醒填進檢視（不存在的結果會排進背景分析）；回傳這首是否還在等分析</summary>
        bool Apply(FileInfoView view, string fullPath);
        /// <summary>只排進背景分析（例如剛收藏時）</summary>
        void Enqueue(string fullPath);
        double TargetLufs { get; }
        /// <summary>
        /// 專輯音量平衡：以這批歌的響度中位數為基準，只回傳差距達門檻的歌要調整的 dB。
        /// 還有歌沒分析完時不回傳任何調整量（中位數還不準），pending 為尚未完成的首數；
        /// notes 是 ReplayGain 標籤需要留意的歌（<see cref="LoudnessService.NoteRg1"/>、<see cref="LoudnessService.NoteMismatch"/>）
        /// </summary>
        Dictionary<string, double> GetAlbumGains(IReadOnlyDictionary<string, string> idPaths, out int pending, out Dictionary<string, string> notes);
    }

    public class LoudnessEntry
    {
        [JsonPropertyName("lufs")]
        public double? Lufs { get; set; }
        [JsonPropertyName("peak")]
        public double Peak { get; set; }
        /// <summary>解碼或量測失敗（檔案毀損等）；檔案不變就不再重試</summary>
        [JsonPropertyName("failed")]
        public bool Failed { get; set; }
        /// <summary>已經讀過 ReplayGain 標籤（1.61.66 之前存的紀錄沒有，要補讀）</summary>
        [JsonPropertyName("tagChecked")]
        public bool TagChecked { get; set; }
        [JsonPropertyName("tag")]
        public ReplayGainTag Tag { get; set; }
    }

    /// <summary>
    /// 音量平衡：響度優先取自檔案的 ReplayGain 標籤（MP3、FLAC），沒有標籤的 MP3 以純 C#（NLayer 解碼 + BS.1770 響度量測）在背景分析。
    /// 標籤是 1.0 版、或沒寫版本且和實測差超過 2 LU 的 MP3，改用實測值並回報提醒。沒有標籤的 FLAC 與其他格式維持原音量。
    /// 結果依「路徑＋大小＋修改時間」存在 data/loudness.json，不改音樂檔。
    /// 處理被收藏的單曲，以及開了音量平衡時瀏覽到的專輯；單一背景執行緒、低優先權依序處理。
    /// </summary>
    public class LoudnessService : ILoudnessService
    {
        public const string StateReady = "ready";
        public const string StatePending = "pending";
        public const string StateFailed = "failed";
        public const string StateUnsupported = "unsupported";
        /// <summary>FLAC 沒有 ReplayGain 標籤（不解碼分析）</summary>
        public const string StateNoTag = "notag";

        public const string NoteRg1 = "rg1";
        public const string NoteMismatch = "mismatch";
        const double MismatchLu = 2.0;

        static ILogger logger = LogManager.GetCurrentClassLogger();
        readonly SystemConfig config = Ioc.GetConfig();
        readonly object gate = new object();
        readonly Dictionary<string, LoudnessEntry> entries;
        readonly Queue<string> queue = new Queue<string>();
        readonly HashSet<string> queued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Thread worker;

        public LoudnessService()
        {
            entries = LoadEntries();
        }

        public double TargetLufs
        {
            get { return config.Loudness.Target; }
        }

        static string DataPath()
        {
            return Helper.GetRelativePath("data", "loudness.json");
        }

        static Dictionary<string, LoudnessEntry> LoadEntries()
        {
            try
            {
                string path = DataPath();
                if (File.Exists(path))
                {
                    var loaded = JsonHelper.Deserialize<Dictionary<string, LoudnessEntry>>(File.ReadAllText(path));
                    if (loaded != null)
                    {
                        return new Dictionary<string, LoudnessEntry>(loaded, StringComparer.OrdinalIgnoreCase);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "讀取 loudness.json 失敗，以空白資料開始");
            }
            return new Dictionary<string, LoudnessEntry>(StringComparer.OrdinalIgnoreCase);
        }

        // 與其他快取相同的鍵：檔案變了（大小或修改時間）就視為新檔案重算
        static string KeyOf(FileInfo fi)
        {
            return fi.FullName + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
        }

        static bool IsMp3(FileInfo fi)
        {
            return string.Equals(fi.Extension, ".mp3", StringComparison.OrdinalIgnoreCase);
        }

        static bool IsSupported(FileInfo fi)
        {
            return IsMp3(fi) || string.Equals(fi.Extension, ".flac", StringComparison.OrdinalIgnoreCase);
        }

        // 呼叫端已持有 gate。舊版紀錄沒讀過標籤的視為還沒有
        bool TryGet(string key, out LoudnessEntry entry)
        {
            return entries.TryGetValue(key, out entry) && entry.TagChecked;
        }

        /// <summary>決定實際用哪個響度：回傳 null 代表沒有可用的值；note 是要提醒使用者的標籤問題</summary>
        static LoudnessEntry Effective(LoudnessEntry entry, out string note)
        {
            note = null;
            bool measured = entry.Failed == false && entry.Lufs.HasValue;
            ReplayGainTag tag = entry.Tag;
            if (tag == null)
            {
                return measured ? entry : null;
            }
            if (tag.Version == ReplayGainTag.Version1)
            {
                note = NoteRg1;
            }
            else if (tag.Version == null && measured && Math.Abs(tag.Lufs - entry.Lufs.Value) > MismatchLu)
            {
                note = NoteMismatch;
            }
            if (note != null && measured)
            {
                return entry;
            }
            // 標籤沒寫峰值又沒有實測：當成已經到頂，只調小不調大，避免爆音
            double peak = tag.Peak ?? (measured ? entry.Peak : 1.0);
            return new LoudnessEntry { Lufs = tag.Lufs, Peak = peak };
        }

        public bool Apply(FileInfoView view, string fullPath)
        {
            view.Loudness = null;
            view.GainDb = null;
            view.LoudnessNote = null;
            FileInfo fi = string.IsNullOrEmpty(fullPath) ? null : new FileInfo(fullPath);
            if (fi == null || fi.Exists == false)
            {
                view.LoudnessState = StateFailed;
                return false;
            }
            if (IsSupported(fi) == false)
            {
                view.LoudnessState = StateUnsupported;
                return false;
            }
            string key = KeyOf(fi);
            LoudnessEntry entry;
            lock (gate)
            {
                TryGet(key, out entry);
            }
            if (entry == null)
            {
                Enqueue(fullPath);
                view.LoudnessState = StatePending;
                return true;
            }
            LoudnessEntry effective = Effective(entry, out string note);
            view.LoudnessNote = note;
            if (effective == null)
            {
                view.LoudnessState = IsMp3(fi) || entry.Failed ? StateFailed : StateNoTag;
                return false;
            }
            view.Loudness = Math.Round(effective.Lufs.Value, 1);
            view.GainDb = Math.Round(ComputeGainDb(effective, config.Loudness.Target), 1);
            view.LoudnessState = StateReady;
            return false;
        }

        public Dictionary<string, double> GetAlbumGains(IReadOnlyDictionary<string, string> idPaths, out int pending, out Dictionary<string, string> notes)
        {
            pending = 0;
            notes = new Dictionary<string, string>();
            var ready = new Dictionary<string, LoudnessEntry>();
            foreach (var pair in idPaths)
            {
                FileInfo fi = new FileInfo(pair.Value);
                if (fi.Exists == false || IsSupported(fi) == false)
                {
                    continue;
                }
                LoudnessEntry entry;
                lock (gate)
                {
                    TryGet(KeyOf(fi), out entry);
                }
                if (entry == null)
                {
                    Enqueue(pair.Value);
                    pending++;
                }
                else
                {
                    LoudnessEntry effective = Effective(entry, out string note);
                    if (note != null)
                    {
                        notes[pair.Key] = note;
                    }
                    if (effective != null)
                    {
                        ready[pair.Key] = effective;
                    }
                }
            }
            var gains = new Dictionary<string, double>();
            // 少於 3 首看不出哪一首是離群的
            if (pending > 0 || ready.Count < 3)
            {
                return gains;
            }
            List<double> sorted = ready.Values.Select(e => e.Lufs.Value).OrderBy(x => x).ToList();
            int mid = sorted.Count / 2;
            double median = sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
            foreach (var pair in ready)
            {
                if (Math.Abs(median - pair.Value.Lufs.Value) >= config.Loudness.AlbumThresholdDb)
                {
                    double gain = Math.Round(ComputeGainDb(pair.Value, median), 1);
                    if (gain != 0)
                    {
                        gains[pair.Key] = gain;
                    }
                }
            }
            return gains;
        }

        /// <summary>
        /// 增益 = 目標 - 量測響度；調高時受峰值限制（加完最高 -1 dBFS，避免爆音），再夾在設定的上下限內
        /// </summary>
        double ComputeGainDb(LoudnessEntry entry, double target)
        {
            double gain = target - entry.Lufs.Value;
            if (gain > 0 && entry.Peak > 0)
            {
                // 峰值已經很高的歌沒有空間再調大，維持原音量（不會因此反而被調小）
                double peakDb = 20 * Math.Log10(entry.Peak);
                gain = Math.Max(0, Math.Min(gain, -1.0 - peakDb));
            }
            gain = Math.Min(gain, config.Loudness.MaxBoostDb);
            return Math.Max(gain, -config.Loudness.MaxCutDb);
        }

        public void Enqueue(string fullPath)
        {
            try
            {
                FileInfo fi = new FileInfo(fullPath);
                if (fi.Exists == false || IsSupported(fi) == false)
                {
                    return;
                }
                string key = KeyOf(fi);
                lock (gate)
                {
                    if (TryGet(key, out _) || queued.Contains(key))
                    {
                        return;
                    }
                    queued.Add(key);
                    queue.Enqueue(fullPath);
                    if (worker == null)
                    {
                        worker = new Thread(WorkLoop) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "LoudnessWorker" };
                        worker.Start();
                    }
                    Monitor.Pulse(gate);
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "排入響度分析失敗 {0}", fullPath);
            }
        }

        void WorkLoop()
        {
            while (true)
            {
                string path;
                lock (gate)
                {
                    while (queue.Count == 0)
                    {
                        Monitor.Wait(gate);
                    }
                    path = queue.Dequeue();
                }
                FileInfo fi = new FileInfo(path);
                string key = fi.Exists ? KeyOf(fi) : null;
                LoudnessEntry entry = new LoudnessEntry { Failed = true, TagChecked = true };
                if (key != null)
                {
                    LoudnessEntry old;
                    lock (gate)
                    {
                        entries.TryGetValue(key, out old);
                    }
                    ReplayGainTag tag = null;
                    try
                    {
                        tag = ReplayGainTag.Read(path);
                    }
                    catch (Exception ex)
                    {
                        logger.Warn("讀取 ReplayGain 標籤失敗 {0}：{1}", path, ex.Message);
                    }
                    // 標籤寫明是 2.0 就直接用，不必解碼；FLAC 不解碼
                    bool needAnalyze = IsMp3(fi) && (tag == null || tag.Version != ReplayGainTag.Version2);
                    if (needAnalyze == false)
                    {
                        entry = new LoudnessEntry { TagChecked = true, Tag = tag };
                    }
                    else if (old != null)
                    {
                        // 之前分析過，只補上標籤
                        entry = new LoudnessEntry { Lufs = old.Lufs, Peak = old.Peak, Failed = old.Failed, TagChecked = true, Tag = tag };
                    }
                    else
                    {
                        try
                        {
                            var watch = System.Diagnostics.Stopwatch.StartNew();
                            LoudnessResult r = AnalyzeMp3(path);
                            entry = new LoudnessEntry { Lufs = r.IntegratedLufs, Peak = r.SamplePeak, Failed = r.IntegratedLufs.HasValue == false, TagChecked = true, Tag = tag };
                            logger.Info("響度分析 {0}：{1} LUFS，峰值 {2:F3}，耗時 {3}ms", path,
                                r.IntegratedLufs.HasValue ? r.IntegratedLufs.Value.ToString("F2") : "無法量測", r.SamplePeak, watch.ElapsedMilliseconds);
                        }
                        catch (Exception ex)
                        {
                            entry = new LoudnessEntry { Failed = true, TagChecked = true, Tag = tag };
                            logger.Warn(ex, "響度分析失敗 {0}", path);
                        }
                    }
                }
                lock (gate)
                {
                    if (key != null)
                    {
                        queued.Remove(key);
                        entries[key] = entry;
                        Save();
                    }
                }
            }
        }

        /// <summary>解碼整個 MP3 並量測；交給 LoudnessMeter 逐批處理，不把整首 PCM 放進記憶體</summary>
        public static LoudnessResult AnalyzeMp3(string path)
        {
            using (var mpeg = new MpegFile(path))
            {
                int channels = mpeg.Channels;
                // 解碼器會回報實際聲道數；超過 2 聲道（MP3 不會發生）不處理
                if (channels < 1 || channels > 2)
                {
                    throw new NotSupportedException("不支援的聲道數 " + channels);
                }
                var meter = new LoudnessMeter(mpeg.SampleRate, channels);
                float[] buffer = new float[16384 * channels];
                int read;
                while ((read = mpeg.ReadSamples(buffer, 0, buffer.Length)) > 0)
                {
                    meter.Add(buffer, read);
                }
                return meter.Finish();
            }
        }

        // 呼叫端已持有 gate
        void Save()
        {
            try
            {
                SafeFile.WriteAllTextAtomic(DataPath(), JsonHelper.Serialize(entries, indented: true));        // 被防毒等程式暫時鎖住時會自動重試
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "寫入 loudness.json 失敗");
            }
        }
    }
}
