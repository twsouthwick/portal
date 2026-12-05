// Pure helpers for the site list; rendering lives in digital-fortress.js.

const OTHER = 'Other';

/** Presentation only: never write these entries to the managed manifest cache. @spec CLIENT-106 CLIENT-112 */
export function composeSites(managed, personal) {
  return [
    ...(managed ?? []).map(site => ({ ...site, id: `managed:${site.id}`, source: 'managed' })),
    ...Object.entries(personal ?? {}).map(([id, fields]) => ({
      ...fields, id: `personal:${id}`, personalId: id, source: 'personal',
      isAvailable: true, apps: [], usageInstructions: '', isPrivate: false, isInternal: false,
    })),
  ];
}

/** @spec CLIENT-041 */
/**
 * Converts the comma-separated category field for saving. An unchanged field keeps the saved
 * categories exactly, so names that contain commas are not split.
 * @spec CLIENT-110
 */
export function categoriesForSave(text, saved = []) {
  if (text === saved.join(', ')) return [...saved];
  return text.split(',').map(value => value.trim()).filter(Boolean);
}

export function groupSites(sites) {
  const groups = new Map();
  const add = (category, site) => {
    if (!groups.has(category)) groups.set(category, []);
    groups.get(category).push(site);
  };
  const other = [];
  for (const site of sites) {
    const categories = site.categories?.length ? site.categories : null;
    if (categories) categories.forEach(category => add(category, site));
    else other.push(site);
  }
  other.forEach(site => add(OTHER, site));
  return [...groups].map(([category, sites]) => ({ category, sites }));
}

const TONES = 6;

/** Category color slot ("1"–"6") by display order; style.css defines each tone. @spec CLIENT-056 */
export function categoryTone(index) {
  return String((index % TONES) + 1);
}

const FLAT_SITE_LIMIT = 8;

/** Whether category browsing is the effective layout for the visible sites. @spec CLIENT-093 */
export function usesCategories(sites, preference) {
  if (preference === 'categories') return true;
  if (preference === 'all') return false;
  return new Set(sites.map(site => site.id)).size > FLAT_SITE_LIMIT;
}

/** Each site once, alphabetically, with its first category's tone. @spec CLIENT-093 */
export function allSites(sites) {
  const tones = new Map(groupSites(sites).map(({ category }, index) => [category, categoryTone(index)]));
  const first = new Map();
  for (const site of sites) if (!first.has(site.id)) first.set(site.id, site);
  return [...first.values()]
    .sort((a, b) => String(a.name ?? '').localeCompare(String(b.name ?? ''), undefined, { sensitivity: 'base' })
      || String(a.id).localeCompare(String(b.id)))
    .map(site => ({ site, tone: tones.get(site.categories?.length ? site.categories[0] : OTHER) }));
}

/** @spec CLIENT-042 */
export function iconClass(icon) {
  const token = String(icon ?? '').split(/\s+/).find(part => part.startsWith('bi-'));
  return /^bi-[a-z0-9-]+$/.test(token ?? '') ? `bi ${token}` : 'bi bi-globe';
}

/** @spec CLIENT-042 CLIENT-076 */
export function badges(site) {
  return [site.source === 'personal' && 'Personal', site.isAvailable === false && 'Offline', site.isPrivate && 'Private', site.isInternal && 'Internal'].filter(Boolean);
}

function scheme(url) {
  const match = /^([a-z][a-z0-9+.-]*):/i.exec(String(url ?? '').trim());
  return match ? match[1].toLowerCase() : null;
}

/** @spec CLIENT-043 CLIENT-044 */
export function isWebUrl(url) {
  const value = scheme(url);
  return (value === 'http' || value === 'https') && /^https?:\/\/[^/]/i.test(String(url).trim());
}

/** @spec CLIENT-050 */
export function isHttpsUrl(url) {
  const value = String(url ?? '').trim();
  if (!/^https:\/\//i.test(value)) return false;
  try {
    const parsed = new URL(value);
    return parsed.protocol === 'https:' && parsed.hostname !== ''
      && parsed.username === '' && parsed.password === '';
  } catch {
    return false;
  }
}

const PLATFORM_STORES = {
  linux: ['linux'],
  windows: ['windows', 'microsoft'],
  android: ['google'],
};
const BLOCKED_LAUNCH_SCHEMES = ['javascript', 'data', 'file', 'vbscript'];

/** @spec CLIENT-045 */
export function appsFor(apps, platform) {
  const stores = PLATFORM_STORES[platform] ?? [];
  return (apps ?? [])
    .filter(app => stores.includes(String(app.store ?? '').toLowerCase()))
    .map(app => {
      const launchScheme = scheme(app.scheme);
      return {
        name: app.name,
        store: app.store,
        scheme: app.scheme,
        storeId: app.storeId,
        launch: launchScheme && !BLOCKED_LAUNCH_SCHEMES.includes(launchScheme) ? app.scheme : null,
        storeUrl: isHttpsUrl(app.storeId) ? app.storeId : null,
      };
    });
}

function ago(refreshedAt, now) {
  const seconds = Math.max(0, now - refreshedAt);
  const units = [['day', 86400], ['hour', 3600], ['minute', 60]];
  for (const [unit, size] of units) {
    const count = Math.floor(seconds / size);
    if (count >= 1) return `updated ${count} ${unit}${count === 1 ? '' : 's'} ago`;
  }
  return 'updated just now';
}

function baseStatus(view, now) {
  const when = view.refreshedAt ? ` · ${ago(view.refreshedAt, now)}` : '';
  switch (view.status) {
    case 'refreshing': return { state: 'refreshing', text: 'Refreshing…' };
    case 'upToDate': return { state: 'ok', text: `Up to date${when}` };
    case 'offline': return { state: 'warn', text: `Offline${when}` };
    case 'failed': return { state: 'warn', text: `Couldn't refresh${when}` };
    case 'unavailable': return { state: 'error', text: 'Server unavailable' };
    case 'signInRequired': return { state: 'error', text: 'Sign-in required' };
    default: return { state: 'idle', text: '' };
  }
}

/** @spec CLIENT-040 CLIENT-080 CLIENT-082 */
export function statusLine(view, now = Math.floor(Date.now() / 1000), connection = null) {
  const line = baseStatus(view, now);
  if (connection === 'reconnecting' && line.text && view.status !== 'refreshing') {
    return { state: line.state === 'ok' ? 'warn' : line.state, text: `${line.text} · Reconnecting…` };
  }
  return line;
}

const STALE_TEXT = {
  signInRequired: 'Your sign-in expired.',
  offline: "Can't reach your Digital Fortress.",
  failed: "Couldn't refresh your Digital Fortress.",
};

/** @spec CLIENT-101 CLIENT-102 CLIENT-104 */
export function connectivityBanner(view, now = Math.floor(Date.now() / 1000), connection = null, homeNetworkResult = null) {
  if (!view?.manifest) return null;
  const reconnecting = connection === 'reconnecting' && !['unavailable', 'signedOut'].includes(view.status);
  const cause = STALE_TEXT[view.status] ?? (reconnecting ? STALE_TEXT.offline : null);
  if (!cause) return null;
  const when = view.refreshedAt ? ` (${ago(view.refreshedAt, now)})` : '';
  const action = view.status === 'signInRequired' ? 'signIn' : view.status === 'failed' ? 'retry' : null;
  const suffix = reconnecting && !action ? ' Reconnecting…' : '';
  const homeNetworkNotice = homeNetworkResult === false
    ? ' You are away from your home network. Internal sites may be unreachable.'
    : '';
  return {
    state: view.status === 'signInRequired' ? 'error' : 'warn',
    action,
    text: `${cause} Sites may be out of date${when}.${suffix}${homeNetworkNotice}`,
  };
}
