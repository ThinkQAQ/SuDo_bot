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

## 管理頁與資料

等 C# 管理頁進入受驗收的版本後，在同一 Render workspace 建立獨立的 Docker Web Service，使用 .NET 10 runtime、Render 提供的 HTTP 埠及相同的部署門檻。確認公開 HTTPS 網域及 Discord OAuth 回呼，並驗證 Bot 從服務間的介面同步設定。現有主線只有 Python Bot。

部署前備份既有 `json/`，確認 Render 上的資料位置與持久化設定。免費 Web Service 的可寫檔案會在重啟、休眠或重新部署後遺失。付費磁碟只供掛載的服務使用。管理頁狀態與登入金鑰亦要保留。回滾時從 Render Events 選前一個已驗證部署，並重新確認自動部署模式及資料相容性。
