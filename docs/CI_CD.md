# SuDo_bot 在 Render 的 CI/CD

## 既有 Bot 服務

GitHub Actions 在 PR 及推送到 `master` 或 `main` 時執行檢查。Render 負責建置及部署。

1. 在既有 Render **Web Service** 確認以 GitHub 整合連結本專案，部署分支設為目前主線 `master`。主線更名後再調整分支。
2. 原生 Python 服務使用 `pip install -r requirements.txt` 建置，以 `python main.py` 啟動。設定 `PYTHON_VERSION=3.11.11` 或經驗證的較新 3.11 修補版。原有 `BOT_TOKEN`、`OWNER_ID` 留在 Render 環境變數。已有自訂建置或啟動指令的服務應先比對差異。
3. 在 Render Settings 將 **Auto-Deploy** 改為 **After CI Checks Pass**，並將 **Health Check Path** 設為 `/`。Bot HTTP 端點會讀取 Render 的 `PORT`。原本每個 push 自動部署的服務，應在 CI 變更合併前先切換部署模式。
4. 在 GitHub 加上 PR 保護，要求品質檢查通過。合併後於 Render Events 核對部署提交及狀態，並從測試伺服器確認 Bot 能回應指令。

Render 建立新服務時的首次部署須另行確認。此流程直接接既有 GitHub-linked 服務，無需將 Deploy Hook 或 API key 交給 GitHub Actions。

## 檢查範圍

- Python 編譯、Ruff、Flask 離線冒煙測試及既有回歸測試。
- 以已安裝版本進行套件稽核。Git 來源的 `youtube-dl` 鎖定提交，列入稽核排除報告。PyPI 公告掃描未涵蓋該套件，更新 Git 提交時須另外核對上游。其他執行套件仍以嚴格模式檢查。
- Gitleaks 掃描 Git 歷史，Semgrep 在 Python 3.11 執行並上傳 SARIF。掃描發現供審查。
- C# 專案存在時執行 .NET 10 建置、NuGet 稽核及對應測試。管理頁整合測試應跨平台啟動 Release DLL。

每週一台北時間 02:17 重跑檢查。設定 GitHub repository variable `BOT_HEALTH_URL` 後，可探測 Render 上既有 Bot 的 HTTPS 根網址。HTTP 回應用來檢查 Web 程序，Discord Gateway 連線從 Bot 實際回應或心跳判斷。

## 管理頁、Render Docker 與 Supabase 持久化

C# 管理頁透過多階段 `.NET 10` Dockerfile（`web/Dockerfile`）部署為獨立的 Render Web Service，Python Bot 則繼續維持既有原生 Python 部署（`pip install -r requirements.txt` 與 `python main.py`）：

1. **Supabase PostgreSQL 初始化與匯入**：
   - 於 Supabase SQL Editor 執行 `supabase/migrations/001_welcome_portal_persistence.sql`，建立 `welcome_guild_settings`、`welcome_apply_failures` 資料表、RLS 與 5 個資料庫端原子更新 RPC 函式（若先前已執行過舊版 SQL，可直接重複執行此檔以補齊 RPC 函式）。
   - 若需將既有歡迎設定匯入 Supabase，於設定好環境變數後執行 `python scripts/import_welcome_to_supabase.py --file json/member_welcome.json`（可先加 `--dry-run` 預覽）。銀行（`bank.json`）、提醒（`reminder.json`）與身分組（`role_msg.json`）資料維持現狀。
2. **Render C# 管理頁 Docker Web Service 設定**：
   - **Runtime**：`Docker`
   - **Root Directory**：`web`
   - **Dockerfile Path**：`Dockerfile`（本機驗證建置指令：`docker build -f web/Dockerfile web`）
   - **Auto-Deploy**：`After CI Checks Pass`
   - **Health Check Path**：`/`（Kestrel 自動讀取 Render 注入的 `PORT` 環境變數監聽 `0.0.0.0:$PORT`）
   - **Discord OAuth2 Redirect URI**：於 Discord Developer Portal 新增 `https://<你的管理頁網域>.onrender.com/signin-discord`
3. **Render 環境變數（正式與測試憑證僅存放於 Render 環境變數，不得進入 Git）**：
   - **C# 管理頁 Web Service**：`DISCORD_CLIENT_ID`、`DISCORD_CLIENT_SECRET`、`BOT_TOKEN`、`OWNER_ID`、`PORTAL_SHARED_SECRET`、`SUPABASE_URL`、`SUPABASE_SERVICE_ROLE_KEY`。
   - **Python Bot Web Service**：保留既有 `BOT_TOKEN`、`OWNER_ID`，並新增 `PORTAL_API_URL`（指向管理頁 HTTPS 網址）、`PORTAL_SHARED_SECRET`（與管理頁一致）、`SUPABASE_URL`、`SUPABASE_SERVICE_ROLE_KEY`。

部署前備份既有 `json/`。免費 Web Service 的容器本地檔案會在重啟、休眠或重新部署後重置；歡迎設定、已套用版本與套用失敗紀錄已改存於 Supabase PostgreSQL，雙服務重啟後皆可自動復原，不會被容器內舊 `member_welcome.json` 覆蓋。登入 Session Ticket 目前保存於管理頁記憶體，重啟後重新登入 Discord 即可。回滾時從 Render Events 選前一個已驗證部署，並重新確認自動部署模式及資料相容性。
