import type { FrameInfo, LoadState, TabSnapshot } from './types.ts';
import { renderTabStrip } from './open-tabs.ts';

const tauri = window.__TAURI__!;
const invoke = tauri.core.invoke;
const $ = <T extends HTMLElement = HTMLElement>(id: string) => document.getElementById(id) as T;
const back = $<HTMLButtonElement>('frame-back');
const home = $<HTMLButtonElement>('frame-home');
const refresh = $<HTMLButtonElement>('frame-refresh');
const close = $<HTMLButtonElement>('frame-close');
const catalog = $<HTMLButtonElement>('frame-catalog');
let lastTabs = '';
let tabBusy = false;

async function refreshTabs() {
  const snapshot = await invoke<TabSnapshot>('get_embedded_tabs');
  const serialized = JSON.stringify(snapshot);
  if (serialized !== lastTabs) {
    renderTabStrip($('frame-tabs'), snapshot, controlTab, $('frame-catalog'));
    if (lastTabs) await resize();
    lastTabs = serialized;
  }
}

async function controlTab(command: string, id?: string) {
  if (tabBusy) return;
  tabBusy = true;
  error.hidden = true;
  try {
    await invoke(command, id ? { siteId: id } : undefined);
    await refreshTabs();
  } catch (cause) {
    report(cause);
  } finally {
    tabBusy = false;
  }
}
const divider = $('frame-divider');
const pageTitle = $('page-title');
const error = $('frame-error');
const loading = $('frame-loading');
const progress = $('frame-progress');

function report(cause: unknown) {
  error.textContent = `Could not control the embedded site: ${String(cause)}`;
  error.hidden = false;
}

/** @spec CLIENT-095 CLIENT-096 */
function showLoading(state: LoadState) {
  loading.hidden = state.loaded;
  progress.hidden = !(state.loaded && state.loading);
}

/** @spec CLIENT-087 CLIENT-088 CLIENT-097 */
function showTitle(title: string | null | undefined) {
  const shown = typeof title === 'string' && title.length > 0;
  pageTitle.textContent = shown ? title : '';
  pageTitle.hidden = !shown;
  divider.hidden = !shown;
}

/** @spec CLIENT-064 CLIENT-065 CLIENT-066 CLIENT-122 CLIENT-123 */
async function navigate(button: HTMLButtonElement, command: string) {
  button.disabled = true;
  error.hidden = true;
  try {
    await invoke(command);
    if (command === 'embedded_site_home') await resize();
  } catch (cause) {
    report(cause);
  } finally {
    button.disabled = false;
  }
}
back.addEventListener('click', () => navigate(back, 'embedded_site_back'));
home.addEventListener('click', () => navigate(home, 'embedded_site_home'));
refresh.addEventListener('click', () => navigate(refresh, 'embedded_site_refresh'));
close.addEventListener('click', () => navigate(close, 'close_embedded_site'));
catalog.addEventListener('click', () => navigate(catalog, 'embedded_site_catalog'));

/** @spec CLIENT-063 CLIENT-066 */
async function resize() {
  try {
    await invoke('resize_embedded_site', { top: $('frame-header').getBoundingClientRect().bottom });
  } catch (cause) {
    report(cause);
  }
}

async function start() {
  try {
    const unlisten = await tauri.event.listen<string | null>(
      'embedded-title',
      event => showTitle(event.payload),
    );
    window.addEventListener('beforeunload', unlisten, { once: true });
    const unlistenLoading = await tauri.event.listen<LoadState>(
      'embedded-loading',
      event => showLoading(event.payload),
    );
    window.addEventListener('beforeunload', unlistenLoading, { once: true });
  } catch (cause) {
    report(cause);
  }
  try {
    const info = await invoke<FrameInfo>('embedded_frame_info');
    $('site-name').textContent = info.siteName;
    showTitle(info.pageTitle);
    showLoading(info);
    await refreshTabs();
  } catch (cause) {
    report(cause);
  }
  try {
    const observer = new ResizeObserver(resize);
    observer.observe($('frame-header'));
    observer.observe(document.documentElement);
    await resize();
  } catch (cause) {
    report(cause);
  }

  // @spec CLIENT-087 CLIENT-095 CLIENT-096
  let refreshing = false;
  const timer = window.setInterval(async () => {
    if (refreshing) return;
    refreshing = true;
    try {
      const info = await invoke<FrameInfo>('embedded_frame_info');
      $('site-name').textContent = info.siteName;
      showTitle(info.pageTitle);
      showLoading(info);
      await refreshTabs();
    } catch (cause) {
      report(cause);
    } finally {
      refreshing = false;
    }
  }, 500);
  window.addEventListener('beforeunload', () => window.clearInterval(timer), { once: true });
}
start();
