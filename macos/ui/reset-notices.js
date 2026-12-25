(() => {
  'use strict';
  const byId = id => document.getElementById(id);
  const days = byId('reset-days'), details = byId('reset-details'), recent = byId('reset-recent');
  const toggle = byId('reset-enabled'), refresh = byId('reset-refresh'), error = byId('reset-error');
  const forecastBanner = byId('reset-forecast-banner'), forecastPill = byId('workspace-forecast-pill');
  const forecastOpen = byId('reset-forecast-open');
  let snapshot = null, busy = false, selected = '', month = '', selectedByUser = false, channelFilter = 'all';
  let openedAt = 0, lastReadAt = 0, activeForecastId = '';
  const date = key => new Date(key + 'T00:00:00Z');
  const key = value => value.toISOString().slice(0, 10);
  const todayFallback = () => key(new Date(Date.now() + 8 * 3600000));
  const allEvents = () => snapshot?.events || [];
  const channelOf = ev => (ev?.channel || 'codex').toLowerCase() === 'gemini' ? 'gemini' : 'codex';
  const events = () => channelFilter === 'all' ? allEvents() : allEvents().filter(ev => channelOf(ev) === channelFilter);
  const kind = event => event?.state==='undated' ? 'upcoming' : ['completed', 'banked', 'upcoming'].includes(event?.state) ? event.state : 'history';
  const label = event => ({completed:'重置确认',banked:'发重置卡',upcoming:'等待重置',uncertain:'待核实',undated:'等待重置'})[event?.state] || '预计生效';
  const dateLabel = value => {
    const day = date(value);
    return `${day.getUTCMonth()+1} 月 ${day.getUTCDate()} 日` + (value === snapshot?.today ? ' · 今天' : ` · 周${'日一二三四五六'[day.getUTCDay()]}`);
  };
  function element(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined) node.textContent = text;
    return node;
  }
  function setFilter(next) {
    channelFilter = next;
    for (const tab of document.querySelectorAll('.reset-filter-tab'))
      tab.setAttribute('aria-selected', String(tab.dataset.filter === channelFilter));
    for (const card of document.querySelectorAll('.reset-channel-card'))
      card.dataset.active = String(card.dataset.channel === channelFilter);
    renderCalendar();
  }
  function renderForecastAndChannels() {
    const forecasts = snapshot?.enabled ? (snapshot.activeForecasts || []) : [];
    const top = forecasts[0] || null;
    activeForecastId = top?.id || '';
    if (forecastPill) {
      forecastPill.hidden = !top;
      if (top) {
        forecastPill.textContent = top.pillText || '有重置预告';
        forecastPill.title = `${top.headline || ''}（${top.countdownText || ''}）· 点击查看详情`;
      }
    }
    if (forecastBanner) {
      forecastBanner.hidden = !top;
      if (top) {
        byId('reset-forecast-channel').textContent = top.channel === 'gemini' ? 'Gemini · 官方重置预告' : 'Codex · 官方重置预告';
        byId('reset-forecast-countdown').textContent = top.countdownText || '';
        byId('reset-forecast-headline').textContent = top.headline || top.timeText || '即将重置额度';
        byId('reset-forecast-detail').textContent = [top.timeText, top.detail].filter(Boolean).join(' · ');
        if (forecastOpen) forecastOpen.hidden = !top.id;
      }
    }
    const all = allEvents();
    const codexEvents = all.filter(ev => channelOf(ev) === 'codex');
    const geminiEvents = all.filter(ev => channelOf(ev) === 'gemini');
    const hasCodexForecast = forecasts.some(f => f.channel !== 'gemini');
    const hasGeminiForecast = forecasts.some(f => f.channel === 'gemini');
    const updateCard = (ch, list, hasFc, fresh) => {
      const badge = byId(`reset-${ch}-badge`), latest = byId(`reset-${ch}-latest`);
      if (badge) {
        badge.textContent = !snapshot?.enabled ? '已关闭' : hasFc ? '有预告' : fresh ? '监听中' : '自动重试中';
        badge.dataset.state = !snapshot?.enabled ? 'off' : hasFc ? 'forecast' : fresh ? 'live' : 'retry';
      }
      if (latest) {
        const first = list[0];
        latest.textContent = first ? `最近：${first.publishedLabel || first.date} · ${first.badge || first.heading}` : '暂无记录，监听中';
      }
    };
    updateCard('codex', codexEvents, hasCodexForecast, snapshot?.codexFresh ?? snapshot?.fresh);
    updateCard('gemini', geminiEvents, hasGeminiForecast, snapshot?.geminiFresh ?? snapshot?.fresh);
    const tabAll = byId('reset-tab-all'), tabCodex = byId('reset-tab-codex'), tabGemini = byId('reset-tab-gemini');
    if (tabAll) tabAll.textContent = `全部 (${all.length})`;
    if (tabCodex) tabCodex.textContent = `Codex · Tibo (${codexEvents.length})`;
    if (tabGemini) tabGemini.textContent = `Gemini · Varun (${geminiEvents.length})`;
  }
  function choose(value, focus = false, scroll = false) {
    selected = value; month = value.slice(0,7); selectedByUser = true; renderCalendar();
    if (focus) days.querySelector(`[data-date="${selected}"]`)?.focus();
    if (scroll && window.matchMedia('(max-width: 930px)').matches) details.scrollIntoView({block:'nearest',behavior:'instant'});
  }
  function renderCalendar() {
    const today = snapshot?.today || todayFallback();
    if (!selected) selected = today;
    if (!month) month = selected.slice(0,7);
    const first = date(month + '-01');
    byId('reset-month').textContent = `${first.getUTCFullYear()} 年 ${first.getUTCMonth()+1} 月`;
    first.setUTCDate(first.getUTCDate() - ((first.getUTCDay()+6)%7));
    days.replaceChildren();
    for (let index=0; index<42; index++) {
      const day = new Date(first); day.setUTCDate(day.getUTCDate()+index);
      const value = key(day), records = events().filter(item => item.date === value);
      const record = records.find(item => item.state === 'upcoming') || records.find(item => item.state === 'completed') || records[0];
      const button = element('button','reset-day');
      button.dataset.date=value; button.dataset.outside=String(value.slice(0,7)!==month); button.dataset.today=String(value===today);
      button.setAttribute('aria-pressed',String(value===selected)); button.tabIndex=value===selected?0:-1;
      button.setAttribute('aria-label',`${day.getUTCMonth()+1}月${day.getUTCDate()}日${record?'，'+record.badge:''}${records.length>1?'，'+records.length+'条消息':''}`);
      button.append(element('span','reset-day-number',day.getUTCDate()));
      const badge = element('span','reset-day-label',record?label(record):value===today?'今天':'');
      badge.dataset.kind=kind(record); button.append(badge);
      button.addEventListener('click',()=>choose(value,false,true));
      button.addEventListener('keydown',event=>{
        const offset={ArrowLeft:-1,ArrowRight:1,ArrowUp:-7,ArrowDown:7}[event.key];
        if (offset !== undefined) { event.preventDefault(); const next=date(value);next.setUTCDate(next.getUTCDate()+offset);choose(key(next),true); }
        else if (event.key==='Home'||event.key==='End') { event.preventDefault(); const next=date(value);next.setUTCDate(next.getUTCDate()+(event.key==='Home'?0:6)-((next.getUTCDay()+6)%7));choose(key(next),true); }
      });
      days.append(button);
    }
    details.replaceChildren(element('h3','',dateLabel(selected)));
    const onDay = events().filter(item=>item.date===selected);
    if (!onDay.length) details.append(element('p','resume-muted',events().length?'这一天没有查到重置消息。':'还没有查到重置消息，后续更新会保留在这里。'));
    for (const item of onDay) {
      const card=element('article','reset-event');
      const badges = element('div','reset-event-badges');
      const chBadge = element('span','reset-channel-tag', channelOf(item) === 'gemini' ? 'Gemini · Varun' : 'Codex · Tibo');
      chBadge.dataset.channel = channelOf(item);
      const badge=element('span','reset-badge',item.badge);
      badge.dataset.kind=kind(item);
      badges.append(chBadge, badge);
      card.append(badges,element('h4','',item.heading),element('p','resume-muted',item.detail));
      if(item.timeText) card.append(element('p','reset-time',item.timeText));
      if(item.note) card.append(element('p','resume-muted reset-note',item.note));
      const src = item.sourceLabel || (channelOf(item) === 'gemini' ? 'Varun Mohan · X' : 'Tibo · X');
      card.append(element('p','resume-muted reset-note',`${src} · 发布于（北京）${item.publishedLabel}`));
      const open=element('button','workspace-button reset-post','查看原帖 ↗');
      open.addEventListener('click',async()=>{
        open.disabled=true;
        try { const result=await window.pywebview.api.open_reset_post(item.id);if(result.error)throw Error(result.error); }
        catch(_) { error.textContent='暂时无法打开原帖，请稍后再试。';error.hidden=false; }
        finally { open.disabled=false; }
      });
      card.append(open);details.append(card);
    }
    recent.replaceChildren();
    const seen=new Set();
    for(const item of events()) {
      const dedup = `${item.date}:${channelOf(item)}`;
      if(seen.has(dedup))continue;seen.add(dedup);
      if(seen.size>6)break;
      const prefix = channelOf(item) === 'gemini' ? 'Gemini' : 'Codex';
      const entry=element('button','',`${dateLabel(item.date).split(' · ')[0]} · ${prefix} · ${item.badge}`);
      entry.addEventListener('click',()=>choose(item.date,false,true));recent.append(entry);
    }
  }
  function render() {
    if(snapshot && !selectedByUser) {
      const preferred=events().filter(item=>item.state==='upcoming').sort((a,b)=>a.date.localeCompare(b.date))[0]
        ||events().find(item=>item.state==='undated'&&item.date===snapshot.today)
        ||events().find(item=>item.state==='completed')||events()[0];
      selected=preferred?.date||snapshot.today;month=selected.slice(0,7);
    }
    toggle.setAttribute('aria-checked',String(Boolean(snapshot?.enabled)));
    const status=byId('reset-status');status.replaceChildren();
    status.hidden=Boolean(snapshot?.enabled&&snapshot.fresh&&!snapshot.partial);
    status.append(element('strong','',snapshot?.enabled===false?'重置提醒已关闭':snapshot?.statusText||'正在读取重置消息'),
      element('p','resume-muted',snapshot?.enabled===false?'历史记录会保留；重新开启后继续关注新消息。':snapshot?.detailText||'最近的预告和确认消息会显示在日历里。'));
    const stamp=snapshot?.lastCheckedLabel;
    byId('reset-updated').textContent=snapshot?.checkedText || (stamp&&stamp!=='尚未更新'?`最近尝试（北京）${stamp}`:'尚未检查');
    renderForecastAndChannels();
    renderCalendar();
  }
  async function load(operation='status') {
    if(busy)return;busy=true;toggle.disabled=refresh.disabled=true;
    try {
      const result=await window.pywebview.api.reset_news_control(operation);
      if(result.error)throw Error(result.error);
      if(typeof result.enabled!=='boolean'||!Array.isArray(result.events))throw Error('format');
      snapshot=result;error.hidden=true;render();
    } catch(_) {
      error.textContent='暂时没取到最新消息，请稍后刷新；已有记录仍保留。';error.hidden=false;
      if(snapshot)snapshot={...snapshot,fresh:false,statusText:'暂时没取到最新消息，正在自动重试',detailText:'下方是上次保存的消息，发布时间已标出。'};
      render();
    } finally { busy=false;lastReadAt=Date.now();refresh.disabled=false;toggle.disabled=!snapshot; }
  }
  function moveMonth(offset) {
    const value=date(month+'-01');value.setUTCMonth(value.getUTCMonth()+offset);
    const first=key(value),record=events().find(item=>item.date.slice(0,7)===first.slice(0,7));
    choose(record?.date||first);
  }
  byId('reset-prev').addEventListener('click',()=>moveMonth(-1));
  byId('reset-next').addEventListener('click',()=>moveMonth(1));
  byId('reset-today').addEventListener('click',()=>choose(snapshot?.today||todayFallback()));
  toggle.addEventListener('click',()=>load(snapshot?.enabled?'disable':'enable'));
  refresh.addEventListener('click',()=>load('refresh'));
  for (const tab of document.querySelectorAll('.reset-filter-tab'))
    tab.addEventListener('click',()=>setFilter(tab.dataset.filter || 'all'));
  for (const card of document.querySelectorAll('.reset-channel-card'))
    card.addEventListener('click',()=>{
      const ch = card.dataset.channel || 'codex';
      setFilter(channelFilter === ch ? 'all' : ch);
    });
  if (forecastOpen) {
    forecastOpen.addEventListener('click', async () => {
      if (!activeForecastId) return;
      forecastOpen.disabled = true;
      try { await window.pywebview.api.open_reset_post(activeForecastId); }
      catch(_) {}
      finally { forecastOpen.disabled = false; }
    });
  }
  if (forecastPill) {
    forecastPill.addEventListener('click', () => {
      byId('workspace-resume')?.click();
      byId('auto-resume-page')?.scrollTo({ top: 0, behavior: 'smooth' });
    });
  }
  byId('workspace-resume').addEventListener('click',()=>{
    openedAt=Date.now();
    if(window.pywebview?.api) load('status');
  });
  setInterval(()=>{
    if(!window.pywebview?.api) return;
    const page=byId('auto-resume-page');
    if(!page?.hidden && Date.now()-lastReadAt>=20000) load('status');
    else if(page?.hidden && snapshot?.enabled && Date.now()-lastReadAt>=60000) load('status');
  }, 15000);
  // Load initial cached snapshot after workspace bridge is ready so top-bar forecast pill lights up immediately.
  window.addEventListener('ai-first-ready', () => setTimeout(() => { if (!snapshot && window.pywebview?.api) load('status'); }, 1200));
})();
