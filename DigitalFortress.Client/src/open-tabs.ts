import type { TabSnapshot } from './types.ts';

/** @spec CLIENT-126 CLIENT-128 CLIENT-129 CLIENT-130 */
export function renderTabStrip(
  root: HTMLElement,
  snapshot: TabSnapshot,
  control: (command: string, id?: string) => Promise<void>,
  focusFallback?: HTMLElement,
) {
  const active = document.activeElement;
  const focused = active && root.contains(active) ? active : null;
  const focusedId = focused?.getAttribute('data-tab-id');
  const focusedAction = focused?.getAttribute('data-tab-action');
  const previousIndex = focusedId
    ? Array.from(root.querySelectorAll('.open-tab')).findIndex(item => item.getAttribute('data-tab-id') === focusedId)
    : -1;
  const controls = new Map<string, HTMLButtonElement>();
  root.hidden = snapshot.tabs.length === 0 && !snapshot.warning && !snapshot.restorationPending;
  const strip = document.createElement('div');
  strip.className = 'open-tab-strip';
  strip.setAttribute('aria-label', 'Open websites');
  for (const tab of snapshot.tabs) {
    const item = document.createElement('div');
    item.className = 'open-tab';
    item.setAttribute('data-tab-id', tab.id);
    const select = document.createElement('button');
    select.type = 'button';
    select.textContent = tab.siteName;
    select.setAttribute('aria-pressed', String(tab.id === snapshot.selectedId));
    select.setAttribute('data-tab-id', tab.id);
    select.setAttribute('data-tab-action', 'select');
    controls.set(`select:${tab.id}`, select);
    select.addEventListener('click', () => control('select_embedded_tab', tab.id));
    const close = document.createElement('button');
    close.type = 'button';
    close.className = 'open-tab-close';
    close.textContent = '\u00d7';
    close.setAttribute('aria-label', `Close ${tab.siteName}`);
    close.setAttribute('data-tab-id', tab.id);
    close.setAttribute('data-tab-action', 'close');
    controls.set(`close:${tab.id}`, close);
    close.addEventListener('click', () => control('close_embedded_tab', tab.id));
    item.append(select, close);
    strip.append(item);
  }
  const closeAll = document.createElement('button');
  closeAll.type = 'button';
  closeAll.textContent = 'Close all';
  closeAll.disabled = snapshot.tabs.length === 0 && !snapshot.warning && !snapshot.restorationPending;
  closeAll.setAttribute('data-tab-action', 'all');
  controls.set('all:', closeAll);
  closeAll.addEventListener('click', () => control('close_all_embedded_tabs'));
  const children: HTMLElement[] = [strip, closeAll];
  if (snapshot.warning || snapshot.restorationPending) {
    const warning = document.createElement('p');
    warning.setAttribute('role', 'status');
    warning.textContent = snapshot.warning ?? 'Some tabs could not be restored.';
    const retry = document.createElement('button');
    retry.type = 'button';
    retry.textContent = snapshot.restorationPending ? 'Retry restoring tabs' : 'Retry saving tabs';
    retry.setAttribute('data-tab-action', 'retry');
    controls.set('retry:', retry);
    retry.addEventListener('click', () => control(snapshot.restorationPending ? 'restore_embedded_tabs' : 'save_embedded_tabs'));
    children.push(warning, retry);
  }
  root.replaceChildren(...children);
  if (focused) {
    let target = controls.get(`${focusedAction}:${focusedId ?? ''}`);
    if (!target || target.disabled) {
      const neighbor = focusedId
        ? snapshot.tabs[Math.min(Math.max(previousIndex, 0), snapshot.tabs.length - 1)]
        : snapshot.tabs.find(tab => tab.id === snapshot.selectedId) ?? snapshot.tabs[0];
      target = neighbor
        ? controls.get(`${focusedAction === 'close' ? 'close' : 'select'}:${neighbor.id}`)
        : controls.get('retry:');
    }
    (root.hidden ? focusFallback : target ?? focusFallback)?.focus();
  }
}
