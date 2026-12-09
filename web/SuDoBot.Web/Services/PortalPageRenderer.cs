using System.Net;
using System.Text;
using SuDoBot.Web.Models;

namespace SuDoBot.Web.Services;

public static class PortalPageRenderer
{
    public static string RenderLoginPage(bool oauthConfigured, string? errorMessage = null)
    {
        var sb = new StringBuilder();
        AppendHtmlHeader(sb, "登入 - SuDo_bot 網頁管理端", csrfToken: null);
        sb.AppendLine("""
            <main class="container narrow">
              <section class="card hero-card">
                <div class="brand-badge">SuDo_bot Portal</div>
                <h1>SuDo_bot 網頁管理端</h1>
                <p class="muted">請使用 Discord 帳號登入。系統將依您的帳號資格顯示伺服器管理介面或 Bot 擁有者後台。</p>
            """);

        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            sb.AppendLine($"""<div class="alert alert-error">{Encode(errorMessage)}</div>""");
        }

        if (!oauthConfigured)
        {
            sb.AppendLine("""
                <div class="alert alert-warn">
                  尚未設定伺服器端 Discord OAuth2 憑證（<code>DISCORD_CLIENT_ID</code> 與 <code>DISCORD_CLIENT_SECRET</code>）。請先於環境變數或設定檔完成設定後重新啟動網頁端。
                </div>
                """);
        }
        else
        {
            sb.AppendLine("""
                <div class="actions">
                  <a class="btn btn-primary" href="/auth/login">使用 Discord 帳號登入</a>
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
        AppendHtmlHeader(sb, $"{title} - SuDo_bot 網頁管理端", csrfToken);
        if (isAuthenticated)
        {
            AppendTopNav(sb, username ?? string.Empty, isOwner: false, hasManageableGuilds: false, activeMode: string.Empty, csrfToken);
        }

        sb.AppendLine($"""
            <main class="container narrow">
              <section class="card">
                <h1>{Encode(title)}</h1>
                <div class="alert alert-error">{Encode(message)}</div>
                <div class="actions">
                  <a class="btn btn-secondary" href="/">返回首頁</a>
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
        AppendHtmlHeader(sb, "無可管理的伺服器 - SuDo_bot 網頁管理端", csrfToken);
        AppendTopNav(sb, $"{username} ({userId})", isOwner: false, hasManageableGuilds: false, activeMode: string.Empty, csrfToken);

        sb.AppendLine("""
            <main class="container narrow">
              <section class="card">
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
        string csrfToken)
    {
        var sb = new StringBuilder();
        AppendHtmlHeader(sb, "Bot 擁有者後台 - SuDo_bot 網頁管理端", csrfToken);
        AppendTopNav(sb, $"{username} ({userId})", isOwner: true, hasManageableGuilds, activeMode: "owner", csrfToken);

        var statusClass = dashboard.ConnectionStatus switch
        {
            "已連線" => "badge-ok",
            "離線" => "badge-err",
            _ => "badge-neutral"
        };

        sb.AppendLine($"""
            <main class="container">
              <div class="page-header">
                <div>
                  <h1>Bot 擁有者後台 <span class="badge badge-readonly">唯讀</span></h1>
                  <p class="muted">檢視 SuDo_bot 連線狀態、已加入的伺服器清單與近期設定套用失敗紀錄。</p>
                </div>
                <button type="button" class="btn btn-secondary" id="refresh-owner-btn">重新整理</button>
              </div>

              <section class="grid-two">
                <div class="card">
                  <div class="stat-label">Bot 連線狀態</div>
                  <div class="stat-value"><span id="owner-conn-status" class="badge {statusClass}">{Encode(dashboard.ConnectionStatus)}</span></div>
                  <div class="muted small" id="owner-bot-tag">{(string.IsNullOrWhiteSpace(dashboard.BotTag) ? "" : $"Bot 帳號：{Encode(dashboard.BotTag)}")}</div>
                </div>
                <div class="card">
                  <div class="stat-label">最後回報時間</div>
                  <div class="stat-value mono" id="owner-last-heartbeat">{Encode(dashboard.LastHeartbeatDisplay)}</div>
                </div>
              </section>

              <section class="card">
                <h2>已加入的伺服器清單（共 <span id="owner-guild-count">{dashboard.JoinedGuilds.Count}</span> 個）</h2>
                <div class="table-wrap">
                  <table>
                    <thead>
                      <tr>
                        <th>伺服器名稱</th>
                        <th>伺服器 ID</th>
                        <th>成員數</th>
                      </tr>
                    </thead>
                    <tbody id="owner-guilds-tbody">
            """);

        if (dashboard.JoinedGuilds.Count == 0)
        {
            sb.AppendLine("""<tr><td colspan="3" class="muted">目前尚無伺服器資料（等待 Bot 回報或尚未加入伺服器）。</td></tr>""");
        }
        else
        {
            foreach (var g in dashboard.JoinedGuilds)
            {
                sb.AppendLine($"""
                    <tr>
                      <td>{Encode(g.Name)}</td>
                      <td class="mono">{Encode(g.Id)}</td>
                      <td>{g.MemberCount}</td>
                    </tr>
                    """);
            }
        }

        sb.AppendLine("""
                    </tbody>
                  </table>
                </div>
              </section>

              <section class="card">
                <h2>近期設定套用失敗紀錄</h2>
                <div class="table-wrap">
                  <table>
                    <thead>
                      <tr>
                        <th>時間</th>
                        <th>目標伺服器</th>
                        <th>版本</th>
                        <th>失敗原因</th>
                      </tr>
                    </thead>
                    <tbody id="owner-failures-tbody">
            """);

        if (dashboard.RecentFailures.Count == 0)
        {
            sb.AppendLine("""<tr><td colspan="4" class="muted">目前沒有設定套用失敗紀錄。</td></tr>""");
        }
        else
        {
            foreach (var f in dashboard.RecentFailures)
            {
                var verText = f.Version.HasValue ? $"v{f.Version.Value}" : "-";
                sb.AppendLine($"""
                    <tr>
                      <td class="mono">{Encode(f.TimestampDisplay)}</td>
                      <td>{Encode(f.GuildName)} <span class="muted mono">({Encode(f.GuildId)})</span></td>
                      <td class="mono">{Encode(verText)}</td>
                      <td>{Encode(f.Reason)}</td>
                    </tr>
                    """);
            }
        }

        sb.AppendLine("""
                    </tbody>
                  </table>
                </div>
              </section>
            </main>
            <script>
            (function () {
              const btn = document.getElementById('refresh-owner-btn');
              if (!btn) return;
              function esc(s) {
                const d = document.createElement('div');
                d.textContent = s ?? '';
                return d.innerHTML;
              }
              btn.addEventListener('click', async () => {
                btn.disabled = true;
                try {
                  const res = await fetch('/api/owner/dashboard', { headers: { 'Accept': 'application/json' } });
                  if (!res.ok) {
                    alert('無法重新整理擁有者後台資料（HTTP ' + res.status + '）');
                    return;
                  }
                  const data = await res.json();
                  const statusEl = document.getElementById('owner-conn-status');
                  statusEl.textContent = data.connectionStatus;
                  statusEl.className = 'badge ' + (data.connectionStatus === '已連線' ? 'badge-ok' : (data.connectionStatus === '離線' ? 'badge-err' : 'badge-neutral'));
                  document.getElementById('owner-last-heartbeat').textContent = data.lastHeartbeatDisplay;
                  document.getElementById('owner-bot-tag').textContent = data.botTag ? ('Bot 帳號：' + data.botTag) : '';
                  document.getElementById('owner-guild-count').textContent = String((data.joinedGuilds || []).length);

                  const gBody = document.getElementById('owner-guilds-tbody');
                  if (!data.joinedGuilds || data.joinedGuilds.length === 0) {
                    gBody.innerHTML = '<tr><td colspan="3" class="muted">目前尚無伺服器資料（等待 Bot 回報或尚未加入伺服器）。</td></tr>';
                  } else {
                    gBody.innerHTML = data.joinedGuilds.map(g =>
                      `<tr><td>${esc(g.name)}</td><td class="mono">${esc(g.id)}</td><td>${Number(g.memberCount) || 0}</td></tr>`
                    ).join('');
                  }

                  const fBody = document.getElementById('owner-failures-tbody');
                  if (!data.recentFailures || data.recentFailures.length === 0) {
                    fBody.innerHTML = '<tr><td colspan="4" class="muted">目前沒有設定套用失敗紀錄。</td></tr>';
                  } else {
                    fBody.innerHTML = data.recentFailures.map(f =>
                      `<tr><td class="mono">${esc(f.timestampDisplay)}</td><td>${esc(f.guildName)} <span class="muted mono">(${esc(f.guildId)})</span></td><td class="mono">${f.version != null ? ('v' + f.version) : '-'}</td><td>${esc(f.reason)}</td></tr>`
                    ).join('');
                  }
                } finally {
                  btn.disabled = false;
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
        string csrfToken)
    {
        var sb = new StringBuilder();
        AppendHtmlHeader(sb, "伺服器管理介面 - SuDo_bot 網頁管理端", csrfToken);
        AppendTopNav(sb, $"{username} ({userId})", isOwner, hasManageableGuilds: guilds.Count > 0, activeMode: "server", csrfToken);

        sb.AppendLine("""<main class="container">""");
        sb.AppendLine("""
              <div class="page-header">
                <div>
                  <h1>伺服器管理介面</h1>
                  <p class="muted">請先選取您具備管理資格的 Discord 伺服器，再讀取或修改該伺服器的歡迎訊息與歡迎頻道。</p>
                </div>
              </div>
            """);

        if (guilds.Count == 0)
        {
            sb.AppendLine("""
                <section class="card">
                  <h2>無可管理的伺服器</h2>
                  <p class="muted">您目前沒有具備管理資格（伺服器擁有者或 <code>Administrator</code>）且已安裝 SuDo_bot 的伺服器。</p>
                </section>
                </main></body></html>
                """);
            return sb.ToString();
        }

        sb.AppendLine("""
              <section class="card">
                <label class="field-label" for="guild-select">選取伺服器</label>
                <select id="guild-select" class="input">
                  <option value="">-- 請選擇要管理的伺服器 --</option>
            """);

        foreach (var g in guilds)
        {
            sb.AppendLine($"""  <option value="{Encode(g.Id)}" data-guild-name="{Encode(g.Name)}">{Encode(g.Name)} ({Encode(g.Id)}) — {Encode(g.RoleLabel)}</option>""");
        }

        sb.AppendLine("""
                </select>
              </section>

              <section id="guild-settings-panel" class="card hidden">
                <div class="panel-header">
                  <div>
                    <h2 id="panel-guild-title">伺服器歡迎設定</h2>
                    <div class="muted small">最新狀態：<span id="apply-status-badge" class="badge badge-neutral">-</span> <span id="apply-version-label" class="mono"></span></div>
                  </div>
                  <button type="button" class="btn btn-secondary" id="reload-guild-btn">重新讀取</button>
                </div>

                <div id="ui-alert" class="alert hidden"></div>
                <div id="failure-box" class="alert alert-error hidden"></div>

                <div id="applied-summary" class="summary-box">
                  <strong>目前 Bot 生效設定：</strong>
                  <span id="applied-summary-text">尚未設定</span>
                </div>

                <form id="welcome-form">
                  <div class="form-group">
                    <label class="field-label">歡迎訊息開關</label>
                    <div class="radio-row">
                      <label><input type="radio" name="welcome-enabled" id="enabled-true" value="true" checked> 啟用歡迎訊息</label>
                      <label><input type="radio" name="welcome-enabled" id="enabled-false" value="false"> 停用／不發送</label>
                    </div>
                  </div>

                  <div id="welcome-fields">
                    <div class="form-group">
                      <label class="field-label" for="channel-select">歡迎頻道（僅列出 Bot 可發送訊息的文字頻道）</label>
                      <select id="channel-select" class="input"></select>
                    </div>

                    <div class="form-group">
                      <label class="field-label" for="welcome-message">歡迎訊息內容</label>
                      <textarea id="welcome-message" class="input" rows="4" maxlength="2000" placeholder="Welcome {user}!"></textarea>
                      <div class="muted small">可用佔位符：<code>{user}</code> 會替換為提及新成員（<code>&lt;@成員ID&gt;</code>），<code>{server}</code> 會替換為伺服器名稱。上限 2000 字元。</div>
                    </div>
                  </div>

                  <div class="actions">
                    <button type="submit" class="btn btn-primary" id="save-welcome-btn" disabled>儲存變更</button>
                  </div>
                </form>
              </section>
            </main>

            <script>
            (function () {
              const csrfToken = document.querySelector('meta[name="csrf-token"]')?.getAttribute('content') || '';
              const guildSelect = document.getElementById('guild-select');
              const panel = document.getElementById('guild-settings-panel');
              const panelTitle = document.getElementById('panel-guild-title');
              const statusBadge = document.getElementById('apply-status-badge');
              const versionLabel = document.getElementById('apply-version-label');
              const uiAlert = document.getElementById('ui-alert');
              const failureBox = document.getElementById('failure-box');
              const appliedSummaryText = document.getElementById('applied-summary-text');
              const enabledTrue = document.getElementById('enabled-true');
              const enabledFalse = document.getElementById('enabled-false');
              const welcomeFields = document.getElementById('welcome-fields');
              const channelSelect = document.getElementById('channel-select');
              const messageInput = document.getElementById('welcome-message');
              const form = document.getElementById('welcome-form');
              const saveBtn = document.getElementById('save-welcome-btn');
              const reloadBtn = document.getElementById('reload-guild-btn');

              let currentGuildId = '';
              let loadedGuildId = '';
              let selectionVersion = 0;
              let latestRequestSeq = 0;
              let isLoadingForm = false;
              let isSaving = false;
              let activeFetchController = null;
              let pollTimer = null;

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

              function getSelectedGuildName(guildId) {
                const opts = guildSelect.options || guildSelect.children || [];
                for (let i = 0; i < opts.length; i++) {
                  const opt = opts[i];
                  if (opt && opt.value === guildId) {
                    const attrName = typeof opt.getAttribute === 'function' ? opt.getAttribute('data-guild-name') : null;
                    if (attrName) return attrName;
                  }
                }
                return '';
              }

              function renderLoadingState(guildId) {
                const gName = getSelectedGuildName(guildId);
                panelTitle.textContent = gName
                  ? `載入 ${gName} (${guildId}) 設定中...`
                  : `載入伺服器 (${guildId}) 設定中...`;
                statusBadge.textContent = '載入中';
                statusBadge.className = 'badge badge-neutral';
                versionLabel.textContent = '';
                failureBox.className = 'alert alert-error hidden';
                failureBox.textContent = '';
                appliedSummaryText.textContent = '載入中...';
                channelSelect.innerHTML = '';
                messageInput.value = '';
                panel.classList.remove('hidden');
              }

              function renderReadFailureState(guildId, alertMessage) {
                stopPolling();
                isLoadingForm = false;
                loadedGuildId = '';
                const gName = getSelectedGuildName(guildId);
                panelTitle.textContent = gName
                  ? `${gName} (${guildId}) — 歡迎設定`
                  : `伺服器 (${guildId}) — 歡迎設定`;
                statusBadge.textContent = '暫時無法讀取設定';
                statusBadge.className = 'badge badge-err';
                versionLabel.textContent = '';
                failureBox.className = 'alert alert-error hidden';
                failureBox.textContent = '';
                appliedSummaryText.textContent = '無法確認';
                channelSelect.innerHTML = '';
                messageInput.value = '';
                panel.classList.remove('hidden');
                updateControlsState();
                showAlert('error', alertMessage);
              }

              function updateControlsState() {
                const readyForEdit = Boolean(currentGuildId) && loadedGuildId === currentGuildId && !isLoadingForm && !isSaving;
                saveBtn.disabled = !readyForEdit;
                reloadBtn.disabled = !currentGuildId || isLoadingForm || isSaving;
                enabledTrue.disabled = !readyForEdit;
                enabledFalse.disabled = !readyForEdit;
                messageInput.disabled = !readyForEdit;
                const enabled = enabledTrue.checked;
                welcomeFields.style.opacity = enabled ? '1' : '0.55';
                channelSelect.disabled = !readyForEdit || !enabled;
              }

              function syncEnabledVisibility() {
                updateControlsState();
              }

              enabledTrue.addEventListener('change', syncEnabledVisibility);
              enabledFalse.addEventListener('change', syncEnabledVisibility);

              function renderGuildData(data, populateForm) {
                panelTitle.textContent = `${data.guildName} (${data.guildId}) — 歡迎設定`;

                const statusText = data.currentStatusText || '尚未設定';
                statusBadge.textContent = statusText;
                statusBadge.className = 'badge ' + (
                  statusText === '已套用' ? 'badge-ok' :
                  statusText === '等待套用' ? 'badge-warn' :
                  statusText === '套用失敗' ? 'badge-err' : 'badge-neutral'
                );

                if (data.latestAttempt) {
                  versionLabel.textContent = `(版本 v${data.latestAttempt.version}，更新於 ${data.latestAttempt.updatedAtDisplay})`;
                } else {
                  versionLabel.textContent = '';
                }

                if (data.latestAttempt && data.latestAttempt.status === 'Failed') {
                  failureBox.className = 'alert alert-error';
                  failureBox.textContent = `套用失敗（v${data.latestAttempt.version}）：${data.latestAttempt.failureReason || '未知錯誤'}。系統已保留先前可用的設定。`;
                } else {
                  failureBox.className = 'alert alert-error hidden';
                  failureBox.textContent = '';
                }

                if (data.appliedConfig) {
                  const ac = data.appliedConfig;
                  if (!ac.enabled) {
                    appliedSummaryText.textContent = `已停用歡迎訊息（v${ac.version}，生效於 ${ac.updatedAtDisplay}）`;
                  } else {
                    const chDisplay = ac.channelName ? `#${ac.channelName} (${ac.channelId})` : ac.channelId;
                    appliedSummaryText.textContent = `啟用中｜頻道：${chDisplay}｜訊息：「${ac.welcomeMessage}」（v${ac.version}，生效於 ${ac.updatedAtDisplay}）`;
                  }
                } else {
                  appliedSummaryText.textContent = '尚未設定（初次設定，設定完成並儲存後將交由 Bot 套用）';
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
                  syncEnabledVisibility();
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
                  }
                } finally {
                  if (activeFetchController === controller) {
                    activeFetchController = null;
                  }
                }
              }

              guildSelect.addEventListener('change', () => {
                selectionVersion++;
                latestRequestSeq++;
                stopPolling();
                cancelInFlightFetch();
                showAlert('', '');
                currentGuildId = guildSelect.value || '';
                loadedGuildId = '';
                isLoadingForm = false;
                isSaving = false;

                if (!currentGuildId) {
                  panel.classList.add('hidden');
                  updateControlsState();
                  return;
                }

                renderLoadingState(currentGuildId);
                loadGuildWelcome(currentGuildId, true);
              });

              reloadBtn.addEventListener('click', () => {
                showAlert('', '');
                if (currentGuildId && !isSaving) {
                  renderLoadingState(currentGuildId);
                  loadGuildWelcome(currentGuildId, true);
                }
              });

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
                  showAlert('ok', '設定已送出，等待 Bot 確認套用中。');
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
                  --bg: #0f172a;
                  --surface: #1e293b;
                  --surface-2: #273549;
                  --border: #334155;
                  --text: #f8fafc;
                  --muted: #94a3b8;
                  --primary: #5865f2;
                  --primary-hover: #4752c4;
                  --ok-bg: rgba(34, 197, 94, 0.16);
                  --ok-text: #86efac;
                  --warn-bg: rgba(234, 179, 8, 0.18);
                  --warn-text: #fde047;
                  --err-bg: rgba(239, 68, 68, 0.18);
                  --err-text: #fca5a5;
                }
                * { box-sizing: border-box; }
                body {
                  margin: 0;
                  font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", "Microsoft JhengHei", sans-serif;
                  background: var(--bg);
                  color: var(--text);
                  line-height: 1.55;
                }
                .topbar {
                  background: var(--surface);
                  border-bottom: 1px solid var(--border);
                  padding: 0.75rem 1.5rem;
                  display: flex;
                  flex-wrap: wrap;
                  align-items: center;
                  justify-content: space-between;
                  gap: 1rem;
                }
                .topbar-left, .topbar-right {
                  display: flex;
                  align-items: center;
                  gap: 0.75rem;
                  flex-wrap: wrap;
                }
                .brand { font-weight: 700; font-size: 1.05rem; color: var(--text); text-decoration: none; }
                .mode-tabs { display: inline-flex; background: var(--bg); padding: 0.2rem; border-radius: 0.5rem; border: 1px solid var(--border); }
                .mode-tab {
                  padding: 0.35rem 0.8rem;
                  border-radius: 0.38rem;
                  color: var(--muted);
                  text-decoration: none;
                  font-size: 0.9rem;
                }
                .mode-tab.active { background: var(--primary); color: #fff; font-weight: 600; }
                .container { max-width: 980px; margin: 1.75rem auto; padding: 0 1.25rem; }
                .container.narrow { max-width: 620px; margin-top: 3.5rem; }
                .card {
                  background: var(--surface);
                  border: 1px solid var(--border);
                  border-radius: 0.75rem;
                  padding: 1.35rem 1.5rem;
                  margin-bottom: 1.25rem;
                }
                .hero-card { text-align: center; padding: 2.25rem 1.75rem; }
                .brand-badge {
                  display: inline-block;
                  padding: 0.25rem 0.65rem;
                  border-radius: 999px;
                  background: rgba(88, 101, 242, 0.2);
                  color: #a5b4fc;
                  font-size: 0.8rem;
                  font-weight: 600;
                  margin-bottom: 0.5rem;
                }
                h1 { margin: 0 0 0.4rem 0; font-size: 1.5rem; }
                h2 { margin: 0 0 0.85rem 0; font-size: 1.15rem; }
                .muted { color: var(--muted); }
                .small { font-size: 0.86rem; }
                .mono { font-family: ui-monospace, SFMono-Regular, Consolas, monospace; }
                .page-header, .panel-header {
                  display: flex;
                  align-items: flex-start;
                  justify-content: space-between;
                  gap: 1rem;
                  margin-bottom: 1rem;
                }
                .grid-two {
                  display: grid;
                  grid-template-columns: repeat(auto-fit, minmax(260px, 1fr));
                  gap: 1rem;
                }
                .stat-label { color: var(--muted); font-size: 0.88rem; margin-bottom: 0.4rem; }
                .stat-value { font-size: 1.25rem; font-weight: 700; }
                .badge {
                  display: inline-block;
                  padding: 0.2rem 0.6rem;
                  border-radius: 999px;
                  font-size: 0.82rem;
                  font-weight: 600;
                }
                .badge-ok { background: var(--ok-bg); color: var(--ok-text); }
                .badge-warn { background: var(--warn-bg); color: var(--warn-text); }
                .badge-err { background: var(--err-bg); color: var(--err-text); }
                .badge-neutral { background: var(--surface-2); color: var(--muted); }
                .badge-readonly { background: rgba(148, 163, 184, 0.2); color: #cbd5e1; margin-left: 0.4rem; vertical-align: middle; }
                .btn {
                  display: inline-flex;
                  align-items: center;
                  justify-content: center;
                  padding: 0.52rem 1.05rem;
                  border-radius: 0.5rem;
                  border: 1px solid transparent;
                  font-size: 0.92rem;
                  font-weight: 600;
                  cursor: pointer;
                  text-decoration: none;
                }
                .btn:disabled { opacity: 0.6; cursor: not-allowed; }
                .btn-primary { background: var(--primary); color: #fff; }
                .btn-primary:hover:not(:disabled) { background: var(--primary-hover); }
                .btn-secondary { background: var(--surface-2); color: var(--text); border-color: var(--border); }
                .btn-secondary:hover:not(:disabled) { background: #334155; }
                .alert {
                  padding: 0.75rem 1rem;
                  border-radius: 0.5rem;
                  margin: 0.75rem 0;
                  font-size: 0.92rem;
                }
                .alert-error { background: var(--err-bg); color: var(--err-text); border: 1px solid rgba(239, 68, 68, 0.35); }
                .alert-warn { background: var(--warn-bg); color: var(--warn-text); border: 1px solid rgba(234, 179, 8, 0.35); }
                .alert-ok { background: var(--ok-bg); color: var(--ok-text); border: 1px solid rgba(34, 197, 94, 0.35); }
                .summary-box {
                  background: var(--surface-2);
                  border: 1px solid var(--border);
                  border-radius: 0.5rem;
                  padding: 0.75rem 1rem;
                  margin: 0.85rem 0 1.15rem 0;
                  font-size: 0.92rem;
                }
                .form-group { margin-bottom: 1rem; }
                .field-label { display: block; font-weight: 600; margin-bottom: 0.4rem; font-size: 0.92rem; }
                .input {
                  width: 100%;
                  background: var(--bg);
                  color: var(--text);
                  border: 1px solid var(--border);
                  border-radius: 0.5rem;
                  padding: 0.58rem 0.75rem;
                  font-size: 0.95rem;
                  font-family: inherit;
                }
                .radio-row { display: flex; gap: 1.5rem; flex-wrap: wrap; }
                .actions { margin-top: 1.15rem; display: flex; gap: 0.75rem; justify-content: flex-start; }
                .hero-card .actions { justify-content: center; }
                .table-wrap { overflow-x: auto; }
                table { width: 100%; border-collapse: collapse; font-size: 0.92rem; }
                th, td { text-align: left; padding: 0.65rem 0.75rem; border-bottom: 1px solid var(--border); }
                th { color: var(--muted); font-weight: 600; }
                .hidden { display: none !important; }
                code { background: rgba(15, 23, 42, 0.65); padding: 0.1rem 0.35rem; border-radius: 0.25rem; }
              </style>
            </head>
            <body>
            """);
    }

    private static void AppendTopNav(
        StringBuilder sb,
        string userDisplay,
        bool isOwner,
        bool hasManageableGuilds,
        string activeMode,
        string? csrfToken)
    {
        sb.AppendLine("""<header class="topbar">""");
        sb.AppendLine("""  <div class="topbar-left">""");
        sb.AppendLine("""    <a class="brand" href="/">SuDo_bot 網頁管理端</a>""");

        if (isOwner && hasManageableGuilds)
        {
            var serverClass = activeMode == "server" ? "mode-tab active" : "mode-tab";
            var ownerClass = activeMode == "owner" ? "mode-tab active" : "mode-tab";
            sb.AppendLine($"""
                    <nav class="mode-tabs" aria-label="模式切換">
                      <a class="{serverClass}" href="/?mode=server">伺服器管理介面</a>
                      <a class="{ownerClass}" href="/?mode=owner">Bot 擁有者後台</a>
                    </nav>
                """);
        }
        else if (isOwner)
        {
            sb.AppendLine("""<span class="badge badge-neutral">Bot 擁有者模式</span>""");
        }
        else if (hasManageableGuilds)
        {
            sb.AppendLine("""<span class="badge badge-neutral">伺服器管理者模式</span>""");
        }

        sb.AppendLine("""  </div>""");
        sb.AppendLine("""  <div class="topbar-right">""");
        sb.AppendLine($"""    <span class="muted small">{Encode(userDisplay)}</span>""");
        sb.AppendLine("""    <form method="post" action="/auth/logout" style="margin:0;">""");
        if (!string.IsNullOrWhiteSpace(csrfToken))
        {
            sb.AppendLine($"""      <input type="hidden" name="__RequestVerificationToken" value="{Encode(csrfToken)}" />""");
        }
        sb.AppendLine("""      <button type="submit" class="btn btn-secondary">登出</button>""");
        sb.AppendLine("""    </form>""");
        sb.AppendLine("""  </div>""");
        sb.AppendLine("""</header>""");
    }

    private static string Encode(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);
}
