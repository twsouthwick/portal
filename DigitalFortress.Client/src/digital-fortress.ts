// Signed-in experience: sign-in, refresh status, the site grid, and site details.
import 'bootstrap-icons/font/bootstrap-icons.css';
import { appsFor, composeSites, connectivityBanner, isHttpsUrl, isWebUrl, statusLine, usesCategories } from './sites.ts';
import type { PlatformApp } from './sites.ts';
import type { LiveConnection, Manifest, ProfileView, SessionView, Site, SiteApp, TabSnapshot } from './types.ts';
import { nativeHost, requireNativeHost } from './native-host.ts';
import type { ExternalKind, TabAction } from './native-host.ts';
import { renderTabStrip } from './open-tabs.ts';
import { createProfileController } from './profile-controller.ts';
import { captureCatalogFocus, restoreCatalogFocus } from './catalog-focus.ts';
import { createCatalogNavigation } from './catalog-navigation.ts';
import { createCatalogRenderer } from './catalog-renderer.ts';
import { h } from './dom.ts';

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
let tabsRefresh: Promise<void> | null = null;
let lastSnapshot: TabSnapshot | null = null;
/** Set while the catalog overview stands in for the Android viewer's tab switcher. */
let overviewFromViewer = false;

function refreshOpenTabs() {
  tabsRefresh ??= pollOpenTabs().finally(() => { tabsRefresh = null; });
  return tabsRefresh;
}

/** @spec CLIENT-126 CLIENT-129 CLIENT-130 CLIENT-131 CLIENT-144 */
async function pollOpenTabs() {
  // The header strip keeps polling while Settings is open so the private gesture sees the current viewer state.
  if (!nativeHost || tabsPolling || document.hidden || digitalFortressView.hidden) return;
  tabsPolling = true;
  const epoch = profile.epoch;
  const modeRevision = privateModeRevision;
  try {
    const snapshot = await nativeHost.getEmbeddedTabs();
    if (epoch !== profile.epoch || modeRevision !== privateModeRevision ||
      view?.status === 'signedOut' || digitalFortressView.hidden) return;
    const serialized = JSON.stringify(snapshot);
    viewerVisible = snapshot.viewerVisible === true;
    if (viewerVisible && snapshot.windowFocused !== false) notePrivateActivity();
    lastSnapshot = snapshot;
    if (serialized !== lastTabs) {
      renderTabStrip($('catalog-tabs'), snapshot, controlOpenTab, $('settings-button'), catalogOverviewChanged, overviewFromViewer);
      lastTabs = serialized;
    }
  } catch (cause) {
    showBanner(String(cause), { state: 'error' });
  } finally {
    tabsPolling = false;
  }
}

/** Opens the catalog overview in place of the Android viewer's own switcher.
 * @spec CLIENT-127 CLIENT-134 CLIENT-145 */
async function openViewerOverview() {
  if (tabsRefresh) await tabsRefresh;
  overviewFromViewer = true;
  lastTabs = '';
  await refreshOpenTabs();
  const trigger = $('catalog-tabs').querySelectorAll<HTMLButtonElement>('.open-tabs-trigger')[0];
  if (trigger && !$('catalog-tabs').hidden) await trigger.click();
  else overviewFromViewer = false;
}

/** Dismissing a viewer-opened overview returns to the website that opened it. */
async function catalogOverviewChanged(open: boolean) {
  if (open || !overviewFromViewer) return;
  overviewFromViewer = false;
  lastTabs = '';
  const selectedId = lastSnapshot?.selectedId;
  if (selectedId && lastSnapshot?.tabs.some(tab => tab.id === selectedId)) await controlOpenTab('select', selectedId);
}

async function controlOpenTab(command: TabAction, id?: string) {
  if (command === 'select' || command === 'closeAll' || command === 'catalog') {
    if (overviewFromViewer) lastTabs = '';
    overviewFromViewer = false;
  }
  // The catalog overview is already over the catalog; only the viewer-opened one offers Catalog.
  if (command === 'catalog') return true;
  if (!nativeHost || tabsBusy) return false;
  tabsBusy = true;
  try {
    await nativeHost.controlTab(command, id);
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
const navigation = createCatalogNavigation(window.history, () => $('catalog-tabs').id);
const detailsPanel = $('site-details');
const appChooser = $('app-chooser');
const settingsButton = $('settings-button');
const settingsPanel = $('settings-panel');
const headerBack = $<HTMLButtonElement>('header-back');
const settingsOrigin = $('settings-origin');
const browseSitesStatus = $('browse-sites-status');
const browseSitesChoices: Record<string, HTMLInputElement> = {
  automatic: $<HTMLInputElement>('browse-sites-automatic'),
  categories: $<HTMLInputElement>('browse-sites-categories'),
  all: $<HTMLInputElement>('browse-sites-all'),
};
const BROWSE_SITES_KEY = 'browseSites';

let platform = 'unknown';
let view: SessionView | null = null;
let selectedCategory: string | null = null;
let openSiteId: string | null = null;
let signingIn = false;
let lastCard: HTMLElement | null = null;
let addressFromDigitalFortress = false;
let homeNetwork = false;
let homeNetworkResult: boolean | null = null;
let networkTimer: number | null = null;
let networkSequence = 0;
let liveConnection: LiveConnection | null = null;
let browsePreference = 'automatic';
let latestViewRevision = -1;
/** Revision of the host state that supplied the current private-mode flag. */
let privateModeRevision = -1;
let settingsOpen = false;
let pendingSiteId: string | null = null;
let renderedCategoryLayout: boolean | undefined;
/** Records a navigation step so platform back (Android's WebView `goBack`) returns to it. */
function pushStep(step: import('./catalog-navigation.ts').CatalogStep) {
  navigation.push({ step, category: selectedCategory, siteId: openSiteId });
}

/** Drops history entries for steps that no longer exist without re-applying them. */
// @spec CLIENT-049 CLIENT-083
function discardSteps(depth: number) {
  navigation.discard(depth);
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
    const matches = await requireNativeHost().homeNetworkStatus(manifest.homeNetworkCidrs ?? null);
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

let bannerRetry: (() => Promise<void>) | undefined;

function showBanner(message: string | null | undefined, { state = 'info', cancellable = false, retry }: {
  state?: string; cancellable?: boolean; retry?: () => Promise<void>;
} = {}) {
  banner.hidden = !message;
  bannerText.textContent = message ?? '';
  banner.dataset.state = state;
  bannerRetry = retry;
  bannerCancel.hidden = !cancellable && !retry;
  bannerCancel.textContent = retry ? 'Retry preview protection' : 'Cancel';
}

/** @spec CLIENT-046 CLIENT-076 */
async function openExternal(url: string, kind: ExternalKind, site?: Site) {
  if (site?.isAvailable === false) return;
  const modeRevision = privateModeRevision;
  try {
    if (site?.source === 'personal') {
      await requireNativeHost().openSiteInBrowser(site.id);
      return;
    }
    await requireNativeHost().openExternal({ url, kind });
  } catch (error) {
    if (modeRevision !== privateModeRevision) return;
    showBanner(String(error), { state: 'error' });
  }
}

/** @spec CLIENT-050 CLIENT-076 */
async function openSiteInApp(siteId: string) {
  if (!visibleSites().some(site => site.id === siteId && site.isAvailable !== false)) return;
  const modeRevision = privateModeRevision;
  try {
    await requireNativeHost().openSiteInApp(siteId);
  } catch (error) {
    if (modeRevision !== privateModeRevision) return;
    showBanner(String(error), { state: 'error' });
  }
}

/** @spec CLIENT-091 */
async function openSiteInBrowser(siteId: string) {
  if (!visibleSites().some(site => site.id === siteId && site.isAvailable !== false)) return;
  const modeRevision = privateModeRevision;
  try {
    await requireNativeHost().openSiteInBrowser(siteId);
  } catch (error) {
    if (modeRevision !== privateModeRevision) return;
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
  const modeRevision = privateModeRevision;
  try {
    await requireNativeHost().launchSiteApp({
      siteId: site.id, appName: currentApp.name, store: currentApp.store,
      scheme: currentApp.scheme, storeId: currentApp.storeId,
    });
  } catch (error) {
    if (modeRevision !== privateModeRevision) return;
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
  renderHeaderBack();
  if (!headerBack.hidden) {
    headerBack.focus();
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
  if (discardHistory && wasOpen) discardSteps(navigation.depth - 1);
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
  headerSignin.hidden = view.status !== 'signInRequired' && profile.view?.status !== 'signInRequired';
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
  headerBack.focus();
  resetScroll();
}

function hideSettings() {
  discardSteps(navigation.depth - 1);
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
let previewReleasePending = false;

/** @spec CLIENT-149 */
async function finishPrivatePreview() {
  if (platform !== 'android' || privateMode() || !previewReleasePending) return;
  const revision = privateModeRevision;
  try {
    await requireNativeHost().finishPrivatePreview(revision);
    if (revision === privateModeRevision) {
      previewReleasePending = false;
      if (bannerRetry) showBanner(null);
    }
  } catch (cause) {
    showBanner(`${String(cause)} Retry or use Refresh to release preview protection.`, {
      state: 'error', retry: finishPrivatePreview,
    });
  }
}

// @spec CLIENT-138 CLIENT-140
privateLabel.addEventListener('click', async () => {
  if (!privateMode()) return;
  await exitPrivateMode();
  if (!privateMode()) brandMark.focus();
});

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
  if (!nativeHost || !view || view.status === 'signedOut' || addressFromDigitalFortress) return false;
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
    previewReleasePending = platform === 'android';
    const enabled = applyPrivateModeChange(await requireNativeHost().setPrivateMode(true));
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
    applyPrivateModeChange(await requireNativeHost().setPrivateMode(false));
    if (!appChooser.hidden) closeAppChooser({ returnFocus: false });
    settingsOpen = false;
    selectedCategory = null;
    openSiteId = null;
    discardSteps(0);
    lastTabs = '';
    lastSnapshot = null;
    overviewFromViewer = false;
    $('catalog-tabs').replaceChildren();
    $('catalog-tabs').hidden = true;
    showBanner(null);
    render();
    privateStatus.textContent = 'Private mode off';
    await finishPrivatePreview();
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
  return composeSites(view?.manifest?.sites, profile.view?.sites).filter(site =>
    (!site.isInternal || homeNetwork) && (!profile.hideOffline || site.isAvailable !== false)
    && (!site.isPrivate || privateMode()));
}

/** @spec CLIENT-048 CLIENT-049 */
function showCategory(category: string) {
  selectedCategory = category;
  openSiteId = null;
  catalog.renderGrid();
  renderHeaderBack();
  pushStep('category');
  headerBack.focus();
  resetScroll();
}

function hideCategory() {
  closeCategory();
  discardSteps(navigation.depth - 1);
}

function closeCategory() {
  const category = selectedCategory;
  selectedCategory = null;
  catalog.renderGrid();
  renderHeaderBack();
  Array.from(siteGroups.querySelectorAll<HTMLElement>('.category-card')).find(card => card.dataset.category === category)?.focus();
}

function resetScroll() {
  document.querySelector?.('.app-content')?.scrollTo?.(0, 0);
}

function showDetails(siteId: string, card: HTMLElement) {
  openSiteId = siteId;
  lastCard = card;
  if (catalog.renderDetails()) {
    pushStep('details');
    siteGroups.hidden = true;
    renderHeaderBack();
    headerBack.focus();
    resetScroll();
  }
}

function hideDetails() {
  closeDetails();
  discardSteps(navigation.depth - 1);
}

function closeDetails() {
  openSiteId = null;
  detailsPanel.hidden = true;
  siteGroups.hidden = false;
  renderHeaderBack();
  const siteId = lastCard?.dataset.siteId;
  const card = siteId && [
    ...siteGroups.querySelectorAll<HTMLElement>('.site-details-action'),
    ...siteGroups.querySelectorAll<HTMLElement>('.site-card'),
  ].find(candidate => candidate.dataset.siteId === siteId);
  ((card ?? siteGroups.querySelectorAll<HTMLElement>('.category-card')[0]) as HTMLElement | undefined)?.focus();
}

/** One header Back for Settings, site details, and a category's list.
 * @spec CLIENT-048 CLIENT-086 CLIENT-144 */
function renderHeaderBack() {
  headerBack.hidden = !settingsOpen && detailsPanel.hidden && selectedCategory === null;
}

function goBack() {
  if (settingsOpen) hideSettings();
  else if (!detailsPanel.hidden) hideDetails();
  else if (selectedCategory !== null) hideCategory();
}

const catalog = createCatalogRenderer({
  siteGroups,
  detailsPanel,
  appChooser,
  getView: currentView,
  getSites: visibleSites,
  getBrowsePreference: () => browsePreference,
  getPlatform: () => platform,
  getSelectedCategory: () => selectedCategory,
  setSelectedCategory: category => { selectedCategory = category; },
  getOpenSiteId: () => openSiteId,
  setOpenSiteId: siteId => { openSiteId = siteId; },
  getPendingSiteId: () => pendingSiteId,
  closeAppChooser,
  restoreLaunchFocus,
  launchSite,
  showCategory,
  hideCategory,
  showDetails,
  hideDetails,
  openExternal,
  openSiteInApp,
  openRegisteredApp,
});

/** @spec CLIENT-036 CLIENT-048 CLIENT-086 CLIENT-094 */
function render() {
  const catalogFocus = captureCatalogFocus([siteGroups, detailsPanel]);
  const backFocused = document.activeElement === headerBack;
  profile.renderPreference();
  profile.renderPersonalSites();
  const view = currentView();
  const showSignin = view.status === 'signedOut' || (!view.manifest && !profile.view?.scope && view.status === 'signInRequired');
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
  catalog.renderGrid();
  const detailsOpen = openSiteId !== null && catalog.renderDetails();
  siteGroups.hidden = detailsOpen;
  if (!detailsOpen) detailsPanel.hidden = true;
  renderHeaderBack();
  discardSteps((selectedCategory !== null ? 1 : 0) + (detailsOpen ? 1 : 0) + (settingsOpen ? 1 : 0));
  if (!settingsOpen && (layoutChanged || previousSite !== openSiteId || previousCategory !== selectedCategory)) {
    if (detailsOpen || selectedCategory !== null) headerBack.focus();
    else if (!siteGroups.hidden) (siteGroups.querySelectorAll<HTMLElement>('.category-card')[0] ?? siteGroups.querySelectorAll<HTMLElement>('.site-card')[0])?.focus();
  } else if (!settingsOpen && catalogFocus) restoreCatalogFocus(catalogFocus, [siteGroups, detailsPanel], headerBack);
  else if (!settingsOpen && backFocused && headerBack.hidden) restoreLaunchFocus(null);
}

const profile = createProfileController({
  getSessionView: () => view,
  isSettingsOpen: () => settingsOpen,
  isSigningIn: () => signingIn,
  isClientVisible: () => !digitalFortressView.hidden,
  renderApp: render,
  resetScroll,
});

async function refresh() {
  const startingRevision = view?.revision;
  view = { ...currentView(), status: 'refreshing' };
  render();
  const preference = profile.refreshPreference();
  try {
    if (setView(await requireNativeHost().refreshManifest())) showBanner(currentView().warning, { state: 'warn' });
  } catch (error) {
    if (view?.revision === startingRevision) {
      view = { ...currentView(), status: 'failed' };
      showBanner(String(error), { state: 'error' });
    }
  }
  render();
  await startNetworkChecks();
  await preference;
  await finishPrivatePreview();
}

/** @spec CLIENT-015 CLIENT-034 CLIENT-035 CLIENT-036 */
async function signIn() {
  if (signingIn) return;
  signingIn = true;
  render();
  showBanner('Finish signing in with your browser…', { state: 'info', cancellable: true });
  try {
    setView(await requireNativeHost().signIn());
    profile.reset({ keepDraft: true });
    signingIn = false;
    render();
    const { warning } = currentView();
    showBanner(warning || 'Signed in. Updating your sites…', { state: warning ? 'warn' : 'info' });
    await profile.loadCachedPreference(profile.epoch);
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
    setView(await requireNativeHost().signOut());
    profile.reset();
    liveConnection = null;
    stopNetworkChecks();
    selectedCategory = null;
    openSiteId = null;
    render();
    showBanner(currentView().warning, { state: 'warn' });
    previewReleasePending = platform === 'android';
    await finishPrivatePreview();
  } catch (error) {
    showBanner(String(error), { state: 'error' });
  }
}

/** @spec CLIENT-018 CLIENT-067 CLIENT-068 CLIENT-069 CLIENT-071 */
async function showDigitalFortress(origin: string, { autoSignIn = false }: { autoSignIn?: boolean } = {}) {
  if (!nativeHost) return;
  profile.reset();
  stopNetworkChecks();
  resetHeader();
  bootstrapView.hidden = false;
  onboardingView.hidden = true;
  digitalFortressView.hidden = true;
  signinOrigin.textContent = origin;
  platform = await nativeHost.platform().catch(() => 'unknown');
  liveConnection = null;
  settingsOpen = false;
  try {
    setView(await nativeHost.sessionStartup());
  } catch (error) {
    setLocalView({ status: 'signedOut', manifest: null, refreshedAt: null, warning: String(error) });
  }
  addressFromDigitalFortress = false;
  discardSteps(0);
  showBanner(currentView().warning, { state: 'warn' });
  render();
  bootstrapView.hidden = true;
  digitalFortressView.hidden = false;
  previewReleasePending = platform === 'android';
  await finishPrivatePreview();
  if (autoSignIn) {
    void signIn();
    return;
  }
  if (currentView().status !== 'signedOut') await profile.loadCachedPreference(profile.epoch);
  await startNetworkChecks();
  if (currentView().status !== 'signedOut') await refresh();
}

signinButton.addEventListener('click', signIn);
headerSignin.addEventListener('click', signIn);
settingsButton.addEventListener('click', showSettings);
headerBack.addEventListener('click', goBack);
bannerCancel.addEventListener('click', () => {
  if (bannerRetry) void bannerRetry();
  else void nativeHost?.cancelSignIn();
});
refreshButton.addEventListener('click', refresh);
connectivityAction.addEventListener('click', () => {
  if (connectivityAction.dataset.action === 'signIn') return signIn();
  if (connectivityAction.dataset.action === 'retry') return refresh();
});
/** @spec CLIENT-077 CLIENT-107 */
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
  profile.reset({ keepDraft: true });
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
  const epoch = profile.epoch;
  void profile.loadCachedPreference(epoch).then(() => profile.refreshPreference(epoch));
  startNetworkChecks();
  changeAddress.focus();
}

/** @spec CLIENT-028 CLIENT-049 CLIENT-072 */
window.addEventListener('popstate', event => {
  const popped = navigation.consumePop(event.state);
  if (popped.ignored) return;
  const state = popped.state;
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
  if (openSiteId !== null && open > navigation.depth) { closeDetails(); open--; }
  if (selectedCategory !== null && open > navigation.depth) closeCategory();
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
  if (!profile.applyLiveProfile(next)) return;
  if (digitalFortressView.hidden) return;
  render();
}

/** @spec CLIENT-119 CLIENT-121 */
function applyLiveProfileConnection(state: LiveConnection) {
  profile.setConnection(state);
}

if (nativeHost) {
  const reportError = (error: unknown) => showBanner(String(error), { state: 'error' });
  nativeHost.listen('embedded-site-error', error => showBanner(error, { state: 'error' })).catch(reportError);
  nativeHost.listen('session-view', applyLiveView).catch(reportError);
  nativeHost.listen('session-connection', applyLiveConnection).catch(reportError);
  nativeHost.listen('profile-view', applyLiveProfile).catch(reportError);
  nativeHost.listen('profile-connection', applyLiveProfileConnection).catch(reportError);
  nativeHost.listen('tab-overview-requested', () => { openViewerOverview().catch(reportError); }).catch(reportError);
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

if (nativeHost) {
  window.setInterval(async () => {
    if (privateIdleExpired()) await exitPrivateMode();
    await refreshOpenTabs();
  }, 500);
  nativeHost.savedDigitalFortressUrl().then(origin => {
    if (origin) return showDigitalFortress(origin);
    showOnboarding();
  }, showOnboarding);
} else {
  showOnboarding();
}
