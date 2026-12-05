const invoke = window.__TAURI__.core.invoke;
const $ = id => document.getElementById(id);
const back = $('frame-back');
const breadcrumbs = $('breadcrumbs');
const error = $('frame-error');
const loading = $('frame-loading');
const progress = $('frame-progress');

function report(cause) {
  error.textContent = `Could not control the embedded site: ${String(cause)}`;
  error.hidden = false;
}

/** @spec CLIENT-095 CLIENT-096 */
function showLoading(state) {
  loading.hidden = state.loaded;
  progress.hidden = !(state.loaded && state.loading);
}

/** @spec CLIENT-087 CLIENT-088 CLIENT-097 */
function showBreadcrumbs(segments) {
  if (segments.length === 0) segments = ['/'];
  const children = [];
  segments.forEach((segment, index) => {
    if (index > 0) {
      const separator = document.createElement('span');
      separator.textContent = '›';
      separator.setAttribute('aria-hidden', 'true');
      children.push(separator);
    }
    const item = document.createElement('li');
    item.textContent = segment;
    if (index === segments.length - 1) item.setAttribute('aria-current', 'location');
    children.push(item);
  });
  breadcrumbs.replaceChildren(...children);
}

/** @spec CLIENT-064 CLIENT-065 CLIENT-066 */
async function navigate(command) {
  back.disabled = true;
  error.hidden = true;
  try {
    await invoke(command);
  } catch (cause) {
    report(cause);
  } finally {
    back.disabled = false;
  }
}
back.addEventListener('click', () => navigate('embedded_site_back'));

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
    const unlisten = await window.__TAURI__.event.listen(
      'embedded-breadcrumbs',
      event => showBreadcrumbs(event.payload),
    );
    window.addEventListener('beforeunload', unlisten, { once: true });
    const unlistenLoading = await window.__TAURI__.event.listen(
      'embedded-loading',
      event => showLoading(event.payload),
    );
    window.addEventListener('beforeunload', unlistenLoading, { once: true });
  } catch (cause) {
    report(cause);
  }
  try {
    const info = await invoke('embedded_frame_info');
    $('site-name').textContent = info.siteName;
    showBreadcrumbs(info.breadcrumbs);
    showLoading(info);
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
      const info = await invoke('embedded_frame_info');
      showBreadcrumbs(info.breadcrumbs);
      showLoading(info);
    } catch (cause) {
      report(cause);
    } finally {
      refreshing = false;
    }
  }, 500);
  window.addEventListener('beforeunload', () => window.clearInterval(timer), { once: true });
}
start();
