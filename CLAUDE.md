# WhatSearch（Uni2Share）開發規則

個人用的 ASP.NET Core (net6.0) + Vue 3（Options API）檔案分享/搜尋站台。主頁 `WhatSearch/Views/Page/List.cshtml`，管理頁有 Members / Monitor / Security / Convert / Messages / Ratings。

## 溝通

- 預設用繁體中文回覆，簡潔直接。
- 每次回覆結尾附 token 估算，只給區間，例如 `約 200-400 tokens`；無法估算就寫 `無法估算`。
- 回報時要明確寫出「哪些沒測到」（例如手機版面、真實環境、效能）。
- 不要主動截圖或傳圖給使用者；使用者要求才截。平常用 DOM 量測與文字回報。
- 測試用的暫存檔、測試伺服器、暫存資料夾用完要清掉。

## 版本與分支流程

一個版本一個分支，分支名就是版本號（例如 `1.61.15`）。

1. **新功能先評估**：先說明做法、風險、有疑問的假設，然後等使用者說「開 X.Y.Z 做」才動手。使用者已明確要求的小修正可直接做。
2. 「開 X.Y.Z 做」→ 從最新的 `main` 建立分支 `X.Y.Z`。
   - 上一個分支還有未 commit 的變更時，不要開新分支，先請使用者 commit。
3. 修改時一併更新：
   - `WhatSearch/WhatSearch.csproj` 的 `<Version>`
   - `CHANGELOG.md` 在最上方（`## X.Y` 區塊的第一條）加一條（`- **X.Y.Z**：說明`，一兩行；新的次版號就新增 `## X.Y` 區塊）
   - 功能的行為或設定真的有變時，才同步改 `docs/功能細節.md`（詳細說明）與 `README.md`（只放專案介紹與總覽，不寫版本紀錄）；README 同時是站內 `/about` 頁，連結請用 GitHub 完整網址
4. **不直接 commit 到 `main`**，也不 force push。
5. 使用者說「commit X.Y.Z 然後 push」才 commit 並 push：
   - commit 訊息第一行 `X.Y.Z 簡短說明`，結尾加上
     `Co-Authored-By: Claude Sonnet 5.5 <noreply@anthropic.com>`
   - push 後用 `git ls-remote --heads origin X.Y.Z` 確認遠端有這個分支
   - 回覆附上 PR 連結 `https://github.com/uni2tw/Uni2Share/pull/new/X.Y.Z`（PR 由使用者自己開、自己合併）
6. 使用者說「我合併了 切回main 拉最新」→ `git checkout main`、`git pull`，回報合併 commit 與 `git stash list`。

## 檔案格式

- 換行一律 CRLF。已經有 BOM 的檔案（如 `List.cshtml`、`Security.cshtml`，不確定就用 `file` 確認）保留 BOM；新檔案不加 BOM。
- 用 Edit 改單行最安全；`sed -i` 與 bash heredoc 容易弄壞 CRLF 或反斜線，改完用 `git diff --stat` 確認沒有整檔變動。

## 架構重點

- 靜態檔只在 `/assets` 底下提供（例如 `/assets/images/flags/tw.svg`）。
- 資料存在 `data/` 底下的 JSON（會員、搜尋紀錄、黑名單、IP 國家等），寫檔用 `SafeFile.WriteAllTextAtomic`。
- Middleware 順序（`Startup.cs`）：`BlacklistMiddleware` 最前面，之後是 `AbnormalRequestMiddleware`。取得來源 IP 一律用 `ClientIpResolver.Resolve`（只信任受信任 Proxy 的 `X-Forwarded-For`）。
- 管理頁 API 放在 `PageController`，加 `[RoleAuthorize("Admin")]`。
- 站台已改成 https（2026-12 起），需要 secure context 的瀏覽器 API（例如 Web Share、clipboard）原則上可用；1.40.2 的分享面板還沒在 https 下實測。

## 測試方式

- `dotnet build WhatSearch -c Debug -o <暫存資料夾>`，在暫存資料夾複製 `wwwroot`、寫測試用 `config.json` 與 `data/userData/users.json`（放測試用管理者 token），用 `ASPNETCORE_URLS=http://localhost:<port>` 啟動。
- 瀏覽器端把 cookie `WhatSearch_Auth` 設成測試 token；模擬來源 IP 用 `X-Forwarded-For`（localhost 是受信任 Proxy）。
- 結束用 `POST /admin/shutdown` 關閉伺服器，再刪掉暫存資料夾。
