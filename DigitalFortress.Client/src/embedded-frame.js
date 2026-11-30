const invoke = window.__TAURI__.core.invoke;
const $ = id => document.getElementById(id);
const back = $('frame-back');
const close = $('frame-close');
const error = $('frame-error');

function report(cause) {
  error.textContent = `Could not control the embedded site: ${String(cause)}`;
  error.hidden = false;
}

/** @spec CLIENT-064 CLIENT-065 CLIENT-066 */
async function navigate(command) {
  back.disabled = close.disabled = true;
  error.hidden = true;
  try {
    await invoke(command);
  } catch (cause) {
    report(cause);
  } finally {
    back.disabled = close.disabled = false;
  }
}
back.addEventListener('click', () => navigate('embedded_site_back'));
close.addEventListener('click', () => navigate('close_embedded_site'));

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
    const info = await invoke('embedded_frame_info');
    $('site-name').textContent = info.siteName;
    const observer = new ResizeObserver(resize);
    observer.observe($('frame-header'));
    observer.observe(document.documentElement);
    await resize();
  } catch (cause) {
    report(cause);
  }
}
start();
