import { categoriesForSave } from './sites.ts';
import { requireNativeHost } from './native-host.ts';
import type { LiveConnection, PersonalSite, ProfileView, SessionView } from './types.ts';

const HIDE_OFFLINE_KEY = 'hideOfflineApps';
const MIGRATION_KEY = 'hideOfflineApps.accountMigration.v1';

interface PreferenceDraft {
  scope: string | null;
  value: boolean;
  error?: string | null;
}

interface PersonalDraft {
  scope: string | null;
  id: string | null;
  deleting: boolean;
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

interface PersonalEntry {
  id: string;
  site: PersonalSite;
}

interface ProfileControllerOptions {
  getSessionView(): SessionView | null;
  isSettingsOpen(): boolean;
  isSigningIn(): boolean;
  isClientVisible(): boolean;
  renderApp(): void;
  resetScroll(): void;
}

export function createProfileController(options: ProfileControllerOptions) {
  const $ = <T extends HTMLElement = HTMLElement>(id: string) => document.getElementById(id) as T;
  const hideOfflineSwitch = $<HTMLInputElement>('hide-offline-apps');
  const offlineFilterStatus = $('offline-filter-status');
  const offlineFilterRetry = $<HTMLButtonElement>('offline-filter-retry');
  const personalFields = Object.fromEntries((['name', 'url', 'description', 'icon', 'categories'] as const)
    .map(key => [key, $<HTMLInputElement>(`personal-${key}`)])) as Record<keyof PersonalSite, HTMLInputElement>;
  const personalSiteList = $('personal-site-list');
  let view: ProfileView | null = null;
  let revision = -1;
  let epoch = 0;
  let busy = false;
  let refreshPending = false;
  let draft: PreferenceDraft | null = null;
  let connection: LiveConnection | null = null;
  let migrationError: string | null = null;
  let scopeWarning: string | null = null;
  let personalDraft: PersonalDraft | null = null;

  function clearPersonalDraft() {
    personalDraft = null;
    for (const field of Object.values(personalFields)) field.value = '';
    $('personal-editor').hidden = true;
    $('personal-delete').hidden = true;
    $('personal-cancel').hidden = true;
  }

  /** @spec CLIENT-113 CLIENT-114 */
  function editPersonalSite(entry: PersonalEntry | null = null, deleting = false) {
    if (!options.isSettingsOpen() || personalDraft || busy || options.isSigningIn() || !view?.canWrite) return;
    const id = entry?.id ?? null;
    personalDraft = {
      scope: view.scope ?? null,
      id,
      deleting,
      confirmed: true,
      categories: entry?.site.categories ?? [],
      basis: id ? view.sites?.[id] ?? null : null,
      error: null,
    };
    for (const [key, field] of Object.entries(personalFields)) {
      field.value = key === 'categories'
        ? (entry?.site.categories ?? []).join(', ')
        : String(entry?.site[key as keyof PersonalSite] ?? '');
    }
    $('personal-title').textContent = entry ? `Edit ${entry.site.name}` : 'Add personal site';
    $('personal-editor').hidden = deleting;
    $('personal-delete').hidden = !deleting;
    $('personal-cancel').hidden = false;
    options.renderApp();
    (deleting ? $('personal-confirm-delete') : personalFields.name).focus();
    options.resetScroll();
  }

  /** @spec CLIENT-110 CLIENT-113 CLIENT-114 */
  function renderPersonalSites() {
    const disabled = options.isSigningIn() || busy || !view?.canWrite;
    $<HTMLButtonElement>('personal-add').disabled = disabled || !!personalDraft;
    $<HTMLButtonElement>('personal-save').disabled = disabled;
    $<HTMLButtonElement>('personal-confirm-delete').disabled = disabled;
    $<HTMLButtonElement>('personal-cancel').disabled = busy;
    for (const field of Object.values(personalFields)) field.disabled = disabled;
    const messages: string[] = [];
    if (personalDraft) messages.push('Unsaved personal-site changes.');
    if (!view?.canWrite) messages.push('Personal sites are read-only. Connect, sign in and Refresh before making changes.');
    if (view?.status === 'stale') messages.push('Last saved personal sites are stale.');
    if (view?.error) messages.push(view.error);
    if (personalDraft?.error) messages.push(personalDraft.error);
    if (scopeWarning) messages.push(scopeWarning);
    $('personal-status').textContent = messages.join(' ');
    $('personal-status').hidden = !messages.length;
    const focused = ['edit', 'delete'].flatMap(action =>
      Array.from(personalSiteList.querySelectorAll<HTMLElement>(`.personal-${action}-action`))
        .filter(button => button === document.activeElement)
        .map(button => ({ action, id: button.dataset.personalId })));
    const entries = Object.entries(view?.sites ?? {});
    personalSiteList.replaceChildren(...entries.map(([id, site]) => {
      const item = document.createElement('li');
      item.className = 'personal-site-item';
      const name = document.createElement('span');
      name.className = 'personal-site-name';
      name.textContent = site.name;
      const actions = document.createElement('div');
      actions.className = 'personal-site-actions';
      const edit = document.createElement('button');
      edit.className = 'chip-button personal-edit-action';
      edit.type = 'button';
      edit.disabled = disabled || !!personalDraft;
      edit.dataset.personalId = id;
      edit.setAttribute('aria-label', `Edit ${site.name}`);
      edit.textContent = 'Edit';
      edit.addEventListener('click', () => editPersonalSite({ id, site }));
      const remove = document.createElement('button');
      remove.className = 'chip-button personal-delete-action';
      remove.type = 'button';
      remove.disabled = disabled || !!personalDraft;
      remove.dataset.personalId = id;
      remove.setAttribute('aria-label', `Delete ${site.name}`);
      remove.textContent = 'Delete';
      remove.addEventListener('click', () => editPersonalSite({ id, site }, true));
      actions.append(edit, remove);
      item.append(name, actions);
      return item;
    }));
    if (focused[0]) {
      const { action, id } = focused[0];
      Array.from(personalSiteList.querySelectorAll<HTMLButtonElement>(`.personal-${action}-action`))
        .find(button => button.dataset.personalId === id && !button.disabled)?.focus();
    }
  }

  /** A failed or conflicting save explanation stays with its draft so later profile views cannot clear it.
   * @spec CLIENT-121 */
  function keepOutcomeOnDraft(target: { error?: string | null }, result: ProfileView, accepted: boolean) {
    target.error = result.error ?? null;
    if (accepted && target.error && view?.error === target.error) view = { ...view, error: null };
  }

  /** @spec CLIENT-113 CLIENT-114 CLIENT-108 */
  async function savePersonalSite() {
    const target = personalDraft;
    const operationEpoch = epoch;
    if (!target || busy || !view?.canWrite || target.scope !== view.scope) return;
    const fields: Partial<PersonalSite> | null = target.deleting ? null : {
      name: personalFields.name.value,
      url: personalFields.url.value,
      ...(personalFields.description.value.trim() ? { description: personalFields.description.value } : {}),
      ...(personalFields.icon.value.trim() ? { icon: personalFields.icon.value } : {}),
      ...(personalFields.categories.value.trim()
        ? { categories: categoriesForSave(personalFields.categories.value, target.categories) }
        : {}),
    };
    busy = true;
    target.error = null;
    options.renderApp();
    try {
      const result = await requireNativeHost().savePersonalSite({
        scope: target.scope,
        id: target.id,
        expected: target.basis,
        fields,
      });
      const accepted = setPreference(result, operationEpoch);
      if (operationEpoch === epoch && personalDraft === target && result?.scope === target.scope) {
        if (result.outcome === 'saved') clearPersonalDraft();
        else {
          if (result.outcome === 'conflict' && target.id) target.basis = view?.sites?.[target.id] ?? null;
          keepOutcomeOnDraft(target, result, accepted);
        }
      }
    } catch (error) {
      if (operationEpoch === epoch) {
        view = {
          ...view!,
          status: 'stale',
          canWrite: false,
          error: `Personal-site changes are not saved. Refresh and review before retrying. ${String(error)}`,
        };
      }
    } finally {
      finishPreferenceOperation(operationEpoch);
    }
  }

  function reset({ keepDraft = false } = {}) {
    epoch++;
    view = null;
    revision = -1;
    busy = false;
    refreshPending = false;
    connection = null;
    migrationError = null;
    scopeWarning = null;
    if (!keepDraft) draft = null;
    if (!keepDraft) clearPersonalDraft();
    else if (personalDraft) personalDraft.confirmed = false;
    hideOfflineSwitch.checked = false;
    hideOfflineSwitch.disabled = true;
  }

  function setPreference(next: ProfileView | null | undefined, targetEpoch: number): boolean {
    if (targetEpoch !== epoch || !next || !Number.isSafeInteger(next.revision) || next.revision! <= revision) return false;
    revision = next.revision!;
    if (personalDraft && next.scope !== personalDraft.scope) {
      if (next.scope || next.status === 'signedOut' || (!personalDraft.confirmed && next.status !== 'loading')) {
        clearPersonalDraft();
        scopeWarning = 'The account or instance changed or could not be confirmed; the previous personal-site draft was discarded.';
      }
    } else if (personalDraft) {
      personalDraft.confirmed = true;
    }
    if (draft && next.scope && draft.scope !== next.scope) {
      draft = null;
      scopeWarning = 'The account or instance changed; the previous unsaved preference was not transferred.';
    }
    if (next.session == null && next.status !== 'signedOut' && view?.session != null) {
      next = { ...next, session: view.session };
    }
    view = next;
    return true;
  }

  /** @spec CLIENT-110 CLIENT-107 CLIENT-109 CLIENT-121 */
  function renderPreference() {
    const currentDraft = draft?.scope === view?.scope ? draft : null;
    hideOfflineSwitch.checked = currentDraft?.value ?? view?.hideOfflineApps ?? false;
    hideOfflineSwitch.disabled = options.isSigningIn() || busy || !view?.canWrite;
    const messages: string[] = [];
    if (currentDraft) messages.push(`Unsaved choice. Last saved: ${view?.hideOfflineApps ? 'On' : 'Off'}.`);
    if (view?.status === 'stale') messages.push('Account preference is stale. Connect and refresh before editing.');
    else if (view?.status === 'signInRequired') messages.push('Sign in again to edit your account preference.');
    else if (view?.status === 'loading') messages.push('Loading your account preference.');
    if (view?.error) messages.push(view.error);
    if (currentDraft?.error) messages.push(currentDraft.error);
    if (connection === 'reconnecting') {
      messages.push('Personal customizations may not update automatically until the connection recovers.');
    }
    if (migrationError) messages.push(migrationError);
    if (scopeWarning) messages.push(scopeWarning);
    offlineFilterStatus.textContent = messages.join(' ');
    offlineFilterStatus.hidden = messages.length === 0;
    offlineFilterRetry.hidden = !currentDraft || !view?.canWrite;
    offlineFilterRetry.disabled = busy || options.isSigningIn();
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

  async function loadCachedPreference(targetEpoch = epoch) {
    try {
      setPreference(await requireNativeHost().profileStartup(), targetEpoch);
    } catch (error) {
      if (targetEpoch === epoch) migrationError = `Could not restore the account preference: ${String(error)}`;
    }
    if (targetEpoch === epoch && options.getSessionView()) options.renderApp();
  }

  function finishPreferenceOperation(targetEpoch: number) {
    if (targetEpoch !== epoch) return;
    busy = false;
    if (refreshPending) {
      refreshPending = false;
      void refreshPreference(targetEpoch);
    } else if (options.getSessionView()) {
      options.renderApp();
    }
  }

  /** @spec CLIENT-111 CLIENT-108 CLIENT-109 */
  async function refreshPreference(targetEpoch = epoch) {
    if (targetEpoch !== epoch) return;
    if (busy) {
      refreshPending = true;
      return;
    }
    busy = true;
    if (options.getSessionView()) options.renderApp();
    let profileLoaded = false;
    let migrationPending = false;
    try {
      const loaded = await requireNativeHost().refreshProfile();
      const current = setPreference(loaded, targetEpoch) ? loaded
        : targetEpoch === epoch && view?.scope === loaded.scope ? view : null;
      if (!current || current.status !== 'upToDate' || !current.canWrite || !current.scope) return;
      profileLoaded = true;
      const entry = claimMigration(current.scope);
      if (!entry) {
        migrationError = null;
        return;
      }
      migrationPending = true;
      const result = await requireNativeHost().migrateHideOfflineApps({
        scope: entry.scope,
        id: entry.id,
        value: entry.value,
      });
      migrationPending = false;
      setPreference(result, targetEpoch);
      if (targetEpoch !== epoch) return;
      if (result.scope === entry.scope && (result.outcome === 'imported' || result.outcome === 'skipped')) {
        completeMigration(entry);
        migrationError = null;
      } else {
        migrationError = `Legacy preference migration could not finish. Refresh to retry. ${result.error ?? ''}`.trim();
      }
    } catch (error) {
      if (targetEpoch === epoch) {
        if ((!profileLoaded || migrationPending) && view) {
          view = { ...view, status: 'stale', canWrite: false };
        }
        migrationError = `Legacy preference migration or profile refresh failed. Refresh to retry. ${String(error)}`;
      }
    } finally {
      finishPreferenceOperation(targetEpoch);
    }
  }

  /** @spec CLIENT-107 CLIENT-108 CLIENT-109 */
  async function savePreference() {
    const target = draft;
    const targetEpoch = epoch;
    if (!target || busy || !view?.canWrite || view.scope !== target.scope) return;
    busy = true;
    target.error = null;
    if (options.getSessionView()) options.renderApp();
    try {
      const result = await requireNativeHost().saveHideOfflineApps({ scope: target.scope!, value: target.value });
      const accepted = setPreference(result, targetEpoch);
      if (targetEpoch === epoch && draft === target && result?.scope === target.scope) {
        if (result.outcome === 'saved') draft = null;
        else keepOutcomeOnDraft(target, result, accepted);
      }
    } catch (error) {
      if (targetEpoch === epoch && view) {
        view = { ...view, status: 'stale', canWrite: false, error: `Could not save your preference: ${String(error)}` };
      }
    } finally {
      finishPreferenceOperation(targetEpoch);
    }
  }

  /** @spec CLIENT-121 */
  function applyLiveProfile(next: ProfileView | null) {
    const session = options.getSessionView();
    if (!session || session.status === 'signedOut' || !next) return false;
    if (next.session == null || next.session !== view?.session) return false;
    return setPreference(next, epoch);
  }

  function setConnection(state: LiveConnection) {
    connection = state === 'stopped' ? null : state;
    if (options.getSessionView() && options.isClientVisible()) renderPreference();
  }

  $('personal-add').addEventListener('click', () => editPersonalSite());
  $('personal-save').addEventListener('click', savePersonalSite);
  $('personal-confirm-delete').addEventListener('click', savePersonalSite);
  $('personal-cancel').addEventListener('click', () => {
    clearPersonalDraft();
    options.renderApp();
    $('personal-add').focus();
  });

  hideOfflineSwitch.addEventListener('change', () => {
    if (!view?.canWrite || busy || !view.scope) return;
    scopeWarning = null;
    draft = { scope: view.scope, value: hideOfflineSwitch.checked };
    if (options.getSessionView()) options.renderApp();
    return savePreference();
  });
  offlineFilterRetry.addEventListener('click', savePreference);

  return {
    get view() { return view; },
    get epoch() { return epoch; },
    get busy() { return busy; },
    get hideOffline() { return draft && draft.scope === view?.scope ? draft.value : view?.hideOfflineApps ?? false; },
    reset,
    setPreference,
    loadCachedPreference,
    refreshPreference,
    savePreference,
    renderPreference,
    renderPersonalSites,
    applyLiveProfile,
    setConnection,
  };
}
