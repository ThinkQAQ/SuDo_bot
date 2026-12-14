using System.Net;
using System.Text;
using SuDoBot.Web.Models;

namespace SuDoBot.Web.Services;

public static class PortalPageRenderer
{
    public static string RenderLoginPage(bool oauthConfigured, string? errorMessage = null)
    {
        var sb = new StringBuilder();
        AppendHtmlHeader(sb, "登入 - SuDo_bot 管理後台", csrfToken: null);
        sb.AppendLine("""
            <main class="login-shell">
              <section class="erp-card login-card">
                <div class="login-brand-mark" aria-hidden="true">SD</div>
                <div class="brand-pill">SuDo_bot 管理工作區</div>
                <h1>SuDo_bot 管理後台</h1>
                <p class="muted">請使用 Discord 帳號驗證身分，系統將依權限開啟伺服器管理工作區或 Bot 擁有者唯讀後台。</p>
            """);

        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            sb.AppendLine($"""<div class="alert alert-error" role="alert">{Encode(errorMessage)}</div>""");
        }

        if (!oauthConfigured)
        {
            sb.AppendLine("""
                <div class="alert alert-warn" role="status">
                  尚未設定伺服器端 Discord OAuth2 憑證（<code>DISCORD_CLIENT_ID</code> 與 <code>DISCORD_CLIENT_SECRET</code>）。請先完成環境變數設定後重新啟動網頁端。
                </div>
                """);
        }
        else
        {
            sb.AppendLine("""
                <div class="actions actions-center">
                  <a class="btn btn-discord" href="/auth/login">
                    <svg class="btn-icon" viewBox="0 0 24 24" aria-hidden="true" focusable="false"><path fill="currentColor" d="M19.27 5.33C17.94 4.71 16.5 4.26 15 4a.09.09 0 0 0-.07.03c-.18.33-.39.76-.53 1.09a16.09 16.09 0 0 0-4.8 0c-.14-.34-.35-.76-.54-1.09-.01-.02-.04-.03-.07-.03-1.5.26-2.93.71-4.27 1.33-.01 0-.02.01-.03.02-2.72 4.07-3.47 8.03-3.1 11.95 0 .02.01.04.03.05 1.8 1.32 3.53 2.12 5.24 2.65.03.01.06 0 .07-.02.4-.55.76-1.13 1.07-1.74.02-.04 0-.08-.04-.09-.57-.22-1.11-.48-1.64-.78-.04-.02-.04-.08-.01-.11.11-.08.22-.17.33-.25.02-.02.05-.02.07-.01 3.44 1.57 7.15 1.57 10.55 0 .02-.01.05-.01.07.01.11.09.22.17.33.26.04.03.04.09-.01.11-.52.31-1.07.56-1.64.78-.04.01-.05.06-.04.09.32.61.68 1.19 1.07 1.74.03.01.06.02.09.01 1.72-.53 3.45-1.33 5.25-2.65.02-.01.03-.03.03-.05.44-4.53-.73-8.46-3.1-11.95-.01-.01-.02-.02-.04-.02ZM8.52 14.91c-1.03 0-1.89-.95-1.89-2.12s.84-2.12 1.89-2.12c1.06 0 1.9.96 1.89 2.12 0 1.17-.84 2.12-1.89 2.12Zm6.97 0c-1.03 0-1.89-.95-1.89-2.12s.84-2.12 1.89-2.12c1.06 0 1.9.96 1.89 2.12 0 1.17-.83 2.12-1.89 2.12Z"/></svg>
                    <span>使用 Discord 帳號登入</span>
                  </a>
                </div>
                """);
        }

        sb.AppendLine("""
              </section>
            </main>
            </body>
            </html>
            """);
        return sb.ToString();
    }

    public static string RenderForbiddenPage(string title, string message, bool isAuthenticated, string? username, string? csrfToken)
    {
        var sb = new StringBuilder();
        AppendHtmlHeader(sb, $"{title} - SuDo_bot 管理後台", csrfToken);
        if (isAuthenticated)
        {
            AppendTopBar(
                sb,
                username ?? string.Empty,
                roleLabel: "權限受限",
                isOwner: false,
                hasManageableGuilds: false,
                activeMode: string.Empty,
                guilds: null,
                csrfToken: csrfToken,
                showSidebarToggle: false);
        }

        sb.AppendLine($"""
            <main class="login-shell">
              <section class="erp-card login-card">
                <h1>{Encode(title)}</h1>
                <div class="alert alert-error" role="alert">{Encode(message)}</div>
                <div class="actions actions-center">
                  <a class="btn btn-secondary" href="/">返回管理首頁</a>
                </div>
              </section>
            </main>
            </body>
            </html>
            """);
        return sb.ToString();
    }

    public static string RenderNoPermissionPage(string username, string userId, string csrfToken)
    {
        var sb = new StringBuilder();
        AppendHtmlHeader(sb, "無可管理的伺服器 - SuDo_bot 管理後台", csrfToken);
        AppendTopBar(
            sb,
            $"{username} ({userId})",
            roleLabel: "一般使用者（無管理權限）",
            isOwner: false,
            hasManageableGuilds: false,
            activeMode: string.Empty,
            guilds: null,
            csrfToken: csrfToken,
            showSidebarToggle: false);

        sb.AppendLine("""
            <main class="login-shell">
              <section class="erp-card login-card">
                <h1>無可管理的伺服器或權限不足</h1>
                <p class="muted">
                  您目前已登入 Discord，但未具備任何已安裝 SuDo_bot 伺服器的管理資格（限伺服器擁有者或具有 <code>Administrator</code> 權限的成員），亦非設定的 Bot 擁有者。
                </p>
              </section>
            </main>
            </body>
            </html>
            """);
        return sb.ToString();
    }

    public static string RenderOwnerPortalPage(
        string username,
        string userId,
        bool hasManageableGuilds,
        OwnerDashboardDto dashboard,
        string csrfToken,
        string activeTab = "overview")
    {
        var normalizedTab = activeTab is "guilds" or "failures" ? activeTab : "overview";
        var sb = new StringBuilder();
        AppendHtmlHeader(sb, "Bot 擁有者後台 - SuDo_bot 管理後台", csrfToken);
        AppendTopBar(
            sb,
            $"{username} ({userId})",
            roleLabel: "Bot 擁有者（唯讀）",
            isOwner: true,
            hasManageableGuilds: hasManageableGuilds,
            activeMode: "owner",
            guilds: null,
            csrfToken: csrfToken,
            showSidebarToggle: true);

        var statusClass = dashboard.ConnectionStatus switch
        {
            "已連線" => "badge-ok",
            "離線" => "badge-err",
            _ => "badge-neutral"
        };

        var overviewHidden = normalizedTab == "overview" ? string.Empty : " hidden";
        var guildsHidden = normalizedTab == "guilds" ? string.Empty : " hidden";
        var failuresHidden = normalizedTab == "failures" ? string.Empty : " hidden";

        var pageTitle = normalizedTab switch
        {
            "guilds" => "伺服器清單",
            "failures" => "套用失敗紀錄",
            _ => "擁有者總覽"
        };

        sb.AppendLine("""
            <div class="erp-shell">
              <div class="sidebar-backdrop hidden" id="sidebar-backdrop"></div>
              <aside class="erp-sidebar" id="erp-sidebar" aria-label="Bot 擁有者功能導覽">
                <div class="sidebar-brand">
                  <span class="sidebar-brand-mark" aria-hidden="true">SD</span>
                  <div>
                    <div class="sidebar-brand-title">SuDo_bot</div>
                    <div class="sidebar-section-label">擁有者稽核視角</div>
                  </div>
                </div>
                <div class="sidebar-context">
                  <span class="sidebar-pill">唯讀模式</span>
                  <div class="sidebar-context-sub">檢視連線心跳、伺服器規模與失敗紀錄</div>
                </div>
                <nav class="sidebar-nav" aria-label="擁有者後台頁面">
            """);

        AppendOwnerNavButton(sb, "nav-owner-overview", "overview", "總覽", normalizedTab == "overview");
        AppendOwnerNavButton(sb, "nav-owner-guilds", "guilds", "伺服器清單", normalizedTab == "guilds");
        AppendOwnerNavButton(sb, "nav-owner-failures", "failures", "套用失敗紀錄", normalizedTab == "failures");

        sb.AppendLine($"""
                </nav>
              </aside>

              <main class="erp-main" id="main-content" data-initial-tab="{normalizedTab}" tabindex="-1">
                <div class="page-header">
                  <div>
                    <div class="breadcrumb muted small">Bot 擁有者後台 / <span id="owner-breadcrumb-current">{Encode(pageTitle)}</span></div>
                    <h1 id="owner-page-title">{Encode(pageTitle)} <span class="badge badge-readonly">唯讀</span></h1>
                  </div>
                  <div class="page-actions">
                    <button type="button" class="btn btn-secondary" id="refresh-owner-btn">重新整理</button>
                  </div>
                </div>

                <div id="owner-alert" class="alert hidden" role="status" aria-live="polite"></div>

                <section id="owner-tab-overview" class="erp-view{overviewHidden}" aria-labelledby="nav-owner-overview">
                  <div class="owner-overview-grid">
                    <article class="erp-card owner-primary-card">
                      <div class="card-eyebrow">即時運行狀態（主摘要）</div>
                      <div class="owner-primary-metrics">
                        <div class="primary-metric-block">
                          <div class="kpi-label">Bot 連線狀態</div>
                          <div class="primary-status-row">
                            <span id="owner-conn-status" class="badge badge-lg {statusClass}">{Encode(dashboard.ConnectionStatus)}</span>
                          </div>
                          <div class="muted small" id="owner-bot-tag">{(string.IsNullOrWhiteSpace(dashboard.BotTag) ? "尚未取得 Bot 帳號識別" : $"帳號：{Encode(dashboard.BotTag)}")}</div>
                        </div>
                        <div class="primary-metric-divider" aria-hidden="true"></div>
                        <div class="primary-metric-block">
                          <div class="kpi-label">最後回報時間</div>
                          <div class="primary-heartbeat mono" id="owner-last-heartbeat">{Encode(dashboard.LastHeartbeatDisplay)}</div>
                          <div class="muted small">心跳逾 30 秒未更新將轉為未知</div>
                        </div>
                      </div>
                    </article>

                    <aside class="erp-card owner-secondary-card">
                      <div>
                        <div class="kpi-label">已加入伺服器數</div>
                        <div class="secondary-stat-number mono" id="owner-guild-count">{Encode(dashboard.GuildCountDisplay)}</div>
                        <div class="muted small" id="owner-next-step">依最近一次同步清單統計</div>
                      </div>
                      <div class="owner-quick-links">
                        <button type="button" class="btn btn-secondary btn-sm" data-owner-jump="guilds">伺服器清單</button>
                        <button type="button" class="btn btn-secondary btn-sm" data-owner-jump="failures">套用失敗紀錄</button>
                      </div>
                    </aside>
                  </div>
                </section>

                <section id="owner-tab-guilds" class="erp-card erp-card-table erp-view{guildsHidden}" aria-labelledby="nav-owner-guilds">
                  <div class="table-card-header">
                    <h2>伺服器清單</h2>
                    <span class="muted small">依最近一次心跳回報排序（唯讀）</span>
                  </div>
                  <div class="table-wrap">
                    <table class="erp-table">
                      <thead>
                        <tr>
                          <th scope="col">伺服器名稱</th>
                          <th scope="col">伺服器 ID</th>
                          <th scope="col" class="num-col">成員數</th>
                        </tr>
                      </thead>
                      <tbody id="owner-guilds-tbody">
            """);

        AppendOwnerGuildRows(sb, dashboard);

        sb.AppendLine("""
                      </tbody>
                    </table>
                  </div>
                </section>

                <section id="owner-tab-failures" class="erp-card erp-card-table erp-view{failuresHidden}" aria-labelledby="nav-owner-failures">
            """.Replace("{failuresHidden}", failuresHidden, StringComparison.Ordinal));

        sb.AppendLine("""
                  <div class="table-card-header">
                    <h2>套用失敗紀錄</h2>
                    <span class="muted small">套用失敗時保留原生效設定（唯讀）</span>
                  </div>
                  <div class="table-wrap">
                    <table class="erp-table">
                      <thead>
                        <tr>
                          <th scope="col">發生時間</th>
                          <th scope="col">目標伺服器</th>
                          <th scope="col">版本</th>
                          <th scope="col">錯誤原因</th>
                        </tr>
                      </thead>
                      <tbody id="owner-failures-tbody">
            """);

        AppendOwnerFailureRows(sb, dashboard);

        sb.AppendLine("""
                      </tbody>
                    </table>
                  </div>
                </section>
              </main>
            </div>
            <script>
            (function () {
              const sidebar = document.getElementById('erp-sidebar');
              const backdrop = document.getElementById('sidebar-backdrop');
              const toggleBtn = document.getElementById('sidebar-toggle-btn');

              function setSidebarOpen(open) {
                if (!sidebar || !toggleBtn || !backdrop) return;
                sidebar.classList.toggle('open', open);
                backdrop.classList.toggle('hidden', !open);
                toggleBtn.setAttribute('aria-expanded', open ? 'true' : 'false');
              }

              if (toggleBtn) {
                toggleBtn.addEventListener('click', () => {
                  const isOpen = sidebar && sidebar.classList.contains('open');
                  setSidebarOpen(!isOpen);
                });
              }
              if (backdrop) {
                backdrop.addEventListener('click', () => setSidebarOpen(false));
              }
              if (typeof globalThis.addEventListener === 'function') {
                globalThis.addEventListener('keydown', (ev) => {
                  if (ev.key === 'Escape') setSidebarOpen(false);
                });
              }

              const tabViews = {
                overview: document.getElementById('owner-tab-overview'),
                guilds: document.getElementById('owner-tab-guilds'),
                failures: document.getElementById('owner-tab-failures')
              };
              const navButtons = {
                overview: document.getElementById('nav-owner-overview'),
                guilds: document.getElementById('nav-owner-guilds'),
                failures: document.getElementById('nav-owner-failures')
              };
              const tabTitles = {
                overview: '擁有者總覽',
                guilds: '伺服器清單',
                failures: '套用失敗紀錄'
              };
              const pageTitleEl = document.getElementById('owner-page-title');
              const breadcrumbEl = document.getElementById('owner-breadcrumb-current');
              const ownerAlert = document.getElementById('owner-alert');

              function switchOwnerTab(tabKey) {
                const target = tabViews[tabKey] ? tabKey : 'overview';
                for (const key of Object.keys(tabViews)) {
                  const view = tabViews[key];
                  const nav = navButtons[key];
                  const active = key === target;
                  if (view) view.classList.toggle('hidden', !active);
                  if (nav) {
                    nav.classList.toggle('active', active);
                    if (active) nav.setAttribute('aria-current', 'page');
                    else nav.removeAttribute('aria-current');
                  }
                }
                const label = tabTitles[target] || '擁有者總覽';
                if (breadcrumbEl) breadcrumbEl.textContent = label;
                if (pageTitleEl) {
                  pageTitleEl.innerHTML = '';
                  pageTitleEl.appendChild(document.createTextNode(label + ' '));
                  const ro = document.createElement('span');
                  ro.className = 'badge badge-readonly';
                  ro.textContent = '唯讀';
                  pageTitleEl.appendChild(ro);
                }
                if (typeof globalThis.history?.replaceState === 'function') {
                  try {
                    globalThis.history.replaceState(null, '', `/?mode=owner&tab=${target}`);
                  } catch (_) {}
                }
                setSidebarOpen(false);
              }

              for (const key of Object.keys(navButtons)) {
                const nav = navButtons[key];
                if (nav) {
                  nav.addEventListener('click', (ev) => {
                    ev.preventDefault();
                    switchOwnerTab(key);
                  });
                }
              }

              if (typeof document.querySelectorAll === 'function') {
                for (const jumpBtn of document.querySelectorAll('[data-owner-jump]')) {
                  jumpBtn.addEventListener('click', () => {
                    switchOwnerTab(jumpBtn.getAttribute('data-owner-jump') || 'overview');
                  });
                }
              }

              const refreshBtn = document.getElementById('refresh-owner-btn');
              if (!refreshBtn) return;

              function esc(s) {
                const d = document.createElement('div');
                d.textContent = s ?? '';
                return d.innerHTML;
              }

              function showOwnerAlert(kind, msg) {
                if (!ownerAlert) return;
                if (!msg) {
                  ownerAlert.className = 'alert hidden';
                  ownerAlert.textContent = '';
                  return;
                }
                ownerAlert.className = 'alert ' + (kind === 'error' ? 'alert-error' : 'alert-ok');
                ownerAlert.textContent = msg;
              }

              refreshBtn.addEventListener('click', async () => {
                refreshBtn.disabled = true;
                showOwnerAlert('', '');
                try {
                  const res = await fetch('/api/owner/dashboard', { headers: { 'Accept': 'application/json' } });
                  if (!res.ok) {
                    const statusEl = document.getElementById('owner-conn-status');
                    statusEl.textContent = '未知';
                    statusEl.className = 'badge badge-lg badge-neutral';
                    document.getElementById('owner-last-heartbeat').textContent = '無法讀取';
                    document.getElementById('owner-guild-count').textContent = '無法讀取';
                    showOwnerAlert('error', '暫時無法讀取擁有者後台資料（HTTP ' + res.status + '），摘要已標示為無法讀取。');
                    return;
                  }
                  const data = await res.json();
                  const statusEl = document.getElementById('owner-conn-status');
                  statusEl.textContent = data.connectionStatus || '未知';
                  statusEl.className = 'badge badge-lg ' + (data.connectionStatus === '已連線' ? 'badge-ok' : (data.connectionStatus === '離線' ? 'badge-err' : 'badge-neutral'));
                  document.getElementById('owner-last-heartbeat').textContent = data.lastHeartbeatDisplay || '尚未回報';
                  document.getElementById('owner-bot-tag').textContent = data.botTag ? ('帳號：' + data.botTag) : '尚未取得 Bot 帳號識別';

                  const countDisplay = data.guildCountDisplay
                    ? data.guildCountDisplay
                    : (data.dataSourceAvailable === false ? '無法讀取' : (data.lastHeartbeatUtc ? String((data.joinedGuilds || []).length) : '未知'));
                  document.getElementById('owner-guild-count').textContent = countDisplay;

                  const gBody = document.getElementById('owner-guilds-tbody');
                  if (data.dataSourceAvailable === false) {
                    gBody.innerHTML = '<tr><td colspan="3" class="muted">資料來源暫時無法讀取，請稍後重試。</td></tr>';
                  } else if (!data.joinedGuilds || data.joinedGuilds.length === 0) {
                    gBody.innerHTML = '<tr><td colspan="3" class="muted">目前尚無伺服器資料（等待 Bot 回報或尚未加入伺服器）。</td></tr>';
                  } else {
                    gBody.innerHTML = data.joinedGuilds.map(g =>
                      `<tr><td class="cell-strong">${esc(g.name)}</td><td class="mono cell-nowrap">${esc(g.id)}</td><td class="mono num-col">${Number(g.memberCount) || 0}</td></tr>`
                    ).join('');
                  }

                  const fBody = document.getElementById('owner-failures-tbody');
                  if (data.dataSourceAvailable === false) {
                    fBody.innerHTML = '<tr><td colspan="4" class="muted">資料來源暫時無法讀取，請稍後重試。</td></tr>';
                  } else if (!data.recentFailures || data.recentFailures.length === 0) {
                    fBody.innerHTML = '<tr><td colspan="4" class="muted">目前沒有設定套用失敗紀錄。</td></tr>';
                  } else {
                    fBody.innerHTML = data.recentFailures.map(f =>
                      `<tr><td class="mono cell-nowrap">${esc(f.timestampDisplay)}</td><td><span class="cell-strong">${esc(f.guildName)}</span> <span class="muted mono">(${esc(f.guildId)})</span></td><td class="mono cell-nowrap"><span class="ver-chip">${f.version != null ? ('v' + f.version) : '-'}</span></td><td class="failure-reason-cell">${esc(f.reason)}</td></tr>`
                    ).join('');
                  }
                } catch (_) {
                  const statusEl = document.getElementById('owner-conn-status');
                  statusEl.textContent = '未知';
                  statusEl.className = 'badge badge-lg badge-neutral';
                  document.getElementById('owner-last-heartbeat').textContent = '無法讀取';
                  document.getElementById('owner-guild-count').textContent = '無法讀取';
                  showOwnerAlert('error', '無法連線至後端讀取擁有者資料，請重試。');
                } finally {
                  refreshBtn.disabled = false;
                }
              });
            })();
            </script>
            </body>
            </html>
            """);

        return sb.ToString();
    }

    public static string RenderServerPortalPage(
        string username,
        string userId,
        bool isOwner,
        IReadOnlyList<ManageableGuildDto> guilds,
        string csrfToken,
        string activeTab = "overview")
    {
        var normalizedTab = activeTab == "welcome" ? "welcome" : "overview";
        var sb = new StringBuilder();
        AppendHtmlHeader(sb, "伺服器管理工作區 - SuDo_bot 管理後台", csrfToken);
        AppendTopBar(
            sb,
            $"{username} ({userId})",
            roleLabel: "伺服器管理者",
            isOwner: isOwner,
            hasManageableGuilds: guilds.Count > 0,
            activeMode: "server",
            guilds: guilds,
            csrfToken: csrfToken,
            showSidebarToggle: guilds.Count > 0);

        if (guilds.Count == 0)
        {
            sb.AppendLine("""
                <main class="login-shell">
                  <section class="erp-card login-card">
                    <h1>無可管理的伺服器</h1>
                    <p class="muted">您目前沒有具備管理資格（伺服器擁有者或 <code>Administrator</code>）且已安裝 SuDo_bot 的伺服器。</p>
                  </section>
                </main>
                </body>
                </html>
                """);
            return sb.ToString();
        }

        var overviewHidden = normalizedTab == "overview" ? string.Empty : " hidden";
        var welcomeHidden = normalizedTab == "welcome" ? string.Empty : " hidden";
        var pageTitle = normalizedTab == "welcome" ? "歡迎設定" : "伺服器總覽";

        sb.AppendLine("""
            <div class="erp-shell">
              <div class="sidebar-backdrop hidden" id="sidebar-backdrop"></div>
              <aside class="erp-sidebar" id="erp-sidebar" aria-label="伺服器管理功能導覽">
                <div class="sidebar-brand">
                  <span class="sidebar-brand-mark" aria-hidden="true">SD</span>
                  <div>
                    <div class="sidebar-brand-title">SuDo_bot</div>
                    <div class="sidebar-section-label">伺服器管理工作區</div>
                  </div>
                </div>
                <div class="sidebar-context">
                  <div class="sidebar-context-label">目前管理伺服器</div>
                  <div class="sidebar-guild-name" id="sidebar-guild-indicator">尚未選擇伺服器</div>
                </div>
                <nav class="sidebar-nav" aria-label="伺服器管理頁面">
            """);

        AppendServerNavButton(sb, "nav-server-overview", "overview", "總覽", normalizedTab == "overview");
        AppendServerNavButton(sb, "nav-server-welcome", "welcome", "歡迎設定", normalizedTab == "welcome");

        sb.AppendLine($"""
                </nav>
              </aside>

              <main class="erp-main" id="main-content" data-initial-tab="{normalizedTab}" tabindex="-1">
                <header class="server-context-bar">
                  <div class="server-context-main">
                    <div class="breadcrumb muted small">伺服器管理 / <span id="server-breadcrumb-current">{Encode(pageTitle)}</span></div>
                    <div class="server-title-row">
                      <h1 id="panel-guild-title">尚未選擇伺服器</h1>
                      <span class="server-id-chip mono" id="summary-guild-id">請由上方選擇伺服器</span>
                      <span id="unsaved-indicator" class="badge badge-warn hidden">未儲存變更</span>
                    </div>
                    <div class="sr-only" id="summary-guild-name">尚未選擇伺服器</div>
                  </div>
                </header>

                <div id="ui-alert" class="alert hidden" role="status" aria-live="polite"></div>
                <div id="failure-box" class="alert alert-error hidden" role="alert"></div>

                <section id="server-empty-guide" class="erp-card empty-guide-card">
                  <h2>請先選擇要管理的伺服器</h2>
                  <p class="muted">由頂部「切換伺服器」選單選取目標 Discord 伺服器後，即可檢視生效版本或編輯歡迎訊息設定。</p>
                </section>

                <section id="guild-settings-panel" class="hidden">
                  <div id="server-tab-overview" class="erp-view{overviewHidden}" aria-labelledby="nav-server-overview">
                    <div class="grid-two">
                      <section class="erp-card erp-section">
                        <div class="erp-section-title">目前生效狀態</div>
                        <p id="overview-applied-text" class="erp-section-body">尚未選擇伺服器</p>
                      </section>
                      <section class="erp-card erp-section">
                        <div class="erp-section-title">最新一次設定結果</div>
                        <p id="overview-latest-text" class="erp-section-body">尚未選擇伺服器</p>
                      </section>
                    </div>
                    <section class="erp-card">
                      <div class="section-header">
                        <div>
                          <h2>歡迎設定管理</h2>
                          <p class="muted small">調整歡迎開關、發送頻道與訊息內容；送出後由 Bot 驗證並確認套用。</p>
                        </div>
                        <div class="actions-inline">
                          <button type="button" class="btn btn-secondary" id="overview-reload-btn">重新讀取</button>
                          <button type="button" class="btn btn-primary" id="goto-welcome-btn">編輯歡迎設定</button>
                        </div>
                      </div>
                    </section>
                  </div>

                  <div id="server-tab-welcome" class="erp-view{welcomeHidden}" aria-labelledby="nav-server-welcome">
                    <div class="welcome-split-grid">
                      <section class="erp-card welcome-main-card">
                        <div class="erp-section-header">
                          <div>
                            <h2>設定編輯</h2>
                            <p class="muted small section-sub">送出後標記「等待套用」，經 Bot 驗證確認後轉為「已套用」。</p>
                          </div>
                        </div>
            """);

        sb.AppendLine("""
                        <form id="welcome-form">
                          <div class="form-group">
                            <span class="field-label" id="welcome-switch-label">歡迎訊息開關</span>
                            <div class="radio-cards" role="radiogroup" aria-labelledby="welcome-switch-label">
                              <label class="radio-card" for="enabled-true">
                                <input type="radio" name="welcome-enabled" id="enabled-true" value="true" checked>
                                <span>
                                  <strong class="radio-card-title">啟用歡迎訊息</strong>
                                  <small class="radio-card-desc">新成員加入時於指定頻道發送</small>
                                </span>
                              </label>
                              <label class="radio-card" for="enabled-false">
                                <input type="radio" name="welcome-enabled" id="enabled-false" value="false">
                                <span>
                                  <strong class="radio-card-title">停用／不發送</strong>
                                  <small class="radio-card-desc">保留訊息範本但暫停發送通知</small>
                                </span>
                              </label>
                            </div>
                          </div>

                          <div id="welcome-fields">
                            <div class="form-group">
                              <label class="field-label" for="channel-select">發送頻道</label>
                              <select id="channel-select" class="input"></select>
                              <div class="field-hint muted small">僅列出 SuDo_bot 具備檢視與發送訊息權限的文字頻道。</div>
                            </div>

                            <div class="form-group">
                              <div class="field-label-row">
                                <label class="field-label" for="welcome-message">歡迎訊息內容</label>
                                <span class="muted small mono" id="msg-char-count">0 / 2000</span>
                              </div>
                              <textarea id="welcome-message" class="input" rows="4" maxlength="2000" placeholder="Welcome {user}!"></textarea>
                              <div class="field-help-row">
                                <span class="muted small">可用變數：<code>{user}</code> 提及新成員、<code>{server}</code> 伺服器名稱</span>
                              </div>
                            </div>
                          </div>

                          <div class="actions form-actions-bar">
                            <button type="submit" class="btn btn-primary" id="save-welcome-btn" disabled>儲存變更</button>
                            <button type="button" class="btn btn-secondary" id="reload-guild-btn" disabled>重新讀取</button>
                          </div>
                        </form>
                      </section>

                      <aside id="applied-summary" class="erp-card welcome-side-card" aria-label="目前生效設定摘要">
                        <div class="erp-section-header side-card-header">
                          <h2>目前生效</h2>
                          <span id="apply-status-badge" class="badge badge-neutral">尚未選擇</span>
                        </div>

                        <dl class="meta-list">
                          <div class="meta-row">
                            <dt>生效版本</dt>
                            <dd class="mono" id="applied-version-val">尚無版本</dd>
                          </div>
                          <div class="meta-row">
                            <dt>發送頻道</dt>
                            <dd id="applied-channel-val">尚未設定</dd>
                          </div>
                          <div class="meta-row">
                            <dt>最新同步</dt>
                            <dd class="mono small" id="apply-version-label">尚無版本資訊</dd>
                          </div>
                        </dl>

                        <div class="side-preview-label">生效訊息預覽</div>
                        <div class="summary-box">
                          <span id="applied-summary-text">尚未設定</span>
                        </div>

                        <p class="side-next-step muted small" id="summary-next-step">請先從頂部選取要管理的 Discord 伺服器。</p>
                      </aside>
                    </div>
                  </div>
                </section>
              </main>
            </div>

            <div id="unsaved-confirm-modal" class="modal-backdrop hidden" role="dialog" aria-modal="true" aria-labelledby="unsaved-modal-title">
              <div class="erp-card modal-card">
                <h2 id="unsaved-modal-title">尚未儲存的變更提醒</h2>
                <p id="unsaved-modal-message" class="muted">目前伺服器的歡迎設定尚有未儲存變更，切換伺服器將會捨棄這些變更。確定要切換嗎？</p>
                <div class="actions">
                  <button type="button" class="btn btn-secondary" id="cancel-switch-btn">留在此伺服器</button>
                  <button type="button" class="btn btn-danger" id="confirm-switch-btn">捨棄變更並切換</button>
                </div>
              </div>
            </div>

            <script>
            (function () {
              const csrfToken = document.querySelector('meta[name="csrf-token"]')?.getAttribute('content') || '';
              const sidebar = document.getElementById('erp-sidebar');
              const backdrop = document.getElementById('sidebar-backdrop');
              const toggleBtn = document.getElementById('sidebar-toggle-btn');

              function setSidebarOpen(open) {
                if (!sidebar || !toggleBtn || !backdrop) return;
                sidebar.classList.toggle('open', open);
                backdrop.classList.toggle('hidden', !open);
                toggleBtn.setAttribute('aria-expanded', open ? 'true' : 'false');
              }

              if (toggleBtn) {
                toggleBtn.addEventListener('click', () => {
                  const isOpen = sidebar && sidebar.classList.contains('open');
                  setSidebarOpen(!isOpen);
                });
              }
              if (backdrop) {
                backdrop.addEventListener('click', () => setSidebarOpen(false));
              }

              const guildSelect = document.getElementById('guild-select');
              const topbarActiveGuild = document.getElementById('topbar-active-guild');
              const sidebarGuildIndicator = document.getElementById('sidebar-guild-indicator');
              const serverBreadcrumbCurrent = document.getElementById('server-breadcrumb-current');
              const summaryGuildName = document.getElementById('summary-guild-name');
              const summaryGuildId = document.getElementById('summary-guild-id');
              const summaryNextStep = document.getElementById('summary-next-step');
              const unsavedIndicator = document.getElementById('unsaved-indicator');

              const emptyGuide = document.getElementById('server-empty-guide');
              const panel = document.getElementById('guild-settings-panel');
              const panelTitle = document.getElementById('panel-guild-title');
              const statusBadge = document.getElementById('apply-status-badge');
              const versionLabel = document.getElementById('apply-version-label');
              const appliedVersionVal = document.getElementById('applied-version-val');
              const appliedChannelVal = document.getElementById('applied-channel-val');
              const uiAlert = document.getElementById('ui-alert');
              const failureBox = document.getElementById('failure-box');
              const overviewAppliedText = document.getElementById('overview-applied-text');
              const overviewLatestText = document.getElementById('overview-latest-text');
              const appliedSummaryText = document.getElementById('applied-summary-text');

              const enabledTrue = document.getElementById('enabled-true');
              const enabledFalse = document.getElementById('enabled-false');
              const welcomeFields = document.getElementById('welcome-fields');
              const channelSelect = document.getElementById('channel-select');
              const messageInput = document.getElementById('welcome-message');
              const msgCharCount = document.getElementById('msg-char-count');
              const form = document.getElementById('welcome-form');
              const saveBtn = document.getElementById('save-welcome-btn');
              const reloadBtn = document.getElementById('reload-guild-btn');
              const overviewReloadBtn = document.getElementById('overview-reload-btn');
              const gotoWelcomeBtn = document.getElementById('goto-welcome-btn');

              const navOverview = document.getElementById('nav-server-overview');
              const navWelcome = document.getElementById('nav-server-welcome');
              const tabOverview = document.getElementById('server-tab-overview');
              const tabWelcome = document.getElementById('server-tab-welcome');

              const unsavedModal = document.getElementById('unsaved-confirm-modal');
              const cancelSwitchBtn = document.getElementById('cancel-switch-btn');
              const confirmSwitchBtn = document.getElementById('confirm-switch-btn');

              let activeTab = document.getElementById('main-content')?.getAttribute('data-initial-tab') || 'overview';
              let currentGuildId = '';
              let loadedGuildId = '';
              let selectionVersion = 0;
              let latestRequestSeq = 0;
              let isLoadingForm = false;
              let isSaving = false;
              let activeFetchController = null;
              let pollTimer = null;
              let baselineState = null;
              let pendingSwitchGuildId = null;

              function getSelectedGuildName(guildId) {
                if (!guildId || !guildSelect) return '';
                const opts = guildSelect.options || guildSelect.children || [];
                for (let i = 0; i < opts.length; i++) {
                  const opt = opts[i];
                  if (opt && opt.value === guildId) {
                    const attrName = typeof opt.getAttribute === 'function' ? opt.getAttribute('data-guild-name') : null;
                    if (attrName) return attrName;
                    return opt.textContent || guildId;
                  }
                }
                return guildId;
              }

              function computeDirty() {
                if (!baselineState || !currentGuildId || loadedGuildId !== currentGuildId || isLoadingForm) {
                  return false;
                }
                const currentEnabled = Boolean(enabledTrue.checked);
                const currentChannel = String(channelSelect.value || '');
                const currentMessage = String(messageInput.value || '');
                return (
                  currentEnabled !== baselineState.enabled ||
                  currentChannel !== baselineState.channelId ||
                  currentMessage !== baselineState.welcomeMessage
                );
              }

              function updateDirtyIndicator() {
                const dirty = computeDirty();
                if (unsavedIndicator) {
                  unsavedIndicator.classList.toggle('hidden', !dirty);
                }
                if (msgCharCount) {
                  msgCharCount.textContent = `${String(messageInput.value || '').length} / 2000`;
                }
              }

              function stopPolling() {
                if (pollTimer) {
                  clearInterval(pollTimer);
                  pollTimer = null;
                }
              }

              function cancelInFlightFetch() {
                if (activeFetchController) {
                  try { activeFetchController.abort(); } catch (_) {}
                  activeFetchController = null;
                }
              }

              function showAlert(kind, msg) {
                if (!msg) {
                  uiAlert.className = 'alert hidden';
                  uiAlert.textContent = '';
                  return;
                }
                uiAlert.className = 'alert ' + (kind === 'error' ? 'alert-error' : 'alert-ok');
                uiAlert.textContent = msg;
              }

              function switchServerTab(tabKey) {
                activeTab = tabKey === 'welcome' ? 'welcome' : 'overview';
                const isOverview = activeTab === 'overview';
                if (tabOverview) tabOverview.classList.toggle('hidden', !isOverview);
                if (tabWelcome) tabWelcome.classList.toggle('hidden', isOverview);
                if (navOverview) {
                  navOverview.classList.toggle('active', isOverview);
                  if (isOverview) navOverview.setAttribute('aria-current', 'page');
                  else navOverview.removeAttribute('aria-current');
                }
                if (navWelcome) {
                  navWelcome.classList.toggle('active', !isOverview);
                  if (!isOverview) navWelcome.setAttribute('aria-current', 'page');
                  else navWelcome.removeAttribute('aria-current');
                }
                if (serverBreadcrumbCurrent) {
                  serverBreadcrumbCurrent.textContent = isOverview ? '伺服器總覽' : '歡迎設定';
                }
                if (typeof globalThis.history?.replaceState === 'function') {
                  try {
                    globalThis.history.replaceState(null, '', `/?mode=server&tab=${activeTab}`);
                  } catch (_) {}
                }
                setSidebarOpen(false);
              }

              if (navOverview) {
                navOverview.addEventListener('click', (ev) => {
                  ev.preventDefault();
                  switchServerTab('overview');
                });
              }
              if (navWelcome) {
                navWelcome.addEventListener('click', (ev) => {
                  ev.preventDefault();
                  switchServerTab('welcome');
                });
              }
              if (gotoWelcomeBtn) {
                gotoWelcomeBtn.addEventListener('click', () => switchServerTab('welcome'));
              }

              function updateControlsState() {
                const readyForEdit = Boolean(currentGuildId) && loadedGuildId === currentGuildId && !isLoadingForm && !isSaving;
                saveBtn.disabled = !readyForEdit;
                reloadBtn.disabled = !currentGuildId || isLoadingForm || isSaving;
                if (overviewReloadBtn) {
                  overviewReloadBtn.disabled = !currentGuildId || isLoadingForm || isSaving;
                }
                enabledTrue.disabled = !readyForEdit;
                enabledFalse.disabled = !readyForEdit;
                messageInput.disabled = !readyForEdit;
                const enabled = enabledTrue.checked;
                welcomeFields.style.opacity = enabled ? '1' : '0.55';
                channelSelect.disabled = !readyForEdit || !enabled;
                updateDirtyIndicator();
              }

              enabledTrue.addEventListener('change', updateControlsState);
              enabledFalse.addEventListener('change', updateControlsState);
              channelSelect.addEventListener('change', updateDirtyIndicator);
              messageInput.addEventListener('input', updateDirtyIndicator);

              function setGuildSummaryHeader(guildId, guildName) {
                if (!guildId) {
                  if (topbarActiveGuild) topbarActiveGuild.textContent = '未選擇';
                  if (sidebarGuildIndicator) sidebarGuildIndicator.textContent = '尚未選擇伺服器';
                  if (summaryGuildName) summaryGuildName.textContent = '尚未選擇伺服器';
                  if (summaryGuildId) summaryGuildId.textContent = '請由上方選擇伺服器';
                  return;
                }
                const displayName = guildName || getSelectedGuildName(guildId) || guildId;
                if (topbarActiveGuild) topbarActiveGuild.textContent = displayName;
                if (sidebarGuildIndicator) sidebarGuildIndicator.textContent = `${displayName} (${guildId})`;
                if (summaryGuildName) summaryGuildName.textContent = displayName;
                if (summaryGuildId) summaryGuildId.textContent = `ID: ${guildId}`;
              }

              function renderLoadingState(guildId) {
                const gName = getSelectedGuildName(guildId);
                setGuildSummaryHeader(guildId, gName);
                panelTitle.textContent = gName || `伺服器 ${guildId}`;
                statusBadge.textContent = '載入中';
                statusBadge.className = 'badge badge-neutral';
                versionLabel.textContent = '讀取中...';
                if (appliedVersionVal) appliedVersionVal.textContent = '載入中...';
                if (appliedChannelVal) appliedChannelVal.textContent = '載入中...';
                if (summaryNextStep) summaryNextStep.textContent = '正在讀取伺服器歡迎設定，載入完成前停用儲存。';
                failureBox.className = 'alert alert-error hidden';
                failureBox.textContent = '';
                appliedSummaryText.textContent = '載入中...';
                if (overviewAppliedText) overviewAppliedText.textContent = '載入中...';
                if (overviewLatestText) overviewLatestText.textContent = '載入中...';
                channelSelect.innerHTML = '';
                messageInput.value = '';
                baselineState = null;
                if (emptyGuide) emptyGuide.classList.add('hidden');
                panel.classList.remove('hidden');
              }

              function renderReadFailureState(guildId, alertMessage) {
                stopPolling();
                isLoadingForm = false;
                loadedGuildId = '';
                baselineState = null;
                const gName = getSelectedGuildName(guildId);
                setGuildSummaryHeader(guildId, gName);
                panelTitle.textContent = gName || `伺服器 ${guildId}`;
                statusBadge.textContent = '讀取失敗';
                statusBadge.className = 'badge badge-err';
                versionLabel.textContent = '無法確認';
                if (appliedVersionVal) appliedVersionVal.textContent = '無法確認';
                if (appliedChannelVal) appliedChannelVal.textContent = '無法確認';
                if (summaryNextStep) summaryNextStep.textContent = '請點擊「重新讀取」重試；讀取失敗期間不可儲存。';
                failureBox.className = 'alert alert-error hidden';
                failureBox.textContent = '';
                appliedSummaryText.textContent = '無法確認（讀取失敗）';
                if (overviewAppliedText) overviewAppliedText.textContent = '無法讀取';
                if (overviewLatestText) overviewLatestText.textContent = alertMessage || '讀取失敗';
                channelSelect.innerHTML = '';
                messageInput.value = '';
                panel.classList.remove('hidden');
                updateControlsState();
                showAlert('error', alertMessage);
              }

              function renderGuildData(data, populateForm) {
                setGuildSummaryHeader(data.guildId, data.guildName);
                panelTitle.textContent = `${data.guildName} (${data.guildId})`;

                const statusText = data.currentStatusText || '尚未設定';
                statusBadge.textContent = statusText;
                statusBadge.className = 'badge ' + (
                  statusText === '已套用' ? 'badge-ok' :
                  statusText === '等待套用' ? 'badge-warn' :
                  statusText === '套用失敗' ? 'badge-err' : 'badge-neutral'
                );

                if (data.latestAttempt) {
                  versionLabel.textContent = `v${data.latestAttempt.version} · ${data.latestAttempt.updatedAtDisplay}`;
                } else {
                  versionLabel.textContent = '尚無變更紀錄';
                }

                if (summaryNextStep) {
                  summaryNextStep.textContent = statusText === '等待套用'
                    ? '已送出變更並等待 Bot 確認套用。'
                    : (statusText === '套用失敗'
                      ? '請檢查上方錯誤原因與頻道權限後重新儲存。'
                      : (statusText === '已套用'
                        ? '設定已由 Bot 確認生效，可於表單修改後儲存。'
                        : '此伺服器尚未建立歡迎設定，填寫表單並儲存即可啟用。'));
                }

                if (data.latestAttempt && data.latestAttempt.status === 'Failed') {
                  failureBox.className = 'alert alert-error';
                  failureBox.textContent = `套用失敗（v${data.latestAttempt.version}）：${data.latestAttempt.failureReason || '未知錯誤'}。系統已保留先前可用的設定。`;
                } else {
                  failureBox.className = 'alert alert-error hidden';
                  failureBox.textContent = '';
                }

                let appliedLine;
                if (data.appliedConfig) {
                  const ac = data.appliedConfig;
                  if (appliedVersionVal) appliedVersionVal.textContent = `v${ac.version}`;
                  if (!ac.enabled) {
                    if (appliedChannelVal) appliedChannelVal.textContent = '已停用（不發送）';
                    appliedLine = `已停用歡迎訊息（v${ac.version}，生效於 ${ac.updatedAtDisplay}）`;
                  } else {
                    const chDisplay = ac.channelName ? `#${ac.channelName} (${ac.channelId})` : ac.channelId;
                    if (appliedChannelVal) appliedChannelVal.textContent = chDisplay;
                    appliedLine = `「${ac.welcomeMessage}」（生效於 ${ac.updatedAtDisplay}）`;
                  }
                } else {
                  if (appliedVersionVal) appliedVersionVal.textContent = '尚無生效版本';
                  if (appliedChannelVal) appliedChannelVal.textContent = '無資料';
                  appliedLine = '目前尚無已確認生效的設定（無資料）';
                }
                appliedSummaryText.textContent = appliedLine;
                if (overviewAppliedText) overviewAppliedText.textContent = appliedLine;

                if (overviewLatestText) {
                  if (data.latestAttempt) {
                    const la = data.latestAttempt;
                    overviewLatestText.textContent = la.status === 'Failed'
                      ? `${la.statusText}（v${la.version}）：${la.failureReason || '未知錯誤'}（${la.updatedAtDisplay}）`
                      : `${la.statusText}（v${la.version}，${la.updatedAtDisplay}）`;
                  } else {
                    overviewLatestText.textContent = '無設定紀錄（首次設定可前往歡迎設定填寫並儲存）';
                  }
                }

                if (populateForm) {
                  channelSelect.innerHTML = '';
                  const channels = data.sendableChannels || [];
                  if (channels.length === 0) {
                    const opt = document.createElement('option');
                    opt.value = '';
                    opt.textContent = '-- 此伺服器目前沒有 Bot 可發送訊息的文字頻道 --';
                    channelSelect.appendChild(opt);
                  } else {
                    const placeholder = document.createElement('option');
                    placeholder.value = '';
                    placeholder.textContent = '-- 請選擇歡迎頻道 --';
                    channelSelect.appendChild(placeholder);
                    for (const ch of channels) {
                      const opt = document.createElement('option');
                      opt.value = ch.id;
                      opt.textContent = `#${ch.name} (${ch.id})`;
                      channelSelect.appendChild(opt);
                    }
                  }

                  const source = (data.latestAttempt && data.latestAttempt.status === 'Pending')
                    ? data.latestAttempt
                    : (data.appliedConfig || { enabled: true, channelId: '', welcomeMessage: 'Welcome {user}!' });

                  enabledTrue.checked = !!source.enabled;
                  enabledFalse.checked = !source.enabled;
                  channelSelect.value = source.channelId || '';
                  messageInput.value = source.welcomeMessage || 'Welcome {user}!';
                  baselineState = {
                    enabled: !!source.enabled,
                    channelId: String(channelSelect.value || ''),
                    welcomeMessage: String(messageInput.value || '')
                  };
                  updateControlsState();
                }

                if (data.latestAttempt && data.latestAttempt.status === 'Pending') {
                  if (!pollTimer) {
                    pollTimer = setInterval(() => loadGuildWelcome(currentGuildId, false), 3000);
                  }
                } else {
                  stopPolling();
                }
              }

              async function loadGuildWelcome(guildId, populateForm) {
                if (!guildId || guildId !== currentGuildId) return;

                if (populateForm) {
                  stopPolling();
                  cancelInFlightFetch();
                  isLoadingForm = true;
                  loadedGuildId = '';
                  baselineState = null;
                  updateControlsState();
                } else if (isLoadingForm || isSaving || loadedGuildId !== guildId) {
                  return;
                }

                const mySelectionVersion = selectionVersion;
                const myReqSeq = ++latestRequestSeq;
                const controller = typeof AbortController !== 'undefined' ? new AbortController() : null;
                if (controller) {
                  cancelInFlightFetch();
                  activeFetchController = controller;
                }

                try {
                  const fetchOpts = { headers: { 'Accept': 'application/json' } };
                  if (controller) fetchOpts.signal = controller.signal;

                  const res = await fetch(`/api/guilds/${encodeURIComponent(guildId)}/welcome`, fetchOpts);
                  if (mySelectionVersion !== selectionVersion || myReqSeq !== latestRequestSeq || guildId !== currentGuildId) {
                    return;
                  }

                  if (!res.ok) {
                    let errMsg = `讀取設定失敗（HTTP ${res.status}），請點擊「重新讀取」重試。`;
                    try {
                      const errData = await res.json();
                      if (errData && errData.error) errMsg = errData.error;
                    } catch (_) {}
                    if (mySelectionVersion !== selectionVersion || myReqSeq !== latestRequestSeq || guildId !== currentGuildId) {
                      return;
                    }
                    if (populateForm) {
                      renderReadFailureState(guildId, errMsg);
                    } else {
                      stopPolling();
                      showAlert('error', errMsg);
                    }
                    return;
                  }

                  const data = await res.json();
                  if (mySelectionVersion !== selectionVersion || myReqSeq !== latestRequestSeq || guildId !== currentGuildId) {
                    return;
                  }
                  if (data && data.guildId && data.guildId !== currentGuildId) {
                    return;
                  }

                  if (populateForm) {
                    isLoadingForm = false;
                    loadedGuildId = guildId;
                  }

                  if (emptyGuide) emptyGuide.classList.add('hidden');
                  panel.classList.remove('hidden');
                  renderGuildData(data, populateForm);
                  updateControlsState();
                } catch (err) {
                  if (err && err.name === 'AbortError') {
                    return;
                  }
                  if (mySelectionVersion !== selectionVersion || myReqSeq !== latestRequestSeq || guildId !== currentGuildId) {
                    return;
                  }
                  if (populateForm) {
                    renderReadFailureState(guildId, '無法連線取得設定，請點擊「重新讀取」重試。');
                  } else {
                    stopPolling();
                    showAlert('error', '重新整理狀態失敗，請重試。');
                  }
                } finally {
                  if (activeFetchController === controller) {
                    activeFetchController = null;
                  }
                }
              }

              function proceedSelectGuild(nextGuildId) {
                selectionVersion++;
                latestRequestSeq++;
                stopPolling();
                cancelInFlightFetch();
                showAlert('', '');
                currentGuildId = nextGuildId || '';
                loadedGuildId = '';
                isLoadingForm = false;
                isSaving = false;
                baselineState = null;

                if (!currentGuildId) {
                  setGuildSummaryHeader('', '');
                  panelTitle.textContent = '尚未選擇伺服器';
                  statusBadge.textContent = '尚未選擇';
                  statusBadge.className = 'badge badge-neutral';
                  versionLabel.textContent = '尚無版本資訊';
                  if (appliedVersionVal) appliedVersionVal.textContent = '尚無版本';
                  if (appliedChannelVal) appliedChannelVal.textContent = '尚未設定';
                  if (summaryNextStep) summaryNextStep.textContent = '請先從頂部選取要管理的 Discord 伺服器。';
                  failureBox.className = 'alert alert-error hidden';
                  failureBox.textContent = '';
                  appliedSummaryText.textContent = '尚未設定';
                  if (overviewAppliedText) overviewAppliedText.textContent = '尚未選擇伺服器';
                  if (overviewLatestText) overviewLatestText.textContent = '尚未選擇伺服器';
                  channelSelect.innerHTML = '';
                  messageInput.value = '';
                  panel.classList.add('hidden');
                  if (emptyGuide) emptyGuide.classList.remove('hidden');
                  updateControlsState();
                  return;
                }

                renderLoadingState(currentGuildId);
                loadGuildWelcome(currentGuildId, true);
              }

              function closeUnsavedModal() {
                pendingSwitchGuildId = null;
                if (unsavedModal) unsavedModal.classList.add('hidden');
              }

              if (cancelSwitchBtn) {
                cancelSwitchBtn.addEventListener('click', () => {
                  closeUnsavedModal();
                });
              }
              if (confirmSwitchBtn) {
                confirmSwitchBtn.addEventListener('click', () => {
                  const target = pendingSwitchGuildId || '';
                  closeUnsavedModal();
                  guildSelect.value = target;
                  proceedSelectGuild(target);
                });
              }
              if (typeof globalThis.addEventListener === 'function') {
                globalThis.addEventListener('keydown', (ev) => {
                  if (ev.key === 'Escape') {
                    setSidebarOpen(false);
                    closeUnsavedModal();
                  }
                });
                globalThis.addEventListener('beforeunload', (ev) => {
                  if (computeDirty()) {
                    ev.preventDefault();
                    ev.returnValue = '';
                  }
                });
              }

              guildSelect.addEventListener('change', () => {
                const nextGuildId = guildSelect.value || '';
                if (computeDirty() && nextGuildId !== currentGuildId && unsavedModal && unsavedModal.classList.contains('hidden')) {
                  pendingSwitchGuildId = nextGuildId;
                  guildSelect.value = currentGuildId;
                  unsavedModal.classList.remove('hidden');
                  if (cancelSwitchBtn && typeof cancelSwitchBtn.focus === 'function') {
                    cancelSwitchBtn.focus();
                  }
                  return;
                }
                proceedSelectGuild(nextGuildId);
              });

              function handleReloadClick() {
                showAlert('', '');
                if (currentGuildId && !isSaving) {
                  renderLoadingState(currentGuildId);
                  loadGuildWelcome(currentGuildId, true);
                }
              }

              reloadBtn.addEventListener('click', handleReloadClick);
              if (overviewReloadBtn) {
                overviewReloadBtn.addEventListener('click', handleReloadClick);
              }

              form.addEventListener('submit', async (ev) => {
                ev.preventDefault();
                if (!currentGuildId || loadedGuildId !== currentGuildId || isLoadingForm || isSaving) {
                  return;
                }

                const targetGuildId = currentGuildId;
                const mySelectionVersion = selectionVersion;
                latestRequestSeq++;
                stopPolling();
                cancelInFlightFetch();
                showAlert('', '');
                isSaving = true;
                updateControlsState();

                try {
                  const payload = {
                    enabled: enabledTrue.checked,
                    channelId: channelSelect.value || '',
                    welcomeMessage: messageInput.value || ''
                  };
                  const res = await fetch(`/api/guilds/${encodeURIComponent(targetGuildId)}/welcome`, {
                    method: 'PUT',
                    headers: {
                      'Content-Type': 'application/json',
                      'Accept': 'application/json',
                      'RequestVerificationToken': csrfToken
                    },
                    body: JSON.stringify(payload)
                  });
                  const body = await res.json().catch(() => ({}));
                  if (mySelectionVersion !== selectionVersion || targetGuildId !== currentGuildId) {
                    return;
                  }

                  isSaving = false;
                  if (!res.ok) {
                    showAlert('error', body.error || `儲存失敗（HTTP ${res.status}）`);
                    updateControlsState();
                    await loadGuildWelcome(targetGuildId, false);
                    return;
                  }

                  baselineState = {
                    enabled: Boolean(payload.enabled),
                    channelId: String(payload.channelId || ''),
                    welcomeMessage: String(payload.welcomeMessage || '')
                  };
                  showAlert('ok', '設定已送出，狀態為「等待套用」，正等待 Bot 確認套用。');
                  renderGuildData(body, false);
                  updateControlsState();
                } catch (_) {
                  if (mySelectionVersion !== selectionVersion || targetGuildId !== currentGuildId) {
                    return;
                  }
                  isSaving = false;
                  updateControlsState();
                  showAlert('error', '儲存失敗，請重試。');
                }
              });

              updateControlsState();
            })();
            </script>
            </body>
            </html>
            """);

        return sb.ToString();
    }

    private static void AppendOwnerNavButton(StringBuilder sb, string id, string tabKey, string label, bool isActive)
    {
        var cls = isActive ? "nav-item active" : "nav-item";
        var ariaCurrent = isActive ? " aria-current=\"page\"" : string.Empty;
        sb.AppendLine($"""      <a id="{Encode(id)}" class="{cls}" href="/?mode=owner&amp;tab={Encode(tabKey)}" data-owner-tab="{Encode(tabKey)}"{ariaCurrent}><span class="nav-dot" aria-hidden="true"></span><span>{Encode(label)}</span></a>""");
    }

    private static void AppendServerNavButton(StringBuilder sb, string id, string tabKey, string label, bool isActive)
    {
        var cls = isActive ? "nav-item active" : "nav-item";
        var ariaCurrent = isActive ? " aria-current=\"page\"" : string.Empty;
        sb.AppendLine($"""      <a id="{Encode(id)}" class="{cls}" href="/?mode=server&amp;tab={Encode(tabKey)}" data-server-tab="{Encode(tabKey)}"{ariaCurrent}><span class="nav-dot" aria-hidden="true"></span><span>{Encode(label)}</span></a>""");
    }

    private static void AppendOwnerGuildRows(StringBuilder sb, OwnerDashboardDto dashboard)
    {
        if (!dashboard.DataSourceAvailable)
        {
            sb.AppendLine("""<tr><td colspan="3" class="muted">資料來源暫時無法讀取，請稍後重試。</td></tr>""");
            return;
        }

        if (dashboard.JoinedGuilds.Count == 0)
        {
            sb.AppendLine("""<tr><td colspan="3" class="muted">目前尚無伺服器資料（等待 Bot 回報或尚未加入伺服器）。</td></tr>""");
            return;
        }

        foreach (var g in dashboard.JoinedGuilds)
        {
            sb.AppendLine($"""
                <tr>
                  <td class="cell-strong">{Encode(g.Name)}</td>
                  <td class="mono cell-nowrap">{Encode(g.Id)}</td>
                  <td class="mono num-col">{g.MemberCount}</td>
                </tr>
                """);
        }
    }

    private static void AppendOwnerFailureRows(StringBuilder sb, OwnerDashboardDto dashboard)
    {
        if (!dashboard.DataSourceAvailable)
        {
            sb.AppendLine("""<tr><td colspan="4" class="muted">資料來源暫時無法讀取，請稍後重試。</td></tr>""");
            return;
        }

        if (dashboard.RecentFailures.Count == 0)
        {
            sb.AppendLine("""<tr><td colspan="4" class="muted">目前沒有設定套用失敗紀錄。</td></tr>""");
            return;
        }

        foreach (var f in dashboard.RecentFailures)
        {
            var verText = f.Version.HasValue ? $"v{f.Version.Value}" : "-";
            sb.AppendLine($"""
                <tr>
                  <td class="mono cell-nowrap">{Encode(f.TimestampDisplay)}</td>
                  <td><span class="cell-strong">{Encode(f.GuildName)}</span> <span class="muted mono">({Encode(f.GuildId)})</span></td>
                  <td class="mono cell-nowrap"><span class="ver-chip">{Encode(verText)}</span></td>
                  <td class="failure-reason-cell">{Encode(f.Reason)}</td>
                </tr>
                """);
        }
    }

    private static void AppendHtmlHeader(StringBuilder sb, string title, string? csrfToken)
    {
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"zh-Hant\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"utf-8\" />");
        sb.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />");
        if (!string.IsNullOrWhiteSpace(csrfToken))
        {
            sb.AppendLine($"  <meta name=\"csrf-token\" content=\"{Encode(csrfToken)}\" />");
        }
        sb.AppendLine($"  <title>{Encode(title)}</title>");
        sb.AppendLine("""
              <style>
                :root {
                  --sidebar-bg: #112D2A;
                  --sidebar-surface: #173A36;
                  --sidebar-hover: #1A423D;
                  --sidebar-active: #22544D;
                  --sidebar-border: #285B54;
                  --sidebar-text: #DCE8E5;
                  --sidebar-muted: #ADC4BF;
                  --gold: #D9AB56;
                  --gold-focus: #F3CF8A;
                  --gold-soft: #FAF1DF;
                  --gold-border: #DEC082;
                  --gold-ink: #563C0C;
                  --bg: #F7F4ED;
                  --surface: #FFFFFF;
                  --surface-muted: #F1EDE3;
                  --surface-tint: #FAF8F3;
                  --border: #DDD7C8;
                  --border-strong: #BEB6A2;
                  --text: #1C2824;
                  --text-secondary: #30423D;
                  --muted: #4A5D57;
                  --primary: #08756C;
                  --primary-hover: #065D56;
                  --primary-soft: #E3F3F0;
                  --discord: #5865F2;
                  --discord-hover: #4752C4;
                  --ok-bg: #E2F3EE;
                  --ok-text: #0B4F47;
                  --ok-border: #94C8BC;
                  --warn-bg: #FDF1DA;
                  --warn-text: #754706;
                  --warn-border: #E5BE73;
                  --err-bg: #FCEAE8;
                  --err-text: #8C2419;
                  --err-border: #E3A69F;
                  --neutral-bg: #E7EEF3;
                  --neutral-text: #344655;
                  --neutral-border: #B7C4D0;
                  --danger: #B43225;
                  --danger-hover: #93271C;
                }
                * { box-sizing: border-box; }
                *:focus-visible {
                  outline: 3px solid var(--primary);
                  outline-offset: 2px;
                }
                .erp-sidebar *:focus-visible {
                  outline: 2px solid var(--gold-focus);
                  outline-offset: 2px;
                }
                body {
                  margin: 0;
                  font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", "Microsoft JhengHei", sans-serif;
                  background: var(--bg);
                  color: var(--text);
                  line-height: 1.5;
                  font-size: 0.9375rem;
                }
                .sr-only {
                  position: absolute;
                  width: 1px;
                  height: 1px;
                  padding: 0;
                  margin: -1px;
                  overflow: hidden;
                  clip: rect(0, 0, 0, 0);
                  white-space: nowrap;
                  border: 0;
                }
                .topbar {
                  position: sticky;
                  top: 0;
                  z-index: 30;
                  background: var(--surface);
                  border-top: 3px solid var(--sidebar-bg);
                  border-bottom: 1px solid var(--border);
                  padding: 0.58rem 1.25rem;
                  display: flex;
                  flex-wrap: nowrap;
                  align-items: center;
                  justify-content: space-between;
                  gap: 0.85rem;
                  box-shadow: 0 1px 2px rgba(28, 40, 36, 0.04);
                }
                .topbar-left, .topbar-right, .topbar-guild-picker {
                  display: flex;
                  align-items: center;
                  gap: 0.55rem;
                  flex-wrap: nowrap;
                  min-width: 0;
                }
                .topbar-left { flex-shrink: 0; }
                .topbar-guild-picker {
                  flex: 1 1 auto;
                  justify-content: center;
                }
                .topbar-right { flex-shrink: 0; }
                .brand {
                  display: inline-flex;
                  align-items: center;
                  gap: 0.45rem;
                  font-weight: 700;
                  font-size: 0.98rem;
                  color: var(--text);
                  text-decoration: none;
                  letter-spacing: -0.01em;
                  white-space: nowrap;
                }
                .brand-dot {
                  width: 0.62rem;
                  height: 0.62rem;
                  border-radius: 0.18rem;
                  background: var(--gold);
                  box-shadow: inset 0 0 0 1px rgba(17, 45, 42, 0.28);
                  flex-shrink: 0;
                }
                .role-badge {
                  display: inline-flex;
                  align-items: center;
                  padding: 0.18rem 0.6rem;
                  border-radius: 999px;
                  font-size: 0.78rem;
                  font-weight: 700;
                  background: var(--gold-soft);
                  color: var(--gold-ink);
                  border: 1px solid var(--gold-border);
                  white-space: nowrap;
                }
                .mode-tabs {
                  display: inline-flex;
                  background: var(--surface-muted);
                  padding: 0.18rem;
                  border-radius: 0.45rem;
                  border: 1px solid var(--border);
                }
                .mode-tab {
                  padding: 0.28rem 0.72rem;
                  border-radius: 0.34rem;
                  color: var(--text-secondary);
                  text-decoration: none;
                  font-size: 0.84rem;
                  font-weight: 600;
                }
                .mode-tab:hover { color: var(--text); }
                .mode-tab.active {
                  background: var(--primary);
                  color: #FFFFFF;
                }
                .guild-picker-label {
                  font-size: 0.82rem;
                  font-weight: 700;
                  color: var(--text-secondary);
                  white-space: nowrap;
                }
                .topbar-select {
                  width: 100%;
                  min-width: 190px;
                  max-width: 280px;
                  background: var(--surface);
                  color: var(--text);
                  border: 1.5px solid var(--primary);
                  border-radius: 0.42rem;
                  padding: 0.34rem 0.6rem;
                  font-size: 0.86rem;
                  font-weight: 600;
                  font-family: inherit;
                }
                .erp-shell {
                  display: flex;
                  width: 100%;
                  max-width: 100%;
                  min-height: calc(100vh - 56px);
                }
                .erp-sidebar {
                  width: 236px;
                  flex-shrink: 0;
                  background: var(--sidebar-bg);
                  color: var(--sidebar-text);
                  border-right: 1px solid #0C211F;
                  padding: 1.1rem 0.85rem;
                  display: flex;
                  flex-direction: column;
                  gap: 0.85rem;
                }
                .sidebar-brand {
                  display: flex;
                  align-items: center;
                  gap: 0.65rem;
                  padding: 0.15rem 0.35rem 0.75rem 0.35rem;
                  border-bottom: 1px solid var(--sidebar-border);
                }
                .sidebar-brand-mark {
                  width: 2rem;
                  height: 2rem;
                  border-radius: 0.45rem;
                  background: var(--gold);
                  color: #112D2A;
                  font-weight: 800;
                  font-size: 0.84rem;
                  display: inline-flex;
                  align-items: center;
                  justify-content: center;
                  letter-spacing: 0.02em;
                  flex-shrink: 0;
                }
                .sidebar-brand-title {
                  font-weight: 700;
                  font-size: 0.96rem;
                  color: #FFFFFF;
                  line-height: 1.2;
                }
                .sidebar-section-label {
                  font-size: 0.74rem;
                  font-weight: 600;
                  letter-spacing: 0.03em;
                  color: var(--sidebar-muted);
                  margin-top: 0.12rem;
                }
                .sidebar-context {
                  background: var(--sidebar-surface);
                  border: 1px solid var(--sidebar-border);
                  border-radius: 0.48rem;
                  padding: 0.62rem 0.72rem;
                }
                .sidebar-pill {
                  display: inline-block;
                  font-size: 0.73rem;
                  font-weight: 700;
                  color: #112D2A;
                  background: var(--gold);
                  padding: 0.1rem 0.48rem;
                  border-radius: 999px;
                  margin-bottom: 0.25rem;
                }
                .sidebar-context-label {
                  font-size: 0.76rem;
                  color: var(--sidebar-muted);
                  font-weight: 600;
                }
                .sidebar-context-sub {
                  font-size: 0.78rem;
                  color: var(--sidebar-muted);
                  line-height: 1.4;
                }
                .sidebar-guild-name {
                  font-weight: 700;
                  font-size: 0.88rem;
                  color: #FFFFFF;
                  margin-top: 0.18rem;
                  word-break: break-word;
                }
                .sidebar-nav {
                  display: flex;
                  flex-direction: column;
                  gap: 0.25rem;
                }
                .nav-item {
                  position: relative;
                  display: flex;
                  align-items: center;
                  gap: 0.55rem;
                  padding: 0.56rem 0.75rem 0.56rem 0.85rem;
                  border-radius: 0.44rem;
                  color: var(--sidebar-text);
                  text-decoration: none;
                  font-size: 0.9rem;
                  font-weight: 500;
                  border: 1px solid transparent;
                }
                .nav-dot {
                  width: 0.38rem;
                  height: 0.38rem;
                  border-radius: 999px;
                  background: var(--sidebar-muted);
                  opacity: 0.55;
                  flex-shrink: 0;
                }
                .nav-item:hover {
                  background: var(--sidebar-hover);
                  color: #FFFFFF;
                }
                .nav-item.active {
                  background: var(--sidebar-active);
                  color: #FFFFFF;
                  border-color: #2F6B63;
                  box-shadow: inset 3px 0 0 var(--gold);
                  font-weight: 700;
                }
                .nav-item.active .nav-dot {
                  background: var(--gold);
                  opacity: 1;
                }
                .erp-main {
                  flex: 1;
                  min-width: 0;
                  width: 100%;
                  overflow-wrap: anywhere;
                  padding: 1.35rem 1.65rem 2.4rem 1.65rem;
                  max-width: 1140px;
                }
                .login-shell {
                  max-width: 480px;
                  margin: 3.75rem auto;
                  padding: 0 1.25rem;
                }
                .erp-card {
                  background: var(--surface);
                  border: 1px solid var(--border);
                  border-radius: 0.55rem;
                  padding: 1.15rem 1.25rem;
                  margin-bottom: 1rem;
                  min-width: 0;
                  max-width: 100%;
                  box-shadow: 0 1px 2px rgba(28, 40, 36, 0.04);
                }
                .erp-card-table { padding: 0; overflow: hidden; }
                .table-card-header {
                  display: flex;
                  align-items: baseline;
                  justify-content: space-between;
                  gap: 0.75rem;
                  flex-wrap: wrap;
                  padding: 0.9rem 1.15rem;
                  border-bottom: 1px solid var(--border);
                  background: var(--surface);
                }
                .table-card-header h2 { margin: 0; }
                .login-card {
                  text-align: center;
                  padding: 2rem 1.65rem;
                  border-top: 4px solid var(--sidebar-bg);
                }
                .login-brand-mark {
                  width: 2.6rem;
                  height: 2.6rem;
                  margin: 0 auto 0.65rem auto;
                  border-radius: 0.55rem;
                  background: var(--sidebar-bg);
                  color: var(--gold);
                  font-weight: 800;
                  font-size: 1rem;
                  display: flex;
                  align-items: center;
                  justify-content: center;
                  border: 1px solid var(--gold);
                }
                .brand-pill {
                  display: inline-block;
                  padding: 0.18rem 0.68rem;
                  border-radius: 999px;
                  background: var(--gold-soft);
                  color: var(--gold-ink);
                  border: 1px solid var(--gold-border);
                  font-size: 0.77rem;
                  font-weight: 700;
                  margin-bottom: 0.55rem;
                }
                h1 { margin: 0; font-size: 1.36rem; line-height: 1.3; letter-spacing: -0.01em; color: var(--text); }
                h2 { margin: 0; font-size: 1.04rem; line-height: 1.35; color: var(--text); }
                .muted { color: var(--muted); }
                .small { font-size: 0.82rem; }
                .mono {
                  font-family: ui-monospace, SFMono-Regular, Consolas, monospace;
                  font-variant-numeric: tabular-nums;
                }
                .breadcrumb { margin-bottom: 0.22rem; font-weight: 600; }
                .page-header, .section-header, .erp-section-header {
                  display: flex;
                  align-items: center;
                  justify-content: space-between;
                  gap: 0.85rem;
                  flex-wrap: wrap;
                  margin-bottom: 1rem;
                }
                .server-context-bar {
                  background: var(--surface);
                  border: 1px solid var(--border);
                  border-left: 4px solid var(--primary);
                  border-radius: 0.55rem;
                  padding: 0.85rem 1.15rem;
                  margin-bottom: 1rem;
                  box-shadow: 0 1px 2px rgba(28, 40, 36, 0.04);
                }
                .server-title-row {
                  display: flex;
                  align-items: center;
                  gap: 0.55rem;
                  flex-wrap: wrap;
                }
                .server-id-chip {
                  display: inline-flex;
                  align-items: center;
                  padding: 0.14rem 0.52rem;
                  border-radius: 0.34rem;
                  font-size: 0.78rem;
                  background: var(--surface-muted);
                  color: var(--text-secondary);
                  border: 1px solid var(--border);
                }
                .empty-guide-card {
                  background: var(--surface-tint);
                  border-style: dashed;
                  border-color: var(--border-strong);
                }
                .empty-guide-card h2 { margin-bottom: 0.35rem; }
                .empty-guide-card p { margin: 0; }
                .erp-section-header {
                  padding-bottom: 0.65rem;
                  border-bottom: 1px solid var(--border);
                  margin-bottom: 0.9rem;
                }
                .section-sub { margin: 0.18rem 0 0 0; }
                .erp-section-title {
                  font-size: 0.92rem;
                  font-weight: 700;
                  color: var(--text);
                  padding-bottom: 0.45rem;
                  border-bottom: 1px solid var(--border);
                  margin-bottom: 0.6rem;
                }
                .erp-section-body {
                  margin: 0;
                  color: var(--text-secondary);
                  font-size: 0.92rem;
                }
                /* Owner Overview Primary / Secondary Hierarchy */
                .owner-overview-grid {
                  display: grid;
                  grid-template-columns: minmax(0, 1.85fr) minmax(230px, 1fr);
                  gap: 1rem;
                  align-items: stretch;
                  margin-bottom: 1rem;
                }
                .owner-primary-card {
                  margin-bottom: 0;
                  border-top: 3px solid var(--primary);
                  display: flex;
                  flex-direction: column;
                  justify-content: space-between;
                }
                .card-eyebrow {
                  font-size: 0.76rem;
                  font-weight: 700;
                  color: var(--primary);
                  letter-spacing: 0.03em;
                  margin-bottom: 0.65rem;
                }
                .owner-primary-metrics {
                  display: grid;
                  grid-template-columns: minmax(0, 1fr) 1px minmax(0, 1.15fr);
                  gap: 1.1rem;
                  align-items: start;
                }
                .primary-metric-divider {
                  background: var(--border);
                  align-self: stretch;
                }
                .primary-metric-block { min-width: 0; }
                .primary-status-row { margin: 0.2rem 0 0.38rem 0; }
                .primary-heartbeat {
                  font-size: 1.16rem;
                  font-weight: 700;
                  color: var(--text);
                  margin: 0.22rem 0 0.32rem 0;
                  word-break: break-word;
                }
                .owner-secondary-card {
                  margin-bottom: 0;
                  background: var(--surface-tint);
                  border-top: 3px solid var(--gold);
                  display: flex;
                  flex-direction: column;
                  justify-content: space-between;
                  gap: 0.85rem;
                }
                .secondary-stat-number {
                  font-size: 1.7rem;
                  font-weight: 800;
                  line-height: 1.15;
                  color: var(--text);
                  margin: 0.15rem 0 0.25rem 0;
                }
                .owner-quick-links {
                  display: flex;
                  gap: 0.45rem;
                  flex-wrap: wrap;
                  padding-top: 0.65rem;
                  border-top: 1px solid var(--border);
                }
                .kpi-label {
                  color: var(--muted);
                  font-size: 0.8rem;
                  font-weight: 700;
                  margin-bottom: 0.2rem;
                }
                .grid-two {
                  display: grid;
                  grid-template-columns: repeat(auto-fit, minmax(min(100%, 280px), 1fr));
                  gap: 1rem;
                }
                /* Desktop Primary / Secondary Two-Column Welcome Settings */
                .welcome-split-grid {
                  display: grid;
                  grid-template-columns: minmax(0, 1.62fr) minmax(260px, 1fr);
                  gap: 1.1rem;
                  align-items: start;
                }
                .welcome-main-card {
                  margin-bottom: 0;
                  border-top: 3px solid var(--primary);
                }
                .welcome-side-card {
                  margin-bottom: 0;
                  background: var(--surface-tint);
                  border-top: 3px solid var(--sidebar-bg);
                }
                .side-card-header { margin-bottom: 0.75rem; }
                .meta-list {
                  margin: 0 0 0.85rem 0;
                  display: flex;
                  flex-direction: column;
                  gap: 0.48rem;
                }
                .meta-row {
                  display: flex;
                  justify-content: space-between;
                  align-items: baseline;
                  gap: 0.65rem;
                  padding-bottom: 0.42rem;
                  border-bottom: 1px dashed var(--border);
                  font-size: 0.86rem;
                }
                .meta-row dt {
                  color: var(--muted);
                  font-weight: 600;
                  flex-shrink: 0;
                }
                .meta-row dd {
                  margin: 0;
                  font-weight: 700;
                  color: var(--text);
                  text-align: right;
                  min-width: 0;
                  overflow-wrap: anywhere;
                }
                .side-preview-label {
                  font-size: 0.8rem;
                  font-weight: 700;
                  color: var(--muted);
                  margin-bottom: 0.35rem;
                }
                .side-next-step {
                  margin: 0.75rem 0 0 0;
                  line-height: 1.45;
                }
                /* Status Badges with Pale Background + Icon + Text */
                .badge {
                  display: inline-flex;
                  align-items: center;
                  gap: 0.3rem;
                  padding: 0.18rem 0.58rem;
                  border-radius: 999px;
                  font-size: 0.79rem;
                  font-weight: 700;
                  border: 1px solid transparent;
                  line-height: 1.35;
                }
                .badge-lg {
                  font-size: 0.88rem;
                  padding: 0.24rem 0.72rem;
                }
                .badge-ok { background: var(--ok-bg); color: var(--ok-text); border-color: var(--ok-border); }
                .badge-ok::before { content: "✓"; font-weight: 800; }
                .badge-warn { background: var(--warn-bg); color: var(--warn-text); border-color: var(--warn-border); }
                .badge-warn::before { content: "◷"; }
                .badge-err { background: var(--err-bg); color: var(--err-text); border-color: var(--err-border); }
                .badge-err::before { content: "!"; font-weight: 800; }
                .badge-neutral { background: var(--neutral-bg); color: var(--neutral-text); border-color: var(--neutral-border); }
                .badge-neutral::before { content: "•"; }
                .badge-readonly {
                  background: var(--surface-muted);
                  color: var(--text-secondary);
                  border-color: var(--border-strong);
                }
                .btn {
                  display: inline-flex;
                  align-items: center;
                  justify-content: center;
                  gap: 0.45rem;
                  padding: 0.48rem 0.98rem;
                  border-radius: 0.44rem;
                  border: 1px solid transparent;
                  font-size: 0.88rem;
                  font-weight: 700;
                  cursor: pointer;
                  text-decoration: none;
                  font-family: inherit;
                  line-height: 1.3;
                }
                .btn-icon { width: 1.08rem; height: 1.08rem; flex-shrink: 0; }
                .btn-sm { padding: 0.34rem 0.68rem; font-size: 0.82rem; }
                .btn:disabled { opacity: 0.52; cursor: not-allowed; }
                .btn-primary { background: var(--primary); color: #FFFFFF; }
                .btn-primary:hover:not(:disabled) { background: var(--primary-hover); }
                .btn-discord { background: var(--discord); color: #FFFFFF; padding: 0.58rem 1.2rem; }
                .btn-discord:hover:not(:disabled) { background: var(--discord-hover); }
                .btn-secondary {
                  background: var(--surface);
                  color: var(--text);
                  border-color: var(--border-strong);
                }
                .btn-secondary:hover:not(:disabled) { background: var(--surface-muted); }
                .btn-danger { background: var(--danger); color: #FFFFFF; }
                .btn-danger:hover:not(:disabled) { background: var(--danger-hover); }
                .page-actions, .actions-inline { display: flex; align-items: center; gap: 0.5rem; flex-wrap: wrap; }
                .alert {
                  padding: 0.68rem 0.95rem;
                  border-radius: 0.46rem;
                  margin: 0 0 0.95rem 0;
                  font-size: 0.88rem;
                  font-weight: 600;
                  border: 1px solid transparent;
                }
                .alert-error { background: var(--err-bg); color: var(--err-text); border-color: var(--err-border); }
                .alert-warn { background: var(--warn-bg); color: var(--warn-text); border-color: var(--warn-border); }
                .alert-ok { background: var(--ok-bg); color: var(--ok-text); border-color: var(--ok-border); }
                .summary-box {
                  background: var(--surface);
                  border: 1px solid var(--border);
                  border-radius: 0.44rem;
                  padding: 0.68rem 0.85rem;
                  font-size: 0.88rem;
                  color: var(--text);
                  min-width: 0;
                  max-width: 100%;
                  overflow-wrap: anywhere;
                  word-break: break-word;
                }
                .form-group { margin-bottom: 0.95rem; min-width: 0; max-width: 100%; }
                .field-label { display: block; font-weight: 700; margin-bottom: 0.35rem; font-size: 0.88rem; color: var(--text); }
                .field-label-row {
                  display: flex;
                  justify-content: space-between;
                  align-items: baseline;
                  gap: 0.5rem;
                  margin-bottom: 0.35rem;
                }
                .field-label-row .field-label { margin-bottom: 0; }
                .field-hint { margin-top: 0.3rem; }
                .field-help-row { display: flex; justify-content: space-between; gap: 0.65rem; flex-wrap: wrap; margin-top: 0.32rem; min-width: 0; }
                .input {
                  width: 100%;
                  max-width: 100%;
                  min-width: 0;
                  background: var(--surface);
                  color: var(--text);
                  border: 1px solid var(--border-strong);
                  border-radius: 0.44rem;
                  padding: 0.52rem 0.7rem;
                  font-size: 0.92rem;
                  font-family: inherit;
                  text-overflow: ellipsis;
                }
                .input:focus {
                  border-color: var(--primary);
                }
                .input:disabled { background: var(--surface-muted); color: var(--muted); }
                .radio-cards {
                  display: grid;
                  grid-template-columns: repeat(2, minmax(0, 1fr));
                  gap: 0.6rem;
                }
                .radio-card {
                  display: flex;
                  align-items: flex-start;
                  gap: 0.5rem;
                  padding: 0.58rem 0.72rem;
                  border: 1px solid var(--border-strong);
                  border-radius: 0.46rem;
                  background: var(--surface);
                  cursor: pointer;
                  min-width: 0;
                }
                .radio-card:has(input:checked) {
                  border-color: var(--primary);
                  background: var(--primary-soft);
                }
                .radio-card input {
                  margin-top: 0.2rem;
                  accent-color: var(--primary);
                  flex-shrink: 0;
                }
                .radio-card-title {
                  display: block;
                  font-size: 0.88rem;
                  color: var(--text);
                  line-height: 1.3;
                }
                .radio-card-desc {
                  display: block;
                  font-size: 0.77rem;
                  color: var(--muted);
                  margin-top: 0.12rem;
                  line-height: 1.35;
                }
                .actions { margin-top: 1rem; display: flex; gap: 0.6rem; flex-wrap: wrap; }
                .form-actions-bar {
                  padding-top: 0.9rem;
                  border-top: 1px solid var(--border);
                }
                .actions-center { justify-content: center; }
                /* Compact Scannable Tables */
                .table-wrap { overflow-x: auto; }
                .erp-table { width: 100%; border-collapse: collapse; font-size: 0.87rem; }
                .erp-table th, .erp-table td {
                  text-align: left;
                  padding: 0.5rem 0.85rem;
                  border-bottom: 1px solid var(--border);
                  vertical-align: top;
                }
                .erp-table th {
                  background: var(--surface-muted);
                  color: var(--text-secondary);
                  font-weight: 700;
                  font-size: 0.79rem;
                  letter-spacing: 0.02em;
                  border-bottom: 2px solid #CFC8B6;
                  white-space: nowrap;
                }
                .erp-table tbody tr:last-child td { border-bottom: none; }
                .erp-table tbody tr:hover { background: var(--surface-tint); }
                .erp-table .num-col { text-align: right; white-space: nowrap; }
                .cell-strong { font-weight: 700; color: var(--text); }
                .cell-nowrap { white-space: nowrap; }
                .ver-chip {
                  display: inline-block;
                  padding: 0.08rem 0.42rem;
                  border-radius: 0.3rem;
                  background: var(--surface-muted);
                  border: 1px solid var(--border);
                  font-size: 0.78rem;
                  font-weight: 700;
                }
                .failure-reason-cell {
                  color: var(--err-text);
                  font-weight: 600;
                  min-width: 200px;
                }
                .mobile-nav-toggle { display: none; }
                .sidebar-backdrop {
                  position: fixed;
                  inset: 0;
                  background: rgba(17, 45, 42, 0.46);
                  z-index: 35;
                }
                .modal-backdrop {
                  position: fixed;
                  inset: 0;
                  background: rgba(17, 45, 42, 0.5);
                  display: flex;
                  align-items: center;
                  justify-content: center;
                  padding: 1rem;
                  z-index: 50;
                }
                .modal-card {
                  max-width: 450px;
                  width: 100%;
                  margin: 0;
                }
                .hidden { display: none !important; }
                code {
                  background: var(--surface-muted);
                  color: var(--text);
                  padding: 0.08rem 0.34rem;
                  border-radius: 0.25rem;
                  border: 1px solid var(--border);
                  font-size: 0.82rem;
                  overflow-wrap: anywhere;
                  word-break: break-word;
                }
                @media (max-width: 1120px) {
                  .topbar { flex-wrap: wrap; }
                  .topbar-guild-picker { order: 3; width: 100%; justify-content: flex-start; flex-wrap: wrap; }
                }
                @media (max-width: 860px) {
                  .mobile-nav-toggle { display: inline-flex; }
                  .topbar {
                    position: static;
                    flex-direction: column;
                    align-items: stretch;
                    padding: 0.6rem 0.75rem;
                    gap: 0.48rem;
                    width: 100%;
                    max-width: 100%;
                  }
                  .topbar-left {
                    width: 100%;
                    flex-shrink: 1;
                    flex-wrap: wrap;
                    gap: 0.42rem;
                  }
                  .mode-tabs {
                    display: flex;
                    width: 100%;
                    max-width: 100%;
                  }
                  .mode-tab {
                    flex: 1 1 0;
                    min-width: 0;
                    text-align: center;
                    padding: 0.34rem 0.45rem;
                    font-size: 0.82rem;
                    white-space: normal;
                  }
                  .topbar-right {
                    width: 100%;
                    flex-shrink: 1;
                    flex-wrap: wrap;
                    justify-content: space-between;
                    gap: 0.45rem;
                  }
                  #current-account-label {
                    min-width: 0;
                    overflow-wrap: anywhere;
                    word-break: break-all;
                  }
                  .topbar-guild-picker {
                    order: 0;
                    width: 100%;
                    max-width: 100%;
                    flex-wrap: wrap;
                    align-items: center;
                    justify-content: space-between;
                    gap: 0.35rem;
                  }
                  .topbar-select {
                    order: 2;
                    flex: 1 1 100%;
                    width: 100%;
                    min-width: 0;
                    max-width: 100%;
                    text-overflow: ellipsis;
                  }
                  .erp-shell {
                    display: block;
                    width: 100%;
                    max-width: 100%;
                  }
                  .owner-overview-grid,
                  .owner-primary-metrics,
                  .welcome-split-grid,
                  .grid-two,
                  .radio-cards {
                    grid-template-columns: minmax(0, 1fr);
                    gap: 0.75rem;
                  }
                  .primary-metric-divider {
                    height: 1px;
                    width: 100%;
                  }
                  .erp-sidebar {
                    position: fixed;
                    top: 0;
                    left: 0;
                    bottom: 0;
                    width: min(260px, 84vw);
                    z-index: 40;
                    visibility: hidden;
                    transform: translateX(-100%);
                    transition: transform 0.2s ease, visibility 0.2s ease;
                    box-shadow: 0 10px 28px rgba(17, 45, 42, 0.35);
                  }
                  .erp-sidebar.open {
                    visibility: visible;
                    transform: translateX(0);
                  }
                  .erp-main {
                    padding: 0.9rem 0.75rem 2rem 0.75rem;
                    width: 100%;
                    max-width: 100%;
                  }
                  .erp-card { padding: 0.95rem 0.9rem; }
                  .erp-card-table { padding: 0; }
                  .server-context-bar { padding: 0.75rem 0.9rem; }
                  .actions .btn { flex: 1 1 auto; min-height: 2.4rem; }
                }
              </style>
            </head>
            <body>
            """);
    }

    private static void AppendTopBar(
        StringBuilder sb,
        string userDisplay,
        string roleLabel,
        bool isOwner,
        bool hasManageableGuilds,
        string activeMode,
        IReadOnlyList<ManageableGuildDto>? guilds,
        string? csrfToken,
        bool showSidebarToggle)
    {
        sb.AppendLine("""<header class="topbar">""");
        sb.AppendLine("""  <div class="topbar-left">""");
        if (showSidebarToggle)
        {
            sb.AppendLine("""    <button type="button" class="btn btn-secondary btn-sm mobile-nav-toggle" id="sidebar-toggle-btn" aria-expanded="false" aria-controls="erp-sidebar" aria-label="開啟或收合側邊導覽">選單</button>""");
        }
        sb.AppendLine("""    <a class="brand" href="/"><span class="brand-dot" aria-hidden="true"></span><span>SuDo_bot 管理後台</span></a>""");
        sb.AppendLine($"""    <span class="role-badge" id="current-role-badge">{Encode(roleLabel)}</span>""");

        if (isOwner && hasManageableGuilds)
        {
            var serverClass = activeMode == "server" ? "mode-tab active" : "mode-tab";
            var ownerClass = activeMode == "owner" ? "mode-tab active" : "mode-tab";
            sb.AppendLine($"""
                    <nav class="mode-tabs" aria-label="模式切換">
                      <a class="{serverClass}" href="/?mode=server">伺服器管理工作區</a>
                      <a class="{ownerClass}" href="/?mode=owner">Bot 擁有者後台</a>
                    </nav>
                """);
        }

        sb.AppendLine("""  </div>""");

        if (activeMode == "server" && guilds is { Count: > 0 })
        {
            sb.AppendLine("""
                  <div class="topbar-guild-picker">
                    <label class="guild-picker-label" for="guild-select">切換伺服器：</label>
                    <select id="guild-select" class="topbar-select">
                      <option value="">-- 請選擇伺服器 --</option>
                """);
            foreach (var g in guilds)
            {
                sb.AppendLine($"""      <option value="{Encode(g.Id)}" data-guild-name="{Encode(g.Name)}">{Encode(g.Name)} ({Encode(g.Id)}) — {Encode(g.RoleLabel)}</option>""");
            }
            sb.AppendLine("""
                    </select>
                    <span class="badge badge-neutral" id="topbar-active-guild">未選擇</span>
                  </div>
                """);
        }

        sb.AppendLine("""  <div class="topbar-right">""");
        sb.AppendLine($"""    <span class="muted small" id="current-account-label">{Encode(userDisplay)}</span>""");
        sb.AppendLine("""    <form method="post" action="/auth/logout" style="margin:0;">""");
        if (!string.IsNullOrWhiteSpace(csrfToken))
        {
            sb.AppendLine($"""      <input type="hidden" name="__RequestVerificationToken" value="{Encode(csrfToken)}" />""");
        }
        sb.AppendLine("""      <button type="submit" class="btn btn-secondary btn-sm">登出</button>""");
        sb.AppendLine("""    </form>""");
        sb.AppendLine("""  </div>""");
        sb.AppendLine("""</header>""");
    }

    private static string Encode(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);
}
