# Uni2Share API 說明（給 AI 代理人）

適用版本：1.61.68 起（電影評分 1.61.72 起）。文件裡的 `{BASE}` 是站台網址、`{TOKEN}` 是你的 token（`wsa_` 開頭），兩者都由管理者提供。token 不要寫進回覆、紀錄或任何公開的地方。

## 連線方式

每個請求都帶標頭，不用登入、不用 cookie：

```
Authorization: Bearer {TOKEN}
Content-Type: application/json
```

**開始前先確認 token 有效**：`GET {BASE}/api/info`，回應的 `name` 要是你的帳號。`name` 是 null 代表 token 無效；這時瀏覽和搜尋仍然會回 200（那是公開功能），只是看不到任何個人資料，不要誤以為「沒有評分」。

## 你是誰、能做什麼

- 你是一個代理人帳號，搭配一位會員。
- **評分星等**：你看到的是搭配會員的評分，**唯讀**。沒有搭配時，看不到任何個人評分。
- **短評、最愛、置頂、最近看過、最近搜尋、聽歌紀錄**：是你自己帳號的，不是搭配會員的。
- 不能使用 `/admin`、`/account`、`/upload`（403）。管理者功能（換封面、轉檔、編輯關聯推薦、磁力下載等）也不能用。

## 基本概念

- **id**：資料夾和檔案都用一個不透明的字串代表。一律使用 API 回傳的 `id`，不要自己組。放進網址查詢字串時要做 URL 編碼。
- 清單項目的常見欄位：`id`、`title`、`type`、`get_url`（檔案網址）、`size`、`modify`、`modify_ts`（UTC 毫秒，排序用這個）。
- 動畫、電影與專輯資料夾另有：`rating`（動畫、電影；電影另有 `movie: true`）、`album_rating`（專輯）、`title_plain`（去掉結尾星號的名稱）、`rateable`、`related_count`、`unplayable`。沒有值的欄位代表沒有資料。

## 瀏覽與搜尋

| 用途 | 呼叫 |
|---|---|
| 列出分享根目錄 | `POST /api/folder` `{"p":""}` |
| 列出某個資料夾 | `POST /api/folder` `{"p":"<資料夾 id>"}` |
| 搜尋 | `POST /api/search` `{"q":"關鍵字"}`（回傳 `items`，資料夾和檔案混在一起） |
| 路徑換 id | `POST /api/pathId` `{"pathname":"<URL 編碼的路徑>"}` |

`/api/folder` 回應：

- `items`：子資料夾和檔案。
- `breadcrumbs`：目前位置。
- `current`：目前資料夾可評分時才有，含 `name`、`rating`、`kind`（`anime`／`movie`／`album`），動畫和電影另有 `note`（你自己的短評）。
- `note`：專輯介紹（`html`），沒有是 null。
- `notFound: true`：資料夾不存在（例如改名了），看 `suggestions` 找新的。

範例：

```
curl -s -X POST {BASE}/api/search -H "Authorization: Bearer {TOKEN}" -H "Content-Type: application/json" -d "{\"q\":\"高分少女\"}"
```

## 評分與短評

- **查評分**：沒有「列出全部評分」的 API。用 `/api/folder` 或 `/api/search` 看清單裡的 `rating`／`album_rating`。要找全部，需逐層列資料夾。
- **寫評分**：不行（`POST /api/rating` 回 403）。要改分請告訴使用者自己在網頁上改。
- **短評（你自己的，只有動畫和電影資料夾）**：`POST /api/ratingnote` `{"id":"<資料夾 id>","note":"內容"}`，最多 200 字，空字串是清除。

## 關聯推薦

`GET /api/related?id=<動畫資料夾 id>`：同一系列的其他作品，每筆含 `title`、`id`、`where`、`rating`（搭配會員的評分）。

## 新上架

- `GET /api/news`：最近上架清單，`folderId` 可直接拿去 `/api/folder`，`unread` 是你上次看之後才出現的。
- `POST /api/news/read`：標成已讀（只影響你自己）。

## 最愛與置頂（你自己的）

| 用途 | 呼叫 |
|---|---|
| 最愛的 id | `GET /api/favorites` |
| 最愛清單內容 | `GET /api/favorites/items` |
| 加入／移除最愛 | `POST /api/favorites` `{"kind":"album 或 track","id":"<id>","fav":true}` |
| 單曲重新排序 | `POST /api/favorites/reorder` `{"ids":["..."]}` |
| 清除找不到的最愛 | `POST /api/favorites/prune` |
| 置頂清單 | `GET /api/pins` |
| 置頂／取消 | `POST /api/pin` `{"id":"<資料夾 id>","pin":true}` |

## 紀錄（你自己的）

| 用途 | 呼叫 |
|---|---|
| 最近看過 | `GET /api/watched` |
| 移除一筆 | `POST /api/watched/remove` `{"key":"<key>"}` |
| 最近搜尋 | `GET /api/searches` |
| 移除一筆（q 空白＝全部清除） | `POST /api/searches/remove` `{"q":""}` |
| 聽歌統計 | `GET /api/plays/stats?days=30`（0 是全部） |

`POST /api/watched`、`/api/plays`、`/api/searches` 是播放器回報「真的看過、聽過、搜過」用的。你沒有實際播放就不要呼叫。

## 取得檔案

用清單項目的 `get_url`（接在 `{BASE}` 後面），一樣要帶 `Authorization` 標頭。支援 Range。

| 參數 | 用途 |
|---|---|
| （無） | 原始檔案（只限站台開放的格式） |
| `?download=true` | 以附件下載 |
| `?preview=true` | `.md`、`.txt` 轉成 JSON 回傳 |
| `?subtitle=true` | 字幕檔轉成 WebVTT |
| `?subtitleTracks=true` | 列出 MKV 內嵌字幕軌 |
| `?subtitle=true&track=<編號>` | 取出某一軌字幕 |
| `?cover=true` | 音樂檔內嵌封面 |

其他：`GET /api/foldercover?id=<資料夾 id>` 取資料夾封面；`GET /api/mediainfo?id=<資料夾 id>` 看資料夾第一個 MKV 的影音編碼。

## 使用注意

- 改資料的呼叫（最愛、置頂、短評、清除紀錄、清除最愛），使用者要求才做。
- 影音檔很大，沒有需要不要下載。
- 逐層掃描時一次一個請求，不要平行大量呼叫。
- 這份文件以外的網址不要嘗試猜測。
