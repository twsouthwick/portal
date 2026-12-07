// Shapes exchanged with the Tauri host (`src-tauri`). Fields the frontend treats
// defensively are optional so the pure helpers also accept partial values.

export interface SiteApp {
  name: string;
  scheme: string;
  store: string;
  storeId: string;
}

export interface Site {
  id: string;
  name?: string;
  description?: string;
  url?: string | null;
  icon?: string;
  categories?: string[];
  usageInstructions?: string;
  isInternal?: boolean;
  isPrivate?: boolean;
  isAvailable?: boolean;
  apps?: SiteApp[];
  /** Set on composed catalog entries: managed sites and the user's personal sites. */
  source?: 'managed' | 'personal';
  personalId?: string;
}

/** Editable fields of an account-backed personal site. */
export interface PersonalSite {
  name: string;
  url: string;
  description?: string;
  icon?: string;
  categories?: string[];
}

export interface Manifest {
  schemaVersion?: number;
  name?: string;
  description?: string;
  homeNetworkCidrs?: string[] | null;
  sites?: Site[];
}

export type SessionStatus =
  | 'signedOut' | 'refreshing' | 'upToDate' | 'offline' | 'failed' | 'signInRequired' | 'unavailable';

export interface SessionView {
  revision?: number;
  status: SessionStatus;
  manifest?: Manifest | null;
  /** Unix seconds of the last successful refresh. */
  refreshedAt?: number | null;
  warning?: string | null;
  /** In-memory private mode reported by the host. */
  privateMode?: boolean;
}

export type ProfileStatus = 'signedOut' | 'loading' | 'upToDate' | 'stale' | 'signInRequired' | 'failed';

export type ProfileOutcome = 'saved' | 'conflict' | 'imported' | 'skipped' | 'failed';

export interface ProfileView {
  revision?: number;
  /** Host session generation the view belongs to. */
  session?: number | null;
  scope?: string | null;
  status: ProfileStatus;
  hideOfflineApps: boolean;
  isSet: boolean;
  canWrite: boolean;
  refreshedAt?: number | null;
  error?: string | null;
  outcome?: ProfileOutcome | null;
  sites?: Record<string, PersonalSite>;
}

export type LiveConnection = 'connected' | 'reconnecting' | 'stopped';

type HttpStatus = { status: number };

/** Payload fields carried by each connection-check outcome kind. */
export interface ProbeOutcomePayloads {
  signInRequired: {};
  reachable: {};
  tls: {};
  network: {};
  timeout: {};
  discoveryInvalid: {};
  discoveryTooLarge: {};
  authentication: HttpStatus;
  redirect: HttpStatus;
  unexpectedResponse: HttpStatus;
  discoveryResponse: HttpStatus;
}

export type ProbeOutcomeKind = keyof ProbeOutcomePayloads;

/** One union member per outcome kind, so narrowing by `kind` yields its payload. */
export type ProbeOutcome<Kind extends ProbeOutcomeKind = ProbeOutcomeKind> = {
  [K in Kind]: { kind: K } & ProbeOutcomePayloads[K];
}[Kind];

export interface CheckResult {
  origin: string;
  outcome: ProbeOutcome;
  digitalFortressVersion?: string | null;
}

export interface LoadState {
  loading: boolean;
  loaded: boolean;
}

export interface FrameInfo extends LoadState {
  siteName: string;
  pageTitle?: string | null;
}

export interface TabSnapshot {
  tabs: { id: string; siteName: string }[];
  selectedId: string | null;
  warning?: string | null;
  restorationPending?: boolean;
  /** Whether a website (rather than the catalog) is in the foreground. */
  viewerVisible?: boolean;
  windowFocused?: boolean;
  hiddenTabs?: boolean;
  /** Leaving private mode could not close every tab; retrying should close them, not save them. */
  closePending?: boolean;
}
