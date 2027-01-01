(() => {
  'use strict';

  // Zero-Stale-Cache-Guard: Falls der Browser eine ältere gecachte index.html zusammen mit neuerer app.js
  // ausgeliefert hat, einmalig mit Cache-Busting neu laden, damit Event-Handler und Layout zusammenpassen.
  const JS_UI_VERSION = 11;
  const htmlUiVersion = parseInt(document.documentElement.getAttribute('data-ui-version') || '0', 10);
  if (htmlUiVersion !== JS_UI_VERSION) {
    try {
      const reloadKey = `tt_html_reload_v${JS_UI_VERSION}`;
      if (sessionStorage.getItem(reloadKey) !== '1') {
        sessionStorage.setItem(reloadKey, '1');
        window.location.replace(`/?v=${JS_UI_VERSION}&t=${Date.now()}`);
        return;
      }
    } catch {}
  }

  const PRESETS = {
    '5m':  { label: 'Letzte 5 Min',   seconds: 5 * 60 },
    '1h':  { label: 'Letzte 1 Std',   seconds: 60 * 60 },
    '24h': { label: 'Letzte 24 Std',  seconds: 24 * 60 * 60 },
    '7d':  { label: 'Letzte 7 Tage',  seconds: 7 * 24 * 60 * 60 },
    '30d': { label: 'Letzte 30 Tage', seconds: 30 * 24 * 60 * 60 },
    'all': { label: 'Gesamtzeitraum', seconds: null }
  };

  function getThemeColors() {
    const isDark = document.documentElement.getAttribute('data-theme') === 'dark';
    return isDark
      ? {
          isDark: true,
          down: '#3B82F6',
          downStroke: '#60A5FA',
          up: '#A855F7',
          upStroke: '#C084FC',
          track: '#1E274A',
          nodeStroke: '#11172E',
          sankeyStartDown: '#2563EB',
          sankeyStartUp: '#9333EA',
          localAccent: '#2DD4BF',
          appStackPalette: ['#3B82F6', '#A855F7', '#38BDF8', '#E879F9', '#818CF8', '#2DD4BF', '#64748B'],
          hmEmpty: '#151D3B',
          hmScale: ['#1D2F6F', '#2563EB', '#7C3AED', '#C026D3'],
          hmLocalScale: ['#134E4A', '#0F766E', '#14B8A6', '#5EEAD4']
        }
      : {
          isDark: false,
          down: '#1D4ED8',
          downStroke: '#1E3A8A',
          up: '#9333EA',
          upStroke: '#6B21A8',
          track: '#E8ECF7',
          nodeStroke: '#FFFFFF',
          sankeyStartDown: '#1E40AF',
          sankeyStartUp: '#7C3AED',
          localAccent: '#0D9488',
          appStackPalette: ['#1D4ED8', '#7C3AED', '#0284C7', '#C026D3', '#4F46E5', '#0D9488', '#64748B'],
          hmEmpty: '#EBEEF9',
          hmScale: ['#C7D2FE', '#3B82F6', '#7C3AED', '#9333EA'],
          hmLocalScale: ['#CCFBF1', '#2DD4BF', '#0D9488', '#115E59']
        };
  }

  function loadBoolPref(key, fallback) {
    try {
      const v = localStorage.getItem(key);
      return v === null ? fallback : v === 'true';
    } catch {
      return fallback;
    }
  }

  const state = {
    status: null,
    budget: null,
    preset: '24h',
    scope: 'all', // 'all' | 'external' | 'local'
    view: 'list', // 'list' | 'sankey' | 'chronicle' | 'analytics'
    chronicleMode: 'days', // 'days' | 'months' | 'forecast'
    timelineMode: 'total', // 'total' | 'apps'
    analyticsTab: 'heatmap', // 'heatmap' | 'treemap' | 'quadrant'
    treemapColorMode: 'ratio', // 'ratio' | 'scope'
    treemapZoomApp: null,
    selectedApp: null,
    selectedHost: null,
    search: '',
    groupDomains: loadBoolPref('tt_group_domains', false),
    expandedDomains: new Set(),
    isPaused: false,
    presetRange: null,
    customRange: null, // { from, to, label } aus dem Chronik-Drilldown
    brushRange: null,
    summary: null,
    timeline: null,
    sankey: null,
    chronicle: null,
    heatmap: null,
    treemap: null,
    latestLiveTick: null,
    liveBonusIn: 0,
    liveBonusOut: 0,
    liveBonusExt: 0,
    liveBonusLoc: 0,
    isProgrammaticBrush: false,
    isBrushDragging: false,
    isSankeyHovered: false,
    isTreemapHovered: false,
    modalOpen: false,
    idlePopoverOpen: false,
    inspectedApp: null,
    inspectedHost: null,
    aliasTargetHost: null,
    sseConnected: false,
    lastTrafficSeenAt: Date.now(),
    lastLiveSyncAt: Date.now(),
    lastBudgetSyncAt: 0,
    lastTreemapSyncAt: 0
  };

  // DOM-Referenzen
  const el = {
    modeBanner: document.getElementById('mode-banner'),
    modeBannerBadge: document.getElementById('mode-banner-badge'),
    modeBannerText: document.getElementById('mode-banner-text'),
    modeBannerClose: document.getElementById('mode-banner-close'),
    livePill: document.getElementById('live-pill'),
    liveStatusText: document.getElementById('live-status-text'),
    presetBar: document.getElementById('preset-bar'),
    scopeBar: document.getElementById('scope-bar'),
    scopeSplitPill: document.getElementById('scope-split-pill'),
    dockExtTotal: document.getElementById('dock-ext-total'),
    dockLocTotal: document.getElementById('dock-loc-total'),
    dockBudgetPill: document.getElementById('dock-budget-pill'),
    dockBudgetText: document.getElementById('dock-budget-text'),
    dockBudgetFill: document.getElementById('dock-budget-fill'),
    timelineModeToggle: document.getElementById('timeline-mode-toggle'),
    dockLegendItems: document.getElementById('dock-legend-items'),
    searchInput: document.getElementById('search-input'),
    searchClear: document.getElementById('search-clear'),
    viewSwitcher: document.getElementById('view-switcher'),
    idleBtn: document.getElementById('idle-btn'),
    idlePopover: document.getElementById('idle-popover'),
    idlePopoverSub: document.getElementById('idle-popover-sub'),
    idlePopoverClose: document.getElementById('idle-popover-close'),
    idleSessionsList: document.getElementById('idle-sessions-list'),
    pauseBtn: document.getElementById('pause-btn'),
    pauseIconPause: document.getElementById('pause-icon-pause'),
    pauseIconPlay: document.getElementById('pause-icon-play'),
    themeBtn: document.getElementById('theme-btn'),
    themeIconMoon: document.getElementById('theme-icon-moon'),
    themeIconSun: document.getElementById('theme-icon-sun'),
    csvExportBtn: document.getElementById('csv-export-btn'),
    settingsBtn: document.getElementById('settings-btn'),
    headerDeleteBtn: document.getElementById('header-delete-btn'),
    filterBar: document.getElementById('filter-bar'),
    filterChips: document.getElementById('filter-chips'),
    clearAllFilters: document.getElementById('clear-all-filters'),
    viewList: document.getElementById('view-list'),
    viewSankey: document.getElementById('view-sankey'),
    viewChronicle: document.getElementById('view-chronicle'),
    viewAnalytics: document.getElementById('view-analytics'),
    appsList: document.getElementById('apps-list'),
    hostsList: document.getElementById('hosts-list'),
    appsCount: document.getElementById('apps-count'),
    hostsCount: document.getElementById('hosts-count'),
    appsSubtitle: document.getElementById('apps-subtitle'),
    hostsSubtitle: document.getElementById('hosts-subtitle'),
    groupDomainsBtn: document.getElementById('group-domains-btn'),
    sankeyGroupBtn: document.getElementById('sankey-group-btn'),
    treemapGroupBtn: document.getElementById('treemap-group-btn'),
    sankeyContainer: document.getElementById('sankey-container'),
    sankeySummaryBadge: document.getElementById('sankey-summary-badge'),
    chronicleModeBadge: document.getElementById('chronicle-mode-badge'),
    chronicleSubtitle: document.getElementById('chronicle-subtitle'),
    chronicleModeToggle: document.getElementById('chronicle-mode-toggle'),
    chronicleContainer: document.getElementById('chronicle-container'),
    kpiTodayLabel: document.getElementById('kpi-today-label'),
    kpiTodayTotal: document.getElementById('kpi-today-total'),
    kpiTodaySub: document.getElementById('kpi-today-sub'),
    kpiMonthLabel: document.getElementById('kpi-month-label'),
    kpiMonthTotal: document.getElementById('kpi-month-total'),
    kpiMonthSub: document.getElementById('kpi-month-sub'),
    kpiBudgetConfigBtn: document.getElementById('kpi-budget-config-btn'),
    kpiBudgetBarWrap: document.getElementById('kpi-budget-bar-wrap'),
    kpiBudgetFill: document.getElementById('kpi-budget-fill'),
    kpiAvgLabel: document.getElementById('kpi-avg-label'),
    kpiAvgTotal: document.getElementById('kpi-avg-total'),
    kpiAvgSub: document.getElementById('kpi-avg-sub'),
    kpiPeakLabel: document.getElementById('kpi-peak-label'),
    kpiPeakTotal: document.getElementById('kpi-peak-total'),
    kpiPeakSub: document.getElementById('kpi-peak-sub'),
    analyticsSubtabs: document.getElementById('analytics-subtabs'),
    analyticsCtrlHeatmap: document.getElementById('analytics-ctrl-heatmap'),
    analyticsCtrlTreemap: document.getElementById('analytics-ctrl-treemap'),
    analyticsCtrlQuadrant: document.getElementById('analytics-ctrl-quadrant'),
    hmInsightPeak: document.getElementById('hm-insight-peak'),
    hmInsightDay: document.getElementById('hm-insight-day'),
    hmInsightNight: document.getElementById('hm-insight-night'),
    treemapBackBtn: document.getElementById('treemap-back-btn'),
    treemapColorToggle: document.getElementById('treemap-color-toggle'),
    heatmapStage: document.getElementById('heatmap-stage'),
    treemapStage: document.getElementById('treemap-stage'),
    quadrantStage: document.getElementById('quadrant-stage'),
    gaugeSvg: d3.select('#gauge-svg'),
    gaugeDownTotal: document.getElementById('gauge-down-total'),
    gaugeUpTotal: document.getElementById('gauge-up-total'),
    gaugeDownLive: document.getElementById('gauge-down-live'),
    gaugeUpLive: document.getElementById('gauge-up-live'),
    gaugeTotal: document.getElementById('gauge-total'),
    periodDeltaBadge: document.getElementById('period-delta-badge'),
    timelineWindowPill: document.getElementById('timeline-window-pill'),
    timelineWindowLabel: document.getElementById('timeline-window-label'),
    brushResetBtn: document.getElementById('brush-reset-btn'),
    timelineContainer: document.getElementById('timeline-container'),
    deleteModal: document.getElementById('delete-modal'),
    deleteModalTitle: document.getElementById('delete-modal-title'),
    deleteModalDesc: document.getElementById('delete-modal-desc'),
    deleteModalActions: document.getElementById('delete-modal-actions'),
    aliasModal: document.getElementById('alias-modal'),
    aliasModalHost: document.getElementById('alias-modal-host'),
    aliasModalClose: document.getElementById('alias-modal-close'),
    aliasForm: document.getElementById('alias-form'),
    aliasInput: document.getElementById('alias-input'),
    aliasRemoveBtn: document.getElementById('alias-remove-btn'),
    aliasCancelBtn: document.getElementById('alias-cancel-btn'),
    inspectorModal: document.getElementById('inspector-modal'),
    inspectorClose: document.getElementById('inspector-close'),
    inspectorIcon: document.getElementById('inspector-icon'),
    inspectorTitle: document.getElementById('inspector-title'),
    inspectorNewBadge: document.getElementById('inspector-new-badge'),
    inspectorSub: document.getElementById('inspector-sub'),
    inspectorPath: document.getElementById('inspector-path'),
    inspectorExplorerBtn: document.getElementById('inspector-explorer-btn'),
    inspectorFirstSeen: document.getElementById('inspector-first-seen'),
    inspectorLastSeen: document.getElementById('inspector-last-seen'),
    inspectorDown: document.getElementById('inspector-down'),
    inspectorUp: document.getElementById('inspector-up'),
    inspectorExt: document.getElementById('inspector-ext'),
    inspectorLoc: document.getElementById('inspector-loc'),
    inspectorIgnoreBtn: document.getElementById('inspector-ignore-btn'),
    inspectorDeleteBtn: document.getElementById('inspector-delete-btn'),
    hostInspectorModal: document.getElementById('host-inspector-modal'),
    hostInspClose: document.getElementById('host-insp-close'),
    hostInspTitle: document.getElementById('host-insp-title'),
    hostInspScopeBadge: document.getElementById('host-insp-scope-badge'),
    hostInspSub: document.getElementById('host-insp-sub'),
    hostInspFirst: document.getElementById('host-insp-first'),
    hostInspLast: document.getElementById('host-insp-last'),
    hostInspDown: document.getElementById('host-insp-down'),
    hostInspUp: document.getElementById('host-insp-up'),
    hostInspSparkArea: document.getElementById('host-insp-spark-area'),
    hostInspSparkLine: document.getElementById('host-insp-spark-line'),
    hostInspIps: document.getElementById('host-insp-ips'),
    hostInspApps: document.getElementById('host-insp-apps'),
    hostInspAliasBtn: document.getElementById('host-insp-alias-btn'),
    hostInspIgnoreBtn: document.getElementById('host-insp-ignore-btn'),
    hostInspDeleteBtn: document.getElementById('host-insp-delete-btn'),
    settingsModal: document.getElementById('settings-modal'),
    settingsClose: document.getElementById('settings-close'),
    settingsVersionBadge: document.getElementById('settings-version-badge'),
    setAutostart: document.getElementById('set-autostart'),
    setMulticast: document.getElementById('set-multicast'),
    setReverseDns: document.getElementById('set-reverse-dns'),
    setNotifyNew: document.getElementById('set-notify-new'),
    setTrayFlyout: document.getElementById('set-tray-flyout'),
    setSpeedOverlay: document.getElementById('set-speed-overlay'),
    setAppWindow: document.getElementById('set-app-window'),
    openAppWindowBtn: document.getElementById('open-app-window-btn'),
    guardForm: document.getElementById('guard-form'),
    setIdleMin: document.getElementById('set-idle-min'),
    setUploadAlertMb: document.getElementById('set-upload-alert-mb'),
    budgetForm: document.getElementById('budget-form'),
    setBudgetGb: document.getElementById('set-budget-gb'),
    setBudgetPeriod: document.getElementById('set-budget-period'),
    setBudgetWarn: document.getElementById('set-budget-warn'),
    budgetSettingsStatus: document.getElementById('budget-settings-status'),
    settingsAliasesList: document.getElementById('settings-aliases-list'),
    ignoreAddForm: document.getElementById('ignore-add-form'),
    ignoreKind: document.getElementById('ignore-kind'),
    ignorePattern: document.getElementById('ignore-pattern'),
    ignoreRulesList: document.getElementById('ignore-rules-list'),
    dbStatSize: document.getElementById('db-stat-size'),
    dbStatRows: document.getElementById('db-stat-rows'),
    dbStatApps: document.getElementById('db-stat-apps'),
    dbStatDns: document.getElementById('db-stat-dns'),
    dbOptimizeBtn: document.getElementById('db-optimize-btn'),
    dbBackupBtn: document.getElementById('db-backup-btn'),
    dbRestoreBtn: document.getElementById('db-restore-btn'),
    dbRestoreInput: document.getElementById('db-restore-input'),
    toast: document.getElementById('toast'),
    tooltip: document.getElementById('chart-tooltip')
  };

  let summaryAbort = null;
  let timelineAbort = null;
  let sankeyAbort = null;
  let chronicleAbort = null;
  let heatmapAbort = null;
  let treemapAbort = null;
  let brushThrottleTimer = null;
  let searchDebounceTimer = null;
  let toastTimer = null;
  let liveEventSource = null;
  let liveSyncInFlight = false;
  let tlScaffold = null;

  // O(1)-DOM-Referenz-Caches für sekündliche Live-Badge-Updates (kein querySelectorAll pro Tick)
  const appRowRefs = new Map();
  const hostRowRefs = new Map();

  // =========================================================
  // Gesicherter Fetch-Helfer für schreibende Anfragen (sendet stets X-TrafficTrace: 1)
  // =========================================================
  function apiMutate(url, method, bodyObj) {
    const opts = {
      method,
      headers: { 'X-TrafficTrace': '1' }
    };
    if (bodyObj !== undefined) {
      opts.headers['Content-Type'] = 'application/json';
      opts.body = JSON.stringify(bodyObj);
    }
    return fetch(url, opts);
  }

  // =========================================================
  // Formatierungs-Hilfsfunktionen (Bytes, Raten, Zeitstempel, HTML-Escaping)
  // =========================================================
  const numFmt1 = new Intl.NumberFormat('de-DE', { maximumFractionDigits: 1, minimumFractionDigits: 1 });
  const numFmt2 = new Intl.NumberFormat('de-DE', { maximumFractionDigits: 2, minimumFractionDigits: 2 });
  const numFmt0 = new Intl.NumberFormat('de-DE', { maximumFractionDigits: 0 });

  function formatBytes(bytes) {
    if (!bytes || bytes <= 0) return '0 B';
    const units = ['B', 'KB', 'MB', 'GB', 'TB'];
    let val = bytes;
    let i = 0;
    while (val >= 1024 && i < units.length - 1) {
      val /= 1024;
      i++;
    }
    if (i === 0) return `${numFmt0.format(val)} B`;
    if (val >= 100) return `${numFmt0.format(val)} ${units[i]}`;
    if (val >= 10) return `${numFmt1.format(val)} ${units[i]}`;
    return `${numFmt2.format(val)} ${units[i]}`;
  }

  function formatRate(bytesPerSec) {
    if (!bytesPerSec || bytesPerSec <= 0) return '0 KB/s';
    const kb = bytesPerSec / 1024;
    if (kb < 1000) return `${kb < 10 ? numFmt1.format(kb) : numFmt0.format(kb)} KB/s`;
    const mb = kb / 1024;
    return `${mb < 10 ? numFmt2.format(mb) : numFmt1.format(mb)} MB/s`;
  }

  function formatDateTime(tsUnix) {
    if (!tsUnix || tsUnix <= 0) return '—';
    return new Date(tsUnix * 1000).toLocaleString('de-DE', {
      day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit'
    });
  }

  function formatRangeLabel(fromUnix, toUnix) {
    const d1 = new Date(fromUnix * 1000);
    const d2 = new Date(toUnix * 1000);
    const sameDay = d1.toDateString() === d2.toDateString();
    const span = toUnix - fromUnix;
    const timeOpt = span <= 360
      ? { hour: '2-digit', minute: '2-digit', second: '2-digit' }
      : { hour: '2-digit', minute: '2-digit' };
    const dateTimeOpt = { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit' };
    if (sameDay) {
      return `${d1.toLocaleTimeString('de-DE', timeOpt)} – ${d2.toLocaleTimeString('de-DE', timeOpt)}`;
    }
    return `${d1.toLocaleString('de-DE', dateTimeOpt)} – ${d2.toLocaleString('de-DE', dateTimeOpt)}`;
  }

  function formatBucketTime(tsUnix, stepSeconds) {
    const d = new Date(tsUnix * 1000);
    if (stepSeconds < 60) return d.toLocaleTimeString('de-DE', { hour: '2-digit', minute: '2-digit', second: '2-digit' });
    if (stepSeconds >= 86400) return d.toLocaleDateString('de-DE', { day: '2-digit', month: '2-digit', year: 'numeric' });
    return d.toLocaleString('de-DE', { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit' });
  }

  function escapeHtml(str) {
    return String(str)
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;')
      .replace(/'/g, '&#39;');
  }

  function iconUrl(appName) {
    return `/api/icon?name=${encodeURIComponent(appName || 'Unknown')}`;
  }

  function showToast(message) {
    if (!message) return;
    el.toast.textContent = message;
    el.toast.classList.remove('hidden');
    if (toastTimer) clearTimeout(toastTimer);
    toastTimer = setTimeout(() => el.toast.classList.add('hidden'), 3400);
  }

  // =========================================================
  // Farbschema (Hell / Dunkel) und Domain-Gruppierung
  // =========================================================
  function syncThemeIcons() {
    const isDark = document.documentElement.getAttribute('data-theme') === 'dark';
    el.themeIconMoon.classList.toggle('hidden', isDark);
    el.themeIconSun.classList.toggle('hidden', !isDark);
    el.themeBtn.title = isDark ? 'Zu hellem Design wechseln' : 'Zu Dark Mode wechseln';
  }

  function toggleTheme() {
    const isDark = document.documentElement.getAttribute('data-theme') === 'dark';
    const next = isDark ? 'light' : 'dark';
    if (next === 'dark') {
      document.documentElement.setAttribute('data-theme', 'dark');
    } else {
      document.documentElement.removeAttribute('data-theme');
    }
    try { localStorage.setItem('tt_theme', next); } catch {}
    syncThemeIcons();
    // D3-Visualisierungen mit aktualisierten Theme-Farben neu zeichnen
    gaugeInitialized = false;
    renderGauge(false);
    renderTimeline(true);
    if (state.view === 'sankey') renderSankey();
    if (state.view === 'chronicle') renderChronicle();
    if (state.view === 'analytics') renderActiveAnalyticsTab();
  }

  function syncGroupDomainsButtons() {
    [el.groupDomainsBtn, el.sankeyGroupBtn, el.treemapGroupBtn].forEach(btn => {
      if (!btn) return;
      btn.classList.toggle('active', state.groupDomains);
      btn.setAttribute('aria-pressed', String(state.groupDomains));
    });
  }

  function toggleGroupDomains() {
    state.groupDomains = !state.groupDomains;
    state.selectedHost = null;
    state.expandedDomains.clear();
    try { localStorage.setItem('tt_group_domains', String(state.groupDomains)); } catch {}
    syncGroupDomainsButtons();
    refreshAll(false);
  }

  function syncPauseUi() {
    el.pauseBtn.classList.toggle('active', state.isPaused);
    el.pauseIconPause.classList.toggle('hidden', state.isPaused);
    el.pauseIconPlay.classList.toggle('hidden', !state.isPaused);
    el.pauseBtn.title = state.isPaused ? 'Aufzeichnung fortsetzen' : 'Aufzeichnung pausieren';
    el.livePill.classList.toggle('paused', state.isPaused);
    if (state.isPaused) {
      el.liveStatusText.textContent = 'Pausiert';
    } else if (!el.livePill.classList.contains('offline')) {
      el.liveStatusText.textContent = 'Live';
    }
  }

  async function togglePause() {
    const target = !state.isPaused;
    try {
      const res = await apiMutate('/api/pause', 'POST', { paused: target });
      if (!res.ok) return;
      const data = await res.json();
      state.isPaused = Boolean(data.isPaused);
      syncPauseUi();
      showToast(state.isPaused ? 'Traffic-Aufzeichnung pausiert.' : 'Traffic-Aufzeichnung läuft wieder.');
    } catch (err) {
      console.error('Pause toggle error:', err);
    }
  }

  // =========================================================
  // Zeitraum- und Query-Hilfsfunktionen
  // =========================================================
  function computePresetRange(presetKey) {
    const now = Math.floor(Date.now() / 1000);
    const cfg = PRESETS[presetKey] || PRESETS['24h'];
    if (cfg.seconds === null) {
      const minTs = state.status && state.status.minTimestamp > 0 ? state.status.minTimestamp : now - 30 * 86400;
      return [minTs, Math.max(now, minTs + 60)];
    }
    return [now - cfg.seconds, now];
  }

  function getBaseRange() {
    if (state.customRange) return [state.customRange.from, state.customRange.to];
    return state.presetRange || computePresetRange(state.preset);
  }

  function getActiveRange() {
    return state.brushRange || getBaseRange();
  }

  function syncPresetButtons() {
    el.presetBar.querySelectorAll('.seg-btn').forEach(b => {
      b.classList.toggle('active', !state.customRange && b.dataset.preset === state.preset);
    });
  }

  function setView(view) {
    hideTooltip();
    if (view !== 'list' && view !== 'sankey' && view !== 'chronicle' && view !== 'analytics') view = 'list';
    state.view = view;
    el.viewSwitcher.querySelectorAll('.seg-btn').forEach(b => {
      const active = b.dataset.view === view;
      b.classList.toggle('active', active);
      b.setAttribute('aria-selected', String(active));
    });
    el.viewList.classList.toggle('hidden', view !== 'list');
    el.viewSankey.classList.toggle('hidden', view !== 'sankey');
    el.viewChronicle.classList.toggle('hidden', view !== 'chronicle');
    el.viewAnalytics.classList.toggle('hidden', view !== 'analytics');
  }

  function setAnalyticsTab(tab) {
    hideTooltip();
    if (tab !== 'heatmap' && tab !== 'treemap' && tab !== 'quadrant') tab = 'heatmap';
    state.analyticsTab = tab;
    el.analyticsSubtabs.querySelectorAll('button[data-analytics-tab]').forEach(b => {
      const active = b.dataset.analyticsTab === tab;
      b.classList.toggle('active', active);
      b.setAttribute('aria-selected', String(active));
    });
    el.analyticsCtrlHeatmap.classList.toggle('hidden', tab !== 'heatmap');
    el.analyticsCtrlTreemap.classList.toggle('hidden', tab !== 'treemap');
    el.analyticsCtrlQuadrant.classList.toggle('hidden', tab !== 'quadrant');
    el.heatmapStage.classList.toggle('hidden', tab !== 'heatmap');
    el.treemapStage.classList.toggle('hidden', tab !== 'treemap');
    el.quadrantStage.classList.toggle('hidden', tab !== 'quadrant');
  }

  function renderActiveAnalyticsTab() {
    if (state.analyticsTab === 'heatmap') renderHeatmap();
    else if (state.analyticsTab === 'treemap') renderTreemap();
    else renderQuadrant();
  }

  function fetchActiveAnalyticsTab(range) {
    if (state.analyticsTab === 'heatmap') return fetchHeatmap(range);
    if (state.analyticsTab === 'treemap') return fetchTreemap(range);
    renderQuadrant();
    return Promise.resolve();
  }

  function renderBudgetPill() {
    const b = state.budget;
    if (!b || !b.enabled || !b.limitBytes) {
      el.dockBudgetPill.classList.add('hidden');
      return;
    }

    const bonusExt = (state.isPaused || state.brushRange || state.customRange) ? 0 : state.liveBonusExt;
    const usedBytes = (b.usedExternalBytes || 0) + bonusExt;
    const pct = Math.round((usedBytes / b.limitBytes) * 1000) / 10;
    const isExceeded = usedBytes >= b.limitBytes;
    const isWarning = !isExceeded && pct >= (b.warnPercent || 80);
    const periodLabel = b.period === 'day' ? 'Tag' : 'Monat';

    el.dockBudgetText.textContent = `${periodLabel}: ${formatBytes(usedBytes)} / ${numFmt0.format(b.limitGb)} GB (${numFmt1.format(pct)}%)`;
    el.dockBudgetFill.style.width = `${Math.min(100, Math.max(2, pct)).toFixed(1)}%`;
    el.dockBudgetPill.classList.toggle('budget-warn', isWarning);
    el.dockBudgetPill.classList.toggle('budget-exceeded', isExceeded);
    el.dockBudgetPill.classList.remove('hidden');
  }

  function syncScopeButtons() {
    el.scopeBar.querySelectorAll('.seg-btn').forEach(b => {
      b.classList.toggle('active', b.dataset.scope === state.scope);
    });
    el.scopeSplitPill.querySelectorAll('.split-btn').forEach(b => {
      b.classList.toggle('active', b.dataset.quickScope === state.scope);
    });
  }

  function setScope(nextScope) {
    if (nextScope !== 'all' && nextScope !== 'external' && nextScope !== 'local') nextScope = 'all';
    if (state.scope === nextScope) return;
    state.scope = nextScope;
    state.liveBonusIn = 0;
    state.liveBonusOut = 0;
    syncScopeButtons();
    updateLiveRateDisplay();
    refreshAll(false);
  }

  function buildQueryParams(range, extra = {}) {
    const params = new URLSearchParams();
    params.set('from', String(Math.floor(range[0])));
    params.set('to', String(Math.floor(range[1])));
    if (state.selectedApp) params.set('app', state.selectedApp);
    if (state.selectedHost) params.set('host', state.selectedHost);
    if (state.search.trim()) params.set('search', state.search.trim());
    if (state.groupDomains) params.set('groupDomains', 'true');
    if (state.scope !== 'all') params.set('scope', state.scope);
    for (const [k, v] of Object.entries(extra)) {
      if (v !== undefined && v !== null) params.set(k, String(v));
    }
    return params.toString();
  }

  // =========================================================
  // Datenabruf vom Backend (Summary, Timeline, Sankey, Chronik, Analyse)
  // =========================================================
  async function fetchStatus() {
    try {
      const res = await fetch('/api/status');
      if (!res.ok) return;
      state.status = await res.json();
      if (state.status.uiVersion && state.status.uiVersion !== JS_UI_VERSION) {
        try {
          const reloadKey = `tt_api_reload_v${state.status.uiVersion}`;
          if (sessionStorage.getItem(reloadKey) !== '1') {
            sessionStorage.setItem(reloadKey, '1');
            window.location.replace(`/?v=${state.status.uiVersion}&t=${Date.now()}`);
            return;
          }
        } catch {}
      }
      state.isPaused = Boolean(state.status.isPaused);
      if (state.status.appVersion && el.settingsVersionBadge) {
        el.settingsVersionBadge.textContent = `v${state.status.appVersion}`;
      }
      if (state.status.budget) {
        state.budget = state.status.budget;
        state.lastBudgetSyncAt = Date.now();
        renderBudgetPill();
      }
      syncPauseUi();
      if (state.status.isMock && state.status.bannerMessage) {
        el.modeBannerBadge.textContent = state.status.modeLabel || 'Demo';
        el.modeBannerText.textContent = state.status.bannerMessage;
        el.modeBanner.classList.remove('hidden');
      } else {
        el.modeBanner.classList.add('hidden');
      }
    } catch (err) {
      console.error('Status fetch failed:', err);
    }
  }

  async function refreshActiveContent() {
    const range = getActiveRange();
    renderFilterChips();
    updateWindowLabel();
    const tasks = [fetchSummary(range)];
    if (state.view === 'sankey') tasks.push(fetchSankey(range));
    if (state.view === 'chronicle') tasks.push(fetchChronicle());
    if (state.view === 'analytics') tasks.push(fetchActiveAnalyticsTab(range));
    await Promise.all(tasks);
  }

  async function refreshAll(resetPresetTimestamps = false) {
    if (resetPresetTimestamps || !state.presetRange) {
      state.presetRange = computePresetRange(state.preset);
    }
    syncPresetButtons();
    renderFilterChips();
    updateWindowLabel();

    const baseRange = getBaseRange();
    const activeRange = getActiveRange();
    const tasks = [fetchSummary(activeRange), fetchTimeline(baseRange)];
    if (state.view === 'sankey' && !state.isSankeyHovered) {
      tasks.push(fetchSankey(activeRange));
    }
    if (state.view === 'chronicle') {
      tasks.push(fetchChronicle());
    }
    if (state.view === 'analytics') {
      tasks.push(fetchActiveAnalyticsTab(activeRange));
    }
    await Promise.all(tasks);
  }

  async function runLiveSync() {
    if (liveSyncInFlight || state.brushRange || state.customRange || state.isBrushDragging || state.modalOpen || document.hidden || state.isPaused) {
      return;
    }

    // Performance-Optimierung: 2s-Polling bei völliger Ruhe überspringen (stattdessen sanfter 12s-Takt)
    const now = Date.now();
    const isIdle = state.sseConnected && (now - state.lastTrafficSeenAt) > 6000;
    if (isIdle && (now - state.lastLiveSyncAt) < 12000) {
      return;
    }

    liveSyncInFlight = true;
    state.lastLiveSyncAt = now;
    try {
      state.presetRange = computePresetRange(state.preset);
      const activeRange = state.presetRange;
      const tasks = [fetchSummary(activeRange, true), fetchTimeline(activeRange, true)];
      if (state.view === 'sankey' && !state.isSankeyHovered) {
        tasks.push(fetchSankey(activeRange));
      }
      if (state.view === 'chronicle' && (now - state.lastBudgetSyncAt) > 10000) {
        tasks.push(fetchChronicle());
      } else if (state.budget && state.budget.enabled && (now - state.lastBudgetSyncAt) > 30000) {
        tasks.push(fetchStatus());
      }
      if (state.view === 'analytics' && state.analyticsTab === 'treemap' && !state.isTreemapHovered && (now - state.lastTreemapSyncAt) > 10000) {
        tasks.push(fetchTreemap(activeRange));
      }
      await Promise.all(tasks);
    } finally {
      liveSyncInFlight = false;
    }
  }

  async function fetchSummary(range, isLiveTick = false) {
    if (!isLiveTick && summaryAbort) summaryAbort.abort();
    const ctrl = new AbortController();
    summaryAbort = ctrl;
    try {
      const qs = buildQueryParams(range, { limit: 120 });
      const res = await fetch(`/api/summary?${qs}`, { signal: ctrl.signal });
      if (!res.ok) return;
      state.summary = await res.json();
      state.liveBonusIn = 0;
      state.liveBonusOut = 0;
      state.liveBonusExt = 0;
      state.liveBonusLoc = 0;
      renderLists();
      renderGauge(!isLiveTick);
      if (state.view === 'analytics' && state.analyticsTab === 'quadrant') {
        renderQuadrant();
      }
    } catch (err) {
      if (err.name !== 'AbortError') console.error('Summary fetch error:', err);
    }
  }

  async function fetchTimeline(range, isLiveTick = false) {
    if (!isLiveTick && timelineAbort) timelineAbort.abort();
    const ctrl = new AbortController();
    timelineAbort = ctrl;
    try {
      const width = el.timelineContainer.clientWidth || 900;
      const buckets = Math.max(60, Math.min(180, Math.floor(width / 6)));
      const extra = { buckets };
      if (state.timelineMode === 'apps') {
        extra.byApp = 'true';
        extra.topApps = 5;
      }
      const qs = buildQueryParams(range, extra);
      const res = await fetch(`/api/timeline?${qs}`, { signal: ctrl.signal });
      if (!res.ok) return;
      state.timeline = await res.json();
      renderTimeline(false);
    } catch (err) {
      if (err.name !== 'AbortError') console.error('Timeline fetch error:', err);
    }
  }

  async function fetchSankey(range) {
    if (sankeyAbort) sankeyAbort.abort();
    sankeyAbort = new AbortController();
    try {
      const qs = buildQueryParams(range, { limit: 11 });
      const res = await fetch(`/api/sankey?${qs}`, { signal: sankeyAbort.signal });
      if (!res.ok) return;
      state.sankey = await res.json();
      renderSankey();
    } catch (err) {
      if (err.name !== 'AbortError') console.error('Sankey fetch error:', err);
    }
  }

  async function fetchChronicle() {
    if (chronicleAbort) chronicleAbort.abort();
    chronicleAbort = new AbortController();
    try {
      const params = new URLSearchParams();
      params.set('mode', state.chronicleMode);
      if (state.selectedApp) params.set('app', state.selectedApp);
      if (state.selectedHost) params.set('host', state.selectedHost);
      if (state.search.trim()) params.set('search', state.search.trim());
      if (state.groupDomains) params.set('groupDomains', 'true');
      if (state.scope !== 'all') params.set('scope', state.scope);

      const res = await fetch(`/api/chronicle?${params.toString()}`, { signal: chronicleAbort.signal });
      if (!res.ok) return;
      state.chronicle = await res.json();
      if (state.chronicle.budget) {
        state.budget = state.chronicle.budget;
        state.lastBudgetSyncAt = Date.now();
        renderBudgetPill();
      }
      renderChronicle();
    } catch (err) {
      if (err.name !== 'AbortError') console.error('Chronicle fetch error:', err);
    }
  }

  async function fetchHeatmap(range) {
    if (heatmapAbort) heatmapAbort.abort();
    heatmapAbort = new AbortController();
    try {
      const qs = buildQueryParams(range);
      const res = await fetch(`/api/heatmap?${qs}`, { signal: heatmapAbort.signal });
      if (!res.ok) return;
      state.heatmap = await res.json();
      renderHeatmap();
    } catch (err) {
      if (err.name !== 'AbortError') console.error('Heatmap fetch error:', err);
    }
  }

  async function fetchTreemap(range) {
    if (treemapAbort) treemapAbort.abort();
    treemapAbort = new AbortController();
    try {
      const qs = buildQueryParams(range, { maxApps: 18, maxHostsPerApp: 12 });
      const res = await fetch(`/api/treemap?${qs}`, { signal: treemapAbort.signal });
      if (!res.ok) return;
      state.treemap = await res.json();
      state.lastTreemapSyncAt = Date.now();
      // Treemap-Zoom zurücksetzen, falls die gezoomte App im aktuellen Zeitraum nicht mehr vorkommt
      if (state.treemapZoomApp && !state.treemap.apps.some(a => !a.isOther && a.appName === state.treemapZoomApp)) {
        state.treemapZoomApp = null;
      }
      renderTreemap();
    } catch (err) {
      if (err.name !== 'AbortError') console.error('Treemap fetch error:', err);
    }
  }

  // =========================================================
  // Filter-Chips und aktives Zeitfenster-Label
  // =========================================================
  function renderFilterChips() {
    const chips = [];
    if (state.scope !== 'all') {
      chips.push({
        kind: 'Netzwerk',
        label: state.scope === 'local' ? 'Nur Lokal (LAN)' : 'Nur Extern (Internet)',
        cls: state.scope === 'local' ? 'chip-local' : 'chip-app',
        key: 'scope'
      });
    }
    if (state.selectedApp) chips.push({ kind: 'App', label: state.selectedApp, cls: 'chip-app', key: 'app' });
    if (state.selectedHost) {
      const matchedHostObj = state.summary && state.summary.hosts
        ? state.summary.hosts.find(h => h.host === state.selectedHost)
        : null;
      const hostChipLabel = matchedHostObj && matchedHostObj.alias
        ? `${matchedHostObj.alias} (${state.selectedHost})`
        : state.selectedHost;
      chips.push({ kind: state.groupDomains ? 'Domain' : 'Host', label: hostChipLabel, cls: 'chip-host', key: 'host' });
    }
    if (state.search.trim()) chips.push({ kind: 'Suche', label: `"${state.search.trim()}"`, cls: '', key: 'search' });
    if (state.customRange) {
      chips.push({ kind: 'Zeitraum', label: state.customRange.label, cls: 'chip-brush', key: 'customRange' });
    }
    if (state.brushRange) {
      chips.push({ kind: 'Ausschnitt', label: formatRangeLabel(state.brushRange[0], state.brushRange[1]), cls: 'chip-brush', key: 'brush' });
    }

    if (chips.length === 0) {
      el.filterBar.classList.add('hidden');
      el.filterChips.innerHTML = '';
      return;
    }

    el.filterBar.classList.remove('hidden');
    el.filterChips.innerHTML = chips.map(c => `
      <span class="filter-chip ${c.cls}">
        <span class="chip-kind">${escapeHtml(c.kind)}:</span>
        <span>${escapeHtml(c.label)}</span>
        <button type="button" class="chip-remove" data-remove="${c.key}" aria-label="${escapeHtml(c.kind)}-Filter entfernen">
          <svg viewBox="0 0 16 16" width="12" height="12" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round">
            <path d="M4.5 4.5l7 7M11.5 4.5l-7 7" />
          </svg>
        </button>
      </span>
    `).join('');
  }

  function updateWindowLabel() {
    if (state.brushRange) {
      el.timelineWindowPill.classList.add('brushed');
      el.timelineWindowLabel.textContent = `Ausschnitt: ${formatRangeLabel(state.brushRange[0], state.brushRange[1])}`;
      el.brushResetBtn.classList.remove('hidden');
    } else if (state.customRange) {
      el.timelineWindowPill.classList.add('brushed');
      el.timelineWindowLabel.textContent = `Chronik: ${state.customRange.label}`;
      el.brushResetBtn.classList.add('hidden');
    } else {
      el.timelineWindowPill.classList.remove('brushed');
      const presetInfo = PRESETS[state.preset] || PRESETS['24h'];
      el.timelineWindowLabel.textContent = `Zeitraum: ${presetInfo.label}`;
      el.brushResetBtn.classList.add('hidden');
    }
  }

  function clearBrush(refetch = true) {
    state.brushRange = null;
    if (tlScaffold && tlScaffold.brushG && tlScaffold.brush) {
      state.isProgrammaticBrush = true;
      tlScaffold.brushG.call(tlScaffold.brush.move, null);
      state.isProgrammaticBrush = false;
    }
    if (refetch) refreshActiveContent();
  }

  // =========================================================
  // Ansicht 1: Flackerfreie, schlüsselbasierte 2-Spalten-Listenansicht (Apps & Hosts)
  // =========================================================
  const INFO_SVG = `
    <svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round">
      <circle cx="8" cy="8" r="5.8" />
      <path d="M8 7.4v3.4M8 5.1h.01" />
    </svg>`;

  const PENCIL_SVG = `
    <svg viewBox="0 0 16 16" width="13.5" height="13.5" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round">
      <path d="M11.3 2.5a1.5 1.5 0 0 1 2.2 2.2L5.6 12.6 2.5 13.5l.9-3.1 7.9-7.9z" />
    </svg>`;

  const TRASH_SVG = `
    <svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round">
      <path d="M2.5 4.2h11M6 4.2V2.8a.8.8 0 0 1 .8-.8h2.4a.8.8 0 0 1 .8.8v1.4M4.2 4.2l.6 9.1a1 1 0 0 0 1 .9h4.4a1 1 0 0 0 1-.9l.6-9.1M6.8 7v4.4M9.2 7v4.4" />
    </svg>`;

  function renderLists() {
    const data = state.summary;
    if (!data) return;

    const apps = data.apps || [];
    const hosts = data.hosts || [];

    el.appsCount.textContent = String(apps.length);
    el.hostsCount.textContent = String(hosts.length);

    el.appsSubtitle.textContent = state.selectedHost
      ? `Beteiligte Apps für ${state.selectedHost}`
      : 'Klick filtert Hosts, Tacho & Timeline';

    el.hostsSubtitle.textContent = state.selectedApp
      ? `Kontakte von ${state.selectedApp}`
      : (state.groupDomains ? 'Nach Basis-Domain gruppiert' : 'Domains & IP-Adressen');

    reconcileAppsList(apps);
    reconcileHostsList(hosts);
    applyLiveRowBadges();
  }

  function buildSparklinePaths(values) {
    const w = 62, h = 20, padTop = 2, padBot = 1;
    const innerH = h - padTop - padBot;
    if (!Array.isArray(values) || values.length < 2) {
      return { line: `M0,${h - padBot}L${w},${h - padBot}`, area: '' };
    }
    let maxVal = 0;
    for (let i = 0; i < values.length; i++) {
      if (values[i] > maxVal) maxVal = values[i];
    }
    if (maxVal <= 0) {
      return { line: `M0,${h - padBot}L${w},${h - padBot}`, area: '' };
    }
    const stepX = w / (values.length - 1);
    const pts = values.map((v, i) => [
      (i * stepX).toFixed(1),
      (padTop + innerH - (v / maxVal) * innerH).toFixed(1)
    ]);
    let line = `M${pts[0][0]},${pts[0][1]}`;
    for (let i = 1; i < pts.length; i++) {
      const prev = pts[i - 1];
      const cur = pts[i];
      const midX = ((+prev[0] + +cur[0]) / 2).toFixed(1);
      line += `C${midX},${prev[1]},${midX},${cur[1]},${cur[0]},${cur[1]}`;
    }
    const area = `${line}L${w},${h - padBot}L0,${h - padBot}Z`;
    return { line, area };
  }

  function reconcileAppsList(apps) {
    const container = el.appsList;
    if (apps.length === 0) {
      appRowRefs.clear();
      container.innerHTML = `<div class="empty-state"><strong>Keine Apps im Zeitraum</strong><span>Filter oder Zeitausschnitt anpassen.</span></div>`;
      return;
    }

    const emptyEl = container.querySelector('.empty-state');
    if (emptyEl) emptyEl.remove();

    const maxApp = Math.max(1, apps[0].totalBytes);
    const activeKeys = new Set();

    apps.forEach((item, index) => {
      activeKeys.add(item.appName);
      const isSelected = state.selectedApp === item.appName;
      const barPct = Math.max(1.5, (item.totalBytes / maxApp) * 100);
      const downPct = item.totalBytes > 0 ? (item.bytesIn / item.totalBytes) * 100 : 50;
      const upPct = 100 - downPct;
      const hostLabel = item.hostCount === 1
        ? (state.groupDomains ? '1 Domain' : '1 Host')
        : (state.groupDomains ? `${item.hostCount} Domains` : `${item.hostCount} Hosts`);
      const sharePrefix = (item.sharePercent > 0) ? `${numFmt1.format(item.sharePercent)} % · ` : '';
      const localShareNote = (state.scope === 'all' && !item.isLocalOnly && item.localBytes > 0)
        ? ` · davon ${formatBytes(item.localBytes)} lokal`
        : '';

      let entry = appRowRefs.get(item.appName);
      let row = entry ? entry.row : null;
      if (!row) {
        row = document.createElement('div');
        row.className = 'traffic-row';
        row.setAttribute('role', 'listitem');
        row.dataset.app = item.appName;
        row.innerHTML = `
          <div class="row-main">
            <div class="row-identity">
              <div class="app-icon-wrap">
                <img class="app-icon" src="${iconUrl(item.appName)}" alt="" loading="lazy" />
              </div>
              <div class="row-name-col">
                <div class="row-name-line">
                  <span class="row-name"></span>
                  <span class="local-badge hidden">LOKAL</span>
                  <span class="new-badge hidden">NEU</span>
                  <span class="row-live-badge hidden"></span>
                </div>
                <span class="row-meta"></span>
              </div>
            </div>
            <div class="row-right-group">
              <svg class="row-sparkline spark-down" width="62" height="20" viewBox="0 0 62 20" aria-hidden="true">
                <path class="spark-area"></path>
                <path class="spark-line"></path>
              </svg>
              <div class="row-stats">
                <span class="row-total"></span>
                <span class="row-sub-stats">
                  <span class="stat-down"></span>
                  <span class="stat-up"></span>
                </span>
              </div>
              <button type="button" class="row-action-btn row-info-btn" data-inspect-app="${escapeHtml(item.appName)}" title="Prozess-Details &amp; Pfad anzeigen" aria-label="Details für ${escapeHtml(item.appName)}">
                ${INFO_SVG}
              </button>
              <button type="button" class="row-action-btn row-delete-btn" data-delete-app="${escapeHtml(item.appName)}" title="Einträge für ${escapeHtml(item.appName)} löschen" aria-label="${escapeHtml(item.appName)} löschen">
                ${TRASH_SVG}
              </button>
            </div>
          </div>
          <div class="progress-track">
            <div class="progress-fill-group">
              <div class="progress-seg-down"></div>
              <div class="progress-seg-up"></div>
            </div>
          </div>
        `;
        row.querySelector('.row-name').textContent = item.appName;
        row.querySelector('.row-name').title = item.appName;
        entry = {
          row,
          badge: row.querySelector('.row-live-badge'),
          localBadge: row.querySelector('.local-badge'),
          newBadge: row.querySelector('.new-badge'),
          meta: row.querySelector('.row-meta'),
          sparkSvg: row.querySelector('.row-sparkline'),
          sparkArea: row.querySelector('.spark-area'),
          sparkLine: row.querySelector('.spark-line'),
          total: row.querySelector('.row-total'),
          down: row.querySelector('.stat-down'),
          up: row.querySelector('.stat-up'),
          fillGroup: row.querySelector('.progress-fill-group'),
          segDown: row.querySelector('.progress-seg-down'),
          segUp: row.querySelector('.progress-seg-up'),
          hadLive: false
        };
        appRowRefs.set(item.appName, entry);
      }

      row.classList.toggle('selected', isSelected);
      entry.localBadge.classList.toggle('hidden', !item.isLocalOnly);
      entry.newBadge.classList.toggle('hidden', !item.isNew);
      entry.meta.textContent = sharePrefix + hostLabel + localShareNote;
      entry.total.textContent = formatBytes(item.totalBytes);
      entry.down.textContent = `↓ ${formatBytes(item.bytesIn)}`;
      entry.up.textContent = `↑ ${formatBytes(item.bytesOut)}`;
      entry.fillGroup.style.width = `${barPct.toFixed(2)}%`;
      entry.segDown.style.width = `${downPct.toFixed(2)}%`;
      entry.segUp.style.width = `${upPct.toFixed(2)}%`;

      // Inline-Mini-Sparkline in O(1) aktualisieren
      const sparkClass = item.isLocalOnly
        ? 'row-sparkline spark-local'
        : (item.bytesOut > item.bytesIn ? 'row-sparkline spark-up' : 'row-sparkline spark-down');
      entry.sparkSvg.setAttribute('class', sparkClass);
      const paths = buildSparklinePaths(item.sparkline);
      entry.sparkArea.setAttribute('d', paths.area);
      entry.sparkLine.setAttribute('d', paths.line);

      const currentChildAtPos = container.children[index];
      if (currentChildAtPos !== row) container.insertBefore(row, currentChildAtPos || null);
    });

    appRowRefs.forEach((entry, key) => {
      if (!activeKeys.has(key)) {
        entry.row.remove();
        appRowRefs.delete(key);
      }
    });
  }

  function reconcileHostsList(hosts) {
    const container = el.hostsList;
    if (hosts.length === 0) {
      hostRowRefs.clear();
      container.innerHTML = `<div class="empty-state"><strong>Keine Hosts im Zeitraum</strong><span>Filter oder Zeitausschnitt anpassen.</span></div>`;
      return;
    }

    const emptyEl = container.querySelector('.empty-state');
    if (emptyEl) emptyEl.remove();

    const maxHost = Math.max(1, hosts[0].totalBytes);
    const activeKeys = new Set();

    hosts.forEach((item, index) => {
      activeKeys.add(item.host);
      const isSelected = state.selectedHost === item.host;
      const barPct = Math.max(1.5, (item.totalBytes / maxHost) * 100);
      const downPct = item.totalBytes > 0 ? (item.bytesIn / item.totalBytes) * 100 : 50;
      const upPct = 100 - downPct;
      const appInfo = item.appCount > 1
        ? `Haupt-App: ${item.primaryApp} (+${item.appCount - 1} weitere)`
        : `App: ${item.primaryApp}`;
      const displayName = item.alias || item.host;
      const metaText = item.alias ? `${item.host} · ${appInfo}` : appInfo;
      const hasSubhosts = state.groupDomains && item.subhostCount > 1 && Array.isArray(item.subhosts) && item.subhosts.length > 0;
      const isExpanded = hasSubhosts && state.expandedDomains.has(item.host);

      let entry = hostRowRefs.get(item.host);
      let row = entry ? entry.row : null;
      if (!row) {
        row = document.createElement('div');
        row.className = 'traffic-row';
        row.setAttribute('role', 'listitem');
        row.dataset.host = item.host;
        row.dataset.primaryApp = item.primaryApp;
        row.innerHTML = `
          <div class="row-main">
            <div class="row-identity">
              <div class="app-icon-wrap">
                <img class="app-icon" src="${iconUrl(item.primaryApp)}" alt="" loading="lazy" />
                <span class="multi-app-dot hidden"></span>
              </div>
              <div class="row-name-col">
                <div class="row-name-line">
                  <span class="row-name row-host-name"></span>
                  <span class="local-badge hidden">LOKAL</span>
                  <button type="button" class="subhost-expand-btn hidden" data-expand-domain="${escapeHtml(item.host)}"></button>
                  <span class="row-live-badge hidden"></span>
                </div>
                <span class="row-meta"></span>
              </div>
            </div>
            <div class="row-right-group">
              <div class="row-stats">
                <span class="row-total"></span>
                <span class="row-sub-stats">
                  <span class="stat-down"></span>
                  <span class="stat-up"></span>
                </span>
              </div>
              <button type="button" class="row-action-btn row-info-btn" data-inspect-host="${escapeHtml(item.host)}" title="Host-Details, beteiligte Apps &amp; IPs anzeigen" aria-label="Details für ${escapeHtml(item.host)}">
                ${INFO_SVG}
              </button>
              <button type="button" class="row-action-btn row-alias-btn" data-alias-host="${escapeHtml(item.host)}" data-alias-current="" title="Host / Gerät umbenennen" aria-label="${escapeHtml(item.host)} benennen">
                ${PENCIL_SVG}
              </button>
              <button type="button" class="row-action-btn row-delete-btn" data-delete-host="${escapeHtml(item.host)}" title="Einträge für ${escapeHtml(item.host)} löschen" aria-label="${escapeHtml(item.host)} löschen">
                ${TRASH_SVG}
              </button>
            </div>
          </div>
          <div class="progress-track">
            <div class="progress-fill-group">
              <div class="progress-seg-down"></div>
              <div class="progress-seg-up"></div>
            </div>
          </div>
          <div class="subhosts-drawer hidden"></div>
        `;
        entry = {
          row,
          iconWrap: row.querySelector('.app-icon-wrap'),
          iconImg: row.querySelector('.app-icon'),
          dot: row.querySelector('.multi-app-dot'),
          nameEl: row.querySelector('.row-name'),
          localBadge: row.querySelector('.local-badge'),
          expandBtn: row.querySelector('.subhost-expand-btn'),
          badge: row.querySelector('.row-live-badge'),
          meta: row.querySelector('.row-meta'),
          total: row.querySelector('.row-total'),
          down: row.querySelector('.stat-down'),
          up: row.querySelector('.stat-up'),
          aliasBtn: row.querySelector('.row-alias-btn'),
          fillGroup: row.querySelector('.progress-fill-group'),
          segDown: row.querySelector('.progress-seg-down'),
          segUp: row.querySelector('.progress-seg-up'),
          drawer: row.querySelector('.subhosts-drawer'),
          hadLive: false
        };
        hostRowRefs.set(item.host, entry);
      }

      if (row.dataset.primaryApp !== item.primaryApp) {
        row.dataset.primaryApp = item.primaryApp;
        entry.iconImg.src = iconUrl(item.primaryApp);
      }

      entry.nameEl.textContent = displayName;
      entry.nameEl.title = item.alias ? `${item.alias} (${item.host})` : item.host;
      entry.aliasBtn.dataset.aliasCurrent = item.alias || '';
      entry.aliasBtn.classList.toggle('has-alias', Boolean(item.alias));
      entry.aliasBtn.title = item.alias ? `Alias bearbeiten (${item.alias})` : 'Host / Gerät benennen';

      if (item.appCount > 1) {
        entry.dot.textContent = String(item.appCount);
        entry.dot.classList.remove('hidden');
      } else {
        entry.dot.classList.add('hidden');
      }

      entry.localBadge.classList.toggle('hidden', !item.isLocal);

      if (hasSubhosts) {
        entry.expandBtn.classList.remove('hidden');
        entry.expandBtn.textContent = `${item.subhostCount} Subdomains ${isExpanded ? '▾' : '▸'}`;
        if (isExpanded) {
          entry.drawer.classList.remove('hidden');
          entry.drawer.innerHTML = item.subhosts.map(sh => {
            const labelHtml = sh.alias
              ? `<strong>${escapeHtml(sh.alias)}</strong> (${escapeHtml(sh.host)})`
              : escapeHtml(sh.host);
            return `
            <div class="subhost-item">
              <span class="subhost-name" title="${escapeHtml(sh.host)}">${labelHtml}${sh.isLocal ? ' <span class="local-badge">LOKAL</span>' : ''}</span>
              <span class="subhost-vol">${formatBytes(sh.totalBytes)}</span>
            </div>`;
          }).join('');
        } else {
          entry.drawer.classList.add('hidden');
        }
      } else {
        entry.expandBtn.classList.add('hidden');
        entry.drawer.classList.add('hidden');
      }

      entry.iconWrap.title = appInfo;
      row.classList.toggle('selected', isSelected);
      row.classList.toggle('host-selected', isSelected);
      entry.meta.textContent = metaText;
      entry.total.textContent = formatBytes(item.totalBytes);
      entry.down.textContent = `↓ ${formatBytes(item.bytesIn)}`;
      entry.up.textContent = `↑ ${formatBytes(item.bytesOut)}`;
      entry.fillGroup.style.width = `${barPct.toFixed(2)}%`;
      entry.segDown.style.width = `${downPct.toFixed(2)}%`;
      entry.segUp.style.width = `${upPct.toFixed(2)}%`;

      const currentChildAtPos = container.children[index];
      if (currentChildAtPos !== row) container.insertBefore(row, currentChildAtPos || null);
    });

    hostRowRefs.forEach((entry, key) => {
      if (!activeKeys.has(key)) {
        entry.row.remove();
        hostRowRefs.delete(key);
      }
    });
  }

  function extractScopedEntryRate(rate) {
    if (!rate) return { inSec: 0, outSec: 0 };
    if (state.scope === 'local') {
      return { inSec: rate.localInPerSec || 0, outSec: rate.localOutPerSec || 0 };
    }
    if (state.scope === 'external') {
      return {
        inSec: Math.max(0, (rate.bytesInPerSec || 0) - (rate.localInPerSec || 0)),
        outSec: Math.max(0, (rate.bytesOutPerSec || 0) - (rate.localOutPerSec || 0))
      };
    }
    return { inSec: rate.bytesInPerSec || 0, outSec: rate.bytesOutPerSec || 0 };
  }

  // O(1)-Live-Badge-Updates über gecachte DOM-Maps (kein querySelectorAll pro Sekunde)
  function applyLiveRowBadges() {
    const tick = state.latestLiveTick;
    const byApp = (!state.isPaused && tick && tick.byApp) ? tick.byApp : null;
    const byHost = (!state.isPaused && tick && tick.byHost) ? tick.byHost : null;

    appRowRefs.forEach((entry, appKey) => {
      const r = byApp ? extractScopedEntryRate(byApp[appKey]) : { inSec: 0, outSec: 0 };
      const tot = r.inSec + r.outSec;
      if (tot > 0) {
        const dir = r.inSec >= r.outSec ? '↓' : '↑';
        entry.badge.textContent = `${dir} ${formatRate(tot)}`;
        if (!entry.hadLive) {
          entry.badge.classList.remove('hidden');
          entry.hadLive = true;
        }
      } else if (entry.hadLive) {
        entry.badge.classList.add('hidden');
        entry.hadLive = false;
      }
    });

    const hostEntries = (state.groupDomains && byHost) ? Object.entries(byHost) : null;
    hostRowRefs.forEach((entry, hostKey) => {
      let rateIn = 0, rateOut = 0;
      if (byHost) {
        if (state.groupDomains && hostEntries) {
          const dotSuffix = '.' + hostKey;
          for (let i = 0; i < hostEntries.length; i++) {
            const h = hostEntries[i][0];
            if (h === hostKey || h.endsWith(dotSuffix)) {
              const sc = extractScopedEntryRate(hostEntries[i][1]);
              rateIn += sc.inSec;
              rateOut += sc.outSec;
            }
          }
        } else if (byHost[hostKey]) {
          const sc = extractScopedEntryRate(byHost[hostKey]);
          rateIn = sc.inSec;
          rateOut = sc.outSec;
        }
      }

      const tot = rateIn + rateOut;
      if (tot > 0) {
        const dir = rateIn >= rateOut ? '↓' : '↑';
        entry.badge.textContent = `${dir} ${formatRate(tot)}`;
        if (!entry.hadLive) {
          entry.badge.classList.remove('hidden');
          entry.hadLive = true;
        }
      } else if (entry.hadLive) {
        entry.badge.classList.add('hidden');
        entry.hadLive = false;
      }
    });
  }

  // =========================================================
  // D3-Halbkreis-Tacho (Theme-bewusstes Dunkelblau & Violett)
  // =========================================================
  const gaugeArcGen = d3.arc().innerRadius(60).outerRadius(76).cornerRadius(7);
  let gaugeInitialized = false;
  let gaugeDownPath = null;
  let gaugeUpPath = null;
  let currentSplitAngle = 0;

  function initGaugeSvg() {
    if (gaugeInitialized) return;
    gaugeInitialized = true;
    const c = getThemeColors();
    el.gaugeSvg.selectAll('*').remove();

    const defs = el.gaugeSvg.append('defs');
    const gDown = defs.append('linearGradient').attr('id', 'gauge-grad-down').attr('x1', '0%').attr('y1', '100%').attr('x2', '100%').attr('y2', '0%');
    gDown.append('stop').attr('offset', '0%').attr('stop-color', c.downStroke);
    gDown.append('stop').attr('offset', '100%').attr('stop-color', c.down);

    const gUp = defs.append('linearGradient').attr('id', 'gauge-grad-up').attr('x1', '0%').attr('y1', '0%').attr('x2', '100%').attr('y2', '100%');
    gUp.append('stop').attr('offset', '0%').attr('stop-color', c.upStroke);
    gUp.append('stop').attr('offset', '100%').attr('stop-color', c.up);

    const g = el.gaugeSvg.append('g').attr('transform', 'translate(88, 84)');
    g.append('path').attr('fill', c.track).attr('d', gaugeArcGen({ startAngle: -Math.PI / 2, endAngle: Math.PI / 2 }));
    gaugeDownPath = g.append('path').attr('fill', 'url(#gauge-grad-down)');
    gaugeUpPath = g.append('path').attr('fill', 'url(#gauge-grad-up)');
  }

  function renderGauge(animate = true) {
    initGaugeSvg();
    const base = state.summary ? state.summary.totals : { bytesIn: 0, bytesOut: 0, totalBytes: 0, externalBytes: 0, localBytes: 0 };
    const suppressLive = Boolean(state.brushRange || state.customRange || state.isPaused);
    const bonusIn = suppressLive ? 0 : state.liveBonusIn;
    const bonusOut = suppressLive ? 0 : state.liveBonusOut;
    const bonusExt = suppressLive ? 0 : state.liveBonusExt;
    const bonusLoc = suppressLive ? 0 : state.liveBonusLoc;

    const bytesIn = base.bytesIn + bonusIn;
    const bytesOut = base.bytesOut + bonusOut;
    const totalBytes = bytesIn + bytesOut;

    el.gaugeDownTotal.textContent = formatBytes(bytesIn);
    el.gaugeUpTotal.textContent = formatBytes(bytesOut);
    el.gaugeTotal.textContent = formatBytes(totalBytes);
    el.dockExtTotal.textContent = formatBytes((base.externalBytes || 0) + bonusExt);
    el.dockLocTotal.textContent = formatBytes((base.localBytes || 0) + bonusLoc);
    renderPeriodDelta();

    const startA = -Math.PI / 2;
    const endA = Math.PI / 2;
    const gap = 0.045;

    if (totalBytes <= 0) {
      gaugeDownPath.attr('d', null);
      gaugeUpPath.attr('d', null);
      updateLiveRateDisplay();
      return;
    }

    const downRatio = bytesIn / totalBytes;
    const targetSplit = startA + Math.PI * Math.max(0.03, Math.min(0.97, downRatio));
    const prevSplit = currentSplitAngle;
    currentSplitAngle = targetSplit;

    const applyArcs = s => {
      const downEnd = Math.max(startA + 0.02, s - gap / 2);
      const upStart = Math.min(endA - 0.02, s + gap / 2);
      gaugeDownPath.attr('d', bytesIn > 0 ? gaugeArcGen({ startAngle: startA, endAngle: downEnd }) : null);
      gaugeUpPath.attr('d', bytesOut > 0 ? gaugeArcGen({ startAngle: upStart, endAngle: endA }) : null);
    };

    if (!animate || Math.abs(targetSplit - prevSplit) < 0.005) {
      applyArcs(targetSplit);
    } else {
      const interp = d3.interpolateNumber(prevSplit, targetSplit);
      d3.transition().duration(320).ease(d3.easeCubicOut).tween('gauge-arcs', () => t => applyArcs(interp(t)));
    }

    updateLiveRateDisplay();
  }

  function renderPeriodDelta() {
    if (!el.periodDeltaBadge) return;
    const prev = state.summary ? state.summary.previousTotals : null;
    if (!prev || prev.deltaPercent === null || prev.deltaPercent === undefined) {
      el.periodDeltaBadge.classList.add('hidden');
      return;
    }
    const pct = prev.deltaPercent;
    const sign = pct > 0 ? '+' : (pct < 0 ? '−' : '±');
    const absPct = Math.abs(pct);
    const clampedText = absPct >= 999 ? '999+' : numFmt1.format(absPct);
    el.periodDeltaBadge.textContent = `${sign}${clampedText} % ggü. Vorperiode`;
    el.periodDeltaBadge.title = `Vorheriger Zeitraum: ${formatBytes(prev.totalBytes)} (↓ ${formatBytes(prev.bytesIn)} · ↑ ${formatBytes(prev.bytesOut)})`;
    el.periodDeltaBadge.classList.toggle('delta-up', pct >= 5);
    el.periodDeltaBadge.classList.toggle('delta-down', pct <= -5);
    el.periodDeltaBadge.classList.remove('hidden');
  }

  function getFilteredLiveRate(tick) {
    if (!tick || state.isPaused) return { inSec: 0, outSec: 0 };
    if (state.selectedApp && tick.byApp) {
      return extractScopedEntryRate(tick.byApp[state.selectedApp]);
    }
    if (state.selectedHost && tick.byHost) {
      if (state.groupDomains) {
        let sumIn = 0, sumOut = 0;
        for (const [h, raw] of Object.entries(tick.byHost)) {
          if (h === state.selectedHost || h.endsWith('.' + state.selectedHost)) {
            const sc = extractScopedEntryRate(raw);
            sumIn += sc.inSec;
            sumOut += sc.outSec;
          }
        }
        return { inSec: sumIn, outSec: sumOut };
      }
      return extractScopedEntryRate(tick.byHost[state.selectedHost]);
    }
    if (state.scope === 'local') {
      return { inSec: tick.localInPerSec || 0, outSec: tick.localOutPerSec || 0 };
    }
    if (state.scope === 'external') {
      return { inSec: tick.externalInPerSec || 0, outSec: tick.externalOutPerSec || 0 };
    }
    return { inSec: tick.bytesInPerSec || 0, outSec: tick.bytesOutPerSec || 0 };
  }

  function updateLiveRateDisplay() {
    let rateIn = 0, rateOut = 0;
    if (!state.isPaused) {
      if (state.latestLiveTick) {
        const r = getFilteredLiveRate(state.latestLiveTick);
        rateIn = r.inSec;
        rateOut = r.outSec;
      } else if (state.summary && state.summary.liveRate) {
        rateIn = state.summary.liveRate.bytesInPerSec || 0;
        rateOut = state.summary.liveRate.bytesOutPerSec || 0;
      }
    }
    el.gaugeDownLive.textContent = `↓ ${formatRate(rateIn)}`;
    el.gaugeUpLive.textContent = `↑ ${formatRate(rateOut)}`;
  }

  // =========================================================
  // Flackerfreie In-Place D3-Area-Timeline inkl. interaktivem d3.brushX()-Schieberegler
  // =========================================================
  function ensureTimelineScaffold(forceRebuild = false) {
    const container = el.timelineContainer;
    const width = container.clientWidth;
    const height = container.clientHeight || 114;
    if (width < 40) return null;

    if (tlScaffold && !forceRebuild && tlScaffold.width === width && tlScaffold.height === height) {
      return tlScaffold;
    }

    const c = getThemeColors();
    d3.select(container).selectAll('*').remove();

    const margin = { top: 10, right: 16, bottom: 24, left: 56 };
    const innerW = Math.max(40, width - margin.left - margin.right);
    const innerH = Math.max(30, height - margin.top - margin.bottom);

    const svg = d3.select(container).append('svg').attr('width', width).attr('height', height);
    const defs = svg.append('defs');

    const gradDown = defs.append('linearGradient').attr('id', 'grad-down').attr('x1', '0%').attr('y1', '0%').attr('x2', '0%').attr('y2', '100%');
    gradDown.append('stop').attr('offset', '0%').attr('stop-color', c.down).attr('stop-opacity', 0.38);
    gradDown.append('stop').attr('offset', '100%').attr('stop-color', c.down).attr('stop-opacity', 0.03);

    const gradUp = defs.append('linearGradient').attr('id', 'grad-up').attr('x1', '0%').attr('y1', '0%').attr('x2', '0%').attr('y2', '100%');
    gradUp.append('stop').attr('offset', '0%').attr('stop-color', c.up).attr('stop-opacity', 0.36);
    gradUp.append('stop').attr('offset', '100%').attr('stop-color', c.up).attr('stop-opacity', 0.03);

    const g = svg.append('g').attr('transform', `translate(${margin.left}, ${margin.top})`);

    const gridG = g.append('g').attr('class', 'timeline-grid');
    const yAxisG = g.append('g').attr('class', 'timeline-axis');
    const xAxisG = g.append('g').attr('class', 'timeline-axis').attr('transform', `translate(0, ${innerH})`);

    const stackLayerG = g.append('g').attr('class', 'timeline-stack-layer');
    const areaDownPath = g.append('path').attr('fill', 'url(#grad-down)');
    const areaUpPath = g.append('path').attr('fill', 'url(#grad-up)');
    const lineDownPath = g.append('path').attr('fill', 'none').attr('stroke', c.downStroke).attr('stroke-width', 1.9);
    const lineUpPath = g.append('path').attr('fill', 'none').attr('stroke', c.upStroke).attr('stroke-width', 1.75);

    const hoverG = g.append('g').style('display', 'none').style('pointer-events', 'none');
    const hoverLine = hoverG.append('line').attr('y1', 0).attr('y2', innerH).attr('stroke', '#818CF8').attr('stroke-width', 1).attr('stroke-dasharray', '3,3');
    const hoverDotDown = hoverG.append('circle').attr('r', 3.6).attr('fill', c.down).attr('stroke', c.nodeStroke).attr('stroke-width', 1.5);
    const hoverDotUp = hoverG.append('circle').attr('r', 3.6).attr('fill', c.up).attr('stroke', c.nodeStroke).attr('stroke-width', 1.5);

    const scaffold = {
      width, height, innerW, innerH,
      gridG, yAxisG, xAxisG,
      stackLayerG,
      areaDownPath, areaUpPath, lineDownPath, lineUpPath,
      hoverG, hoverLine, hoverDotDown, hoverDotUp,
      xScale: null, yScale: null, points: [], appSeries: null, appColors: [], stepSeconds: 60,
      brush: null, brushG: null, roundHandles: null,
      hadBrushOnStart: false,
      brushStartX: null
    };

    const brush = d3.brushX()
      .extent([[0, 0], [innerW, innerH]])
      .on('start', event => {
        if (!state.isProgrammaticBrush) {
          state.isBrushDragging = true;
          scaffold.hadBrushOnStart = state.brushRange !== null;
          if (event.sourceEvent && scaffold.brushG) {
            const [mx] = d3.pointer(event.sourceEvent, scaffold.brushG.node());
            scaffold.brushStartX = mx;
          } else {
            scaffold.brushStartX = null;
          }
        }
        handleBrushEvent(scaffold, event);
      })
      .on('brush', event => handleBrushEvent(scaffold, event))
      .on('end', event => {
        state.isBrushDragging = false;
        handleBrushEvent(scaffold, event);
      });

    scaffold.brush = brush;
    const brushG = g.append('g').attr('class', 'timeline-brush').call(brush);
    scaffold.brushG = brushG;

    const roundHandles = brushG.selectAll('.brush-round-handle')
      .data([{ type: 'w' }, { type: 'e' }])
      .enter()
      .append('g')
      .attr('class', 'brush-round-handle')
      .style('display', 'none');

    roundHandles.append('circle').attr('r', 8).attr('cy', innerH / 2);
    roundHandles.append('line').attr('x1', -2).attr('x2', -2).attr('y1', innerH / 2 - 3.2).attr('y2', innerH / 2 + 3.2);
    roundHandles.append('line').attr('x1', 2).attr('x2', 2).attr('y1', innerH / 2 - 3.2).attr('y2', innerH / 2 + 3.2);
    scaffold.roundHandles = roundHandles;

    const bisectMs = d3.bisector(d => d.tsMs).center;
    brushG.select('.overlay')
      .on('mousemove.hover', function (event) {
        if (!scaffold.xScale || !scaffold.yScale || scaffold.points.length === 0) return;
        const [mx] = d3.pointer(event, this);
        const msAtCursor = scaffold.xScale.invert(mx).getTime();
        const idx = bisectMs(scaffold.points, msAtCursor);
        const pt = scaffold.points[idx];
        if (!pt) return;

        const px = scaffold.xScale(pt.tsMs);
        scaffold.hoverG.style('display', null);
        scaffold.hoverLine.attr('x1', px).attr('x2', px);

        const isAppStack = state.timelineMode === 'apps' && Array.isArray(scaffold.appSeries) && scaffold.appSeries.length > 0;
        if (isAppStack) {
          const totalAtPt = pt.bytesIn + pt.bytesOut;
          scaffold.hoverDotDown.style('display', null).attr('cx', px).attr('cy', scaffold.yScale(totalAtPt));
          scaffold.hoverDotUp.style('display', 'none');

          const rows = scaffold.appSeries
            .map((ser, sIdx) => ({
              name: ser.appName,
              val: (ser.values && ser.values[idx]) ? ser.values[idx] : 0,
              color: scaffold.appColors[sIdx] || '#64748B'
            }))
            .filter(r => r.val > 0)
            .sort((a, b) => b.val - a.val);

          const rowsHtml = rows.length > 0
            ? rows.map(r => `
                <div class="tooltip-row">
                  <span class="tooltip-key"><span class="color-dot" style="background:${r.color}"></span>${escapeHtml(r.name)}</span>
                  <strong>${formatBytes(r.val)}</strong>
                </div>`).join('')
            : '<div class="tooltip-row"><span class="tooltip-key">Kein Traffic</span><strong>0 B</strong></div>';

          showTooltip(event, `
            <div class="tooltip-title">${escapeHtml(formatBucketTime(pt.ts, scaffold.stepSeconds))}</div>
            ${rowsHtml}
            <div class="tooltip-row tooltip-row-total">
              <span>Gesamt</span>
              <span>${formatBytes(totalAtPt)}</span>
            </div>
          `);
        } else {
          scaffold.hoverDotDown.style('display', null).attr('cx', px).attr('cy', scaffold.yScale(pt.bytesIn));
          scaffold.hoverDotUp.style('display', null).attr('cx', px).attr('cy', scaffold.yScale(pt.bytesOut));

          showTooltip(event, `
            <div class="tooltip-title">${escapeHtml(formatBucketTime(pt.ts, scaffold.stepSeconds))}</div>
            <div class="tooltip-row">
              <span class="tooltip-key"><span class="color-dot dot-down"></span>Download</span>
              <strong>${formatBytes(pt.bytesIn)}</strong>
            </div>
            <div class="tooltip-row">
              <span class="tooltip-key"><span class="color-dot dot-up"></span>Upload</span>
              <strong>${formatBytes(pt.bytesOut)}</strong>
            </div>
            <div class="tooltip-row tooltip-row-total">
              <span>Gesamt</span>
              <span>${formatBytes(pt.bytesIn + pt.bytesOut)}</span>
            </div>
          `);
        }
      })
      .on('mouseleave.hover', () => {
        scaffold.hoverG.style('display', 'none');
        hideTooltip();
      });

    tlScaffold = scaffold;
    return scaffold;
  }

  function focusPeakNearX(scaffold, rawMx) {
    const pts = scaffold.points;
    const tl = state.timeline;
    if (!pts || pts.length < 3 || !tl || !scaffold.xScale) return false;

    const mx = Math.max(0, Math.min(scaffold.innerW, rawMx));
    const clickMs = scaffold.xScale.invert(mx).getTime();
    const bisectMs = d3.bisector(d => d.tsMs).center;
    const clickIdx = bisectMs(pts, clickMs);

    const findBestPeak = radius => {
      const start = Math.max(0, clickIdx - radius);
      const end = Math.min(pts.length - 1, clickIdx + radius);
      let bestIdx = clickIdx;
      let bestVol = -1;
      for (let i = start; i <= end; i++) {
        const vol = pts[i].bytesIn + pts[i].bytesOut;
        if (vol > bestVol) {
          bestVol = vol;
          bestIdx = i;
        }
      }
      return { bestIdx, bestVol };
    };

    const nearRadius = Math.max(2, Math.min(4, Math.floor(pts.length * 0.03)));
    let peak = findBestPeak(nearRadius);
    if (peak.bestVol <= 0) {
      peak = findBestPeak(Math.max(8, Math.floor(pts.length * 0.08)));
    }
    if (peak.bestVol <= 0) return false;

    const halfWin = Math.max(2, Math.min(6, Math.round(pts.length * 0.045)));
    let i0 = Math.max(0, peak.bestIdx - halfWin);
    let i1 = Math.min(pts.length - 1, peak.bestIdx + halfWin);
    if (i1 <= i0) {
      i0 = Math.max(0, peak.bestIdx - 1);
      i1 = Math.min(pts.length - 1, peak.bestIdx + 1);
    }

    const fromTs = Math.max(tl.from, pts[i0].ts);
    const toTs = Math.min(tl.to, pts[i1].ts + scaffold.stepSeconds);
    if (toTs <= fromTs) return false;

    let x0 = scaffold.xScale(fromTs * 1000);
    let x1 = scaffold.xScale(toTs * 1000);
    if (x1 - x0 < 14) {
      const mid = (x0 + x1) / 2;
      x0 = Math.max(0, mid - 7);
      x1 = Math.min(scaffold.innerW, mid + 7);
    }

    state.brushRange = [fromTs, toTs];
    state.isProgrammaticBrush = true;
    scaffold.brushG.call(scaffold.brush.move, [x0, x1]);
    state.isProgrammaticBrush = false;

    updateWindowLabel();
    renderFilterChips();
    refreshActiveContent();
    return true;
  }

  function handleBrushEvent(scaffold, event) {
    const sel = event.selection;
    if (!sel) {
      scaffold.roundHandles.style('display', 'none');
    } else {
      scaffold.roundHandles.style('display', null).attr('transform', (d, i) => `translate(${sel[i]}, 0)`);
    }

    if (state.isProgrammaticBrush || !scaffold.xScale) return;

    if (!sel || Math.abs(sel[1] - sel[0]) < 4) {
      if (event.type === 'end') {
        if (scaffold.hadBrushOnStart) {
          state.brushRange = null;
          refreshActiveContent();
        } else if (event.sourceEvent && scaffold.brushStartX !== null) {
          focusPeakNearX(scaffold, scaffold.brushStartX);
        }
      }
      return;
    }

    const d0 = Math.floor(scaffold.xScale.invert(sel[0]).getTime() / 1000);
    const d1 = Math.floor(scaffold.xScale.invert(sel[1]).getTime() / 1000);
    if (d1 <= d0) return;

    state.brushRange = [d0, d1];
    updateWindowLabel();
    renderFilterChips();

    if (event.type === 'end') {
      if (brushThrottleTimer) { clearTimeout(brushThrottleTimer); brushThrottleTimer = null; }
      refreshActiveContent();
    } else if (!brushThrottleTimer) {
      brushThrottleTimer = setTimeout(() => { brushThrottleTimer = null; refreshActiveContent(); }, 85);
    }
  }

  function updateTimelineLegend(series, colors) {
    if (state.timelineMode !== 'apps' || !series || series.length === 0) {
      el.dockLegendItems.innerHTML = `
        <span class="legend-item"><span class="legend-swatch swatch-down"></span>Download</span>
        <span class="legend-item"><span class="legend-swatch swatch-up"></span>Upload</span>
      `;
      return;
    }

    el.dockLegendItems.innerHTML = series.map((ser, idx) => {
      const col = colors[idx] || '#64748B';
      if (ser.isOther) {
        return `<span class="legend-item"><span class="legend-swatch" style="background:${col}"></span>${escapeHtml(ser.appName)}</span>`;
      }
      const isAct = state.selectedApp === ser.appName;
      return `<button type="button" class="legend-app-btn${isAct ? ' active' : ''}" data-legend-app="${escapeHtml(ser.appName)}" title="Klick filtert auf ${escapeHtml(ser.appName)}"><span class="legend-swatch" style="background:${col}"></span>${escapeHtml(truncateText(ser.appName, 14))}</button>`;
    }).join('');
  }

  function renderTimeline(forceRebuild = false) {
    const tl = state.timeline;
    if (!tl || !tl.points || tl.points.length === 0) return;

    const s = ensureTimelineScaffold(forceRebuild);
    if (!s) return;

    const c = getThemeColors();
    // Performance-Optimierung: numerische Epoch-ms vermeiden Date-Allokationen beim 2s-Live-Sync
    const points = tl.points.map(p => ({ ts: p.ts, tsMs: p.ts * 1000, bytesIn: p.bytesIn, bytesOut: p.bytesOut }));
    s.points = points;
    s.stepSeconds = tl.stepSeconds;

    const useAppStack = state.timelineMode === 'apps' && Array.isArray(tl.appSeries) && tl.appSeries.length > 0;
    s.appSeries = useAppStack ? tl.appSeries : null;
    const palette = c.appStackPalette;
    s.appColors = useAppStack
      ? tl.appSeries.map((ser, idx) => ser.isOther ? palette[palette.length - 1] : palette[idx % (palette.length - 1)])
      : [];

    const xScale = d3.scaleTime().domain([tl.from * 1000, tl.to * 1000]).range([0, s.innerW]);
    s.xScale = xScale;

    let maxVal;
    if (useAppStack) {
      maxVal = d3.max(points, (_, i) => {
        let sum = 0;
        for (let k = 0; k < tl.appSeries.length; k++) {
          sum += (tl.appSeries[k].values[i] || 0);
        }
        return sum;
      }) || 1024;
    } else {
      maxVal = d3.max(points, d => Math.max(d.bytesIn, d.bytesOut)) || 1024;
    }

    const yScale = d3.scaleLinear().domain([0, maxVal * 1.12]).nice(3).range([s.innerH, 0]);
    s.yScale = yScale;

    s.gridG.call(d3.axisLeft(yScale).ticks(3).tickSize(-s.innerW).tickFormat(''));
    s.yAxisG.call(d3.axisLeft(yScale).ticks(3).tickFormat(d => d === 0 ? '0' : formatBytes(d)));

    const spanSec = tl.to - tl.from;
    const xTickCount = Math.max(4, Math.min(10, Math.floor(s.innerW / 105)));
    const xAxis = d3.axisBottom(xScale).ticks(xTickCount).tickFormat(d => {
      if (spanSec <= 360) return d.toLocaleTimeString('de-DE', { hour: '2-digit', minute: '2-digit', second: '2-digit' });
      if (spanSec <= 86400 * 1.2) return d.toLocaleTimeString('de-DE', { hour: '2-digit', minute: '2-digit' });
      return d.toLocaleDateString('de-DE', { day: '2-digit', month: '2-digit' });
    });
    s.xAxisG.call(xAxis);

    if (useAppStack) {
      s.areaDownPath.style('display', 'none');
      s.areaUpPath.style('display', 'none');
      s.lineDownPath.style('display', 'none');
      s.lineUpPath.style('display', 'none');
      s.stackLayerG.style('display', null);

      const keys = tl.appSeries.map((_, i) => String(i));
      const rows = points.map((pt, pIdx) => {
        const obj = { tsMs: pt.tsMs };
        for (let k = 0; k < tl.appSeries.length; k++) {
          obj[String(k)] = tl.appSeries[k].values[pIdx] || 0;
        }
        return obj;
      });

      const stacked = d3.stack().keys(keys)(rows);
      const stackArea = d3.area()
        .x(d => xScale(d.data.tsMs))
        .y0(d => yScale(d[0]))
        .y1(d => yScale(d[1]))
        .curve(d3.curveMonotoneX);

      const layers = s.stackLayerG.selectAll('path.stack-band').data(stacked, d => d.key);
      layers.exit().remove();
      layers.enter()
        .append('path')
        .attr('class', 'stack-band')
        .merge(layers)
        .attr('d', stackArea)
        .attr('fill', (_, i) => s.appColors[i] || '#64748B')
        .attr('fill-opacity', c.isDark ? 0.62 : 0.56)
        .attr('stroke', (_, i) => s.appColors[i] || '#64748B')
        .attr('stroke-width', 1.1)
        .attr('stroke-opacity', 0.85);

      updateTimelineLegend(tl.appSeries, s.appColors);
    } else {
      s.stackLayerG.style('display', 'none');
      s.areaDownPath.style('display', null);
      s.areaUpPath.style('display', null);
      s.lineDownPath.style('display', null);
      s.lineUpPath.style('display', null);

      const areaDown = d3.area().x(d => xScale(d.tsMs)).y0(s.innerH).y1(d => yScale(d.bytesIn)).curve(d3.curveMonotoneX);
      const lineDown = d3.line().x(d => xScale(d.tsMs)).y(d => yScale(d.bytesIn)).curve(d3.curveMonotoneX);
      const areaUp = d3.area().x(d => xScale(d.tsMs)).y0(s.innerH).y1(d => yScale(d.bytesOut)).curve(d3.curveMonotoneX);
      const lineUp = d3.line().x(d => xScale(d.tsMs)).y(d => yScale(d.bytesOut)).curve(d3.curveMonotoneX);

      s.areaDownPath.datum(points).attr('d', areaDown);
      s.areaUpPath.datum(points).attr('d', areaUp);
      s.lineDownPath.datum(points).attr('d', lineDown);
      s.lineUpPath.datum(points).attr('d', lineUp);

      updateTimelineLegend(null, null);
    }

    if (!state.isBrushDragging) {
      if (state.brushRange) {
        const b0 = Math.max(tl.from, state.brushRange[0]);
        const b1 = Math.min(tl.to, state.brushRange[1]);
        if (b1 > b0) {
          state.isProgrammaticBrush = true;
          s.brushG.call(s.brush.move, [xScale(b0 * 1000), xScale(b1 * 1000)]);
          state.isProgrammaticBrush = false;
        }
      } else if (forceRebuild) {
        state.isProgrammaticBrush = true;
        s.brushG.call(s.brush.move, null);
        state.isProgrammaticBrush = false;
      }
    }
  }

  // =========================================================
  // Ansicht 2: D3-Sankey-Flussdiagramm (Theme-bewusst & Domain-gruppiert)
  // =========================================================
  function renderSankey() {
    const container = el.sankeyContainer;
    const width = container.clientWidth;
    const height = container.clientHeight;
    if (width < 80 || height < 80) return;

    d3.select(container).selectAll('*').remove();

    const data = state.sankey;
    if (!data || !data.nodes || data.nodes.length === 0 || !data.links || data.links.length === 0) {
      el.sankeySummaryBadge.textContent = 'Keine Flüsse';
      container.innerHTML = `<div class="empty-state"><strong>Keine Datenflüsse im ausgewählten Bereich</strong><span>Zeitraum oder Filter anpassen.</span></div>`;
      return;
    }

    const c = getThemeColors();
    const appNodesCount = data.nodes.filter(n => n.type === 'app').length;
    const hostNodesCount = data.nodes.filter(n => n.type === 'host').length;
    el.sankeySummaryBadge.textContent = `${appNodesCount} Apps → ${hostNodesCount} ${state.groupDomains ? 'Domains' : 'Hosts'}`;

    const rightMargin = Math.min(275, Math.max(210, Math.floor(width * 0.25)));
    const leftMargin = Math.min(195, Math.max(155, Math.floor(width * 0.17)));
    const margin = { top: 18, right: rightMargin, bottom: 26, left: leftMargin };
    const innerW = Math.max(120, width - margin.left - margin.right);
    const innerH = Math.max(100, height - margin.top - margin.bottom);

    const svg = d3.select(container).append('svg').attr('width', width).attr('height', height);
    const defs = svg.append('defs');

    const adaptivePadding = Math.max(8, Math.min(14, Math.floor((innerH * 0.32) / Math.max(1, hostNodesCount))));
    const sankeyGen = d3.sankey()
      .nodeId(d => d.id)
      .nodeAlign(d3.sankeyJustify)
      .nodeWidth(14)
      .nodePadding(adaptivePadding)
      .extent([[margin.left, margin.top], [margin.left + innerW, margin.top + innerH]]);

    const graph = sankeyGen({
      nodes: data.nodes.map(n => ({ ...n })),
      links: data.links.map(l => ({ ...l }))
    });

    const mixScale = d3.interpolateRgb(c.up, c.down);
    function nodeAccentColor(node) {
      const ratio = node.totalBytes > 0 ? node.bytesIn / node.totalBytes : 0.7;
      return mixScale(ratio);
    }

    graph.links.forEach((link, idx) => {
      const ratio = link.value > 0 ? link.bytesIn / link.value : 0.7;
      const startColor = ratio >= 0.5 ? c.sankeyStartDown : c.sankeyStartUp;
      const endColor = mixScale(ratio * 0.85);
      const grad = defs.append('linearGradient')
        .attr('id', `sankey-grad-${idx}`)
        .attr('gradientUnits', 'userSpaceOnUse')
        .attr('x1', link.source.x1)
        .attr('x2', link.target.x0);
      grad.append('stop').attr('offset', '0%').attr('stop-color', startColor);
      grad.append('stop').attr('offset', '100%').attr('stop-color', endColor);
    });

    const linkSel = svg.append('g')
      .selectAll('.sankey-link')
      .data(graph.links)
      .enter()
      .append('path')
      .attr('class', 'sankey-link')
      .attr('d', d3.sankeyLinkHorizontal())
      .attr('stroke', (d, i) => `url(#sankey-grad-${i})`)
      .attr('stroke-width', d => Math.max(2, d.width))
      .attr('stroke-opacity', 0.36);

    const nodeSel = svg.append('g')
      .selectAll('.sankey-node')
      .data(graph.nodes)
      .enter()
      .append('g')
      .attr('class', 'sankey-node');

    nodeSel.append('rect')
      .attr('x', d => d.x0)
      .attr('y', d => d.y0)
      .attr('width', d => d.x1 - d.x0)
      .attr('height', d => Math.max(4, d.y1 - d.y0))
      .attr('rx', 4)
      .attr('fill', d => (d.type === 'host' && d.isLocal) ? c.localAccent : nodeAccentColor(d))
      .attr('stroke', c.nodeStroke)
      .attr('stroke-width', 1.2);

    nodeSel.filter(d => d.type === 'app')
      .append('image')
      .attr('href', d => iconUrl(d.name))
      .attr('x', d => d.x0 - 27)
      .attr('y', d => (d.y0 + d.y1) / 2 - 9)
      .attr('width', 18)
      .attr('height', 18);

    nodeSel.filter(d => d.type === 'app')
      .append('text')
      .attr('x', d => d.x0 - 33)
      .attr('y', d => (d.y0 + d.y1) / 2)
      .attr('dy', '0.35em')
      .attr('text-anchor', 'end')
      .attr('font-size', '12.5px')
      .attr('font-weight', '600')
      .text(d => truncateText(d.name, 14))
      .append('tspan')
      .attr('class', 'node-vol')
      .attr('font-size', '11px')
      .attr('font-weight', '500')
      .text(d => `  ${formatBytes(d.totalBytes)}`);

    const maxHostChars = Math.max(16, Math.floor((rightMargin - 78) / 6.7));
    nodeSel.filter(d => d.type === 'host')
      .append('text')
      .attr('x', d => d.x1 + 10)
      .attr('y', d => (d.y0 + d.y1) / 2)
      .attr('dy', '0.35em')
      .attr('text-anchor', 'start')
      .attr('font-size', '12px')
      .attr('font-weight', d => d.alias ? '600' : '500')
      .text(d => truncateText(d.alias || d.name, maxHostChars))
      .append('tspan')
      .attr('class', 'node-vol')
      .attr('font-size', '11px')
      .text(d => `  ${formatBytes(d.totalBytes)}`);

    function resetHighlight() {
      state.isSankeyHovered = false;
      linkSel.attr('stroke-opacity', 0.36);
      nodeSel.select('rect').attr('opacity', 1);
      hideTooltip();
    }

    nodeSel
      .on('mouseenter', (event, node) => {
        state.isSankeyHovered = true;
        const connectedIds = new Set([node.id]);
        linkSel.attr('stroke-opacity', l => {
          const hit = l.source.id === node.id || l.target.id === node.id;
          if (hit) { connectedIds.add(l.source.id); connectedIds.add(l.target.id); }
          return hit ? 0.82 : 0.08;
        });
        nodeSel.select('rect').attr('opacity', n => connectedIds.has(n.id) ? 1 : 0.28);

        const kindLabel = node.type === 'app' ? 'App' : (state.groupDomains ? 'Domain' : 'Host');
        const displayTitle = node.alias ? `${node.alias}` : node.name;
        const rawHostRow = (node.type === 'host' && node.alias)
          ? `<div class="tooltip-row"><span class="tooltip-key">Host</span><span>${escapeHtml(node.name)}</span></div>`
          : '';
        const netRow = node.type === 'host'
          ? `<div class="tooltip-row"><span class="tooltip-key">Netzwerk</span><strong class="${node.isLocal ? 'stat-local' : ''}">${node.isLocal ? 'Lokal (LAN)' : 'Extern (Internet)'}</strong></div>`
          : (node.localBytes > 0 ? `<div class="tooltip-row"><span class="tooltip-key">Davon Lokal (LAN)</span><strong class="stat-local">${formatBytes(node.localBytes)}</strong></div>` : '');
        showTooltip(event, `
          <div class="tooltip-title">${kindLabel}: ${escapeHtml(displayTitle)}</div>
          ${rawHostRow}
          ${netRow}
          <div class="tooltip-row">
            <span class="tooltip-key"><span class="color-dot dot-down"></span>Download</span>
            <strong>${formatBytes(node.bytesIn)}</strong>
          </div>
          <div class="tooltip-row">
            <span class="tooltip-key"><span class="color-dot dot-up"></span>Upload</span>
            <strong>${formatBytes(node.bytesOut)}</strong>
          </div>
          <div class="tooltip-row tooltip-row-total">
            <span>Gesamt</span>
            <span>${formatBytes(node.totalBytes)}</span>
          </div>
        `);
      })
      .on('mousemove', moveTooltip)
      .on('mouseleave', resetHighlight)
      .on('click', (event, node) => {
        if (node.type === 'app') state.selectedApp = state.selectedApp === node.name ? null : node.name;
        else state.selectedHost = state.selectedHost === node.name ? null : node.name;
        resetHighlight();
        refreshAll(false);
      });

    linkSel
      .on('mouseenter', (event, link) => {
        state.isSankeyHovered = true;
        linkSel.attr('stroke-opacity', l => l === link ? 0.88 : 0.08);
        nodeSel.select('rect').attr('opacity', n => (n.id === link.source.id || n.id === link.target.id) ? 1 : 0.28);

        const targetLabel = link.hostAlias ? `${link.hostAlias} (${link.hostName})` : link.hostName;
        showTooltip(event, `
          <div class="tooltip-title">${escapeHtml(link.appName)} → ${escapeHtml(targetLabel)}</div>
          <div class="tooltip-row">
            <span class="tooltip-key">Netzwerk</span>
            <strong class="${link.isLocal ? 'stat-local' : ''}">${link.isLocal ? 'Lokal (LAN)' : 'Extern (Internet)'}</strong>
          </div>
          <div class="tooltip-row">
            <span class="tooltip-key"><span class="color-dot dot-down"></span>Download</span>
            <strong>${formatBytes(link.bytesIn)}</strong>
          </div>
          <div class="tooltip-row">
            <span class="tooltip-key"><span class="color-dot dot-up"></span>Upload</span>
            <strong>${formatBytes(link.bytesOut)}</strong>
          </div>
          <div class="tooltip-row tooltip-row-total">
            <span>Gesamt</span>
            <span>${formatBytes(link.value)}</span>
          </div>
        `);
      })
      .on('mousemove', moveTooltip)
      .on('mouseleave', resetHighlight);
  }

  // =========================================================
  // Ansicht 3: 30-Tage-Chronik, 12-Monats-Chronik und kumulative Monats-Prognose
  // =========================================================
  function renderChronicle() {
    const data = state.chronicle;
    const container = el.chronicleContainer;
    if (!data || !container) return;

    const isMonths = data.mode === 'months';
    const isForecast = data.mode === 'forecast';
    el.chronicleModeBadge.textContent = isForecast ? 'Monats-Prognose' : (isMonths ? '12 Monate' : '30 Tage');
    el.chronicleSubtitle.textContent = isForecast
      ? 'Kumulativer Monatsverlauf + Hochrechnung (±18 % Korridor) · Klick auf Tag öffnet Details'
      : 'Klick auf Balken zeigt Details in Listen-Ansicht';
    el.chronicleModeToggle.querySelectorAll('button[data-chronicle-mode]').forEach(btn => {
      btn.classList.toggle('active', btn.dataset.chronicleMode === data.mode);
    });

    const budget = data.budget;
    const scopeText = state.scope === 'local' ? 'nur Lokal (LAN)' : (state.scope === 'external' ? 'nur Extern' : 'alle Netzwerke');

    if (isForecast) {
      const actualBuckets = (data.buckets || []).filter(b => !b.isFuture);
      const currentCum = actualBuckets.length > 0 ? actualBuckets[actualBuckets.length - 1].cumulativeBytes : 0;

      // KPI 1: Aktueller Monat kumulativ (Ist)
      el.kpiTodayLabel.textContent = 'Monat bisher (Ist)';
      el.kpiTodayTotal.textContent = formatBytes(currentCum);
      el.kpiTodaySub.textContent = `Extern: ${formatBytes(data.monthExternalBytes || 0)} · Lokal: ${formatBytes(data.monthLocalBytes || 0)}`;

      // KPI 2: Hochrechnung Monatsende + Budget-Balken
      el.kpiMonthLabel.textContent = 'Prognose Monatsende';
      el.kpiMonthTotal.textContent = `~ ${formatBytes(data.projectedMonthEndBytes || 0)}`;
      if (budget && budget.enabled && budget.period === 'month' && budget.limitBytes > 0) {
        const projPct = Math.round(((data.projectedMonthEndExternalBytes || 0) / budget.limitBytes) * 1000) / 10;
        el.kpiBudgetBarWrap.classList.remove('hidden');
        el.kpiBudgetFill.style.width = `${Math.min(100, Math.max(2, projPct)).toFixed(1)}%`;
        el.kpiBudgetFill.classList.toggle('warn', projPct >= (budget.warnPercent || 80) && projPct < 100);
        el.kpiBudgetFill.classList.toggle('exceeded', projPct >= 100);
        el.kpiMonthSub.textContent = `Extern: ~${formatBytes(data.projectedMonthEndExternalBytes || 0)} (${numFmt1.format(projPct)}% von ${numFmt0.format(budget.limitGb)} GB)`;
      } else {
        el.kpiBudgetBarWrap.classList.add('hidden');
        el.kpiMonthSub.textContent = `Extern: ~${formatBytes(data.projectedMonthEndExternalBytes || 0)} (${scopeText})`;
      }

      // KPI 3: Aktuelles Tagestempo
      el.kpiAvgLabel.textContent = 'Aktuelles Tempo';
      el.kpiAvgTotal.textContent = `${formatBytes(data.dailyPaceBytes || 0)} / Tag`;
      el.kpiAvgSub.textContent = `Gewichtet (letzte 7 Tage + Monat)`;

      // KPI 4: Prognose-Status / voraussichtlicher Budget-Überschreitungstag
      el.kpiPeakLabel.textContent = 'Trend-Status';
      el.kpiPeakTotal.textContent = data.forecastNote || '—';
      el.kpiPeakSub.textContent = data.peakLabel ? `Bisheriger Spitzentag: ${data.peakLabel} (${formatBytes(data.peakBytes || 0)})` : '—';
    } else {
      // KPI 1: Heute (inkl. Vortags-Delta)
      el.kpiTodayLabel.textContent = 'Heute (Gesamt)';
      const todayTotal = (data.todayExternalBytes || 0) + (data.todayLocalBytes || 0);
      el.kpiTodayTotal.textContent = formatBytes(todayTotal);
      let deltaPrefix = '';
      if (data.todayDeltaPercent !== null && data.todayDeltaPercent !== undefined) {
        const dSign = data.todayDeltaPercent > 0 ? '+' : (data.todayDeltaPercent < 0 ? '−' : '±');
        deltaPrefix = `${dSign}${numFmt1.format(Math.abs(data.todayDeltaPercent))} % ggü. gestern · `;
      }
      el.kpiTodaySub.textContent = `${deltaPrefix}Extern: ${formatBytes(data.todayExternalBytes || 0)} · Lokal: ${formatBytes(data.todayLocalBytes || 0)}`;

      // KPI 2: Aktueller Monat (Extern) + optionaler Budget-Balken
      el.kpiMonthTotal.textContent = formatBytes(data.monthExternalBytes || 0);
      if (budget && budget.enabled && budget.limitBytes > 0) {
        const periodName = budget.period === 'day' ? 'Tagesbudget' : 'Monatsbudget';
        el.kpiMonthLabel.textContent = budget.period === 'day' ? 'Tagesbudget (Extern)' : 'Aktueller Monat (Extern)';
        if (budget.period === 'day') {
          el.kpiMonthTotal.textContent = formatBytes(budget.usedExternalBytes || 0);
        }
        el.kpiBudgetBarWrap.classList.remove('hidden');
        const pct = Math.max(0, budget.usedPercent || 0);
        el.kpiBudgetFill.style.width = `${Math.min(100, Math.max(2, pct)).toFixed(1)}%`;
        el.kpiBudgetFill.classList.toggle('warn', Boolean(budget.isWarning));
        el.kpiBudgetFill.classList.toggle('exceeded', Boolean(budget.isExceeded));
        el.kpiMonthSub.textContent = `${numFmt1.format(pct)}% von ${numFmt0.format(budget.limitGb)} GB (${periodName}) · Lokal: ${formatBytes(data.monthLocalBytes || 0)}`;
      } else {
        el.kpiMonthLabel.textContent = 'Aktueller Monat (Extern)';
        el.kpiBudgetBarWrap.classList.add('hidden');
        el.kpiMonthSub.textContent = `Lokal: ${formatBytes(data.monthLocalBytes || 0)} · kein Budget aktiv`;
      }

      // KPI 3: Durchschnitt je Tag bzw. Monat
      el.kpiAvgLabel.textContent = isMonths ? 'Ø pro Monat' : 'Ø pro Tag';
      el.kpiAvgTotal.textContent = formatBytes(data.averageBytesPerBucket || 0);
      el.kpiAvgSub.textContent = `Aktive ${isMonths ? 'Monate' : 'Tage'} (${scopeText})`;

      // KPI 4: Höchstwert (Peak)
      el.kpiPeakLabel.textContent = isMonths ? 'Spitzenmonat' : 'Spitzentag';
      el.kpiPeakTotal.textContent = formatBytes(data.peakBytes || 0);
      el.kpiPeakSub.textContent = data.peakLabel || '—';
    }

    const width = container.clientWidth;
    const height = container.clientHeight;
    if (width < 80 || height < 80) return;

    d3.select(container).selectAll('*').remove();

    const buckets = data.buckets || [];
    if (buckets.length === 0) {
      container.innerHTML = `<div class="empty-state"><strong>Keine Chronik-Daten vorhanden</strong><span>Filter anpassen oder Traffic abwarten.</span></div>`;
      return;
    }

    if (isForecast) {
      renderChronicleForecastChart(container, data, width, height);
      return;
    }

    const margin = { top: 16, right: 22, bottom: 36, left: 66 };
    const innerW = Math.max(80, width - margin.left - margin.right);
    const innerH = Math.max(60, height - margin.top - margin.bottom);

    const svg = d3.select(container).append('svg').attr('width', width).attr('height', height);
    const g = svg.append('g').attr('transform', `translate(${margin.left}, ${margin.top})`);

    const xScale = d3.scaleBand()
      .domain(buckets.map(b => b.label))
      .range([0, innerW])
      .paddingInner(isMonths ? 0.28 : 0.24)
      .paddingOuter(0.08);

    const maxBar = d3.max(buckets, b => b.totalBytes) || 1024;
    const showBudgetLine = Boolean(
      state.scope !== 'local' &&
      budget && budget.enabled && budget.limitBytes > 0 &&
      ((isMonths && budget.period === 'month') || (!isMonths && budget.period === 'day'))
    );
    let yMax = maxBar * 1.14;
    if (showBudgetLine && budget.limitBytes <= maxBar * 2.4) {
      yMax = Math.max(yMax, budget.limitBytes * 1.12);
    }

    const yScale = d3.scaleLinear().domain([0, yMax]).nice(4).range([innerH, 0]);

    g.append('g')
      .attr('class', 'timeline-grid')
      .call(d3.axisLeft(yScale).ticks(4).tickSize(-innerW).tickFormat(''));

    g.append('g')
      .attr('class', 'timeline-axis')
      .call(d3.axisLeft(yScale).ticks(4).tickFormat(d => d === 0 ? '0' : formatBytes(d)));

    const labelStep = isMonths ? 1 : (innerW < 760 ? 3 : (innerW < 1060 ? 2 : 1));
    const tickValues = buckets.filter((_, i) => i % labelStep === 0 || i === buckets.length - 1).map(b => b.label);

    g.append('g')
      .attr('class', 'timeline-axis')
      .attr('transform', `translate(0, ${innerH})`)
      .call(d3.axisBottom(xScale).tickValues(tickValues));

    const bw = xScale.bandwidth();
    const groups = g.selectAll('.chronicle-bar-group')
      .data(buckets)
      .enter()
      .append('g')
      .attr('class', 'chronicle-bar-group')
      .attr('transform', d => `translate(${xScale(d.label)}, 0)`);

    groups.append('rect')
      .attr('class', 'bar-hit')
      .attr('x', -2)
      .attr('y', 0)
      .attr('width', bw + 4)
      .attr('height', innerH)
      .attr('rx', 4);

    groups.append('rect')
      .attr('class', 'chronicle-bar-down')
      .attr('x', 0)
      .attr('width', bw)
      .attr('y', d => yScale(d.bytesIn))
      .attr('height', d => Math.max(0, innerH - yScale(d.bytesIn)))
      .attr('rx', d => d.bytesOut <= 0 ? 3 : 0);

    groups.append('rect')
      .attr('class', 'chronicle-bar-up')
      .attr('x', 0)
      .attr('width', bw)
      .attr('y', d => yScale(d.bytesIn + d.bytesOut))
      .attr('height', d => Math.max(0, yScale(d.bytesIn) - yScale(d.bytesIn + d.bytesOut)))
      .attr('rx', 3);

    if (showBudgetLine && budget.limitBytes <= yScale.domain()[1]) {
      const ly = yScale(budget.limitBytes);
      const clsExtra = budget.isExceeded ? ' exceeded' : '';
      g.append('line')
        .attr('class', `chronicle-budget-line${clsExtra}`)
        .attr('x1', 0)
        .attr('x2', innerW)
        .attr('y1', ly)
        .attr('y2', ly);
      g.append('text')
        .attr('class', `chronicle-budget-label${clsExtra}`)
        .attr('x', innerW - 4)
        .attr('y', Math.max(11, ly - 5))
        .attr('text-anchor', 'end')
        .text(`Limit (Extern): ${numFmt0.format(budget.limitGb)} GB`);
    }

    groups
      .on('mouseenter', (event, b) => {
        const topAppRow = b.topApp
          ? `<div class="tooltip-row"><span class="tooltip-key">Top-App</span><strong>${escapeHtml(b.topApp)}</strong></div>`
          : '';
        showTooltip(event, `
          <div class="tooltip-title">${escapeHtml(b.fullLabel)}</div>
          <div class="tooltip-row">
            <span class="tooltip-key"><span class="color-dot dot-down"></span>Download</span>
            <strong>${formatBytes(b.bytesIn)}</strong>
          </div>
          <div class="tooltip-row">
            <span class="tooltip-key"><span class="color-dot dot-up"></span>Upload</span>
            <strong>${formatBytes(b.bytesOut)}</strong>
          </div>
          <div class="tooltip-row tooltip-row-total">
            <span>Gesamt</span>
            <span>${formatBytes(b.totalBytes)}</span>
          </div>
          <div class="tooltip-row">
            <span class="tooltip-key"><span class="scope-dot dot-ext"></span>Extern</span>
            <span>${formatBytes(b.externalBytes)}</span>
          </div>
          <div class="tooltip-row">
            <span class="tooltip-key"><span class="scope-dot dot-loc"></span>Lokal (LAN)</span>
            <span class="stat-local">${formatBytes(b.localBytes)}</span>
          </div>
          ${topAppRow}
          ${b.totalBytes > 0 ? '<div class="setting-hint" style="margin-top:5px;">Klick für Detail-Ansicht →</div>' : ''}
        `);
      })
      .on('mousemove', moveTooltip)
      .on('mouseleave', hideTooltip)
      .on('click', (event, b) => {
        if (b.totalBytes <= 0) return;
        hideTooltip();
        state.customRange = { from: b.from, to: b.to, label: b.fullLabel };
        clearBrush(false);
        setView('list');
        refreshAll(false);
        showToast(`Zeitraum geöffnet: ${b.fullLabel}`);
      });
  }

  function renderChronicleForecastChart(container, data, width, height) {
    const c = getThemeColors();
    const buckets = data.buckets || [];
    const budget = data.budget;

    const margin = { top: 20, right: 88, bottom: 36, left: 68 };
    const innerW = Math.max(80, width - margin.left - margin.right);
    const innerH = Math.max(60, height - margin.top - margin.bottom);

    const svg = d3.select(container).append('svg').attr('width', width).attr('height', height);
    const defs = svg.append('defs');
    const gradActual = defs.append('linearGradient').attr('id', 'fc-grad-actual').attr('x1', '0%').attr('y1', '0%').attr('x2', '0%').attr('y2', '100%');
    gradActual.append('stop').attr('offset', '0%').attr('stop-color', c.down).attr('stop-opacity', 0.34);
    gradActual.append('stop').attr('offset', '100%').attr('stop-color', c.down).attr('stop-opacity', 0.02);

    const g = svg.append('g').attr('transform', `translate(${margin.left}, ${margin.top})`);

    const xScale = d3.scalePoint()
      .domain(buckets.map(b => b.label))
      .range([0, innerW])
      .padding(0.2);

    const maxActual = d3.max(buckets, b => b.isFuture ? 0 : b.cumulativeBytes) || 1024;
    const maxProj = d3.max(buckets, b => b.projectedHighBytes || b.projectedCumulativeBytes || 0) || maxActual;
    const showBudgetLine = Boolean(state.scope !== 'local' && budget && budget.enabled && budget.period === 'month' && budget.limitBytes > 0);
    let yMax = Math.max(maxActual, maxProj, data.projectedMonthEndBytes || 0) * 1.12;
    if (showBudgetLine && budget.limitBytes <= yMax * 2.2) {
      yMax = Math.max(yMax, budget.limitBytes * 1.1);
    }

    const yScale = d3.scaleLinear().domain([0, Math.max(1024, yMax)]).nice(4).range([innerH, 0]);

    g.append('g')
      .attr('class', 'timeline-grid')
      .call(d3.axisLeft(yScale).ticks(4).tickSize(-innerW).tickFormat(''));

    g.append('g')
      .attr('class', 'timeline-axis')
      .call(d3.axisLeft(yScale).ticks(4).tickFormat(d => d === 0 ? '0' : formatBytes(d)));

    const labelStep = innerW < 760 ? 3 : (innerW < 1080 ? 2 : 1);
    const tickValues = buckets.filter((b, i) => i % labelStep === 0 || i === buckets.length - 1 || b.isToday).map(b => b.label);

    g.append('g')
      .attr('class', 'timeline-axis')
      .attr('transform', `translate(0, ${innerH})`)
      .call(d3.axisBottom(xScale).tickValues(tickValues));

    const actualPts = buckets.filter(b => !b.isFuture);
    const projPts = buckets.filter(b => b.projectedCumulativeBytes !== null && b.projectedCumulativeBytes !== undefined);
    const todayPt = buckets.find(b => b.isToday);

    // 1. Schattierter ±18 %-Prognose-Korridor
    if (projPts.length >= 2) {
      const corridorArea = d3.area()
        .x(d => xScale(d.label))
        .y0(d => yScale(d.projectedLowBytes ?? d.projectedCumulativeBytes))
        .y1(d => yScale(d.projectedHighBytes ?? d.projectedCumulativeBytes))
        .curve(d3.curveMonotoneX);
      g.append('path').datum(projPts).attr('class', 'forecast-corridor').attr('d', corridorArea);
    }

    // 2. Kumulative Ist-Fläche + klare Kurvenlinie
    if (actualPts.length > 0) {
      const areaGen = d3.area()
        .x(d => xScale(d.label))
        .y0(innerH)
        .y1(d => yScale(d.cumulativeBytes))
        .curve(d3.curveMonotoneX);
      const lineGen = d3.line()
        .x(d => xScale(d.label))
        .y(d => yScale(d.cumulativeBytes))
        .curve(d3.curveMonotoneX);
      g.append('path').datum(actualPts).attr('fill', 'url(#fc-grad-actual)').attr('d', areaGen);
      g.append('path').datum(actualPts).attr('class', 'forecast-actual-line').attr('fill', 'none').attr('d', lineGen);
    }

    // 3. Gestrichelte Hochrechnungslinie bis zum Monatsende
    if (projPts.length >= 2) {
      const projLine = d3.line()
        .x(d => xScale(d.label))
        .y(d => yScale(d.projectedCumulativeBytes))
        .curve(d3.curveMonotoneX);
      g.append('path').datum(projPts).attr('class', 'forecast-proj-line').attr('fill', 'none').attr('d', projLine);

      const lastProj = projPts[projPts.length - 1];
      const lx = xScale(lastProj.label);
      const ly = yScale(lastProj.projectedCumulativeBytes);
      g.append('circle').attr('cx', lx).attr('cy', ly).attr('r', 4.5).attr('fill', c.up).attr('stroke', c.nodeStroke).attr('stroke-width', 1.8);
      g.append('text')
        .attr('x', lx + 7)
        .attr('y', ly + 4)
        .attr('font-size', '11px')
        .attr('font-weight', '700')
        .attr('fill', c.upStroke)
        .text(`~${formatBytes(lastProj.projectedCumulativeBytes)}`);
    }

    // 4. Vertikale „Heute“-Markierung
    if (todayPt) {
      const tx = xScale(todayPt.label);
      const ty = yScale(todayPt.cumulativeBytes);
      g.append('line').attr('class', 'forecast-today-line').attr('x1', tx).attr('x2', tx).attr('y1', 0).attr('y2', innerH);
      g.append('circle').attr('cx', tx).attr('cy', ty).attr('r', 5).attr('fill', c.down).attr('stroke', c.nodeStroke).attr('stroke-width', 2);
      g.append('text')
        .attr('x', tx)
        .attr('y', -5)
        .attr('text-anchor', 'middle')
        .attr('font-size', '10.5px')
        .attr('font-weight', '700')
        .attr('fill', c.downStroke)
        .text('Heute');
    }

    // 5. Optionale Internet-Budget-Referenzlinie
    if (showBudgetLine && budget.limitBytes <= yScale.domain()[1]) {
      const ly = yScale(budget.limitBytes);
      const exceeded = (data.projectedMonthEndExternalBytes || 0) >= budget.limitBytes || budget.isExceeded;
      const clsExtra = exceeded ? ' exceeded' : '';
      g.append('line')
        .attr('class', `chronicle-budget-line${clsExtra}`)
        .attr('x1', 0)
        .attr('x2', innerW)
        .attr('y1', ly)
        .attr('y2', ly);
      g.append('text')
        .attr('class', `chronicle-budget-label${clsExtra}`)
        .attr('x', 6)
        .attr('y', Math.max(12, ly - 5))
        .attr('text-anchor', 'start')
        .text(`Monatsbudget (Extern): ${numFmt0.format(budget.limitGb)} GB`);
    }

    // 6. Interaktive Hover-Trefferspalten und Datenpunkte
    const stepW = buckets.length > 1 ? (innerW / buckets.length) : 28;
    const hitG = g.selectAll('.forecast-point').data(buckets).enter().append('g').attr('class', 'forecast-point');
    hitG.append('rect')
      .attr('x', d => xScale(d.label) - stepW / 2)
      .attr('y', 0)
      .attr('width', stepW)
      .attr('height', innerH)
      .attr('fill', 'transparent');

    hitG.append('circle')
      .attr('cx', d => xScale(d.label))
      .attr('cy', d => yScale(d.isFuture ? (d.projectedCumulativeBytes || 0) : d.cumulativeBytes))
      .attr('r', d => d.isToday ? 0 : 3)
      .attr('fill', d => d.isFuture ? c.up : c.down)
      .attr('opacity', 0.72);

    hitG
      .on('mouseenter', (event, b) => {
        if (b.isFuture) {
          showTooltip(event, `
            <div class="tooltip-title">${escapeHtml(b.fullLabel)} (Prognose)</div>
            <div class="tooltip-row">
              <span class="tooltip-key"><span class="color-dot dot-up"></span>Erwartet (kumulativ)</span>
              <strong>~ ${formatBytes(b.projectedCumulativeBytes || 0)}</strong>
            </div>
            <div class="tooltip-row">
              <span class="tooltip-key">Korridor (±18 %)</span>
              <span>${formatBytes(b.projectedLowBytes || 0)} – ${formatBytes(b.projectedHighBytes || 0)}</span>
            </div>
          `);
        } else {
          const topAppRow = b.topApp
            ? `<div class="tooltip-row"><span class="tooltip-key">Top-App des Tages</span><strong>${escapeHtml(b.topApp)}</strong></div>`
            : '';
          showTooltip(event, `
            <div class="tooltip-title">${escapeHtml(b.fullLabel)}${b.isToday ? ' (Heute)' : ''}</div>
            <div class="tooltip-row">
              <span class="tooltip-key"><span class="color-dot dot-down"></span>Kumulativ im Monat</span>
              <strong>${formatBytes(b.cumulativeBytes)}</strong>
            </div>
            <div class="tooltip-row">
              <span class="tooltip-key">Tagesvolumen</span>
              <strong>${formatBytes(b.totalBytes)}</strong>
            </div>
            <div class="tooltip-row">
              <span class="tooltip-key"><span class="scope-dot dot-ext"></span>Extern / Lokal</span>
              <span>${formatBytes(b.externalBytes)} · <span class="stat-local">${formatBytes(b.localBytes)}</span></span>
            </div>
            ${topAppRow}
            ${b.totalBytes > 0 ? '<div class="setting-hint" style="margin-top:5px;">Klick für Tagesdetails →</div>' : ''}
          `);
        }
      })
      .on('mousemove', moveTooltip)
      .on('mouseleave', hideTooltip)
      .on('click', (event, b) => {
        if (b.isFuture || b.totalBytes <= 0) return;
        hideTooltip();
        state.customRange = { from: b.from, to: b.to, label: b.fullLabel };
        clearBrush(false);
        setView('list');
        refreshAll(false);
        showToast(`Zeitraum geöffnet: ${b.fullLabel}`);
      });
  }

  // =========================================================
  // Ansicht 4A: 7×24-Aktivitäts-Heatmap (Wochentag × lokale Uhrzeit)
  // =========================================================
  function renderHeatmap() {
    const container = el.heatmapStage;
    const data = state.heatmap;
    if (!container) return;

    if (!data || !data.cells || data.cells.length === 0 || data.totalBytes <= 0) {
      el.hmInsightPeak.textContent = 'Peak: —';
      el.hmInsightDay.textContent = 'Tag: —';
      el.hmInsightNight.textContent = 'Nacht (00–06): 0 %';
      container.innerHTML = `<div class="empty-state"><strong>Keine Aktivitätsdaten im Zeitraum</strong><span>Wähle z. B. 7 Tage oder 30 Tage für ein aussagekräftiges Wochenmuster.</span></div>`;
      return;
    }

    el.hmInsightPeak.textContent = data.peakSlotLabel
      ? `Peak: ${data.peakSlotLabel} (${formatBytes(data.peakSlotBytes)})`
      : 'Peak: —';
    el.hmInsightDay.textContent = data.peakDayLabel
      ? `Aktivster Tag: ${data.peakDayLabel} (${formatBytes(data.peakDayBytes)})`
      : 'Tag: —';
    el.hmInsightNight.textContent = `Nacht (00–06): ${numFmt1.format(data.nightSharePercent)} % (${formatBytes(data.nightBytes)})`;

    const width = container.clientWidth;
    const height = container.clientHeight;
    if (width < 120 || height < 100) return;

    d3.select(container).selectAll('*').remove();

    const c = getThemeColors();
    const days = ['Mo', 'Di', 'Mi', 'Do', 'Fr', 'Sa', 'So'];
    const hours = d3.range(24);
    const margin = { top: 30, right: 24, bottom: 34, left: 46 };
    const innerW = Math.max(100, width - margin.left - margin.right);
    const innerH = Math.max(80, height - margin.top - margin.bottom);

    const svg = d3.select(container).append('svg').attr('width', width).attr('height', height);
    const g = svg.append('g').attr('transform', `translate(${margin.left}, ${margin.top})`);

    const xScale = d3.scaleBand().domain(hours).range([0, innerW]).padding(0.08);
    const yScale = d3.scaleBand().domain(d3.range(7)).range([0, innerH]).padding(0.12);

    const maxCell = Math.max(1, data.maxCellBytes);
    const paletteStops = state.scope === 'local' ? c.hmLocalScale : c.hmScale;
    const interpolator = d3.interpolateRgbBasis(paletteStops);
    // Quadratwurzel-Normierung hebt dezente Nacht-/Hintergrundaktivität klar sichtbar hervor
    const colorFor = val => {
      if (!val || val <= 0) return c.hmEmpty;
      const t = Math.pow(val / maxCell, 0.52);
      return interpolator(Math.max(0.08, Math.min(1, t)));
    };

    // Spalten-Beschriftung: Uhrzeiten (oben)
    g.selectAll('.hm-hour-label')
      .data(hours)
      .enter()
      .append('text')
      .attr('class', 'hm-axis-label')
      .attr('x', h => xScale(h) + xScale.bandwidth() / 2)
      .attr('y', -10)
      .attr('text-anchor', 'middle')
      .text(h => String(h).padStart(2, '0'));

    // Zeilen-Beschriftung: Wochentage (links)
    g.selectAll('.hm-day-label')
      .data(days)
      .enter()
      .append('text')
      .attr('class', 'hm-axis-label')
      .attr('x', -12)
      .attr('y', (_, i) => yScale(i) + yScale.bandwidth() / 2)
      .attr('dy', '0.35em')
      .attr('text-anchor', 'end')
      .text(d => d);

    // Dezente Nachtzeit-Klammer (00:00 – 06:00 Uhr)
    const nightEndX = xScale(5) + xScale.bandwidth() + 2;
    g.append('text')
      .attr('class', 'hm-axis-label')
      .attr('x', (xScale(0) + nightEndX) / 2)
      .attr('y', innerH + 18)
      .attr('text-anchor', 'middle')
      .attr('font-size', '10.5px')
      .text('Nachtzeit (00–06 Uhr)');

    // Farbskalen-Legende unten rechts
    const legendW = 140;
    const legendId = 'hm-legend-grad';
    const defs = svg.append('defs');
    const lg = defs.append('linearGradient').attr('id', legendId).attr('x1', '0%').attr('x2', '100%');
    paletteStops.forEach((col, i) => {
      lg.append('stop').attr('offset', `${(i / (paletteStops.length - 1)) * 100}%`).attr('stop-color', col);
    });
    const legG = g.append('g').attr('transform', `translate(${innerW - legendW - 56}, ${innerH + 8})`);
    legG.append('text').attr('class', 'hm-axis-label').attr('x', -6).attr('y', 10).attr('text-anchor', 'end').attr('font-size', '10.5px').text('0 B');
    legG.append('rect').attr('x', 0).attr('y', 1).attr('width', legendW).attr('height', 10).attr('rx', 5).attr('fill', `url(#${legendId})`);
    legG.append('text').attr('class', 'hm-axis-label').attr('x', legendW + 6).attr('y', 10).attr('text-anchor', 'start').attr('font-size', '10.5px').text(formatBytes(maxCell));

    // 7 × 24 abgerundete Matrix-Zellen
    g.selectAll('.hm-cell')
      .data(data.cells)
      .enter()
      .append('rect')
      .attr('class', 'hm-cell')
      .attr('x', d => xScale(d.hour))
      .attr('y', d => yScale(d.dayOfWeek))
      .attr('width', xScale.bandwidth())
      .attr('height', yScale.bandwidth())
      .attr('rx', 5)
      .attr('fill', d => colorFor(d.totalBytes))
      .on('mouseenter', (event, cell) => {
        const dayName = ['Montag', 'Dienstag', 'Mittwoch', 'Donnerstag', 'Freitag', 'Samstag', 'Sonntag'][cell.dayOfWeek];
        const slotStr = `${String(cell.hour).padStart(2, '0')}:00–${String((cell.hour + 1) % 24).padStart(2, '0')}:00`;
        const hostDisp = cell.topHostAlias ? `${cell.topHostAlias} (${cell.topHost})` : cell.topHost;
        const appRow = cell.topApp ? `<div class="tooltip-row"><span class="tooltip-key">Top-App</span><strong>${escapeHtml(cell.topApp)}</strong></div>` : '';
        const hostRow = hostDisp ? `<div class="tooltip-row"><span class="tooltip-key">Top-Host</span><span>${escapeHtml(truncateText(hostDisp, 28))}</span></div>` : '';
        showTooltip(event, `
          <div class="tooltip-title">${dayName}, ${slotStr}</div>
          <div class="tooltip-row">
            <span class="tooltip-key"><span class="color-dot dot-down"></span>Download</span>
            <strong>${formatBytes(cell.bytesIn)}</strong>
          </div>
          <div class="tooltip-row">
            <span class="tooltip-key"><span class="color-dot dot-up"></span>Upload</span>
            <strong>${formatBytes(cell.bytesOut)}</strong>
          </div>
          <div class="tooltip-row tooltip-row-total">
            <span>Gesamt</span>
            <span>${formatBytes(cell.totalBytes)}</span>
          </div>
          <div class="tooltip-row">
            <span class="tooltip-key"><span class="scope-dot dot-ext"></span>Extern / Lokal</span>
            <span>${formatBytes(cell.externalBytes)} · <span class="stat-local">${formatBytes(cell.localBytes)}</span></span>
          </div>
          ${appRow}
          ${hostRow}
          ${cell.topApp ? `<div class="setting-hint" style="margin-top:5px;">Klick filtert auf ${escapeHtml(cell.topApp)}</div>` : ''}
        `);
      })
      .on('mousemove', moveTooltip)
      .on('mouseleave', hideTooltip)
      .on('click', (_, cell) => {
        if (!cell.topApp) return;
        hideTooltip();
        state.selectedApp = state.selectedApp === cell.topApp ? null : cell.topApp;
        refreshAll(false);
      });
  }

  // =========================================================
  // Ansicht 4B: Interaktive Volumen-Treemap (App → Hosts/Domains)
  // =========================================================
  function renderTreemap() {
    const container = el.treemapStage;
    const data = state.treemap;
    if (!container) return;

    el.treemapColorToggle.querySelectorAll('button[data-tm-color]').forEach(b => {
      b.classList.toggle('active', b.dataset.tmColor === state.treemapColorMode);
    });

    const zoomedAppObj = state.treemapZoomApp && data && data.apps
      ? data.apps.find(a => !a.isOther && a.appName === state.treemapZoomApp)
      : null;

    if (zoomedAppObj) {
      el.treemapBackBtn.textContent = `← Alle Apps (${zoomedAppObj.appName})`;
      el.treemapBackBtn.classList.remove('hidden');
    } else {
      el.treemapBackBtn.classList.add('hidden');
    }

    container.innerHTML = '';

    if (!data || !data.apps || data.apps.length === 0 || data.totalBytes <= 0) {
      container.innerHTML = `<div class="empty-state"><strong>Keine Daten für Treemap im Zeitraum</strong><span>Filter oder Zeitraum anpassen.</span></div>`;
      return;
    }

    const padX = 24, padY = 22;
    const width = Math.max(120, container.clientWidth - padX);
    const height = Math.max(100, container.clientHeight - padY);
    if (width < 120 || height < 100) return;

    const c = getThemeColors();
    const ratioInterp = d3.interpolateRgb(c.up, c.down);
    function tileBgColor(bytesIn, bytesOut, isLocal, localBytes = 0, totalBytes = 0) {
      if (state.treemapColorMode === 'scope') {
        const locRatio = totalBytes > 0 ? (localBytes / totalBytes) : (isLocal ? 1 : 0);
        return d3.interpolateRgb(c.isDark ? '#1E3A8A' : '#1D4ED8', c.isDark ? '#0F766E' : '#0D9488')(locRatio);
      }
      const tot = bytesIn + bytesOut;
      const dlRatio = tot > 0 ? bytesIn / tot : 0.7;
      return ratioInterp(dlRatio);
    }

    const canvas = document.createElement('div');
    canvas.className = 'treemap-canvas';
    container.appendChild(canvas);

    // Zoom-Modus: zeigt 100 % der Hosts/Domains einer einzelnen Anwendung
    if (zoomedAppObj) {
      const childrenData = (zoomedAppObj.children && zoomedAppObj.children.length > 0)
        ? zoomedAppObj.children
        : [{ host: zoomedAppObj.appName, alias: null, bytesIn: zoomedAppObj.bytesIn, bytesOut: zoomedAppObj.bytesOut, totalBytes: zoomedAppObj.totalBytes, isLocal: zoomedAppObj.localBytes > 0 && zoomedAppObj.externalBytes === 0, shareOfAppPercent: 100 }];

      const root = d3.hierarchy({ name: zoomedAppObj.appName, children: childrenData })
        .sum(d => d.totalBytes || 0)
        .sort((a, b) => b.value - a.value);

      d3.treemap().tile(d3.treemapSquarify).size([width, height]).padding(4).round(true)(root);

      root.leaves().forEach(leaf => {
        const d = leaf.data;
        const w = Math.max(0, leaf.x1 - leaf.x0);
        const h = Math.max(0, leaf.y1 - leaf.y0);
        if (w < 6 || h < 6) return;

        const tile = document.createElement('div');
        tile.className = 'tm-host-tile';
        tile.style.left = `${leaf.x0}px`;
        tile.style.top = `${leaf.y0}px`;
        tile.style.width = `${w}px`;
        tile.style.height = `${h}px`;
        tile.style.background = tileBgColor(d.bytesIn, d.bytesOut, d.isLocal, d.isLocal ? d.totalBytes : 0, d.totalBytes);

        const disp = d.alias || d.host;
        if (w >= 58 && h >= 32) {
          tile.innerHTML = `
            <div class="tm-host-name tm-ellipsis">${escapeHtml(disp)}${d.isLocal ? ' · LOKAL' : ''}</div>
            ${h >= 46 ? `<div class="tm-host-sub tm-ellipsis">${formatBytes(d.totalBytes)} (${numFmt1.format(d.shareOfAppPercent || 0)} %)</div>` : ''}
          `;
        }

        tile.addEventListener('mouseenter', ev => {
          const rawRow = d.alias ? `<div class="tooltip-row"><span class="tooltip-key">Host</span><span>${escapeHtml(d.host)}</span></div>` : '';
          showTooltip(ev, `
            <div class="tooltip-title">${escapeHtml(zoomedAppObj.appName)} → ${escapeHtml(disp)}</div>
            ${rawRow}
            <div class="tooltip-row"><span class="tooltip-key">Netzwerk</span><strong class="${d.isLocal ? 'stat-local' : ''}">${d.isLocal ? 'Lokal (LAN)' : 'Extern (Internet)'}</strong></div>
            <div class="tooltip-row"><span class="tooltip-key"><span class="color-dot dot-down"></span>Download</span><strong>${formatBytes(d.bytesIn)}</strong></div>
            <div class="tooltip-row"><span class="tooltip-key"><span class="color-dot dot-up"></span>Upload</span><strong>${formatBytes(d.bytesOut)}</strong></div>
            <div class="tooltip-row tooltip-row-total"><span>Anteil an ${escapeHtml(zoomedAppObj.appName)}</span><span>${formatBytes(d.totalBytes)} (${numFmt1.format(d.shareOfAppPercent || 0)} %)</span></div>
            ${!d.host.startsWith('Weitere ') ? '<div class="setting-hint" style="margin-top:5px;">Klick filtert global auf diesen Host</div>' : ''}
          `);
        });
        tile.addEventListener('mousemove', moveTooltip);
        tile.addEventListener('mouseleave', hideTooltip);
        tile.addEventListener('click', () => {
          if (d.host.startsWith('Weitere ')) return;
          hideTooltip();
          state.selectedHost = state.selectedHost === d.host ? null : d.host;
          refreshAll(false);
        });

        canvas.appendChild(tile);
      });
      return;
    }

    // Übersichts-Modus: App-Gruppen mit proportionalen Host-Kacheln
    const hierarchyData = {
      name: 'root',
      children: data.apps.map(app => ({
        ...app,
        children: (app.children && app.children.length > 0)
          ? app.children
          : [{ host: app.appName, alias: null, bytesIn: app.bytesIn, bytesOut: app.bytesOut, totalBytes: app.totalBytes, isLocal: app.localBytes > 0 && app.externalBytes === 0, shareOfAppPercent: 100 }]
      }))
    };

    const root = d3.hierarchy(hierarchyData)
      .sum(d => (d.children ? 0 : (d.totalBytes || 0)))
      .sort((a, b) => b.value - a.value);

    d3.treemap()
      .tile(d3.treemapSquarify)
      .size([width, height])
      .paddingOuter(3)
      .paddingInner(3)
      .paddingTop(node => {
        if (node.depth !== 1) return 0;
        const w = node.x1 - node.x0;
        const h = node.y1 - node.y0;
        return (w >= 90 && h >= 54) ? 26 : 0;
      })
      .round(true)(root);

    (root.children || []).forEach(appNode => {
      const app = appNode.data;
      const aw = Math.max(0, appNode.x1 - appNode.x0);
      const ah = Math.max(0, appNode.y1 - appNode.y0);
      if (aw < 8 || ah < 8) return;

      const box = document.createElement('div');
      box.className = 'tm-app-box';
      box.style.left = `${appNode.x0}px`;
      box.style.top = `${appNode.y0}px`;
      box.style.width = `${aw}px`;
      box.style.height = `${ah}px`;
      box.style.background = tileBgColor(app.bytesIn, app.bytesOut, app.localBytes > 0 && app.externalBytes === 0, app.localBytes, app.totalBytes);

      const hasHeader = aw >= 90 && ah >= 54;
      if (hasHeader) {
        const hdr = document.createElement('div');
        hdr.className = 'tm-app-header';
        hdr.innerHTML = `
          <div class="tm-app-head-left">
            ${!app.isOther ? `<img src="${iconUrl(app.appName)}" alt="" loading="lazy" />` : ''}
            <span class="tm-ellipsis">${escapeHtml(app.appName)}</span>
          </div>
          <span class="tm-app-head-vol">${formatBytes(app.totalBytes)} (${numFmt1.format(app.sharePercent)}%)</span>
        `;
        box.appendChild(hdr);

        // Verschachtelte Host-Kacheln innerhalb dieses App-Containers
        (appNode.children || []).forEach(leaf => {
          const hData = leaf.data;
          const lw = Math.max(0, leaf.x1 - leaf.x0);
          const lh = Math.max(0, leaf.y1 - leaf.y0);
          if (lw < 4 || lh < 4) return;

          const tile = document.createElement('div');
          tile.className = 'tm-host-tile';
          tile.style.left = `${leaf.x0 - appNode.x0}px`;
          tile.style.top = `${leaf.y0 - appNode.y0}px`;
          tile.style.width = `${lw}px`;
          tile.style.height = `${lh}px`;
          tile.style.background = tileBgColor(hData.bytesIn, hData.bytesOut, hData.isLocal, hData.isLocal ? hData.totalBytes : 0, hData.totalBytes);

          const disp = hData.alias || hData.host;
          if (lw >= 56 && lh >= 24) {
            tile.innerHTML = `
              <div class="tm-host-name tm-ellipsis">${escapeHtml(disp)}</div>
              ${lh >= 38 ? `<div class="tm-host-sub tm-ellipsis">${formatBytes(hData.totalBytes)}</div>` : ''}
            `;
          }

          tile.addEventListener('mouseenter', ev => {
            ev.stopPropagation();
            const rawRow = hData.alias ? `<div class="tooltip-row"><span class="tooltip-key">Host</span><span>${escapeHtml(hData.host)}</span></div>` : '';
            showTooltip(ev, `
              <div class="tooltip-title">${escapeHtml(app.appName)} → ${escapeHtml(disp)}</div>
              ${rawRow}
              <div class="tooltip-row"><span class="tooltip-key">Netzwerk</span><strong class="${hData.isLocal ? 'stat-local' : ''}">${hData.isLocal ? 'Lokal (LAN)' : 'Extern (Internet)'}</strong></div>
              <div class="tooltip-row"><span class="tooltip-key"><span class="color-dot dot-down"></span>Download</span><strong>${formatBytes(hData.bytesIn)}</strong></div>
              <div class="tooltip-row"><span class="tooltip-key"><span class="color-dot dot-up"></span>Upload</span><strong>${formatBytes(hData.bytesOut)}</strong></div>
              <div class="tooltip-row tooltip-row-total"><span>Volumen</span><span>${formatBytes(hData.totalBytes)} (${numFmt1.format(hData.shareOfAppPercent || 0)} % von App)</span></div>
              ${!app.isOther ? `<div class="setting-hint" style="margin-top:5px;">Klick zoomt in ${escapeHtml(app.appName)} hinein →</div>` : ''}
            `);
          });
          tile.addEventListener('mousemove', moveTooltip);
          tile.addEventListener('mouseleave', hideTooltip);
          box.appendChild(tile);
        });
      } else if (aw >= 44 && ah >= 22) {
        box.innerHTML = `<div class="tm-host-tile" style="inset:0;border:none;background:transparent;"><div class="tm-host-name tm-ellipsis">${escapeHtml(app.appName)}</div></div>`;
      }

      box.addEventListener('mouseenter', ev => {
        showTooltip(ev, `
          <div class="tooltip-title">${escapeHtml(app.appName)} (${numFmt1.format(app.sharePercent)} %)</div>
          <div class="tooltip-row"><span class="tooltip-key"><span class="color-dot dot-down"></span>Download</span><strong>${formatBytes(app.bytesIn)}</strong></div>
          <div class="tooltip-row"><span class="tooltip-key"><span class="color-dot dot-up"></span>Upload</span><strong>${formatBytes(app.bytesOut)}</strong></div>
          <div class="tooltip-row tooltip-row-total"><span>Gesamt (${app.hostCount} Hosts)</span><span>${formatBytes(app.totalBytes)}</span></div>
          ${!app.isOther ? '<div class="setting-hint" style="margin-top:5px;">Klick zoomt in diese App hinein →</div>' : ''}
        `);
      });
      box.addEventListener('mousemove', moveTooltip);
      box.addEventListener('mouseleave', hideTooltip);
      box.addEventListener('click', () => {
        if (app.isOther) return;
        hideTooltip();
        state.treemapZoomApp = app.appName;
        renderTreemap();
      });

      canvas.appendChild(box);
    });
  }

  // =========================================================
  // Ansicht 4C: Logarithmischer Upload-/Download-Quadrant (Bubble-Plot)
  // Direkt gespeist aus state.summary.apps (0 zusätzliche Backend-Anfragen)
  // =========================================================
  function renderQuadrant() {
    const container = el.quadrantStage;
    if (!container) return;

    const apps = (state.summary && Array.isArray(state.summary.apps)) ? state.summary.apps.filter(a => a.totalBytes > 0) : [];
    if (apps.length === 0) {
      container.innerHTML = `<div class="empty-state"><strong>Keine Apps im Zeitraum</strong><span>Filter oder Zeitraum anpassen.</span></div>`;
      return;
    }

    const width = container.clientWidth;
    const height = container.clientHeight;
    if (width < 120 || height < 100) return;

    d3.select(container).selectAll('*').remove();

    const c = getThemeColors();
    const margin = { top: 24, right: 32, bottom: 42, left: 72 };
    const innerW = Math.max(100, width - margin.left - margin.right);
    const innerH = Math.max(80, height - margin.top - margin.bottom);

    const svg = d3.select(container).append('svg').attr('width', width).attr('height', height);
    const g = svg.append('g').attr('transform', `translate(${margin.left}, ${margin.top})`);

    // Werte auf >= 1 KB klemmen, damit log(0) niemals -Infinity oder NaN ergibt
    const floorB = 1024;
    const pts = apps.slice(0, 40).map(a => ({
      ...a,
      xVal: Math.max(floorB, a.bytesIn),
      yVal: Math.max(floorB, a.bytesOut),
      uploadSharePct: a.totalBytes > 0 ? Math.round((a.bytesOut / a.totalBytes) * 1000) / 10 : 0
    }));

    const minData = Math.min(d3.min(pts, d => d.xVal) || floorB, d3.min(pts, d => d.yVal) || floorB);
    const maxData = Math.max(d3.max(pts, d => d.xVal) || 1024 * 1024, d3.max(pts, d => d.yVal) || 1024 * 1024);

    // Einheitliche symmetrische Log-Domäne, damit die 1:1-Diagonale sauber von Ecke zu Ecke verläuft
    const domMin = Math.max(floorB, minData * 0.55);
    const domMax = Math.max(domMin * 10, maxData * 1.9);

    const xScale = d3.scaleLog().domain([domMin, domMax]).range([0, innerW]).nice();
    const yScale = d3.scaleLog().domain([domMin, domMax]).range([innerH, 0]).nice();

    const maxHosts = Math.max(2, d3.max(pts, d => d.hostCount) || 2);
    const rScale = d3.scaleSqrt().domain([1, maxHosts]).range([14, 29]);

    const formatLogTick = v => {
      const log10 = Math.log10(v);
      return Math.abs(log10 - Math.round(log10)) < 0.08 ? formatBytes(v) : '';
    };

    // Rasterlinien
    g.append('g').attr('class', 'timeline-grid').call(d3.axisLeft(yScale).ticks(5).tickSize(-innerW).tickFormat(''));
    g.append('g').attr('class', 'timeline-grid').attr('transform', `translate(0, ${innerH})`).call(d3.axisBottom(xScale).ticks(6).tickSize(-innerH).tickFormat(''));

    // Dezent getöntes oberes linkes Dreieck (Upload-dominanter Bereich: Y > X)
    const xDom = xScale.domain();
    const yDom = yScale.domain();
    const dMin = Math.max(xDom[0], yDom[0]);
    const dMax = Math.min(xDom[1], yDom[1]);

    g.append('polygon')
      .attr('points', `0,0 ${xScale(dMax)},${yScale(dMax)} ${xScale(dMin)},${yScale(dMin)} 0,${innerH}`)
      .attr('fill', c.up)
      .attr('fill-opacity', c.isDark ? 0.055 : 0.045);

    // 1:1-Diagonale (Upload == Download)
    g.append('line')
      .attr('class', 'quad-diag-line')
      .attr('x1', xScale(dMin))
      .attr('y1', yScale(dMin))
      .attr('x2', xScale(dMax))
      .attr('y2', yScale(dMax));

    // Dezente Quadranten-Wasserzeichen
    g.append('text').attr('class', 'quad-watermark').attr('x', 10).attr('y', 18).text('↑ Upload-dominant (Cloud-Sync, Backup, Senden)');
    g.append('text').attr('class', 'quad-watermark').attr('x', innerW - 10).attr('y', innerH - 10).attr('text-anchor', 'end').text('↓ Download-dominant (Streaming, Web, Downloads)');

    // Achsen
    g.append('g').attr('class', 'timeline-axis').call(d3.axisLeft(yScale).ticks(5, formatLogTick));
    g.append('g').attr('class', 'timeline-axis').attr('transform', `translate(0, ${innerH})`).call(d3.axisBottom(xScale).ticks(6, formatLogTick));

    // Achsenbeschriftungen
    g.append('text').attr('class', 'hm-axis-label').attr('x', innerW / 2).attr('y', innerH + 34).attr('text-anchor', 'middle').text('Download (Log-Skala) →');
    g.append('text').attr('class', 'hm-axis-label').attr('transform', 'rotate(-90)').attr('x', -innerH / 2).attr('y', -54).attr('text-anchor', 'middle').text('Upload (Log-Skala) →');

    // Kleinere Bubbles über größeren zeichnen, damit App-Icons anklickbar bleiben
    const orderedPts = [...pts].sort((a, b) => b.hostCount - a.hostCount);
    const placedLabels = [];

    const bubbles = g.selectAll('.quad-bubble')
      .data(orderedPts)
      .enter()
      .append('g')
      .attr('class', 'quad-bubble')
      .attr('transform', d => `translate(${xScale(d.xVal)}, ${yScale(d.yVal)})`);

    bubbles.append('circle')
      .attr('r', d => rScale(Math.max(1, d.hostCount)))
      .attr('fill', d => d.isLocalOnly ? c.localAccent : (d.bytesOut > d.bytesIn ? c.up : c.down))
      .attr('fill-opacity', d => state.selectedApp === d.appName ? 0.42 : 0.22)
      .attr('stroke', d => d.isLocalOnly ? c.localAccent : (d.bytesOut > d.bytesIn ? c.upStroke : c.downStroke))
      .attr('stroke-width', d => state.selectedApp === d.appName ? 2.6 : 1.7);

    bubbles.append('image')
      .attr('href', d => iconUrl(d.appName))
      .attr('x', -9)
      .attr('y', -9)
      .attr('width', 18)
      .attr('height', 18);

    // Kollisionsgeprüfte Beschriftungen für die größten Apps
    const topForLabels = new Set(pts.slice(0, 12).map(p => p.appName));
    bubbles.each(function (d) {
      if (!topForLabels.has(d.appName)) return;
      const cx = xScale(d.xVal);
      const cy = yScale(d.yVal);
      const r = rScale(Math.max(1, d.hostCount));
      const ly = cy + r + 12 <= innerH ? cy + r + 12 : cy - r - 6;
      const overlaps = placedLabels.some(p => Math.abs(p.x - cx) < 62 && Math.abs(p.y - ly) < 15);
      if (overlaps) return;
      placedLabels.push({ x: cx, y: ly });
      d3.select(this).append('text')
        .attr('class', 'quad-label')
        .attr('x', 0)
        .attr('y', ly - cy)
        .attr('text-anchor', 'middle')
        .text(truncateText(d.appName, 14));
    });

    bubbles
      .on('mouseenter', (event, d) => {
        const profile = d.bytesOut > d.bytesIn ? 'Upload-dominant ↑' : 'Download-dominant ↓';
        showTooltip(event, `
          <div class="tooltip-title">${escapeHtml(d.appName)}</div>
          <div class="tooltip-row"><span class="tooltip-key">Profil</span><strong>${profile} (${numFmt1.format(d.uploadSharePct)} % Up)</strong></div>
          <div class="tooltip-row"><span class="tooltip-key"><span class="color-dot dot-down"></span>Download</span><strong>${formatBytes(d.bytesIn)}</strong></div>
          <div class="tooltip-row"><span class="tooltip-key"><span class="color-dot dot-up"></span>Upload</span><strong>${formatBytes(d.bytesOut)}</strong></div>
          <div class="tooltip-row tooltip-row-total"><span>Gesamt (${d.hostCount} Hosts)</span><span>${formatBytes(d.totalBytes)}</span></div>
          <div class="tooltip-row"><span class="tooltip-key">Extern / Lokal</span><span>${formatBytes(d.externalBytes || 0)} · <span class="stat-local">${formatBytes(d.localBytes || 0)}</span></span></div>
          <div class="setting-hint" style="margin-top:5px;">Klick filtert global auf ${escapeHtml(d.appName)}</div>
        `);
      })
      .on('mousemove', moveTooltip)
      .on('mouseleave', hideTooltip)
      .on('click', (_, d) => {
        hideTooltip();
        state.selectedApp = state.selectedApp === d.appName ? null : d.appName;
        refreshAll(false);
      });
  }

  function truncateText(text, maxLen) {
    if (!text || text.length <= maxLen) return text || '';
    return text.slice(0, maxLen - 1) + '…';
  }

  // =========================================================
  // App-Inspektor-Modal (.exe-Pfad, Windows-Explorer, Erste/Letzte Sichtung)
  // =========================================================
  function openAppInspector(appName) {
    hideTooltip();
    const appObj = state.summary && state.summary.apps
      ? state.summary.apps.find(a => a.appName === appName)
      : null;
    if (!appObj) return;

    state.inspectedApp = appObj;
    state.modalOpen = true;

    el.inspectorIcon.src = iconUrl(appObj.appName);
    el.inspectorTitle.textContent = appObj.appName;
    el.inspectorNewBadge.classList.toggle('hidden', !appObj.isNew);
    el.inspectorSub.textContent = `${appObj.hostCount} ${state.groupDomains ? 'Domains' : 'Hosts'} · Gesamt ${formatBytes(appObj.totalBytes)}`;
    el.inspectorPath.textContent = appObj.appPath || 'Kein lokaler Dateipfad hinterlegt (System- oder Demo-Eintrag)';
    el.inspectorExplorerBtn.classList.toggle('hidden', !appObj.appPath);
    el.inspectorFirstSeen.textContent = formatDateTime(appObj.firstSeen);
    el.inspectorLastSeen.textContent = formatDateTime(appObj.lastSeen);
    el.inspectorDown.textContent = `↓ ${formatBytes(appObj.bytesIn)}`;
    el.inspectorUp.textContent = `↑ ${formatBytes(appObj.bytesOut)}`;
    el.inspectorExt.textContent = formatBytes(appObj.externalBytes || 0);
    el.inspectorLoc.textContent = formatBytes(appObj.localBytes || 0);

    el.inspectorModal.classList.remove('hidden');
  }

  function closeInspectorModal() {
    state.modalOpen = false;
    state.inspectedApp = null;
    el.inspectorModal.classList.add('hidden');
  }

  // =========================================================
  // Host-Inspektor-Modal (Erste/Letzte Sichtung, beteiligte Apps, DNS-IPs & Verlauf)
  // =========================================================
  function buildWideSparklinePaths(values, w, h) {
    const padTop = 3, padBot = 2;
    const innerH = h - padTop - padBot;
    if (!Array.isArray(values) || values.length < 2) {
      return { line: `M0,${h - padBot}L${w},${h - padBot}`, area: '' };
    }
    let maxVal = 0;
    for (let i = 0; i < values.length; i++) if (values[i] > maxVal) maxVal = values[i];
    if (maxVal <= 0) return { line: `M0,${h - padBot}L${w},${h - padBot}`, area: '' };

    const stepX = w / (values.length - 1);
    const pts = values.map((v, i) => [(i * stepX).toFixed(1), (padTop + innerH - (v / maxVal) * innerH).toFixed(1)]);
    let line = `M${pts[0][0]},${pts[0][1]}`;
    for (let i = 1; i < pts.length; i++) {
      const prev = pts[i - 1], cur = pts[i];
      const midX = ((+prev[0] + +cur[0]) / 2).toFixed(1);
      line += `C${midX},${prev[1]},${midX},${cur[1]},${cur[0]},${cur[1]}`;
    }
    return { line, area: `${line}L${w},${h - padBot}L0,${h - padBot}Z` };
  }

  async function openHostInspector(hostName) {
    hideTooltip();
    closeIdlePopover();
    if (!hostName || !el.hostInspectorModal) return;

    state.inspectedHost = { host: hostName, alias: '' };
    state.modalOpen = true;

    el.hostInspTitle.textContent = hostName;
    el.hostInspScopeBadge.classList.add('hidden');
    el.hostInspSub.textContent = 'Lade Host-Details…';
    el.hostInspFirst.textContent = '—';
    el.hostInspLast.textContent = '—';
    el.hostInspDown.textContent = '—';
    el.hostInspUp.textContent = '—';
    el.hostInspIps.innerHTML = `<span class="ignore-empty">Lade…</span>`;
    el.hostInspApps.innerHTML = `<span class="ignore-empty">Lade…</span>`;
    el.hostInspectorModal.classList.remove('hidden');

    try {
      const range = getActiveRange();
      const params = new URLSearchParams({
        host: hostName,
        from: String(Math.floor(range[0])),
        to: String(Math.floor(range[1]))
      });
      if (state.groupDomains) params.set('groupDomains', 'true');
      if (state.scope !== 'all') params.set('scope', state.scope);

      const res = await fetch(`/api/host-details?${params.toString()}`);
      if (!res.ok) return;
      const d = await res.json();
      state.inspectedHost = d;

      el.hostInspTitle.textContent = d.alias ? `${d.alias} (${d.host})` : d.host;
      el.hostInspScopeBadge.classList.toggle('hidden', !d.isLocal);
      const subCount = (d.subhosts && d.subhosts.length > 1) ? ` · ${d.subhosts.length} Subdomains` : '';
      el.hostInspSub.textContent = `Gesamt ${formatBytes(d.totalBytes)} · ${(d.apps || []).length} Apps${subCount}`;
      el.hostInspFirst.textContent = formatDateTime(d.firstSeen);
      el.hostInspLast.textContent = formatDateTime(d.lastSeen);
      el.hostInspDown.textContent = `↓ ${formatBytes(d.bytesIn)}`;
      el.hostInspUp.textContent = `↑ ${formatBytes(d.bytesOut)}`;

      const sp = buildWideSparklinePaths(d.sparkline, 260, 38);
      el.hostInspSparkArea.setAttribute('d', sp.area);
      el.hostInspSparkLine.setAttribute('d', sp.line);

      if (d.resolvedIps && d.resolvedIps.length > 0) {
        el.hostInspIps.innerHTML = d.resolvedIps.map(ip => `<span class="ip-chip">${escapeHtml(ip)}</span>`).join('');
      } else {
        el.hostInspIps.innerHTML = `<span class="ignore-empty">Keine IP-Zuordnung im DNS-Cache hinterlegt</span>`;
      }

      if (d.apps && d.apps.length > 0) {
        el.hostInspApps.innerHTML = d.apps.map(a => `
          <button type="button" class="host-insp-app-row" data-insp-filter-app="${escapeHtml(a.appName)}">
            <span class="host-insp-app-left">
              <img src="${iconUrl(a.appName)}" alt="" />
              <span class="host-insp-app-name">${escapeHtml(a.appName)}</span>
            </span>
            <span class="host-insp-app-val">${formatBytes(a.totalBytes)} (${numFmt1.format(a.sharePercent)} %)</span>
          </button>
        `).join('');
      } else {
        el.hostInspApps.innerHTML = `<span class="ignore-empty">Keine Apps im ausgewählten Zeitraum</span>`;
      }
    } catch (err) {
      console.error('Host details load failed:', err);
      el.hostInspSub.textContent = 'Host-Details konnten nicht geladen werden.';
    }
  }

  function closeHostInspectorModal() {
    state.modalOpen = false;
    state.inspectedHost = null;
    if (el.hostInspectorModal) el.hostInspectorModal.classList.add('hidden');
  }

  // =========================================================
  // Abwesenheits-Sitzungen-Popover („Was lief, als ich weg war?“)
  // =========================================================
  function formatDurationShort(sec) {
    if (!sec || sec < 60) return '< 1 Min.';
    const mins = Math.round(sec / 60);
    if (mins < 60) return `${mins} Min.`;
    const h = Math.floor(mins / 60);
    const rem = mins % 60;
    return rem > 0 ? `${h} Std. ${rem} Min.` : `${h} Std.`;
  }

  function closeIdlePopover() {
    state.idlePopoverOpen = false;
    if (el.idlePopover) el.idlePopover.classList.add('hidden');
    if (el.idleBtn) {
      el.idleBtn.classList.remove('active');
      el.idleBtn.setAttribute('aria-expanded', 'false');
    }
  }

  async function toggleIdlePopover() {
    hideTooltip();
    if (state.idlePopoverOpen) {
      closeIdlePopover();
      return;
    }
    state.idlePopoverOpen = true;
    el.idlePopover.classList.remove('hidden');
    el.idleBtn.classList.add('active');
    el.idleBtn.setAttribute('aria-expanded', 'true');
    el.idleSessionsList.innerHTML = `<div class="idle-empty">Lade erkannte Abwesenheiten…</div>`;

    try {
      const res = await fetch('/api/idle-sessions?limit=8');
      if (!res.ok) return;
      const data = await res.json();
      el.idlePopoverSub.textContent = `Schwelle: ab ${data.thresholdMinutes} Min. ohne Eingabe (änderbar in ⚙)`;

      const sessions = data.sessions || [];
      if (sessions.length === 0) {
        el.idleSessionsList.innerHTML = `<div class="idle-empty">Noch keine Abwesenheits-Zeiträume erkannt. Sobald du länger als ${data.thresholdMinutes} Min. nicht am PC bist, erscheint der Zeitraum hier automatisch.</div>`;
        return;
      }

      el.idleSessionsList.innerHTML = sessions.map(s => {
        const lbl = formatRangeLabel(s.startTs, s.endTs);
        const dur = formatDurationShort(s.durationSeconds);
        const topText = s.topApp ? `Top: ${escapeHtml(s.topApp)}` : 'Kein Traffic';
        const ongoingTag = s.isOngoing ? ' · Aktiv' : '';
        return `
          <button type="button" class="idle-session-btn" data-idle-from="${s.startTs}" data-idle-to="${s.endTs}" data-idle-label="${escapeHtml(lbl)}">
            <div class="idle-session-top">
              <span>${escapeHtml(lbl)}${ongoingTag}</span>
              <span class="idle-session-vol">${formatBytes(s.totalBytes)}</span>
            </div>
            <div class="idle-session-meta">
              <span>Dauer: ${dur}</span>
              <span>${topText}</span>
            </div>
          </button>
        `;
      }).join('');
    } catch (err) {
      console.error('Idle sessions fetch failed:', err);
      el.idleSessionsList.innerHTML = `<div class="idle-empty">Abwesenheitsdaten konnten nicht geladen werden.</div>`;
    }
  }

  // =========================================================
  // Host-Alias-Modal (benutzerdefinierte Geräte- und Hostnamen)
  // =========================================================
  function openAliasModal(host, currentAlias) {
    hideTooltip();
    state.aliasTargetHost = host;
    state.modalOpen = true;
    el.aliasModalHost.textContent = host;
    el.aliasInput.value = currentAlias || '';
    el.aliasRemoveBtn.classList.toggle('hidden', !currentAlias);
    el.aliasModal.classList.remove('hidden');
    requestAnimationFrame(() => {
      el.aliasInput.focus();
      el.aliasInput.select();
    });
  }

  function closeAliasModal() {
    state.modalOpen = false;
    state.aliasTargetHost = null;
    el.aliasModal.classList.add('hidden');
  }

  async function saveHostAlias(host, alias) {
    const res = await apiMutate('/api/aliases', 'POST', { host, alias });
    if (!res.ok) {
      showToast('Host-Alias konnte nicht gespeichert werden.');
      return false;
    }
    const data = await res.json();
    renderSettingsAliasesList(data.hostAliases || []);
    showToast(data.alias ? `Alias gespeichert: „${data.alias}“` : `Alias für „${host}“ entfernt.`);
    await refreshAll(false);
    return true;
  }

  async function removeHostAlias(host) {
    const qs = new URLSearchParams({ host }).toString();
    const res = await apiMutate(`/api/aliases?${qs}`, 'DELETE');
    if (!res.ok) {
      showToast('Host-Alias konnte nicht entfernt werden.');
      return false;
    }
    const data = await res.json();
    renderSettingsAliasesList(data.hostAliases || []);
    showToast(`Alias für „${host}“ entfernt.`);
    await refreshAll(false);
    return true;
  }

  function updateBudgetSettingsStatus(budget) {
    if (!budget || !budget.enabled) {
      el.budgetSettingsStatus.textContent = 'Kein Limit aktiv — lokaler Heimnetz-Traffic wird nie angerechnet.';
      return;
    }
    const periodLabel = budget.period === 'day' ? 'Heute' : 'Aktueller Monat';
    el.budgetSettingsStatus.textContent = `${periodLabel} (nur Extern): ${formatBytes(budget.usedExternalBytes)} von ${numFmt0.format(budget.limitGb)} GB (${numFmt1.format(budget.usedPercent)}%) — lokaler LAN-Traffic wird nicht gezählt.`;
  }

  function renderSettingsAliasesList(aliases) {
    if (!aliases || aliases.length === 0) {
      el.settingsAliasesList.innerHTML = `<span class="ignore-empty">Noch keine Host-Aliase gesetzt (Stift-Symbol ✎ an einem Host nutzen).</span>`;
      return;
    }
    el.settingsAliasesList.innerHTML = aliases.map(a => `
      <span class="filter-chip chip-host">
        <span class="chip-kind">${escapeHtml(a.alias)}:</span>
        <span>${escapeHtml(a.host)}</span>
        <button type="button" class="chip-remove" data-remove-alias="${escapeHtml(a.host)}" aria-label="Alias entfernen">×</button>
      </span>
    `).join('');
  }

  // =========================================================
  // Einstellungs-, Ignorierlisten- und Datenbank-Wartungs-Modal
  // =========================================================
  async function openSettingsModal() {
    hideTooltip();
    state.modalOpen = true;
    el.settingsModal.classList.remove('hidden');
    await loadSettingsIntoModal();
  }

  function closeSettingsModal() {
    state.modalOpen = false;
    el.settingsModal.classList.add('hidden');
  }

  async function loadSettingsIntoModal() {
    try {
      const res = await fetch('/api/settings');
      if (!res.ok) return;
      const data = await res.json();

      el.setAutostart.checked = Boolean(data.autostartEnabled);
      el.setMulticast.checked = Boolean(data.showMulticast);
      if (el.setReverseDns) el.setReverseDns.checked = data.enableReverseDns !== false;
      el.setNotifyNew.checked = Boolean(data.notifyNewApps);
      if (el.settingsVersionBadge && state.status && state.status.appVersion) {
        el.settingsVersionBadge.textContent = `v${state.status.appVersion}`;
      }
      if (el.setTrayFlyout) el.setTrayFlyout.checked = data.trayLeftClickFlyout !== false;
      if (el.setSpeedOverlay) el.setSpeedOverlay.checked = Boolean(data.showSpeedOverlay);
      if (el.setAppWindow) el.setAppWindow.checked = Boolean(data.openInAppWindow);
      if (el.setIdleMin) el.setIdleMin.value = String(data.idleMinutesThreshold || 10);
      if (el.setUploadAlertMb) el.setUploadAlertMb.value = String(data.uploadAlertMb || 0);

      if (data.budget) {
        state.budget = data.budget;
        state.lastBudgetSyncAt = Date.now();
        el.setBudgetGb.value = data.budget.limitGb > 0 ? String(data.budget.limitGb) : '0';
        el.setBudgetPeriod.value = data.budget.period === 'day' ? 'day' : 'month';
        el.setBudgetWarn.value = String(data.budget.warnPercent || 80);
        updateBudgetSettingsStatus(data.budget);
        renderBudgetPill();
      }

      renderSettingsAliasesList(data.hostAliases || []);
      renderIgnoreRulesList(data.ignoredApps || [], data.ignoredHosts || []);

      if (data.dbStats) {
        el.dbStatSize.textContent = formatBytes(data.dbStats.totalBytes);
        el.dbStatRows.textContent = numFmt0.format((data.dbStats.minuteRows || 0) + (data.dbStats.hourRows || 0));
        el.dbStatApps.textContent = numFmt0.format(data.dbStats.knownAppsCount || 0);
        el.dbStatDns.textContent = numFmt0.format(data.dbStats.cachedDnsCount || 0);
      }
    } catch (err) {
      console.error('Settings load failed:', err);
    }
  }

  function renderIgnoreRulesList(ignoredApps, ignoredHosts) {
    const items = [
      ...ignoredApps.map(p => ({ kind: 'app', pattern: p, cls: 'chip-app', label: 'App' })),
      ...ignoredHosts.map(p => ({ kind: 'host', pattern: p, cls: 'chip-host', label: 'Host' }))
    ];

    if (items.length === 0) {
      el.ignoreRulesList.innerHTML = `<span class="ignore-empty">Keine Einträge auf der Ignorierliste.</span>`;
      return;
    }

    el.ignoreRulesList.innerHTML = items.map(r => `
      <span class="filter-chip ${r.cls}">
        <span class="chip-kind">${r.label}:</span>
        <span>${escapeHtml(r.pattern)}</span>
        <button type="button" class="chip-remove" data-unignore-kind="${r.kind}" data-unignore-pattern="${escapeHtml(r.pattern)}" aria-label="Regel entfernen">×</button>
      </span>
    `).join('');
  }

  async function addIgnoreRule(kind, pattern, deleteExisting = false) {
    const res = await apiMutate('/api/ignore', 'POST', { kind, pattern, deleteExisting });
    if (!res.ok) {
      showToast('Ignorier-Regel konnte nicht gespeichert werden.');
      return false;
    }
    const data = await res.json();
    renderIgnoreRulesList(data.ignoredApps || [], data.ignoredHosts || []);
    if (deleteExisting) {
      if (kind === 'app' && state.selectedApp === pattern) state.selectedApp = null;
      if (kind === 'host' && state.selectedHost === pattern) state.selectedHost = null;
      await refreshAll(false);
    }
    showToast(`„${pattern}“ wird künftig ignoriert.`);
    return true;
  }

  // =========================================================
  // Bestätigungs-Modal zum Löschen von Traffic-Daten
  // =========================================================
  function openDeleteModal({ title, description, actions }) {
    hideTooltip();
    state.modalOpen = true;
    el.deleteModalTitle.textContent = title;
    el.deleteModalDesc.textContent = description;
    el.deleteModalActions.innerHTML = '';

    actions.forEach(act => {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = `modal-btn ${act.cls}`;
      btn.textContent = act.label;
      btn.addEventListener('click', async () => {
        closeDeleteModal();
        if (act.onClick) await act.onClick();
      });
      el.deleteModalActions.appendChild(btn);
    });

    const cancelBtn = document.createElement('button');
    cancelBtn.type = 'button';
    cancelBtn.className = 'modal-btn modal-btn-cancel';
    cancelBtn.textContent = 'Abbrechen';
    cancelBtn.addEventListener('click', closeDeleteModal);
    el.deleteModalActions.appendChild(cancelBtn);

    el.deleteModal.classList.remove('hidden');
  }

  function closeDeleteModal() {
    state.modalOpen = false;
    el.deleteModal.classList.add('hidden');
  }

  async function executeDelete(params, toastMsg, clearFilters = {}) {
    const qs = new URLSearchParams();
    for (const [k, v] of Object.entries(params)) {
      if (v !== undefined && v !== null) qs.set(k, String(v));
    }
    if (state.groupDomains && params.host) qs.set('groupDomains', 'true');

    try {
      const res = await apiMutate(`/api/traffic?${qs.toString()}`, 'DELETE');
      if (!res.ok) {
        showToast('Einträge konnten nicht gelöscht werden.');
        return;
      }
      if (clearFilters.app && state.selectedApp === clearFilters.app) state.selectedApp = null;
      if (clearFilters.host && state.selectedHost === clearFilters.host) state.selectedHost = null;
      if (clearFilters.all) {
        state.selectedApp = null;
        state.selectedHost = null;
        clearBrush(false);
      }
      state.liveBonusIn = 0;
      state.liveBonusOut = 0;
      showToast(toastMsg);
      await refreshAll(false);
    } catch (err) {
      console.error('Delete error:', err);
      showToast('Verbindungsfehler beim Löschen.');
    }
  }

  function promptDeleteApp(appName) {
    const range = getActiveRange();
    const actions = [
      {
        label: `Gesamte Historie von „${appName}“ löschen`,
        cls: 'modal-btn-danger',
        onClick: () => executeDelete({ app: appName }, `Alle Einträge für „${appName}“ wurden gelöscht.`, { app: appName })
      },
      {
        label: `Löschen & „${appName}“ künftig ignorieren`,
        cls: 'modal-btn-violet',
        onClick: () => addIgnoreRule('app', appName, true)
      }
    ];
    if (state.preset !== 'all' || state.brushRange || state.customRange) {
      actions.push({
        label: 'Nur im aktuellen Zeitraum löschen',
        cls: 'modal-btn-secondary',
        onClick: () => executeDelete({ app: appName, from: Math.floor(range[0]), to: Math.floor(range[1]) }, `Einträge für „${appName}“ im Zeitraum gelöscht.`)
      });
    }
    openDeleteModal({
      title: `App löschen: ${appName}`,
      description: 'Gespeicherte Traffic-Daten dieser Anwendung dauerhaft entfernen oder dauerhaft ignorieren.',
      actions
    });
  }

  function promptDeleteHost(hostName) {
    const range = getActiveRange();
    const actions = [];

    if (state.selectedApp) {
      const app = state.selectedApp;
      actions.push({
        label: `Nur Verbindung „${app} → ${hostName}“ löschen`,
        cls: 'modal-btn-secondary',
        onClick: () => executeDelete({ app, host: hostName }, `Einträge für ${app} → ${hostName} gelöscht.`, { host: hostName })
      });
    }

    actions.push({
      label: `${state.groupDomains ? 'Domain' : 'Host'} „${hostName}“ komplett löschen`,
      cls: 'modal-btn-danger',
      onClick: () => executeDelete({ host: hostName }, `Alle Einträge für „${hostName}“ wurden gelöscht.`, { host: hostName })
    });

    actions.push({
      label: `Löschen & „${hostName}“ künftig ignorieren`,
      cls: 'modal-btn-violet',
      onClick: () => addIgnoreRule('host', hostName, true)
    });

    if (state.preset !== 'all' || state.brushRange || state.customRange) {
      actions.push({
        label: 'Nur im aktuellen Zeitraum löschen',
        cls: 'modal-btn-secondary',
        onClick: () => executeDelete({ host: hostName, from: Math.floor(range[0]), to: Math.floor(range[1]) }, `Einträge für „${hostName}“ im Zeitraum gelöscht.`)
      });
    }

    openDeleteModal({
      title: `${state.groupDomains ? 'Domain' : 'Host'} löschen: ${hostName}`,
      description: 'Gespeicherte Traffic-Einträge dauerhaft entfernen oder auf die Ignorierliste setzen.',
      actions
    });
  }

  function promptDeleteGlobal() {
    const range = getActiveRange();
    const windowText = state.brushRange
      ? `Ausschnitt (${formatRangeLabel(range[0], range[1])})`
      : (state.customRange
        ? state.customRange.label
        : (PRESETS[state.preset] ? PRESETS[state.preset].label : 'Aktueller Zeitraum'));

    openDeleteModal({
      title: 'Traffic-Verlauf bereinigen',
      description: 'Wähle aus, ob der aktuell angezeigte Zeitraum oder die gesamte SQLite-Historie geleert werden soll.',
      actions: [
        {
          label: `Aktuellen Zeitraum löschen (${windowText})`,
          cls: 'modal-btn-secondary',
          onClick: () => executeDelete({ from: Math.floor(range[0]), to: Math.floor(range[1]) }, `Verlauf für „${windowText}“ gelöscht.`)
        },
        {
          label: 'Gesamte Datenbank unwiderruflich leeren',
          cls: 'modal-btn-danger',
          onClick: () => executeDelete({ all: 'true' }, 'Gesamte Traffic-Historie wurde geleert.', { all: true })
        }
      ]
    });
  }

  // =========================================================
  // Schwebender Diagramm-Tooltip und sekündlicher Live-SSE-Stream (/api/live)
  // =========================================================
  function showTooltip(event, html) {
    el.tooltip.innerHTML = html;
    el.tooltip.classList.remove('hidden');
    moveTooltip(event);
  }

  function moveTooltip(event) {
    const pad = 14;
    const tipRect = el.tooltip.getBoundingClientRect();
    let x = event.clientX + pad;
    let y = event.clientY + pad;
    if (x + tipRect.width > window.innerWidth - 10) x = event.clientX - tipRect.width - pad;
    if (y + tipRect.height > window.innerHeight - 10) y = event.clientY - tipRect.height - pad;
    el.tooltip.style.left = `${Math.max(8, x)}px`;
    el.tooltip.style.top = `${Math.max(8, y)}px`;
  }

  function hideTooltip() {
    el.tooltip.classList.add('hidden');
  }

  function connectLiveStream() {
    if (liveEventSource) liveEventSource.close();
    liveEventSource = new EventSource('/api/live');

    liveEventSource.onopen = () => {
      state.sseConnected = true;
      el.livePill.classList.remove('offline');
      syncPauseUi();
    };

    liveEventSource.onmessage = event => {
      try {
        const tick = JSON.parse(event.data);
        state.latestLiveTick = tick;

        if ((tick.bytesInPerSec || 0) + (tick.bytesOutPerSec || 0) > 0) {
          state.lastTrafficSeenAt = Date.now();
        }

        if (typeof tick.isPaused === 'boolean' && tick.isPaused !== state.isPaused) {
          state.isPaused = tick.isPaused;
          syncPauseUi();
        }

        if (!state.brushRange && !state.customRange && !state.isPaused) {
          const r = getFilteredLiveRate(tick);
          state.liveBonusIn += r.inSec;
          state.liveBonusOut += r.outSec;
          if (!state.selectedApp && !state.selectedHost) {
            state.liveBonusExt += (tick.externalInPerSec || 0) + (tick.externalOutPerSec || 0);
            state.liveBonusLoc += (tick.localInPerSec || 0) + (tick.localOutPerSec || 0);
          }
          renderGauge(false);
          if (state.budget && state.budget.enabled) renderBudgetPill();
        } else {
          updateLiveRateDisplay();
        }

        applyLiveRowBadges();
      } catch (err) {
        console.error('SSE parse error:', err);
      }
    };

    liveEventSource.onerror = () => {
      state.sseConnected = false;
      el.livePill.classList.add('offline');
      el.liveStatusText.textContent = 'Verbinde…';
    };
  }

  // =========================================================
  // Event-Verdrahtung und globale Tastaturkürzel
  // =========================================================
  function bindEvents() {
    const on = (node, evt, fn) => { if (node) node.addEventListener(evt, fn); };

    on(el.modeBannerClose, 'click', () => el.modeBanner.classList.add('hidden'));
    on(el.idleBtn, 'click', e => { e.stopPropagation(); toggleIdlePopover(); });
    on(el.idlePopoverClose, 'click', closeIdlePopover);
    on(el.idleSessionsList, 'click', e => {
      const btn = e.target.closest('button[data-idle-from]');
      if (!btn) return;
      const fromTs = parseInt(btn.dataset.idleFrom, 10);
      const toTs = parseInt(btn.dataset.idleTo, 10);
      const lbl = btn.dataset.idleLabel || formatRangeLabel(fromTs, toTs);
      closeIdlePopover();
      state.customRange = { from: fromTs, to: toTs, label: `Abwesenheit (${lbl})` };
      clearBrush(false);
      setView('list');
      refreshAll(false);
      showToast(`Abwesenheits-Zeitraum aktiv: ${lbl}`);
    });
    document.addEventListener('click', e => {
      if (state.idlePopoverOpen && el.idlePopover && !el.idlePopover.contains(e.target) && e.target !== el.idleBtn && !el.idleBtn.contains(e.target)) {
        closeIdlePopover();
      }
    });

    on(el.pauseBtn, 'click', togglePause);
    on(el.themeBtn, 'click', toggleTheme);
    on(el.settingsBtn, 'click', openSettingsModal);
    on(el.headerDeleteBtn, 'click', promptDeleteGlobal);

    on(el.csvExportBtn, 'click', () => {
      const qs = buildQueryParams(getActiveRange());
      window.location.href = `/api/export/csv?${qs}`;
      showToast('CSV-Export gestartet.');
    });

    on(el.groupDomainsBtn, 'click', toggleGroupDomains);
    on(el.sankeyGroupBtn, 'click', toggleGroupDomains);
    on(el.treemapGroupBtn, 'click', toggleGroupDomains);

    // Timeline-Modus-Umschalter im unteren Dock (Down/Up vs. Top-Apps gestapelt)
    on(el.timelineModeToggle, 'click', e => {
      const btn = e.target.closest('button[data-tl-mode]');
      if (!btn) return;
      const nextMode = btn.dataset.tlMode === 'apps' ? 'apps' : 'total';
      if (nextMode === state.timelineMode) return;
      state.timelineMode = nextMode;
      el.timelineModeToggle.querySelectorAll('button[data-tl-mode]').forEach(b => {
        b.classList.toggle('active', b.dataset.tlMode === nextMode);
      });
      fetchTimeline(getBaseRange());
    });

    // Anklickbare App-Legenden-Pills im gestapelten Top-Apps-Timeline-Modus
    el.dockLegendItems.addEventListener('click', e => {
      const btn = e.target.closest('button[data-legend-app]');
      if (!btn) return;
      const appName = btn.dataset.legendApp;
      state.selectedApp = state.selectedApp === appName ? null : appName;
      state.liveBonusIn = 0;
      state.liveBonusOut = 0;
      updateLiveRateDisplay();
      refreshAll(false);
    });

    // Analyse-Untertabs (Heatmap | Treemap | Quadrant) und Treemap-Steuerung
    el.analyticsSubtabs.addEventListener('click', e => {
      const btn = e.target.closest('button[data-analytics-tab]');
      if (!btn) return;
      const tab = btn.dataset.analyticsTab;
      if (tab === state.analyticsTab) return;
      setAnalyticsTab(tab);
      requestAnimationFrame(() => fetchActiveAnalyticsTab(getActiveRange()));
    });

    el.treemapBackBtn.addEventListener('click', () => {
      state.treemapZoomApp = null;
      renderTreemap();
    });

    el.treemapColorToggle.addEventListener('click', e => {
      const btn = e.target.closest('button[data-tm-color]');
      if (!btn) return;
      const next = btn.dataset.tmColor === 'scope' ? 'scope' : 'ratio';
      if (next === state.treemapColorMode) return;
      state.treemapColorMode = next;
      renderTreemap();
    });

    on(el.treemapStage, 'mouseenter', () => { state.isTreemapHovered = true; });
    on(el.treemapStage, 'mouseleave', () => { state.isTreemapHovered = false; });

    // Modale per Hintergrundklick / Button / Esc schließen + globale Tastatur-Shortcuts
    on(el.deleteModal, 'click', e => { if (e.target === el.deleteModal) closeDeleteModal(); });
    on(el.aliasModal, 'click', e => { if (e.target === el.aliasModal) closeAliasModal(); });
    on(el.aliasModalClose, 'click', closeAliasModal);
    on(el.aliasCancelBtn, 'click', closeAliasModal);
    on(el.inspectorModal, 'click', e => { if (e.target === el.inspectorModal) closeInspectorModal(); });
    on(el.inspectorClose, 'click', closeInspectorModal);
    on(el.hostInspectorModal, 'click', e => { if (e.target === el.hostInspectorModal) closeHostInspectorModal(); });
    on(el.hostInspClose, 'click', closeHostInspectorModal);
    on(el.settingsModal, 'click', e => { if (e.target === el.settingsModal) closeSettingsModal(); });
    on(el.settingsClose, 'click', closeSettingsModal);

    // Aktionen im Host-Inspektor-Modal
    on(el.hostInspApps, 'click', e => {
      const btn = e.target.closest('button[data-insp-filter-app]');
      if (!btn) return;
      const appName = btn.dataset.inspFilterApp;
      closeHostInspectorModal();
      state.selectedApp = state.selectedApp === appName ? null : appName;
      refreshAll(false);
    });
    on(el.hostInspAliasBtn, 'click', () => {
      if (!state.inspectedHost) return;
      const { host, alias } = state.inspectedHost;
      closeHostInspectorModal();
      openAliasModal(host, alias || '');
    });
    on(el.hostInspIgnoreBtn, 'click', async () => {
      if (!state.inspectedHost) return;
      const host = state.inspectedHost.host;
      closeHostInspectorModal();
      await addIgnoreRule('host', host, true);
    });
    on(el.hostInspDeleteBtn, 'click', () => {
      if (!state.inspectedHost) return;
      const host = state.inspectedHost.host;
      closeHostInspectorModal();
      promptDeleteHost(host);
    });

    document.addEventListener('keydown', e => {
      const tag = (e.target && e.target.tagName) ? e.target.tagName.toUpperCase() : '';
      const inInput = tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || (e.target && e.target.isContentEditable);

      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k') {
        e.preventDefault();
        if (!state.modalOpen && el.searchInput) {
          el.searchInput.focus();
          el.searchInput.select();
        }
        return;
      }

      if (e.key === 'Escape') {
        if (state.modalOpen) {
          closeDeleteModal();
          closeAliasModal();
          closeInspectorModal();
          closeHostInspectorModal();
          closeSettingsModal();
          return;
        }
        if (state.idlePopoverOpen) {
          closeIdlePopover();
          return;
        }
        if (inInput) {
          e.target.blur();
          return;
        }
        if (state.brushRange) {
          clearBrush(true);
          return;
        }
        if (state.selectedApp || state.selectedHost || state.customRange || state.search.trim()) {
          state.selectedApp = null;
          state.selectedHost = null;
          state.customRange = null;
          state.search = '';
          if (el.searchInput) el.searchInput.value = '';
          if (el.searchClear) el.searchClear.classList.add('hidden');
          syncPresetButtons();
          refreshAll(true);
        }
        return;
      }

      if (inInput || state.modalOpen || e.ctrlKey || e.altKey || e.metaKey) return;

      if (e.key === '/') {
        e.preventDefault();
        if (el.searchInput) { el.searchInput.focus(); el.searchInput.select(); }
      } else if (e.key === '1' || e.key === '2' || e.key === '3' || e.key === '4') {
        const map = { '1': 'list', '2': 'sankey', '3': 'chronicle', '4': 'analytics' };
        const nextView = map[e.key];
        if (nextView && nextView !== state.view) {
          setView(nextView);
          if (nextView === 'sankey') fetchSankey(getActiveRange());
          else if (nextView === 'chronicle') fetchChronicle();
          else if (nextView === 'analytics') {
            setAnalyticsTab(state.analyticsTab);
            requestAnimationFrame(() => fetchActiveAnalyticsTab(getActiveRange()));
          }
        }
      } else if (e.key === ' ') {
        e.preventDefault();
        togglePause();
      } else if (e.key.toLowerCase() === 'g') {
        toggleGroupDomains();
      }
    });

    // Formular und Entfernen im Host-Alias-Modal
    el.aliasForm.addEventListener('submit', async e => {
      e.preventDefault();
      if (!state.aliasTargetHost) return;
      const host = state.aliasTargetHost;
      const alias = el.aliasInput.value.trim();
      closeAliasModal();
      await saveHostAlias(host, alias);
    });

    el.aliasRemoveBtn.addEventListener('click', async () => {
      if (!state.aliasTargetHost) return;
      const host = state.aliasTargetHost;
      closeAliasModal();
      await removeHostAlias(host);
    });

    // Budget-Pille im Dock und Chronik-KPI-Verknüpfung zu den Einstellungen
    el.dockBudgetPill.addEventListener('click', openSettingsModal);
    el.kpiBudgetConfigBtn.addEventListener('click', openSettingsModal);

    // Datenbudget-Formular und Entfernen von Host-Aliasen in den Einstellungen
    el.budgetForm.addEventListener('submit', async e => {
      e.preventDefault();
      const rawGb = parseFloat(String(el.setBudgetGb.value || '0').replace(',', '.'));
      const budgetGb = Number.isFinite(rawGb) && rawGb > 0 ? rawGb : 0;
      const budgetPeriod = el.setBudgetPeriod.value === 'day' ? 'day' : 'month';
      const rawWarn = parseInt(el.setBudgetWarn.value || '80', 10);
      const budgetWarnPercent = Number.isFinite(rawWarn) ? Math.max(50, Math.min(99, rawWarn)) : 80;

      const res = await apiMutate('/api/settings', 'POST', { budgetGb, budgetPeriod, budgetWarnPercent });
      if (res.ok) {
        const data = await res.json();
        if (data.budget) {
          state.budget = data.budget;
          state.lastBudgetSyncAt = Date.now();
          updateBudgetSettingsStatus(data.budget);
          renderBudgetPill();
          if (state.view === 'chronicle') fetchChronicle();
        }
        showToast(budgetGb > 0
          ? `Internet-Datenbudget gespeichert: ${numFmt0.format(budgetGb)} GB (${budgetPeriod === 'day' ? 'täglich' : 'monatlich'}).`
          : 'Internet-Datenbudget deaktiviert.');
      }
    });

    el.settingsAliasesList.addEventListener('click', async e => {
      const btn = e.target.closest('button[data-remove-alias]');
      if (!btn) return;
      await removeHostAlias(btn.dataset.removeAlias);
    });

    // Chronik-Modus-Umschalter (30 Tage | 12 Monate | Prognose)
    el.chronicleModeToggle.addEventListener('click', e => {
      const btn = e.target.closest('button[data-chronicle-mode]');
      if (!btn) return;
      const nextMode = btn.dataset.chronicleMode;
      if (nextMode === state.chronicleMode) return;
      state.chronicleMode = nextMode;
      fetchChronicle();
    });

    // Buttons im App-Inspektor-Modal
    el.inspectorExplorerBtn.addEventListener('click', async () => {
      if (!state.inspectedApp) return;
      const res = await apiMutate('/api/explorer', 'POST', { appName: state.inspectedApp.appName });
      if (res.ok) {
        const data = await res.json();
        showToast(data.message || 'Explorer geöffnet.');
      }
    });

    el.inspectorIgnoreBtn.addEventListener('click', async () => {
      if (!state.inspectedApp) return;
      const name = state.inspectedApp.appName;
      closeInspectorModal();
      await addIgnoreRule('app', name, true);
    });

    el.inspectorDeleteBtn.addEventListener('click', () => {
      if (!state.inspectedApp) return;
      const name = state.inspectedApp.appName;
      closeInspectorModal();
      promptDeleteApp(name);
    });

    // Schalter und Aktionen im Einstellungs-Modal (inkl. Online-Backup & Restore)
    async function saveTogglePreference(toggleEl, payload, okMessage) {
      if (!toggleEl) return;
      const target = toggleEl.checked;
      toggleEl.disabled = true;
      try {
        const res = await apiMutate('/api/settings', 'POST', payload);
        if (res.ok) {
          showToast(okMessage);
        } else {
          toggleEl.checked = !target;
          showToast('Einstellung konnte nicht gespeichert werden.');
        }
      } catch {
        toggleEl.checked = !target;
        showToast('Verbindungsfehler beim Speichern der Einstellung.');
      } finally {
        toggleEl.disabled = false;
      }
    }

    el.setAutostart.addEventListener('change', async () => {
      const target = el.setAutostart.checked;
      el.setAutostart.disabled = true;
      try {
        const res = await apiMutate('/api/autostart', 'POST', { enabled: target });
        if (res.ok) {
          const data = await res.json();
          el.setAutostart.checked = Boolean(data.enabled);
          showToast(data.message || (data.enabled ? 'Autostart aktiviert.' : 'Autostart deaktiviert.'));
        } else {
          el.setAutostart.checked = !target;
          showToast('Autostart-Einstellung konnte nicht geändert werden.');
        }
      } catch {
        el.setAutostart.checked = !target;
        showToast('Verbindungsfehler bei der Autostart-Einstellung.');
      } finally {
        el.setAutostart.disabled = false;
      }
    });

    el.setMulticast.addEventListener('change', () => {
      const onVal = el.setMulticast.checked;
      saveTogglePreference(el.setMulticast, { showMulticast: onVal }, onVal ? 'Multicast / Link-Local wird erfasst.' : 'Multicast / Link-Local ausgeblendet.');
    });

    on(el.setReverseDns, 'change', () => {
      const onVal = el.setReverseDns.checked;
      saveTogglePreference(
        el.setReverseDns,
        { enableReverseDns: onVal },
        onVal
          ? 'Reverse-DNS-Auflösung (PTR) aktiviert.'
          : 'Reverse-DNS-Auflösung (PTR) deaktiviert (nur passiver DNS-Cache & ETW).'
      );
    });

    on(el.setNotifyNew, 'change', () => {
      const onVal = el.setNotifyNew.checked;
      saveTogglePreference(el.setNotifyNew, { notifyNewApps: onVal }, onVal ? 'Tray-Hinweis bei neuen Apps aktiviert.' : 'Tray-Hinweis bei neuen Apps deaktiviert.');
    });

    on(el.setTrayFlyout, 'change', () => {
      const onVal = el.setTrayFlyout.checked;
      saveTogglePreference(el.setTrayFlyout, { trayLeftClickFlyout: onVal }, onVal ? 'Tray-Linksklick zeigt jetzt das Mini-Flyout.' : 'Tray-Linksklick öffnet jetzt direkt das Dashboard.');
    });

    on(el.setSpeedOverlay, 'change', () => {
      const onVal = el.setSpeedOverlay.checked;
      saveTogglePreference(el.setSpeedOverlay, { showSpeedOverlay: onVal }, onVal ? 'Mini-Speed-Widget wird eingeblendet.' : 'Mini-Speed-Widget ausgeblendet.');
    });

    on(el.setAppWindow, 'change', () => {
      const onVal = el.setAppWindow.checked;
      saveTogglePreference(el.setAppWindow, { openInAppWindow: onVal }, onVal ? 'Dashboard öffnet künftig im eigenen App-Fenster.' : 'Dashboard öffnet künftig im Standard-Browser.');
    });

    on(el.openAppWindowBtn, 'click', async () => {
      const res = await apiMutate('/api/open-app-window', 'POST', {});
      if (res.ok) showToast('App-Fenster gestartet.');
    });

    on(el.guardForm, 'submit', async e => {
      e.preventDefault();
      const rawIdle = parseInt(el.setIdleMin.value || '10', 10);
      const idleMinutesThreshold = Number.isFinite(rawIdle) ? Math.max(2, Math.min(240, rawIdle)) : 10;
      const rawUp = parseInt(el.setUploadAlertMb.value || '0', 10);
      const uploadAlertMb = Number.isFinite(rawUp) ? Math.max(0, Math.min(100000, rawUp)) : 0;

      const res = await apiMutate('/api/settings', 'POST', { idleMinutesThreshold, uploadAlertMb });
      if (res.ok) {
        const alertMsg = uploadAlertMb > 0 ? `Upload-Warnung ab ${uploadAlertMb} MB / 5 Min.` : 'Upload-Warnung aus';
        showToast(`Wächter gespeichert: Abwesenheit ab ${idleMinutesThreshold} Min. · ${alertMsg}.`);
      }
    });

    el.ignoreAddForm.addEventListener('submit', async e => {
      e.preventDefault();
      const pattern = el.ignorePattern.value.trim();
      if (!pattern) return;
      const ok = await addIgnoreRule(el.ignoreKind.value, pattern, false);
      if (ok) el.ignorePattern.value = '';
    });

    el.ignoreRulesList.addEventListener('click', async e => {
      const btn = e.target.closest('button[data-unignore-kind]');
      if (!btn) return;
      const kind = btn.dataset.unignoreKind;
      const pattern = btn.dataset.unignorePattern;
      const qs = new URLSearchParams({ kind, pattern }).toString();
      const res = await apiMutate(`/api/ignore?${qs}`, 'DELETE');
      if (res.ok) {
        const data = await res.json();
        renderIgnoreRulesList(data.ignoredApps || [], data.ignoredHosts || []);
        showToast(`„${pattern}“ von der Ignorierliste entfernt.`);
      }
    });

    on(el.dbOptimizeBtn, 'click', async () => {
      el.dbOptimizeBtn.disabled = true;
      el.dbOptimizeBtn.textContent = 'Komprimiere…';
      try {
        const res = await apiMutate('/api/database/optimize', 'POST');
        if (res.ok) {
          const data = await res.json();
          showToast(`Datenbank optimiert: ${formatBytes(data.afterBytes)} (${formatBytes(data.savedBytes)} gespart).`);
          await loadSettingsIntoModal();
        }
      } finally {
        el.dbOptimizeBtn.disabled = false;
        el.dbOptimizeBtn.textContent = 'Komprimieren (VACUUM)';
      }
    });

    on(el.dbBackupBtn, 'click', () => {
      window.location.href = '/api/database/backup';
      showToast('SQLite-Backup-Download gestartet.');
    });

    on(el.dbRestoreBtn, 'click', () => {
      if (el.dbRestoreInput) {
        el.dbRestoreInput.value = '';
        el.dbRestoreInput.click();
      }
    });

    on(el.dbRestoreInput, 'change', async () => {
      const file = el.dbRestoreInput.files && el.dbRestoreInput.files[0];
      if (!file) return;
      if (file.size > 250 * 1024 * 1024) {
        showToast('Backup-Datei überschreitet das Limit von 250 MB.');
        el.dbRestoreInput.value = '';
        return;
      }
      if (!window.confirm(`Backup „${file.name}“ (${formatBytes(file.size)}) wirklich importieren?\n\nDie aktuelle Datenbank wird vorher automatisch als .pre_restore.bak gesichert.`)) {
        el.dbRestoreInput.value = '';
        return;
      }

      el.dbRestoreBtn.disabled = true;
      el.dbRestoreBtn.textContent = 'Importiere…';
      try {
        const res = await fetch('/api/database/restore', {
          method: 'POST',
          headers: {
            'X-TrafficTrace': '1',
            'Content-Type': 'application/octet-stream'
          },
          body: file
        });
        const data = await res.json().catch(() => ({ success: false, message: 'Unerwartete Serverantwort.' }));
        if (res.ok && data.success) {
          showToast(data.message || 'Backup erfolgreich wiederhergestellt.');
          await loadSettingsIntoModal();
          await fetchStatus();
          await refreshAll(true);
        } else {
          showToast(data.message || 'Backup konnte nicht importiert werden.');
        }
      } catch (err) {
        console.error('Backup restore failed:', err);
        showToast('Fehler beim Hochladen der Backup-Datei.');
      } finally {
        el.dbRestoreBtn.disabled = false;
        el.dbRestoreBtn.textContent = 'Backup importieren…';
        el.dbRestoreInput.value = '';
      }
    });

    // Netzwerk-Scope-Umschalter (Alle | Extern | Lokal) + Schnell-Pille im unteren Dock
    el.scopeBar.addEventListener('click', e => {
      const btn = e.target.closest('button[data-scope]');
      if (!btn) return;
      setScope(btn.dataset.scope);
    });

    el.scopeSplitPill.addEventListener('click', e => {
      const btn = e.target.closest('button[data-quick-scope]');
      if (!btn) return;
      const target = btn.dataset.quickScope;
      setScope(state.scope === target ? 'all' : target);
    });

    // Zeitraum-Schnellauswahl (5 Min bis Gesamt)
    el.presetBar.addEventListener('click', e => {
      const btn = e.target.closest('button[data-preset]');
      if (!btn) return;
      const preset = btn.dataset.preset;
      const hadCustom = state.customRange !== null;
      state.customRange = null;
      if (preset === state.preset && !state.brushRange && !hadCustom) { refreshAll(true); return; }
      state.preset = preset;
      clearBrush(false);
      syncPresetButtons();
      refreshAll(true);
    });

    // Sofortsuche über Apps, Hosts und Host-Aliase
    el.searchInput.addEventListener('input', () => {
      state.search = el.searchInput.value;
      el.searchClear.classList.toggle('hidden', state.search.length === 0);
      if (searchDebounceTimer) clearTimeout(searchDebounceTimer);
      searchDebounceTimer = setTimeout(() => refreshAll(false), 120);
    });

    el.searchClear.addEventListener('click', () => {
      el.searchInput.value = '';
      state.search = '';
      el.searchClear.classList.add('hidden');
      refreshAll(false);
      el.searchInput.focus();
    });

    // Ansicht-Umschalter (Listen | Fluss | Chronik | Analyse)
    el.viewSwitcher.addEventListener('click', e => {
      const btn = e.target.closest('button[data-view]');
      if (!btn) return;
      const view = btn.dataset.view;
      if (view === state.view) return;
      setView(view);
      if (view === 'sankey') {
        fetchSankey(getActiveRange());
      } else if (view === 'chronicle') {
        fetchChronicle();
      } else if (view === 'analytics') {
        setAnalyticsTab(state.analyticsTab);
        requestAnimationFrame(() => fetchActiveAnalyticsTab(getActiveRange()));
      }
    });

    // Klick-Aktionen in der App-Liste (Inspektor, Löschen, Cross-Filter)
    el.appsList.addEventListener('click', e => {
      const infoBtn = e.target.closest('.row-info-btn[data-inspect-app]');
      if (infoBtn) {
        e.stopPropagation();
        openAppInspector(infoBtn.dataset.inspectApp);
        return;
      }
      const delBtn = e.target.closest('.row-delete-btn[data-delete-app]');
      if (delBtn) {
        e.stopPropagation();
        promptDeleteApp(delBtn.dataset.deleteApp);
        return;
      }
      const row = e.target.closest('.traffic-row[data-app]');
      if (!row) return;
      const appName = row.dataset.app;
      state.selectedApp = state.selectedApp === appName ? null : appName;
      state.liveBonusIn = 0;
      state.liveBonusOut = 0;
      updateLiveRateDisplay();
      refreshAll(false);
    });

    // Klick-Aktionen in der Host-Liste (Subdomains, Inspektor, Alias, Löschen, Cross-Filter)
    on(el.hostsList, 'click', e => {
      const expBtn = e.target.closest('.subhost-expand-btn[data-expand-domain]');
      if (expBtn) {
        e.stopPropagation();
        const domain = expBtn.dataset.expandDomain;
        if (state.expandedDomains.has(domain)) state.expandedDomains.delete(domain);
        else state.expandedDomains.add(domain);
        renderLists();
        return;
      }
      const infoBtn = e.target.closest('.row-info-btn[data-inspect-host]');
      if (infoBtn) {
        e.stopPropagation();
        openHostInspector(infoBtn.dataset.inspectHost);
        return;
      }
      const aliasBtn = e.target.closest('.row-alias-btn[data-alias-host]');
      if (aliasBtn) {
        e.stopPropagation();
        openAliasModal(aliasBtn.dataset.aliasHost, aliasBtn.dataset.aliasCurrent || '');
        return;
      }
      const delBtn = e.target.closest('.row-delete-btn[data-delete-host]');
      if (delBtn) {
        e.stopPropagation();
        promptDeleteHost(delBtn.dataset.deleteHost);
        return;
      }
      const row = e.target.closest('.traffic-row[data-host]');
      if (!row) return;
      const hostName = row.dataset.host;
      state.selectedHost = state.selectedHost === hostName ? null : hostName;
      state.liveBonusIn = 0;
      state.liveBonusOut = 0;
      updateLiveRateDisplay();
      refreshAll(false);
    });

    // Aktive Filter-Chips zurücksetzen
    el.filterChips.addEventListener('click', e => {
      const btn = e.target.closest('button[data-remove]');
      if (!btn) return;
      const key = btn.dataset.remove;
      if (key === 'scope') { state.scope = 'all'; syncScopeButtons(); }
      if (key === 'app') state.selectedApp = null;
      if (key === 'host') state.selectedHost = null;
      if (key === 'search') { state.search = ''; el.searchInput.value = ''; el.searchClear.classList.add('hidden'); }
      if (key === 'customRange') { state.customRange = null; clearBrush(false); syncPresetButtons(); refreshAll(true); return; }
      if (key === 'brush') { clearBrush(true); return; }
      state.liveBonusIn = 0;
      state.liveBonusOut = 0;
      updateLiveRateDisplay();
      refreshAll(false);
    });

    el.clearAllFilters.addEventListener('click', () => {
      state.scope = 'all';
      syncScopeButtons();
      state.selectedApp = null;
      state.selectedHost = null;
      state.customRange = null;
      syncPresetButtons();
      state.search = '';
      el.searchInput.value = '';
      el.searchClear.classList.add('hidden');
      clearBrush(false);
      state.liveBonusIn = 0;
      state.liveBonusOut = 0;
      updateLiveRateDisplay();
      refreshAll(true);
    });

    el.brushResetBtn.addEventListener('click', () => clearBrush(true));

    // Responsives Neuzeichnen bei Fenstergrößenänderung
    let resizeRaf = null;
    const ro = new ResizeObserver(() => {
      if (resizeRaf) cancelAnimationFrame(resizeRaf);
      resizeRaf = requestAnimationFrame(() => {
        renderTimeline(true);
        if (state.view === 'sankey') renderSankey();
        if (state.view === 'chronicle') renderChronicle();
        if (state.view === 'analytics') renderActiveAnalyticsTab();
      });
    });
    ro.observe(el.timelineContainer);
    ro.observe(el.sankeyContainer);
    ro.observe(el.chronicleContainer);
    ro.observe(el.heatmapStage);
    ro.observe(el.treemapStage);
    ro.observe(el.quadrantStage);

    // Sofortige Live-Aktualisierung beim Zurückwechseln in diesen Browser-Tab
    document.addEventListener('visibilitychange', () => {
      if (!document.hidden) {
        state.lastTrafficSeenAt = Date.now();
        runLiveSync();
      }
    });

    // Flackerfreier 2-Sekunden-Live-Sync
    setInterval(runLiveSync, 2000);
  }

  // =========================================================
  // Initialisierung (Boot)
  // =========================================================
  async function init() {
    syncThemeIcons();
    syncGroupDomainsButtons();
    syncScopeButtons();
    initGaugeSvg();
    bindEvents();
    await fetchStatus();
    state.presetRange = computePresetRange(state.preset);
    await refreshAll(true);
    connectLiveStream();
  }

  init();
})();
