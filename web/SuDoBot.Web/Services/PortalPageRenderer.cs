using System.Net;
using System.Text;
using SuDoBot.Web.Models;

namespace SuDoBot.Web.Services;

public static class PortalPageRenderer
{
    private const string ThemeScriptBody = """
              // --- Theme Preference (OS Fallback + LocalStorage Persistence + Zero-Reload Switch) ---
              const THEME_STORAGE_KEY = 'sudobot-portal-theme';
              const themeBtn = document.getElementById('theme-toggle-btn');
              const themeIconEl = document.getElementById('theme-toggle-icon');
              const themeLabelEl = document.getElementById('theme-toggle-label');

              function readStoredTheme() {
                try {
                  const st = globalThis.localStorage;
                  if (st && typeof st.getItem === 'function') {
                    const v = st.getItem(THEME_STORAGE_KEY);
                    if (v === 'light' || v === 'dark') return v;
                  }
                } catch (_) {}
                return null;
              }

              function detectSystemTheme() {
                try {
                  if (typeof globalThis.matchMedia === 'function') {
                    const mq = globalThis.matchMedia('(prefers-color-scheme: dark)');
                    if (mq && mq.matches === true) return 'dark';
                  }
                } catch (_) {}
                return 'light';
              }

              let activeTheme = readStoredTheme() || detectSystemTheme();

              function applyTheme(nextTheme, persistPreference) {
                activeTheme = nextTheme === 'dark' ? 'dark' : 'light';
                const rootEl = document.documentElement;
                if (rootEl && typeof rootEl.setAttribute === 'function') {
                  rootEl.setAttribute('data-theme', activeTheme);
                  if (rootEl.style) rootEl.style.colorScheme = activeTheme;
                }
                if (persistPreference) {
                  try {
                    const st = globalThis.localStorage;
                    if (st && typeof st.setItem === 'function') {
                      st.setItem(THEME_STORAGE_KEY, activeTheme);
                    }
                  } catch (_) {}
                }
                const isDark = activeTheme === 'dark';
                if (themeBtn) {
                  themeBtn.setAttribute('aria-pressed', isDark ? 'true' : 'false');
                  themeBtn.setAttribute('aria-label', isDark ? '切換淺色或深色主題（目前：深色模式）' : '切換淺色或深色主題（目前：淺色模式）');
                }
                if (themeIconEl) themeIconEl.textContent = isDark ? '☾' : '☀';
                if (themeLabelEl) themeLabelEl.textContent = isDark ? '深色' : '淺色';
              }

              applyTheme(activeTheme, false);

              if (themeBtn) {
                themeBtn.addEventListener('click', () => {
                  applyTheme(activeTheme === 'dark' ? 'light' : 'dark', true);
                });
              }

              try {
                if (typeof globalThis.matchMedia === 'function') {
                  const sysMq = globalThis.matchMedia('(prefers-color-scheme: dark)');
                  if (sysMq && typeof sysMq.addEventListener === 'function') {
                    sysMq.addEventListener('change', (ev) => {
                      if (!readStoredTheme()) {
                        applyTheme(ev && ev.matches ? 'dark' : 'light', false);
                      }
                    });
                  }
                }
              } catch (_) {}
        """;

    public static string RenderLoginPage(bool oauthConfigured, string? errorMessage = null)
    {
        var sb = new StringBuilder();
        AppendHtmlHeader(sb, "登入 - SuDo_bot 管理後台", csrfToken: null);
        AppendTopBar(
            sb,
            userDisplay: null,
            roleLabel: null,
            isOwner: false,
            hasManageableGuilds: false,
            activeMode: string.Empty,
            guilds: null,
            csrfToken: null,
            showSidebarToggle: false);

        sb.AppendLine("""
            <main class="login-shell">
              <section class="erp-card login-card">
                <div class="login-brand-mark" aria-hidden="true">SU</div>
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
            <script>
            (function () {
            """);
        sb.AppendLine(ThemeScriptBody);
        sb.AppendLine("""
            })();
            </script>
            </body>
            </html>
            """);
        return sb.ToString();
    }

    public static string RenderForbiddenPage(string title, string message, bool isAuthenticated, string? username, string? csrfToken)
    {
        var sb = new StringBuilder();
        AppendHtmlHeader(sb, $"{title} - SuDo_bot 管理後台", csrfToken);
        AppendTopBar(
            sb,
            isAuthenticated ? (username ?? string.Empty) : null,
            roleLabel: isAuthenticated ? "權限受限" : null,
            isOwner: false,
            hasManageableGuilds: false,
            activeMode: string.Empty,
            guilds: null,
            csrfToken: isAuthenticated ? csrfToken : null,
            showSidebarToggle: false);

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
            """);
        sb.AppendLine("""
            <script>
            (function () {
            """);
        sb.AppendLine(ThemeScriptBody);
        sb.AppendLine("""
            })();
            </script>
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
            <script>
            (function () {
            """);
        sb.AppendLine(ThemeScriptBody);
        sb.AppendLine("""
            })();
            </script>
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

        var bannerClass = dashboard.ConnectionStatus switch
        {
            "已連線" => "conn-banner conn-banner-sky",
            "離線" => "conn-banner conn-banner-err",
            _ => "conn-banner conn-banner-neutral"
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
                  <span class="sidebar-brand-mark" aria-hidden="true">SU</span>
                  <div class="sidebar-brand-copy">
                    <div class="sidebar-brand-title">SuDo</div>
                  </div>
                </div>
                <div class="sidebar-context">
                  <span class="sidebar-pill">擁有者唯讀</span>
                  <div class="sidebar-context-sub">全局運行心跳與套用稽核紀錄</div>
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
                    <div class="heading-bar-row">
                      <span class="heading-accent" aria-hidden="true"></span>
                      <h1 id="owner-page-title">{Encode(pageTitle)} <span class="badge badge-readonly">唯讀</span></h1>
                    </div>
                  </div>
                  <div class="page-actions">
                    <button type="button" class="btn btn-secondary" id="refresh-owner-btn">重新整理</button>
                  </div>
                </div>

                <div id="owner-alert" class="alert hidden" role="status" aria-live="polite"></div>

                <section id="owner-tab-overview" class="erp-view{overviewHidden}" aria-labelledby="nav-owner-overview">
                  <div id="owner-conn-banner" class="{bannerClass}">
                    <span class="conn-banner-dot" aria-hidden="true"></span>
                    <span id="owner-banner-text">Bot 狀態：{Encode(dashboard.ConnectionStatus)}</span>
                    <span class="conn-banner-sep" aria-hidden="true">·</span>
                    <span class="mono small" id="owner-bot-tag">{(string.IsNullOrWhiteSpace(dashboard.BotTag) ? "尚未取得 Bot 帳號識別" : $"帳號：{Encode(dashboard.BotTag)}")}</span>
                  </div>

                  <div class="owner-overview-grid">
                    <article class="erp-card owner-primary-card">
                      <div class="card-eyebrow">即時運行狀態</div>
                      <div class="owner-primary-metrics">
                        <div class="primary-metric-block">
                          <div class="kpi-label">Bot 連線狀態</div>
                          <div class="primary-status-row">
                            <span id="owner-conn-status" class="badge badge-lg {statusClass}">{Encode(dashboard.ConnectionStatus)}</span>
                          </div>
                          <div class="muted small">Discord Gateway 與同步通道</div>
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
            """);
        sb.AppendLine(ThemeScriptBody);
        sb.AppendLine("""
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

              function updateOwnerBanner(statusText) {
                const banner = document.getElementById('owner-conn-banner');
                const bannerText = document.getElementById('owner-banner-text');
                if (bannerText) bannerText.textContent = 'Bot 狀態：' + statusText;
                if (banner) {
                  banner.className = statusText === '已連線'
                    ? 'conn-banner conn-banner-sky'
                    : (statusText === '離線' ? 'conn-banner conn-banner-err' : 'conn-banner conn-banner-neutral');
                }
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
                    updateOwnerBanner('未知');
                    document.getElementById('owner-last-heartbeat').textContent = '無法讀取';
                    document.getElementById('owner-guild-count').textContent = '無法讀取';
                    showOwnerAlert('error', '暫時無法讀取擁有者後台資料（HTTP ' + res.status + '），摘要已標示為無法讀取。');
                    return;
                  }
                  const data = await res.json();
                  const st = data.connectionStatus || '未知';
                  const statusEl = document.getElementById('owner-conn-status');
                  statusEl.textContent = st;
                  statusEl.className = 'badge badge-lg ' + (st === '已連線' ? 'badge-ok' : (st === '離線' ? 'badge-err' : 'badge-neutral'));
                  updateOwnerBanner(st);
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
                  updateOwnerBanner('未知');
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
        var normalizedTab = activeTab switch
        {
            "welcome" or "welcome-leave" => "welcome",
            "message-logs" => "message-logs",
            "ticket-center" or "tickets" => "ticket-center",
            _ => "overview"
        };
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
                <script>
                (function () {
                """);
            sb.AppendLine(ThemeScriptBody);
            sb.AppendLine("""
                })();
                </script>
                </body>
                </html>
                """);
            return sb.ToString();
        }

        var overviewHidden = normalizedTab == "overview" ? string.Empty : " hidden";
        var welcomeHidden = normalizedTab == "welcome" ? string.Empty : " hidden";
        var msgLogsHidden = normalizedTab == "message-logs" ? string.Empty : " hidden";
        var ticketCenterHidden = normalizedTab == "ticket-center" ? string.Empty : " hidden";
        var pageTitle = normalizedTab switch
        {
            "welcome" => "歡迎與離開",
            "message-logs" => "訊息紀錄",
            "ticket-center" => "工單中心",
            _ => "伺服器總覽"
        };

        sb.AppendLine("""
            <div class="erp-shell">
              <div class="sidebar-backdrop hidden" id="sidebar-backdrop"></div>
              <aside class="erp-sidebar" id="erp-sidebar" aria-label="伺服器管理功能導覽">
                <div class="sidebar-brand">
                  <span class="sidebar-brand-mark" aria-hidden="true">SU</span>
                  <div class="sidebar-brand-copy">
                    <div class="sidebar-brand-title">SuDo</div>
                  </div>
                </div>
                <div class="sidebar-context">
                  <div class="sidebar-context-label">目前管理伺服器</div>
                  <div class="sidebar-guild-name" id="sidebar-guild-indicator">尚未選擇伺服器</div>
                </div>
                <nav class="sidebar-nav" aria-label="伺服器管理頁面">
                  <div class="sidebar-group-label">工作區</div>
            """);

        AppendServerNavButton(sb, "nav-server-overview", "overview", "總覽", normalizedTab == "overview");
        sb.AppendLine("""      <div class="sidebar-group-label">社群設定</div>""");
        AppendServerNavButton(sb, "nav-server-welcome", "welcome", "歡迎與離開", normalizedTab == "welcome");
        sb.AppendLine("""      <div class="sidebar-group-label">管理工具</div>""");
        AppendServerNavButton(sb, "nav-server-ticket-center", "ticket-center", "工單中心", normalizedTab == "ticket-center");
        AppendServerNavButton(sb, "nav-server-message-logs", "message-logs", "訊息紀錄", normalizedTab == "message-logs");

        sb.AppendLine($"""
                </nav>
              </aside>

              <main class="erp-main" id="main-content" data-initial-tab="{normalizedTab}" tabindex="-1">
                <header class="server-page-heading">
                  <div class="breadcrumb muted small">伺服器管理 / <span id="server-breadcrumb-current">{Encode(pageTitle)}</span></div>
                  <div class="server-title-row">
                    <span class="heading-accent" aria-hidden="true"></span>
                    <h1 id="panel-guild-title">尚未選擇伺服器</h1>
                    <span id="unsaved-indicator" class="badge badge-warn hidden">未儲存變更</span>
                  </div>
                  <div class="sr-only" id="summary-guild-name">尚未選擇伺服器</div>
                </header>

                <div id="server-conn-banner" class="conn-banner conn-banner-sky">
                  <span class="conn-banner-dot" aria-hidden="true"></span>
                  <span id="server-conn-text">請由上方「切換伺服器」選取要管理的伺服器</span>
                  <span class="conn-banner-sep" aria-hidden="true">·</span>
                  <span class="mono small" id="summary-guild-id">未選擇伺服器</span>
                </div>

                <div id="ui-alert" class="alert hidden" role="status" aria-live="polite"></div>
                <div id="failure-box" class="alert alert-error hidden" role="alert"></div>

                <section id="server-empty-guide" class="erp-card empty-guide-card">
                  <h2>請先選擇要管理的伺服器</h2>
                  <p class="muted">由頂部「切換伺服器」選單選取目標 Discord 伺服器後，即可查看總覽摘要、設定歡迎與離開通知或管理訊息紀錄。</p>
                </section>

                <section id="guild-settings-panel" class="hidden">
                  <div id="server-tab-overview" class="erp-view{overviewHidden}" aria-labelledby="nav-server-overview">
                    <div class="grid-two">
                      <section class="erp-card erp-section">
                        <div class="erp-section-header side-card-header">
                          <span class="erp-section-title no-border">歡迎與離開生效狀態</span>
                          <span id="overview-bot-badge" class="badge badge-neutral">Bot 未知</span>
                        </div>
                        <p id="overview-applied-text" class="erp-section-body">尚未選擇伺服器</p>
                        <p id="overview-leave-text" class="muted small overview-sub-line">離開通知：尚未選擇伺服器</p>
                      </section>
                      <section class="erp-card erp-section">
                        <div class="erp-section-title">最新同步與變更結果</div>
                        <p id="overview-latest-text" class="erp-section-body">尚未選擇伺服器</p>
                        <p id="overview-channel-stats" class="muted small overview-sub-line">頻道資訊：尚未選擇伺服器</p>
                      </section>
                    </div>
                    <div class="grid-two">
                      <section class="erp-card module-entry-card">
                        <div>
                          <div class="card-eyebrow">社群設定</div>
                          <h2>歡迎與離開</h2>
                          <p class="muted small section-sub">管理新成員歡迎訊息與成員離開通知頻道；變更送出後經 Bot 確認套用。</p>
                        </div>
                        <div class="actions-inline">
                          <button type="button" class="btn btn-secondary" id="overview-reload-btn">重新讀取</button>
                          <button type="button" class="btn btn-primary" id="goto-welcome-btn">前往歡迎與離開</button>
                        </div>
                      </section>
                      <section class="erp-card module-entry-card">
                        <div>
                          <div class="card-eyebrow">管理工具</div>
                          <h2>工單中心</h2>
                          <p id="overview-ticket-summary" class="muted small section-sub">尚未選擇伺服器</p>
                        </div>
                        <div class="actions-inline">
                          <button type="button" class="btn btn-primary" id="goto-tickets-btn">前往工單中心</button>
                        </div>
                      </section>
                      <section class="erp-card module-entry-card">
                        <div>
                          <div class="card-eyebrow">管理工具</div>
                          <h2>訊息紀錄</h2>
                          <p id="overview-msglog-summary" class="muted small section-sub">尚未選擇伺服器</p>
                        </div>
                        <div class="actions-inline">
                          <button type="button" class="btn btn-primary" id="goto-msglogs-btn">前往訊息紀錄</button>
                        </div>
                      </section>
                    </div>
                  </div>

                  <div id="server-tab-welcome" class="erp-view{welcomeHidden}" aria-labelledby="nav-server-welcome">
                    <div class="welcome-split-grid">
                      <section class="erp-card welcome-main-card">
                        <div class="card-tint-header">
                          <h2>設定編輯（歡迎訊息）</h2>
                          <p class="muted small section-sub">送出後標記「等待套用」，經 Bot 驗證確認後轉為「已套用」。</p>
                        </div>
            """);

        sb.AppendLine("""
                        <form id="welcome-form" class="card-body-padded">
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
                              <label class="field-label" for="channel-select">歡迎頻道</label>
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

                        <div class="side-preview-label">生效設定內容</div>
                        <div class="summary-box">
                          <span id="applied-summary-text">尚未設定</span>
                        </div>

                        <p class="side-next-step muted small" id="summary-next-step">請先從頂部選取要管理的 Discord 伺服器。</p>
                      </aside>
                    </div>

                    <div id="leave-alert" class="alert hidden section-stack-gap" role="status" aria-live="polite"></div>
                    <div id="leave-failure-box" class="alert alert-error hidden section-stack-gap" role="alert"></div>

                    <div class="welcome-split-grid section-stack-gap">
                      <section class="erp-card welcome-main-card">
                        <div class="card-tint-header">
                          <h2>離開通知設定</h2>
                          <p class="muted small section-sub">設定成員離開伺服器時的通知頻道（與 Discord <code>/set_remove_ch</code> 共用設定來源），或選擇停用離開通知。</p>
                        </div>

                        <form id="leave-form" class="card-body-padded">
                          <div class="form-group">
                            <span class="field-label" id="leave-switch-label">離開通知開關</span>
                            <div class="radio-cards" role="radiogroup" aria-labelledby="leave-switch-label">
                              <label class="radio-card" for="leave-enabled-true">
                                <input type="radio" name="leave-enabled" id="leave-enabled-true" value="true">
                                <span>
                                  <strong class="radio-card-title">啟用離開通知</strong>
                                  <small class="radio-card-desc">成員離開時於指定頻道發送通知</small>
                                </span>
                              </label>
                              <label class="radio-card" for="leave-enabled-false">
                                <input type="radio" name="leave-enabled" id="leave-enabled-false" value="false" checked>
                                <span>
                                  <strong class="radio-card-title">停用／不發送</strong>
                                  <small class="radio-card-desc">成員離開時不發送頻道通知</small>
                                </span>
                              </label>
                            </div>
                          </div>

                          <div id="leave-fields">
                            <div class="form-group">
                              <label class="field-label" for="leave-channel-select">離開通知頻道</label>
                              <select id="leave-channel-select" class="input"></select>
                              <div class="field-hint muted small">僅列出 SuDo_bot 具備檢視與發送訊息權限的文字頻道。</div>
                            </div>
                          </div>

                          <div class="actions form-actions-bar">
                            <button type="submit" class="btn btn-primary" id="save-leave-btn" disabled>儲存離開通知</button>
                            <button type="button" class="btn btn-secondary" id="reload-leave-btn" disabled>重新讀取</button>
                          </div>
                        </form>
                      </section>

                      <aside id="leave-applied-summary" class="erp-card welcome-side-card" aria-label="目前生效離開通知摘要">
                        <div class="erp-section-header side-card-header">
                          <h2>離開通知目前生效</h2>
                          <span id="leave-status-badge" class="badge badge-neutral">尚未選擇</span>
                        </div>

                        <dl class="meta-list">
                          <div class="meta-row">
                            <dt>生效版本</dt>
                            <dd class="mono" id="leave-applied-version-val">尚無版本</dd>
                          </div>
                          <div class="meta-row">
                            <dt>通知頻道</dt>
                            <dd id="leave-applied-channel-val">尚未設定</dd>
                          </div>
                          <div class="meta-row">
                            <dt>最新同步</dt>
                            <dd class="mono small" id="leave-version-label">尚無版本資訊</dd>
                          </div>
                        </dl>

                        <div class="side-preview-label">生效設定內容</div>
                        <div class="summary-box">
                          <span id="leave-applied-summary-text">尚未設定</span>
                        </div>

                        <p class="side-next-step muted small" id="leave-next-step">請先從頂部選取要管理的 Discord 伺服器。</p>
                      </aside>
                    </div>
                  </div>
            """);

        sb.AppendLine($"""
                  <div id="server-tab-message-logs" class="erp-view{msgLogsHidden}" aria-labelledby="nav-server-message-logs">
            """);

        sb.AppendLine("""
                    <div id="msglog-alert" class="alert hidden" role="status" aria-live="polite"></div>
                    <div id="msglog-failure-box" class="alert alert-error hidden" role="alert"></div>

                    <div class="welcome-split-grid">
                      <section class="erp-card welcome-main-card">
                        <div class="card-tint-header">
                          <h2>訊息紀錄設定</h2>
                          <p class="muted small section-sub">設定訊息編輯與刪除紀錄的目的頻道及排除清單（與 Discord <code>/set_msg_edit_ch</code>、<code>/set_msg_delete_ch</code>、<code>/set_non_listening_msg_ch</code> 共用設定來源）。</p>
                        </div>

                        <form id="msglog-form" class="card-body-padded">
                          <div class="form-group">
                            <label class="field-label" for="msglog-edit-channel-select">編輯紀錄目的頻道</label>
                            <select id="msglog-edit-channel-select" class="input"></select>
                            <div class="field-hint muted small">選擇記錄成員編輯訊息前後差異的目的頻道，或選擇停用。</div>
                          </div>

                          <div class="form-group">
                            <label class="field-label" for="msglog-delete-channel-select">刪除紀錄目的頻道</label>
                            <select id="msglog-delete-channel-select" class="input"></select>
                            <div class="field-hint muted small">選擇記錄訊息刪除事件的目的頻道，或選擇停用。</div>
                          </div>

                          <div class="form-group">
                            <div class="field-label-row">
                              <span class="field-label" id="msglog-ignored-label">排除清單（不監聽編輯與刪除的頻道）</span>
                              <div class="actions-inline">
                                <span class="muted small mono" id="msglog-ignored-count">已選 0 個頻道</span>
                                <button type="button" class="btn btn-secondary btn-sm" id="msglog-clear-ignored-btn" disabled>清除全部</button>
                              </div>
                            </div>
                            <div id="msglog-ignored-list" class="exclude-checklist" role="group" aria-labelledby="msglog-ignored-label">
                              <div class="muted small">請先選擇伺服器以載入頻道清單。</div>
                            </div>
                            <div class="field-hint muted small">勾選的頻道在發生訊息編輯或刪除時不會寫入紀錄頻道。</div>
                          </div>

                          <div class="actions form-actions-bar">
                            <button type="submit" class="btn btn-primary" id="save-msglog-btn" disabled>儲存訊息紀錄</button>
                            <button type="button" class="btn btn-secondary" id="reload-msglog-btn" disabled>重新讀取</button>
                          </div>
                        </form>
                      </section>

                      <aside id="msglog-applied-summary" class="erp-card welcome-side-card" aria-label="目前生效訊息紀錄摘要">
                        <div class="erp-section-header side-card-header">
                          <h2>目前生效</h2>
                          <span id="msglog-status-badge" class="badge badge-neutral">尚未選擇</span>
                        </div>

                        <dl class="meta-list">
                          <div class="meta-row">
                            <dt>生效版本</dt>
                            <dd class="mono" id="msglog-applied-version-val">尚無版本</dd>
                          </div>
                          <div class="meta-row">
                            <dt>編輯紀錄頻道</dt>
                            <dd id="msglog-applied-edit-val">尚未設定</dd>
                          </div>
                          <div class="meta-row">
                            <dt>刪除紀錄頻道</dt>
                            <dd id="msglog-applied-delete-val">尚未設定</dd>
                          </div>
                          <div class="meta-row">
                            <dt>排除頻道數</dt>
                            <dd class="mono" id="msglog-applied-ignored-count-val">0</dd>
                          </div>
                          <div class="meta-row">
                            <dt>最新同步</dt>
                            <dd class="mono small" id="msglog-version-label">尚無版本資訊</dd>
                          </div>
                        </dl>

                        <div class="side-preview-label">生效排除清單</div>
                        <div class="summary-box">
                          <span id="msglog-applied-ignored-text">尚未設定</span>
                        </div>

                        <p class="side-next-step muted small" id="msglog-next-step">請先從頂部選取要管理的 Discord 伺服器。</p>
                      </aside>
                    </div>
                  </div>
            """);

        sb.AppendLine($"""
                  <div id="server-tab-ticket-center" class="erp-view{ticketCenterHidden}" aria-labelledby="nav-server-ticket-center">
            """);

        sb.AppendLine("""
                    <div id="ticket-alert" class="alert hidden" role="status" aria-live="polite"></div>
                    <div id="ticket-failure-box" class="alert alert-error hidden" role="alert"></div>
                    <div id="ticket-bot-perm-box" class="alert alert-warn hidden" role="alert"></div>

                    <section class="erp-card erp-card-table" aria-label="工單佇列">
                      <div class="table-card-header">
                        <div>
                          <h2>工單佇列</h2>
                          <span class="muted small">僅顯示處理進度與操作中繼資料，完整對話保留於 Discord 私人工單頻道</span>
                        </div>
                        <div class="actions-inline">
                          <div class="ticket-kpi-pills">
                            <span class="badge badge-warn" id="ticket-count-active">未結案 0</span>
                            <span class="badge badge-neutral" id="ticket-count-open">待接單 0</span>
                            <span class="badge badge-ok" id="ticket-count-claimed">處理中 0</span>
                            <span class="badge badge-readonly" id="ticket-count-closed">已結案 0</span>
                          </div>
                          <button type="button" class="btn btn-secondary btn-sm" id="reload-ticket-btn" disabled>重新讀取</button>
                        </div>
                      </div>
                      <div class="ticket-filter-bar">
                        <div class="ticket-filter-item">
                          <label class="field-label small" for="ticket-filter-status">狀態篩選</label>
                          <select id="ticket-filter-status" class="input" disabled>
                            <option value="active" selected>未結案（預設）</option>
                            <option value="open">待接單</option>
                            <option value="claimed">處理中</option>
                            <option value="failed">需重試／異常</option>
                            <option value="closed">已結案</option>
                            <option value="all">全部狀態</option>
                          </select>
                        </div>
                        <div class="ticket-filter-item">
                          <label class="field-label small" for="ticket-filter-category">工單分類篩選</label>
                          <select id="ticket-filter-category" class="input" disabled>
                            <option value="">全部分類</option>
                          </select>
                        </div>
                      </div>
                      <div class="table-wrap">
                        <table class="erp-table">
                          <thead>
                            <tr>
                              <th scope="col">工單編號</th>
                              <th scope="col">分類</th>
                              <th scope="col">狀態</th>
                              <th scope="col">建立時間</th>
                              <th scope="col">負責人</th>
                              <th scope="col">Discord 頻道</th>
                            </tr>
                          </thead>
                          <tbody id="ticket-queue-tbody">
                            <tr><td colspan="6" class="muted">請先選擇伺服器以載入工單佇列。</td></tr>
                          </tbody>
                        </table>
                      </div>
                    </section>

                    <div class="welcome-split-grid section-stack-gap">
                      <section class="erp-card welcome-main-card">
                        <div class="card-tint-header">
                          <h2>面板設定</h2>
                          <p class="muted small section-sub">設定儲存與 Discord 發布分開：先儲存設定，確認無誤後點擊「發布／更新面板」同步至 Discord。工單分類與 Discord 頻道分類為不同欄位。</p>
                        </div>

                        <form id="ticket-settings-form" class="card-body-padded">
                          <div class="form-group">
                            <label class="field-label" for="ticket-locale-select">公開面板與共用訊息語系</label>
                            <select id="ticket-locale-select" class="input" disabled>
                              <option value="zh-TW">繁體中文（預設）</option>
                              <option value="en-US">English</option>
                              <option value="ja">日本語</option>
                            </select>
                            <div class="field-hint muted small">影響公開開單面板、工單卡片按鈕與頻道共用通知；個人表單與回覆依操作者 Discord 語言自動切換。</div>
                          </div>

                          <div class="form-group">
                            <div class="field-label-row">
                              <label class="field-label" for="ticket-title-input">面板標題（選填）</label>
                              <span class="muted small mono" id="ticket-title-count">0 / 120</span>
                            </div>
                            <input type="text" id="ticket-title-input" class="input" maxlength="120" placeholder="留空將使用所選語系的預設標題（例：客服工單中心）" disabled />
                          </div>

                          <div class="form-group">
                            <div class="field-label-row">
                              <label class="field-label" for="ticket-desc-input">面板說明（選填）</label>
                              <span class="muted small mono" id="ticket-desc-count">0 / 2000</span>
                            </div>
                            <textarea id="ticket-desc-input" class="input" rows="3" maxlength="2000" placeholder="留空將使用所選語系的預設說明文字" disabled></textarea>
                          </div>

                          <div class="form-group">
                            <label class="field-label" for="ticket-panel-channel-select">面板發布文字頻道</label>
                            <select id="ticket-panel-channel-select" class="input" disabled></select>
                            <div class="field-hint muted small">僅列出 Bot 具備檢視與發送訊息權限的文字頻道；同頻道重發會原地更新原面板，更換頻道或原訊息被刪除重發後舊面板自動失效。</div>
                          </div>

                          <div class="grid-two">
                            <div class="form-group">
                              <label class="field-label" for="ticket-open-category-select">工單建立 Discord 頻道分類</label>
                              <select id="ticket-open-category-select" class="input" disabled></select>
                              <div class="field-hint muted small">新開立的私人工單文字頻道（如 <code>ticket-0001</code>）將建立於此 Discord 分類下。</div>
                            </div>
                            <div class="form-group">
                              <label class="field-label" for="ticket-archive-category-select">結案封存 Discord 頻道分類</label>
                              <select id="ticket-archive-category-select" class="input" disabled></select>
                              <div class="field-hint muted small">結案時將頻道移至此封存分類並移除申請者存取（可依伺服器政策定期人工清理）。</div>
                            </div>
                          </div>

                          <div class="form-group">
                            <div class="field-label-row">
                              <span class="field-label" id="ticket-roles-label">客服身分組（授權在 Discord 接單與結案）</span>
                              <div class="actions-inline">
                                <span class="muted small mono" id="ticket-roles-count">已選 0 個身分組</span>
                                <button type="button" class="btn btn-secondary btn-sm" id="ticket-clear-roles-btn" disabled>清除全部</button>
                              </div>
                            </div>
                            <div id="ticket-roles-list" class="exclude-checklist" role="group" aria-labelledby="ticket-roles-label">
                              <div class="muted small">請先選擇伺服器以載入身分組清單。</div>
                            </div>
                            <div class="field-hint muted small">獲選身分組可在 Discord 檢視私人工單、接單與結案；僅具備客服身分組不會因此取得 Portal 管理後台權限。</div>
                          </div>

                          <div class="form-group">
                            <div class="field-label-row">
                              <span class="field-label">工單分類（成員開單選擇的問題類型）</span>
                              <button type="button" class="btn btn-secondary btn-sm" id="ticket-add-cat-btn" disabled>+ 新增工單分類</button>
                            </div>
                            <div id="ticket-categories-editor" class="ticket-cat-list">
                              <div class="muted small">請先選擇伺服器以設定工單分類。</div>
                            </div>
                            <div class="field-hint muted small">可自訂分類名稱、說明、啟停與順序；停用分類僅停止新開該類工單，既有處理中工單不受影響。</div>
                          </div>

                          <div class="actions form-actions-bar">
                            <button type="submit" class="btn btn-primary" id="save-ticket-settings-btn" disabled>儲存面板設定</button>
                            <button type="button" class="btn btn-discord" id="publish-ticket-panel-btn" disabled>發布／更新面板</button>
                            <button type="button" class="btn btn-secondary" id="reload-ticket-form-btn" disabled>重新讀取</button>
                          </div>
                        </form>
                      </section>

                      <aside id="ticket-publish-summary" class="erp-card welcome-side-card" aria-label="面板發布狀態摘要">
                        <div class="erp-section-header side-card-header">
                          <h2>面板發布狀態</h2>
                          <span id="ticket-publish-badge" class="badge badge-neutral">尚未選擇</span>
                        </div>

                        <dl class="meta-list">
                          <div class="meta-row">
                            <dt>設定版本</dt>
                            <dd class="mono" id="ticket-settings-ver-val">尚無版本</dd>
                          </div>
                          <div class="meta-row">
                            <dt>發布版本</dt>
                            <dd class="mono" id="ticket-publish-ver-val">尚未發布</dd>
                          </div>
                          <div class="meta-row">
                            <dt>目標面板頻道</dt>
                            <dd id="ticket-panel-ch-val">尚未設定</dd>
                          </div>
                          <div class="meta-row">
                            <dt>線上有效面板</dt>
                            <dd id="ticket-published-link-val">尚未發布</dd>
                          </div>
                          <div class="meta-row">
                            <dt>最後更新</dt>
                            <dd class="mono small" id="ticket-updated-at-val">尚無紀錄</dd>
                          </div>
                        </dl>

                        <p class="side-next-step muted small" id="ticket-publish-next-step">請先從頂部選取要管理的 Discord 伺服器。</p>
                        <div class="actions hidden" id="ticket-retry-wrap">
                          <button type="button" class="btn btn-primary btn-sm" id="retry-ticket-publish-btn">重新嘗試發布</button>
                        </div>
                      </aside>
                    </div>
                  </div>
                </section>
              </main>
            </div>

            <div id="unsaved-confirm-modal" class="modal-backdrop hidden" role="dialog" aria-modal="true" aria-labelledby="unsaved-modal-title">
              <div class="erp-card modal-card">
                <h2 id="unsaved-modal-title">尚未儲存的變更提醒</h2>
                <p id="unsaved-modal-message" class="muted">目前伺服器尚有未儲存的表單變更，切換伺服器將會捨棄這些變更。確定要切換嗎？</p>
                <div class="actions">
                  <button type="button" class="btn btn-secondary" id="cancel-switch-btn">留在此伺服器</button>
                  <button type="button" class="btn btn-danger" id="confirm-switch-btn">捨棄變更並切換</button>
                </div>
              </div>
            </div>

            <script>
            (function () {
            """);
        sb.AppendLine(ThemeScriptBody);
        sb.AppendLine("""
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
              const serverConnBanner = document.getElementById('server-conn-banner');
              const serverConnText = document.getElementById('server-conn-text');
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
              const overviewLeaveText = document.getElementById('overview-leave-text');
              const overviewLatestText = document.getElementById('overview-latest-text');
              const overviewBotBadge = document.getElementById('overview-bot-badge');
              const overviewChannelStats = document.getElementById('overview-channel-stats');
              const overviewMsglogSummary = document.getElementById('overview-msglog-summary');
              const overviewTicketSummary = document.getElementById('overview-ticket-summary');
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
              const gotoMsglogsBtn = document.getElementById('goto-msglogs-btn');
              const gotoTicketsBtn = document.getElementById('goto-tickets-btn');

              // Leave notification controls
              const leaveForm = document.getElementById('leave-form');
              const leaveEnabledTrue = document.getElementById('leave-enabled-true');
              const leaveEnabledFalse = document.getElementById('leave-enabled-false');
              const leaveFields = document.getElementById('leave-fields');
              const leaveChannelSelect = document.getElementById('leave-channel-select');
              const saveLeaveBtn = document.getElementById('save-leave-btn');
              const reloadLeaveBtn = document.getElementById('reload-leave-btn');
              const leaveAlert = document.getElementById('leave-alert');
              const leaveFailureBox = document.getElementById('leave-failure-box');
              const leaveStatusBadge = document.getElementById('leave-status-badge');
              const leaveAppliedVersionVal = document.getElementById('leave-applied-version-val');
              const leaveAppliedChannelVal = document.getElementById('leave-applied-channel-val');
              const leaveVersionLabel = document.getElementById('leave-version-label');
              const leaveAppliedSummaryText = document.getElementById('leave-applied-summary-text');
              const leaveNextStep = document.getElementById('leave-next-step');

              // Message log controls
              const msglogForm = document.getElementById('msglog-form');
              const msglogEditSelect = document.getElementById('msglog-edit-channel-select');
              const msglogDeleteSelect = document.getElementById('msglog-delete-channel-select');
              const msglogIgnoredList = document.getElementById('msglog-ignored-list');
              const msglogIgnoredCount = document.getElementById('msglog-ignored-count');
              const msglogClearIgnoredBtn = document.getElementById('msglog-clear-ignored-btn');
              const saveMsglogBtn = document.getElementById('save-msglog-btn');
              const reloadMsglogBtn = document.getElementById('reload-msglog-btn');
              const msglogAlert = document.getElementById('msglog-alert');
              const msglogFailureBox = document.getElementById('msglog-failure-box');
              const msglogStatusBadge = document.getElementById('msglog-status-badge');
              const msglogAppliedVersionVal = document.getElementById('msglog-applied-version-val');
              const msglogAppliedEditVal = document.getElementById('msglog-applied-edit-val');
              const msglogAppliedDeleteVal = document.getElementById('msglog-applied-delete-val');
              const msglogAppliedIgnoredCountVal = document.getElementById('msglog-applied-ignored-count-val');
              const msglogVersionLabel = document.getElementById('msglog-version-label');
              const msglogAppliedIgnoredText = document.getElementById('msglog-applied-ignored-text');
              const msglogNextStep = document.getElementById('msglog-next-step');

              const navOverview = document.getElementById('nav-server-overview');
              const navWelcome = document.getElementById('nav-server-welcome');
              const navMsglogs = document.getElementById('nav-server-message-logs');
              const navTickets = document.getElementById('nav-server-ticket-center');
              const tabOverview = document.getElementById('server-tab-overview');
              const tabWelcome = document.getElementById('server-tab-welcome');
              const tabMsglogs = document.getElementById('server-tab-message-logs');
              const tabTickets = document.getElementById('server-tab-ticket-center');

              // Ticket center controls
              const ticketForm = document.getElementById('ticket-settings-form');
              const ticketAlert = document.getElementById('ticket-alert');
              const ticketFailureBox = document.getElementById('ticket-failure-box');
              const ticketBotPermBox = document.getElementById('ticket-bot-perm-box');
              const ticketFilterStatus = document.getElementById('ticket-filter-status');
              const ticketFilterCategory = document.getElementById('ticket-filter-category');
              const ticketQueueTbody = document.getElementById('ticket-queue-tbody');
              const ticketCountActive = document.getElementById('ticket-count-active');
              const ticketCountOpen = document.getElementById('ticket-count-open');
              const ticketCountClaimed = document.getElementById('ticket-count-claimed');
              const ticketCountClosed = document.getElementById('ticket-count-closed');
              const reloadTicketBtn = document.getElementById('reload-ticket-btn');
              const reloadTicketFormBtn = document.getElementById('reload-ticket-form-btn');
              const ticketLocaleSelect = document.getElementById('ticket-locale-select');
              const ticketTitleInput = document.getElementById('ticket-title-input');
              const ticketTitleCount = document.getElementById('ticket-title-count');
              const ticketDescInput = document.getElementById('ticket-desc-input');
              const ticketDescCount = document.getElementById('ticket-desc-count');
              const ticketPanelChannelSelect = document.getElementById('ticket-panel-channel-select');
              const ticketOpenCategorySelect = document.getElementById('ticket-open-category-select');
              const ticketArchiveCategorySelect = document.getElementById('ticket-archive-category-select');
              const ticketRolesList = document.getElementById('ticket-roles-list');
              const ticketRolesCount = document.getElementById('ticket-roles-count');
              const ticketClearRolesBtn = document.getElementById('ticket-clear-roles-btn');
              const ticketCategoriesEditor = document.getElementById('ticket-categories-editor');
              const ticketAddCatBtn = document.getElementById('ticket-add-cat-btn');
              const saveTicketSettingsBtn = document.getElementById('save-ticket-settings-btn');
              const publishTicketPanelBtn = document.getElementById('publish-ticket-panel-btn');
              const retryTicketPublishBtn = document.getElementById('retry-ticket-publish-btn');
              const ticketRetryWrap = document.getElementById('ticket-retry-wrap');
              const ticketPublishBadge = document.getElementById('ticket-publish-badge');
              const ticketSettingsVerVal = document.getElementById('ticket-settings-ver-val');
              const ticketPublishVerVal = document.getElementById('ticket-publish-ver-val');
              const ticketPanelChVal = document.getElementById('ticket-panel-ch-val');
              const ticketPublishedLinkVal = document.getElementById('ticket-published-link-val');
              const ticketUpdatedAtVal = document.getElementById('ticket-updated-at-val');
              const ticketPublishNextStep = document.getElementById('ticket-publish-next-step');

              const unsavedModal = document.getElementById('unsaved-confirm-modal');
              const cancelSwitchBtn = document.getElementById('cancel-switch-btn');
              const confirmSwitchBtn = document.getElementById('confirm-switch-btn');

              let activeTab = document.getElementById('main-content')?.getAttribute('data-initial-tab') || 'overview';
              let currentGuildId = '';
              let loadedGuildId = '';
              let loadedMsglogGuildId = '';
              let loadedTicketGuildId = '';
              let selectionVersion = 0;
              let latestRequestSeq = 0;
              let latestMsglogReqSeq = 0;
              let latestTicketReqSeq = 0;
              let isLoadingForm = false;
              let isLoadingMsglog = false;
              let isLoadingTicket = false;
              let isSaving = false;
              let isSavingLeave = false;
              let isSavingMsglog = false;
              let isSavingTicketSettings = false;
              let isPublishingTicketPanel = false;
              let activeFetchController = null;
              let activeMsglogController = null;
              let activeTicketController = null;
              let pollTimer = null;
              let msglogPollTimer = null;
              let ticketPollTimer = null;
              let baselineState = null;
              let leaveBaselineState = null;
              let msglogBaselineState = null;
              let ticketBaselineState = null;
              let ticketSettingsConfigured = false;
              let ticketDraftCategories = [];
              let ticketCatIdSeed = 1;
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

              function setServerBanner(kind, message) {
                if (serverConnText) serverConnText.textContent = message;
                if (serverConnBanner) {
                  serverConnBanner.className = kind === 'err'
                    ? 'conn-banner conn-banner-err'
                    : (kind === 'neutral' ? 'conn-banner conn-banner-neutral' : 'conn-banner conn-banner-sky');
                }
              }

              function getCheckedIgnoredChannelIds() {
                if (!msglogIgnoredList || !Array.isArray(msglogIgnoredList.children)) {
                  if (msglogIgnoredList && typeof msglogIgnoredList.querySelectorAll === 'function') {
                    const boxes = msglogIgnoredList.querySelectorAll('input[type="checkbox"]');
                    const ids = [];
                    for (const b of boxes) {
                      if (b && b.checked && b.value) ids.push(String(b.value));
                    }
                    return ids.sort();
                  }
                  return [];
                }
                const ids = [];
                for (const row of msglogIgnoredList.children) {
                  const cb = row && row._checkbox ? row._checkbox : (row && typeof row.querySelector === 'function' ? row.querySelector('input[type="checkbox"]') : null);
                  if (cb && cb.checked && cb.value) ids.push(String(cb.value));
                }
                return ids.sort();
              }

              function computeWelcomeDirty() {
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

              function computeLeaveDirty() {
                if (!leaveForm || !leaveBaselineState || !currentGuildId || loadedGuildId !== currentGuildId || isLoadingForm) {
                  return false;
                }
                const curEnabled = Boolean(leaveEnabledTrue && leaveEnabledTrue.checked);
                const curCh = String((leaveChannelSelect && leaveChannelSelect.value) || '');
                return curEnabled !== leaveBaselineState.enabled || curCh !== leaveBaselineState.channelId;
              }

              function computeMsglogDirty() {
                if (!msglogForm || !msglogBaselineState || !currentGuildId || loadedMsglogGuildId !== currentGuildId || isLoadingMsglog) {
                  return false;
                }
                const curEdit = String((msglogEditSelect && msglogEditSelect.value) || '');
                const curDel = String((msglogDeleteSelect && msglogDeleteSelect.value) || '');
                const curIgnored = getCheckedIgnoredChannelIds().join(',');
                return (
                  curEdit !== msglogBaselineState.editChannelId ||
                  curDel !== msglogBaselineState.deleteChannelId ||
                  curIgnored !== msglogBaselineState.ignoredKey
                );
              }

              function getCheckedSupportRoleIds() {
                if (!ticketRolesList) return [];
                if (Array.isArray(ticketRolesList.children)) {
                  const ids = [];
                  for (const row of ticketRolesList.children) {
                    const cb = row && row._checkbox ? row._checkbox : (row && typeof row.querySelector === 'function' ? row.querySelector('input[type="checkbox"]') : null);
                    if (cb && cb.checked && cb.value) ids.push(String(cb.value));
                  }
                  if (ids.length > 0 || typeof ticketRolesList.querySelectorAll !== 'function') {
                    return ids.sort();
                  }
                }
                if (typeof ticketRolesList.querySelectorAll === 'function') {
                  const ids = [];
                  for (const b of ticketRolesList.querySelectorAll('input[type="checkbox"]')) {
                    if (b && b.checked && b.value) ids.push(String(b.value));
                  }
                  return ids.sort();
                }
                return [];
              }

              function serializeTicketDraftState() {
                const catsNorm = (Array.isArray(ticketDraftCategories) ? ticketDraftCategories : []).map((c, idx) => ({
                  categoryId: String(c.categoryId || ''),
                  name: String(c.name || '').trim(),
                  description: String(c.description || '').trim(),
                  enabled: Boolean(c.enabled),
                  sortOrder: idx + 1
                }));
                return JSON.stringify({
                  panelLocale: String((ticketLocaleSelect && ticketLocaleSelect.value) || 'zh-TW'),
                  panelTitle: String((ticketTitleInput && ticketTitleInput.value) || '').trim(),
                  panelDescription: String((ticketDescInput && ticketDescInput.value) || '').trim(),
                  panelChannelId: String((ticketPanelChannelSelect && ticketPanelChannelSelect.value) || ''),
                  openCategoryId: String((ticketOpenCategorySelect && ticketOpenCategorySelect.value) || ''),
                  archiveCategoryId: String((ticketArchiveCategorySelect && ticketArchiveCategorySelect.value) || ''),
                  supportRoleIds: getCheckedSupportRoleIds(),
                  categories: catsNorm
                });
              }

              function computeTicketDirty() {
                if (!ticketForm || !ticketBaselineState || !currentGuildId || loadedTicketGuildId !== currentGuildId || isLoadingTicket) {
                  return false;
                }
                return serializeTicketDraftState() !== ticketBaselineState;
              }

              function computeDirty() {
                return computeWelcomeDirty() || computeLeaveDirty() || computeMsglogDirty() || computeTicketDirty();
              }

              function updateDirtyIndicator() {
                const dirty = computeDirty();
                if (unsavedIndicator) {
                  unsavedIndicator.classList.toggle('hidden', !dirty);
                }
                if (msgCharCount) {
                  msgCharCount.textContent = `${String(messageInput.value || '').length} / 2000`;
                }
                if (ticketTitleCount && ticketTitleInput) {
                  ticketTitleCount.textContent = `${String(ticketTitleInput.value || '').length} / 120`;
                }
                if (ticketDescCount && ticketDescInput) {
                  ticketDescCount.textContent = `${String(ticketDescInput.value || '').length} / 2000`;
                }
                if (msglogIgnoredCount) {
                  const checkedIds = getCheckedIgnoredChannelIds();
                  msglogIgnoredCount.textContent = `已選 ${checkedIds.length} 個頻道`;
                  if (msglogClearIgnoredBtn) {
                    const readyMsg = Boolean(currentGuildId) && loadedMsglogGuildId === currentGuildId && !isLoadingMsglog && !isSavingMsglog;
                    msglogClearIgnoredBtn.disabled = !readyMsg || checkedIds.length === 0;
                  }
                }
                if (ticketRolesCount) {
                  const roleIds = getCheckedSupportRoleIds();
                  ticketRolesCount.textContent = `已選 ${roleIds.length} 個身分組`;
                  if (ticketClearRolesBtn) {
                    const readyTkt = Boolean(currentGuildId) && loadedTicketGuildId === currentGuildId && !isLoadingTicket && !isSavingTicketSettings && !isPublishingTicketPanel;
                    ticketClearRolesBtn.disabled = !readyTkt || roleIds.length === 0;
                  }
                }
                if (publishTicketPanelBtn) {
                  const readyTkt = Boolean(currentGuildId) && loadedTicketGuildId === currentGuildId && !isLoadingTicket && !isSavingTicketSettings && !isPublishingTicketPanel;
                  publishTicketPanelBtn.disabled = !readyTkt || !ticketSettingsConfigured || computeTicketDirty();
                }
              }

              function stopPolling() {
                if (pollTimer) {
                  clearInterval(pollTimer);
                  pollTimer = null;
                }
              }

              function stopMsglogPolling() {
                if (msglogPollTimer) {
                  clearInterval(msglogPollTimer);
                  msglogPollTimer = null;
                }
              }

              function stopTicketPolling() {
                if (ticketPollTimer) {
                  clearInterval(ticketPollTimer);
                  ticketPollTimer = null;
                }
              }

              function cancelInFlightFetch() {
                if (activeFetchController) {
                  try { activeFetchController.abort(); } catch (_) {}
                  activeFetchController = null;
                }
              }

              function cancelInFlightMsglogFetch() {
                if (activeMsglogController) {
                  try { activeMsglogController.abort(); } catch (_) {}
                  activeMsglogController = null;
                }
              }

              function cancelInFlightTicketFetch() {
                if (activeTicketController) {
                  try { activeTicketController.abort(); } catch (_) {}
                  activeTicketController = null;
                }
              }

              function showBoxAlert(el, kind, msg) {
                if (!el) return;
                if (!msg) {
                  el.className = el.id === 'leave-alert' ? 'alert hidden section-stack-gap' : 'alert hidden';
                  el.textContent = '';
                  return;
                }
                const extra = el.id === 'leave-alert' ? ' section-stack-gap' : '';
                el.className = 'alert ' + (kind === 'error' ? 'alert-error' : 'alert-ok') + extra;
                el.textContent = msg;
              }

              function showAlert(kind, msg) {
                showBoxAlert(uiAlert, kind, msg);
              }

              function switchServerTab(tabKey) {
                activeTab = tabKey === 'welcome'
                  ? 'welcome'
                  : (tabKey === 'message-logs'
                    ? 'message-logs'
                    : (tabKey === 'ticket-center' ? 'ticket-center' : 'overview'));
                const isOverview = activeTab === 'overview';
                const isWelcome = activeTab === 'welcome';
                const isMsglogs = activeTab === 'message-logs';
                const isTickets = activeTab === 'ticket-center';
                if (tabOverview) tabOverview.classList.toggle('hidden', !isOverview);
                if (tabWelcome) tabWelcome.classList.toggle('hidden', !isWelcome);
                if (tabMsglogs) tabMsglogs.classList.toggle('hidden', !isMsglogs);
                if (tabTickets) tabTickets.classList.toggle('hidden', !isTickets);
                if (navOverview) {
                  navOverview.classList.toggle('active', isOverview);
                  if (isOverview) navOverview.setAttribute('aria-current', 'page');
                  else navOverview.removeAttribute('aria-current');
                }
                if (navWelcome) {
                  navWelcome.classList.toggle('active', isWelcome);
                  if (isWelcome) navWelcome.setAttribute('aria-current', 'page');
                  else navWelcome.removeAttribute('aria-current');
                }
                if (navMsglogs) {
                  navMsglogs.classList.toggle('active', isMsglogs);
                  if (isMsglogs) navMsglogs.setAttribute('aria-current', 'page');
                  else navMsglogs.removeAttribute('aria-current');
                }
                if (navTickets) {
                  navTickets.classList.toggle('active', isTickets);
                  if (isTickets) navTickets.setAttribute('aria-current', 'page');
                  else navTickets.removeAttribute('aria-current');
                }
                if (serverBreadcrumbCurrent) {
                  serverBreadcrumbCurrent.textContent = isOverview
                    ? '伺服器總覽'
                    : (isWelcome ? '歡迎與離開' : (isTickets ? '工單中心' : '訊息紀錄'));
                }
                if (typeof globalThis.history?.replaceState === 'function') {
                  try {
                    globalThis.history.replaceState(null, '', `/?mode=server&tab=${activeTab}`);
                  } catch (_) {}
                }
                setSidebarOpen(false);
                if (isMsglogs && currentGuildId && msglogForm && loadedMsglogGuildId !== currentGuildId && !isLoadingMsglog) {
                  loadGuildMessageLogs(currentGuildId, true);
                }
                if (isTickets && currentGuildId && ticketForm && loadedTicketGuildId !== currentGuildId && !isLoadingTicket) {
                  loadGuildTickets(currentGuildId, true, false);
                }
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
              if (navMsglogs) {
                navMsglogs.addEventListener('click', (ev) => {
                  ev.preventDefault();
                  switchServerTab('message-logs');
                });
              }
              if (navTickets) {
                navTickets.addEventListener('click', (ev) => {
                  ev.preventDefault();
                  switchServerTab('ticket-center');
                });
              }
              if (gotoWelcomeBtn) {
                gotoWelcomeBtn.addEventListener('click', () => switchServerTab('welcome'));
              }
              if (gotoMsglogsBtn) {
                gotoMsglogsBtn.addEventListener('click', () => switchServerTab('message-logs'));
              }
              if (gotoTicketsBtn) {
                gotoTicketsBtn.addEventListener('click', () => switchServerTab('ticket-center'));
              }

              function updateControlsState() {
                const readyForEdit = Boolean(currentGuildId) && loadedGuildId === currentGuildId && !isLoadingForm && !isSaving;
                saveBtn.disabled = !readyForEdit;
                reloadBtn.disabled = !currentGuildId || isLoadingForm || isSaving || isSavingLeave;
                if (overviewReloadBtn) {
                  overviewReloadBtn.disabled = !currentGuildId || isLoadingForm || isSaving || isSavingLeave || isLoadingMsglog || isSavingMsglog || isLoadingTicket || isSavingTicketSettings || isPublishingTicketPanel;
                }
                enabledTrue.disabled = !readyForEdit;
                enabledFalse.disabled = !readyForEdit;
                messageInput.disabled = !readyForEdit;
                const enabled = enabledTrue.checked;
                welcomeFields.style.opacity = enabled ? '1' : '0.55';
                channelSelect.disabled = !readyForEdit || !enabled;

                if (leaveForm) {
                  const readyLeave = Boolean(currentGuildId) && loadedGuildId === currentGuildId && !isLoadingForm && !isSavingLeave;
                  if (saveLeaveBtn) saveLeaveBtn.disabled = !readyLeave;
                  if (reloadLeaveBtn) reloadLeaveBtn.disabled = !currentGuildId || isLoadingForm || isSaving || isSavingLeave;
                  if (leaveEnabledTrue) leaveEnabledTrue.disabled = !readyLeave;
                  if (leaveEnabledFalse) leaveEnabledFalse.disabled = !readyLeave;
                  const leaveOn = Boolean(leaveEnabledTrue && leaveEnabledTrue.checked);
                  if (leaveFields) leaveFields.style.opacity = leaveOn ? '1' : '0.55';
                  if (leaveChannelSelect) leaveChannelSelect.disabled = !readyLeave || !leaveOn;
                }

                if (msglogForm) {
                  const readyMsg = Boolean(currentGuildId) && loadedMsglogGuildId === currentGuildId && !isLoadingMsglog && !isSavingMsglog;
                  if (saveMsglogBtn) saveMsglogBtn.disabled = !readyMsg;
                  if (reloadMsglogBtn) reloadMsglogBtn.disabled = !currentGuildId || isLoadingMsglog || isSavingMsglog;
                  if (msglogEditSelect) msglogEditSelect.disabled = !readyMsg;
                  if (msglogDeleteSelect) msglogDeleteSelect.disabled = !readyMsg;
                  if (msglogIgnoredList && Array.isArray(msglogIgnoredList.children)) {
                    for (const row of msglogIgnoredList.children) {
                      const cb = row && row._checkbox ? row._checkbox : (row && typeof row.querySelector === 'function' ? row.querySelector('input[type="checkbox"]') : null);
                      if (cb) cb.disabled = !readyMsg;
                    }
                  } else if (msglogIgnoredList && typeof msglogIgnoredList.querySelectorAll === 'function') {
                    for (const cb of msglogIgnoredList.querySelectorAll('input[type="checkbox"]')) {
                      cb.disabled = !readyMsg;
                    }
                  }
                }

                if (ticketForm) {
                  const readyTkt = Boolean(currentGuildId) && loadedTicketGuildId === currentGuildId && !isLoadingTicket && !isSavingTicketSettings && !isPublishingTicketPanel;
                  if (saveTicketSettingsBtn) saveTicketSettingsBtn.disabled = !readyTkt;
                  if (publishTicketPanelBtn) publishTicketPanelBtn.disabled = !readyTkt || !ticketSettingsConfigured || computeTicketDirty();
                  if (retryTicketPublishBtn) retryTicketPublishBtn.disabled = !readyTkt || !ticketSettingsConfigured || computeTicketDirty();
                  const canReloadTkt = Boolean(currentGuildId) && !isLoadingTicket && !isSavingTicketSettings && !isPublishingTicketPanel;
                  if (reloadTicketBtn) reloadTicketBtn.disabled = !canReloadTkt;
                  if (reloadTicketFormBtn) reloadTicketFormBtn.disabled = !canReloadTkt;
                  if (ticketFilterStatus) ticketFilterStatus.disabled = !canReloadTkt || loadedTicketGuildId !== currentGuildId;
                  if (ticketFilterCategory) ticketFilterCategory.disabled = !canReloadTkt || loadedTicketGuildId !== currentGuildId;
                  if (ticketLocaleSelect) ticketLocaleSelect.disabled = !readyTkt;
                  if (ticketTitleInput) ticketTitleInput.disabled = !readyTkt;
                  if (ticketDescInput) ticketDescInput.disabled = !readyTkt;
                  if (ticketPanelChannelSelect) ticketPanelChannelSelect.disabled = !readyTkt;
                  if (ticketOpenCategorySelect) ticketOpenCategorySelect.disabled = !readyTkt;
                  if (ticketArchiveCategorySelect) ticketArchiveCategorySelect.disabled = !readyTkt;
                  if (ticketAddCatBtn) ticketAddCatBtn.disabled = !readyTkt || ticketDraftCategories.length >= 25;
                  if (ticketRolesList && Array.isArray(ticketRolesList.children)) {
                    for (const row of ticketRolesList.children) {
                      const cb = row && row._checkbox ? row._checkbox : (row && typeof row.querySelector === 'function' ? row.querySelector('input[type="checkbox"]') : null);
                      if (cb) cb.disabled = !readyTkt;
                    }
                  } else if (ticketRolesList && typeof ticketRolesList.querySelectorAll === 'function') {
                    for (const cb of ticketRolesList.querySelectorAll('input[type="checkbox"]')) {
                      cb.disabled = !readyTkt;
                    }
                  }
                  if (ticketCategoriesEditor && Array.isArray(ticketCategoriesEditor.children)) {
                    for (const card of ticketCategoriesEditor.children) {
                      if (card && Array.isArray(card._controls)) {
                        for (const ctrl of card._controls) {
                          if (ctrl) ctrl.disabled = !readyTkt || Boolean(ctrl._forceDisabled);
                        }
                      }
                    }
                  }
                  if (ticketCategoriesEditor && typeof ticketCategoriesEditor.querySelectorAll === 'function') {
                    for (const ctrl of ticketCategoriesEditor.querySelectorAll('input, button')) {
                      ctrl.disabled = !readyTkt || Boolean(ctrl._forceDisabled);
                    }
                  }
                }

                updateDirtyIndicator();
              }

              enabledTrue.addEventListener('change', updateControlsState);
              enabledFalse.addEventListener('change', updateControlsState);
              channelSelect.addEventListener('change', updateDirtyIndicator);
              messageInput.addEventListener('input', updateDirtyIndicator);
              if (leaveEnabledTrue) leaveEnabledTrue.addEventListener('change', updateControlsState);
              if (leaveEnabledFalse) leaveEnabledFalse.addEventListener('change', updateControlsState);
              if (leaveChannelSelect) leaveChannelSelect.addEventListener('change', updateDirtyIndicator);
              if (msglogEditSelect) msglogEditSelect.addEventListener('change', updateDirtyIndicator);
              if (msglogDeleteSelect) msglogDeleteSelect.addEventListener('change', updateDirtyIndicator);
              if (msglogClearIgnoredBtn) {
                msglogClearIgnoredBtn.addEventListener('click', () => {
                  if (!msglogIgnoredList) return;
                  if (Array.isArray(msglogIgnoredList.children)) {
                    for (const row of msglogIgnoredList.children) {
                      const cb = row && row._checkbox ? row._checkbox : (row && typeof row.querySelector === 'function' ? row.querySelector('input[type="checkbox"]') : null);
                      if (cb) cb.checked = false;
                    }
                  }
                  if (typeof msglogIgnoredList.querySelectorAll === 'function') {
                    for (const cb of msglogIgnoredList.querySelectorAll('input[type="checkbox"]')) {
                      cb.checked = false;
                    }
                  }
                  updateDirtyIndicator();
                });
              }

              if (ticketLocaleSelect) ticketLocaleSelect.addEventListener('change', updateDirtyIndicator);
              if (ticketTitleInput) ticketTitleInput.addEventListener('input', updateDirtyIndicator);
              if (ticketDescInput) ticketDescInput.addEventListener('input', updateDirtyIndicator);
              if (ticketPanelChannelSelect) ticketPanelChannelSelect.addEventListener('change', updateDirtyIndicator);
              if (ticketOpenCategorySelect) ticketOpenCategorySelect.addEventListener('change', updateDirtyIndicator);
              if (ticketArchiveCategorySelect) ticketArchiveCategorySelect.addEventListener('change', updateDirtyIndicator);
              if (ticketClearRolesBtn) {
                ticketClearRolesBtn.addEventListener('click', () => {
                  if (!ticketRolesList) return;
                  if (Array.isArray(ticketRolesList.children)) {
                    for (const row of ticketRolesList.children) {
                      const cb = row && row._checkbox ? row._checkbox : (row && typeof row.querySelector === 'function' ? row.querySelector('input[type="checkbox"]') : null);
                      if (cb) cb.checked = false;
                    }
                  }
                  if (typeof ticketRolesList.querySelectorAll === 'function') {
                    for (const cb of ticketRolesList.querySelectorAll('input[type="checkbox"]')) {
                      cb.checked = false;
                    }
                  }
                  updateDirtyIndicator();
                });
              }
              if (ticketAddCatBtn) {
                ticketAddCatBtn.addEventListener('click', () => {
                  if (ticketDraftCategories.length >= 25) return;
                  let nextId = `cat_${ticketCatIdSeed++}`;
                  const used = new Set(ticketDraftCategories.map(c => c.categoryId));
                  while (used.has(nextId)) {
                    nextId = `cat_${ticketCatIdSeed++}`;
                  }
                  ticketDraftCategories.push({
                    categoryId: nextId,
                    name: '',
                    description: '',
                    enabled: true,
                    sortOrder: ticketDraftCategories.length + 1
                  });
                  renderTicketCategoriesEditor();
                  updateControlsState();
                });
              }
              if (ticketFilterStatus) {
                ticketFilterStatus.addEventListener('change', () => {
                  if (currentGuildId && loadedTicketGuildId === currentGuildId && !isLoadingTicket) {
                    loadGuildTickets(currentGuildId, false, true);
                  }
                });
              }
              if (ticketFilterCategory) {
                ticketFilterCategory.addEventListener('change', () => {
                  if (currentGuildId && loadedTicketGuildId === currentGuildId && !isLoadingTicket) {
                    loadGuildTickets(currentGuildId, false, true);
                  }
                });
              }

              function setGuildSummaryHeader(guildId, guildName) {
                if (!guildId) {
                  if (topbarActiveGuild) topbarActiveGuild.textContent = '未選擇';
                  if (sidebarGuildIndicator) sidebarGuildIndicator.textContent = '尚未選擇伺服器';
                  if (summaryGuildName) summaryGuildName.textContent = '尚未選擇伺服器';
                  if (summaryGuildId) summaryGuildId.textContent = '未選擇伺服器';
                  return;
                }
                const displayName = guildName || getSelectedGuildName(guildId) || guildId;
                if (topbarActiveGuild) topbarActiveGuild.textContent = displayName;
                if (sidebarGuildIndicator) sidebarGuildIndicator.textContent = `${displayName} (${guildId})`;
                if (summaryGuildName) summaryGuildName.textContent = displayName;
                if (summaryGuildId) summaryGuildId.textContent = `伺服器 ID：${guildId}`;
              }

              function populateSendableChannelSelect(selectEl, channels, emptyText, placeholderText) {
                if (!selectEl) return;
                selectEl.innerHTML = '';
                const list = Array.isArray(channels) ? channels : [];
                if (list.length === 0) {
                  const opt = document.createElement('option');
                  opt.value = '';
                  opt.textContent = emptyText;
                  selectEl.appendChild(opt);
                } else {
                  const placeholder = document.createElement('option');
                  placeholder.value = '';
                  placeholder.textContent = placeholderText;
                  selectEl.appendChild(placeholder);
                  for (const ch of list) {
                    const opt = document.createElement('option');
                    opt.value = ch.id;
                    opt.textContent = `#${ch.name} (${ch.id})`;
                    selectEl.appendChild(opt);
                  }
                }
              }

              function renderLoadingState(guildId) {
                const gName = getSelectedGuildName(guildId);
                setGuildSummaryHeader(guildId, gName);
                panelTitle.textContent = gName ? `${gName} (${guildId})` : `伺服器 ${guildId}`;
                setServerBanner('neutral', '正在向後端讀取伺服器設定與頻道清單...');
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
                if (overviewLeaveText) overviewLeaveText.textContent = '離開通知：載入中...';
                if (overviewLatestText) overviewLatestText.textContent = '載入中...';
                if (overviewBotBadge) {
                  overviewBotBadge.textContent = 'Bot 讀取中';
                  overviewBotBadge.className = 'badge badge-neutral';
                }
                if (overviewChannelStats) overviewChannelStats.textContent = '頻道資訊：載入中...';
                channelSelect.innerHTML = '';
                messageInput.value = '';
                baselineState = null;

                if (leaveForm) {
                  showBoxAlert(leaveAlert, '', '');
                  if (leaveFailureBox) {
                    leaveFailureBox.className = 'alert alert-error hidden section-stack-gap';
                    leaveFailureBox.textContent = '';
                  }
                  if (leaveStatusBadge) {
                    leaveStatusBadge.textContent = '載入中';
                    leaveStatusBadge.className = 'badge badge-neutral';
                  }
                  if (leaveAppliedVersionVal) leaveAppliedVersionVal.textContent = '載入中...';
                  if (leaveAppliedChannelVal) leaveAppliedChannelVal.textContent = '載入中...';
                  if (leaveVersionLabel) leaveVersionLabel.textContent = '讀取中...';
                  if (leaveAppliedSummaryText) leaveAppliedSummaryText.textContent = '載入中...';
                  if (leaveNextStep) leaveNextStep.textContent = '正在讀取離開通知設定，載入完成前停用儲存。';
                  if (leaveChannelSelect) leaveChannelSelect.innerHTML = '';
                  leaveBaselineState = null;
                }

                if (emptyGuide) emptyGuide.classList.add('hidden');
                panel.classList.remove('hidden');
              }

              function renderMsglogLoadingState() {
                if (!msglogForm) return;
                showBoxAlert(msglogAlert, '', '');
                if (msglogFailureBox) {
                  msglogFailureBox.className = 'alert alert-error hidden';
                  msglogFailureBox.textContent = '';
                }
                if (msglogStatusBadge) {
                  msglogStatusBadge.textContent = '載入中';
                  msglogStatusBadge.className = 'badge badge-neutral';
                }
                if (msglogAppliedVersionVal) msglogAppliedVersionVal.textContent = '載入中...';
                if (msglogAppliedEditVal) msglogAppliedEditVal.textContent = '載入中...';
                if (msglogAppliedDeleteVal) msglogAppliedDeleteVal.textContent = '載入中...';
                if (msglogAppliedIgnoredCountVal) msglogAppliedIgnoredCountVal.textContent = '...';
                if (msglogVersionLabel) msglogVersionLabel.textContent = '讀取中...';
                if (msglogAppliedIgnoredText) msglogAppliedIgnoredText.textContent = '載入中...';
                if (msglogNextStep) msglogNextStep.textContent = '正在讀取訊息紀錄設定，載入完成前停用儲存。';
                if (overviewMsglogSummary) overviewMsglogSummary.textContent = '載入訊息紀錄設定中...';
                if (msglogEditSelect) msglogEditSelect.innerHTML = '';
                if (msglogDeleteSelect) msglogDeleteSelect.innerHTML = '';
                if (msglogIgnoredList) {
                  msglogIgnoredList.innerHTML = '';
                  const hint = document.createElement('div');
                  hint.className = 'muted small';
                  hint.textContent = '載入頻道清單中...';
                  msglogIgnoredList.appendChild(hint);
                }
                msglogBaselineState = null;
              }

              function renderReadFailureState(guildId, alertMessage) {
                stopPolling();
                isLoadingForm = false;
                loadedGuildId = '';
                baselineState = null;
                leaveBaselineState = null;
                const gName = getSelectedGuildName(guildId);
                setGuildSummaryHeader(guildId, gName);
                panelTitle.textContent = gName ? `${gName} (${guildId})` : `伺服器 ${guildId}`;
                setServerBanner('err', '暫時無法讀取設定，請點擊「重新讀取」重試');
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
                if (overviewLeaveText) overviewLeaveText.textContent = '離開通知：無法讀取';
                if (overviewLatestText) overviewLatestText.textContent = alertMessage || '讀取失敗';
                if (overviewBotBadge) {
                  overviewBotBadge.textContent = '無法確認';
                  overviewBotBadge.className = 'badge badge-err';
                }
                if (overviewChannelStats) overviewChannelStats.textContent = '頻道資訊：無法讀取';
                channelSelect.innerHTML = '';
                messageInput.value = '';

                if (leaveForm) {
                  if (leaveStatusBadge) {
                    leaveStatusBadge.textContent = '讀取失敗';
                    leaveStatusBadge.className = 'badge badge-err';
                  }
                  if (leaveAppliedVersionVal) leaveAppliedVersionVal.textContent = '無法確認';
                  if (leaveAppliedChannelVal) leaveAppliedChannelVal.textContent = '無法確認';
                  if (leaveVersionLabel) leaveVersionLabel.textContent = '無法確認';
                  if (leaveAppliedSummaryText) leaveAppliedSummaryText.textContent = '無法確認（讀取失敗）';
                  if (leaveNextStep) leaveNextStep.textContent = '請點擊「重新讀取」重試；讀取失敗期間不可儲存。';
                  if (leaveChannelSelect) leaveChannelSelect.innerHTML = '';
                }

                panel.classList.remove('hidden');
                updateControlsState();
                showAlert('error', alertMessage);
              }

              function renderMsglogReadFailureState(alertMessage) {
                stopMsglogPolling();
                isLoadingMsglog = false;
                loadedMsglogGuildId = '';
                msglogBaselineState = null;
                if (msglogStatusBadge) {
                  msglogStatusBadge.textContent = '讀取失敗';
                  msglogStatusBadge.className = 'badge badge-err';
                }
                if (msglogAppliedVersionVal) msglogAppliedVersionVal.textContent = '無法確認';
                if (msglogAppliedEditVal) msglogAppliedEditVal.textContent = '無法確認';
                if (msglogAppliedDeleteVal) msglogAppliedDeleteVal.textContent = '無法確認';
                if (msglogAppliedIgnoredCountVal) msglogAppliedIgnoredCountVal.textContent = '無法確認';
                if (msglogVersionLabel) msglogVersionLabel.textContent = '無法確認';
                if (msglogAppliedIgnoredText) msglogAppliedIgnoredText.textContent = '無法確認（讀取失敗）';
                if (msglogNextStep) msglogNextStep.textContent = '請點擊「重新讀取」重試；讀取失敗期間不可儲存。';
                if (overviewMsglogSummary) overviewMsglogSummary.textContent = '無法讀取訊息紀錄設定，請前往頁面重新讀取。';
                if (msglogEditSelect) msglogEditSelect.innerHTML = '';
                if (msglogDeleteSelect) msglogDeleteSelect.innerHTML = '';
                if (msglogIgnoredList) {
                  msglogIgnoredList.innerHTML = '';
                  const hint = document.createElement('div');
                  hint.className = 'muted small';
                  hint.textContent = '暫時無法讀取頻道清單，請點擊「重新讀取」重試。';
                  msglogIgnoredList.appendChild(hint);
                }
                updateControlsState();
                showBoxAlert(msglogAlert, 'error', alertMessage);
              }

              function escHtml(s) {
                const d = document.createElement('div');
                d.textContent = s ?? '';
                return d.innerHTML || String(s ?? '').replace(/[&<>"']/g, (m) => (
                  m === '&' ? '&amp;' : m === '<' ? '&lt;' : m === '>' ? '&gt;' : m === '"' ? '&quot;' : '&#39;'
                ));
              }

              function populateDiscordCategorySelect(selectEl, categories, emptyText, placeholderText) {
                if (!selectEl) return;
                selectEl.innerHTML = '';
                const list = Array.isArray(categories) ? categories : [];
                if (list.length === 0) {
                  const opt = document.createElement('option');
                  opt.value = '';
                  opt.textContent = emptyText;
                  selectEl.appendChild(opt);
                } else {
                  const placeholder = document.createElement('option');
                  placeholder.value = '';
                  placeholder.textContent = placeholderText;
                  selectEl.appendChild(placeholder);
                  for (const cat of list) {
                    const opt = document.createElement('option');
                    opt.value = cat.id;
                    const suffix = cat.canManageCategory === false ? ' [Bot 缺管理頻道權限]' : '';
                    opt.textContent = `📁 ${cat.name} (${cat.id})${suffix}`;
                    selectEl.appendChild(opt);
                  }
                }
              }

              function renderTicketCategoriesEditor() {
                if (!ticketCategoriesEditor) return;
                ticketCategoriesEditor.innerHTML = '';
                if (!Array.isArray(ticketDraftCategories) || ticketDraftCategories.length === 0) {
                  const emptyEl = document.createElement('div');
                  emptyEl.className = 'muted small';
                  emptyEl.textContent = '目前尚無工單分類，請點擊右上角「+ 新增工單分類」新增至少一個問題分類。';
                  ticketCategoriesEditor.appendChild(emptyEl);
                  return;
                }

                ticketDraftCategories.forEach((cat, idx) => {
                  const card = document.createElement('div');
                  card.className = 'ticket-cat-card';
                  const controls = [];

                  const topRow = document.createElement('div');
                  topRow.className = 'ticket-cat-row-top';

                  const orderBadge = document.createElement('span');
                  orderBadge.className = 'ver-chip mono';
                  orderBadge.textContent = `#${idx + 1}`;
                  topRow.appendChild(orderBadge);

                  const nameInput = document.createElement('input');
                  nameInput.type = 'text';
                  nameInput.className = 'input ticket-cat-name-input';
                  nameInput.maxLength = 80;
                  nameInput.placeholder = '工單分類名稱（例：客服諮詢、帳號問題）';
                  nameInput.value = cat.name || '';
                  nameInput.addEventListener('input', () => {
                    cat.name = nameInput.value;
                    updateDirtyIndicator();
                  });
                  topRow.appendChild(nameInput);
                  controls.push(nameInput);

                  const toggleLbl = document.createElement('label');
                  toggleLbl.className = 'ticket-cat-toggle';
                  const toggleCb = document.createElement('input');
                  toggleCb.type = 'checkbox';
                  toggleCb.checked = Boolean(cat.enabled);
                  toggleCb.addEventListener('change', () => {
                    cat.enabled = Boolean(toggleCb.checked);
                    updateDirtyIndicator();
                  });
                  const toggleTxt = document.createElement('span');
                  toggleTxt.textContent = '啟用開單';
                  toggleLbl.appendChild(toggleCb);
                  toggleLbl.appendChild(toggleTxt);
                  topRow.appendChild(toggleLbl);
                  controls.push(toggleCb);

                  const btnGroup = document.createElement('div');
                  btnGroup.className = 'ticket-cat-actions';

                  const upBtn = document.createElement('button');
                  upBtn.type = 'button';
                  upBtn.className = 'btn btn-secondary btn-sm';
                  upBtn.textContent = '↑';
                  upBtn.setAttribute('aria-label', '上移此分類');
                  upBtn._forceDisabled = idx === 0;
                  upBtn.disabled = idx === 0;
                  upBtn.addEventListener('click', () => {
                    if (idx <= 0) return;
                    const tmp = ticketDraftCategories[idx - 1];
                    ticketDraftCategories[idx - 1] = ticketDraftCategories[idx];
                    ticketDraftCategories[idx] = tmp;
                    renderTicketCategoriesEditor();
                    updateControlsState();
                  });
                  btnGroup.appendChild(upBtn);
                  controls.push(upBtn);

                  const downBtn = document.createElement('button');
                  downBtn.type = 'button';
                  downBtn.className = 'btn btn-secondary btn-sm';
                  downBtn.textContent = '↓';
                  downBtn.setAttribute('aria-label', '下移此分類');
                  downBtn._forceDisabled = idx === ticketDraftCategories.length - 1;
                  downBtn.disabled = idx === ticketDraftCategories.length - 1;
                  downBtn.addEventListener('click', () => {
                    if (idx >= ticketDraftCategories.length - 1) return;
                    const tmp = ticketDraftCategories[idx + 1];
                    ticketDraftCategories[idx + 1] = ticketDraftCategories[idx];
                    ticketDraftCategories[idx] = tmp;
                    renderTicketCategoriesEditor();
                    updateControlsState();
                  });
                  btnGroup.appendChild(downBtn);
                  controls.push(downBtn);

                  const delBtn = document.createElement('button');
                  delBtn.type = 'button';
                  delBtn.className = 'btn btn-secondary btn-sm';
                  delBtn.textContent = '移除';
                  delBtn._forceDisabled = ticketDraftCategories.length <= 1;
                  delBtn.disabled = ticketDraftCategories.length <= 1;
                  delBtn.addEventListener('click', () => {
                    if (ticketDraftCategories.length <= 1) return;
                    ticketDraftCategories.splice(idx, 1);
                    renderTicketCategoriesEditor();
                    updateControlsState();
                  });
                  btnGroup.appendChild(delBtn);
                  controls.push(delBtn);

                  topRow.appendChild(btnGroup);
                  card.appendChild(topRow);

                  const descInput = document.createElement('input');
                  descInput.type = 'text';
                  descInput.className = 'input ticket-cat-desc-input';
                  descInput.maxLength = 100;
                  descInput.placeholder = '分類簡短說明（選填，最多 100 字，顯示於開單面板）';
                  descInput.value = cat.description || '';
                  descInput.addEventListener('input', () => {
                    cat.description = descInput.value;
                    updateDirtyIndicator();
                  });
                  card.appendChild(descInput);
                  controls.push(descInput);

                  card._controls = controls;
                  ticketCategoriesEditor.appendChild(card);
                });
              }

              function renderTicketLoadingState() {
                if (!ticketForm) return;
                showBoxAlert(ticketAlert, '', '');
                if (ticketFailureBox) {
                  ticketFailureBox.className = 'alert alert-error hidden';
                  ticketFailureBox.textContent = '';
                }
                if (ticketBotPermBox) {
                  ticketBotPermBox.className = 'alert alert-warn hidden';
                  ticketBotPermBox.textContent = '';
                }
                if (ticketRetryWrap) ticketRetryWrap.classList.add('hidden');
                if (ticketPublishBadge) {
                  ticketPublishBadge.textContent = '載入中';
                  ticketPublishBadge.className = 'badge badge-neutral';
                }
                if (ticketSettingsVerVal) ticketSettingsVerVal.textContent = '載入中...';
                if (ticketPublishVerVal) ticketPublishVerVal.textContent = '載入中...';
                if (ticketPanelChVal) ticketPanelChVal.textContent = '載入中...';
                if (ticketPublishedLinkVal) ticketPublishedLinkVal.textContent = '載入中...';
                if (ticketUpdatedAtVal) ticketUpdatedAtVal.textContent = '讀取中...';
                if (ticketPublishNextStep) ticketPublishNextStep.textContent = '正在讀取工單中心設定與佇列，載入完成前停用儲存與發布。';
                if (overviewTicketSummary) overviewTicketSummary.textContent = '載入工單中心狀態中...';
                if (ticketCountActive) ticketCountActive.textContent = '未結案 ...';
                if (ticketCountOpen) ticketCountOpen.textContent = '待接單 ...';
                if (ticketCountClaimed) ticketCountClaimed.textContent = '處理中 ...';
                if (ticketCountClosed) ticketCountClosed.textContent = '已結案 ...';
                if (ticketQueueTbody) {
                  ticketQueueTbody.innerHTML = '<tr><td colspan="6" class="muted">載入工單佇列中...</td></tr>';
                }
                if (ticketPanelChannelSelect) ticketPanelChannelSelect.innerHTML = '';
                if (ticketOpenCategorySelect) ticketOpenCategorySelect.innerHTML = '';
                if (ticketArchiveCategorySelect) ticketArchiveCategorySelect.innerHTML = '';
                if (ticketTitleInput) ticketTitleInput.value = '';
                if (ticketDescInput) ticketDescInput.value = '';
                if (ticketRolesList) {
                  ticketRolesList.innerHTML = '';
                  const hint = document.createElement('div');
                  hint.className = 'muted small';
                  hint.textContent = '載入身分組清單中...';
                  ticketRolesList.appendChild(hint);
                }
                if (ticketCategoriesEditor) {
                  ticketCategoriesEditor.innerHTML = '';
                  const hint = document.createElement('div');
                  hint.className = 'muted small';
                  hint.textContent = '載入工單分類中...';
                  ticketCategoriesEditor.appendChild(hint);
                }
                ticketDraftCategories = [];
                ticketBaselineState = null;
                ticketSettingsConfigured = false;
              }

              function renderTicketReadFailureState(alertMessage) {
                if (!ticketForm) return;
                stopTicketPolling();
                isLoadingTicket = false;
                loadedTicketGuildId = '';
                ticketBaselineState = null;
                ticketSettingsConfigured = false;
                ticketDraftCategories = [];
                if (ticketPublishBadge) {
                  ticketPublishBadge.textContent = '讀取失敗';
                  ticketPublishBadge.className = 'badge badge-err';
                }
                if (ticketSettingsVerVal) ticketSettingsVerVal.textContent = '無法確認';
                if (ticketPublishVerVal) ticketPublishVerVal.textContent = '無法確認';
                if (ticketPanelChVal) ticketPanelChVal.textContent = '無法確認';
                if (ticketPublishedLinkVal) ticketPublishedLinkVal.textContent = '無法確認';
                if (ticketUpdatedAtVal) ticketUpdatedAtVal.textContent = '無法確認';
                if (ticketPublishNextStep) ticketPublishNextStep.textContent = '請點擊「重新讀取」重試；讀取失敗期間不可儲存或發布。';
                if (ticketRetryWrap) ticketRetryWrap.classList.add('hidden');
                if (overviewTicketSummary) overviewTicketSummary.textContent = '無法讀取工單中心資料，請前往頁面重新讀取。';
                if (ticketQueueTbody) {
                  ticketQueueTbody.innerHTML = '<tr><td colspan="6" class="failure-reason-cell">暫時無法讀取工單佇列，請點擊右上角「重新讀取」重試。</td></tr>';
                }
                if (ticketPanelChannelSelect) ticketPanelChannelSelect.innerHTML = '';
                if (ticketOpenCategorySelect) ticketOpenCategorySelect.innerHTML = '';
                if (ticketArchiveCategorySelect) ticketArchiveCategorySelect.innerHTML = '';
                if (ticketRolesList) {
                  ticketRolesList.innerHTML = '';
                  const hint = document.createElement('div');
                  hint.className = 'muted small';
                  hint.textContent = '暫時無法讀取身分組清單，請點擊「重新讀取」重試。';
                  ticketRolesList.appendChild(hint);
                }
                if (ticketCategoriesEditor) {
                  ticketCategoriesEditor.innerHTML = '';
                  const hint = document.createElement('div');
                  hint.className = 'muted small';
                  hint.textContent = '暫時無法讀取工單分類設定，請點擊「重新讀取」重試。';
                  ticketCategoriesEditor.appendChild(hint);
                }
                updateControlsState();
                showBoxAlert(ticketAlert, 'error', alertMessage);
              }

              function renderTicketCenterData(data, populateForm) {
                if (!ticketForm) return;
                const st = data.settings || {};
                const counts = data.queueCounts || {};
                const readiness = data.botReadiness || { ready: true, issues: [], fixGuidance: '' };
                ticketSettingsConfigured = Boolean(st.isConfigured);

                if (ticketCountActive) ticketCountActive.textContent = `未結案 ${Number(counts.activeCount) || 0}`;
                if (ticketCountOpen) ticketCountOpen.textContent = `待接單 ${Number(counts.openCount) || 0}`;
                if (ticketCountClaimed) ticketCountClaimed.textContent = `處理中 ${Number(counts.claimedCount) || 0}`;
                if (ticketCountClosed) ticketCountClosed.textContent = `已結案 ${Number(counts.closedCount) || 0}`;

                if (ticketBotPermBox) {
                  if (readiness.ready === false && Array.isArray(readiness.issues) && readiness.issues.length > 0) {
                    ticketBotPermBox.className = 'alert alert-warn';
                    ticketBotPermBox.textContent = `Bot 權限提醒：${readiness.issues.join(' ')} ${readiness.fixGuidance || ''}`.trim();
                  } else {
                    ticketBotPermBox.className = 'alert alert-warn hidden';
                    ticketBotPermBox.textContent = '';
                  }
                }

                const pubStatus = st.publishStatus || (st.isConfigured ? 'Unpublished' : 'Unconfigured');
                const pubText = st.publishStatusText || (st.isConfigured ? '尚未發布' : '尚未設定');
                if (ticketPublishBadge) {
                  ticketPublishBadge.textContent = pubText;
                  ticketPublishBadge.className = 'badge ' + (
                    pubStatus === 'Published' ? 'badge-ok' :
                    pubStatus === 'Pending' ? 'badge-warn' :
                    pubStatus === 'Failed' ? 'badge-err' : 'badge-neutral'
                  );
                }

                if (ticketFailureBox) {
                  if (pubStatus === 'Failed') {
                    ticketFailureBox.className = 'alert alert-error';
                    ticketFailureBox.textContent = `工單面板發布失敗（pv${st.publishVersion || '-'}）：${st.publishFailureReason || '未知錯誤'}。修正權限或欄位後可點擊「重新嘗試發布」安全重試。`;
                  } else {
                    ticketFailureBox.className = 'alert alert-error hidden';
                    ticketFailureBox.textContent = '';
                  }
                }

                if (ticketRetryWrap) {
                  ticketRetryWrap.classList.toggle('hidden', pubStatus !== 'Failed');
                }

                if (st.isConfigured) {
                  if (ticketSettingsVerVal) ticketSettingsVerVal.textContent = `v${st.settingsVersion || 1}`;
                  if (ticketPublishVerVal) {
                    ticketPublishVerVal.textContent = st.publishVersion != null ? `pv${st.publishVersion}（${pubText}）` : '尚未發布';
                  }
                  const pChDisp = st.panelChannelId
                    ? (st.panelChannelName ? `#${st.panelChannelName} (${st.panelChannelId})` : st.panelChannelId)
                    : '尚未選擇';
                  if (ticketPanelChVal) ticketPanelChVal.textContent = pChDisp;

                  if (ticketPublishedLinkVal) {
                    if (st.publishedPanelUrl) {
                      const pubChLabel = st.publishedChannelName ? `#${st.publishedChannelName}` : '前往面板';
                      ticketPublishedLinkVal.innerHTML = `<a class="ticket-ext-link" href="${escHtml(st.publishedPanelUrl)}" target="_blank" rel="noopener noreferrer">${escHtml(pubChLabel)} ↗</a>`;
                    } else if (st.publishedMessageId) {
                      ticketPublishedLinkVal.textContent = '原發布頻道已不存在（請重發）';
                    } else {
                      ticketPublishedLinkVal.textContent = '尚未發布';
                    }
                  }
                  if (ticketUpdatedAtVal) {
                    ticketUpdatedAtVal.textContent = st.publishUpdatedAtDisplay || st.updatedAtDisplay || '已儲存';
                  }
                  if (ticketPublishNextStep) {
                    ticketPublishNextStep.textContent = pubStatus === 'Pending'
                      ? '面板發布指令已排入佇列（待處理），正等待 Bot 同步發布至 Discord。'
                      : (pubStatus === 'Failed'
                        ? '上次發布未成功，請依上方提示修正權限或頻道設定後重新發布。'
                        : (pubStatus === 'Published'
                          ? '工單面板已發布生效。修改表單並儲存後，點擊「發布／更新面板」即可同步更新至 Discord。'
                          : '設定已儲存但尚未發布至 Discord，請點擊「發布／更新面板」建立開單入口。'));
                  }
                  if (overviewTicketSummary) {
                    overviewTicketSummary.textContent = `面板：${pubText} · 未結案 ${Number(counts.activeCount) || 0} 張（待接單 ${Number(counts.openCount) || 0} / 處理中 ${Number(counts.claimedCount) || 0}）`;
                  }
                } else {
                  if (ticketSettingsVerVal) ticketSettingsVerVal.textContent = '尚無版本';
                  if (ticketPublishVerVal) ticketPublishVerVal.textContent = '尚未發布';
                  if (ticketPanelChVal) ticketPanelChVal.textContent = '尚未設定';
                  if (ticketPublishedLinkVal) ticketPublishedLinkVal.textContent = '尚未發布';
                  if (ticketUpdatedAtVal) ticketUpdatedAtVal.textContent = '尚無紀錄';
                  if (ticketPublishNextStep) ticketPublishNextStep.textContent = '此伺服器尚未設定工單中心，請填寫左側面板設定並儲存，再發布至 Discord。';
                  if (overviewTicketSummary) overviewTicketSummary.textContent = '尚未設定工單中心面板（點擊前往設定與發布）';
                }

                // Populate category filter options
                if (ticketFilterCategory) {
                  const prevCatFilter = data.filterCategoryId != null ? String(data.filterCategoryId) : String(ticketFilterCategory.value || '');
                  const catMap = new Map();
                  for (const c of (Array.isArray(st.categories) ? st.categories : [])) {
                    if (c && c.categoryId) catMap.set(String(c.categoryId), String(c.name || c.categoryId));
                  }
                  for (const t of (Array.isArray(data.tickets) ? data.tickets : [])) {
                    if (t && t.categoryId && !catMap.has(String(t.categoryId))) {
                      catMap.set(String(t.categoryId), String(t.categoryName || t.categoryId));
                    }
                  }
                  ticketFilterCategory.innerHTML = '';
                  const allOpt = document.createElement('option');
                  allOpt.value = '';
                  allOpt.textContent = '全部分類';
                  ticketFilterCategory.appendChild(allOpt);
                  for (const [cid, cname] of catMap.entries()) {
                    const opt = document.createElement('option');
                    opt.value = cid;
                    opt.textContent = cname;
                    ticketFilterCategory.appendChild(opt);
                  }
                  ticketFilterCategory.value = catMap.has(prevCatFilter) ? prevCatFilter : '';
                }
                if (ticketFilterStatus && data.filterStatus) {
                  ticketFilterStatus.value = data.filterStatus;
                }

                // Render Ticket Queue rows
                if (ticketQueueTbody) {
                  const items = Array.isArray(data.tickets) ? data.tickets : [];
                  const totalAll = Number(counts.totalCount) || 0;
                  if (!st.isConfigured && totalAll === 0) {
                    ticketQueueTbody.innerHTML = '<tr><td colspan="6" class="muted">此伺服器尚未設定工單中心。完成下方「面板設定」並發布至 Discord 後，成員開立的工單將顯示於此處。</td></tr>';
                  } else if (items.length === 0) {
                    ticketQueueTbody.innerHTML = '<tr><td colspan="6" class="muted">目前沒有符合篩選條件的工單。</td></tr>';
                  } else {
                    ticketQueueTbody.innerHTML = items.map(item => {
                      const badgeCls = item.status === 'Closed'
                        ? 'badge-neutral'
                        : (item.status === 'Claimed'
                          ? 'badge-ok'
                          : ((item.status === 'ArchiveFailed' || item.status === 'CreateFailed') ? 'badge-err' : 'badge-warn'));
                      const errHint = item.lastError
                        ? `<div class="failure-reason-cell small" style="margin-top:0.2rem;">${escHtml(item.lastError)}</div>`
                        : '';
                      const chCell = (item.channelExists && item.discordChannelUrl)
                        ? `<a class="ticket-ext-link mono cell-nowrap" href="${escHtml(item.discordChannelUrl)}" target="_blank" rel="noopener noreferrer">前往頻道 ↗</a>`
                        : '<span class="badge badge-neutral">頻道已不存在</span>';
                      return `<tr>` +
                        `<td class="mono cell-strong cell-nowrap">${escHtml(item.ticketNumberDisplay)}</td>` +
                        `<td>${escHtml(item.categoryName)}</td>` +
                        `<td><span class="badge ${badgeCls}">${escHtml(item.statusText)}</span>${errHint}</td>` +
                        `<td class="mono small cell-nowrap">${escHtml(item.createdAtDisplay)}</td>` +
                        `<td>${escHtml(item.claimedByDisplay || '尚未指派')}</td>` +
                        `<td>${chCell}</td>` +
                        `</tr>`;
                    }).join('');
                  }
                }

                if (populateForm) {
                  populateSendableChannelSelect(
                    ticketPanelChannelSelect,
                    data.sendableChannels || [],
                    '-- 此伺服器目前沒有 Bot 可發送訊息的文字頻道 --',
                    '-- 請選擇面板發布文字頻道 --'
                  );
                  populateDiscordCategorySelect(
                    ticketOpenCategorySelect,
                    data.discordCategories || [],
                    '-- 此伺服器目前沒有 Discord 頻道分類 --',
                    '-- 請選擇工單建立 Discord 分類 --'
                  );
                  populateDiscordCategorySelect(
                    ticketArchiveCategorySelect,
                    data.discordCategories || [],
                    '-- 此伺服器目前沒有 Discord 頻道分類 --',
                    '-- 請選擇結案封存 Discord 分類 --'
                  );

                  if (ticketLocaleSelect) ticketLocaleSelect.value = st.panelLocale || 'zh-TW';
                  if (ticketTitleInput) ticketTitleInput.value = st.panelTitle || '';
                  if (ticketDescInput) ticketDescInput.value = st.panelDescription || '';
                  if (ticketPanelChannelSelect) ticketPanelChannelSelect.value = st.panelChannelId || '';
                  if (ticketOpenCategorySelect) ticketOpenCategorySelect.value = st.openCategoryId || '';
                  if (ticketArchiveCategorySelect) ticketArchiveCategorySelect.value = st.archiveCategoryId || '';

                  const selectedRoles = new Set(Array.isArray(st.supportRoleIds) ? st.supportRoleIds.map(String) : []);
                  const roles = Array.isArray(data.guildRoles) ? data.guildRoles : [];
                  if (ticketRolesList) {
                    ticketRolesList.innerHTML = '';
                    if (roles.length === 0) {
                      const emptyR = document.createElement('div');
                      emptyR.className = 'muted small';
                      emptyR.textContent = '此伺服器目前沒有可選擇的身分組（請先在 Discord 建立客服身分組）。';
                      ticketRolesList.appendChild(emptyR);
                    } else {
                      for (const r of roles) {
                        const lbl = document.createElement('label');
                        lbl.className = 'exclude-check-item';
                        const cb = document.createElement('input');
                        cb.type = 'checkbox';
                        cb.value = String(r.id);
                        cb.checked = selectedRoles.has(String(r.id));
                        cb.addEventListener('change', updateDirtyIndicator);
                        const txt = document.createElement('span');
                        txt.className = 'exclude-check-text';
                        txt.textContent = `@${r.name} (${r.id})`;
                        lbl.appendChild(cb);
                        lbl.appendChild(txt);
                        lbl._checkbox = cb;
                        ticketRolesList.appendChild(lbl);
                      }
                    }
                  }

                  const savedCats = Array.isArray(st.categories) ? st.categories : [];
                  if (savedCats.length > 0) {
                    ticketDraftCategories = savedCats.map((c, idx) => ({
                      categoryId: String(c.categoryId || `cat_${idx + 1}`),
                      name: String(c.name || ''),
                      description: String(c.description || ''),
                      enabled: Boolean(c.enabled !== false),
                      sortOrder: idx + 1
                    }));
                    ticketCatIdSeed = savedCats.length + 1;
                  } else {
                    ticketDraftCategories = [
                      { categoryId: 'general', name: '一般支援', description: '一般問題與客服諮詢', enabled: true, sortOrder: 1 },
                      { categoryId: 'report', name: '問題回報', description: '異常狀況或違規檢舉回報', enabled: true, sortOrder: 2 }
                    ];
                    ticketCatIdSeed = 3;
                  }
                  renderTicketCategoriesEditor();
                  ticketBaselineState = st.isConfigured ? serializeTicketDraftState() : null;
                  updateControlsState();
                }

                if (pubStatus === 'Pending') {
                  if (!ticketPollTimer) {
                    ticketPollTimer = setInterval(() => loadGuildTickets(currentGuildId, false, false), 3000);
                  }
                } else {
                  stopTicketPolling();
                }
              }

              async function loadGuildTickets(guildId, populateForm, explicitFilterReload) {
                if (!ticketForm || !guildId || guildId !== currentGuildId) return;

                if (populateForm) {
                  stopTicketPolling();
                  cancelInFlightTicketFetch();
                  isLoadingTicket = true;
                  loadedTicketGuildId = '';
                  ticketBaselineState = null;
                  ticketSettingsConfigured = false;
                  renderTicketLoadingState();
                  updateControlsState();
                } else if (isLoadingTicket || isSavingTicketSettings || isPublishingTicketPanel || loadedTicketGuildId !== guildId) {
                  return;
                }

                const mySelectionVersion = selectionVersion;
                const myReqSeq = ++latestTicketReqSeq;
                const controller = typeof AbortController !== 'undefined' ? new AbortController() : null;
                if (controller) {
                  cancelInFlightTicketFetch();
                  activeTicketController = controller;
                }

                try {
                  const statusParam = populateForm
                    ? 'active'
                    : String((ticketFilterStatus && ticketFilterStatus.value) || 'active');
                  const catParam = populateForm
                    ? ''
                    : String((ticketFilterCategory && ticketFilterCategory.value) || '');
                  const qs = `?status=${encodeURIComponent(statusParam)}${catParam ? `&categoryId=${encodeURIComponent(catParam)}` : ''}`;
                  const fetchOpts = { headers: { 'Accept': 'application/json' } };
                  if (controller) fetchOpts.signal = controller.signal;

                  const res = await fetch(`/api/guilds/${encodeURIComponent(guildId)}/tickets${qs}`, fetchOpts);
                  if (mySelectionVersion !== selectionVersion || myReqSeq !== latestTicketReqSeq || guildId !== currentGuildId) {
                    return;
                  }

                  if (!res.ok) {
                    let serverErr = '';
                    let traceId = '';
                    try {
                      const errData = await res.json();
                      if (errData && typeof errData.error === 'string') serverErr = errData.error;
                      if (errData && typeof errData.traceId === 'string') traceId = errData.traceId;
                    } catch (_) {}
                    if (mySelectionVersion !== selectionVersion || myReqSeq !== latestTicketReqSeq || guildId !== currentGuildId) {
                      return;
                    }
                    const traceSuffix = traceId ? `（追蹤碼：${traceId}）` : '';
                    const errMsg = ((res.status === 401 || res.status === 403) && serverErr)
                      ? `暫時無法讀取工單中心：${serverErr}`
                      : `暫時無法讀取工單中心資料，請點擊「重新讀取」重試。${traceSuffix}`;
                    if (populateForm) {
                      renderTicketReadFailureState(errMsg);
                    } else {
                      stopTicketPolling();
                      if (explicitFilterReload && ticketQueueTbody) {
                        ticketQueueTbody.innerHTML = '<tr><td colspan="6" class="failure-reason-cell">篩選工單佇列時讀取失敗，請點擊「重新讀取」重試。</td></tr>';
                      }
                      showBoxAlert(ticketAlert, 'error', errMsg);
                    }
                    return;
                  }

                  const data = await res.json();
                  if (mySelectionVersion !== selectionVersion || myReqSeq !== latestTicketReqSeq || guildId !== currentGuildId) {
                    return;
                  }
                  if (data && data.guildId && data.guildId !== currentGuildId) {
                    return;
                  }

                  if (populateForm) {
                    isLoadingTicket = false;
                    loadedTicketGuildId = guildId;
                  }

                  renderTicketCenterData(data, populateForm);
                  updateControlsState();
                } catch (err) {
                  if (err && err.name === 'AbortError') return;
                  if (mySelectionVersion !== selectionVersion || myReqSeq !== latestTicketReqSeq || guildId !== currentGuildId) {
                    return;
                  }
                  if (populateForm) {
                    renderTicketReadFailureState('暫時無法讀取工單中心資料，請點擊「重新讀取」重試。');
                  } else {
                    stopTicketPolling();
                    showBoxAlert(ticketAlert, 'error', '重新整理工單中心狀態失敗，請重試。');
                  }
                } finally {
                  if (activeTicketController === controller) {
                    activeTicketController = null;
                  }
                }
              }

              function renderLeaveSection(leaveView, sendableChannels, populateLeaveForm) {
                if (!leaveForm) return false;
                const lv = leaveView || {
                  currentStatusText: '尚未設定',
                  appliedConfig: null,
                  latestAttempt: null,
                  sendableChannels: sendableChannels || []
                };
                const lStatus = lv.currentStatusText || '尚未設定';
                if (leaveStatusBadge) {
                  leaveStatusBadge.textContent = lStatus;
                  leaveStatusBadge.className = 'badge ' + (
                    lStatus === '已套用' ? 'badge-ok' :
                    lStatus === '等待套用' ? 'badge-warn' :
                    lStatus === '套用失敗' ? 'badge-err' : 'badge-neutral'
                  );
                }

                if (leaveVersionLabel) {
                  leaveVersionLabel.textContent = lv.latestAttempt
                    ? `v${lv.latestAttempt.version} · ${lv.latestAttempt.updatedAtDisplay}`
                    : '尚無變更紀錄';
                }

                if (leaveNextStep) {
                  leaveNextStep.textContent = lStatus === '等待套用'
                    ? '已送出離開通知變更並等待 Bot 確認套用。'
                    : (lStatus === '套用失敗'
                      ? '請檢查錯誤原因與頻道權限後重新儲存。'
                      : (lStatus === '已套用'
                        ? '離開通知設定已由 Bot 確認生效。'
                        : '此伺服器尚未設定離開通知頻道（預設不發送）。'));
                }

                if (leaveFailureBox) {
                  if (lv.latestAttempt && lv.latestAttempt.status === 'Failed') {
                    leaveFailureBox.className = 'alert alert-error section-stack-gap';
                    leaveFailureBox.textContent = `離開通知套用失敗（v${lv.latestAttempt.version}）：${lv.latestAttempt.failureReason || '未知錯誤'}。系統已保留先前生效的設定。`;
                  } else {
                    leaveFailureBox.className = 'alert alert-error hidden section-stack-gap';
                    leaveFailureBox.textContent = '';
                  }
                }

                let leaveSummaryLine;
                if (lv.appliedConfig) {
                  const lac = lv.appliedConfig;
                  if (leaveAppliedVersionVal) leaveAppliedVersionVal.textContent = `版本 v${lac.version}`;
                  if (!lac.enabled || !lac.channelId) {
                    if (leaveAppliedChannelVal) leaveAppliedChannelVal.textContent = '已停用（不發送）';
                    leaveSummaryLine = `已停用離開通知（v${lac.version}，生效於 ${lac.updatedAtDisplay}）`;
                  } else {
                    const chText = lac.channelName ? `#${lac.channelName} (${lac.channelId})` : lac.channelId;
                    if (leaveAppliedChannelVal) leaveAppliedChannelVal.textContent = chText;
                    leaveSummaryLine = `成員離開時發送至 ${chText}（生效於 ${lac.updatedAtDisplay}）`;
                  }
                } else {
                  if (leaveAppliedVersionVal) leaveAppliedVersionVal.textContent = '尚無生效版本';
                  if (leaveAppliedChannelVal) leaveAppliedChannelVal.textContent = '未啟用（無資料）';
                  leaveSummaryLine = '尚未設定離開通知（無資料）';
                }
                if (leaveAppliedSummaryText) leaveAppliedSummaryText.textContent = leaveSummaryLine;
                if (overviewLeaveText) overviewLeaveText.textContent = `離開通知：${leaveSummaryLine}`;

                if (populateLeaveForm) {
                  const chList = lv.sendableChannels || sendableChannels || [];
                  populateSendableChannelSelect(
                    leaveChannelSelect,
                    chList,
                    '-- 此伺服器目前沒有 Bot 可發送訊息的文字頻道 --',
                    '-- 請選擇離開通知頻道 --'
                  );
                  const src = (lv.latestAttempt && lv.latestAttempt.status === 'Pending')
                    ? lv.latestAttempt
                    : (lv.appliedConfig || { enabled: false, channelId: '' });
                  const isOn = Boolean(src.enabled && src.channelId);
                  if (leaveEnabledTrue) leaveEnabledTrue.checked = isOn;
                  if (leaveEnabledFalse) leaveEnabledFalse.checked = !isOn;
                  if (leaveChannelSelect) leaveChannelSelect.value = isOn ? (src.channelId || '') : '';
                  leaveBaselineState = {
                    enabled: Boolean(leaveEnabledTrue && leaveEnabledTrue.checked),
                    channelId: String((leaveChannelSelect && leaveChannelSelect.value) || '')
                  };
                }

                return Boolean(lv.latestAttempt && lv.latestAttempt.status === 'Pending');
              }

              function renderGuildData(data, populateForm) {
                setGuildSummaryHeader(data.guildId, data.guildName);
                panelTitle.textContent = `${data.guildName} (${data.guildId})`;

                const statusText = data.currentStatusText || '尚未設定';
                const chCount = Array.isArray(data.sendableChannels) ? data.sendableChannels.length : 0;
                const allChCount = Array.isArray(data.allTextChannels) && data.allTextChannels.length > 0 ? data.allTextChannels.length : chCount;
                const botSt = data.botConnectionStatus || '未知';
                if (botSt === '離線') {
                  setServerBanner('err', `Bot 目前離線（已同步 ${chCount} 個可發送頻道）`);
                } else {
                  setServerBanner('sky', `已連線同步頻道清單（共 ${chCount} 個可發送頻道）`);
                }

                if (overviewBotBadge) {
                  overviewBotBadge.textContent = `Bot ${botSt}`;
                  overviewBotBadge.className = 'badge ' + (botSt === '已連線' ? 'badge-ok' : (botSt === '離線' ? 'badge-err' : 'badge-neutral'));
                }
                if (overviewChannelStats) {
                  overviewChannelStats.textContent = `頻道資訊：共 ${allChCount} 個文字頻道（${chCount} 個可發送通知）`;
                }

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
                  if (appliedVersionVal) appliedVersionVal.textContent = `版本 v${ac.version}`;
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
                  appliedLine = '尚未設定（無資料）';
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
                    overviewLatestText.textContent = '無設定紀錄（首次設定可前往歡迎與離開填寫並儲存）';
                  }
                }

                if (populateForm) {
                  populateSendableChannelSelect(
                    channelSelect,
                    data.sendableChannels || [],
                    '-- 此伺服器目前沒有 Bot 可發送訊息的文字頻道 --',
                    '-- 請選擇歡迎頻道 --'
                  );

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
                }

                const leavePending = renderLeaveSection(data.leave, data.sendableChannels || [], populateForm || !computeLeaveDirty());
                if (populateForm) {
                  updateControlsState();
                }

                const welcomePending = Boolean(data.latestAttempt && data.latestAttempt.status === 'Pending');
                if (welcomePending || leavePending) {
                  if (!pollTimer) {
                    pollTimer = setInterval(() => loadGuildWelcome(currentGuildId, false), 3000);
                  }
                } else {
                  stopPolling();
                }
              }

              function renderMsglogData(data, populateForm) {
                if (!msglogForm) return;
                const statusText = data.currentStatusText || '尚未設定';
                if (msglogStatusBadge) {
                  msglogStatusBadge.textContent = statusText;
                  msglogStatusBadge.className = 'badge ' + (
                    statusText === '已套用' ? 'badge-ok' :
                    statusText === '等待套用' ? 'badge-warn' :
                    statusText === '套用失敗' ? 'badge-err' : 'badge-neutral'
                  );
                }

                if (msglogVersionLabel) {
                  msglogVersionLabel.textContent = data.latestAttempt
                    ? `v${data.latestAttempt.version} · ${data.latestAttempt.updatedAtDisplay}`
                    : '尚無變更紀錄';
                }

                if (msglogNextStep) {
                  msglogNextStep.textContent = statusText === '等待套用'
                    ? '已送出訊息紀錄變更並等待 Bot 確認套用。'
                    : (statusText === '套用失敗'
                      ? '請檢查上方錯誤原因與頻道權限後重新儲存。'
                      : (statusText === '已套用'
                        ? '訊息紀錄設定已由 Bot 確認生效。'
                        : '此伺服器尚未設定訊息紀錄頻道，選擇目的頻道並儲存即可啟用。'));
                }

                if (msglogFailureBox) {
                  if (data.latestAttempt && data.latestAttempt.status === 'Failed') {
                    msglogFailureBox.className = 'alert alert-error';
                    msglogFailureBox.textContent = `訊息紀錄套用失敗（v${data.latestAttempt.version}）：${data.latestAttempt.failureReason || '未知錯誤'}。系統已保留先前生效的設定。`;
                  } else {
                    msglogFailureBox.className = 'alert alert-error hidden';
                    msglogFailureBox.textContent = '';
                  }
                }

                let overviewLine;
                if (data.appliedConfig) {
                  const ac = data.appliedConfig;
                  if (msglogAppliedVersionVal) msglogAppliedVersionVal.textContent = `版本 v${ac.version}`;
                  const editDisp = ac.editChannelId
                    ? (ac.editChannelName ? `#${ac.editChannelName} (${ac.editChannelId})` : ac.editChannelId)
                    : '未啟用';
                  const delDisp = ac.deleteChannelId
                    ? (ac.deleteChannelName ? `#${ac.deleteChannelName} (${ac.deleteChannelId})` : ac.deleteChannelId)
                    : '未啟用';
                  if (msglogAppliedEditVal) msglogAppliedEditVal.textContent = editDisp;
                  if (msglogAppliedDeleteVal) msglogAppliedDeleteVal.textContent = delDisp;

                  const ignList = Array.isArray(ac.ignoredChannels) ? ac.ignoredChannels : [];
                  if (msglogAppliedIgnoredCountVal) msglogAppliedIgnoredCountVal.textContent = String(ignList.length);
                  if (msglogAppliedIgnoredText) {
                    msglogAppliedIgnoredText.textContent = ignList.length === 0
                      ? '無排除頻道（監聽所有文字頻道）'
                      : ignList.map(c => c.name ? `#${c.name} (${c.id})` : c.id).join('、');
                  }
                  overviewLine = `編輯紀錄：${editDisp} · 刪除紀錄：${delDisp} · 排除頻道：${ignList.length} 個（${statusText}）`;
                } else {
                  if (msglogAppliedVersionVal) msglogAppliedVersionVal.textContent = '尚無生效版本';
                  if (msglogAppliedEditVal) msglogAppliedEditVal.textContent = '未啟用（無資料）';
                  if (msglogAppliedDeleteVal) msglogAppliedDeleteVal.textContent = '未啟用（無資料）';
                  if (msglogAppliedIgnoredCountVal) msglogAppliedIgnoredCountVal.textContent = '0';
                  if (msglogAppliedIgnoredText) msglogAppliedIgnoredText.textContent = '尚未設定訊息紀錄（無資料）';
                  overviewLine = `尚未設定編輯與刪除訊息紀錄（狀態：${statusText}）`;
                }
                if (overviewMsglogSummary) overviewMsglogSummary.textContent = overviewLine;

                if (populateForm) {
                  const sendable = data.sendableChannels || [];
                  populateSendableChannelSelect(
                    msglogEditSelect,
                    sendable,
                    '-- 停用（目前無 Bot 可發送訊息的文字頻道） --',
                    '-- 停用／不記錄訊息編輯 --'
                  );
                  populateSendableChannelSelect(
                    msglogDeleteSelect,
                    sendable,
                    '-- 停用（目前無 Bot 可發送訊息的文字頻道） --',
                    '-- 停用／不記錄訊息刪除 --'
                  );

                  const src = (data.latestAttempt && data.latestAttempt.status === 'Pending')
                    ? data.latestAttempt
                    : (data.appliedConfig || { editChannelId: '', deleteChannelId: '', ignoredChannelIds: [] });

                  if (msglogEditSelect) msglogEditSelect.value = src.editChannelId || '';
                  if (msglogDeleteSelect) msglogDeleteSelect.value = src.deleteChannelId || '';

                  const selectedSet = new Set(Array.isArray(src.ignoredChannelIds) ? src.ignoredChannelIds.map(String) : []);
                  const allChannels = (Array.isArray(data.allTextChannels) && data.allTextChannels.length > 0)
                    ? data.allTextChannels
                    : sendable;

                  if (msglogIgnoredList) {
                    msglogIgnoredList.innerHTML = '';
                    if (allChannels.length === 0) {
                      const emptyEl = document.createElement('div');
                      emptyEl.className = 'muted small';
                      emptyEl.textContent = '此伺服器目前沒有可選擇的文字頻道。';
                      msglogIgnoredList.appendChild(emptyEl);
                    } else {
                      for (const ch of allChannels) {
                        const lbl = document.createElement('label');
                        lbl.className = 'exclude-check-item';
                        const cb = document.createElement('input');
                        cb.type = 'checkbox';
                        cb.value = String(ch.id);
                        cb.checked = selectedSet.has(String(ch.id));
                        cb.addEventListener('change', updateDirtyIndicator);
                        const txt = document.createElement('span');
                        txt.className = 'exclude-check-text';
                        txt.textContent = `#${ch.name} (${ch.id})`;
                        lbl.appendChild(cb);
                        lbl.appendChild(txt);
                        lbl._checkbox = cb;
                        msglogIgnoredList.appendChild(lbl);
                      }
                    }
                  }

                  msglogBaselineState = {
                    editChannelId: String((msglogEditSelect && msglogEditSelect.value) || ''),
                    deleteChannelId: String((msglogDeleteSelect && msglogDeleteSelect.value) || ''),
                    ignoredKey: getCheckedIgnoredChannelIds().join(',')
                  };
                  updateControlsState();
                }

                if (data.latestAttempt && data.latestAttempt.status === 'Pending') {
                  if (!msglogPollTimer) {
                    msglogPollTimer = setInterval(() => loadGuildMessageLogs(currentGuildId, false), 3000);
                  }
                } else {
                  stopMsglogPolling();
                }
              }

              async function loadGuildMessageLogs(guildId, populateForm) {
                if (!msglogForm || !guildId || guildId !== currentGuildId) return;

                if (populateForm) {
                  stopMsglogPolling();
                  cancelInFlightMsglogFetch();
                  isLoadingMsglog = true;
                  loadedMsglogGuildId = '';
                  msglogBaselineState = null;
                  renderMsglogLoadingState();
                  updateControlsState();
                } else if (isLoadingMsglog || isSavingMsglog || loadedMsglogGuildId !== guildId) {
                  return;
                }

                const mySelectionVersion = selectionVersion;
                const myReqSeq = ++latestMsglogReqSeq;
                const controller = typeof AbortController !== 'undefined' ? new AbortController() : null;
                if (controller) {
                  cancelInFlightMsglogFetch();
                  activeMsglogController = controller;
                }

                try {
                  const fetchOpts = { headers: { 'Accept': 'application/json' } };
                  if (controller) fetchOpts.signal = controller.signal;

                  const res = await fetch(`/api/guilds/${encodeURIComponent(guildId)}/message-logs`, fetchOpts);
                  if (mySelectionVersion !== selectionVersion || myReqSeq !== latestMsglogReqSeq || guildId !== currentGuildId) {
                    return;
                  }

                  if (!res.ok) {
                    let serverErr = '';
                    let traceId = '';
                    try {
                      const errData = await res.json();
                      if (errData && typeof errData.error === 'string') serverErr = errData.error;
                      if (errData && typeof errData.traceId === 'string') traceId = errData.traceId;
                    } catch (_) {}
                    if (mySelectionVersion !== selectionVersion || myReqSeq !== latestMsglogReqSeq || guildId !== currentGuildId) {
                      return;
                    }
                    const traceSuffix = traceId ? `（追蹤碼：${traceId}）` : '';
                    const errMsg = ((res.status === 401 || res.status === 403) && serverErr)
                      ? `暫時無法讀取訊息紀錄設定：${serverErr}`
                      : `暫時無法讀取訊息紀錄設定，請點擊「重新讀取」重試。${traceSuffix}`;
                    if (populateForm) {
                      renderMsglogReadFailureState(errMsg);
                    } else {
                      stopMsglogPolling();
                      showBoxAlert(msglogAlert, 'error', errMsg);
                    }
                    return;
                  }

                  const data = await res.json();
                  if (mySelectionVersion !== selectionVersion || myReqSeq !== latestMsglogReqSeq || guildId !== currentGuildId) {
                    return;
                  }
                  if (data && data.guildId && data.guildId !== currentGuildId) {
                    return;
                  }

                  if (populateForm) {
                    isLoadingMsglog = false;
                    loadedMsglogGuildId = guildId;
                  }

                  renderMsglogData(data, populateForm);
                  updateControlsState();
                } catch (err) {
                  if (err && err.name === 'AbortError') return;
                  if (mySelectionVersion !== selectionVersion || myReqSeq !== latestMsglogReqSeq || guildId !== currentGuildId) {
                    return;
                  }
                  if (populateForm) {
                    renderMsglogReadFailureState('暫時無法讀取訊息紀錄設定，請點擊「重新讀取」重試。');
                  } else {
                    stopMsglogPolling();
                    showBoxAlert(msglogAlert, 'error', '重新整理訊息紀錄狀態失敗，請重試。');
                  }
                } finally {
                  if (activeMsglogController === controller) {
                    activeMsglogController = null;
                  }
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
                    let serverErr = '';
                    let traceId = '';
                    try {
                      const errData = await res.json();
                      if (errData && typeof errData.error === 'string') serverErr = errData.error;
                      if (errData && typeof errData.traceId === 'string') traceId = errData.traceId;
                    } catch (_) {}
                    if (mySelectionVersion !== selectionVersion || myReqSeq !== latestRequestSeq || guildId !== currentGuildId) {
                      return;
                    }
                    let errMsg;
                    if ((res.status === 401 || res.status === 403) && serverErr) {
                      errMsg = `暫時無法讀取設定：${serverErr}`;
                    } else {
                      const traceSuffix = traceId ? `（追蹤碼：${traceId}）` : '';
                      errMsg = `暫時無法讀取設定，請點擊「重新讀取」重試。${traceSuffix}`;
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
                    renderReadFailureState(guildId, '暫時無法讀取設定，請點擊「重新讀取」重試。');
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
                latestMsglogReqSeq++;
                latestTicketReqSeq++;
                stopPolling();
                stopMsglogPolling();
                stopTicketPolling();
                cancelInFlightFetch();
                cancelInFlightMsglogFetch();
                cancelInFlightTicketFetch();
                showAlert('', '');
                showBoxAlert(leaveAlert, '', '');
                showBoxAlert(msglogAlert, '', '');
                showBoxAlert(ticketAlert, '', '');
                currentGuildId = nextGuildId || '';
                loadedGuildId = '';
                loadedMsglogGuildId = '';
                loadedTicketGuildId = '';
                isLoadingForm = false;
                isLoadingMsglog = false;
                isLoadingTicket = false;
                isSaving = false;
                isSavingLeave = false;
                isSavingMsglog = false;
                isSavingTicketSettings = false;
                isPublishingTicketPanel = false;
                baselineState = null;
                leaveBaselineState = null;
                msglogBaselineState = null;
                ticketBaselineState = null;
                ticketSettingsConfigured = false;
                ticketDraftCategories = [];

                if (!currentGuildId) {
                  setGuildSummaryHeader('', '');
                  panelTitle.textContent = '尚未選擇伺服器';
                  setServerBanner('sky', '請由上方「切換伺服器」選取要管理的伺服器');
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
                  if (overviewLeaveText) overviewLeaveText.textContent = '離開通知：尚未選擇伺服器';
                  if (overviewLatestText) overviewLatestText.textContent = '尚未選擇伺服器';
                  if (overviewBotBadge) {
                    overviewBotBadge.textContent = 'Bot 未知';
                    overviewBotBadge.className = 'badge badge-neutral';
                  }
                  if (overviewChannelStats) overviewChannelStats.textContent = '頻道資訊：尚未選擇伺服器';
                  if (overviewMsglogSummary) overviewMsglogSummary.textContent = '尚未選擇伺服器';
                  if (overviewTicketSummary) overviewTicketSummary.textContent = '尚未選擇伺服器';
                  channelSelect.innerHTML = '';
                  messageInput.value = '';
                  if (leaveChannelSelect) leaveChannelSelect.innerHTML = '';
                  if (msglogEditSelect) msglogEditSelect.innerHTML = '';
                  if (msglogDeleteSelect) msglogDeleteSelect.innerHTML = '';
                  if (msglogIgnoredList) {
                    msglogIgnoredList.innerHTML = '';
                    const hint = document.createElement('div');
                    hint.className = 'muted small';
                    hint.textContent = '請先選擇伺服器以載入頻道清單。';
                    msglogIgnoredList.appendChild(hint);
                  }
                  if (ticketQueueTbody) {
                    ticketQueueTbody.innerHTML = '<tr><td colspan="6" class="muted">請先選擇伺服器以載入工單佇列。</td></tr>';
                  }
                  if (ticketPanelChannelSelect) ticketPanelChannelSelect.innerHTML = '';
                  if (ticketOpenCategorySelect) ticketOpenCategorySelect.innerHTML = '';
                  if (ticketArchiveCategorySelect) ticketArchiveCategorySelect.innerHTML = '';
                  if (ticketTitleInput) ticketTitleInput.value = '';
                  if (ticketDescInput) ticketDescInput.value = '';
                  if (ticketRolesList) {
                    ticketRolesList.innerHTML = '';
                    const hint = document.createElement('div');
                    hint.className = 'muted small';
                    hint.textContent = '請先選擇伺服器以載入身分組清單。';
                    ticketRolesList.appendChild(hint);
                  }
                  if (ticketCategoriesEditor) {
                    ticketCategoriesEditor.innerHTML = '';
                    const hint = document.createElement('div');
                    hint.className = 'muted small';
                    hint.textContent = '請先選擇伺服器以設定工單分類。';
                    ticketCategoriesEditor.appendChild(hint);
                  }
                  panel.classList.add('hidden');
                  if (emptyGuide) emptyGuide.classList.remove('hidden');
                  updateControlsState();
                  return;
                }

                renderLoadingState(currentGuildId);
                loadGuildWelcome(currentGuildId, true);
                if (msglogForm) {
                  loadGuildMessageLogs(currentGuildId, true);
                }
                if (ticketForm) {
                  loadGuildTickets(currentGuildId, true, false);
                }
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
                showBoxAlert(leaveAlert, '', '');
                if (currentGuildId && !isSaving && !isSavingLeave) {
                  renderLoadingState(currentGuildId);
                  loadGuildWelcome(currentGuildId, true);
                  if (msglogForm && !isSavingMsglog) {
                    loadGuildMessageLogs(currentGuildId, true);
                  }
                  if (ticketForm && !isSavingTicketSettings && !isPublishingTicketPanel) {
                    loadGuildTickets(currentGuildId, true, false);
                  }
                }
              }

              reloadBtn.addEventListener('click', handleReloadClick);
              if (reloadLeaveBtn) {
                reloadLeaveBtn.addEventListener('click', handleReloadClick);
              }
              if (reloadMsglogBtn) {
                reloadMsglogBtn.addEventListener('click', () => {
                  showBoxAlert(msglogAlert, '', '');
                  if (currentGuildId && !isSavingMsglog) {
                    loadGuildMessageLogs(currentGuildId, true);
                  }
                });
              }
              function handleTicketReloadClick() {
                showBoxAlert(ticketAlert, '', '');
                if (currentGuildId && !isSavingTicketSettings && !isPublishingTicketPanel) {
                  loadGuildTickets(currentGuildId, true, false);
                }
              }
              if (reloadTicketBtn) {
                reloadTicketBtn.addEventListener('click', handleTicketReloadClick);
              }
              if (reloadTicketFormBtn) {
                reloadTicketFormBtn.addEventListener('click', handleTicketReloadClick);
              }
              if (overviewReloadBtn) {
                overviewReloadBtn.addEventListener('click', handleReloadClick);
              }

              if (leaveForm) {
                leaveForm.addEventListener('submit', async (ev) => {
                  ev.preventDefault();
                  if (!currentGuildId || loadedGuildId !== currentGuildId || isLoadingForm || isSavingLeave) {
                    return;
                  }

                  const targetGuildId = currentGuildId;
                  const mySelectionVersion = selectionVersion;
                  stopPolling();
                  showBoxAlert(leaveAlert, '', '');
                  isSavingLeave = true;
                  updateControlsState();

                  try {
                    const payload = {
                      enabled: Boolean(leaveEnabledTrue && leaveEnabledTrue.checked),
                      channelId: (leaveChannelSelect && leaveChannelSelect.value) || ''
                    };
                    const res = await fetch(`/api/guilds/${encodeURIComponent(targetGuildId)}/leave`, {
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

                    isSavingLeave = false;
                    if (!res.ok) {
                      showBoxAlert(leaveAlert, 'error', body.error || `儲存離開通知失敗（HTTP ${res.status}）`);
                      updateControlsState();
                      await loadGuildWelcome(targetGuildId, false);
                      return;
                    }

                    leaveBaselineState = {
                      enabled: Boolean(payload.enabled),
                      channelId: String(payload.enabled ? (payload.channelId || '') : '')
                    };
                    showBoxAlert(leaveAlert, 'ok', '離開通知設定已送出，狀態為「等待套用」，正等待 Bot 確認套用。');
                    const isPending = renderLeaveSection(body, body.sendableChannels || [], false);
                    updateControlsState();
                    if (isPending && !pollTimer) {
                      pollTimer = setInterval(() => loadGuildWelcome(currentGuildId, false), 3000);
                    }
                  } catch (_) {
                    if (mySelectionVersion !== selectionVersion || targetGuildId !== currentGuildId) {
                      return;
                    }
                    isSavingLeave = false;
                    updateControlsState();
                    showBoxAlert(leaveAlert, 'error', '儲存離開通知失敗，請重試。');
                  }
                });
              }

              if (msglogForm) {
                msglogForm.addEventListener('submit', async (ev) => {
                  ev.preventDefault();
                  if (!currentGuildId || loadedMsglogGuildId !== currentGuildId || isLoadingMsglog || isSavingMsglog) {
                    return;
                  }

                  const targetGuildId = currentGuildId;
                  const mySelectionVersion = selectionVersion;
                  latestMsglogReqSeq++;
                  stopMsglogPolling();
                  cancelInFlightMsglogFetch();
                  showBoxAlert(msglogAlert, '', '');
                  isSavingMsglog = true;
                  updateControlsState();

                  try {
                    const checkedIds = getCheckedIgnoredChannelIds();
                    const payload = {
                      editChannelId: (msglogEditSelect && msglogEditSelect.value) || '',
                      deleteChannelId: (msglogDeleteSelect && msglogDeleteSelect.value) || '',
                      ignoredChannelIds: checkedIds
                    };
                    const res = await fetch(`/api/guilds/${encodeURIComponent(targetGuildId)}/message-logs`, {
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

                    isSavingMsglog = false;
                    if (!res.ok) {
                      showBoxAlert(msglogAlert, 'error', body.error || `儲存訊息紀錄失敗（HTTP ${res.status}）`);
                      updateControlsState();
                      await loadGuildMessageLogs(targetGuildId, false);
                      return;
                    }

                    msglogBaselineState = {
                      editChannelId: String(payload.editChannelId || ''),
                      deleteChannelId: String(payload.deleteChannelId || ''),
                      ignoredKey: checkedIds.join(',')
                    };
                    showBoxAlert(msglogAlert, 'ok', '訊息紀錄設定已送出，狀態為「等待套用」，正等待 Bot 確認套用。');
                    renderMsglogData(body, false);
                    updateControlsState();
                  } catch (_) {
                    if (mySelectionVersion !== selectionVersion || targetGuildId !== currentGuildId) {
                      return;
                    }
                    isSavingMsglog = false;
                    updateControlsState();
                    showBoxAlert(msglogAlert, 'error', '儲存訊息紀錄失敗，請重試。');
                  }
                });
              }

              async function triggerTicketPanelPublish() {
                if (!ticketForm || !currentGuildId || loadedTicketGuildId !== currentGuildId || isLoadingTicket || isSavingTicketSettings || isPublishingTicketPanel) {
                  return;
                }
                if (!ticketSettingsConfigured || computeTicketDirty()) {
                  showBoxAlert(ticketAlert, 'error', '請先點擊「儲存面板設定」保存目前的變更，再執行面板發布。');
                  return;
                }

                const targetGuildId = currentGuildId;
                const mySelectionVersion = selectionVersion;
                latestTicketReqSeq++;
                stopTicketPolling();
                cancelInFlightTicketFetch();
                showBoxAlert(ticketAlert, '', '');
                isPublishingTicketPanel = true;
                updateControlsState();

                try {
                  const res = await fetch(`/api/guilds/${encodeURIComponent(targetGuildId)}/tickets/publish`, {
                    method: 'POST',
                    headers: {
                      'Accept': 'application/json',
                      'RequestVerificationToken': csrfToken
                    }
                  });
                  const body = await res.json().catch(() => ({}));
                  if (mySelectionVersion !== selectionVersion || targetGuildId !== currentGuildId) {
                    return;
                  }

                  isPublishingTicketPanel = false;
                  if (!res.ok) {
                    showBoxAlert(ticketAlert, 'error', body.error || `發布工單面板失敗（HTTP ${res.status}）`);
                    updateControlsState();
                    await loadGuildTickets(targetGuildId, false, false);
                    return;
                  }

                  showBoxAlert(ticketAlert, 'ok', '面板發布請求已送出（狀態：待處理），正等待 Bot 發布或更新至 Discord。');
                  renderTicketCenterData(body, false);
                  updateControlsState();
                } catch (_) {
                  if (mySelectionVersion !== selectionVersion || targetGuildId !== currentGuildId) {
                    return;
                  }
                  isPublishingTicketPanel = false;
                  updateControlsState();
                  showBoxAlert(ticketAlert, 'error', '送出面板發布請求失敗，請重試。');
                }
              }

              if (publishTicketPanelBtn) {
                publishTicketPanelBtn.addEventListener('click', triggerTicketPanelPublish);
              }
              if (retryTicketPublishBtn) {
                retryTicketPublishBtn.addEventListener('click', triggerTicketPanelPublish);
              }

              if (ticketForm) {
                ticketForm.addEventListener('submit', async (ev) => {
                  ev.preventDefault();
                  if (!currentGuildId || loadedTicketGuildId !== currentGuildId || isLoadingTicket || isSavingTicketSettings || isPublishingTicketPanel) {
                    return;
                  }

                  const targetGuildId = currentGuildId;
                  const mySelectionVersion = selectionVersion;
                  latestTicketReqSeq++;
                  stopTicketPolling();
                  cancelInFlightTicketFetch();
                  showBoxAlert(ticketAlert, '', '');
                  isSavingTicketSettings = true;
                  updateControlsState();

                  try {
                    const roleIds = getCheckedSupportRoleIds();
                    const categoriesPayload = ticketDraftCategories.map((c, idx) => ({
                      categoryId: String(c.categoryId || `cat_${idx + 1}`).trim(),
                      name: String(c.name || '').trim(),
                      description: String(c.description || '').trim(),
                      enabled: Boolean(c.enabled),
                      sortOrder: idx + 1
                    }));
                    const payload = {
                      panelLocale: String((ticketLocaleSelect && ticketLocaleSelect.value) || 'zh-TW'),
                      panelTitle: String((ticketTitleInput && ticketTitleInput.value) || '').trim(),
                      panelDescription: String((ticketDescInput && ticketDescInput.value) || '').trim(),
                      panelChannelId: String((ticketPanelChannelSelect && ticketPanelChannelSelect.value) || ''),
                      openCategoryId: String((ticketOpenCategorySelect && ticketOpenCategorySelect.value) || ''),
                      archiveCategoryId: String((ticketArchiveCategorySelect && ticketArchiveCategorySelect.value) || ''),
                      supportRoleIds: roleIds,
                      categories: categoriesPayload
                    };

                    const res = await fetch(`/api/guilds/${encodeURIComponent(targetGuildId)}/tickets/settings`, {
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

                    isSavingTicketSettings = false;
                    if (!res.ok) {
                      showBoxAlert(ticketAlert, 'error', body.error || `儲存工單面板設定失敗（HTTP ${res.status}）`);
                      updateControlsState();
                      return;
                    }

                    ticketSettingsConfigured = true;
                    renderTicketCenterData(body, true);
                    showBoxAlert(ticketAlert, 'ok', '工單面板設定已儲存（尚未更動 Discord 面板）。如需套用至 Discord，請點擊「發布／更新面板」。');
                    updateControlsState();
                  } catch (_) {
                    if (mySelectionVersion !== selectionVersion || targetGuildId !== currentGuildId) {
                      return;
                    }
                    isSavingTicketSettings = false;
                    updateControlsState();
                    showBoxAlert(ticketAlert, 'error', '儲存工單面板設定失敗，請重試。');
                  }
                });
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
        sb.AppendLine("<html lang=\"zh-Hant\" data-theme=\"light\">");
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
                :root, html[data-theme="light"] {
                  color-scheme: light;
                  --bg: #FFF6E8;
                  --sidebar-bg: #FCEEE0;
                  --sidebar-surface: #FFF8F0;
                  --sidebar-hover: #F9E2CE;
                  --sidebar-active: #FAD6C4;
                  --sidebar-border: #E8D2BD;
                  --sidebar-text: #3D2B32;
                  --sidebar-muted: #694D57;
                  --surface: #FFFFFF;
                  --surface-muted: #F7E8D6;
                  --surface-tint: #FDEEE2;
                  --card-head-tint: #FFF5EC;
                  --border: #E7D2BE;
                  --border-strong: #C9AE98;
                  --text: #3D2B32;
                  --text-secondary: #553C45;
                  --muted: #6B4E58;
                  --peach: #F58B68;
                  --peach-soft: #FCE1D5;
                  --peach-border: #E8A68E;
                  --peach-ink: #6B2A1A;
                  --primary: #A9432C;
                  --primary-hover: #8E3622;
                  --primary-ink: #FFFFFF;
                  --primary-soft: #FDEAE2;
                  --secondary-border: #C48E7C;
                  --focus-ring: #A9432C;
                  --discord: #5865F2;
                  --discord-hover: #4752C4;
                  --sky-bg: #DCEEFF;
                  --sky-border: #9CC7F2;
                  --sky-text: #184B7A;
                  --ok-bg: #E3F5E8;
                  --ok-text: #1B5C30;
                  --ok-border: #8AC89B;
                  --warn-bg: #FFF0D6;
                  --warn-text: #754404;
                  --warn-border: #E5B567;
                  --err-bg: #FDE8E6;
                  --err-text: #8C2219;
                  --err-border: #E5A29B;
                  --neutral-bg: #EAECEF;
                  --neutral-text: #384452;
                  --neutral-border: #BFC6D0;
                  --danger: #B33124;
                  --danger-hover: #92261B;
                  --danger-ink: #FFFFFF;
                  --shadow-card: 0 2px 6px rgba(61, 43, 50, 0.05);
                }
                html[data-theme="dark"] {
                  color-scheme: dark;
                  --bg: #20191D;
                  --sidebar-bg: #1A1417;
                  --sidebar-surface: #281F24;
                  --sidebar-hover: #32262C;
                  --sidebar-active: #3F2F35;
                  --sidebar-border: #46363F;
                  --sidebar-text: #FFF1E5;
                  --sidebar-muted: #CEB7AA;
                  --surface: #30252C;
                  --surface-muted: #271E24;
                  --surface-tint: #372A32;
                  --card-head-tint: #362931;
                  --border: #4D3C47;
                  --border-strong: #6F5866;
                  --text: #FFF1E5;
                  --text-secondary: #EAD7CA;
                  --muted: #CEB7AA;
                  --peach: #F58B68;
                  --peach-soft: #432F31;
                  --peach-border: #8A5344;
                  --peach-ink: #FFD8C9;
                  --primary: #F58B68;
                  --primary-hover: #FAA284;
                  --primary-ink: #26191E;
                  --primary-soft: #432F31;
                  --secondary-border: #826470;
                  --focus-ring: #F58B68;
                  --discord: #5865F2;
                  --discord-hover: #6A76F7;
                  --sky-bg: #1D2D3D;
                  --sky-border: #385B7D;
                  --sky-text: #A3D4FF;
                  --ok-bg: #1B3326;
                  --ok-text: #93E8B2;
                  --ok-border: #316647;
                  --warn-bg: #392A17;
                  --warn-text: #FFD28D;
                  --warn-border: #785625;
                  --err-bg: #3C1F22;
                  --err-text: #FFADA8;
                  --err-border: #7D3B40;
                  --neutral-bg: #2B3038;
                  --neutral-text: #CFD9E6;
                  --neutral-border: #525C6B;
                  --danger: #F2796D;
                  --danger-hover: #F79187;
                  --danger-ink: #241619;
                  --shadow-card: 0 2px 8px rgba(0, 0, 0, 0.25);
                }
                * { box-sizing: border-box; }
                *:focus-visible {
                  outline: 3px solid var(--focus-ring);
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
                  border-bottom: 1px solid var(--border);
                  padding: 0.56rem 1.25rem;
                  display: flex;
                  flex-wrap: nowrap;
                  align-items: center;
                  justify-content: space-between;
                  gap: 0.85rem;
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
                  gap: 0.5rem;
                  font-weight: 800;
                  font-size: 1rem;
                  color: var(--text);
                  text-decoration: none;
                  letter-spacing: -0.01em;
                  white-space: nowrap;
                }
                .brand-dot {
                  width: 0.68rem;
                  height: 0.68rem;
                  border-radius: 50%;
                  background: var(--peach);
                  border: 1.5px solid var(--text);
                  flex-shrink: 0;
                }
                .role-badge {
                  display: inline-flex;
                  align-items: center;
                  padding: 0.18rem 0.62rem;
                  border-radius: 999px;
                  font-size: 0.78rem;
                  font-weight: 700;
                  background: var(--peach-soft);
                  color: var(--peach-ink);
                  border: 1px solid var(--peach-border);
                  white-space: nowrap;
                }
                .mode-tabs {
                  display: inline-flex;
                  background: var(--surface-muted);
                  padding: 0.18rem;
                  border-radius: 0.48rem;
                  border: 1px solid var(--border);
                }
                .mode-tab {
                  padding: 0.28rem 0.72rem;
                  border-radius: 0.36rem;
                  color: var(--text-secondary);
                  text-decoration: none;
                  font-size: 0.84rem;
                  font-weight: 600;
                }
                .mode-tab:hover { color: var(--text); }
                .mode-tab.active {
                  background: var(--primary);
                  color: var(--primary-ink);
                  font-weight: 700;
                }
                .guild-picker-label {
                  font-size: 0.82rem;
                  font-weight: 700;
                  color: var(--text-secondary);
                  white-space: nowrap;
                }
                .topbar-select {
                  width: 100%;
                  min-width: 185px;
                  max-width: 310px;
                  background: var(--surface);
                  color: var(--text);
                  border: 1.5px solid var(--border-strong);
                  border-radius: 999px;
                  padding: 0.34rem 0.8rem;
                  font-size: 0.86rem;
                  font-weight: 700;
                  font-family: inherit;
                }
                .theme-toggle-btn {
                  gap: 0.34rem;
                  white-space: nowrap;
                }
                .theme-icon {
                  font-size: 0.92rem;
                  line-height: 1;
                }
                .erp-shell {
                  display: flex;
                  width: 100%;
                  max-width: 100%;
                  min-height: calc(100vh - 54px);
                }
                .erp-sidebar {
                  width: 236px;
                  flex-shrink: 0;
                  background: var(--sidebar-bg);
                  color: var(--sidebar-text);
                  border-right: 1px solid var(--sidebar-border);
                  padding: 1.15rem 0.85rem;
                  display: flex;
                  flex-direction: column;
                  gap: 0.85rem;
                }
                .sidebar-brand {
                  display: flex;
                  align-items: center;
                  gap: 0.68rem;
                  padding: 0.1rem 0.35rem 0.85rem 0.35rem;
                  border-bottom: 1px solid var(--sidebar-border);
                }
                .sidebar-brand-mark {
                  width: 2.35rem;
                  height: 2.35rem;
                  border-radius: 50%;
                  background: var(--peach-soft);
                  color: var(--peach-ink);
                  border: 2px solid var(--peach);
                  font-weight: 800;
                  font-size: 0.88rem;
                  display: inline-flex;
                  align-items: center;
                  justify-content: center;
                  letter-spacing: 0.02em;
                  flex-shrink: 0;
                }
                .sidebar-brand-copy { min-width: 0; }
                .sidebar-brand-title {
                  font-weight: 800;
                  font-size: 1.22rem;
                  color: var(--sidebar-text);
                  line-height: 1.1;
                  letter-spacing: -0.01em;
                }
                .sidebar-context {
                  background: var(--sidebar-surface);
                  border: 1px solid var(--sidebar-border);
                  border-radius: 0.52rem;
                  padding: 0.62rem 0.72rem;
                }
                .sidebar-pill {
                  display: inline-block;
                  font-size: 0.73rem;
                  font-weight: 700;
                  color: var(--peach-ink);
                  background: var(--peach-soft);
                  border: 1px solid var(--peach-border);
                  padding: 0.08rem 0.5rem;
                  border-radius: 999px;
                  margin-bottom: 0.24rem;
                }
                .sidebar-context-label {
                  font-size: 0.76rem;
                  color: var(--sidebar-muted);
                  font-weight: 700;
                }
                .sidebar-context-sub {
                  font-size: 0.78rem;
                  color: var(--sidebar-muted);
                  line-height: 1.4;
                }
                .sidebar-guild-name {
                  font-weight: 700;
                  font-size: 0.88rem;
                  color: var(--sidebar-text);
                  margin-top: 0.18rem;
                  word-break: break-word;
                }
                .sidebar-nav {
                  display: flex;
                  flex-direction: column;
                  gap: 0.28rem;
                }
                .sidebar-group-label {
                  font-size: 0.74rem;
                  font-weight: 800;
                  color: var(--sidebar-muted);
                  letter-spacing: 0.04em;
                  padding: 0.55rem 0.75rem 0.15rem 0.75rem;
                }
                .sidebar-group-label:first-child {
                  padding-top: 0.15rem;
                }
                .section-stack-gap {
                  margin-top: 1.15rem;
                }
                .no-border {
                  border-bottom: none !important;
                  padding-bottom: 0 !important;
                  margin-bottom: 0 !important;
                }
                .overview-sub-line {
                  margin: 0.48rem 0 0 0;
                }
                .module-entry-card {
                  display: flex;
                  flex-direction: column;
                  justify-content: space-between;
                  gap: 0.85rem;
                }
                .exclude-checklist {
                  display: flex;
                  flex-direction: column;
                  gap: 0.38rem;
                  max-height: 220px;
                  overflow-y: auto;
                  padding: 0.62rem 0.72rem;
                  background: var(--surface);
                  border: 1.5px solid var(--border-strong);
                  border-radius: 0.52rem;
                  min-width: 0;
                  max-width: 100%;
                }
                .exclude-check-item {
                  display: flex;
                  align-items: center;
                  gap: 0.52rem;
                  padding: 0.34rem 0.48rem;
                  border-radius: 0.4rem;
                  cursor: pointer;
                  font-size: 0.88rem;
                  font-weight: 600;
                  color: var(--text);
                  min-width: 0;
                }
                .exclude-check-item:hover {
                  background: var(--surface-tint);
                }
                .exclude-check-item input[type="checkbox"] {
                  width: 1rem;
                  height: 1rem;
                  accent-color: var(--primary);
                  flex-shrink: 0;
                }
                .exclude-check-text {
                  min-width: 0;
                  overflow-wrap: anywhere;
                  word-break: break-word;
                }
                .ticket-kpi-pills {
                  display: flex;
                  align-items: center;
                  gap: 0.38rem;
                  flex-wrap: wrap;
                }
                .ticket-filter-bar {
                  display: grid;
                  grid-template-columns: repeat(auto-fit, minmax(min(100%, 210px), 1fr));
                  gap: 0.75rem;
                  padding: 0.85rem 1.15rem;
                  border-bottom: 1px solid var(--border);
                  background: var(--surface);
                }
                .ticket-filter-item { min-width: 0; }
                .ticket-filter-item .field-label { margin-bottom: 0.25rem; }
                .ticket-cat-list {
                  display: flex;
                  flex-direction: column;
                  gap: 0.65rem;
                  min-width: 0;
                }
                .ticket-cat-card {
                  background: var(--surface-tint);
                  border: 1.5px solid var(--border-strong);
                  border-radius: 0.55rem;
                  padding: 0.7rem 0.8rem;
                  display: flex;
                  flex-direction: column;
                  gap: 0.5rem;
                  min-width: 0;
                }
                .ticket-cat-row-top {
                  display: flex;
                  align-items: center;
                  gap: 0.5rem;
                  flex-wrap: wrap;
                  min-width: 0;
                }
                .ticket-cat-name-input {
                  flex: 1 1 180px;
                  min-width: 0;
                }
                .ticket-cat-toggle {
                  display: inline-flex;
                  align-items: center;
                  gap: 0.35rem;
                  font-size: 0.84rem;
                  font-weight: 700;
                  color: var(--text);
                  white-space: nowrap;
                  cursor: pointer;
                }
                .ticket-cat-toggle input[type="checkbox"] {
                  width: 0.96rem;
                  height: 0.96rem;
                  accent-color: var(--primary);
                }
                .ticket-cat-actions {
                  display: inline-flex;
                  align-items: center;
                  gap: 0.3rem;
                  flex-wrap: wrap;
                }
                .ticket-ext-link {
                  color: var(--primary);
                  font-weight: 700;
                  text-decoration: underline;
                  text-underline-offset: 2px;
                }
                .ticket-ext-link:hover {
                  color: var(--primary-hover);
                }
                .nav-item {
                  position: relative;
                  display: flex;
                  align-items: center;
                  gap: 0.55rem;
                  padding: 0.58rem 0.78rem 0.58rem 0.9rem;
                  border-radius: 0.52rem;
                  color: var(--sidebar-text);
                  text-decoration: none;
                  font-size: 0.92rem;
                  font-weight: 600;
                  border: 1px solid transparent;
                }
                .nav-dot {
                  width: 0.4rem;
                  height: 0.4rem;
                  border-radius: 999px;
                  background: var(--sidebar-muted);
                  opacity: 0.55;
                  flex-shrink: 0;
                }
                .nav-item:hover {
                  background: var(--sidebar-hover);
                }
                .nav-item.active {
                  background: var(--sidebar-active);
                  color: var(--sidebar-text);
                  border-color: var(--peach-border);
                  box-shadow: inset 4px 0 0 var(--peach);
                  font-weight: 800;
                }
                .nav-item.active .nav-dot {
                  background: var(--peach);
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
                  margin: 3.4rem auto;
                  padding: 0 1.25rem;
                }
                .erp-card {
                  background: var(--surface);
                  border: 1px solid var(--border);
                  border-radius: 0.72rem;
                  padding: 1.15rem 1.25rem;
                  margin-bottom: 1rem;
                  min-width: 0;
                  max-width: 100%;
                  box-shadow: var(--shadow-card);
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
                  background: var(--card-head-tint);
                }
                .table-card-header h2 { margin: 0; }
                .login-card {
                  text-align: center;
                  padding: 2rem 1.65rem;
                  border-top: 4px solid var(--peach);
                }
                .login-brand-mark {
                  width: 3rem;
                  height: 3rem;
                  border-radius: 50%;
                  background: var(--peach-soft);
                  color: var(--peach-ink);
                  border: 2px solid var(--peach);
                  font-weight: 800;
                  font-size: 1.05rem;
                  display: flex;
                  align-items: center;
                  justify-content: center;
                  margin: 0 auto 0.65rem auto;
                }
                h1 { margin: 0; font-size: 1.42rem; font-weight: 800; line-height: 1.28; letter-spacing: -0.01em; color: var(--text); }
                h2 { margin: 0; font-size: 1.06rem; font-weight: 800; line-height: 1.35; color: var(--text); }
                .muted { color: var(--muted); }
                .small { font-size: 0.82rem; }
                .mono {
                  font-family: ui-monospace, SFMono-Regular, Consolas, monospace;
                  font-variant-numeric: tabular-nums;
                }
                .breadcrumb { margin-bottom: 0.3rem; font-weight: 600; }
                .heading-bar-row, .server-title-row {
                  display: flex;
                  align-items: center;
                  gap: 0.58rem;
                  flex-wrap: wrap;
                }
                .heading-accent {
                  width: 0.36rem;
                  height: 1.55rem;
                  border-radius: 999px;
                  background: var(--peach);
                  flex-shrink: 0;
                }
                .server-page-heading { margin-bottom: 0.75rem; }
                /* Sky-blue Connection / Context Status Banner */
                .conn-banner {
                  display: flex;
                  align-items: center;
                  gap: 0.5rem;
                  flex-wrap: wrap;
                  padding: 0.62rem 0.95rem;
                  border-radius: 0.6rem;
                  font-size: 0.88rem;
                  font-weight: 700;
                  margin-bottom: 1rem;
                  border: 1px solid transparent;
                }
                .conn-banner-sky {
                  background: var(--sky-bg);
                  border-color: var(--sky-border);
                  color: var(--sky-text);
                }
                .conn-banner-err {
                  background: var(--err-bg);
                  border-color: var(--err-border);
                  color: var(--err-text);
                }
                .conn-banner-neutral {
                  background: var(--neutral-bg);
                  border-color: var(--neutral-border);
                  color: var(--neutral-text);
                }
                .conn-banner-dot {
                  width: 0.52rem;
                  height: 0.52rem;
                  border-radius: 999px;
                  background: currentColor;
                  flex-shrink: 0;
                }
                .conn-banner-sep { opacity: 0.65; }
                .page-header, .section-header, .erp-section-header {
                  display: flex;
                  align-items: center;
                  justify-content: space-between;
                  gap: 0.85rem;
                  flex-wrap: wrap;
                  margin-bottom: 0.95rem;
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
                  margin-bottom: 0.85rem;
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
                  border-top: 3px solid var(--peach);
                  display: flex;
                  flex-direction: column;
                  justify-content: space-between;
                }
                .card-eyebrow {
                  font-size: 0.77rem;
                  font-weight: 800;
                  color: var(--text-secondary);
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
                  font-weight: 800;
                  color: var(--text);
                  margin: 0.22rem 0 0.32rem 0;
                  word-break: break-word;
                }
                .owner-secondary-card {
                  margin-bottom: 0;
                  background: var(--surface-tint);
                  border-top: 3px solid var(--primary);
                  display: flex;
                  flex-direction: column;
                  justify-content: space-between;
                  gap: 0.85rem;
                }
                .secondary-stat-number {
                  font-size: 1.72rem;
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
                  grid-template-columns: minmax(0, 1.6fr) minmax(265px, 1fr);
                  gap: 1.15rem;
                  align-items: start;
                }
                .welcome-main-card {
                  margin-bottom: 0;
                  padding: 0;
                  overflow: hidden;
                }
                .card-tint-header {
                  padding: 0.95rem 1.25rem;
                  background: var(--card-head-tint);
                  border-bottom: 1px solid var(--border);
                }
                .card-body-padded {
                  padding: 1.15rem 1.25rem;
                }
                .welcome-side-card {
                  margin-bottom: 0;
                  background: var(--surface-tint);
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
                  padding: 0.36rem 0.6rem;
                  background: var(--surface);
                  border: 1px solid var(--border);
                  border-radius: 0.45rem;
                  font-size: 0.86rem;
                }
                .meta-row dt {
                  color: var(--muted);
                  font-weight: 700;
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
                  padding: 0.18rem 0.6rem;
                  border-radius: 999px;
                  font-size: 0.79rem;
                  font-weight: 700;
                  border: 1px solid transparent;
                  line-height: 1.35;
                }
                .badge-lg {
                  font-size: 0.88rem;
                  padding: 0.24rem 0.74rem;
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
                  padding: 0.5rem 1.05rem;
                  border-radius: 0.52rem;
                  border: 1.5px solid transparent;
                  font-size: 0.89rem;
                  font-weight: 700;
                  cursor: pointer;
                  text-decoration: none;
                  font-family: inherit;
                  line-height: 1.3;
                }
                .btn-icon { width: 1.08rem; height: 1.08rem; flex-shrink: 0; }
                .btn-sm { padding: 0.34rem 0.68rem; font-size: 0.82rem; }
                .btn:disabled { opacity: 0.52; cursor: not-allowed; }
                .btn-primary { background: var(--primary); color: var(--primary-ink); }
                .btn-primary:hover:not(:disabled) { background: var(--primary-hover); }
                .btn-discord { background: var(--discord); color: #FFFFFF; padding: 0.58rem 1.2rem; }
                .btn-discord:hover:not(:disabled) { background: var(--discord-hover); }
                .btn-secondary {
                  background: var(--surface);
                  color: var(--text);
                  border-color: var(--secondary-border);
                }
                .btn-secondary:hover:not(:disabled) { background: var(--surface-muted); }
                .btn-danger { background: var(--danger); color: var(--danger-ink); }
                .btn-danger:hover:not(:disabled) { background: var(--danger-hover); }
                .page-actions, .actions-inline { display: flex; align-items: center; gap: 0.5rem; flex-wrap: wrap; }
                .alert {
                  padding: 0.68rem 0.95rem;
                  border-radius: 0.52rem;
                  margin: 0 0 0.95rem 0;
                  font-size: 0.88rem;
                  font-weight: 700;
                  border: 1px solid transparent;
                }
                .alert-error { background: var(--err-bg); color: var(--err-text); border-color: var(--err-border); }
                .alert-warn { background: var(--warn-bg); color: var(--warn-text); border-color: var(--warn-border); }
                .alert-ok { background: var(--ok-bg); color: var(--ok-text); border-color: var(--ok-border); }
                .summary-box {
                  background: var(--surface);
                  border: 1px solid var(--border);
                  border-radius: 0.5rem;
                  padding: 0.72rem 0.88rem;
                  font-size: 0.88rem;
                  color: var(--text);
                  min-width: 0;
                  max-width: 100%;
                  overflow-wrap: anywhere;
                  word-break: break-word;
                }
                .form-group { margin-bottom: 0.95rem; min-width: 0; max-width: 100%; }
                .field-label { display: block; font-weight: 700; margin-bottom: 0.35rem; font-size: 0.89rem; color: var(--text); }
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
                  border: 1.5px solid var(--border-strong);
                  border-radius: 0.5rem;
                  padding: 0.52rem 0.72rem;
                  font-size: 0.92rem;
                  font-family: inherit;
                  text-overflow: ellipsis;
                }
                .input:focus {
                  border-color: var(--focus-ring);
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
                  border: 1.5px solid var(--border-strong);
                  border-radius: 0.52rem;
                  background: var(--surface);
                  cursor: pointer;
                  min-width: 0;
                }
                .radio-card:has(input:checked) {
                  border-color: var(--peach);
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
                  border-bottom: 2px solid var(--border-strong);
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
                  font-weight: 700;
                  min-width: 200px;
                }
                .mobile-nav-toggle { display: none; }
                .sidebar-backdrop {
                  position: fixed;
                  inset: 0;
                  background: rgba(32, 25, 29, 0.52);
                  z-index: 35;
                }
                .modal-backdrop {
                  position: fixed;
                  inset: 0;
                  background: rgba(32, 25, 29, 0.56);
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
                    border-radius: 0.5rem;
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
                    box-shadow: 0 10px 28px rgba(32, 25, 29, 0.38);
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
                  .welcome-main-card, .erp-card-table { padding: 0; }
                  .card-tint-header, .card-body-padded, .ticket-filter-bar { padding: 0.9rem; }
                  .actions .btn { flex: 1 1 auto; min-height: 2.4rem; }
                }
              </style>
            </head>
            <body>
            """);
    }

    private static void AppendTopBar(
        StringBuilder sb,
        string? userDisplay,
        string? roleLabel,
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
        if (!string.IsNullOrWhiteSpace(roleLabel))
        {
            sb.AppendLine($"""    <span class="role-badge" id="current-role-badge">{Encode(roleLabel)}</span>""");
        }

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
                    <span class="sr-only" id="topbar-active-guild">未選擇</span>
                  </div>
                """);
        }

        sb.AppendLine("""  <div class="topbar-right">""");
        sb.AppendLine("""    <button type="button" class="btn btn-secondary btn-sm theme-toggle-btn" id="theme-toggle-btn" aria-pressed="false" aria-label="切換淺色或深色主題（目前：淺色模式）"><span class="theme-icon" id="theme-toggle-icon" aria-hidden="true">☀</span><span id="theme-toggle-label">淺色</span></button>""");
        if (!string.IsNullOrWhiteSpace(userDisplay))
        {
            sb.AppendLine($"""    <span class="muted small" id="current-account-label">{Encode(userDisplay)}</span>""");
            sb.AppendLine("""    <form method="post" action="/auth/logout" style="margin:0;">""");
            if (!string.IsNullOrWhiteSpace(csrfToken))
            {
                sb.AppendLine($"""      <input type="hidden" name="__RequestVerificationToken" value="{Encode(csrfToken)}" />""");
            }
            sb.AppendLine("""      <button type="submit" class="btn btn-secondary btn-sm">登出</button>""");
            sb.AppendLine("""    </form>""");
        }
        sb.AppendLine("""  </div>""");
        sb.AppendLine("""</header>""");
    }

    private static string Encode(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);
}
