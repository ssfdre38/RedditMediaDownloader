(() => {
  const $ = (id) => document.getElementById(id);

  const state = {
    authConfigured: false,
    username: null,
    activeTab: 'library',
    dlSource: 'urls',
    libItems: [],
    libTotal: 0,
    libOffset: 0,
    libHasMore: false,
    libLoading: false,
    lbIndex: -1,
    lbZoom: 1,
    lbActual: false,
    lbRotate: 0,
    eventSource: null,
    refreshTimer: null,
    folderCurrent: '',
    folderParent: null
  };

  let toastTimeout = null;
  function showToast(msg) {
    const el = $('toast');
    el.textContent = msg;
    el.classList.remove('hidden');
    clearTimeout(toastTimeout);
    toastTimeout = setTimeout(() => el.classList.add('hidden'), 2400);
  }

  async function api(url, opts = {}) {
    const res = await fetch(url, {
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', ...(opts.headers || {}) },
      ...opts
    });
    if (res.status === 401 && !url.startsWith('/api/auth/')) {
      showAuthScreen(true);
      throw new Error('Session expired');
    }
    const text = await res.text();
    let data = {};
    try { data = text ? JSON.parse(text) : {}; } catch { data = { error: text }; }
    if (!res.ok) throw new Error(data.error || data.message || `HTTP ${res.status}`);
    return data;
  }

  // --- Auth Flow ---
  async function checkAuth() {
    const info = await api('/api/auth/status');
    state.authConfigured = info.configured;
    $('authMeta').textContent = `${info.mode} • v${info.version}`;
    if (info.authenticated) {
      state.username = info.username;
      enterApp();
    } else {
      showAuthScreen(info.configured);
    }
  }

  function showAuthScreen(configured) {
    disconnectSse();
    $('appShell').classList.add('hidden');
    $('authScreen').classList.remove('hidden');
    $('authError').classList.add('hidden');
    state.authConfigured = configured;

    if (!configured) {
      $('authSubtitle').textContent = 'First-time setup — create your Web UI admin account';
      $('authConfirmWrap').classList.remove('hidden');
      $('authSubmitBtn').textContent = 'Create Account & Sign In';
      $('authPassword').autocomplete = 'new-password';
    } else {
      $('authSubtitle').textContent = 'Sign in to access your media library & downloader';
      $('authConfirmWrap').classList.add('hidden');
      $('authSubmitBtn').textContent = 'Sign In';
      $('authPassword').autocomplete = 'current-password';
    }
  }

  $('authForm').addEventListener('submit', async (e) => {
    e.preventDefault();
    const errEl = $('authError');
    errEl.classList.add('hidden');
    const username = $('authUsername').value.trim();
    const password = $('authPassword').value;

    if (!state.authConfigured) {
      if (password !== $('authPasswordConfirm').value) {
        errEl.textContent = 'Passwords do not match.';
        errEl.classList.remove('hidden');
        return;
      }
    }

    try {
      const endpoint = state.authConfigured ? '/api/auth/login' : '/api/auth/setup';
      const res = await api(endpoint, { method: 'POST', body: JSON.stringify({ username, password }) });
      state.username = res.username;
      $('authPassword').value = '';
      $('authPasswordConfirm').value = '';
      enterApp();
    } catch (err) {
      errEl.textContent = err.message;
      errEl.classList.remove('hidden');
    }
  });

  $('logoutBtn').addEventListener('click', async () => {
    try { await api('/api/auth/logout', { method: 'POST' }); } catch {}
    showAuthScreen(true);
  });

  async function enterApp() {
    $('authScreen').classList.add('hidden');
    $('appShell').classList.remove('hidden');
    $('authUserBadge').textContent = state.username ? `@${state.username}` : '';
    connectSse();
    await Promise.all([refreshStatus(), loadSubreddits(), loadLibrary(true), refreshQueue(), refreshWatchlist(), loadSettings()]);
  }

  // --- Live Real-Time SSE Sync (Desktop <-> Web) ---
  function connectSse() {
    disconnectSse();
    const es = new EventSource('/api/events');
    state.eventSource = es;

    es.onopen = () => {
      $('sseDot').className = 'dot dot-ok';
      $('sseText').textContent = 'Live Sync Connected';
    };

    es.onmessage = (ev) => {
      let msg;
      try { msg = JSON.parse(ev.data); } catch { return; }
      scheduleSyncRefresh(msg.type, msg.data);
    };

    es.onerror = () => {
      $('sseDot').className = 'dot dot-warn';
      $('sseText').textContent = 'Reconnecting...';
    };
  }

  function disconnectSse() {
    if (state.eventSource) {
      state.eventSource.close();
      state.eventSource = null;
    }
  }

  const pendingEvents = new Set();
  function scheduleSyncRefresh(type, payload) {
    if (type === 'log' && typeof payload === 'string') {
      const box = $('logsBox');
      if (box) {
        box.textContent = box.textContent ? `${box.textContent}\n${payload}` : payload;
        box.scrollTop = box.scrollHeight;
      }
      return;
    }

    pendingEvents.add(type);
    if (state.refreshTimer) return;
    state.refreshTimer = setTimeout(async () => {
      state.refreshTimer = null;
      const types = Array.from(pendingEvents);
      pendingEvents.clear();
      try {
        if (types.includes('status') || types.includes('progress')) await refreshStatus();
        if (types.includes('queue') || (types.includes('progress') && state.activeTab === 'queue')) await refreshQueue();
        if (types.includes('watchlist')) await refreshWatchlist();
        if (types.includes('settings')) await loadSettings();
        if (types.includes('library')) {
          await loadSubreddits();
          if (state.activeTab === 'library' && state.lbIndex < 0) await loadLibrary(true);
        }
      } catch {}
    }, 220);
  }

  // --- Navigation ---
  $('navList').addEventListener('click', (e) => {
    const btn = e.target.closest('.nav-btn');
    if (!btn) return;
    const tab = btn.dataset.tab;
    state.activeTab = tab;
    document.querySelectorAll('.nav-btn').forEach(b => b.classList.toggle('active', b.dataset.tab === tab));
    document.querySelectorAll('.tab-panel').forEach(p => p.classList.toggle('active', p.id === `tab-${tab}`));

    if (tab === 'queue') refreshQueue();
    if (tab === 'watchlist') refreshWatchlist();
    if (tab === 'settings') { loadSettings(); refreshLogs(); }
    if (tab === 'library' && state.libItems.length === 0) loadLibrary(true);
  });

  $('dlSourceTabs').addEventListener('click', (e) => {
    const btn = e.target.closest('.seg-btn');
    if (!btn) return;
    state.dlSource = btn.dataset.src;
    document.querySelectorAll('.seg-btn').forEach(b => b.classList.toggle('active', b === btn));
    document.querySelectorAll('.src-panel').forEach(p => p.classList.toggle('active', p.id === `src-${state.dlSource}`));
  });

  // --- Status ---
  async function refreshStatus() {
    const st = await api('/api/status');
    $('hostModeBadge').textContent = `${st.mode} • v${st.version}`;
    $('globalStatusText').textContent = st.statusMessage || 'Ready';
    $('globalTelemetry').textContent = st.telemetryText || `${st.outputDirectory}`;
    $('busyDot').className = st.isBusy ? 'dot dot-busy' : 'dot dot-ok';
    $('ffmpegBadge').textContent = st.ffmpegBadgeText;
    $('navLibBadge').textContent = st.libraryCount.toLocaleString();
    $('navQueueBadge').textContent = st.totalQueue.toLocaleString();
    $('navWatchBadge').textContent = st.watchlistCount.toLocaleString();

    $('topPauseBtn').classList.toggle('hidden', !st.isBusy);
    $('topCancelBtn').classList.toggle('hidden', !st.isBusy);
    $('topPauseBtn').textContent = st.isPaused ? 'Resume' : 'Pause';
    $('qPauseBtn').textContent = st.isPaused ? 'Resume' : 'Pause';
    $('qPauseBtn').disabled = !st.isBusy;
    $('qCancelBtn').disabled = !st.isBusy;

    const pw = $('globalProgressWrap');
    if (st.isBusy) {
      pw.classList.remove('hidden');
      $('globalProgressFill').style.width = st.isIndeterminate ? '100%' : `${Math.round(st.overallProgress)}%`;
    } else {
      pw.classList.add('hidden');
    }
  }

  $('topPauseBtn').addEventListener('click', () => api('/api/queue/pause', { method: 'POST' }));
  $('topCancelBtn').addEventListener('click', () => api('/api/queue/cancel', { method: 'POST' }));

  // --- Library ---
  async function loadSubreddits() {
    const data = await api('/api/library/subreddits');
    const sel = $('libSubSelect');
    const prev = sel.value;
    sel.innerHTML = `<option value="all">All Subreddits (${data.total.toLocaleString()})</option>`;
    for (const s of data.subreddits) {
      const opt = document.createElement('option');
      opt.value = s.name;
      opt.textContent = `r/${s.name} (${s.count.toLocaleString()})`;
      sel.appendChild(opt);
    }
    if ([...sel.options].some(o => o.value === prev)) sel.value = prev;
  }

  async function loadLibrary(reset = false) {
    if (state.libLoading) return;
    state.libLoading = true;
    try {
      if (reset) {
        state.libOffset = 0;
        state.libItems = [];
        $('libGrid').innerHTML = '';
      }

      const params = new URLSearchParams({
        q: $('libSearch').value.trim(),
        sub: $('libSubSelect').value,
        kind: $('libKindSelect').value,
        sort: $('libSortSelect').value,
        offset: String(state.libOffset),
        limit: '60'
      });

      const data = await api(`/api/library?${params}`);
      state.libTotal = data.total;
      state.libHasMore = data.hasMore;
      const startIndex = state.libItems.length;
      state.libItems.push(...data.items);
      state.libOffset = state.libItems.length;

      $('libSummary').textContent = `Showing ${state.libItems.length.toLocaleString()} of ${state.libTotal.toLocaleString()} saved file(s)`;
      renderLibraryCards(data.items, startIndex);
      $('libLoadMoreWrap').classList.toggle('hidden', !state.libHasMore);
    } finally {
      state.libLoading = false;
    }
  }

  function renderLibraryCards(items, startIndex) {
    const grid = $('libGrid');
    const frag = document.createDocumentFragment();
    items.forEach((item, i) => {
      const idx = startIndex + i;
      const card = document.createElement('div');
      card.className = 'media-card';
      card.dataset.index = String(idx);

      const badgeClass = item.isVideo ? 'vid' : item.isGif ? 'gif' : item.kind === 'GalleryImage' ? 'gal' : '';
      const badgeLabel = item.isVideo ? 'VID' : item.isGif ? 'GIF' : item.kind === 'GalleryImage' ? 'GAL' : item.ext;

      card.innerHTML = `
        <div class="media-thumb-wrap">
          <img src="${item.thumbUrl}" loading="lazy" alt="" onerror="this.style.opacity=0.2" />
          <span class="media-badge ${badgeClass}">${escapeHtml(badgeLabel)}</span>
        </div>
        <div class="media-meta">
          <div class="media-title" title="${escapeHtml(item.title)}">${escapeHtml(item.title)}</div>
          <div class="media-sub">r/${escapeHtml(item.subreddit)} • ${escapeHtml(item.fileSizeFormatted)}</div>
        </div>
      `;
      card.addEventListener('click', () => openLightbox(idx));
      frag.appendChild(card);
    });
    grid.appendChild(frag);
  }

  let libSearchDebounce = null;
  $('libSearch').addEventListener('input', () => {
    clearTimeout(libSearchDebounce);
    libSearchDebounce = setTimeout(() => loadLibrary(true), 240);
  });
  $('libSubSelect').addEventListener('change', () => loadLibrary(true));
  $('libKindSelect').addEventListener('change', () => loadLibrary(true));
  $('libSortSelect').addEventListener('change', () => loadLibrary(true));
  $('libRefreshBtn').addEventListener('click', async () => { await loadSubreddits(); await loadLibrary(true); });
  $('libLoadMoreBtn').addEventListener('click', () => loadLibrary(false));

  // --- Lightbox Viewer (Touch Swipe, Zoom, Rotate, Video Range Streaming, Delete) ---
  function openLightbox(index) {
    if (index < 0 || index >= state.libItems.length) return;
    state.lbIndex = index;
    state.lbZoom = 1;
    state.lbActual = false;
    state.lbRotate = 0;
    $('lightbox').classList.remove('hidden');
    $('lbInfoCard').classList.add('hidden');
    renderLightboxItem();
  }

  function closeLightbox() {
    $('lbVideo').pause();
    $('lbVideo').removeAttribute('src');
    $('lbVideo').load();
    $('lightbox').classList.add('hidden');
    state.lbIndex = -1;
  }

  function renderLightboxItem() {
    const item = state.libItems[state.lbIndex];
    if (!item) return;

    state.lbZoom = 1;
    state.lbActual = false;
    state.lbRotate = 0;

    $('lbTitle').textContent = item.title;
    const dims = item.width > 0 && item.height > 0 ? ` • ${item.width}×${item.height}` : '';
    $('lbSub').textContent = `r/${item.subreddit} • u/${item.author}${dims} • ${item.fileSizeFormatted}`;
    $('lbCounter').textContent = `${state.lbIndex + 1} / ${state.libItems.length}`;
    $('lbDownloadBtn').href = item.fileUrl;
    $('lbDownloadBtn').setAttribute('download', item.fileName);
    $('lbPostBtn').href = item.permalink || '#';
    $('lbPostBtn').classList.toggle('hidden', !item.permalink);
    $('lbPrevBtn').disabled = state.lbIndex <= 0;
    $('lbNextBtn').disabled = state.lbIndex >= state.libItems.length - 1;

    const img = $('lbImg');
    const vid = $('lbVideo');

    if (item.isVideo) {
      img.classList.add('hidden');
      vid.classList.remove('hidden');
      vid.src = item.fileUrl;
      vid.play().catch(() => {});
    } else {
      vid.pause();
      vid.classList.add('hidden');
      img.classList.remove('hidden');
      img.src = item.fileUrl;
      applyLightboxTransform();
    }

    $('lbInfoCard').textContent = [
      `Title: ${item.title}`,
      `Subreddit: r/${item.subreddit} | Author: u/${item.author}`,
      `Type: ${item.kind} (${item.ext})`,
      item.width > 0 ? `Resolution: ${item.width} × ${item.height}` : null,
      `Size: ${item.fileSizeFormatted}`,
      `File: ${item.fileName}`,
      item.folderName ? `Folder: ${item.folderName}` : null
    ].filter(Boolean).join('\n');

    // Preload next image cleanly
    const next = state.libItems[state.lbIndex + 1];
    if (next && !next.isVideo) {
      const pre = new Image();
      pre.src = next.fileUrl;
    }
  }

  function applyLightboxTransform() {
    const img = $('lbImg');
    img.classList.toggle('actual', state.lbActual);
    img.style.transform = `rotate(${state.lbRotate}deg) scale(${state.lbZoom})`;
    $('lbZoomToggleBtn').textContent = state.lbActual ? '1:1' : state.lbZoom !== 1 ? `${Math.round(state.lbZoom * 100)}%` : 'Fit';
  }

  $('lbCloseBtn').addEventListener('click', closeLightbox);
  $('lbPrevBtn').addEventListener('click', () => { if (state.lbIndex > 0) { state.lbIndex--; renderLightboxItem(); } });
  $('lbNextBtn').addEventListener('click', () => { if (state.lbIndex < state.libItems.length - 1) { state.lbIndex++; renderLightboxItem(); } });
  $('lbRotateBtn').addEventListener('click', () => { state.lbRotate = (state.lbRotate + 90) % 360; applyLightboxTransform(); });
  $('lbZoomToggleBtn').addEventListener('click', () => {
    state.lbActual = !state.lbActual;
    state.lbZoom = 1;
    applyLightboxTransform();
  });
  $('lbInfoBtn').addEventListener('click', () => $('lbInfoCard').classList.toggle('hidden'));

  $('lbStage').addEventListener('wheel', (e) => {
    if ($('lbImg').classList.contains('hidden')) return;
    e.preventDefault();
    const factor = e.deltaY < 0 ? 1.18 : 1 / 1.18;
    state.lbZoom = Math.min(8, Math.max(0.4, state.lbZoom * factor));
    applyLightboxTransform();
  }, { passive: false });

  // Touch swipe navigation on mobile
  let touchStartX = 0, touchStartY = 0;
  $('lbStage').addEventListener('touchstart', (e) => {
    if (e.touches.length === 1) {
      touchStartX = e.touches[0].clientX;
      touchStartY = e.touches[0].clientY;
    }
  }, { passive: true });
  $('lbStage').addEventListener('touchend', (e) => {
    if (e.changedTouches.length === 1 && state.lbZoom <= 1.05 && !state.lbActual) {
      const dx = e.changedTouches[0].clientX - touchStartX;
      const dy = e.changedTouches[0].clientY - touchStartY;
      if (Math.abs(dx) > 55 && Math.abs(dx) > Math.abs(dy) * 1.4) {
        if (dx < 0 && state.lbIndex < state.libItems.length - 1) { state.lbIndex++; renderLightboxItem(); }
        else if (dx > 0 && state.lbIndex > 0) { state.lbIndex--; renderLightboxItem(); }
      }
    }
  }, { passive: true });

  $('lbDeleteBtn').addEventListener('click', deleteCurrentLightboxItem);
  async function deleteCurrentLightboxItem() {
    const item = state.libItems[state.lbIndex];
    if (!item) return;
    if (!confirm(`Delete "${item.fileName}" from storage?`)) return;

    $('lbVideo').pause();
    $('lbVideo').removeAttribute('src');
    $('lbVideo').load();

    try {
      await api(`/api/library/${encodeURIComponent(item.uniqueKey)}`, { method: 'DELETE' });
      showToast(`Deleted ${item.fileName}`);
      state.libItems.splice(state.lbIndex, 1);
      state.libTotal = Math.max(0, state.libTotal - 1);
      if (state.libItems.length === 0) {
        closeLightbox();
      } else {
        state.lbIndex = Math.min(state.lbIndex, state.libItems.length - 1);
        renderLightboxItem();
      }
      // Rebuild visible grid cleanly
      $('libGrid').innerHTML = '';
      renderLibraryCards(state.libItems, 0);
      $('libSummary').textContent = `Showing ${state.libItems.length.toLocaleString()} of ${state.libTotal.toLocaleString()} saved file(s)`;
    } catch (err) {
      showToast(`Delete failed: ${err.message}`);
    }
  }

  document.addEventListener('keydown', (e) => {
    if (state.lbIndex < 0) return;
    if (e.key === 'Escape') closeLightbox();
    else if (e.key === 'ArrowLeft' && state.lbIndex > 0) { state.lbIndex--; renderLightboxItem(); }
    else if (e.key === 'ArrowRight' && state.lbIndex < state.libItems.length - 1) { state.lbIndex++; renderLightboxItem(); }
    else if (e.key === ']') { state.lbRotate = (state.lbRotate + 90) % 360; applyLightboxTransform(); }
    else if (e.key === '[') { state.lbRotate = (state.lbRotate + 270) % 360; applyLightboxTransform(); }
    else if (e.key === '1') { state.lbActual = !state.lbActual; state.lbZoom = 1; applyLightboxTransform(); }
    else if (e.key === '0' || e.key.toLowerCase() === 'r') { state.lbActual = false; state.lbZoom = 1; state.lbRotate = 0; applyLightboxTransform(); }
    else if (e.key.toLowerCase() === 'i') $('lbInfoCard').classList.toggle('hidden');
    else if (e.key === 'Delete') deleteCurrentLightboxItem();
  });

  // --- Download Submissions ---
  async function submitDownload(downloadImmediately) {
    try {
      let res;
      if (state.dlSource === 'urls') {
        res = await api('/api/queue/urls', {
          method: 'POST',
          body: JSON.stringify({
            urls: $('dlUrlsInput').value,
            limit: parseInt($('dlUrlsLimit').value, 10) || 50,
            unlimited: $('dlUrlsUnlimited').checked,
            downloadImmediately
          })
        });
      } else if (state.dlSource === 'subreddit') {
        res = await api('/api/queue/subreddit', {
          method: 'POST',
          body: JSON.stringify({
            subreddit: $('dlSubInput').value,
            searchQuery: $('dlSubSearch').value,
            sort: $('dlSubSort').value,
            timeframe: $('dlSubTimeframe').value,
            limit: parseInt($('dlSubLimit').value, 10) || 50,
            unlimited: $('dlSubUnlimited').checked,
            deepSweep: $('dlSubDeepSweep').checked,
            downloadImmediately
          })
        });
      } else {
        res = await api('/api/queue/user', {
          method: 'POST',
          body: JSON.stringify({
            username: $('dlUserInput').value,
            sort: $('dlUserSort').value,
            timeframe: 'All',
            limit: parseInt($('dlUserLimit').value, 10) || 50,
            unlimited: $('dlUserUnlimited').checked,
            deepSweep: $('dlUserDeepSweep').checked,
            downloadImmediately
          })
        });
      }
      showToast(res.message || 'Started');
      document.querySelector('.nav-btn[data-tab="queue"]').click();
    } catch (err) {
      showToast(err.message);
    }
  }

  $('dlFetchDownloadBtn').addEventListener('click', () => submitDownload(true));
  $('dlScanOnlyBtn').addEventListener('click', () => submitDownload(false));

  // --- Queue ---
  async function refreshQueue() {
    const data = await api('/api/queue');
    const st = data.status;
    $('qStatsText').textContent = `Total: ${st.totalQueue} • Selected: ${st.selectedCount} • Done: ${st.completedCount} • Skipped: ${st.skippedCount} • Failed: ${st.failedCount}`;

    const list = $('queueList');
    if (!data.items || data.items.length === 0) {
      list.innerHTML = '<div class="card muted" style="text-align:center;padding:28px;">Queue is empty — switch to Download to add Reddit links, subreddits, or users.</div>';
      return;
    }

    list.innerHTML = '';
    const frag = document.createDocumentFragment();
    for (const item of data.items.slice(0, 300)) {
      const row = document.createElement('div');
      row.className = 'q-row';
      row.innerHTML = `
        <input type="checkbox" ${item.isSelected ? 'checked' : ''} />
        <div class="q-info">
          <div class="q-title">${escapeHtml(item.title)}</div>
          <div class="q-sub">${escapeHtml(item.kindBadge)} • ${escapeHtml(item.subreddit)} • ${escapeHtml(item.author)} • ${escapeHtml(item.fileName)}</div>
          ${item.status === 'Downloading' || item.status === 'Muxing' ? `<div class="q-bar"><div style="width:${Math.round(item.progressPercent)}%"></div></div>` : ''}
        </div>
        <span class="q-status st-${escapeHtml(item.status)}">${escapeHtml(item.statusText)}</span>
        <button class="btn btn-secondary btn-sm" title="Remove">✕</button>
      `;
      row.querySelector('input').addEventListener('change', (ev) =>
        api(`/api/queue/${encodeURIComponent(item.uniqueKey)}/select`, { method: 'PATCH', body: JSON.stringify({ selected: ev.target.checked }) }));
      row.querySelector('button').addEventListener('click', () =>
        api(`/api/queue/${encodeURIComponent(item.uniqueKey)}`, { method: 'DELETE' }));
      frag.appendChild(row);
    }
    list.appendChild(frag);
  }

  $('qDownloadSelectedBtn').addEventListener('click', () => api('/api/queue/download', { method: 'POST' }).then(r => showToast(r.message)).catch(e => showToast(e.message)));
  $('qPauseBtn').addEventListener('click', () => api('/api/queue/pause', { method: 'POST' }));
  $('qCancelBtn').addEventListener('click', () => api('/api/queue/cancel', { method: 'POST' }));
  $('qRetryBtn').addEventListener('click', () => api('/api/queue/retry', { method: 'POST' }).then(r => showToast(r.message)).catch(e => showToast(e.message)));
  $('qClearDoneBtn').addEventListener('click', () => api('/api/queue/clear-completed', { method: 'POST' }));
  $('qClearAllBtn').addEventListener('click', () => { if (confirm('Clear entire download queue?')) api('/api/queue/clear', { method: 'POST' }); });

  // --- Watchlist ---
  async function refreshWatchlist() {
    const data = await api('/api/watchlist');
    const wrap = $('watchlistRows');
    if (!data.entries || data.entries.length === 0) {
      wrap.innerHTML = '<div class="card muted" style="text-align:center;padding:24px;">No Watchlist entries yet. Add a subreddit or user above!</div>';
      return;
    }

    wrap.innerHTML = '';
    for (const entry of data.entries) {
      const row = document.createElement('div');
      row.className = 'wl-row';
      const label = entry.sourceMode === 'User' ? `u/${entry.target}` : `r/${entry.target}`;
      const synced = entry.lastSyncedUtc ? `Last sync: ${new Date(entry.lastSyncedUtc).toLocaleString()} (${entry.lastMediaFound} found)` : 'Never synced';

      row.innerHTML = `
        <input type="checkbox" ${entry.enabled ? 'checked' : ''} title="Enable/Disable" />
        <div class="wl-name">${escapeHtml(label)}</div>
        <select class="wl-sort">
          <option value="New">New</option><option value="Hot">Hot</option><option value="Top">Top</option><option value="Rising">Rising</option>
        </select>
        <input class="wl-limit" type="number" min="0" max="100000" value="${entry.isUnlimited ? 0 : entry.limit}" style="width:82px" title="0 = Unlimited" />
        <div class="wl-meta">${escapeHtml(synced)}</div>
        <button class="btn btn-primary btn-sm wl-sync">Sync</button>
        <button class="btn btn-danger btn-sm wl-del">Remove</button>
      `;

      const sortSel = row.querySelector('.wl-sort');
      sortSel.value = entry.sort;
      const limitInp = row.querySelector('.wl-limit');
      const chk = row.querySelector('input[type="checkbox"]');

      const saveRow = async () => {
        const lim = parseInt(limitInp.value, 10) || 0;
        await api(`/api/watchlist/${encodeURIComponent(entry.id)}`, {
          method: 'PUT',
          body: JSON.stringify({
            sourceMode: entry.sourceMode,
            target: entry.target,
            sort: sortSel.value,
            timeframe: entry.timeframe,
            limit: lim,
            isUnlimited: lim <= 0,
            deepSweep: entry.deepSweep,
            enabled: chk.checked
          })
        });
        showToast(`Saved ${label}`);
      };

      chk.addEventListener('change', saveRow);
      sortSel.addEventListener('change', saveRow);
      limitInp.addEventListener('change', saveRow);
      row.querySelector('.wl-sync').addEventListener('click', () =>
        api(`/api/watchlist/sync?id=${encodeURIComponent(entry.id)}`, { method: 'POST' }).then(r => showToast(r.message)).catch(e => showToast(e.message)));
      row.querySelector('.wl-del').addEventListener('click', () =>
        api(`/api/watchlist/${encodeURIComponent(entry.id)}`, { method: 'DELETE' }).then(() => { showToast(`Removed ${label}`); refreshWatchlist(); }));

      wrap.appendChild(row);
    }
  }

  $('wlAddBtn').addEventListener('click', async () => {
    const target = $('wlNewTarget').value.trim();
    if (!target) return;
    const lim = parseInt($('wlNewLimit').value, 10) || 0;
    try {
      await api('/api/watchlist', {
        method: 'POST',
        body: JSON.stringify({
          sourceMode: $('wlNewMode').value,
          target,
          sort: $('wlNewSort').value,
          timeframe: 'All',
          limit: lim,
          isUnlimited: lim <= 0,
          deepSweep: false,
          enabled: true
        })
      });
      $('wlNewTarget').value = '';
      showToast('Added to Watchlist');
      refreshWatchlist();
    } catch (err) {
      showToast(err.message);
    }
  });

  $('wlSyncAllBtn').addEventListener('click', () =>
    api('/api/watchlist/sync', { method: 'POST' }).then(r => showToast(r.message)).catch(e => showToast(e.message)));

  // --- Settings & Native Folder Browser ---
  async function loadSettings() {
    const s = await api('/api/settings');
    $('setOutputDir').value = s.outputDirectory || '';
    $('setFolderOrg').value = s.folderOrganization || 'SmartBySource';
    $('setConcurrency').value = s.maxConcurrency ?? 4;
    $('setBandwidth').value = s.maxBandwidthKBps ?? 0;
    $('setWebpMode').value = s.webpConversionMode || 'KeepOriginal';
    $('setAutoSyncHours').value = s.autoSyncWatchlistIntervalHours ?? 0;
    $('setNsfwFilter').value = s.nsfwFilter || 'All';
    $('setGalleryFolder').checked = !!s.putGalleriesInOwnFolder;
    $('setGroupUsers').checked = !!s.groupUserDownloadsInUserFolder;
    $('setSkipExisting').checked = !!s.skipExisting;
    $('setShaDedup').checked = !!s.enableContentHashDeduplication;
    $('setDhashDedup').checked = !!s.enablePerceptualDeduplication;
    $('setHdUpgrade').checked = !!s.upgradeLowerResVisualDuplicates;
    $('setEmbedMp4').checked = !!s.embedMp4Metadata;
    $('setExternalResolvers').checked = !!s.enableExternalHostResolvers;
    renderNetworkEndpoints(s.accessibleEndpoints || []);
  }

  function renderNetworkEndpoints(endpoints) {
    const wrap = $('netEndpointsList');
    if (!wrap) return;
    if (!endpoints || endpoints.length === 0) {
      wrap.innerHTML = '<div class="muted" style="font-size:12px;">No network endpoints reported.</div>';
      return;
    }
    wrap.innerHTML = '';
    for (const ep of endpoints) {
      const row = document.createElement('div');
      row.className = 'net-row';
      row.innerHTML = `
        <span class="net-tag net-${escapeHtml(ep.kind)}">${escapeHtml(ep.providerLabel)}</span>
        <span class="net-url">${escapeHtml(ep.url)}</span>
        <span class="muted" style="font-size:11.5px;margin-right:auto;">${escapeHtml(ep.interfaceName)}</span>
        <button class="btn btn-secondary btn-sm copy-net-btn" type="button">Copy</button>
      `;
      row.querySelector('.copy-net-btn').addEventListener('click', async () => {
        try {
          await navigator.clipboard.writeText(ep.url);
          showToast(`Copied ${ep.url}`);
        } catch {
          showToast(ep.url);
        }
      });
      wrap.appendChild(row);
    }
  }

  $('refreshNetBtn').addEventListener('click', async () => {
    const data = await api('/api/network/interfaces');
    renderNetworkEndpoints(data.accessibleEndpoints || []);
    showToast('Refreshed VPN & LAN interfaces');
  });

  $('saveSettingsBtn').addEventListener('click', async () => {
    try {
      await api('/api/settings', {
        method: 'PUT',
        body: JSON.stringify({
          outputDirectory: $('setOutputDir').value.trim(),
          folderOrganization: $('setFolderOrg').value,
          maxConcurrency: parseInt($('setConcurrency').value, 10) || 4,
          maxBandwidthKBps: parseInt($('setBandwidth').value, 10) || 0,
          webpConversionMode: $('setWebpMode').value,
          autoSyncWatchlistIntervalHours: parseInt($('setAutoSyncHours').value, 10) || 0,
          nsfwFilter: $('setNsfwFilter').value,
          putGalleriesInOwnFolder: $('setGalleryFolder').checked,
          groupUserDownloadsInUserFolder: $('setGroupUsers').checked,
          skipExisting: $('setSkipExisting').checked,
          enableContentHashDeduplication: $('setShaDedup').checked,
          enablePerceptualDeduplication: $('setDhashDedup').checked,
          upgradeLowerResVisualDuplicates: $('setHdUpgrade').checked,
          embedMp4Metadata: $('setEmbedMp4').checked,
          enableExternalHostResolvers: $('setExternalResolvers').checked
        })
      });
      showToast('Settings saved & synced!');
    } catch (err) {
      showToast(err.message);
    }
  });

  $('cleanEmptyBtn').addEventListener('click', async () => {
    const res = await api('/api/maintenance/clean-empty-folders', { method: 'POST' });
    showToast(`Removed ${res.removed} empty folder(s)`);
  });

  $('pruneHistoryBtn').addEventListener('click', async () => {
    const res = await api('/api/maintenance/prune-history', { method: 'POST' });
    showToast(`Pruned ${res.removed} missing history entry(s)`);
  });

  $('changePassBtn').addEventListener('click', async () => {
    try {
      const res = await api('/api/auth/change-password', {
        method: 'POST',
        body: JSON.stringify({
          newUsername: $('secNewUser').value.trim(),
          currentPassword: $('secCurPass').value,
          newPassword: $('secNewPass').value
        })
      });
      $('secCurPass').value = '';
      $('secNewPass').value = '';
      $('secNewUser').value = '';
      state.username = res.username;
      $('authUserBadge').textContent = `@${res.username}`;
      showToast('Credentials updated');
    } catch (err) {
      showToast(err.message);
    }
  });

  async function refreshLogs() {
    const data = await api('/api/logs');
    const box = $('logsBox');
    box.textContent = (data.logs || []).join('\n');
    box.scrollTop = box.scrollHeight;
  }
  $('refreshLogsBtn').addEventListener('click', refreshLogs);

  // Native OS Folder Browser
  async function openFolderBrowser(startPath) {
    $('folderModal').classList.remove('hidden');
    await browseFolder(startPath || '');
  }

  async function browseFolder(path) {
    try {
      const data = await api(`/api/fs/browse?path=${encodeURIComponent(path || '')}`);
      state.folderCurrent = data.current || '';
      state.folderParent = data.parent ?? null;
      $('folderCurrentPath').value = state.folderCurrent || '(Select Drive)';
      const list = $('folderList');
      list.innerHTML = '';
      for (const dir of data.directories || []) {
        const btn = document.createElement('button');
        btn.className = 'folder-item';
        btn.textContent = `📁 ${dir.name}`;
        btn.addEventListener('click', () => browseFolder(dir.path));
        list.appendChild(btn);
      }
    } catch (err) {
      showToast(err.message);
    }
  }

  $('browseDirBtn').addEventListener('click', () => openFolderBrowser($('setOutputDir').value.trim()));
  $('folderModalClose').addEventListener('click', () => $('folderModal').classList.add('hidden'));
  $('folderUpBtn').addEventListener('click', () => browseFolder(state.folderParent || ''));
  $('folderSelectBtn').addEventListener('click', () => {
    if (state.folderCurrent) $('setOutputDir').value = state.folderCurrent;
    $('folderModal').classList.add('hidden');
  });

  function escapeHtml(s) {
    return String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  }

  checkAuth().catch(err => showToast(err.message));
})();
