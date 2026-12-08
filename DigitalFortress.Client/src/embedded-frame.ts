import type { LoadState } from './types.ts';
import { renderTabStrip } from './open-tabs.ts';
import { requireNativeHost } from './native-host.ts';
import type { TabAction } from './native-host.ts';

const host = requireNativeHost();
const $ = <T extends HTMLElement = HTMLElement>(id: string) => document.getElementById(id) as T;
const back = $<HTMLButtonElement>('frame-back');
const home = $<HTMLButtonElement>('frame-home');
const refresh = $<HTMLButtonElement>('frame-refresh');
const close = $<HTMLButtonElement>('frame-close');
let lastTabs = '';
let tabBusy = false;

async function refreshTabs() {
  const snapshot = await host.getEmbeddedTabs();
  const serialized = JSON.stringify(snapshot);
  if (serialized !== lastTabs) {
    renderTabStrip($('frame-tabs'), snapshot, controlTab, home,
      open => host.setEmbeddedOverview(open), true);
    if (lastTabs) await resize();
    lastTabs = serialized;
  }
}

async function controlTab(command: TabAction, id?: string) {
  if (tabBusy) return false;
  tabBusy = true;
  error.hidden = true;
  try {
    await host.controlTab(command, id);
    await refreshTabs();
    return true;
  } catch (cause) {
    report(cause);
    return false;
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
async function navigate(button: HTMLButtonElement, action: 'back' | 'home' | 'refresh' | 'close') {
  button.disabled = true;
  error.hidden = true;
  try {
    if (action === 'back') await host.embeddedSiteBack();
    else if (action === 'home') {
      await host.embeddedSiteHome();
      await resize();
    } else if (action === 'refresh') await host.embeddedSiteRefresh();
    else await host.closeEmbeddedSite();
  } catch (cause) {
    report(cause);
  } finally {
    button.disabled = false;
  }
}
back.addEventListener('click', () => navigate(back, 'back'));
home.addEventListener('click', () => navigate(home, 'home'));
refresh.addEventListener('click', () => navigate(refresh, 'refresh'));
close.addEventListener('click', () => navigate(close, 'close'));

/** @spec CLIENT-063 CLIENT-066 */
async function resize() {
  try {
    await host.resizeEmbeddedSite($('frame-header').getBoundingClientRect().bottom);
  } catch (cause) {
    report(cause);
  }
}

async function start() {
  try {
    const unlisten = await host.listen('embedded-title', showTitle);
    window.addEventListener('beforeunload', unlisten, { once: true });
    const unlistenLoading = await host.listen('embedded-loading', showLoading);
    window.addEventListener('beforeunload', unlistenLoading, { once: true });
  } catch (cause) {
    report(cause);
  }
  try {
    const info = await host.embeddedFrameInfo();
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
      const info = await host.embeddedFrameInfo();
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
