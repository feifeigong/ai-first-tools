(() => {
  'use strict';
  const byId = id => document.getElementById(id);
  const page = byId('plugin-sync-page');
  const mover = document.querySelector('.workspace-body > .app');
  const resumePage = byId('auto-resume-page');
  const navPlugins = byId('workspace-plugins');
  const navMover = byId('workspace-mover');
  const navResume = byId('workspace-resume');
  if (!page || !navPlugins) return;

  const toast = byId('plugin-toast');
  const refreshBtn = byId('plugin-refresh');
  const restoreBtn = byId('plugin-restore');
  const syncBtn = byId('plugin-sync-btn');
  const targetsEl = byId('plugin-targets-list');
  const cardsEl = byId('plugin-cards');
  const dialog = byId('plugin-byo-dialog');
  const form = byId('plugin-byo-form');
  const fieldsEl = byId('plugin-byo-fields');
  const docBtn = byId('plugin-byo-doc');

  let snapshot = null;
  let busy = false;
  let activeByoPlugin = null;
  const selectedTargets = new Set();
  const selectedPlugins = new Set();

  function showToast(text, isError = false) {
    toast.textContent = text;
    toast.dataset.kind = isError ? 'error' : 'ok';
    toast.hidden = !text;
  }

  function showTab(tab) {
    mover.hidden = tab !== 'mover';
    resumePage.hidden = tab !== 'resume';
    page.hidden = tab !== 'plugins';
    document.body.classList.toggle('show-resume', tab !== 'mover');
    for (const [btn, id] of [[navMover, 'mover'], [navResume, 'resume'], [navPlugins, 'plugins']]) {
      if (id === tab) btn.setAttribute('aria-current', 'page');
      else btn.removeAttribute('aria-current');
    }
  }

  function render() {
    if (!snapshot) return;
    const plugins = snapshot.plugins || [];
    const syncable = plugins.filter(p => p.canSync);
    const ready = syncable.filter(p => p.authState === 'ready');
    const pending = syncable.filter(p => p.authState === 'needs_login' || p.authState === 'needs_config');

    byId('plugin-stat-total').textContent = `${syncable.length} 个可同步`;
    byId('plugin-stat-total-desc').textContent = snapshot.workBuddyDetected
      ? `共扫描到 ${plugins.length} 个插件（含 ${plugins.length - syncable.length} 个仅限原软件）`
      : '未检测到 WorkBuddy 目录，仅展示本机命令行套件';
    byId('plugin-stat-ready').textContent = `${ready.length} 个已就绪`;
    byId('plugin-stat-pending').textContent = `${pending.length} 个待处理`;
    restoreBtn.disabled = busy || !snapshot.hasBackup;
    restoreBtn.title = snapshot.hasBackup ? `还原到 ${snapshot.latestBackupLabel}` : '暂无备份';

    targetsEl.replaceChildren();
    for (const t of snapshot.targets || []) {
      const label = document.createElement('label');
      label.className = 'plugin-target-chip';
      label.dataset.detected = String(Boolean(t.detected));
      const box = document.createElement('input');
      box.type = 'checkbox';
      box.disabled = !t.detected;
      box.checked = t.detected && selectedTargets.has(t.id);
      box.addEventListener('change', () => {
        if (box.checked) selectedTargets.add(t.id);
        else selectedTargets.delete(t.id);
      });
      const textWrap = document.createElement('span');
      const strong = document.createElement('strong');
      strong.textContent = t.displayName;
      const small = document.createElement('small');
      small.textContent = t.detail;
      textWrap.append(strong, small);
      label.append(box, textWrap);
      targetsEl.append(label);
    }

    cardsEl.replaceChildren();
    if (!plugins.length) {
      const empty = document.createElement('p');
      empty.className = 'resume-muted';
      empty.textContent = '暂未在 ~/.workbuddy 或本机检测到可同步插件。在 WorkBuddy 安装插件后点右上角「刷新扫描」即可发现。';
      cardsEl.append(empty);
      return;
    }

    for (const p of plugins) {
      const card = document.createElement('article');
      card.className = 'plugin-card';
      card.dataset.blocked = String(!p.canSync);

      const left = document.createElement('div');
      left.className = 'plugin-card-left';

      const box = document.createElement('input');
      box.type = 'checkbox';
      box.disabled = !p.canSync;
      box.checked = p.canSync && selectedPlugins.has(p.id);
      box.addEventListener('change', () => {
        if (box.checked) selectedPlugins.add(p.id);
        else selectedPlugins.delete(p.id);
      });

      const body = document.createElement('div');
      body.className = 'plugin-card-body';

      const head = document.createElement('div');
      head.className = 'plugin-card-head';
      const title = document.createElement('strong');
      title.textContent = p.displayName;
      const kindBadge = document.createElement('span');
      kindBadge.className = 'plugin-badge';
      kindBadge.textContent = p.kindLabel || '插件';
      head.append(title, kindBadge);

      const synced = [];
      if (p.syncedToCodex) synced.push('Codex');
      if (p.syncedToAntigravity) synced.push('Antigravity');
      if (p.syncedToClaude) synced.push('Claude');
      if (synced.length) {
        const syncBadge = document.createElement('span');
        syncBadge.className = 'plugin-badge plugin-badge-synced';
        syncBadge.textContent = `已同步 · ${synced.join(' / ')}`;
        head.append(syncBadge);
      }
      if (p.authState === 'ready') {
        const readyBadge = document.createElement('span');
        readyBadge.className = 'plugin-badge plugin-badge-ready';
        readyBadge.textContent = '已就绪';
        head.append(readyBadge);
      } else if (p.authState === 'needs_login' || p.authState === 'needs_config') {
        const pendingBadge = document.createElement('span');
        pendingBadge.className = 'plugin-badge plugin-badge-pending';
        pendingBadge.textContent = p.authState === 'needs_config' ? '待填写配置' : '待完成授权';
        head.append(pendingBadge);
      }

      const desc = document.createElement('p');
      desc.className = 'resume-muted plugin-card-desc';
      desc.textContent = p.description || p.blockedReason || '';

      const statusLine = document.createElement('p');
      statusLine.className = 'plugin-card-status';
      statusLine.dataset.state = p.authState;
      const skillNote = p.skills?.length ? ` · 包含 ${p.skills.length} 项技能说明` : '';
      statusLine.textContent = (p.authSummary || '') + skillNote;

      body.append(head, desc, statusLine);
      left.append(box, body);
      card.append(left);

      if (p.canSync) {
        const actionBtn = document.createElement('button');
        actionBtn.type = 'button';
        actionBtn.className = p.authState === 'ready' ? 'workspace-button resume-outline' : 'workspace-button workspace-primary';
        if (p.kind === 'mcp_local_byo') {
          actionBtn.textContent = p.authState === 'ready' ? '修改配置' : '填写配置';
          actionBtn.addEventListener('click', () => openByoDialog(p));
        } else if (p.kind === 'mcp_oauth') {
          actionBtn.textContent = p.authState === 'ready' ? '重新授权' : '去授权';
          actionBtn.addEventListener('click', () => triggerLogin(p));
        } else if (p.cliLoginCmd) {
          actionBtn.textContent = p.authState === 'ready' ? '重新登录' : '去登录';
          actionBtn.addEventListener('click', () => triggerLogin(p));
        } else {
          actionBtn.hidden = true;
        }
        if (!actionBtn.hidden) card.append(actionBtn);
      }

      cardsEl.append(card);
    }
  }

  function openByoDialog(plugin) {
    activeByoPlugin = plugin;
    byId('plugin-byo-title').textContent = plugin.byoTitle || `${plugin.displayName} 配置`;
    byId('plugin-byo-desc').textContent = plugin.byoDescription || '填写凭证后保存，本地服务会自动热重载。';
    docBtn.hidden = !plugin.byoDocUrl;
    docBtn.onclick = () => {
      if (plugin.byoDocUrl) window.pywebview.api.plugin_sync_open_doc(plugin.byoDocUrl);
    };
    fieldsEl.replaceChildren();
    for (const f of plugin.tokenFields || []) {
      const wrap = document.createElement('label');
      wrap.className = 'plugin-field';
      const cap = document.createElement('span');
      cap.textContent = f.label + (f.required ? ' *' : '');
      const input = document.createElement('input');
      input.type = f.secret ? 'password' : 'text';
      input.name = f.key;
      input.required = Boolean(f.required);
      input.placeholder = f.placeholder || '';
      wrap.append(cap, input);
      if (f.description) {
        const hint = document.createElement('small');
        hint.className = 'resume-muted';
        hint.textContent = f.description;
        wrap.append(hint);
      }
      fieldsEl.append(wrap);
    }
    dialog.showModal();
  }

  async function triggerLogin(plugin) {
    showToast(`正在为「${plugin.displayName}」唤起授权登录…`);
    try {
      const res = await window.pywebview.api.plugin_sync_login(plugin.id);
      showToast(res.message || (res.ok ? '已打开授权页' : '未能发起登录'), !res.ok);
    } catch {
      showToast('暂时无法发起登录，请稍后重试。', true);
    }
  }

  async function scan(announce = false) {
    if (busy || !window.pywebview?.api) return;
    busy = true;
    refreshBtn.disabled = syncBtn.disabled = restoreBtn.disabled = true;
    refreshBtn.textContent = '扫描中…';
    try {
      const res = await window.pywebview.api.plugin_sync_scan();
      if (!res || res.error) throw new Error(res?.error || '扫描失败');
      snapshot = res;
      if (!selectedTargets.size) {
        for (const t of res.targets || []) if (t.detected) selectedTargets.add(t.id);
      }
      for (const p of res.plugins || []) {
        if (p.canSync && !selectedPlugins.size) selectedPlugins.add(p.id);
      }
      const now = new Date();
      byId('plugin-last-scan').textContent = `上次核对 ${String(now.getHours()).padStart(2, '0')}:${String(now.getMinutes()).padStart(2, '0')}`;
      render();
      if (announce) showToast(`扫描完成：发现 ${(res.plugins || []).filter(p => p.canSync).length} 个可同步插件。`);
    } catch (err) {
      showToast(err.message || '插件扫描失败，请稍后重试。', true);
    } finally {
      busy = false;
      refreshBtn.textContent = '刷新扫描';
      refreshBtn.disabled = syncBtn.disabled = false;
      restoreBtn.disabled = !snapshot?.hasBackup;
    }
  }

  syncBtn.addEventListener('click', async () => {
    if (busy) return;
    busy = true;
    syncBtn.disabled = refreshBtn.disabled = true;
    syncBtn.textContent = '同步中…';
    try {
      const res = await window.pywebview.api.plugin_sync_apply([...selectedPlugins], [...selectedTargets]);
      const warn = res.warnings?.length ? `（注意：${res.warnings.join('；')}）` : '';
      showToast((res.summary || '同步完成') + warn, !res.success);
      busy = false;
      await scan(false);
    } catch {
      showToast('同步未完成，请检查文件权限后重试。', true);
    } finally {
      busy = false;
      syncBtn.textContent = '一键同步';
      syncBtn.disabled = refreshBtn.disabled = false;
    }
  });

  restoreBtn.addEventListener('click', async () => {
    if (busy) return;
    busy = true;
    restoreBtn.disabled = true;
    try {
      const res = await window.pywebview.api.plugin_sync_restore();
      showToast(res.message || '已还原', !res.ok);
      busy = false;
      await scan(false);
    } catch {
      showToast('还原备份失败。', true);
    } finally {
      busy = false;
      restoreBtn.disabled = !snapshot?.hasBackup;
    }
  });

  form.addEventListener('submit', async ev => {
    ev.preventDefault();
    if (!activeByoPlugin) return;
    const values = {};
    for (const input of fieldsEl.querySelectorAll('input')) values[input.name] = input.value;
    try {
      const res = await window.pywebview.api.plugin_sync_save_byo(activeByoPlugin.id, values);
      dialog.close();
      showToast(res.message || '配置已保存', !res.ok);
      await scan(false);
    } catch {
      showToast('保存配置失败，请重试。', true);
    }
  });
  byId('plugin-byo-close').addEventListener('click', () => dialog.close());
  byId('plugin-byo-cancel').addEventListener('click', () => dialog.close());

  refreshBtn.addEventListener('click', () => scan(true));
  navPlugins.addEventListener('click', () => {
    showTab('plugins');
    scan(false);
  });
  navMover.addEventListener('click', () => { page.hidden = true; navPlugins.removeAttribute('aria-current'); });
  navResume.addEventListener('click', () => { page.hidden = true; navPlugins.removeAttribute('aria-current'); });
})();
