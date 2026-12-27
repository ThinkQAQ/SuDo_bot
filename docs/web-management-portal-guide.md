# SuDo_bot 網頁管理端：資料交換、啟動步驟與測試指南

本文件對應需求規格 [`docs/requirements/web-management-portal.md`](requirements/web-management-portal.md) 與 [`docs/requirements/northflank-deployment.md`](requirements/northflank-deployment.md)，記錄 C# 網頁管理端（`web/SuDoBot.Web`）與既有 Python／Disnake Bot 的資料交換方式、設定套用時機、既有 JSON 盤點與備份還原規格，以及 Render／Northflank 測試環境啟動與人工驗證步驟。

---

## 1. 架構與職責隔離

1. **C# 網頁管理端（`web/SuDoBot.Web`，ASP.NET Core `.NET 9`／`.NET 10`）**
   - 單一入口（`/`）同時提供 **伺服器管理介面**（`/?mode=server`）與 **Bot 擁有者唯讀後台**（`/?mode=owner`），並在未顯式指定 `ASPNETCORE_URLS` 時自動支援 Render 的 `PORT` 環境變數與反向代理 `X-Forwarded-Proto`。
   - 負責 Discord OAuth2 登入（`identify`、`guilds`），並透過 `ServerSideTicketStore` 將 OAuth `access_token` 保留於伺服器端記憶體，瀏覽器 Cookie（`HttpOnly`、`SameSite=Lax`）只保存不透明的 Session Key。
   - **逐次請求即時權限檢查（`DiscordApiPermissionService`）**：每次存取伺服器清單、讀取歡迎設定或送出修改時，後端皆即時向 Discord API 核對目標伺服器是否已安裝 SuDo_bot，以及登入者當下是否仍為該伺服器擁有者或具備 `Administrator`（`0x8`）權限；權限一旦撤銷或移除，後續請求立即以 `403 Forbidden` 拒絕。
   - 支援 **Supabase PostgreSQL 持久化（`SupabaseWelcomePersistenceBackend`）**：當設定 `SUPABASE_URL` 與 `SUPABASE_SERVICE_ROLE_KEY` 時，歡迎設定、已套用版本、待套用／失敗狀態與近期套用失敗紀錄皆持久化於 Supabase PostgreSQL（`welcome_guild_settings`、`welcome_apply_failures`）；未設定時自動退回本機 `web/SuDoBot.Web/App_Data/portal-state.json` 原子檔案儲存。

2. **Python／Disnake Bot（`cogs/portal_sync.py`、`cogs/member.py`、`util/welcome_store.py`、`util/supabase_welcome.py`）**
   - 保留既有 Slash 指令（`/avatar`、`/set_join_ch`、`/set_remove_ch`）與其他 Cog 行為；銀行（`bank.json`）、提醒（`reminder.json`）與身分組（`role_msg.json`）維持現狀不變。
   - 啟動時自動從 Supabase／網頁端同步復原最新 `applied_version` 設定，確保容器重啟後即便本地 `json/member_welcome.json` 重置回舊版，也不會覆蓋雲端已生效設定。

---

## 2. 資料交換方式與設定套用時機

C# 網頁端與 Python Bot 透過受內部共用密鑰保護的本機 HTTP JSON 端點交換狀態，所有內部請求皆須帶上 `X-Bot-Shared-Secret` 標頭（C# 端以常數時間 `CryptographicOperations.FixedTimeEquals` 比對）：

### 2.1 週期同步與心跳：`POST /internal/bot/sync`

- **觸發時機**：Python Bot 啟動就緒後，由 `PortalSync` Cog 背景迴圈預設每 **5 秒**（可由 `PORTAL_SYNC_INTERVAL_SECONDS` 調整）呼叫一次；Cog 卸載時亦會盡力回報一次 `isConnected = false`。若未設定 `PORTAL_API_URL` 或 `PORTAL_SHARED_SECRET`，Bot 維持獨立運作不報錯。
- **Bot 上行內容**：
  - `isConnected`：Discord Gateway 連線就緒狀態。
  - `botTag`：Bot 顯示名稱。
  - `guilds`：目前已加入的伺服器清單（ID、名稱、成員數）、各伺服器中文字頻道的發訊權限檢查結果（Bot 同時具備 `view_channel` 與 `send_messages` 時 `canSendWelcomeMessage = true`），以及各伺服器目前生效中的歡迎設定種子（供首次同步匯入既有 `member_welcome.json` 資料）。
- **網頁端下行內容**：
  - `pendingDirectives`：各伺服器狀態為 `Pending`（`等待套用`）的最新設定版本清單（含 `guildId`、`version`、`enabled`、`channelId`、`welcomeMessage`）。
  - `authoritativeApplied`：目前已確認生效的各伺服器設定版本摘要，供容器重啟後的 Bot 對齊最新已套用版本。

### 2.2 套用結果確認：`POST /internal/bot/ack`

- **版本狀態轉換**：
  1. 伺服器管理者於網頁端儲存變更時，C# 後端先驗證身分、伺服器管理資格、訊息長度與目標頻道可發訊狀態。驗證通過後產生新版本號（`vN`），標記為 **`等待套用`（`Pending`）**，此時原生效設定 `AppliedConfig` 保持不變。
  2. Python Bot 在下一次同步收到 `vN` 後，再次在 Bot 端即時檢查：Bot 是否仍在該伺服器、目標頻道是否仍存在、是否為文字頻道、以及 Bot 當下是否具備 `view_channel` 與 `send_messages` 權限，通過後才原子寫入 `json/member_welcome.json`。
  3. **套用成功**：Bot 回報 `ack(success=true, version=vN)`，網頁端收到確認後才將 `vN` 升格為 `AppliedConfig` 並顯示 **`已套用`**。
  4. **套用失敗**（或儲存前頻道驗證失敗）：Bot **不覆寫**既有 `member_welcome.json`，並回報 `ack(success=false, version=vN, reason=...)`；網頁端將該次嘗試標記為 **`套用失敗`**、顯示具體原因、寫入擁有者後台的「近期設定套用失敗紀錄」，同時保留先前已確認生效的 `AppliedConfig` 持續運作。

### 2.3 擁有者後台連線狀態判定

- 從未收到任何回報：`連線狀態 = 未知`、`最後回報時間 = 尚未回報`。
- 狀態檔無法讀取或損毀：`連線狀態 = 未知`、`最後回報時間 = 尚未回報`。
- 距離最後回報未超過逾時門檻（預設 **30 秒**，`Portal:HeartbeatTimeoutSeconds`）：依回報顯示 `已連線` 或 `離線`。
- 距離最後回報超過逾時門檻：`連線狀態 = 未知`，並保留最後一次回報時間供排查。

---

## 3. 既有 `json/member_welcome.json` 相容性與隔離規格

既有檔案結構：

```json
{
    "958974114725527572": {
        "member_join_channel": "988661624883781674",
        "member_remove_channel": "988661624883781674"
    }
}
```

擴充後結構（按伺服器 ID 獨立鍵值隔離，向下相容）：

```json
{
    "958974114725527572": {
        "member_join_channel": "988661624883781674",
        "member_remove_channel": "988661624883781674",
        "welcome_enabled": true,
        "welcome_message": "Welcome {user}!",
        "applied_version": 2
    }
}
```

- 舊資料未包含 `welcome_enabled` 與 `welcome_message` 時，當 `member_join_channel` 非空即視為啟用，且預設訊息為 `Welcome {user}!`（展開後為 `Welcome <@成員ID>!`，與原行為完全一致）。
- 支援佔位符：`{user}` 替換為 `<@成員ID>`、`{server}` 替換為伺服器名稱（採單次正則替換，訊息中含有其他 `{...}` 字元不會觸發格式化例外）。
- 於網頁端選擇「停用／不發送」時，`welcome_enabled` 設為 `false`、`member_join_channel` 清空，保留 `member_remove_channel` 與先前編輯的訊息樣板，且不影響其他伺服器。

---

## 4. 測試環境設定與啟動步驟

> 注意：請使用隔離的 Discord 測試伺服器與測試帳號，勿將真實憑證提交至 Git。以下設定皆為範例假值。

### 4.1 Discord Developer Portal 設定

1. 於 Discord Developer Portal 選取測試用 Application，進入 **OAuth2**：
   - 記下 `Client ID` 與 `Client Secret`。
   - 在 **Redirects** 新增：`http://localhost:5000/signin-discord`（若更改網頁連接埠請對應調整）。
2. 在 **Bot** 頁面確認已開啟 **Server Members Intent**（專案既有 `main.py` 使用 `Intents.all()`）。

### 4.2 環境變數設定（根目錄 `.env` 範例，請勿提交）

C# 網頁端與 Python Bot 皆支援讀取專案根目錄 `.env`（或系統環境變數）：

```dotenv
# BOT_TOKEN 請在本機填入測試 Bot 的 Token
OWNER_ID=123456789012345678
DISCORD_CLIENT_ID=<DISCORD_APPLICATION_ID>
DISCORD_CLIENT_SECRET=<YOUR_DISCORD_CLIENT_SECRET>
PORTAL_SHARED_SECRET=<YOUR_PORTAL_SHARED_SECRET>
PORTAL_API_URL=http://127.0.0.1:5000
PORTAL_SYNC_INTERVAL_SECONDS=5
# 如需啟用 Supabase PostgreSQL 持久化，請一併於本機或 Render 環境變數設定 SUPABASE_URL 與 SUPABASE_SERVICE_ROLE_KEY
```

### 4.2.1 Supabase 資料表建立與舊 JSON 匯入

1. 於獨立的 Supabase 測試／正式專案開啟 **SQL Editor**，依序執行：
   - [`supabase/migrations/001_welcome_portal_persistence.sql`](../supabase/migrations/001_welcome_portal_persistence.sql)：建立 `public.welcome_guild_settings`、`public.welcome_apply_failures` 與歡迎設定原子更新 RPC。
   - [`supabase/migrations/002_guild_settings_expansion.sql`](../supabase/migrations/002_guild_settings_expansion.sql)：補齊離開通知版本化套用狀態欄位與 RPC（`save_pending_leave_setting`、`ack_leave_setting_version`），並建立訊息紀錄資料表 `public.guild_message_log_settings`、RLS 與原子更新 RPC（`seed_guild_message_log_if_absent`、`save_pending_message_log_setting`、`ack_message_log_setting_version`、`apply_slash_message_log_mutation`；可重複執行以原地升級）。
   - [`supabase/migrations/005_ticket_center_mvp.sql`](../supabase/migrations/005_ticket_center_mvp.sql)：增量建立工單中心資料表 `public.guild_ticket_settings`、`public.guild_tickets`（含單一未結案工單 partial unique index）、`public.guild_ticket_audit_logs`（不含問題正文或對話內容），以及面板儲存／發布分離、原子開單、單一勝者競態接單、兩階段封存與頻道存在對帳 RPC（上線順序：先於隔離 Supabase 套用 `001` → `002` → `005`，`003`、`004` 保留給獨立的入群引導功能，再將 `SuDo-Portal` 與單實例 `Sudo-Bot` 部署同一提交 SHA；回退應用程式版本時保留既有工單資料列與 Discord 頻道，不執行刪表）。
   - 工單上線前，先確認兩服務的 `SUPABASE_URL`、`SUPABASE_SERVICE_ROLE_KEY` 與 `PORTAL_SHARED_SECRET` 一致，Bot 的 `PORTAL_API_URL` 指向對應 Portal。已套用的腳本不重跑。先備份隔離庫，若另有工單草稿資料表或版本，停止並核對結構。確認 `005` 成功後，先部署 Portal 再啟動 Bot，避免新舊 Bot 同時連線。若需回退，停止新 Bot、還原 Portal 和 Bot 至上一對相容版本，保留工單表與頻道供後續復原。
   - 接單後由資料庫記錄唯一負責人。`005` 的 `claim_synced` 在卡片和頻道公告都確認後才設為真。原卡片重試或單實例 Bot 啟動後每 60 秒會補做未完成的操作。請保留 Bot 的讀取訊息歷史權限與原卡片。若隔離庫曾套用舊版工單 `005`，須先補上本版新增的欄位、`confirm_ticket_claim_sync` 函式及其權限，再啟動 Bot。
   - Sandbox 請用兩名一般成員和兩名客服測試。確認僅儲存時未發文、發布後更新沿用同一訊息、刪除後可重發。測試重複送單、旁人不可見、兩位客服同時接單與撤銷身分組。暫時取消 Bot 的封存分類管理權限，確認失敗未結案，恢復後重試並核對申請者失去存取、舊按鈕停用、佇列篩選和重啟後狀態。封存頻道依伺服器保留政策人工清理。
2. 使用匯入工具將既有 `json/member_welcome.json` 與 `json/msg_manage_setting.json` 匯入 Supabase（預設採冪等保護，不會覆蓋雲端已存在設定；銀行、提醒與身分組 JSON 不會被更動）：
   ```powershell
   # 先預覽將匯入的伺服器清單（不寫入雲端）
   .\venv\Scripts\python.exe scripts/import_welcome_to_supabase.py --file json/member_welcome.json --msg-file json/msg_manage_setting.json --dry-run

   # 正式執行匯入（若需強制覆寫既有列可加 --force）
   .\venv\Scripts\python.exe scripts/import_welcome_to_supabase.py --file json/member_welcome.json --msg-file json/msg_manage_setting.json
   ```

### 4.2.2 Render／Northflank 部署設定與環境變數對照

- **Northflank 雙服務設定**：
  - **Python Bot（`sudo-bot`）**：Build Context 設為 `/`、Dockerfile 路徑設為 `/Dockerfile`、維持單一實例（`1 instance`）、無須公開 HTTP 連接埠（使用內部健康檢查）。
  - **C# 管理頁（`sudo-portal`）**：Build Context 設為 `/web`、Dockerfile 路徑設為 `/web/Dockerfile`、對外開放容器 `8080` 埠並設定 Northflank HTTPS 網域（OAuth2 Redirect URI 為 `https://<Northflank網域>/signin-discord`）。
- **Render 雙服務設定**：
  - **C# 管理頁（Render Docker Web Service）**：`Runtime: Docker`、`Root Directory: web`、`Dockerfile Path: Dockerfile`、`Health Check Path: /`。
  - **Python Bot（Render Native Python Web Service）**：維持既有 `pip install -r requirements.txt` 與 `python main.py` 部署流程。
- **環境變數清單**（所有正式與測試憑證僅存放於 Render 環境變數面板，切勿提交至 Git）：

| 環境變數 | C# 管理頁 | Python Bot | 用途說明 |
| :--- | :---: | :---: | :--- |
| `DISCORD_CLIENT_ID` | 必填 | - | Discord Application Client ID |
| `DISCORD_CLIENT_SECRET` | 必填 | - | Discord OAuth2 Client Secret |
| `BOT_TOKEN` | 必填 | 必填 | Discord Bot Token（管理頁用於即時權限與頻道驗證） |
| `OWNER_ID` | 必填 | 必填 | Bot 擁有者 Discord 帳號 ID |
| `PORTAL_SHARED_SECRET` | 必填 | 必填 | Web 與 Bot 內部同步 API 共用密鑰（兩邊須一致） |
| `PORTAL_API_URL` | - | 必填 | C# 管理頁公開網址（例如 `https://<portal>.onrender.com`） |
| `SUPABASE_URL` | 必填 | 必填 | Supabase 專案網址（`https://<project-ref>.supabase.co`，兩服務須指向同一環境專案） |
| `SUPABASE_SERVICE_ROLE_KEY` | 必填 | 必填 | Supabase 後端密鑰（同時支援新版 `sb_secret_*` Secret Key 與舊版 `service_role` JWT；亦可設於別名 `SUPABASE_SECRET_KEY`） |

### 4.2.3 Northflank／雲端環境歡迎設定讀取排查與驗證要點

1. **Supabase 新版 `sb_secret_*` 金鑰與 Data API 標頭規範**：
   - 新版 `sb_secret_*` 金鑰並非 JWT，對 PostgREST（`/rest/v1/*`）發送請求時**只能放入 `apikey` 標頭**；若同時放入 `Authorization: Bearer ...`，Supabase Data API 會因嘗試解析 JWT 而回傳 `HTTP 401`（`PGRST301 / JWSError JWSInvalidCompact`）。
   - `SupabaseWelcomePersistenceBackend`（C#）與 `SupabaseWelcomeClient`（Python）已自動依金鑰字首分流：`sb_*` 金鑰僅送出 `apikey` 標頭，舊版 JWT 金鑰則保留 `apikey` 與 `Authorization: Bearer` 雙標頭，並自動去除環境變數誤帶的首尾引號或尾端 `/rest/v1`。
2. **確認資料表、序列與 RPC 權限生效**：
   - 於目標測試 Supabase 專案的 **SQL Editor** 執行最新版 [`supabase/migrations/001_welcome_portal_persistence.sql`](../supabase/migrations/001_welcome_portal_persistence.sql)，確認 `welcome_guild_settings`、`welcome_apply_failures` 資料表、Identity 序列及 5 個原子 RPC 函式皆已對 `service_role` 明確授予權限，並撤銷 `anon`／`authenticated` 直接存取。
3. **Runtime Logs 追蹤與敏感資訊遮蔽**：
   - 當 `GET /api/guilds/{guildId}/welcome` 或 `PUT /api/guilds/{guildId}/welcome` 發生上游依賴錯誤時，管理頁會離開載入狀態、顯示「暫時無法讀取設定」（附帶 `追蹤碼`）、將目前生效設定標示為「無法確認」並停用儲存。
   - 可於 Northflank `sudo-portal` **Runtime Logs** 以該 `TraceId` 對照 `UpstreamMethod`、`UpstreamPath`、`UpstreamStatus` 與 `UpstreamCode`（所有金鑰與憑證均自動遮蔽為 `[REDACTED]`），修復後點擊「重新讀取」即可恢復編輯。
   - 若需回滾資料庫權限調整，可重新執行前一版已驗證的 SQL 遷移檔並將 `sudo-portal`／`sudo-bot` 切回前一個通過 CI 的部署 SHA。

### 4.2.3 本機 `json/` 檔案盤點、備份還原與 Northflank Sandbox 持久化限制

除 `member_welcome.json` 已遷移至 Supabase PostgreSQL 外，其餘 Cog 目前仍讀寫容器本機 `json/` 目錄。容器重新部署時未掛載持久化卷的本機目錄會恢復為 `json/templates/` 初始範本，因此已提供 [`scripts/json_state_backup.py`](../scripts/json_state_backup.py) 進行結構驗證與帶 SHA-256 校驗和的備份還原：

| 檔案路徑 | 所屬 Cog／模組 | 持久化現況 | 性質／處理原則 |
| :--- | :--- | :--- | :--- |
| `json/member_welcome.json` | `cogs/member.py`、`cogs/portal_sync.py`、`util/welcome_store.py` | **Supabase PostgreSQL** + 本機快取 | 歡迎設定與版本由雲端復原，僅保留範本入鏡。 |
| `json/item.json` | `cogs/image.py` | 靜態素材範本（`./img/gura_a.jpg`） | `.dockerignore` 保留此檔入鏡，無使用者寫入狀態。 |
| `json/bank.json` | `cogs/property.py`、`util/bank_sys.py` | **僅本機 JSON** | 銀行／錢包／背包；重部署需備份還原或持久化卷。 |
| `json/reminder.json` | `cogs/reminder.py` | **僅本機 JSON** | 待觸發提醒佇列；重部署需備份還原或持久化卷。 |
| `json/role_msg.json` | `cogs/role.py` | **僅本機 JSON** | 反應身分組綁定；重部署需備份還原或持久化卷。 |
| `json/msg_manage_setting.json` | `cogs/msg_manage.py` | **僅本機 JSON** | 訊息紀錄／忽略頻道；重部署需備份還原或持久化卷。 |
| `json/setting.json` | `cogs/error_handle.py` | **僅本機 JSON** | 擁有者 Debug 通知頻道；重部署需備份還原或持久化卷。 |

1. **盤點、備份與還原指令**：
   ```powershell
   # 檢視所有 json/ 檔案盤點結果
   .\venv\Scripts\python.exe scripts/json_state_backup.py inventory

   # 重新部署前匯出所有可變使用者 JSON 狀態（含 SHA-256 校驗和）
   .\venv\Scripts\python.exe scripts/json_state_backup.py backup --output backups/json-state.json

   # 預覽驗證還原檔（不寫入磁碟），再實際寫回目標目錄
   .\venv\Scripts\python.exe scripts/json_state_backup.py restore --input backups/json-state.json --dry-run
   .\venv\Scripts\python.exe scripts/json_state_backup.py restore --input backups/json-state.json
   ```
2. **Northflank Sandbox 正式切換阻擋項與替代方案**：
   - 若 Northflank 免費 Sandbox 方案無法為 Python Bot 服務掛載持久儲存卷（Persistent Volume）或單一容器在休眠／重部署後清除 `/app/json`，將導致 `bank.json`、`reminder.json`、`role_msg.json`、`msg_manage_setting.json` 與 `setting.json` 資料遺失——**此項目列為正式環境切換至 Northflank 前的阻擋項**。
   - **替代方案**：(a) 正式切換前升級為支援持久化磁碟並掛載 `/app/json` 之 Northflank 付費服務（掛載後執行一次 `python scripts/json_state_backup.py init` 或 `restore` 初始化）；或 (b) 比照歡迎設定將上述 5 個 JSON 狀態遷移至 Supabase PostgreSQL 後再行切換。

### 4.2.4 本機 Docker 建置與雙容器驗證指令

```powershell
# Python Bot 映像建置與容器離線檢查（根目錄為 context）
docker build -f Dockerfile -t sudobot-bot:local .
docker run --rm --env-file .env sudobot-bot:local python scripts/json_state_backup.py verify

# C# 管理頁映像建置（web 目錄為 context，對外 8080 埠）
docker build -f web/Dockerfile -t sudobot-portal:local web
```

### 4.3 啟動網頁端與 Bot

1. **啟動 C# 網頁管理端**（預設監聽 `http://localhost:5000`）：
   ```powershell
   dotnet run --project web/SuDoBot.Web/SuDoBot.Web.csproj --urls http://localhost:5000
   ```
2. **啟動 Python Discord Bot**（另開終端機於專案根目錄執行）：
   ```powershell
   .\venv\Scripts\python.exe main.py
   ```
3. 以瀏覽器開啟 `http://localhost:5000` 進行登入與操作。

### 4.4 執行自動化測試（不接觸正式 `json/` 與真實 Token）

```powershell
# C# 網頁端 Release 建置與權限／模式切換／版本狀態機自動化測試
dotnet build web/SuDoBot.Web/SuDoBot.Web.csproj --configuration Release
dotnet run --project web/SuDoBot.Web.Tests/SuDoBot.Web.Tests.csproj --configuration Release

# Python 歡迎設定相容性、Cog 載入最小啟動檢查與跨平台 Release DLL 端對端同步測試
.\venv\Scripts\python.exe -m unittest discover -s tests -v
```

---

## 5. Discord 測試伺服器人工驗證清單

以下為自動化測試無法取代的真實 Discord OAuth2 與伺服器互動驗證步驟（對應需求文件驗收條件 1–7）：

1. **角色授權與擁有者拒絕（條件 1、2）**
   - 準備測試伺服器 A、B 並邀請測試 Bot 加入。
   - 以僅具伺服器 A `Administrator`（非 Bot 擁有者）的測試帳號登入 `http://localhost:5000`：
     - 確認下拉清單只出現伺服器 A，不出現伺服器 B。
     - 瀏覽 `http://localhost:5000/?mode=owner` 或呼叫 `GET /api/owner/dashboard`，確認回應 `403`。
     - 以瀏覽器開發者工具對 `/api/guilds/<伺服器B_ID>/welcome` 發送 `GET`／`PUT`，確認回應 `403` 且伺服器 B 設定未變。
2. **雙重資格模式切換（條件 3）**
   - 以設定為 `OWNER_ID` 且僅具伺服器 A 管理權限的帳號登入：
     - 確認頂部可切換「伺服器管理介面」與「Bot 擁有者後台」。
     - 確認在伺服器管理介面仍無法存取未具管理資格的伺服器 B。
3. **未登入與即時撤銷管理權限（條件 4）**
   - 無痕視窗未登入直接存取 `/api/guilds`、`/api/owner/dashboard` 確認回應 `401`。
   - 在測試帳號已登入狀態下，於 Discord 移除該帳號在伺服器 A 的 `Administrator` 身分組，不重新登入直接點選「重新讀取」或「儲存變更」，確認後端立即以 `403` 拒絕。
4. **歡迎訊息套用與伺服器隔離（條件 5）**
   - 修改伺服器 A 的歡迎頻道與訊息（例如 `歡迎 {user} 加入 {server}！`）並儲存，確認狀態先顯示 `等待套用`，約 5 秒內 Bot 同步確認後自動轉為 `已套用`。
   - 以另一測試小號加入伺服器 A，確認指定頻道發出新歡迎訊息且正確提及新成員與伺服器名稱；測試加入伺服器 B，確認伺服器 B 維持原行為。
5. **無效頻道與 Bot 套用失敗保留原設定（條件 6）**
   - 嘗試以 API 送出不存在或 Bot 無發訊權限的頻道 ID，確認介面顯示錯誤訊息且原生效設定不變。
   - 選取有效頻道儲存後，在 Bot 下次同步前移除 Bot 於該頻道的「發送訊息」權限（或暫時調長 `PORTAL_SYNC_INTERVAL_SECONDS=15` 以便操作），確認同步後介面顯示 `套用失敗` 與失敗原因，且新成員加入伺服器 A 時仍以先前可用的頻道與訊息發送。
6. **擁有者唯讀後台核對（條件 7）**
   - 切換至「Bot 擁有者後台」，確認正確顯示 `已連線`、最後回報時間、已加入的測試伺服器清單，以及步驟 5 產生的失敗紀錄（含時間、目標伺服器與原因），且頁面上無任何修改控制項。
7. **Supabase 雙服務重啟與伺服器隔離驗證**
   - 於獨立 Supabase 測試專案與隔離 Discord 測試伺服器 A、B 環境中：
     1. 先匯入或建立伺服器 A、B 初始歡迎設定。
     2. 以具備伺服器 A 管理權限的帳號透過 Discord 登入管理頁，修改伺服器 A 的歡迎頻道與歡迎訊息並儲存，確認狀態轉為 `已套用`。
     3. **同時重啟 C# 管理頁與 Python Bot 兩個服務**（於 Render 執行 Manual Restart／Redeploy，或本機停止兩個程序並重啟）。
     4. 重啟完成後，重新開啟管理頁確認伺服器 A 的已套用版本與設定、伺服器 B 的原設定及擁有者後台的失敗紀錄均完整保留。
     5. 以測試小號加入伺服器 A，確認收到修改後的新歡迎訊息；加入伺服器 B，確認伺服器 B 仍維持原本的歡迎訊息與頻道。
8. **Northflank 雙服務與測試 Bot 線上驗證（對應 Northflank 部署需求）**
   - 關閉 Northflank 自動部署後，核對 `sudo-bot` 與 `sudo-portal` 皆部署與 GitHub Actions 全綠相同的 Commit SHA。
   - 以測試 Discord OAuth 應用程式透過 HTTPS 完成登入，確認管理頁呈現「已連線」與測試伺服器清單。
   - 於 Discord 測試伺服器對測試 Bot 執行 Slash 指令（例如 `/avatar` 或 `/set_join_ch`），並從管理頁修改歡迎設定驗證 Bot 套用與「已套用」顯示。
   - 手動 Restart／Redeploy 兩個服務，確認歡迎設定由 Supabase 復原；若測試銀行或反應身分組，使用 `scripts/json_state_backup.py backup`／`restore` 或測試 Volume 驗證資料保留，並記錄兩個服務的記憶體與 CPU 用量觀察。
