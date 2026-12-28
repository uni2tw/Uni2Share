using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WhatSearch.Services
{
    /// <summary>音樂檔標籤裡的 ReplayGain（單曲）資訊</summary>
    public class ReplayGainTag
    {
        public const string Version1 = "rg1";
        public const string Version2 = "rg2";

        /// <summary>由增益值反推的響度（LUFS）</summary>
        public double Lufs { get; set; }
        /// <summary>取樣峰值（1 = 0 dBFS）；標籤沒寫為 null</summary>
        public double? Peak { get; set; }
        /// <summary>rg1（參考值 89 dB）、rg2（參考值寫 LUFS）、null（沒寫，無法判斷）</summary>
        public string Version { get; set; }

        /// <summary>
        /// gain、peak、reference 是標籤原文（REPLAYGAIN_TRACK_GAIN、REPLAYGAIN_TRACK_PEAK、REPLAYGAIN_REFERENCE_LOUDNESS）。
        /// ReplayGain 2.0 的參考響度是 -18 LUFS，1.0 的 89 dB 大致等同它；增益解不出來回傳 null
        /// </summary>
        public static ReplayGainTag Parse(string gain, string peak, string reference)
        {
            double? g = Number(gain);
            if (g.HasValue == false || Math.Abs(g.Value) > 60)
            {
                return null;
            }
            double referenceLufs = -18;
            string version = null;
            double? r = Number(reference);
            if (r.HasValue)
            {
                if (r.Value > 0)        // dB SPL 的寫法（89 dB）
                {
                    version = Version1;
                }
                else
                {
                    version = Version2;
                    referenceLufs = r.Value;
                }
            }
            double? p = Number(peak);
            return new ReplayGainTag { Lufs = referenceLufs - g.Value, Peak = p.HasValue && p.Value > 0 ? p : null, Version = version };
        }

        // 取開頭的數字（"-7.32 dB"、"-18.00 LUFS"）
        static double? Number(string text)
        {
            string first = (text ?? string.Empty).Trim().Split(' ')[0];
            if (first.EndsWith("dB", StringComparison.OrdinalIgnoreCase))
            {
                first = first.Substring(0, first.Length - 2);
            }
            double v;
            if (double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out v) == false || double.IsNaN(v) || double.IsInfinity(v))
            {
                return null;
            }
            return v;
        }

        /// <summary>讀 FLAC（Vorbis comment）或 MP3（ID3v2 的 TXXX、APEv2）的標籤；沒有或讀不到回傳 null。不改檔案</summary>
        public static ReplayGainTag Read(string path)
        {
            using (TagLib.File file = TagLib.File.Create(path))
            {
                Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (file.GetTag(TagLib.TagTypes.Xiph) is TagLib.Ogg.XiphComment xiph)
                {
                    foreach (string name in Names)
                    {
                        Put(values, name, xiph.GetFirstField(name));
                    }
                }
                if (file.GetTag(TagLib.TagTypes.Id3v2) is TagLib.Id3v2.Tag id3)
                {
                    foreach (var frame in id3.GetFrames<TagLib.Id3v2.UserTextInformationFrame>())
                    {
                        if (Names.Contains(frame.Description, StringComparer.OrdinalIgnoreCase))
                        {
                            Put(values, frame.Description, frame.Text.FirstOrDefault());
                        }
                    }
                }
                if (file.GetTag(TagLib.TagTypes.Ape) is TagLib.Ape.Tag ape)
                {
                    foreach (string name in Names)
                    {
                        Put(values, name, ape.GetItem(name)?.ToString());
                    }
                }
                values.TryGetValue(Names[0], out string gain);
                values.TryGetValue(Names[1], out string peak);
                values.TryGetValue(Names[2], out string reference);
                return Parse(gain, peak, reference);
            }
        }

        static readonly string[] Names = { "REPLAYGAIN_TRACK_GAIN", "REPLAYGAIN_TRACK_PEAK", "REPLAYGAIN_REFERENCE_LOUDNESS" };

        static void Put(Dictionary<string, string> values, string name, string value)
        {
            if (string.IsNullOrWhiteSpace(value) == false && values.ContainsKey(name) == false)
            {
                values[name] = value;
            }
        }
    }
}
