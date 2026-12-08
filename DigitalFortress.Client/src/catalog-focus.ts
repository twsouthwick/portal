interface FocusIdentity {
  rootIndex: number;
  action: string;
  attribute: 'data-site-id' | 'data-category' | null;
  identity: string | null;
  index: number;
}

const ACTIONS = ['site-card', 'site-details-action', 'category-card', 'back-button'];
const FALLBACK_ACTIONS = ['back-button', 'category-card', 'site-card', 'site-details-action'];

function canFocus(element: HTMLElement): boolean {
  return !element.hidden && !('disabled' in element && element.disabled);
}

export function captureCatalogFocus(roots: HTMLElement[]): FocusIdentity | null {
  const active = document.activeElement;
  if (!active) return null;
  const rootIndex = roots.findIndex(root => root.contains(active));
  if (rootIndex < 0) return null;
  const className = typeof active.className === 'string' ? active.className : '';
  const action = ACTIONS.find(name => className.split(' ').includes(name));
  if (!action) return null;
  const attribute = action === 'site-card' || action === 'site-details-action'
    ? 'data-site-id'
    : action === 'category-card' ? 'data-category' : null;
  const identity = attribute ? active.getAttribute(attribute) : null;
  const candidates = Array.from(roots[rootIndex]!.querySelectorAll(`.${action}`));
  return { rootIndex, action, attribute, identity, index: candidates.indexOf(active) };
}

/** `back` is the catalog's Back action when it lives outside the roots (the header). */
export function restoreCatalogFocus(target: FocusIdentity, roots: HTMLElement[], back?: HTMLElement) {
  const root = roots[target.rootIndex];
  if (root && !root.hidden) {
    const candidates = Array.from(root.querySelectorAll<HTMLElement>(`.${target.action}`));
    const matching = target.identity === null
      ? candidates[target.index]
      : candidates.find(candidate => target.attribute !== null
        && candidate.getAttribute(target.attribute) === target.identity);
    if (matching && canFocus(matching)) {
      matching.focus();
      return;
    }
    const parent = [...(back ? [back] : []), ...root.querySelectorAll<HTMLElement>('.back-button')].find(canFocus);
    if (parent) {
      parent.focus();
      return;
    }
    const neighbor = candidates[Math.min(Math.max(target.index, 0), candidates.length - 1)];
    if (neighbor && canFocus(neighbor)) {
      neighbor.focus();
      return;
    }
  }
  if (back && canFocus(back)) {
    back.focus();
    return;
  }
  for (const action of FALLBACK_ACTIONS) {
    const candidate = roots.filter(root => !root.hidden)
      .flatMap(root => Array.from(root.querySelectorAll<HTMLElement>(`.${action}`)))
      .find(canFocus);
    if (candidate) {
      candidate.focus();
      return;
    }
  }
  roots.find(root => !root.hidden)?.focus();
}
