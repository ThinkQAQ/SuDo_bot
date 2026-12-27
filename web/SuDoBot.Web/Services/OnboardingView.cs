namespace SuDoBot.Web.Services;

internal static class OnboardingView
{
    public const string Markup = """
        <section id="server-tab-onboarding" class="erp-card hidden" aria-labelledby="nav-server-onboarding">
          <div class="card-tint-header">
            <h2>入群引導</h2>
            <p class="muted small section-sub">儲存後由 Bot 發布或更新同頻道的規則。歡迎頻道與訊息沿用下方設定，請分別儲存。</p>
          </div>
          <form id="onboarding-form" class="card-body-padded">
            <fieldset disabled style="border:0;padding:0;margin:0;min-width:0">
              <div class="grid-two">
                <div>
                  <label class="field-label"><input type="checkbox" name="panel"> 發布規則面板</label>
                  <div class="form-group">
                    <label class="field-label" for="rules-channel">規則頻道</label>
                    <select class="input" name="channel" id="rules-channel"></select>
                  </div>
                  <div class="form-group">
                    <label class="field-label" for="rules-body">規則條目（每行一條）</label>
                    <textarea class="input" rows="5" id="rules-body" name="rules" maxlength="1500" placeholder="請尊重其他成員"></textarea>
                  </div>
                  <label class="field-label" for="rules-link">延伸閱讀（選填）</label>
                  <input class="input" id="rules-link" name="link" type="url" maxlength="300" placeholder="https://">
                </div>
                <div>
                  <div class="form-group">
                    <label class="field-label"><input name="verify" type="checkbox"> 同意規則後授予驗證組</label>
                    <select class="input" aria-label="驗證組" name="verifyRole"></select>
                    <p class="small muted">須啟用規則面板。變更設定後，舊按鈕立即失效。</p>
                  </div>
                  <div class="form-group">
                    <label class="field-label"><input name="auto" type="checkbox"> 新成員入群時自動授組</label>
                    <select class="input" aria-label="入群組" name="autoRole"></select>
                    <p class="small muted">適用所有新加入的非機器人成員。停用不會撤回已授予的身分組。</p>
                  </div>
                  <p class="small muted">僅列出 Bot 與你可授予的非管理身分組。若清單為空，請檢查管理身分組權限和角色排序。</p>
                </div>
              </div>
              <div class="actions form-actions-bar">
                <button class="btn btn-primary" type="submit">儲存入群引導</button>
              </div>
            </fieldset>
            <div class="actions">
              <button type="button" class="btn btn-secondary" id="reload-onboarding">重新讀取</button>
              <span id="onboarding-status" role="status" class="small"></span>
            </div>
          </form>
        </section>
        """;

    public const string Script = """
        const obTab = document.getElementById('server-tab-onboarding');
        const obNav = document.getElementById('nav-server-onboarding');
        const obForm = document.getElementById('onboarding-form');
        const obReload = document.getElementById('reload-onboarding');
        const obStatus = document.getElementById('onboarding-status');
        let obSeq = 0, obRevision = null, obLoaded = false, obDirty = false;
        const obLabels = {
          applied:'已套用', pending:'等待 Bot 套用', failed:'套用失敗', granted:'已授予', already:'已有身分組',
          admin:'管理者權限失效', role:'身分組不存在或不安全', manage:'Bot 缺少管理身分組權限',
          hierarchy:'角色階層不足', channel:'頻道不存在或權限不足', Forbidden:'Discord 拒絕操作',
          NotFound:'找不到成員或頻道', HTTPException:'Discord 服務錯誤'
        };
        function obReset() {
          if (!obForm) return;
          obSeq++;
          obReload.disabled = false;
          obLoaded = obDirty = false;
          obRevision = null;
          obForm.reset();
          obForm.querySelectorAll('select').forEach(s => s.replaceChildren());
          obForm.querySelector('fieldset').disabled = true;
          obStatus.textContent = '';
          if (currentGuildId && activeTab === 'onboarding') obRequest(false);
        }
        function obSwitch(enabled) {
          if (!obForm) return;
          obTab.classList.toggle('hidden', !enabled);
          document.getElementById('leave-section').classList.toggle('hidden', enabled);
          obNav.classList.toggle('active', enabled);
          if (enabled) obNav.setAttribute('aria-current','page');
          else obNav.removeAttribute('aria-current');
          if (enabled && currentGuildId && !obLoaded) obRequest(false);
        }
        async function obRequest(save) {
          if (!currentGuildId || (save && !obLoaded)) return;
          const guild = currentGuildId, seq = ++obSeq, inputs = obForm.elements;
          const config = {};
          for (const key of ['panel','auto','verify']) config[key] = inputs[key].checked;
          for (const key of ['channel','rules','link','autoRole','verifyRole']) config[key] = inputs[key].value.trim();
          if (!config.panel) config.verify = false;
          if (!config.verify) config.verifyRole = '';
          if (!config.auto) config.autoRole = '';
          if (!config.panel) config.channel = '';
          obForm.querySelector('fieldset').disabled = obReload.disabled = true;
          obStatus.textContent = save ? '儲存中…' : '讀取中…';
          try {
            const res = await fetch('/api/guilds/' + encodeURIComponent(guild) + '/onboarding', save ? {
              method:'PUT', headers:{'Content-Type':'application/json', RequestVerificationToken:csrfToken},
              body:JSON.stringify({revision:obRevision, config})
            } : {cache:'no-store'});
            const data = await res.json().catch(() => ({}));
            if (seq !== obSeq || guild !== currentGuildId) return;
            if (!res.ok || data.guildId !== guild) {
              if (!save || [401,403,409].includes(res.status)) obLoaded = false;
              obStatus.textContent = data.error || (res.status === 409 ? '設定已更新，請重新讀取。' : '操作失敗，請確認權限並重試。');
              return;
            }
            const row = data.row, cfg = row?.config || {};
            obRevision = row?.revision || null;
            for (const key of ['channel','verifyRole','autoRole']) {
              const options = key === 'channel' ? data.choices.channels : data.choices.roles;
              inputs[key].replaceChildren(new Option('請選擇',''));
              for (const item of options) inputs[key].add(new Option(item.name, item.id));
              inputs[key].value = cfg[key] || '';
            }
            for (const key of ['panel','auto','verify']) inputs[key].checked = !!cfg[key];
            for (const key of ['rules','link']) inputs[key].value = cfg[key] || '';
            inputs.verify.disabled = !inputs.panel.checked;
            obLoaded = true;
            obDirty = false;
            updateDirtyIndicator();
            const label = code => obLabels[code] || (code ? '操作失敗' : '尚無紀錄');
            obStatus.textContent = row ? [label(row.status), row.detail && label(row.detail),
              '最近入群 ' + label(row.join_Result), '最近驗證 ' + label(row.verify_Result)].filter(Boolean).join(' · ')
              : '尚未設定，所有動作預設關閉。';
          } catch {
            if (!save && seq === obSeq) obLoaded = false;
            if (seq === obSeq) obStatus.textContent = '連線失敗，請重試。';
          } finally {
            if (seq === obSeq) {
              obReload.disabled = false;
              obForm.querySelector('fieldset').disabled = !obLoaded;
            }
          }
        }
        if (obForm) {
          obNav.addEventListener('click', ev => { ev.preventDefault(); switchServerTab('onboarding'); });
          obForm.addEventListener('submit', ev => { ev.preventDefault(); obRequest(true); });
          obForm.addEventListener('input', () => {
            obDirty = true;
            const fields = obForm.elements;
            fields.verify.disabled = !fields.panel.checked;
            if (!fields.panel.checked) fields.verify.checked = false;
            updateDirtyIndicator();
          });
          obReload.addEventListener('click', () => obRequest(false));
          obSwitch(activeTab === 'onboarding');
        }
        """;
}
