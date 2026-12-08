import type {
  CheckResult,
  FrameInfo,
  LiveConnection,
  LoadState,
  PersonalSite,
  ProfileView,
  SessionView,
  TabSnapshot,
} from './types.ts';

export type TabAction = 'select' | 'close' | 'closeAll' | 'catalog' | 'save' | 'restore';
export type ExternalKind = 'web' | 'app';

export interface HostEvents {
  'embedded-site-error': string;
  'embedded-title': string | null;
  'embedded-loading': LoadState;
  'session-view': SessionView | null;
  'session-connection': LiveConnection;
  'profile-view': ProfileView | null;
  'profile-connection': LiveConnection;
  'tab-overview-requested': null;
}

export interface NativeHost {
  checkDigitalFortressUrl(input: string): Promise<CheckResult>;
  saveDigitalFortressUrl(origin: string): Promise<string>;
  appVersion(): Promise<string>;
  savedDigitalFortressUrl(): Promise<string | null>;
  savedDigitalFortressVersion(): Promise<string | null>;
  platform(): Promise<string>;
  sessionStartup(): Promise<SessionView>;
  refreshManifest(): Promise<SessionView>;
  signIn(): Promise<SessionView>;
  cancelSignIn(): Promise<void>;
  signOut(): Promise<SessionView>;
  profileStartup(): Promise<ProfileView>;
  refreshProfile(): Promise<ProfileView>;
  savePersonalSite(input: {
    scope: string | null;
    id: string | null;
    expected: PersonalSite | null;
    fields: Partial<PersonalSite> | null;
  }): Promise<ProfileView>;
  saveHideOfflineApps(input: { scope: string; value: boolean }): Promise<ProfileView>;
  migrateHideOfflineApps(input: { scope: string; id: string; value: boolean }): Promise<ProfileView>;
  homeNetworkStatus(homeNetworkCidrs: string[] | null): Promise<boolean>;
  openExternal(input: { url: string; kind: ExternalKind }): Promise<void>;
  openSiteInApp(siteId: string): Promise<void>;
  openSiteInBrowser(siteId: string): Promise<void>;
  launchSiteApp(input: {
    siteId: string;
    appName: string;
    store: string;
    scheme: string;
    storeId: string;
  }): Promise<void>;
  setPrivateMode(enabled: boolean): Promise<{ revision: number; privateMode: boolean }>;
  finishPrivatePreview(revision: number): Promise<void>;
  getEmbeddedTabs(): Promise<TabSnapshot>;
  controlTab(action: TabAction, siteId?: string): Promise<void>;
  embeddedFrameInfo(): Promise<FrameInfo>;
  resizeEmbeddedSite(top: number): Promise<void>;
  embeddedSiteBack(): Promise<void>;
  embeddedSiteHome(): Promise<void>;
  embeddedSiteRefresh(): Promise<void>;
  closeEmbeddedSite(): Promise<void>;
  setEmbeddedOverview(open: boolean): Promise<void>;
  listen<K extends keyof HostEvents>(
    event: K,
    handler: (payload: HostEvents[K]) => void,
  ): Promise<() => void>;
}

function createNativeHost(tauri: NonNullable<Window['__TAURI__']>): NativeHost {
  const { invoke } = tauri.core;
  return {
    checkDigitalFortressUrl: input => invoke<CheckResult>('check_digital_fortress_url', { input }),
    saveDigitalFortressUrl: origin => invoke<string>('save_digital_fortress_url', { origin }),
    appVersion: () => invoke<string>('app_version'),
    savedDigitalFortressUrl: () => invoke<string | null>('saved_digital_fortress_url'),
    savedDigitalFortressVersion: () => invoke<string | null>('saved_digital_fortress_version'),
    platform: () => invoke<string>('platform'),
    sessionStartup: () => invoke<SessionView>('session_startup'),
    refreshManifest: () => invoke<SessionView>('refresh_manifest'),
    signIn: () => invoke<SessionView>('sign_in'),
    cancelSignIn: () => invoke<void>('cancel_sign_in'),
    signOut: () => invoke<SessionView>('sign_out'),
    profileStartup: () => invoke<ProfileView>('profile_startup'),
    refreshProfile: () => invoke<ProfileView>('refresh_profile'),
    savePersonalSite: input => invoke<ProfileView>('save_personal_site', { ...input }),
    saveHideOfflineApps: input => invoke<ProfileView>('save_hide_offline_apps', { ...input }),
    migrateHideOfflineApps: input => invoke<ProfileView>('migrate_hide_offline_apps', { ...input }),
    homeNetworkStatus: homeNetworkCidrs => invoke<boolean>('home_network_status', { homeNetworkCidrs }),
    openExternal: input => invoke<void>('open_external', { ...input }),
    openSiteInApp: siteId => invoke<void>('open_site_in_app', { siteId }),
    openSiteInBrowser: siteId => invoke<void>('open_site_in_browser', { siteId }),
    launchSiteApp: input => invoke<void>('launch_site_app', { ...input }),
    setPrivateMode: enabled => invoke<{ revision: number; privateMode: boolean }>('set_private_mode', { enabled }),
    finishPrivatePreview: revision => invoke<void>('finish_private_preview', { revision }),
    getEmbeddedTabs: () => invoke<TabSnapshot>('get_embedded_tabs'),
    async controlTab(action, siteId) {
      switch (action) {
        case 'select':
          if (!siteId) throw new Error('A site identity is required to select a tab.');
          await invoke<void>('select_embedded_tab', { siteId });
          return;
        case 'close':
          if (!siteId) throw new Error('A site identity is required to close a tab.');
          await invoke<void>('close_embedded_tab', { siteId });
          return;
        case 'closeAll':
          await invoke<void>('close_all_embedded_tabs');
          return;
        case 'catalog':
          await invoke<void>('embedded_site_catalog');
          return;
        case 'save':
          await invoke<void>('save_embedded_tabs');
          return;
        case 'restore':
          await invoke<void>('restore_embedded_tabs');
          return;
      }
    },
    embeddedFrameInfo: () => invoke<FrameInfo>('embedded_frame_info'),
    resizeEmbeddedSite: top => invoke<void>('resize_embedded_site', { top }),
    embeddedSiteBack: () => invoke<void>('embedded_site_back'),
    embeddedSiteHome: () => invoke<void>('embedded_site_home'),
    embeddedSiteRefresh: () => invoke<void>('embedded_site_refresh'),
    closeEmbeddedSite: () => invoke<void>('close_embedded_site'),
    setEmbeddedOverview: open => invoke<void>('set_embedded_overview', { open }),
    async listen<K extends keyof HostEvents>(event: K, handler: (payload: HostEvents[K]) => void) {
      return tauri.event.listen<HostEvents[K]>(event, message => handler(message.payload));
    },
  };
}

export const nativeHost = window.__TAURI__ ? createNativeHost(window.__TAURI__) : null;

export function requireNativeHost(): NativeHost {
  if (!nativeHost) throw new Error('Native client commands are available only in the Tauri app.');
  return nativeHost;
}
