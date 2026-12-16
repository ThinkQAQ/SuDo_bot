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
- Docker 映像驗證（`docker` job）：建置根目錄 Python 3.11 Bot 映像（`Dockerfile`）與 C# 管理頁映像（`web/Dockerfile`），並啟動 Bot 容器確認 `.env` 與本機髒資料未封裝進映像、啟動範本與資源完整且 HTTP 健康檢查可回應。

每週一台北時間 02:17 重跑檢查。設定 GitHub repository variable `BOT_HEALTH_URL` 後，可探測 Render 上既有 Bot 的 HTTPS 根網址（正式切換至 Northflank 前維持對應 Render）。若 Bot 於 Northflank 未對外開放 HTTP 連接埠，改以平台 Runtime Logs、管理頁「已連線」心跳與 Discord 測試伺服器實際指令回應判斷運行狀態。

## Northflank 雙服務部署與驗收流程

將 Python Discord Bot 與 C# 管理頁部署為同一個 Northflank 專案內的兩個服務（Sandbox 先行驗收，正式切換另行安排）：

1. **Python Discord Bot 服務（`sudo-bot`）**：
   - **Build Context / Dockerfile**：專案根目錄 `/` 與 `/Dockerfile`（Python 3.11、`requirements.txt`、啟動指令 `python main.py`；`.dockerignore` 排除 `.env`、`venv/`、`web/` 與本機 `json/*.json` 使用者狀態，保留 `json/templates/` 與 `json/item.json`）。
   - **執行實例與網路**：固定 **1 個實例** 維持單一 Discord Gateway 連線；**無須公開 HTTP 連接埠**，改以容器內 `HEALTHCHECK`（探測 `127.0.0.1:$PORT/`）或平台內部健康檢查監控程序。
2. **C# 管理頁服務（`sudo-portal`）**：
   - **Build Context / Dockerfile**：沿用 `web/Dockerfile`，以 `web` 為建置 context，對外公開容器 **`8080`** HTTP 連接埠並使用 Northflank HTTPS 網域。
   - **Discord OAuth2 Redirect URI**：`https://<Northflank 管理頁網域>/signin-discord`（Bot 端 `PORTAL_API_URL` 指向該 HTTPS 網址）。
3. **CI 閘門與手動部署驗證**：
   - 關閉 Northflank 自動部署。於 GitHub Actions 確認目標分支之 `Quality and Security` 全數通過後，再於兩個服務手動部署**與 CI 通過結果完全相同的 Commit SHA**，並記錄雙方實際部署 SHA 與記憶體／CPU 觀察數據。
4. **環境變數與測試隔離**：
   - 兩個服務皆需設定一致的 `PORTAL_SHARED_SECRET`，並指向同一個環境對應的 `SUPABASE_URL` 與 `SUPABASE_SERVICE_ROLE_KEY`。
   - Sandbox 驗收階段須使用獨立測試 Bot Token、獨立測試 OAuth Application、獨立測試 Supabase 專案及隔離 Discord 測試伺服器。
5. **Render 切換與回滾步驟**：
   - **切換前準備**：先確認 `docs/web-management-portal-guide.md` 所列本機 `json/` 狀態已完成備份，並記錄 Render 最後穩定版本的 Commit SHA、環境變數清單與部署時間點。
   - **切換至 Northflank**：確認測試驗收通過且人員安排停機窗口後，**先停止 Render 上的正式 Bot**（避免雙 Gateway 同時上線），核對 `BOT_TOKEN`、`OWNER_ID`、`PORTAL_SHARED_SECRET`、`PORTAL_API_URL`、Supabase 與 Discord OAuth2 Redirect URI，再啟動 Northflank 雙服務；完成切換後視需要調整或停用 `BOT_HEALTH_URL` 對 Render 的舊探測。
   - **緊急回滾至 Render**：**先停止 Northflank 正式 Bot**，視需要還原備份的 `json/` 狀態與 Supabase 資料版本相容性檢查，再從 Render Events 重新啟用／部署記錄的前一個已驗證版本，並確認 Discord OAuth2 Redirect URI 與 `PORTAL_API_URL` 切回 Render 網域。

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
