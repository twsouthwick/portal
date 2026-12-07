// Signed-in experience: sign-in, refresh status, the site grid, and site details.
import 'bootstrap-icons/font/bootstrap-icons.css';
import DOMPurify from 'dompurify';
import { marked } from 'marked';
import { allSites, appsFor, categoriesForSave, badges, categoryTone, composeSites, connectivityBanner, groupSites, iconClass, isHttpsUrl, isWebUrl, statusLine, usesCategories } from './sites.ts';
import type { PlatformApp } from './sites.ts';
import type { LiveConnection, Manifest, PersonalSite, ProfileView, SessionView, Site, SiteApp } from './types.ts';
import type { TabSnapshot } from './types.ts';
import { renderTabStrip } from './open-tabs.ts';

const invoke = window.__TAURI__?.core?.invoke;
// Elements are present in index.html; components below rely on that.
const $ = <T extends HTMLElement = HTMLElement>(id: string) => document.getElementById(id) as T;

const bootstrapView = $('bootstrap-view');
const onboardingView = $('onboarding-view');
const digitalFortressView = $('digital-fortress-view');
const banner = $('digital-fortress-banner');
const bannerText = $('digital-fortress-banner-text');
const bannerCancel = $<HTMLButtonElement>('digital-fortress-banner-cancel');
const connectivity = $('connectivity-banner');
const connectivityText = $('connectivity-banner-text');
const connectivityAction = $<HTMLButtonElement>('connectivity-banner-action');
const signinPanel = $('signin-panel');
const signinTitle = $('signin-title');
const signinOrigin = $('signin-origin');
const signinButton = $<HTMLButtonElement>('signin-button');
const changeAddress = $<HTMLButtonElement>('change-address');
const sitesPanel = $('sites-panel');
let lastTabs = '';
let tabsBusy = false;
let tabsPolling = false;
let viewerVisible = false;

/** @spec CLIENT-126 CLIENT-129 CLIENT-130 CLIENT-131 */
async function refreshOpenTabs() {
  // Settings hides the catalog but keeps polling so the private gesture sees the current viewer state.
  if (!invoke || tabsPolling || document.hidden || digitalFortressView.hidden) return;
  tabsPolling = true;
  const epoch = preferenceEpoch;
  try {
    const snapshot = await invoke<TabSnapshot>('get_embedded_tabs');
    if (epoch !== preferenceEpoch || view?.status === 'signedOut' || digitalFortressView.hidden) return;
    const serialized = JSON.stringify(snapshot);
    viewerVisible = snapshot.viewerVisible === true;
    if (viewerVisible && snapshot.windowFocused !== false) notePrivateActivity();
    if (!sitesPanel.hidden && serialized !== lastTabs) {
      renderTabStrip($('catalog-tabs'), snapshot, controlOpenTab, $('settings-button'));
      lastTabs = serialized;
    }
  } catch (cause) {
    showBanner(String(cause), { state: 'error' });
  } finally {
    tabsPolling = false;
  }
}

async function controlOpenTab(command: string, id?: string) {
  if (!invoke || tabsBusy) return false;
  tabsBusy = true;
  try {
    await invoke(command, id ? { siteId: id } : undefined);
    await refreshOpenTabs();
    return true;
  } catch (cause) {
    showBanner(String(cause), { state: 'error' });
    return false;
  } finally {
    tabsBusy = false;
  }
}
const manifestName = $('manifest-name');
const manifestDescription = $('manifest-description');
const catalogHeaderControls = $('catalog-header-controls');
const refreshStatus = $('refresh-status');
const refreshButton = $<HTMLButtonElement>('refresh-button');
const networkStatus = $('network-status');
const headerSignin = $<HTMLButtonElement>('header-signin');
const signoutButton = $('signout-button');
const siteGroups = $('site-groups');
const detailsPanel = $('site-details');
const appChooser = $('app-chooser');
const hideOfflineSwitch = $<HTMLInputElement>('hide-offline-apps');
const settingsButton = $('settings-button');
const settingsPanel = $('settings-panel');
const settingsBack = $('settings-back');
const settingsOrigin = $('settings-origin');
const offlineFilterStatus = $('offline-filter-status');
const offlineFilterRetry = $<HTMLButtonElement>('offline-filter-retry');
const browseSitesStatus = $('browse-sites-status');
const browseSitesChoices: Record<string, HTMLInputElement> = {
  automatic: $<HTMLInputElement>('browse-sites-automatic'),
  categories: $<HTMLInputElement>('browse-sites-categories'),
  all: $<HTMLInputElement>('browse-sites-all'),
};
const HIDE_OFFLINE_KEY = 'hideOfflineApps';
const MIGRATION_KEY = 'hideOfflineApps.accountMigration.v1';
const BROWSE_SITES_KEY = 'browseSites';

type Step = 'appChooser' | 'settings' | 'category' | 'details' | 'address';
interface StepState {
  step: Step;
  depth: number;
  category: string | null;
  siteId: string | null;
}

interface PreferenceDraft {
  scope: string | null;
  value: boolean;
  error?: string | null;
}

interface PersonalDraft {
  scope: string | null;
  id: string | null;
  deleting: boolean;
  /** Whether the draft's account was confirmed by the latest profile view. */
  confirmed: boolean;
  categories: string[];
  basis: PersonalSite | null;
  error: string | null;
}

interface MigrationEntry {
  scope: string;
  id: string;
  value: boolean;
  status: 'pending' | 'complete' | 'abandoned';
}

let platform = 'unknown';
let view: SessionView | null = null;
let selectedCategory: string | null = null;
let openSiteId: string | null = null;
let signingIn = false;
let lastCard: HTMLElement | null = null;
let navDepth = 0;
let ignoredPops = 0;
let addressFromDigitalFortress = false;
let homeNetwork = false;
let homeNetworkResult: boolean | null = null;
let networkTimer: number | null = null;
let networkSequence = 0;
let liveConnection: LiveConnection | null = null;
let hideOffline = false;
let preferenceView: ProfileView | null = null;
let preferenceRevision = -1;
let preferenceEpoch = 0;
let preferenceBusy = false;
let preferenceRefreshPending = false;
let preferenceDraft: PreferenceDraft | null = null;
let profileConnection: LiveConnection | null = null;
let migrationError: string | null = null;
let scopeWarning: string | null = null;
let browsePreference = 'automatic';
let latestViewRevision = -1;
/** Revision of the host state that supplied the current private-mode flag. */
let privateModeRevision = -1;
let settingsOpen = false;
let pendingSiteId: string | null = null;
let renderedCategoryLayout: boolean | undefined;
let personalDraft: PersonalDraft | null = null;
const personalFields = Object.fromEntries((['name', 'url', 'description', 'icon', 'categories'] as const)
  .map(key => [key, $<HTMLInputElement>(`personal-${key}`)])) as Record<keyof PersonalSite, HTMLInputElement>;
const personalSiteList = $('personal-site-list');

function clearPersonalDraft() {
  personalDraft = null;
  for (const field of Object.values(personalFields)) field.value = '';
  $('personal-editor').hidden = true;
  $('personal-delete').hidden = true;
  $('personal-cancel').hidden = true;
}

/** @spec CLIENT-113 CLIENT-114 */
function editPersonalSite(site: Site | null = null, deleting = false) {
  if (!settingsOpen || personalDraft || preferenceBusy || signingIn || !preferenceView?.canWrite) return;
  const id = site?.personalId ?? null;
  // basis is the saved site the draft started from, so a pushed change to it is reported as a conflict.
  personalDraft = { scope: preferenceView.scope ?? null, id, deleting, confirmed: true,
    categories: site?.categories ?? [], basis: id ? preferenceView.sites?.[id] ?? null : null, error: null };
  for (const [key, field] of Object.entries(personalFields)) {
    field.value = key === 'categories' ? (site?.categories ?? []).join(', ') : String(site?.[key as keyof PersonalSite] ?? '');
  }
  $('personal-title').textContent = site ? `Edit ${site.name}` : 'Add personal site';
  $('personal-editor').hidden = deleting;
  $('personal-delete').hidden = !deleting;
  $('personal-cancel').hidden = false;
  render();
  (deleting ? $('personal-confirm-delete') : personalFields.name).focus();
  resetScroll();
}

/** @spec CLIENT-110 CLIENT-113 CLIENT-114 */
function renderPersonalSites() {
  const disabled = signingIn || preferenceBusy || !preferenceView?.canWrite;
  $<HTMLButtonElement>('personal-add').disabled = disabled || !!personalDraft;
  $<HTMLButtonElement>('personal-save').disabled = disabled;
  $<HTMLButtonElement>('personal-confirm-delete').disabled = disabled;
  $<HTMLButtonElement>('personal-cancel').disabled = preferenceBusy;
  for (const field of Object.values(personalFields)) field.disabled = disabled;
  const messages: string[] = [];
  if (personalDraft) messages.push('Unsaved personal-site changes.');
  if (!preferenceView?.canWrite) messages.push('Personal sites are read-only. Connect, sign in and Refresh before making changes.');
  if (preferenceView?.status === 'stale') messages.push('Last saved personal sites are stale.');
  if (preferenceView?.error) messages.push(preferenceView.error);
  if (personalDraft?.error) messages.push(personalDraft.error);
  if (scopeWarning) messages.push(scopeWarning);
  $('personal-status').textContent = messages.join(' ');
  $('personal-status').hidden = !messages.length;
  const focused = ['edit', 'delete'].flatMap(action =>
    Array.from(personalSiteList.querySelectorAll<HTMLElement>(`.personal-${action}-action`))
      .filter(button => button === document.activeElement)
      .map(button => ({ action, id: button.dataset.personalId })));
  personalSiteList.replaceChildren(...visibleSites().filter(site => site.source === 'personal').map(site =>
    h('li', { class: 'personal-site-item' },
      h('span', { class: 'personal-site-name' }, site.name ?? ''),
      h('div', { class: 'personal-site-actions' },
        h('button', { class: 'chip-button personal-edit-action', type: 'button', disabled: disabled || !!personalDraft,
          'data-personal-id': site.personalId, 'aria-label': `Edit ${site.name}`, onclick: () => editPersonalSite(site) }, 'Edit'),
        h('button', { class: 'chip-button personal-delete-action', type: 'button', disabled: disabled || !!personalDraft,
          'data-personal-id': site.personalId, 'aria-label': `Delete ${site.name}`, onclick: () => editPersonalSite(site, true) }, 'Delete')))));
  if (focused[0]) {
    const { action, id } = focused[0];
    Array.from(personalSiteList.querySelectorAll<HTMLButtonElement>(`.personal-${action}-action`))
      .find(button => button.dataset.personalId === id && !button.disabled)?.focus();
  }
}

/** A failed or conflicting save explanation stays with its draft so later profile views cannot clear it.
 * @spec CLIENT-121 */
function keepOutcomeOnDraft(draft: { error?: string | null }, result: ProfileView, accepted: boolean) {
  draft.error = result.error ?? null;
  if (accepted && draft.error && preferenceView?.error === draft.error) preferenceView = { ...preferenceView, error: null };
}

/** @spec CLIENT-113 CLIENT-114 CLIENT-108 */
async function savePersonalSite() {
  const draft = personalDraft;
  const epoch = preferenceEpoch;
  if (!draft || preferenceBusy || !preferenceView?.canWrite || draft.scope !== preferenceView.scope) return;
  const fields = draft.deleting ? null : Object.fromEntries(Object.entries(personalFields)
    .filter(([key, field]) => key === 'name' || key === 'url' || field.value?.trim())
    .map(([key, field]) => [key, key === 'categories'
      ? categoriesForSave(field.value, draft.categories) : field.value]));
  preferenceBusy = true;
  draft.error = null;
  render();
  try {
    const result = await invoke!<ProfileView>('save_personal_site', { scope: draft.scope, id: draft.id, expected: draft.basis, fields });
    const accepted = setPreference(result, epoch);
    // A newer pushed view may supersede the response; its outcome still applies to this draft.
    if (epoch === preferenceEpoch && personalDraft === draft && result?.scope === draft.scope) {
      if (result.outcome === 'saved') clearPersonalDraft();
      else {
        if (result.outcome === 'conflict' && draft.id) draft.basis = preferenceView?.sites?.[draft.id] ?? null;
        keepOutcomeOnDraft(draft, result, accepted);
      }
    }
  } catch (error) {
    if (epoch === preferenceEpoch) {
      preferenceView = { ...preferenceView!, status: 'stale', canWrite: false,
        error: `Personal-site changes are not saved. Refresh and review before retrying. ${String(error)}` };
    }
  } finally {
    finishPreferenceOperation(epoch);
  }
}

$('personal-add').addEventListener('click', () => editPersonalSite());
$('personal-save').addEventListener('click', savePersonalSite);
$('personal-confirm-delete').addEventListener('click', savePersonalSite);
$('personal-cancel').addEventListener('click', () => { clearPersonalDraft(); render(); $('personal-add').focus(); });

/** Records a navigation step so platform back (Android's WebView `goBack`) returns to it. */
function pushStep(step: Step) {
  navDepth++;
  const state: StepState = { step, depth: navDepth, category: selectedCategory, siteId: openSiteId };
  window.history.pushState(state, '');
}

/** Drops history entries for steps that no longer exist without re-applying them. */
// @spec CLIENT-049 CLIENT-083
function discardSteps(depth: number) {
  if (navDepth <= depth) return;
  const overviewEntry = window.history.state?.tabOverview === $('catalog-tabs').id ? 1 : 0;
  const delta = depth - navDepth - overviewEntry;
  navDepth = depth;
  ignoredPops++;
  window.history.go(delta);
}

function rangesKey(manifest: Manifest | null | undefined) {
  const ranges = manifest?.homeNetworkCidrs;
  return JSON.stringify(ranges?.length ? ranges : null);
}

/** @spec CLIENT-084 */
function setView(next: SessionView | null | undefined): boolean {
  if (!next || !Number.isSafeInteger(next.revision) || next.revision! <= latestViewRevision) return false;
  latestViewRevision = next.revision!;
  networkSequence++;
  if (!next?.manifest) {
    homeNetwork = false;
    homeNetworkResult = null;
  } else if (rangesKey(view?.manifest) !== rangesKey(next.manifest)) {
    homeNetwork = false;
  }
  if (next.revision! > privateModeRevision) {
    privateModeRevision = next.revision!;
    view = next;
  } else {
    // A catalog computed before a newer private-mode change keeps the newer mode.
    view = { ...next, privateMode: privateMode() };
  }
  return true;
}

function setLocalView(next: SessionView) {
  networkSequence++;
  homeNetwork = false;
  homeNetworkResult = null;
  view = next;
}

function resetPreference({ keepDraft = false } = {}) {
  preferenceEpoch++;
  preferenceView = null;
  preferenceRevision = -1;
  preferenceBusy = false;
  preferenceRefreshPending = false;
  profileConnection = null;
  migrationError = null;
  scopeWarning = null;
  if (!keepDraft) preferenceDraft = null;
  if (!keepDraft) clearPersonalDraft();
  else if (personalDraft) personalDraft.confirmed = false;
  hideOffline = false;
  hideOfflineSwitch.checked = false;
  hideOfflineSwitch.disabled = true;
}

function setPreference(next: ProfileView | null | undefined, epoch: number): boolean {
  if (epoch !== preferenceEpoch || !next || !Number.isSafeInteger(next.revision) || next.revision! <= preferenceRevision) return false;
  preferenceRevision = next.revision!;
  if (personalDraft && next.scope !== personalDraft.scope) {
    // A scope-less transient error keeps a draft only when its account was not re-established since.
    if (next.scope || next.status === 'signedOut' || (!personalDraft.confirmed && next.status !== 'loading')) {
      clearPersonalDraft();
      scopeWarning = 'The account or instance changed or could not be confirmed; the previous personal-site draft was discarded.';
    }
  } else if (personalDraft) {
    personalDraft.confirmed = true;
  }
  if (preferenceDraft && next.scope && preferenceDraft.scope !== next.scope) {
    preferenceDraft = null;
    scopeWarning = 'The account or instance changed; the previous unsaved preference was not transferred.';
  }
  // A session-less error view within the epoch keeps the established session so live pushes still apply.
  if (next.session == null && next.status !== 'signedOut' && preferenceView?.session != null) {
    next = { ...next, session: preferenceView.session };
  }
  preferenceView = next;
  return true;
}

/** @spec CLIENT-110 CLIENT-107 CLIENT-109 CLIENT-121 */
function renderPreference() {
  const draft = preferenceDraft?.scope === preferenceView?.scope ? preferenceDraft : null;
  hideOffline = draft?.value ?? preferenceView?.hideOfflineApps ?? false;
  hideOfflineSwitch.checked = hideOffline;
  hideOfflineSwitch.disabled = signingIn || preferenceBusy || !preferenceView?.canWrite;
  const messages: string[] = [];
  if (draft) messages.push(`Unsaved choice. Last saved: ${preferenceView?.hideOfflineApps ? 'On' : 'Off'}.`);
  if (preferenceView?.status === 'stale') messages.push('Account preference is stale. Connect and refresh before editing.');
  else if (preferenceView?.status === 'signInRequired') messages.push('Sign in again to edit your account preference.');
  else if (preferenceView?.status === 'loading') messages.push('Loading your account preference.');
  if (preferenceView?.error) messages.push(preferenceView.error);
  if (draft?.error) messages.push(draft.error);
  if (profileConnection === 'reconnecting') {
    messages.push('Personal customizations may not update automatically until the connection recovers.');
  }
  if (migrationError) messages.push(migrationError);
  if (scopeWarning) messages.push(scopeWarning);
  offlineFilterStatus.textContent = messages.join(' ');
  offlineFilterStatus.hidden = messages.length === 0;
  offlineFilterRetry.hidden = !draft || !preferenceView?.canWrite;
  offlineFilterRetry.disabled = preferenceBusy || signingIn;
}

function readMigration(): MigrationEntry | null {
  const raw = window.localStorage.getItem(MIGRATION_KEY);
  if (raw === null) return null;
  const entry = JSON.parse(raw) as MigrationEntry | null;
  if (!entry || typeof entry !== 'object' || typeof entry.scope !== 'string' || !entry.scope ||
      typeof entry.id !== 'string' || !/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i.test(entry.id) ||
      typeof entry.value !== 'boolean' || !['pending', 'complete', 'abandoned'].includes(entry.status)) {
    throw new Error('The legacy preference migration journal is invalid.');
  }
  return entry;
}

/** @spec CLIENT-111 CLIENT-108 */
function claimMigration(scope: string): MigrationEntry | null {
  let entry = readMigration();
  if (entry?.status === 'complete') {
    const raw = window.localStorage.getItem(HIDE_OFFLINE_KEY);
    if (raw === null) return null;
    if (entry.scope !== scope || raw !== String(entry.value)) {
      throw new Error('The legacy preference changed or belongs to another account; its value was retained.');
    }
    window.localStorage.removeItem(HIDE_OFFLINE_KEY);
    return null;
  }
  if (entry?.status === 'abandoned') {
    if (window.localStorage.getItem(HIDE_OFFLINE_KEY) !== null) {
      throw new Error('The abandoned legacy preference belongs to another account or instance and was retained.');
    }
    return null;
  }
  if (entry && entry.scope !== scope) {
    window.localStorage.setItem(MIGRATION_KEY, JSON.stringify({ ...entry, status: 'abandoned' }));
    throw new Error('A pending legacy preference belongs to another account or instance and was retained.');
  }
  if (!entry) {
    const raw = window.localStorage.getItem(HIDE_OFFLINE_KEY);
    if (raw === null) return null;
    if (raw !== 'true' && raw !== 'false') throw new Error('The legacy Hide offline apps preference is invalid.');
    entry = { scope, id: window.crypto.randomUUID(), value: raw === 'true', status: 'pending' } satisfies MigrationEntry;
    window.localStorage.setItem(MIGRATION_KEY, JSON.stringify(entry));
  }
  return entry;
}

function completeMigration(entry: MigrationEntry) {
  const current = readMigration();
  if (!current || current.status !== 'pending' || current.scope !== entry.scope ||
      current.id !== entry.id || current.value !== entry.value) {
    throw new Error('The legacy preference migration changed; its value was retained.');
  }
  window.localStorage.setItem(MIGRATION_KEY, JSON.stringify({ ...current, status: 'complete' }));
  const raw = window.localStorage.getItem(HIDE_OFFLINE_KEY);
  if (raw !== null && raw !== String(current.value)) {
    throw new Error('The legacy preference changed during migration; its value was retained.');
  }
  window.localStorage.removeItem(HIDE_OFFLINE_KEY);
}

async function loadCachedPreference(epoch: number) {
  try {
    setPreference(await invoke!<ProfileView>('profile_startup'), epoch);
  } catch (error) {
    if (epoch === preferenceEpoch) migrationError = `Could not restore the account preference: ${String(error)}`;
  }
  if (epoch === preferenceEpoch && view) render();
}

function finishPreferenceOperation(epoch: number) {
  if (epoch !== preferenceEpoch) return;
  preferenceBusy = false;
  if (preferenceRefreshPending) {
    preferenceRefreshPending = false;
    void refreshPreference(epoch);
  } else if (view) {
    render();
  }
}

/** @spec CLIENT-111 CLIENT-108 CLIENT-109 */
async function refreshPreference(epoch = preferenceEpoch) {
  if (epoch !== preferenceEpoch) return;
  if (preferenceBusy) {
    preferenceRefreshPending = true;
    return;
  }
  preferenceBusy = true;
  if (view) render();
  let profileLoaded = false;
  let migrationPending = false;
  try {
    const loaded = await invoke!<ProfileView>('refresh_profile');
    // A pushed profile view may supersede this response; migrate against it when it is for the same scope.
    const current = setPreference(loaded, epoch) ? loaded
      : epoch === preferenceEpoch && preferenceView?.scope === loaded.scope ? preferenceView : null;
    if (!current || current.status !== 'upToDate' || !current.canWrite || !current.scope) return;
    profileLoaded = true;
    const entry = claimMigration(current.scope);
    if (!entry) {
      migrationError = null;
      return;
    }
    migrationPending = true;
    const result = await invoke!<ProfileView>('migrate_hide_offline_apps', { scope: entry.scope, id: entry.id, value: entry.value });
    migrationPending = false;
    // A newer pushed view may supersede the response; a confirmed outcome still completes the journal.
    setPreference(result, epoch);
    if (epoch !== preferenceEpoch) return;
    if (result.scope === entry.scope && (result.outcome === 'imported' || result.outcome === 'skipped')) {
      completeMigration(entry);
      migrationError = null;
    } else {
      migrationError = `Legacy preference migration could not finish. Refresh to retry. ${result.error ?? ''}`.trim();
    }
  } catch (error) {
    if (epoch === preferenceEpoch) {
      if ((!profileLoaded || migrationPending) && preferenceView) {
        preferenceView = { ...preferenceView, status: 'stale', canWrite: false };
      }
      migrationError = `Legacy preference migration or profile refresh failed. Refresh to retry. ${String(error)}`;
    }
  } finally {
    finishPreferenceOperation(epoch);
  }
}

/** @spec CLIENT-107 CLIENT-108 CLIENT-109 */
async function savePreference() {
  const draft = preferenceDraft;
  const epoch = preferenceEpoch;
  if (!draft || preferenceBusy || !preferenceView?.canWrite || preferenceView.scope !== draft.scope) return;
  preferenceBusy = true;
  draft.error = null;
  if (view) render();
  try {
    const result = await invoke!<ProfileView>('save_hide_offline_apps', { scope: draft.scope, value: draft.value });
    const accepted = setPreference(result, epoch);
    // A newer pushed view may supersede the response; its outcome still applies to this draft.
    if (epoch === preferenceEpoch && preferenceDraft === draft && result?.scope === draft.scope) {
      if (result.outcome === 'saved') preferenceDraft = null;
      else keepOutcomeOnDraft(draft, result, accepted);
    }
  } catch (error) {
    if (epoch === preferenceEpoch) {
      preferenceView = { ...preferenceView!, status: 'stale', canWrite: false, error: `Could not save your preference: ${String(error)}` };
    }
  } finally {
    finishPreferenceOperation(epoch);
  }
}

function stopNetworkChecks() {
  networkSequence++;
  if (networkTimer !== null) window.clearInterval(networkTimer);
  networkTimer = null;
  homeNetwork = false;
  homeNetworkResult = null;
  networkStatus.hidden = true;
  networkStatus.textContent = '';
}

/** @spec CLIENT-060 CLIENT-061 CLIENT-062 CLIENT-104 */
async function checkHomeNetwork() {
  const manifest = view?.manifest;
  if (!manifest || digitalFortressView.hidden) return;
  const sequence = ++networkSequence;
  const previousHomeNetwork = homeNetwork;
  const previousHomeNetworkResult = homeNetworkResult;
  try {
    const matches = await invoke!<unknown>('home_network_status', { homeNetworkCidrs: manifest.homeNetworkCidrs ?? null });
    if (sequence !== networkSequence || view?.manifest !== manifest || digitalFortressView.hidden) return;
    if (typeof matches !== 'boolean') throw new Error('Invalid network status.');
    homeNetwork = matches;
    homeNetworkResult = matches;
    networkStatus.hidden = true;
    networkStatus.textContent = '';
  } catch (error) {
    if (sequence !== networkSequence || view?.manifest !== manifest || digitalFortressView.hidden) return;
    homeNetwork = false;
    networkStatus.textContent = `Could not determine network status: ${String(error)}. Internal sites are hidden.`;
    networkStatus.hidden = false;
  }
  if (homeNetwork !== previousHomeNetwork || homeNetworkResult !== previousHomeNetworkResult) render();
}

function startNetworkChecks() {
  if (!view?.manifest || digitalFortressView.hidden) {
    stopNetworkChecks();
    return Promise.resolve();
  }
  if (networkTimer === null) networkTimer = window.setInterval(checkHomeNetwork, 10_000);
  return checkHomeNetwork();
}

/** Builds an element using text content only; markup never comes from manifest strings here. */
type Child = Node | string | null | undefined | false;
type Props = Record<string, string | number | boolean | null | undefined | ((event: Event & { currentTarget: HTMLElement }) => unknown)>;

function h<K extends keyof HTMLElementTagNameMap>(tag: K, props: Props = {}, ...children: (Child | Child[])[]): HTMLElementTagNameMap[K] {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(props)) {
    if (value === undefined || value === null || value === false) continue;
    if (key === 'class') node.className = value as string;
    else if (key.startsWith('on')) node.addEventListener(key.slice(2), value as EventListener);
    else node.setAttribute(key, value === true ? '' : String(value));
  }
  node.append(...children.flat().filter((child): child is Node | string => child !== null && child !== undefined && child !== false));
  return node;
}

const icon = (site: Site, extra = '') => h('i', { class: `${iconClass(site.icon)} ${extra}`.trim(), 'aria-hidden': 'true' });
const badgeList = (site: Site) => {
  const labels = badges(site);
  return labels.length ? h('span', { class: 'badges' }, labels.map(label => h('span', { class: `badge badge-${label.toLowerCase()}` }, label))) : null;
};

function showBanner(message: string | null | undefined, { state = 'info', cancellable = false }: { state?: string; cancellable?: boolean } = {}) {
  banner.hidden = !message;
  bannerText.textContent = message ?? '';
  banner.dataset.state = state;
  bannerCancel.hidden = !cancellable;
}

/** @spec CLIENT-046 CLIENT-076 */
async function openExternal(url: string, kind: string, site?: Site) {
  if (site?.isAvailable === false) return;
  try {
    if (site?.source === 'personal') {
      await invoke!('open_site_in_browser', { siteId: site.id });
      return;
    }
    await invoke!('open_external', { url, kind });
  } catch (error) {
    showBanner(String(error), { state: 'error' });
  }
}

/** @spec CLIENT-050 CLIENT-076 */
async function openSiteInApp(siteId: string) {
  if (!visibleSites().some(site => site.id === siteId && site.isAvailable !== false)) return;
  try {
    await invoke!('open_site_in_app', { siteId });
  } catch (error) {
    showBanner(String(error), { state: 'error' });
  }
}

/** @spec CLIENT-091 */
async function openSiteInBrowser(siteId: string) {
  if (!visibleSites().some(site => site.id === siteId && site.isAvailable !== false)) return;
  try {
    await invoke!('open_site_in_browser', { siteId });
  } catch (error) {
    showBanner(String(error), { state: 'error' });
  }
}

/** @spec CLIENT-090 */
async function openRegisteredApp(siteId: string, app: SiteApp) {
  const site = visibleSites().find(candidate => candidate.id === siteId && candidate.isAvailable !== false);
  const currentApp = site && appsFor(site.apps, platform)
    .find(candidate => candidate.name === app.name && candidate.store === app.store
      && candidate.scheme === app.scheme && candidate.storeId === app.storeId);
  if (!site || !currentApp) {
    showBanner('This app is no longer available in the catalog.', { state: 'error' });
    return;
  }
  try {
    await invoke!('launch_site_app', {
      siteId: site.id, appName: currentApp.name, store: currentApp.store,
      scheme: currentApp.scheme, storeId: currentApp.storeId,
    });
  } catch (error) {
    showBanner(String(error), { state: 'error' });
  }
}

function restoreLaunchFocus(siteId: string | null) {
  const controls = Array.from(siteGroups.querySelectorAll<HTMLButtonElement>('.site-card'));
  const launch = controls.find(candidate => candidate.dataset.siteId === siteId && !candidate.disabled);
  if (launch) {
    launch.focus();
    return;
  }
  const details = Array.from(siteGroups.querySelectorAll<HTMLButtonElement>('.site-details-action'))
    .find(candidate => candidate.dataset.siteId === siteId && !candidate.disabled);
  if (details) {
    details.focus();
    return;
  }
  const back = Array.from(siteGroups.querySelectorAll<HTMLButtonElement>('.back-button')).find(candidate => !candidate.disabled);
  if (back) {
    back.focus();
    return;
  }
  const category = Array.from(siteGroups.querySelectorAll<HTMLButtonElement>('.category-card')).find(candidate => !candidate.disabled);
  if (category) category.focus();
  else siteGroups.focus();
}

function closeAppChooser({ returnFocus = true, discardHistory = true }: { returnFocus?: boolean; discardHistory?: boolean } = {}) {
  const wasOpen = !appChooser.hidden;
  const siteId = pendingSiteId;
  appChooser.hidden = true;
  appChooser.replaceChildren();
  if (discardHistory && wasOpen) discardSteps(navDepth - 1);
  pendingSiteId = null;
  if (returnFocus) restoreLaunchFocus(siteId);
}

function chooseApp(site: Site, apps: PlatformApp[]) {
  pendingSiteId = site.id;
  appChooser.replaceChildren(
    h('div', { class: 'app-chooser-panel' },
      h('h2', { id: 'app-chooser-title' }, `Choose an app for ${site.name}`),
      apps.every(app => !app.launch && !app.storeUrl)
        ? h('p', { role: 'status' }, 'No apps have a valid launch or installation destination.')
        : null,
      h('div', { class: 'app-chooser-options' },
        apps.map(app => h('button', {
          class: 'chip-button app-choice', type: 'button',
          'aria-label': `Open ${app.name}`,
          disabled: !app.launch && !app.storeUrl,
          onclick: async () => {
            closeAppChooser();
            await openRegisteredApp(site.id, app);
          },
        }, app.name))),
      h('button', {
        class: 'text-button app-chooser-cancel', type: 'button',
        onclick: () => closeAppChooser(),
      }, 'Cancel')),
  );
  appChooser.hidden = false;
  pushStep('appChooser');
  const choices = Array.from(appChooser.querySelectorAll<HTMLButtonElement>('.app-choice'));
  (choices.find(choice => !choice.disabled) ?? appChooser.querySelectorAll<HTMLButtonElement>('.app-chooser-cancel')[0]!).focus();
}

appChooser.addEventListener('keydown', event => {
  if (event.key === 'Escape') {
    event.preventDefault();
    closeAppChooser();
    return;
  }
  if (event.key !== 'Tab') return;
  const choices = Array.from(appChooser.querySelectorAll<HTMLButtonElement>('.app-choice')).filter(choice => !choice.disabled);
  const cancel = Array.from(appChooser.querySelectorAll<HTMLButtonElement>('.app-chooser-cancel'));
  const controls = [...choices, ...cancel];
  if (!controls.length) return;
  const current = controls.indexOf(document.activeElement as HTMLButtonElement);
  if (event.shiftKey && current <= 0) {
    event.preventDefault();
    controls.at(-1)!.focus();
  } else if (!event.shiftKey && current === controls.length - 1) {
    event.preventDefault();
    controls[0]!.focus();
  }
});

/** @spec CLIENT-090 CLIENT-091 */
async function launchSite(siteId: string) {
  const site = visibleSites().find(candidate => candidate.id === siteId);
  if (!site || site.isAvailable === false) return;
  const apps = appsFor(site.apps, platform);
  if (apps.length > 1) {
    chooseApp(site, apps);
    return;
  }
  if (apps.length === 1) {
    await openRegisteredApp(site.id, apps[0]!);
    return;
  }
  if (isHttpsUrl(site.url)) {
    await openSiteInApp(site.id);
    return;
  }
  if (isWebUrl(site.url)) {
    await openSiteInBrowser(site.id);
    return;
  }
  showBanner('This site has no available launch destination.', { state: 'error' });
}

function resetHeader() {
  renderPrivateHeader(false);
  privateStatus.textContent = '';
  manifestName.textContent = 'Digital Fortress';
  manifestDescription.textContent = '';
  manifestDescription.hidden = true;
  catalogHeaderControls.hidden = true;
  connectivity.hidden = true;
}

/** @spec CLIENT-040 CLIENT-085 CLIENT-086 CLIENT-109 */
function renderHeader() {
  if (addressFromDigitalFortress) {
    resetHeader();
    return;
  }
  const view = currentView();
  const manifest = view.manifest;
  manifestName.textContent = manifest?.name || 'Your Digital Fortress';
  manifestDescription.textContent = manifest?.description ?? '';
  manifestDescription.hidden = !manifest?.description;
  catalogHeaderControls.hidden = false;
  renderPrivateHeader(privateMode());
  const line = statusLine(view, undefined, liveConnection);
  refreshStatus.textContent = line.text;
  refreshStatus.dataset.state = line.state;
  refreshButton.disabled = view.status === 'refreshing' || signingIn;
  headerSignin.hidden = view.status !== 'signInRequired' && preferenceView?.status !== 'signInRequired';
  headerSignin.disabled = signingIn;
  settingsOrigin.textContent = signinOrigin.textContent;
  renderConnectivity();
}

/** @spec CLIENT-101 CLIENT-102 CLIENT-103 CLIENT-104 */
function renderConnectivity() {
  const view = currentView();
  const notice = connectivityBanner(view, undefined, liveConnection, homeNetworkResult);
  connectivity.hidden = !notice;
  if (!notice) return;
  connectivity.dataset.state = notice.state;
  connectivityText.textContent = notice.text;
  connectivityAction.hidden = !notice.action;
  connectivityAction.dataset.action = notice.action ?? '';
  connectivityAction.textContent = notice.action === 'signIn' ? 'Sign in again' : notice.action === 'retry' ? 'Retry' : '';
  connectivityAction.disabled = signingIn || view.status === 'refreshing';
}

/** @spec CLIENT-049 CLIENT-086 */
function showSettings() {
  settingsOpen = true;
  render();
  pushStep('settings');
  settingsBack.focus();
  resetScroll();
}

function hideSettings() {
  discardSteps(navDepth - 1);
  closeSettings();
}

function closeSettings() {
  settingsOpen = false;
  render();
  settingsButton.focus();
}

/** The view is set before anything renders; this narrows it for the renderers. */
function currentView(): SessionView {
  return view!;
}

const brandMark = $('brand-mark');
const appHeader = $('app-header');
const privateLabel = $('private-mode-label');
const privateStatus = $('private-mode-status');
const PRIVATE_TAPS = 5;
const PRIVATE_TAP_WINDOW_MS = 3_000;
const PRIVATE_IDLE_MS = 5 * 60_000;
let brandTaps: number[] = [];
let lastPrivateActivity = Date.now();
let privateBusy = false;

function privateMode() {
  return view?.privateMode === true;
}

function renderPrivateHeader(active: boolean) {
  privateLabel.hidden = !active;
  appHeader.setAttribute('data-private', String(active));
}

function notePrivateActivity() {
  lastPrivateActivity = Date.now();
}

/** The gesture works only on a signed-in catalog or Settings, never over a website or the tab overview.
 * @spec CLIENT-137 */
function privateGestureAllowed() {
  if (!invoke || !view || view.status === 'signedOut' || addressFromDigitalFortress) return false;
  if (digitalFortressView.hidden || !onboardingView.hidden || !signinPanel.hidden || viewerVisible) return false;
  const overview = $('catalog-tabs').querySelectorAll<HTMLElement>('.open-tab-overview')[0];
  return !overview || overview.hidden;
}

/** @spec CLIENT-137 */
function tapBrand() {
  if (!privateGestureAllowed()) {
    brandTaps = [];
    return;
  }
  const now = Date.now();
  brandTaps = [...brandTaps.filter(time => now - time < PRIVATE_TAP_WINDOW_MS), now];
  if (brandTaps.length < PRIVATE_TAPS) return;
  brandTaps = [];
  void togglePrivateMode();
}

type PrivateModeChange = { revision: number; privateMode: boolean };

/** @spec CLIENT-137 */
async function togglePrivateMode() {
  if (privateBusy || !privateGestureAllowed()) return;
  if (privateMode()) {
    await exitPrivateMode();
    return;
  }
  privateBusy = true;
  try {
    const enabled = applyPrivateModeChange(await invoke!<PrivateModeChange>('set_private_mode', { enabled: true }));
    notePrivateActivity();
    render();
    privateStatus.textContent = enabled ? 'Private mode on' : '';
  } catch (cause) {
    showBanner(String(cause), { state: 'error' });
  } finally {
    privateBusy = false;
  }
}

/** Applies the host's private-mode result unless a newer session view already arrived.
 * @spec CLIENT-140 */
function applyPrivateModeChange(change: PrivateModeChange) {
  if (Number.isSafeInteger(change.revision) && change.revision > privateModeRevision) {
    privateModeRevision = change.revision;
    view = { ...currentView(), privateMode: change.privateMode };
  }
  return privateMode();
}

/** Leaves private mode; the host closes every tab and the app returns to the top level. The
 * embedded website session (cookies) is kept so internal SSO stays signed in.
 * @spec CLIENT-140 */
async function exitPrivateMode() {
  if (privateBusy) return;
  privateBusy = true;
  try {
    applyPrivateModeChange(await invoke!<PrivateModeChange>('set_private_mode', { enabled: false }));
    if (!appChooser.hidden) closeAppChooser({ returnFocus: false });
    settingsOpen = false;
    selectedCategory = null;
    openSiteId = null;
    discardSteps(0);
    lastTabs = '';
    render();
    privateStatus.textContent = 'Private mode off';
  } catch (cause) {
    showBanner(String(cause), { state: 'error' });
  } finally {
    privateBusy = false;
  }
  await refreshOpenTabs();
}

/** Foreground website time is excluded because each tab poll that sees the viewer records activity;
 * polling stops while the app is hidden, so background time counts.
 * @spec CLIENT-141 */
function privateIdleExpired() {
  return privateMode() && Date.now() - lastPrivateActivity >= PRIVATE_IDLE_MS;
}

/** @spec CLIENT-136 */
function visibleSites(): Site[] {
  return composeSites(view?.manifest?.sites, preferenceView?.sites).filter(site =>
    (!site.isInternal || homeNetwork) && (!hideOffline || site.isAvailable !== false)
    && (!site.isPrivate || privateMode()));
}

/** @spec CLIENT-041 CLIENT-042 CLIENT-048 CLIENT-056 CLIENT-061 CLIENT-076 CLIENT-077 CLIENT-092 CLIENT-093 CLIENT-094 */
function renderGrid() {
  const chooserFocusSiteId = appChooser.hidden ? null : pendingSiteId;
  if (chooserFocusSiteId !== null) closeAppChooser({ returnFocus: false });
  const view = currentView();
  const manifest = view.manifest;
  const sites = visibleSites();
  const groups = groupSites(sites);
  const categories = usesCategories(sites, browsePreference);
  const selected = categories ? groups.find(group => group.category === selectedCategory) : undefined;
  if (!selected) selectedCategory = null;
  const openable = categories
    ? selected?.sites ?? (browsePreference === 'automatic' ? sites : undefined)
    : sites;
  if (openSiteId !== null && !openable?.some(site => site.id === openSiteId)) openSiteId = null;
  if (!manifest && !sites.length) {
    siteGroups.replaceChildren(h('p', { class: 'empty-state' },
      view.status === 'refreshing' ? 'Loading your sites…'
        : view.status === 'unavailable' ? 'Your Digital Fortress is temporarily unavailable. Your sites will return when it recovers.'
          : "Your sites couldn't be loaded yet."));
    if (chooserFocusSiteId !== null) restoreLaunchFocus(chooserFocusSiteId);
    return;
  }
  if (!sites.length) {
    siteGroups.replaceChildren(h('p', { class: 'empty-state' }, 'No sites are available to you yet.'));
    if (chooserFocusSiteId !== null) restoreLaunchFocus(chooserFocusSiteId);
    return;
  }
  if (!categories) {
    siteGroups.replaceChildren(
      h('section', { class: 'site-group' },
        h('h2', { class: 'group-title' }, 'Sites'),
        h('ul', { class: 'site-grid', role: 'list' }, allSites(sites).map(({ site, tone }) => siteEntry(site, tone)))));
    if (chooserFocusSiteId !== null) restoreLaunchFocus(chooserFocusSiteId);
    return;
  }
  if (!selected) {
    siteGroups.replaceChildren(
      h('section', { class: 'site-group' },
        h('h2', { class: 'group-title' }, 'Categories'),
        h('ul', { class: 'site-grid category-grid', role: 'list' }, groups.map(({ category, sites }, index) => h('li', {},
          h('button', { class: 'category-card', type: 'button', 'data-category': category, 'data-tone': categoryTone(index), onclick: () => showCategory(category) },
            h('span', { class: 'category-preview', 'aria-hidden': 'true' },
              sites.slice(0, 3).map(site => h('i', { class: iconClass(site.icon) }))),
            h('span', { class: 'site-text' },
              h('span', { class: 'site-name' }, category),
              h('span', { class: 'site-description' }, `${sites.length} ${sites.length === 1 ? 'site' : 'sites'}`)),
            h('i', { class: 'bi bi-chevron-right category-chevron', 'aria-hidden': 'true' })))))));
    if (chooserFocusSiteId !== null) restoreLaunchFocus(chooserFocusSiteId);
    return;
  }
  const tone = categoryTone(groups.indexOf(selected));
  siteGroups.replaceChildren(
    h('section', { class: 'site-group', 'data-tone': tone },
      h('button', { id: 'categories-back', class: 'back-button', type: 'button', onclick: hideCategory },
        h('i', { class: 'bi bi-arrow-left', 'aria-hidden': 'true' }), 'Back to categories'),
      h('h2', { class: 'group-title' }, selected.category),
      h('ul', { class: 'site-grid', role: 'list' }, selected.sites.map(site => siteEntry(site, tone)))),
  );
  if (chooserFocusSiteId !== null) restoreLaunchFocus(chooserFocusSiteId);
}

function siteEntry(site: Site, tone: string | undefined) {
  return h('li', { class: 'site-entry' },
    h('button', {
      class: 'site-card', type: 'button', 'data-site-id': site.id, 'data-tone': tone,
      'data-available': String(site.isAvailable !== false),
      'aria-label': `Launch ${site.name}`,
      disabled: site.isAvailable === false,
      onclick: () => launchSite(site.id),
    },
    h('span', { class: 'site-icon' }, icon(site)),
    h('span', { class: 'site-text' },
      h('span', { class: 'site-name' }, site.name),
      site.description ? h('span', { class: 'site-description' }, site.description) : null),
    badgeList(site)),
    h('button', {
      class: 'site-details-action', type: 'button', 'data-site-id': site.id,
      'aria-label': `View details for ${site.name}`,
      onclick: (event: Event & { currentTarget: HTMLElement }) => showDetails(site.id, event.currentTarget),
    }, 'Details'));
}

/** @spec CLIENT-048 CLIENT-049 */
function showCategory(category: string) {
  selectedCategory = category;
  openSiteId = null;
  renderGrid();
  pushStep('category');
  $('categories-back').focus();
  resetScroll();
}

function hideCategory() {
  closeCategory();
  discardSteps(navDepth - 1);
}

function closeCategory() {
  const category = selectedCategory;
  selectedCategory = null;
  renderGrid();
  Array.from(siteGroups.querySelectorAll<HTMLElement>('.category-card')).find(card => card.dataset.category === category)?.focus();
}

function resetScroll() {
  document.querySelector?.('.app-content')?.scrollTo?.(0, 0);
}

/** @spec CLIENT-044 */
function instructions(markdown: string) {
  const container = h('div', { class: 'instructions' });
  container.innerHTML = DOMPurify.sanitize(marked.parse(markdown, { async: false }));
  container.addEventListener('click', event => {
    const link = (event.target as Element | null)?.closest?.('a');
    if (!link) return;
    event.preventDefault();
    const href = link.getAttribute('href');
    if (isWebUrl(href)) openExternal(href, 'web');
  });
  return container;
}

/** @spec CLIENT-043 CLIENT-044 CLIENT-045 CLIENT-058 CLIENT-061 CLIENT-076 CLIENT-077 CLIENT-122 */
function renderDetails() {
  const site = visibleSites().find(candidate => candidate.id === openSiteId);
  if (!site) {
    openSiteId = null;
    detailsPanel.hidden = true;
    return false;
  }
  const apps = appsFor(site.apps, platform);
  detailsPanel.replaceChildren(
    h('button', { id: 'details-back', class: 'back-button', type: 'button', onclick: hideDetails },
      h('i', { class: 'bi bi-arrow-left', 'aria-hidden': 'true' }), 'Back'),
    h('div', { class: 'details-card', 'data-tone': detailsTone() },
      h('div', { class: 'details-header' },
        h('span', { class: 'site-icon site-icon-large' }, icon(site)),
        h('div', { class: 'details-title' },
          h('h2', { id: 'details-name' }, site.name),
          badgeList(site))),
      site.description ? h('p', { class: 'details-description' }, site.description) : null,
      h('div', { class: 'details-actions' },
      isWebUrl(site.url)
        ? h('button', { class: 'primary-button details-open', type: 'button', disabled: site.isAvailable === false, onclick: () => openExternal(site.url!, 'web', site) },
          'Open site', h('i', { class: 'bi bi-box-arrow-up-right', 'aria-hidden': 'true' }))
        : null,
      isHttpsUrl(site.url)
        ? h('button', { class: 'secondary-button details-open-in-app', type: 'button', disabled: site.isAvailable === false, onclick: () => openSiteInApp(site.id) },
          'Open in app', h('i', { class: 'bi bi-window', 'aria-hidden': 'true' }))
        : null),
      apps.length ? h('section', { class: 'details-section' },
        h('h3', {}, 'Apps'),
        h('ul', { class: 'app-list', role: 'list' }, apps.map(app => h('li', { class: 'app-row' },
          h('span', { class: 'app-name' }, app.name),
          h('span', { class: 'app-actions' },
            app.launch ? h('button', { class: 'chip-button', type: 'button', disabled: site.isAvailable === false, onclick: () => openRegisteredApp(site.id, app) }, 'Open') : null,
            app.storeUrl ? h('button', { class: 'chip-button', type: 'button', onclick: () => openExternal(app.storeUrl!, 'web') }, 'Get app') : null))))) : null,
      site.usageInstructions ? h('section', { class: 'details-section' },
        h('h3', {}, 'How to use'),
        instructions(site.usageInstructions)) : null),
  );
  detailsPanel.hidden = false;
  return true;
}

function detailsTone() {
  const sites = visibleSites();
  if (!usesCategories(sites, browsePreference)) return allSites(sites).find(({ site }) => site.id === openSiteId)?.tone ?? null;
  const groups = groupSites(sites);
  const index = groups.findIndex(group => group.category === selectedCategory);
  return index < 0 ? null : categoryTone(index);
}

function showDetails(siteId: string, card: HTMLElement) {
  openSiteId = siteId;
  lastCard = card;
  if (renderDetails()) {
    pushStep('details');
    siteGroups.hidden = true;
    $('details-back').focus();
    resetScroll();
  }
}

function hideDetails() {
  closeDetails();
  discardSteps(navDepth - 1);
}

function closeDetails() {
  openSiteId = null;
  detailsPanel.hidden = true;
  siteGroups.hidden = false;
  const siteId = lastCard?.dataset.siteId;
  const card = siteId && [
    ...siteGroups.querySelectorAll<HTMLElement>('.site-details-action'),
    ...siteGroups.querySelectorAll<HTMLElement>('.site-card'),
  ].find(candidate => candidate.dataset.siteId === siteId);
  ((card ?? siteGroups.querySelectorAll<HTMLElement>('.category-card')[0]) as HTMLElement | undefined)?.focus();
}

/** @spec CLIENT-036 CLIENT-048 CLIENT-086 CLIENT-094 */
function render() {
  renderPreference();
  renderPersonalSites();
  const view = currentView();
  const showSignin = view.status === 'signedOut' || (!view.manifest && !preferenceView?.scope && view.status === 'signInRequired');
  if (showSignin) {
    settingsOpen = false;
    if (!appChooser.hidden) closeAppChooser({ returnFocus: false });
  }
  signinPanel.hidden = !showSignin;
  sitesPanel.hidden = showSignin || settingsOpen;
  settingsPanel.hidden = showSignin || !settingsOpen;
  signinTitle.textContent = view.status === 'signInRequired' ? 'Sign in again' : 'Sign in to continue';
  signinButton.disabled = signingIn;
  changeAddress.disabled = signingIn;
  if (showSignin) {
    resetHeader();
    selectedCategory = null;
    openSiteId = null;
    renderedCategoryLayout = undefined;
    discardSteps(addressFromDigitalFortress ? 1 : 0);
    return;
  }
  renderHeader();
  const categoryLayout = usesCategories(visibleSites(), browsePreference);
  const layoutChanged = renderedCategoryLayout !== undefined && renderedCategoryLayout !== categoryLayout;
  renderedCategoryLayout = categoryLayout;
  const previousCategory = selectedCategory;
  const previousSite = openSiteId;
  renderGrid();
  const detailsOpen = openSiteId !== null && renderDetails();
  siteGroups.hidden = detailsOpen;
  if (!detailsOpen) detailsPanel.hidden = true;
  discardSteps((selectedCategory !== null ? 1 : 0) + (detailsOpen ? 1 : 0) + (settingsOpen ? 1 : 0));
  if (!settingsOpen && (layoutChanged || previousSite !== openSiteId || previousCategory !== selectedCategory)) {
    if (detailsOpen) $('details-back')?.focus();
    else if (selectedCategory !== null) $('categories-back')?.focus();
    else if (!siteGroups.hidden) (siteGroups.querySelectorAll<HTMLElement>('.category-card')[0] ?? siteGroups.querySelectorAll<HTMLElement>('.site-card')[0])?.focus();
  }
}

async function refresh() {
  const startingRevision = view?.revision;
  view = { ...currentView(), status: 'refreshing' };
  render();
  const preference = refreshPreference();
  try {
    if (setView(await invoke!<SessionView>('refresh_manifest'))) showBanner(currentView().warning, { state: 'warn' });
  } catch (error) {
    if (view?.revision === startingRevision) {
      view = { ...currentView(), status: 'failed' };
      showBanner(String(error), { state: 'error' });
    }
  }
  render();
  await startNetworkChecks();
  await preference;
}

/** @spec CLIENT-015 CLIENT-034 CLIENT-035 CLIENT-036 */
async function signIn() {
  if (signingIn) return;
  signingIn = true;
  render();
  showBanner('Finish signing in with your browser…', { state: 'info', cancellable: true });
  try {
    setView(await invoke!<SessionView>('sign_in'));
    resetPreference({ keepDraft: true });
    signingIn = false;
    render();
    const { warning } = currentView();
    showBanner(warning || 'Signed in. Updating your sites…', { state: warning ? 'warn' : 'info' });
    await loadCachedPreference(preferenceEpoch);
    await startNetworkChecks();
    await refresh();
  } catch (error) {
    showBanner(String(error), { state: 'error' });
  } finally {
    signingIn = false;
    render();
  }
}

/** @spec CLIENT-021 */
async function signOut() {
  try {
    setView(await invoke!<SessionView>('sign_out'));
    resetPreference();
    liveConnection = null;
    stopNetworkChecks();
    selectedCategory = null;
    openSiteId = null;
    render();
    showBanner(currentView().warning, { state: 'warn' });
  } catch (error) {
    showBanner(String(error), { state: 'error' });
  }
}

/** @spec CLIENT-018 CLIENT-067 CLIENT-068 CLIENT-069 CLIENT-071 */
async function showDigitalFortress(origin: string, { autoSignIn = false }: { autoSignIn?: boolean } = {}) {
  if (!invoke) return;
  resetPreference();
  stopNetworkChecks();
  resetHeader();
  bootstrapView.hidden = false;
  onboardingView.hidden = true;
  digitalFortressView.hidden = true;
  signinOrigin.textContent = origin;
  platform = await invoke<string>('platform').catch(() => 'unknown');
  liveConnection = null;
  settingsOpen = false;
  try {
    setView(await invoke<SessionView>('session_startup'));
  } catch (error) {
    setLocalView({ status: 'signedOut', manifest: null, refreshedAt: null, warning: String(error) });
  }
  addressFromDigitalFortress = false;
  discardSteps(0);
  showBanner(currentView().warning, { state: 'warn' });
  render();
  bootstrapView.hidden = true;
  digitalFortressView.hidden = false;
  if (autoSignIn) {
    void signIn();
    return;
  }
  if (currentView().status !== 'signedOut') await loadCachedPreference(preferenceEpoch);
  await startNetworkChecks();
  if (currentView().status !== 'signedOut') await refresh();
}

signinButton.addEventListener('click', signIn);
headerSignin.addEventListener('click', signIn);
settingsButton.addEventListener('click', showSettings);
settingsBack.addEventListener('click', hideSettings);
bannerCancel.addEventListener('click', () => invoke!('cancel_sign_in'));
refreshButton.addEventListener('click', refresh);
connectivityAction.addEventListener('click', () => {
  if (connectivityAction.dataset.action === 'signIn') return signIn();
  if (connectivityAction.dataset.action === 'retry') return refresh();
});
/** @spec CLIENT-077 CLIENT-107 */
hideOfflineSwitch.addEventListener('change', () => {
  if (!preferenceView?.canWrite || preferenceBusy || !preferenceView.scope) return;
  scopeWarning = null;
  preferenceDraft = { scope: preferenceView.scope, value: hideOfflineSwitch.checked };
  if (view) render();
  return savePreference();
});
offlineFilterRetry.addEventListener('click', savePreference);
/** @spec CLIENT-094 */
for (const [preference, choice] of Object.entries(browseSitesChoices)) {
  choice.addEventListener('change', () => {
    if (!choice.checked) return;
    browsePreference = preference;
    try {
      window.localStorage.setItem(BROWSE_SITES_KEY, preference);
      browseSitesStatus.hidden = true;
    } catch (error) {
      browseSitesStatus.textContent = `Could not remember Browse sites: ${String(error)}`;
      browseSitesStatus.hidden = false;
    }
    if (view) render();
  });
}
try {
  const saved = window.localStorage.getItem(BROWSE_SITES_KEY);
  if (saved !== null && !Object.hasOwn(browseSitesChoices, saved)) throw new Error('Invalid Browse sites preference.');
  browsePreference = saved ?? 'automatic';
} catch (error) {
  browseSitesStatus.textContent = `Could not restore Browse sites: ${String(error)}`;
  browseSitesStatus.hidden = false;
}
for (const [preference, choice] of Object.entries(browseSitesChoices)) choice.checked = preference === browsePreference;
signoutButton.addEventListener('click', signOut);
changeAddress.addEventListener('click', () => {
  if (signingIn) return;
  resetPreference({ keepDraft: true });
  stopNetworkChecks();
  resetHeader();
  digitalFortressView.hidden = true;
  onboardingView.hidden = false;
  addressFromDigitalFortress = true;
  pushStep('address');
  $('digital-fortress-url')?.focus();
});
function closeAddress() {
  addressFromDigitalFortress = false;
  onboardingView.hidden = true;
  digitalFortressView.hidden = false;
  render();
  const epoch = preferenceEpoch;
  void loadCachedPreference(epoch).then(() => refreshPreference(epoch));
  startNetworkChecks();
  changeAddress.focus();
}

/** @spec CLIENT-028 CLIENT-049 CLIENT-072 */
window.addEventListener('popstate', event => {
  if (ignoredPops > 0) {
    ignoredPops--;
    return;
  }
  const state = event.state as StepState | null;
  navDepth = state?.depth ?? 0;
  if (!appChooser.hidden) {
    closeAppChooser({ discardHistory: false });
    return;
  }
  if (addressFromDigitalFortress && state?.step !== 'address') {
    if (!window.digitalFortressOnboarding.leave()) {
      pushStep('address');
      return;
    }
    closeAddress();
  }
  if (settingsOpen && state?.step !== 'settings') closeSettings();
  // Close steps above the restored depth; entry fields can be stale after a layout change discards a category step.
  let open = (selectedCategory !== null ? 1 : 0) + (openSiteId !== null ? 1 : 0);
  if (openSiteId !== null && open > navDepth) { closeDetails(); open--; }
  if (selectedCategory !== null && open > navDepth) closeCategory();
});

window.addEventListener('focus', async () => {
  if (privateIdleExpired()) await exitPrivateMode();
  await checkHomeNetwork();
  await refreshOpenTabs();
});
document.addEventListener('visibilitychange', async () => {
  if (document.hidden) return;
  if (privateIdleExpired()) await exitPrivateMode();
  return checkHomeNetwork();
});
for (const name of ['pointerdown', 'pointermove', 'touchstart', 'wheel', 'scroll']) {
  document.addEventListener(name, notePrivateActivity, { capture: true, passive: true });
}
brandMark.addEventListener('click', tapBrand);
document.addEventListener('keydown', event => {
  notePrivateActivity();
  if ((platform === 'linux' || platform === 'windows') && event.ctrlKey && event.shiftKey && !event.altKey && event.key.toLowerCase() === 'p') {
    event.preventDefault();
    void togglePrivateMode();
    return;
  }
  if (event.key !== 'Escape' || digitalFortressView.hidden) return;
  if (!appChooser.hidden) closeAppChooser();
  else if (settingsOpen) hideSettings();
  else if (!detailsPanel.hidden) hideDetails();
});

/** Applies a host-pushed catalog view; navigation that is no longer valid is dropped by `render`.
 * @spec CLIENT-079 CLIENT-082 CLIENT-083 */
function applyLiveView(next: SessionView | null | undefined) {
  if (view === null || view.status === 'signedOut' || !next) return;
  if (!setView(next)) return;
  if (digitalFortressView.hidden) return;
  render();
  if (next!.warning) showBanner(next.warning, { state: 'warn' });
  startNetworkChecks();
}

/** @spec CLIENT-080 */
function applyLiveConnection(state: LiveConnection) {
  liveConnection = state === 'stopped' ? null : state;
  if (view && !digitalFortressView.hidden && signinPanel.hidden) renderHeader();
}

/** Applies a host-pushed profile view; same-scope drafts are kept and `render`
 * reconciles navigation to sites that are no longer visible.
 * @spec CLIENT-121 */
function applyLiveProfile(next: ProfileView | null) {
  if (view === null || view.status === 'signedOut' || !next) return;
  // An event queued before sign-in replaced the account must not survive the epoch reset.
  if (next.session == null || next.session !== preferenceView?.session) return;
  if (!setPreference(next, preferenceEpoch)) return;
  if (digitalFortressView.hidden) return;
  render();
}

/** @spec CLIENT-119 CLIENT-121 */
function applyLiveProfileConnection(state: LiveConnection) {
  profileConnection = state === 'stopped' ? null : state;
  if (view && !digitalFortressView.hidden) renderPreference();
}

const tauriEvents = window.__TAURI__?.event;
if (tauriEvents?.listen) {
  const reportError = (error: unknown) => showBanner(String(error), { state: 'error' });
  tauriEvents.listen<unknown>('embedded-site-error', event => showBanner(String(event.payload), { state: 'error' })).catch(reportError);
  tauriEvents.listen<SessionView | null>('session-view', event => applyLiveView(event.payload)).catch(reportError);
  tauriEvents.listen<LiveConnection>('session-connection', event => applyLiveConnection(event.payload)).catch(reportError);
  tauriEvents.listen<ProfileView | null>('profile-view', event => applyLiveProfile(event.payload)).catch(reportError);
  tauriEvents.listen<LiveConnection>('profile-connection', event => applyLiveProfileConnection(event.payload)).catch(reportError);
}

window.digitalFortressApp = { showDigitalFortress };

/** @spec CLIENT-068 CLIENT-069 */
function showOnboarding(error?: unknown) {
  resetHeader();
  bootstrapView.hidden = true;
  digitalFortressView.hidden = true;
  onboardingView.hidden = false;
  if (error !== undefined) {
    const status = $('digital-fortress-status');
    status.textContent = String(error);
    status.dataset.state = 'error';
  }
}

if (invoke) {
  window.setInterval(async () => {
    if (privateIdleExpired()) await exitPrivateMode();
    await refreshOpenTabs();
  }, 500);
  invoke<string | null>('saved_digital_fortress_url').then(origin => {
    if (origin) return showDigitalFortress(origin);
    showOnboarding();
  }, showOnboarding);
} else {
  showOnboarding();
}
