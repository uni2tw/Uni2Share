# Uni2Share

一個給朋友用的個人檔案分享站：設定要分享的資料夾後，朋友就能透過網頁搜尋、瀏覽，直接在瀏覽器播放音樂、影片，看圖片與文字，不用整包下載，也不用翻 FTP 目錄。

它是個人專案，沒有資料庫：設定與使用者資料都是 `data/` 底下的 JSON 檔，一台 Windows 電腦就能跑。

## 能做什麼

**瀏覽與搜尋**
- 逐層瀏覽分享的資料夾，檔名全文搜尋（Lucene.Net，支援簡繁互搜），邊打邊搜
- 資料夾列表可排序、置頂，找不到的資料夾（改名後的舊網址）會給相近的建議
- 瀏覽、搜尋公開；打開檔案需要登入

**音樂**
- 頁面內建播放器、連續播放、手機鎖屏控制；音樂資料夾自動變成專輯畫面（封面、曲目、多片裝）
- 專輯評分與介紹、聽歌紀錄與統計、「我的最愛」單曲歌單（可調整順序、音量平衡）
- 可選：FLAC 轉 MP3 省流量、CUE 即時拆軌（需要 ffmpeg）

**影片與動畫**
- 頁面內播放，外掛字幕（srt／vtt／ass）與 MKV 內嵌文字字幕，記住看到哪，「最近看過」接著看
- 動畫資料夾自動變成追番畫面（每集一顆按鈕）；每人各自的星等評分、評分圖、關聯推薦
- 可選：把瀏覽器播不了的 MKV 轉成相容格式（需要 ffmpeg）

**會員與管理**
- 自己的帳號系統（不依賴第三方登入），第一位註冊者成為管理者，其他人由管理者啟用
- 管理頁：會員管理、播放監控、異常請求偵測與 IP 黑名單、MKV 轉檔、評分管理、站內訊息
- 新上架通知（新動畫、新集數、新專輯）、公開／私人上傳區

每個功能的詳細行為與設定請看 [功能細節](https://github.com/uni2tw/Uni2Share/blob/main/docs/功能細節.md)。

## 快速開始

需要 .NET 6 SDK（Windows）。

1. 取得原始碼後，在 `WhatSearch/` 資料夾（和 `config.json` 同一層）新增 `config.local.json`，只寫你要改的項目（它會疊加在預設的 `config.json` 上，不進版控）：

   ```json
   {
     "port": 7777,
     "folders": [
       { "title": "Anime", "path": "D:\\Anime" },
       { "title": "Music", "path": "D:\\Music" }
     ],
     "playtypes": [".mp3", ".mp4", ".mkv", ".md", ".txt", ".png", ".jpg", ".jpeg"]
   }
   ```

2. 啟動：

   ```
   dotnet run --project WhatSearch
   ```

3. 開啟 `http://localhost:7777/page/`，註冊第一個帳號，它會自動成為管理者。

`folders` 是要分享的資料夾，`title` 是畫面上顯示的名稱；`playtypes` 是允許在網頁內播放或預覽的副檔名。其他設定（評分、新上架、轉檔、異常請求偵測等）預設不啟用或有預設值，需要時再加，見 [功能細節](https://github.com/uni2tw/Uni2Share/blob/main/docs/功能細節.md)。

站台通常放在反向代理後面，請設定 `abnormal.trustedProxies`，才能取得正確的來源 IP。

## 資料放在哪

執行檔旁的 `data/` 資料夾（已加入 `.gitignore`），主要有：

| 檔案 | 內容 |
|---|---|
| `userData/users.json` | 會員與登入權杖 |
| `userData/*.json` | 每位會員的最愛、置頂、最近搜尋、最近看過、已讀 |
| `ratings.users.json` | 每位會員的動畫與專輯評分 |
| `news.json` | 新上架事件 |
| `blacklist.json` | IP 黑名單 |
| `ip-country.json` | 來源 IP 對照國家（異常請求頁用） |
| `playback-stats.json` | 近 7 天播放統計 |

日誌在執行目錄的 `logs/`。資料檔都用「先寫暫存檔再取代」的方式寫入，備份時複製整個 `data/` 即可。

## 已知限制

- 音樂與影片同時播放時，播放影片只會自動暫停音樂，不會反向處理
- 手機觸控手勢（滑動快速動作）刻意不做，避免跟既有的點擊／選取邏輯衝突
- 站台若是 http，瀏覽器的一些功能（Web Share、一鍵複製）無法使用
- 來源 IP 的國家是推測的，不一定準確

開發中的項目見 [TASK.md](https://github.com/uni2tw/Uni2Share/blob/main/TASK.md)，每個版本的更新見 [CHANGELOG](https://github.com/uni2tw/Uni2Share/blob/main/CHANGELOG.md)，開發規則見 [CLAUDE.md](https://github.com/uni2tw/Uni2Share/blob/main/CLAUDE.md)。

## 資料來源與授權

- 程式以 [MIT 授權](https://github.com/uni2tw/Uni2Share/blob/main/LICENSE) 釋出。
- IP 對照國家使用 [IP Geolocation by DB-IP](https://db-ip.com)（CC BY 4.0，經由 ip-location-db 取得）。
- iCloud 私密轉送的出口 IP 國家使用 [Apple 公開的清單](https://mask-api.icloud.com/egress-ip-ranges.csv)。
- 國旗圖片來自 [flag-icons](https://github.com/lipis/flag-icons)（MIT）。
- 電影封面搜尋使用 [TMDB](https://www.themoviedb.org) 的 API（選用，需自備 API Key）：This product uses the TMDB API but is not endorsed or certified by TMDB.
