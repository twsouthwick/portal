import type { TabSnapshot } from './types.ts';

const tabOverviews = new WeakMap<HTMLElement, {
  open: boolean;
  change: (open: boolean, updateHistory?: boolean) => Promise<void>;
  transition: Promise<void> | null;
  render: () => void;
  reportError: (cause: unknown) => void;
}>();

/** @spec CLIENT-126 CLIENT-128 CLIENT-129 CLIENT-130 CLIENT-134 */
export function renderTabStrip(
  root: HTMLElement,
  snapshot: TabSnapshot,
  control: (command: string, id?: string) => Promise<boolean | void>,
  focusFallback?: HTMLElement,
  visibilityChanged?: (open: boolean) => Promise<void>,
  allowCatalog = false,
) {
  const active = document.activeElement;
  const focused = active && root.contains(active) ? active : null;
  const focusedId = focused?.getAttribute('data-tab-id');
  const focusedAction = focused?.getAttribute('data-tab-action');
  const previousIndex = focusedId
    ? Array.from(root.querySelectorAll('.open-tab')).findIndex(item => item.getAttribute('data-tab-id') === focusedId)
    : -1;
  let state = tabOverviews.get(root);
  if (!state) {
    state = { open: false, change: async () => {}, transition: null, render: () => {}, reportError: () => {} };
    tabOverviews.set(root, state);
    window.addEventListener('popstate', () => {
      const current = tabOverviews.get(root);
      if (current?.open) void current.change(false, false);
    });
  }
  const overview = state;
  const controls = new Map<string, HTMLButtonElement>();
  const trigger = document.createElement('button');
  trigger.type = 'button';
  trigger.className = 'open-tabs-trigger';
  const icon = document.createElement('span');
  icon.className = 'open-tabs-icon';
  icon.setAttribute('aria-hidden', 'true');
  for (let i = 0; i < 4; i++) icon.append(document.createElement('span'));
  trigger.append(icon);
  trigger.title = 'Open tabs';
  trigger.setAttribute('aria-label', `Open tabs (${snapshot.tabs.length})`);
  trigger.setAttribute('aria-haspopup', 'dialog');
  trigger.setAttribute('aria-expanded', String(overview.open));
  trigger.setAttribute('data-tab-action', 'overview');
  controls.set('overview:', trigger);
  const panel = document.createElement('section');
  panel.className = 'open-tab-overview';
  panel.setAttribute('role', 'dialog');
  panel.setAttribute('aria-modal', 'true');
  panel.setAttribute('aria-label', 'Open tabs');
  panel.hidden = !overview.open;
  const actionError = document.createElement('p');
  actionError.setAttribute('role', 'alert');
  actionError.hidden = true;
  async function runControl(command: string, id?: string) {
    actionError.hidden = true;
    try {
      if (await control(command, id) !== false) return true;
      actionError.textContent = 'Could not update website tabs. Please try again.';
    } catch (cause) {
      actionError.textContent = `Could not update website tabs: ${String(cause)}`;
    }
    actionError.hidden = false;
    return false;
  }
  const dismiss = document.createElement('button');
  dismiss.type = 'button';
  dismiss.textContent = 'Back';
  dismiss.setAttribute('aria-label', 'Back to browsing');
  dismiss.setAttribute('data-tab-action', 'dismiss');
  controls.set('dismiss:', dismiss);
  dismiss.addEventListener('click', () => overview.change(false));
  const list = document.createElement('div');
  list.className = 'open-tab-list';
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
    select.addEventListener('click', async () => {
      if (await runControl('select_embedded_tab', tab.id)) await overview.change(false);
    });
    const close = document.createElement('button');
    close.type = 'button';
    close.className = 'open-tab-close';
    close.textContent = '\u00d7';
    close.setAttribute('aria-label', `Close ${tab.siteName}`);
    close.setAttribute('data-tab-id', tab.id);
    close.setAttribute('data-tab-action', 'close');
    controls.set(`close:${tab.id}`, close);
    close.addEventListener('click', () => runControl('close_embedded_tab', tab.id));
    item.append(select, close);
    list.append(item);
  }
  const closeAll = document.createElement('button');
  closeAll.type = 'button';
  closeAll.textContent = 'Close all';
  closeAll.disabled = snapshot.tabs.length === 0 && !snapshot.warning && !snapshot.restorationPending && !snapshot.hiddenTabs && !snapshot.closePending;
  closeAll.setAttribute('data-tab-action', 'all');
  controls.set('all:', closeAll);
  closeAll.addEventListener('click', () => runControl('close_all_embedded_tabs'));
  panel.append(dismiss, list, closeAll);
  // @spec CLIENT-140: tabs that failed to close on private-mode exit keep Close all and retry available.
  if (snapshot.warning || snapshot.restorationPending || snapshot.hiddenTabs || snapshot.closePending) {
    const warning = document.createElement('p');
    warning.setAttribute('role', 'status');
    warning.textContent = snapshot.warning
      ?? (snapshot.restorationPending ? 'Some tabs could not be restored.' : 'Some tabs could not be closed.');
    const retry = document.createElement('button');
    retry.type = 'button';
    const [label, command] = snapshot.restorationPending && !snapshot.closePending
      ? ['Retry restoring tabs', 'restore_embedded_tabs']
      : snapshot.hiddenTabs || snapshot.closePending
        ? ['Retry closing tabs', 'close_all_embedded_tabs']
        : ['Retry saving tabs', 'save_embedded_tabs'];
    retry.textContent = label;
    retry.setAttribute('data-tab-action', 'retry');
    controls.set('retry:', retry);
    retry.addEventListener('click', () => runControl(command));
    panel.append(warning, retry);
    trigger.setAttribute('aria-label', `Open tabs (${snapshot.tabs.length}), attention needed`);
  }
  panel.append(actionError);
  if (allowCatalog) {
    const catalog = document.createElement('button');
    catalog.type = 'button';
    catalog.textContent = 'Catalog';
    catalog.setAttribute('data-tab-action', 'catalog');
    controls.set('catalog:', catalog);
    catalog.addEventListener('click', async () => {
      if (await runControl('embedded_site_catalog')) await overview.change(false);
    });
    panel.append(catalog);
  }
  const error = document.createElement('p');
  error.setAttribute('role', 'alert');
  error.hidden = true;
  overview.change = async (open, updateHistory = true) => {
    while (overview.transition) await overview.transition;
    if (overview.open === open) return;
    const transition = (async () => {
      try {
        await visibilityChanged?.(open);
        if (open && root.hidden) {
          await visibilityChanged?.(false);
          return;
        }
        overview.open = open;
        if (updateHistory && window.history) {
          if (open) window.history.pushState({ ...window.history.state, tabOverview: root.id }, '');
          else if (window.history.state?.tabOverview === root.id) window.history.back();
        }
        overview.render();
      } catch (cause) {
        overview.reportError(cause);
      }
    })();
    overview.transition = transition;
    try {
      await transition;
    } finally {
      overview.transition = null;
    }
  };
  trigger.addEventListener('click', () => overview.change(true));
  panel.addEventListener('keydown', event => {
    if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      void overview.change(false);
    } else if (event.key === 'Tab') {
      const buttons = Array.from(controls.values()).filter(button => button !== trigger && !button.disabled);
      const first = buttons[0];
      const last = buttons.at(-1);
      if (event.shiftKey && document.activeElement === first) {
        event.preventDefault();
        last?.focus();
      } else if (!event.shiftKey && document.activeElement === last) {
        event.preventDefault();
        first?.focus();
      }
    }
  });
  root.hidden = snapshot.tabs.length === 0 && !snapshot.warning && !snapshot.restorationPending && !snapshot.hiddenTabs && !snapshot.closePending;
  root.replaceChildren(trigger, panel, error);
  overview.render = () => {
    panel.hidden = !overview.open;
    trigger.setAttribute('aria-expanded', String(overview.open));
    if (overview.open) (controls.get(`select:${snapshot.selectedId}`) ?? dismiss).focus();
    else (root.hidden ? focusFallback : trigger)?.focus();
  };
  overview.reportError = cause => {
    root.hidden = false;
    const feedback = overview.open ? actionError : error;
    feedback.textContent = `Could not display website tabs: ${String(cause)}`;
    feedback.hidden = false;
  };
  if (root.hidden && overview.open) void overview.change(false);
  if (focused && !root.hidden) {
    let target = controls.get(`${focusedAction}:${focusedId ?? ''}`);
    if (!target || target.disabled) {
      const neighbor = focusedId
        ? snapshot.tabs[Math.min(Math.max(previousIndex, 0), snapshot.tabs.length - 1)]
        : snapshot.tabs.find(tab => tab.id === snapshot.selectedId) ?? snapshot.tabs[0];
      target = neighbor ? controls.get(`${focusedAction === 'close' ? 'close' : 'select'}:${neighbor.id}`) : trigger;
    }
    (target ?? focusFallback)?.focus();
  } else if (focused) focusFallback?.focus();
}
