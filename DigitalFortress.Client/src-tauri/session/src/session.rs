use std::path::PathBuf;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use reqwest::Client;
use serde::Serialize;
use tokio::sync::Mutex;
use url::Url;

use digital_fortress_onboarding::{OriginPolicy, DigitalFortressOrigin};

use crate::cache::{
    CachedManifest, CachedProfile, delete_cache, delete_profile_cache, profile_scope,
    read_cache, read_profile_cache, write_cache, write_profile_cache,
};
use crate::credentials::{Account, CacheKey, CredentialStore, StoredSession};
use crate::external::open_registered_app;
use crate::manifest::{FetchFailure, FetchOutcome, Manifest, SiteApp, fetch_manifest};
use crate::metadata::{MetadataError, fetch_native_metadata};
use crate::oidc::{OidcProvider, PendingSignIn, SignInError};
use crate::profile::{self, ProfileFailure, ProfileOutcome, ProfileSnapshot, ProfileStatus, ProfileView};

const TOKEN_EXPIRY_MARGIN: Duration = Duration::from_secs(30);
pub const NOT_PERSISTED_WARNING: &str =
    "Your sign-in may not survive closing the app because a refresh token is unavailable or could not be saved securely.";

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum SessionStatus {
    SignedOut,
    Refreshing,
    UpToDate,
    Offline,
    Failed,
    SignInRequired,
    /// The server confirmed its catalog is unavailable; catalog data is hidden.
    Unavailable,
}

/// Access token for the live subscription, checked against the session generation.
#[derive(Debug, PartialEq, Eq)]
pub(crate) enum LiveToken {
    Token(String),
    SignInRequired,
    Retry,
    Stale,
}

/// What the UI shows for the saved Digital Fortress.
/// @spec CLIENT-084
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SessionView {
    /// Host-issued ordering guard shared by command responses and live events.
    pub revision: u64,
    pub status: SessionStatus,
    pub manifest: Option<Manifest>,
    /// Unix seconds of the last successful refresh.
    pub refreshed_at: Option<u64>,
    pub warning: Option<String>,
    /// In-memory private-mode state; never persisted.
    pub private_mode: bool,
}

struct Active {
    stored: StoredSession,
    access_token: Option<String>,
    expires_at: Option<Instant>,
    persisted: bool,
    credential_entry_may_exist: bool,
    cached_manifest: Option<CachedManifest>,
    manifest_ready: bool,
    cached_profile: Option<CachedProfile>,
    profile_ready: bool,
    profile_persisted: bool,
    profile_cache_error: Option<String>,
    /// Set after confirmed server unavailability so the on-disk cache is never reused.
    invalidated: bool,
    /// `State::generation` when this session became active.
    generation: u64,
}

impl Active {
    fn warning(&self) -> Option<String> {
        (!self.persisted || self.stored.refresh_token.is_none())
            .then(|| NOT_PERSISTED_WARNING.to_owned())
    }
}

#[derive(Default)]
struct State {
    loaded: bool,
    active: Option<Active>,
    provider: Option<(String, OidcProvider)>,
    pending: Option<PendingSignIn>,
    pending_id: Option<u64>,
    next_pending_id: u64,
    /// Changes whenever the active account session is replaced or removed.
    generation: u64,
}

enum ProfileCall<'a> {
    Get,
    Save { etag: &'a str, value: bool },
    Migrate { etag: &'a str, id: &'a str, value: bool },
    Site { previous: &'a ProfileSnapshot, id: Option<&'a str>, fields: Option<&'a serde_json::Value> },
}

/// Owns the signed-in account, its tokens, and its encrypted caches.
pub struct SessionManager {
    http: Client,
    policy: OriginPolicy,
    data_dir: PathBuf,
    store: Arc<dyn CredentialStore>,
    state: Mutex<State>,
    view_revision: AtomicU64,
    private_mode: AtomicBool,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct EmbeddedSite {
    pub site_name: String,
    pub site_url: Url,
    pub issuer_origin: String,
    pub is_private: bool,
}

fn now_seconds() -> u64 {
    SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or_default()
}

impl SessionManager {
    pub fn new(
        http: Client,
        policy: OriginPolicy,
        data_dir: PathBuf,
        store: Arc<dyn CredentialStore>,
    ) -> Self {
        Self {
            http,
            policy,
            data_dir,
            store,
            state: Mutex::new(State::default()),
            view_revision: AtomicU64::new(0),
            private_mode: AtomicBool::new(false),
        }
    }

    fn signed_out(&self, warning: Option<String>) -> SessionView {
        SessionView {
            revision: self.next_view_revision(),
            status: SessionStatus::SignedOut,
            manifest: None,
            refreshed_at: None,
            warning,
            private_mode: self.private_mode(),
        }
    }

    fn next_view_revision(&self) -> u64 {
        self.view_revision.fetch_add(1, Ordering::SeqCst) + 1
    }

    fn view(&self, active: &Active, status: SessionStatus, cache: Option<CachedManifest>) -> SessionView {
        SessionView {
            revision: self.next_view_revision(),
            status,
            refreshed_at: cache.as_ref().map(|c| c.refreshed_at),
            manifest: cache.map(|c| c.manifest),
            warning: active.warning(),
            private_mode: self.private_mode(),
        }
    }

    pub fn private_mode(&self) -> bool {
        self.private_mode.load(Ordering::SeqCst)
    }

    /// Private mode lives only in memory, so every restart begins in normal mode.
    /// Returns a view revision newer than every view built before the change.
    /// @spec CLIENT-139 CLIENT-140 CLIENT-141
    pub fn set_private_mode(&self, enabled: bool) -> u64 {
        self.private_mode.store(enabled, Ordering::SeqCst);
        self.next_view_revision()
    }

    /// Lists source-qualified IDs of private manifest sites, regardless of the current mode.
    /// @spec CLIENT-139
    pub async fn private_site_ids(&self, origin: &DigitalFortressOrigin) -> Option<Vec<String>> {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        let active = state.active.as_ref()?;
        if active.stored.account.origin != origin.as_str() {
            return None;
        }
        let manifest = self.read(active)?;
        Some(manifest.manifest.sites.iter().filter(|site| site.is_private).map(|site| format!("managed:{}", site.id)).collect())
    }

    fn managed_site_visible(&self, site: &crate::manifest::Site) -> bool {
        site.is_available && (!site.is_private || self.private_mode())
    }

    fn read(&self, active: &Active) -> Option<CachedManifest> {
        if active.invalidated {
            return active.cached_manifest.clone();
        }
        active.cached_manifest.clone().or_else(|| {
            read_cache(&self.data_dir, &active.stored.cache_key, &active.stored.account)
        })
    }

    /// Hides and removes the account's manifest after confirmed server unavailability.
    /// If the encrypted file cannot be removed, rotating the cache key makes it unreadable.
    /// @spec CLIENT-082
    fn invalidate_active(&self, active: &mut Active) -> SessionView {
        active.cached_manifest = None;
        active.invalidated = true;
        let mut view = self.view(active, SessionStatus::Unavailable, None);
        if let Err(error) = delete_cache(&self.data_dir, &active.stored.account) {
            let rotated = active.persisted
                && CacheKey::generate().is_ok_and(|key| {
                    let mut stored = active.stored.clone();
                    stored.cache_key = key;
                    let saved = self.store.save(&stored).is_ok();
                    if saved {
                        active.stored = stored;
                    }
                    saved
                });
            if !rotated && active.persisted {
                view.warning = Some(format!("Could not remove the unavailable catalog from this device: {error}"));
            }
        }
        view
    }

    /// The active session generation for `origin`, used to guard live updates.
    /// @spec CLIENT-081
    pub async fn live_generation(&self, origin: &DigitalFortressOrigin) -> Option<u64> {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        let active = state.active.as_ref()?;
        (active.stored.account.origin == origin.as_str()).then_some(state.generation)
    }

    fn is_current(state: &State, origin: &DigitalFortressOrigin, generation: u64) -> bool {
        state.generation == generation
            && state.active.as_ref().is_some_and(|active| active.stored.account.origin == origin.as_str())
    }

    /// Refreshes only while `generation` is still the active session.
    /// @spec CLIENT-079 CLIENT-081
    pub async fn refresh_if_current(&self, origin: &DigitalFortressOrigin, generation: u64) -> Option<SessionView> {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        if !Self::is_current(&state, origin, generation) {
            return None;
        }
        Some(self.refresh_locked(&mut state, origin).await)
    }

    /// Applies a server `unavailable` notification only while `generation` is current.
    /// @spec CLIENT-081 CLIENT-082
    pub async fn invalidate_if_current(&self, origin: &DigitalFortressOrigin, generation: u64) -> Option<SessionView> {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        if !Self::is_current(&state, origin, generation) {
            return None;
        }
        let active = state.active.as_mut().expect("active session");
        Some(self.invalidate_active(active))
    }

    /// Requires a new sign-in after the stream rejects its one refreshed token.
    /// @spec CLIENT-080
    pub async fn require_sign_in_if_current(
        &self,
        origin: &DigitalFortressOrigin,
        generation: u64,
    ) -> Option<SessionView> {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        if !Self::is_current(&state, origin, generation) {
            return None;
        }
        let active = state.active.as_mut().expect("active session");
        active.access_token = None;
        let cache = self.read(active);
        Some(self.view(active, SessionStatus::SignInRequired, cache))
    }

    /// Obtains a token for the live stream; the state lock is held only for this call.
    /// @spec CLIENT-078 CLIENT-080
    pub(crate) async fn live_token(
        &self,
        origin: &DigitalFortressOrigin,
        generation: u64,
        force_refresh: bool,
    ) -> LiveToken {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        if !Self::is_current(&state, origin, generation) {
            return LiveToken::Stale;
        }
        match self.access_token(&mut state, origin, force_refresh).await {
            Ok(Some(token)) => LiveToken::Token(token),
            Ok(None) => LiveToken::SignInRequired,
            Err(_) => LiveToken::Retry,
        }
    }

    fn load(&self, state: &mut State) {
        if state.loaded {
            return;
        }
        state.loaded = true;
        if let Ok(Some(stored)) = self.store.load() {
            let cached_manifest = read_cache(&self.data_dir, &stored.cache_key, &stored.account);
            let (cached_profile, profile_cache_error) = match (&stored.profile_cache_key, &stored.profile_instance_id) {
                (Some(key), Some(instance)) => match read_profile_cache(&self.data_dir, key, &stored.account, instance) {
                    Ok(cached) => (cached, None),
                    Err(error) => (None, Some(format!("Could not restore the account profile: {error}"))),
                },
                _ => (None, None),
            };
            let profile_persisted = stored.profile_cache_key.is_some() && stored.profile_instance_id.is_some();
            state.active = Some(Active {
                stored,
                access_token: None,
                expires_at: None,
                persisted: true,
                credential_entry_may_exist: true,
                cached_manifest,
                manifest_ready: false,
                cached_profile,
                profile_ready: false,
                profile_persisted,
                profile_cache_error,
                invalidated: false,
                generation: state.generation,
            });
        }
    }

    /// Shows the cached manifest for the saved account, if any, before refresh.
    /// @spec CLIENT-018 CLIENT-039
    pub async fn startup(&self, origin: &DigitalFortressOrigin) -> SessionView {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        match state.active.as_ref() {
            Some(active) if active.stored.account.origin == origin.as_str() => {
                self.view(active, SessionStatus::Refreshing, self.read(active))
            }
            _ => self.signed_out(None),
        }
    }

    async fn provider(&self, state: &mut State, origin: &DigitalFortressOrigin) -> Result<OidcProvider, SignInError> {
        if let Some((cached_origin, provider)) = &state.provider
            && cached_origin == origin.as_str()
        {
            return Ok(provider.clone());
        }
        let native = fetch_native_metadata(&self.http, origin, self.policy).await?;
        let provider = OidcProvider::discover(&self.http, native, self.policy).await?;
        state.provider = Some((origin.as_str().to_owned(), provider.clone()));
        Ok(provider)
    }

    /// Returns a usable access token, refreshing it when it is missing or
    /// expiring. `Ok(None)` means sign-in is required.
    async fn access_token(
        &self,
        state: &mut State,
        origin: &DigitalFortressOrigin,
        force_refresh: bool,
    ) -> Result<Option<String>, SignInError> {
        let active = state.active.as_ref().expect("active session");
        let fresh = active
            .expires_at
            .is_none_or(|expires| expires > Instant::now() + TOKEN_EXPIRY_MARGIN);
        if !force_refresh && fresh && let Some(token) = &active.access_token {
            return Ok(Some(token.clone()));
        }
        let Some(refresh_token) = active.stored.refresh_token.clone() else {
            return Ok(None);
        };
        let provider = self.provider(state, origin).await?;
        let account_issuer = state
            .active
            .as_ref()
            .expect("active session")
            .stored
            .account
            .issuer
            .clone();
        if provider.native.issuer != account_issuer {
            state.active.as_mut().expect("active session").access_token = None;
            return Ok(None);
        }
        let tokens = match provider.refresh(&self.http, &refresh_token).await {
            Ok(tokens) => tokens,
            Err(SignInError::Token) => {
                if let Some(active) = state.active.as_mut() {
                    active.access_token = None;
                }
                return Ok(None);
            }
            Err(error) => return Err(error),
        };
        let active = state.active.as_mut().expect("active session");
        active.access_token = Some(tokens.access_token.clone());
        active.expires_at = tokens.expires_at;
        if let Some(rotated) = tokens.refresh_token
            && Some(&rotated) != active.stored.refresh_token.as_ref()
        {
            active.stored.refresh_token = Some(rotated);
            if active.persisted && self.store.save(&active.stored).is_err() {
                active.persisted = false;
            }
        }
        Ok(Some(tokens.access_token))
    }

    fn empty_profile_view(&self, status: ProfileStatus, error: Option<String>, outcome: Option<ProfileOutcome>) -> ProfileView {
        ProfileView {
            revision: self.next_view_revision(),
            session: None,
            scope: None,
            status,
            hide_offline_apps: false,
            is_set: false,
            can_write: false,
            refreshed_at: None,
            error,
            outcome,
            sites: serde_json::Map::new(),
        }
    }

    fn profile_view(
        &self, active: &Active, status: ProfileStatus, error: Option<String>, outcome: Option<ProfileOutcome>,
    ) -> ProfileView {
        let cached = active.cached_profile.as_ref();
        let value = cached.and_then(|cached| cached.profile.hide_offline_apps());
        ProfileView {
            revision: self.next_view_revision(),
            session: Some(active.generation),
            scope: cached.map(|cached| profile_scope(&cached.account, &cached.instance_id)),
            status,
            hide_offline_apps: value.unwrap_or(false),
            is_set: value.is_some(),
            can_write: active.profile_ready && status == ProfileStatus::UpToDate,
            refreshed_at: cached.map(|cached| cached.refreshed_at),
            error: error.or_else(|| active.profile_cache_error.clone()),
            outcome,
            sites: cached.map(|cached| cached.profile.sites().clone()).unwrap_or_default(),
        }
    }

    fn profile_failure(
        &self, active: &mut Active, failure: ProfileFailure, outcome: Option<ProfileOutcome>,
    ) -> ProfileView {
        active.profile_ready = false;
        let status = match failure {
            ProfileFailure::Unauthorized | ProfileFailure::Authentication => ProfileStatus::SignInRequired,
            _ if active.cached_profile.is_some() => ProfileStatus::Stale,
            _ => ProfileStatus::Failed,
        };
        self.profile_view(active, status, Some(failure.message()), outcome)
    }

    fn current_profile_scope(active: &Active) -> Option<String> {
        active.cached_profile.as_ref().map(|cached| profile_scope(&cached.account, &cached.instance_id))
    }

    /// Commits a validated response to the active account and its separate encrypted cache.
    /// @spec CLIENT-099 CLIENT-100 CLIENT-108
    fn install_profile(&self, active: &mut Active, snapshot: ProfileSnapshot) -> Result<(), String> {
        let instance = snapshot.profile.instance_id().to_owned();
        let old_instance = active.stored.profile_instance_id.clone();
        let changed_instance = old_instance.as_deref().is_some_and(|previous| previous != instance);
        if changed_instance && let Some(previous) = old_instance.as_deref() {
            if let Err(error) = crate::cache::delete_tabs(&self.data_dir, &active.stored.account, previous) {
                let message = format!("Could not clear the previous instance's saved tabs: {error}. Refresh to retry.");
                active.cached_profile = None;
                active.profile_ready = false;
                active.profile_cache_error = Some(message.clone());
                return Err(message);
            }
        }
        let mut warning = (!active.persisted).then(|| "Secure storage is unavailable; the account profile is kept in memory only.".to_owned());
        if active.persisted {
            let mut stored = active.stored.clone();
            if stored.profile_cache_key.is_none() || changed_instance {
                match CacheKey::generate() {
                    Ok(key) => stored.profile_cache_key = Some(key),
                    Err(_) => warning = Some("Could not create a protected profile cache key.".to_owned()),
                }
            }
            stored.profile_instance_id = Some(instance.clone());
            if warning.is_none()
                && (old_instance.as_deref() != Some(&instance) || !active.profile_persisted)
            {
                if self.store.save(&stored).is_ok() {
                    active.profile_persisted = true;
                } else {
                    active.profile_persisted = false;
                    warning = Some("Could not protect the account profile cache; this profile is kept in memory only.".to_owned());
                }
            }
            if warning.is_some() {
                active.profile_persisted = false;
            } else {
                active.stored = stored;
            }
        } else {
            active.profile_persisted = false;
        }
        if changed_instance
            && let Some(previous) = old_instance.as_deref()
            && let Err(error) = delete_profile_cache(&self.data_dir, &active.stored.account, previous)
        {
            if !active.profile_persisted && active.credential_entry_may_exist {
                if self.store.delete().is_err() {
                    let message = format!("Could not isolate the previous instance's profile cache or remove its credentials: {error}. Fix secure storage and refresh before continuing.");
                    active.cached_profile = None;
                    active.profile_ready = false;
                    active.profile_cache_error = Some(message.clone());
                    return Err(message);
                }
                active.credential_entry_may_exist = false;
                active.persisted = false;
            }
            warning = Some(format!("Could not remove the previous instance's profile cache: {error}. The current profile is protected separately or kept in memory only."));
        }
        let cached = CachedProfile {
            account: active.stored.account.clone(),
            instance_id: instance,
            etag: snapshot.etag,
            refreshed_at: now_seconds(),
            profile: snapshot.profile,
        };
        active.profile_ready = true;
        if active.persisted && active.profile_persisted
            && let Some(key) = active.stored.profile_cache_key.as_ref()
            && let Err(error) = write_profile_cache(&self.data_dir, key, &cached)
        {
            warning = Some(format!("Could not save the encrypted account profile: {error}"));
        }
        active.cached_profile = Some(cached);
        active.profile_cache_error = warning;
        Ok(())
    }

    async fn call_profile(
        &self, state: &mut State, origin: &DigitalFortressOrigin, call: ProfileCall<'_>,
    ) -> Result<(ProfileSnapshot, Option<ProfileOutcome>), ProfileFailure> {
        let mut retried = false;
        loop {
            let token = match self.access_token(state, origin, retried).await {
                Ok(Some(token)) => token,
                Ok(None) => return Err(ProfileFailure::Unauthorized),
                Err(SignInError::Metadata(MetadataError::Unreachable) | SignInError::Discovery | SignInError::Unreachable) =>
                    return Err(ProfileFailure::Network),
                Err(_) => return Err(ProfileFailure::Authentication),
            };
            let result = match &call {
                ProfileCall::Get => profile::get(&self.http, origin, &token).await.map(|snapshot| (snapshot, None)),
                ProfileCall::Save { etag, value } =>
                    profile::patch(&self.http, origin, &token, etag, *value).await.map(|snapshot| (snapshot, None)),
                ProfileCall::Migrate { etag, id, value } =>
                    profile::migrate(&self.http, origin, &token, etag, id, *value).await
                        .map(|(snapshot, outcome)| (snapshot, Some(outcome))),
                ProfileCall::Site { previous, id, fields } =>
                    profile::save_site(&self.http, origin, &token, previous, *id, *fields).await
                        .map(|snapshot| (snapshot, None)),
            };
            if result == Err(ProfileFailure::Unauthorized) && !retried {
                retried = true;
                continue;
            }
            if result == Err(ProfileFailure::Unauthorized) {
                state.active.as_mut().expect("active session").access_token = None;
            }
            return result;
        }
    }

    /// Returns only the active account's last protected profile without a network request.
    /// @spec CLIENT-100 CLIENT-110 CLIENT-108
    pub async fn profile_startup(&self, origin: &DigitalFortressOrigin) -> ProfileView {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        match state.active.as_ref() {
            Some(active) if active.stored.account.origin == origin.as_str() => {
                let status = if active.cached_profile.is_some() { ProfileStatus::Stale } else { ProfileStatus::Loading };
                self.profile_view(active, status, None, None)
            }
            _ => self.empty_profile_view(ProfileStatus::SignedOut, None, None),
        }
    }

    /// @spec CLIENT-099 CLIENT-100 CLIENT-110 CLIENT-108 CLIENT-109
    pub async fn refresh_profile(&self, origin: &DigitalFortressOrigin) -> ProfileView {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        if !state.active.as_ref().is_some_and(|active| active.stored.account.origin == origin.as_str()) {
            return self.empty_profile_view(ProfileStatus::SignedOut, None, None);
        }
        self.refresh_profile_locked(&mut state, origin).await
    }

    /// Re-reads the profile only while `generation` is still the active session.
    /// @spec CLIENT-118 CLIENT-120
    pub async fn refresh_profile_if_current(
        &self,
        origin: &DigitalFortressOrigin,
        generation: u64,
    ) -> Option<ProfileView> {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        if !Self::is_current(&state, origin, generation) {
            return None;
        }
        Some(self.refresh_profile_locked(&mut state, origin).await)
    }

    /// Requires a new sign-in for the profile after its stream rejects the refreshed
    /// token, keeping the last valid profile visible.
    /// @spec CLIENT-119 CLIENT-120
    pub async fn profile_sign_in_required_if_current(
        &self,
        origin: &DigitalFortressOrigin,
        generation: u64,
    ) -> Option<ProfileView> {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        if !Self::is_current(&state, origin, generation) {
            return None;
        }
        let active = state.active.as_mut().expect("active session");
        active.access_token = None;
        active.profile_ready = false;
        Some(self.profile_view(
            active,
            ProfileStatus::SignInRequired,
            Some("Sign in again to keep personal customizations up to date.".into()),
            None,
        ))
    }

    async fn refresh_profile_locked(&self, state: &mut State, origin: &DigitalFortressOrigin) -> ProfileView {
        match self.call_profile(state, origin, ProfileCall::Get).await {
            Ok((snapshot, _)) => {
                let active = state.active.as_mut().expect("active session");
                match self.install_profile(active, snapshot) {
                    Ok(()) => self.profile_view(active, ProfileStatus::UpToDate, None, None),
                    Err(error) => self.empty_profile_view(ProfileStatus::Failed, Some(error), None),
                }
            }
            Err(error) => self.profile_failure(state.active.as_mut().expect("active session"), error, None),
        }
    }

    /// @spec CLIENT-110 CLIENT-107 CLIENT-108 CLIENT-109
    pub async fn save_hide_offline_apps(&self, origin: &DigitalFortressOrigin, scope: &str, value: bool) -> ProfileView {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        let Some(active) = state.active.as_ref().filter(|active| active.stored.account.origin == origin.as_str()) else {
            return self.empty_profile_view(ProfileStatus::SignedOut, Some("Sign in before saving your preference.".into()), Some(ProfileOutcome::Failed));
        };
        if !active.profile_ready || Self::current_profile_scope(active).as_deref() != Some(scope) {
            return self.empty_profile_view(ProfileStatus::Failed, Some("The account profile changed or is not connected. Refresh before saving.".into()), Some(ProfileOutcome::Failed));
        }
        let etag = active.cached_profile.as_ref().expect("ready profile").etag.clone();
        match self.call_profile(&mut state, origin, ProfileCall::Save { etag: &etag, value }).await {
            Ok((snapshot, _)) if profile_scope(&state.active.as_ref().expect("active session").stored.account, snapshot.profile.instance_id()) == scope => {
                let confirmed = snapshot.profile.hide_offline_apps() == Some(value);
                let active = state.active.as_mut().expect("active session");
                if let Err(error) = self.install_profile(active, snapshot) {
                    self.empty_profile_view(ProfileStatus::Failed, Some(error), Some(ProfileOutcome::Failed))
                } else if confirmed {
                    self.profile_view(active, ProfileStatus::UpToDate, None, Some(ProfileOutcome::Saved))
                } else {
                    self.profile_view(active, ProfileStatus::UpToDate,
                        Some("The server did not confirm the requested preference. Retry to save your choice.".into()),
                        Some(ProfileOutcome::Failed))
                }
            }
            Ok(_) => {
                state.active.as_mut().expect("active session").profile_ready = false;
                self.empty_profile_view(ProfileStatus::Failed, Some("The Digital Fortress instance changed; the preference was not applied to this session.".into()), Some(ProfileOutcome::Failed))
            }
            Err(ProfileFailure::Conflict) => {
                match self.call_profile(&mut state, origin, ProfileCall::Get).await {
                    Ok((snapshot, _)) => {
                        let active = state.active.as_mut().expect("active session");
                        if let Err(error) = self.install_profile(active, snapshot) {
                            return self.empty_profile_view(ProfileStatus::Failed, Some(error), Some(ProfileOutcome::Failed));
                        }
                        let message = if Self::current_profile_scope(active).as_deref() == Some(scope) {
                            "The profile changed in another session. Retry to save your choice."
                        } else {
                            "The Digital Fortress instance changed; the previous choice was not transferred."
                        };
                        self.profile_view(active, ProfileStatus::UpToDate, Some(message.into()), Some(ProfileOutcome::Conflict))
                    }
                    Err(error) => self.profile_failure(state.active.as_mut().expect("active session"), error, Some(ProfileOutcome::Failed)),
                }
            }
            Err(error) => self.profile_failure(state.active.as_mut().expect("active session"), error, Some(ProfileOutcome::Failed)),
        }
    }

    /// @spec CLIENT-113 CLIENT-114 CLIENT-108 CLIENT-109 CLIENT-121
    /// `expected` is the site the draft was based on; a different cached site is a conflict
    /// because live updates may have advanced the cached validator since the draft started.
    pub async fn save_personal_site(
        &self, origin: &DigitalFortressOrigin, scope: &str, id: Option<&str>, expected: Option<&serde_json::Value>,
        fields: Option<serde_json::Value>,
    ) -> ProfileView {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        let Some(active) = state.active.as_ref().filter(|active| active.stored.account.origin == origin.as_str()) else {
            return self.empty_profile_view(ProfileStatus::SignedOut, Some("Sign in before managing personal sites.".into()), Some(ProfileOutcome::Failed));
        };
        if !active.profile_ready || Self::current_profile_scope(active).as_deref() != Some(scope) {
            return self.empty_profile_view(ProfileStatus::Failed, Some("The account profile changed or is not connected. Refresh before saving.".into()), Some(ProfileOutcome::Failed));
        }
        let fields = match fields.map(profile::editable_site).transpose() {
            Ok(fields) if id.is_some_and(|id| !profile::valid_uuid(id)) || (id.is_none() && fields.is_none()) => {
                return self.profile_view(active, ProfileStatus::UpToDate, Some(ProfileFailure::Validation.message()), Some(ProfileOutcome::Failed));
            }
            Ok(fields) => fields,
            Err(error) => return self.profile_view(active, ProfileStatus::UpToDate, Some(error.message()), Some(ProfileOutcome::Failed)),
        };
        let cached = active.cached_profile.as_ref().expect("ready profile");
        if id.is_some_and(|id| !cached.profile.sites().contains_key(id)) {
            return self.profile_view(active, ProfileStatus::UpToDate, Some(ProfileFailure::MissingSite.message()), Some(ProfileOutcome::Conflict));
        }
        if let (Some(id), Some(expected)) = (id, expected) && cached.profile.sites().get(id) != Some(expected) {
            return self.profile_view(active, ProfileStatus::UpToDate,
                Some("This personal site changed in another session. Review your draft and explicitly retry.".into()),
                Some(ProfileOutcome::Conflict));
        }
        let previous = ProfileSnapshot { profile: cached.profile.clone(), etag: cached.etag.clone() };
        let result = self.call_profile(&mut state, origin, ProfileCall::Site { previous: &previous, id, fields: fields.as_ref() }).await;
        let conflict = matches!(result, Err(ProfileFailure::Conflict | ProfileFailure::MissingSite));
        let result = if conflict { self.call_profile(&mut state, origin, ProfileCall::Get).await } else { result };
        match result {
            Ok((snapshot, _)) => {
                let active = state.active.as_mut().expect("active session");
                let same_scope = profile_scope(&active.stored.account, snapshot.profile.instance_id()) == scope;
                if let Err(error) = self.install_profile(active, snapshot) {
                    return self.empty_profile_view(ProfileStatus::Failed, Some(error), Some(ProfileOutcome::Failed));
                }
                if !same_scope {
                    return self.profile_view(active, ProfileStatus::UpToDate,
                        Some("The instance changed; the previous draft was not transferred.".into()), Some(ProfileOutcome::Failed));
                }
                self.profile_view(active, ProfileStatus::UpToDate,
                    conflict.then(|| "The profile changed in another session. Review your draft and explicitly retry.".into()),
                    Some(if conflict { ProfileOutcome::Conflict } else { ProfileOutcome::Saved }))
            }
            Err(error) => self.profile_failure(state.active.as_mut().expect("active session"), error, Some(ProfileOutcome::Failed)),
        }
    }

        /// @spec CLIENT-111 CLIENT-108 CLIENT-109
    pub async fn migrate_hide_offline_apps(
        &self, origin: &DigitalFortressOrigin, scope: &str, id: &str, value: bool,
    ) -> ProfileView {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        let Some(active) = state.active.as_ref().filter(|active| active.stored.account.origin == origin.as_str()) else {
            return self.empty_profile_view(ProfileStatus::SignedOut, Some("Sign in before migrating your preference.".into()), Some(ProfileOutcome::Failed));
        };
        if !active.profile_ready || Self::current_profile_scope(active).as_deref() != Some(scope) {
            return self.empty_profile_view(ProfileStatus::Failed, Some("The account profile changed or is not connected; the legacy preference was retained.".into()), Some(ProfileOutcome::Failed));
        }
        let mut etag = active.cached_profile.as_ref().expect("ready profile").etag.clone();
        let mut retried_conflict = false;
        loop {
            match self.call_profile(&mut state, origin, ProfileCall::Migrate { etag: &etag, id, value }).await {
                Ok((snapshot, outcome)) if profile_scope(&state.active.as_ref().expect("active session").stored.account, snapshot.profile.instance_id()) == scope => {
                    let active = state.active.as_mut().expect("active session");
                    if let Err(error) = self.install_profile(active, snapshot) {
                        return self.empty_profile_view(ProfileStatus::Failed, Some(error), Some(ProfileOutcome::Failed));
                    }
                    return self.profile_view(active, ProfileStatus::UpToDate, None, outcome);
                }
                Ok(_) => {
                    state.active.as_mut().expect("active session").profile_ready = false;
                    return self.empty_profile_view(ProfileStatus::Failed, Some("The Digital Fortress instance changed; the legacy preference was retained.".into()), Some(ProfileOutcome::Failed));
                }
                Err(ProfileFailure::Conflict) if !retried_conflict => {
                    retried_conflict = true;
                    match self.call_profile(&mut state, origin, ProfileCall::Get).await {
                        Ok((snapshot, _)) => {
                            let active = state.active.as_mut().expect("active session");
                            if let Err(error) = self.install_profile(active, snapshot) {
                                return self.empty_profile_view(ProfileStatus::Failed, Some(error), Some(ProfileOutcome::Failed));
                            }
                            if Self::current_profile_scope(active).as_deref() != Some(scope) {
                                return self.profile_view(active, ProfileStatus::UpToDate,
                                    Some("The Digital Fortress instance changed; the legacy preference was retained.".into()),
                                    Some(ProfileOutcome::Failed));
                            }
                            etag = active.cached_profile.as_ref().expect("ready profile").etag.clone();
                        }
                        Err(error) => return self.profile_failure(state.active.as_mut().expect("active session"), error, Some(ProfileOutcome::Failed)),
                    }
                }
                Err(error) => return self.profile_failure(state.active.as_mut().expect("active session"), error, Some(ProfileOutcome::Failed)),
            }
        }
    }

    /// @spec CLIENT-016 CLIENT-018 CLIENT-019 CLIENT-020 CLIENT-047 CLIENT-106
    pub async fn refresh(&self, origin: &DigitalFortressOrigin) -> SessionView {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        self.refresh_locked(&mut state, origin).await
    }

    /// @spec CLIENT-016 CLIENT-018 CLIENT-019 CLIENT-020 CLIENT-047 CLIENT-082 CLIENT-106
    async fn refresh_locked(&self, state: &mut State, origin: &DigitalFortressOrigin) -> SessionView {
        let Some(active) = state.active.as_ref() else {
            return self.signed_out(None);
        };
        if active.stored.account.origin != origin.as_str() {
            return self.signed_out(None);
        }
        let mut cache = self.read(active);
        let mut retried_unauthorized = false;
        let mut retried_not_modified = false;
        loop {
            let token = match self.access_token(state, origin, retried_unauthorized).await {
                Ok(Some(token)) => token,
                Ok(None) => {
                    let active = state.active.as_ref().expect("active session");
                    return self.view(active, SessionStatus::SignInRequired, cache);
                }
                Err(error) => {
                    let status = match error {
                        SignInError::Metadata(MetadataError::Unreachable)
                        | SignInError::Discovery
                        | SignInError::Unreachable => SessionStatus::Offline,
                        _ => SessionStatus::Failed,
                    };
                    let active = state.active.as_ref().expect("active session");
                    return self.view(active, status, cache);
                }
            };
            let etag = if retried_not_modified {
                None
            } else {
                cache.as_ref().and_then(|c| c.etag.clone())
            };
            let outcome = fetch_manifest(&self.http, origin, &token, etag.as_deref()).await;
            match outcome {
                FetchOutcome::Updated { manifest, etag } => {
                    let active = state.active.as_mut().expect("active session");
                    let updated = CachedManifest {
                        account: active.stored.account.clone(),
                        etag,
                        refreshed_at: now_seconds(),
                        manifest,
                    };
                    return self.store_and_view(active, updated);
                }
                FetchOutcome::NotModified => match cache.take() {
                    Some(mut existing) if etag.is_some() => {
                        existing.refreshed_at = now_seconds();
                        let active = state.active.as_mut().expect("active session");
                        return self.store_and_view(active, existing);
                    }
                    other if !retried_not_modified => {
                        cache = other;
                        retried_not_modified = true;
                    }
                    other => {
                        let active = state.active.as_ref().expect("active session");
                        return self.view(active, SessionStatus::Failed, other);
                    }
                },
                FetchOutcome::Unauthorized if !retried_unauthorized => retried_unauthorized = true,
                FetchOutcome::Unauthorized => {
                    let active = state.active.as_mut().expect("active session");
                    active.access_token = None;
                    let active = state.active.as_ref().expect("active session");
                    return self.view(active, SessionStatus::SignInRequired, cache);
                }
                FetchOutcome::Failed(FetchFailure::Network) => {
                    let active = state.active.as_ref().expect("active session");
                    return self.view(active, SessionStatus::Offline, cache);
                }
                FetchOutcome::Failed(FetchFailure::Server(503)) => {
                    let active = state.active.as_mut().expect("active session");
                    return self.invalidate_active(active);
                }
                FetchOutcome::Failed(_) => {
                    let active = state.active.as_ref().expect("active session");
                    return self.view(active, SessionStatus::Failed, cache);
                }
            }
        }
    }

    fn store_and_view(&self, active: &mut Active, cached: CachedManifest) -> SessionView {
        active.cached_manifest = Some(cached.clone());
        active.manifest_ready = true;
        active.invalidated = false;
        let mut view = self.view(active, SessionStatus::UpToDate, Some(cached.clone()));
        // Without a persisted cache key the ciphertext could never be read again.
        if active.persisted
            && let Err(error) = write_cache(&self.data_dir, &active.stored.cache_key, &cached)
        {
            view.warning = Some(error.to_string());
        }
        view
    }

    /// Starts the single sign-in transaction and returns the URL to open in
    /// the system browser.
    /// @spec CLIENT-014 CLIENT-036
    pub async fn begin_sign_in(&self, origin: &DigitalFortressOrigin, redirect_uri: &str) -> Result<Url, SignInError> {
        let mut state = self.state.lock().await;
        state.pending = None;
        state.pending_id = None;
        // Re-fetch metadata for each sign-in.
        state.provider = None;
        let provider = self.provider(&mut state, origin).await?;
        let (pending, url) = provider.begin(redirect_uri)?;
        state.next_pending_id = state.next_pending_id.wrapping_add(1);
        state.pending_id = Some(state.next_pending_id);
        state.pending = Some(pending);
        Ok(url)
    }

    /// @spec CLIENT-036
    pub async fn cancel_sign_in(&self) {
        let mut state = self.state.lock().await;
        state.pending = None;
        state.pending_id = None;
    }

    /// Completes sign-in from the callback and persists the session.
    /// @spec CLIENT-015 CLIENT-036 CLIENT-037 CLIENT-038 CLIENT-106
    pub async fn complete_sign_in(&self, origin: &DigitalFortressOrigin, callback: &Url) -> Result<SessionView, SignInError> {
        let (transaction_id, pending, expires_at, provider) = {
            let mut state = self.state.lock().await;
            self.load(&mut state);
            let pending = state.pending.take().ok_or(SignInError::Cancelled)?;
            let transaction_id = state.pending_id.ok_or(SignInError::Cancelled)?;
            if pending.is_expired(Instant::now()) {
                state.pending_id = None;
                return Err(SignInError::Expired);
            }
            let provider = match &state.provider {
                Some((cached_origin, provider)) if cached_origin == origin.as_str() => provider.clone(),
                _ => {
                    state.pending_id = None;
                    return Err(SignInError::Cancelled);
                }
            };
            let expires_at = pending.expires_at();
            (transaction_id, pending, expires_at, provider)
        };
        let tokens = match tokio::time::timeout_at(
            tokio::time::Instant::from_std(expires_at),
            provider.complete(&self.http, pending, callback),
        )
        .await
        {
            Ok(Ok(tokens)) => tokens,
            Ok(Err(error)) => {
                let mut state = self.state.lock().await;
                if state.pending_id == Some(transaction_id) {
                    state.pending_id = None;
                }
                return Err(error);
            }
            Err(_) => {
                let mut state = self.state.lock().await;
                if state.pending_id == Some(transaction_id) {
                    state.pending_id = None;
                }
                return Err(SignInError::Expired);
            }
        };
        let mut state = self.state.lock().await;
        if state.pending_id != Some(transaction_id) {
            return Err(SignInError::Cancelled);
        }
        if expires_at <= Instant::now() {
            state.pending_id = None;
            return Err(SignInError::Expired);
        }
        state.pending_id = None;
        let account = Account {
            origin: origin.as_str().to_owned(),
            issuer: tokens.issuer,
            subject: tokens.subject.ok_or(SignInError::InvalidIdToken)?,
        };
        let same_account = state
            .active
            .as_ref()
            .is_some_and(|active| active.stored.account == account);
        let (cache_key, cached_manifest, invalidated, profile_cache_key, profile_instance_id, cached_profile, profile_persisted, profile_cache_error) = match state.active.as_ref() {
            Some(previous) if same_account => (
                previous.stored.cache_key.clone(),
                previous.cached_manifest.clone(),
                previous.invalidated,
                previous.stored.profile_cache_key.clone(),
                previous.stored.profile_instance_id.clone(),
                previous.cached_profile.clone(),
                previous.profile_persisted,
                previous.profile_cache_error.clone(),
            ),
            _ => (
                CacheKey::generate().map_err(|_| SignInError::Token)?, None, false,
                Some(CacheKey::generate().map_err(|_| SignInError::Token)?), None, None, false, None,
            ),
        };
        let stored = StoredSession {
            account: account.clone(), refresh_token: tokens.refresh_token, cache_key,
            profile_cache_key, profile_instance_id,
        };
        if let Some(previous) = state.active.as_ref()
            && previous.stored.account != account
            && let Some(instance) = previous.stored.profile_instance_id.as_deref() {
            crate::cache::delete_tabs(&self.data_dir, &previous.stored.account, instance)
                .map_err(|error| SignInError::TabCleanup(error.to_string()))?;
        }
        let (persisted, credential_entry_may_exist) = match self.store.save(&stored) {
            Ok(()) => (true, true),
            Err(_) => {
                let previous_may_exist = state.active.as_ref().is_some_and(|previous| {
                    previous.stored.account != account && previous.credential_entry_may_exist
                });
                if previous_may_exist {
                    self.store.delete().map_err(|_| SignInError::CredentialStore)?;
                }
                let same_account_may_exist = state.active.as_ref().is_some_and(|previous| {
                    previous.stored.account == account && previous.credential_entry_may_exist
                });
                (false, same_account_may_exist)
            }
        };
        let mut cleanup_warning = None;
        if let Some(previous) = state.active.as_ref()
            && previous.stored.account != account
        {
            let _ = delete_cache(&self.data_dir, &previous.stored.account);
            if let Some(instance) = previous.stored.profile_instance_id.as_deref()
                && let Err(error) = delete_profile_cache(&self.data_dir, &previous.stored.account, instance)
            {
                cleanup_warning = Some(format!("Could not remove the previous account's profile cache: {error}"));
            }
        }
        let generation = state.generation.wrapping_add(1);
        state.active = Some(Active {
            stored,
            access_token: Some(tokens.access_token),
            expires_at: tokens.expires_at,
            persisted,
            credential_entry_may_exist,
            cached_manifest,
            manifest_ready: false,
            cached_profile,
            profile_ready: false,
            profile_persisted: persisted && profile_persisted,
            profile_cache_error,
            invalidated,
            generation,
        });
        state.generation = generation;
        let active = state.active.as_ref().expect("active session");
        let mut view = self.view(active, SessionStatus::Refreshing, self.read(active));
        if cleanup_warning.is_some() {
            view.warning = cleanup_warning;
        }
        drop(state);
        Ok(view)
    }

    /// Resolves an HTTPS site from the active manifest or account-private profile.
    /// @spec CLIENT-050 CLIENT-076 CLIENT-113
    pub async fn embedded_site(&self, origin: &DigitalFortressOrigin, site_id: &str) -> Option<EmbeddedSite> {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        let active = state.active.as_ref()?;
        if active.stored.account.origin != origin.as_str() {
            return None;
        }
        self.resolve_embedded_site(active, site_id)
    }

    fn resolve_embedded_site(&self, active: &Active, site_id: &str) -> Option<EmbeddedSite> {
        let (site_name, site_url_string, is_private) = self.site_destination(active, site_id)?;
        let site_url_string = site_url_string.trim();
        if !site_url_string.get(..8).is_some_and(|scheme| scheme.eq_ignore_ascii_case("https://")) {
            return None;
        }
        let site_url = Url::parse(site_url_string).ok()?;
        if site_url.scheme() != "https"
            || site_url.host().is_none()
            || !site_url.username().is_empty()
            || site_url.password().is_some()
        {
            return None;
        }
        let issuer = Url::parse(&active.stored.account.issuer).ok()?;
        if !crate::metadata::is_secure_url(&issuer, self.policy)
            || !issuer.username().is_empty()
            || issuer.password().is_some()
        {
            return None;
        }
        Some(EmbeddedSite {
            site_name,
            site_url,
            issuer_origin: issuer.origin().ascii_serialization(),
            is_private,
        })
    }

    /// Resolves restoration destinations atomically against their original validated scope.
    /// @spec CLIENT-131 CLIENT-132
    pub async fn restoration_site(&self, origin: &DigitalFortressOrigin, scope: &str, site_id: &str) -> Result<Option<EmbeddedSite>, String> {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        let active = state.active.as_ref().ok_or("Sign in before restoring website tabs.")?;
        if Self::restoration_scope(active, origin).as_deref() != Some(scope) {
            return Err("Refresh the current catalog and profile before restoring website tabs.".into());
        }
        Ok(self.resolve_embedded_site(active, site_id))
    }

    fn restoration_scope(active: &Active, origin: &DigitalFortressOrigin) -> Option<String> {
        if active.stored.account.origin != origin.as_str() || !active.profile_ready
            || active.invalidated || active.access_token.is_none() || !active.manifest_ready {
            return None;
        }
        Self::current_profile_scope(active)
    }

    pub async fn tab_restoration_scope(&self, origin: &DigitalFortressOrigin) -> Option<String> {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        Self::restoration_scope(state.active.as_ref()?, origin)
    }

    /// Identifies the current account/instance, including while its validated cache is offline.
    pub async fn tab_scope(&self, origin: &DigitalFortressOrigin) -> Option<String> {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        let active = state.active.as_ref()?;
        if active.stored.account.origin != origin.as_str() { return None }
        Some(profile_scope(&active.stored.account, active.cached_profile.as_ref().map_or("", |profile| &profile.instance_id)))
    }

    // @spec CLIENT-130 CLIENT-131
    pub async fn saved_tabs(&self, origin: &DigitalFortressOrigin) -> Result<Option<(String, crate::cache::SavedTabs)>, String> {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        let Some(active) = state.active.as_ref() else { return Ok(None) };
        if Self::restoration_scope(active, origin).is_none() {
            return Ok(None);
        }
        self.read_tab_record(active)
    }

    /// Reads identities for reconciliation only; this does not authorize restoring their destinations.
    pub async fn tab_record(&self, origin: &DigitalFortressOrigin) -> Result<Option<(String, crate::cache::SavedTabs)>, String> {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        let Some(active) = state.active.as_ref() else { return Ok(None) };
        if active.stored.account.origin != origin.as_str() { return Ok(None) }
        self.read_tab_record(active)
    }

    fn read_tab_record(&self, active: &Active) -> Result<Option<(String, crate::cache::SavedTabs)>, String> {
        let Some(profile) = active.cached_profile.as_ref() else { return Ok(None) };
        let scope = profile_scope(&active.stored.account, &profile.instance_id);
        let Some(key) = active.stored.profile_cache_key.as_ref().filter(|_| active.profile_persisted) else {
            return Ok(Some((scope, crate::cache::SavedTabs::default())));
        };
        let tabs = crate::cache::read_tabs(&self.data_dir, key, &active.stored.account, &profile.instance_id)
            .map_err(|error| error.to_string())?.unwrap_or_default();
        Ok(Some((scope, tabs)))
    }

    // @spec CLIENT-130 CLIENT-132
    pub async fn save_tabs(&self, origin: &DigitalFortressOrigin, scope: &str, tabs: &crate::cache::SavedTabs) -> Result<(), String> {
        let state = self.state.lock().await;
        let active = state.active.as_ref().ok_or("Sign in before saving open tabs.")?;
        let profile = active.cached_profile.as_ref().ok_or("Connect and refresh your profile before saving open tabs.")?;
        if active.stored.account.origin != origin.as_str()
            || profile_scope(&active.stored.account, &profile.instance_id) != scope {
            return Err("The account changed before open tabs could be saved.".into());
        }
        let key = active.stored.profile_cache_key.as_ref().filter(|_| active.profile_persisted)
            .ok_or("Open tabs are kept in memory only: secure restart restoration is unavailable.")?;
        crate::cache::write_tabs(&self.data_dir, key, &active.stored.account, &profile.instance_id, tabs)
            .map_err(|error| format!("Open tabs were not saved for restart: {error}"))
    }

    pub async fn clear_saved_tabs(&self) -> Result<(), String> {
        let state = self.state.lock().await;
        let stored = match state.active.as_ref() {
            Some(active) => Some(active.stored.clone()),
            None => self.store.load().map_err(|error| format!("Could not read the saved tab account: {error}"))?,
        };
        if let Some(stored) = stored
            && let Some(instance) = stored.profile_instance_id.as_deref() {
            crate::cache::delete_tabs(&self.data_dir, &stored.account, instance)
                .map_err(|error| format!("Could not clear saved tabs: {error}"))?;
        }
        Ok(())
    }

    /// @spec CLIENT-112 CLIENT-113 CLIENT-139
    fn site_destination(&self, active: &Active, id: &str) -> Option<(String, String, bool)> {
        if let Some(id) = id.strip_prefix("personal:") {
            let cached = active.cached_profile.as_ref()?;
            let site = cached.profile.sites().get(id)?;
            return Some((site["name"].as_str()?.to_owned(), site["url"].as_str()?.to_owned(), false));
        }
        let id = id.strip_prefix("managed:").unwrap_or(id);
        let manifest = self.read(active)?;
        let site = manifest.manifest.sites.iter().find(|site| site.id == id && self.managed_site_visible(site))?;
        Some((site.name.clone(), site.url.clone()?, site.is_private))
    }

    /// Resolves and opens an app from the active authorized manifest.
    /// @spec CLIENT-045 CLIENT-090 CLIENT-139
    pub async fn launch_site_app(
        &self,
        origin: &DigitalFortressOrigin,
        site_id: &str,
        selection: &SiteApp,
        open: impl FnMut(&str) -> Result<(), String>,
    ) -> Result<(), String> {
        let SiteApp { name, store, scheme, store_id } = selection;
        let app = self
            .registered_site_app(origin, site_id, name, store, scheme, store_id)
            .await
            .ok_or("This app is not available in the active catalog.")?;
        open_registered_app(&app, open)
    }

    async fn registered_site_app(
        &self,
        origin: &DigitalFortressOrigin,
        site_id: &str,
        app_name: &str,
        store: &str,
        scheme: &str,
        store_id: &str,
    ) -> Option<SiteApp> {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        let active = state.active.as_ref()?;
        if active.stored.account.origin != origin.as_str() {
            return None;
        }
        if site_id.starts_with("personal:") { return None; }
        let site_id = site_id.strip_prefix("managed:").unwrap_or(site_id);
        let manifest = self.read(active)?;
        let site = manifest.manifest.sites.iter().find(|site| site.id == site_id && self.managed_site_visible(site))?;
        site.apps.iter().find(|app| {
            app.name == app_name
                && app.store.eq_ignore_ascii_case(store)
                && app.scheme == scheme
                && app.store_id == store_id
        }).cloned()
    }

    /// Resolves a managed HTTP site or a personal HTTP(S) site without trusting a UI URL.
    /// @spec CLIENT-091 CLIENT-113
    pub async fn http_site_url(&self, origin: &DigitalFortressOrigin, site_id: &str) -> Option<Url> {
        let mut state = self.state.lock().await;
        self.load(&mut state);
        let active = state.active.as_ref()?;
        if active.stored.account.origin != origin.as_str() {
            return None;
        }
        let (_, destination, _) = self.site_destination(active, site_id)?;
        let url = Url::parse(destination.trim()).ok()?;
        ((url.scheme() == "http" || (site_id.starts_with("personal:") && url.scheme() == "https"))
            && url.host().is_some()
            && url.username().is_empty()
            && url.password().is_none())
        .then_some(url)
    }

    /// Clears the account's cache and credentials and ends private mode.
    /// @spec CLIENT-021 CLIENT-141
    pub async fn sign_out(&self) -> Result<SessionView, SignInError> {
        let mut state = self.state.lock().await;
        self.set_private_mode(false);
        self.load(&mut state);
        if let Some(active) = state.active.as_ref()
            && let Some(instance) = active.stored.profile_instance_id.as_deref() {
            crate::cache::delete_tabs(&self.data_dir, &active.stored.account, instance)
                .map_err(|error| SignInError::TabCleanup(error.to_string()))?;
        }
        state.pending = None;
        state.pending_id = None;
        let must_delete_credentials = state
            .active
            .as_ref()
            .is_none_or(|active| active.credential_entry_may_exist);
        if must_delete_credentials {
            self.store.delete().map_err(|_| SignInError::CredentialDelete)?;
        }
        state.generation = state.generation.wrapping_add(1);
        let mut warning = None;
        if let Some(active) = state.active.take() {
            if let Err(error) = delete_cache(&self.data_dir, &active.stored.account) {
                warning = Some(error.to_string());
            }
            if let Some(instance) = active.stored.profile_instance_id.as_deref()
                && let Err(error) = delete_profile_cache(&self.data_dir, &active.stored.account, instance)
            {
                warning = Some(format!("Could not remove the account profile cache: {error}"));
            }
        }
        Ok(self.signed_out(warning))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::credentials::MemoryCredentialStore;
    use crate::oidc::DESKTOP_REDIRECT_URI;
    use crate::oidc::tests::{MockIdp, authorize, mock_idp};
    use crate::test_server::{TestServer, json};
    use std::sync::Mutex as StdMutex;

    const MANIFEST: &str = r#"{"schemaVersion":1,"name":"Home","description":"Family","sites":[{"id":"media","name":"Media","description":"","url":"https://media.example.com/watch","icon":"bi bi-film","categories":[],"usageInstructions":"","apps":[]},{"id":"legacy","name":"Legacy","description":"","url":"http://legacy.example.com","icon":"bi bi-globe","categories":[],"usageInstructions":"","apps":[]},{"id":"malformed","name":"Malformed","description":"","url":"https:media.example.com","icon":"bi bi-globe","categories":[],"usageInstructions":"","apps":[]},{"id":"credentialed","name":"Credentialed","description":"","url":"https://user@media.example.com","icon":"bi bi-globe","categories":[],"usageInstructions":"","apps":[]}]}"#;

    /// (status, etag) per manifest request.
    type Script = Vec<(u16, Option<&'static str>)>;

    #[derive(Default)]
    struct FaultingCredentialStore {
        inner: MemoryCredentialStore,
        fail_save: StdMutex<bool>,
        fail_delete: StdMutex<bool>,
    }

    impl FaultingCredentialStore {
        fn set_failures(&self, save: bool, delete: bool) {
            *self.fail_save.lock().unwrap() = save;
            *self.fail_delete.lock().unwrap() = delete;
        }
    }

    impl CredentialStore for FaultingCredentialStore {
        fn load(&self) -> Result<Option<StoredSession>, crate::credentials::CredentialError> {
            self.inner.load()
        }

        fn save(&self, session: &StoredSession) -> Result<(), crate::credentials::CredentialError> {
            if *self.fail_save.lock().unwrap() {
                return Err(crate::credentials::CredentialError("save failed".into()));
            }
            self.inner.save(session)
        }

        fn delete(&self) -> Result<(), crate::credentials::CredentialError> {
            if *self.fail_delete.lock().unwrap() {
                return Err(crate::credentials::CredentialError("delete failed".into()));
            }
            self.inner.delete()
        }
    }

    /// Digital Fortress script per manifest request; metadata always served.
    struct DigitalFortress {
        server: TestServer,
        script: Arc<StdMutex<Script>>,
        issuer: Arc<StdMutex<String>>,
        manifest: Arc<StdMutex<String>>,
        changes: Arc<StdMutex<Vec<crate::test_server::Response>>>,
        profiles: Arc<StdMutex<Vec<crate::test_server::Response>>>,
        profile_changes: Arc<StdMutex<Vec<crate::test_server::Response>>>,
    }

    async fn digital_fortress(idp: &MockIdp, script: Script) -> DigitalFortress {
        digital_fortress_with_issuer(idp.issuer(), script).await
    }

    async fn digital_fortress_with_issuer(issuer: String, script: Script) -> DigitalFortress {
        let script = Arc::new(StdMutex::new(script));
        let issuer = Arc::new(StdMutex::new(issuer));
        let metadata_issuer = issuer.clone();
        let manifest = Arc::new(StdMutex::new(MANIFEST.to_owned()));
        let response_manifest = manifest.clone();
        let s = script.clone();
        let changes = Arc::new(StdMutex::new(Vec::new()));
        let change_script = changes.clone();
        let profiles = Arc::new(StdMutex::new(Vec::new()));
        let profile_script = profiles.clone();
        let profile_changes = Arc::new(StdMutex::new(Vec::new()));
        let profile_change_script = profile_changes.clone();
        let server = TestServer::start(move |request| match request.path.as_str() {
            "/.well-known/digital-fortress-native-oidc" => json(
                200,
                serde_json::json!({
                    "issuer": metadata_issuer.lock().unwrap().clone(), "clientId": "digital-fortress-native",
                    "apiAudience": "digital-fortress-api", "scopes": ["openid", "offline_access"]
                })
                .to_string(),
            ),
            "/api/manifest" => {
                let mut script = s.lock().unwrap();
                let (status, etag) = if script.is_empty() { (200, Some("\"v1\"")) } else { script.remove(0) };
                let headers = etag.map(|e| vec![("ETag".to_string(), e.to_string())]).unwrap_or_default();
                match status {
                    200 => (200, headers, response_manifest.lock().unwrap().clone()),
                    status => (status, headers, String::new()),
                }
            }
            "/api/manifest/changes" => {
                let mut script = change_script.lock().unwrap();
                if script.is_empty() { (404, vec![], String::new()) } else { script.remove(0) }
            }
            "/api/profile/changes" => {
                let mut script = profile_change_script.lock().unwrap();
                if script.is_empty() { (404, vec![], String::new()) } else { script.remove(0) }
            }
            "/api/profile" | "/api/profile/sites" | "/api/profile/migrations/hide-offline-apps" => {
                let mut script = profile_script.lock().unwrap();
                if script.is_empty() { (503, vec![], String::new()) } else { script.remove(0) }
            }
            _ => (404, vec![], String::new()),
        })
        .await;
        DigitalFortress { server, script, issuer, manifest, changes, profiles, profile_changes }
    }

    impl DigitalFortress {
        fn set_issuer(&self, issuer: String) {
            *self.issuer.lock().unwrap() = issuer;
        }

        fn manifest_requests(&self) -> Vec<crate::test_server::Request> {
            self.server.requests().into_iter().filter(|r| r.path == "/api/manifest").collect()
        }

        fn change_requests(&self) -> Vec<crate::test_server::Request> {
            self.server.requests().into_iter().filter(|r| r.path == crate::live::CHANGES_PATH).collect()
        }

        fn profile_requests(&self) -> Vec<crate::test_server::Request> {
            self.server
                .requests()
                .into_iter()
                .filter(|r| r.path.starts_with("/api/profile") && r.path != crate::live::PROFILE_CHANGES_PATH)
                .collect()
        }

        fn profile_change_requests(&self) -> Vec<crate::test_server::Request> {
            self.server.requests().into_iter().filter(|r| r.path == crate::live::PROFILE_CHANGES_PATH).collect()
        }
    }

    fn profile_json(instance: &str, value: Option<bool>) -> serde_json::Value {
        let mut settings = serde_json::Map::new();
        if let Some(value) = value {
            settings.insert("hideOfflineApps".into(), value.into());
        }
        serde_json::json!({ "schemaVersion": 1, "instanceId": instance, "settings": settings, "sites": {} })
    }

    fn profile_response(status: u16, etag: &str, body: serde_json::Value) -> crate::test_server::Response {
        (status, vec![("ETag".into(), etag.into()), ("Content-Type".into(), "application/json".into())], body.to_string())
    }

    // @spec CLIENT-110 CLIENT-111 CLIENT-112 CLIENT-113 CLIENT-100
    #[tokio::test]
    async fn personal_sites_crud_and_launch_survive_managed_unavailability() {
        let id = "123e4567-e89b-42d3-a456-426614174000";
        let fields = serde_json::json!({"name":"Mine","url":"https://same.test","categories":["Tools"]});
        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        let mut created = fields.clone();
        created["id"] = id.into();
        let mut populated = profile_json("instance-a", Some(true));
        populated["sites"][id] = fields.clone();
        fortress.profiles.lock().unwrap().extend([
            profile_response(200, "\"p0\"", profile_json("instance-a", Some(true))),
            profile_response(201, "\"p1\"", created),
            (412, vec![], String::new()),
            profile_response(200, "\"p2\"", populated.clone()),
            profile_response(200, "\"p3\"", profile_json("instance-a", Some(true))),
        ]);
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(MemoryCredentialStore::default());
        let session = manager(dir.path(), store.clone());
        let origin = fortress.server.origin();
        sign_in(&session, &origin).await;
        let initial = session.refresh_profile(&origin).await;
        let scope = initial.scope.unwrap();
        let saved = session.save_personal_site(&origin, &scope, None, None, Some(fields.clone())).await;
        assert_eq!(saved.outcome, Some(ProfileOutcome::Saved));
        assert_eq!(saved.sites[id], fields);
        assert!(saved.hide_offline_apps);
        let key = format!("personal:{id}");
        assert_eq!(session.embedded_site(&origin, &key).await.unwrap().site_name, "Mine");
        assert_eq!(session.http_site_url(&origin, &key).await.unwrap().scheme(), "https");
        fortress.script.lock().unwrap().push((503, None));
        assert_eq!(session.refresh(&origin).await.status, SessionStatus::Unavailable);
        assert!(session.embedded_site(&origin, &key).await.is_some());
        assert!(session.embedded_site(&origin, "managed:media").await.is_none());
        let restored = manager(dir.path(), store).profile_startup(&origin).await;
        assert_eq!(restored.sites, saved.sites);
        assert!(!restored.can_write);
        let conflict = session.save_personal_site(&origin, &scope, Some(id), None, Some(fields)).await;
        assert_eq!(conflict.outcome, Some(ProfileOutcome::Conflict));
        assert!(conflict.can_write);
        let deleted = session.save_personal_site(&origin, &scope, Some(id), None, None).await;
        assert_eq!(deleted.outcome, Some(ProfileOutcome::Saved));
        assert!(deleted.sites.is_empty());
        let requests = fortress.profile_requests();
        assert_eq!(requests[1].path, "/api/profile/sites");
        assert_eq!(requests[1].method, "POST");
        assert_eq!(requests[1].header("if-match"), Some("\"p0\""));
        assert_eq!(requests[1].header("authorization"), Some("Bearer access-1"));
        assert_eq!(requests[4].header("if-match"), Some("\"p2\""));
        assert_eq!(serde_json::from_str::<serde_json::Value>(&requests[4].body).unwrap(), serde_json::json!({"sites":{id:null}}));
        session.sign_out().await.unwrap();
        assert!(session.embedded_site(&origin, &key).await.is_none());
    }

    // @spec CLIENT-110 CLIENT-111 CLIENT-112 CLIENT-113
    #[tokio::test]
    async fn personal_edits_are_conditional_validated_and_source_isolated() {
        let id = "123e4567-e89b-42d3-a456-426614174000";
        let other_id = "123e4567-e89b-42d3-a456-426614174001";
        let fields = serde_json::json!({"name":"Mine","url":"https://same.test","description":"Old","icon":"bi bi-globe","categories":["Old"]});
        let mut initial = profile_json("instance-a", Some(false));
        initial["sites"] = serde_json::json!({id:fields, other_id:{"name":"Other","url":"https://same.test"}});
        let mut edited = initial.clone();
        edited["sites"][id] = serde_json::json!({"name":"Edited","url":"http://plain.test"});
        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        *fortress.manifest.lock().unwrap() = serde_json::json!({
            "schemaVersion":1,"name":"Home","description":"","sites":[
                {"id":id,"name":"Managed","url":"https://managed.test","description":"","icon":"bi bi-globe","categories":[],"usageInstructions":"","apps":[]},
                {"id":format!("personal:{id}"),"name":"Prefix collision","url":"https://collision.test","description":"","icon":"bi bi-globe","categories":[],"usageInstructions":"","apps":[]}
            ]
        }).to_string();
        fortress.profiles.lock().unwrap().extend([
            profile_response(200, "\"p0\"", initial.clone()),
            profile_response(200, "\"p1\"", edited.clone()),
            (404, vec![], String::new()),
            profile_response(200, "\"p2\"", edited),
            (503, vec![], String::new()),
        ]);
        let dir = tempfile::tempdir().unwrap();
        let session = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = fortress.server.origin();
        sign_in(&session, &origin).await;
        let loaded = session.refresh_profile(&origin).await;
        let scope = loaded.scope.unwrap();
        assert_eq!(loaded.sites.len(), 2);
        assert_eq!(session.embedded_site(&origin, &format!("managed:{id}")).await.unwrap().site_name, "Managed");
        assert_eq!(session.embedded_site(&origin, &format!("managed:personal:{id}")).await.unwrap().site_name, "Prefix collision");
        assert_eq!(session.embedded_site(&origin, &format!("personal:{id}")).await.unwrap().site_name, "Mine");
        for invalid in [
            serde_json::json!({"name":" ","url":"https://same.test"}),
            serde_json::json!({"name":"Bad","url":"https://user:password@same.test"}),
            serde_json::json!({"name":"Bad","url":"javascript:alert(1)"}),
            serde_json::json!({"name":"Bad","url":"https://same.test","roles":["admin"]}),
        ] {
            let rejected = session.save_personal_site(&origin, &scope, Some(id), None, Some(invalid)).await;
            assert_eq!(rejected.outcome, Some(ProfileOutcome::Failed));
            assert_eq!(rejected.sites[id], initial["sites"][id]);
        }
        assert_eq!(fortress.profile_requests().len(), 1);
        // @spec CLIENT-121: a draft based on an older version of the site is not saved over a pushed change.
        let changed_basis = serde_json::json!({"name":"Before another session's edit","url":"https://mine.test"});
        let stale = session.save_personal_site(&origin, &scope, Some(id), Some(&changed_basis), Some(serde_json::json!({
            "name":"Edited","url":"http://plain.test"
        }))).await;
        assert_eq!(stale.outcome, Some(ProfileOutcome::Conflict));
        assert!(stale.error.unwrap().contains("changed in another session"));
        assert_eq!(stale.sites[id], initial["sites"][id]);
        assert_eq!(fortress.profile_requests().len(), 1);
        let saved = session.save_personal_site(&origin, &scope, Some(id), Some(&initial["sites"][id]), Some(serde_json::json!({
            "name":" Edited ","url":" http://plain.test "
        }))).await;
        assert_eq!(saved.outcome, Some(ProfileOutcome::Saved));
        assert_eq!(saved.sites[id]["name"], "Edited");
        assert!(session.embedded_site(&origin, &format!("personal:{id}")).await.is_none());
        assert_eq!(session.http_site_url(&origin, &format!("personal:{id}")).await.unwrap().scheme(), "http");
        let requests = fortress.profile_requests();
        assert_eq!(requests[1].method, "PATCH");
        assert_eq!(requests[1].header("if-match"), Some("\"p0\""));
        assert_eq!(requests[1].header("content-type"), Some("application/merge-patch+json"));
        assert_eq!(serde_json::from_str::<serde_json::Value>(&requests[1].body).unwrap(), serde_json::json!({
            "sites":{id:{"name":"Edited","url":"http://plain.test","description":null,"icon":null,"categories":null}}
        }));
        let conflict = session.save_personal_site(&origin, &scope, Some(id), None, None).await;
        assert_eq!(conflict.outcome, Some(ProfileOutcome::Conflict));
        assert_eq!(fortress.profile_requests().len(), 4);
        let failed = session.save_personal_site(&origin, &scope, Some(id), None, None).await;
        assert_eq!(failed.status, ProfileStatus::Stale);
        assert!(!failed.can_write);
        assert_eq!(failed.sites, conflict.sites);
        session.save_personal_site(&origin, &scope, Some(id), None, None).await;
        assert_eq!(fortress.profile_requests().len(), 5);
        idp.behavior.lock().unwrap().subject_override = Some("another-account".into());
        sign_in(&session, &origin).await;
        assert!(session.embedded_site(&origin, &format!("personal:{other_id}")).await.is_none());
        assert!(session.profile_startup(&origin).await.sites.is_empty());
        session.save_personal_site(&origin, &scope, None, None, Some(fields)).await;
        assert_eq!(fortress.profile_requests().len(), 5);
    }

    fn manager(dir: &std::path::Path, store: Arc<dyn CredentialStore>) -> SessionManager {
        SessionManager::new(
            crate::http_client().unwrap(),
            OriginPolicy::AllowHttpLoopback,
            dir.to_path_buf(),
            store,
        )
    }

    async fn sign_in(manager: &SessionManager, origin: &DigitalFortressOrigin) -> SessionView {
        let url = manager.begin_sign_in(origin, DESKTOP_REDIRECT_URI).await.unwrap();
        let callback = authorize(&crate::http_client().unwrap(), &url, DESKTOP_REDIRECT_URI).await;
        manager.complete_sign_in(origin, &callback).await.unwrap();
        manager.refresh(origin).await
    }

    // @spec CLIENT-099 CLIENT-111 CLIENT-107 CLIENT-108
    #[tokio::test]
    async fn profile_read_and_conditional_save_keep_tokens_in_rust() {
        use crate::profile::{ProfileOutcome, ProfileStatus};

        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        fortress.profiles.lock().unwrap().extend([
            profile_response(200, "\"p0\"", profile_json("instance-a", None)),
            profile_response(200, "\"p1\"", profile_json("instance-a", Some(true))),
        ]);
        let dir = tempfile::tempdir().unwrap();
        let session = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = fortress.server.origin();
        sign_in(&session, &origin).await;

        let loaded = session.refresh_profile(&origin).await;
        assert_eq!(loaded.status, ProfileStatus::UpToDate);
        assert!(!loaded.hide_offline_apps);
        assert!(!loaded.is_set);
        let saved = session.save_hide_offline_apps(&origin, loaded.scope.as_deref().unwrap(), true).await;
        assert_eq!(saved.outcome, Some(ProfileOutcome::Saved));
        assert!(saved.hide_offline_apps);
        let requests = fortress.profile_requests();
        assert_eq!(requests.len(), 2);
        assert_eq!(requests[0].header("authorization"), Some("Bearer access-1"));
        assert_eq!(requests[1].header("if-match"), Some("\"p0\""));
        assert_eq!(requests[1].header("content-type"), Some("application/merge-patch+json"));
        assert_eq!(serde_json::from_str::<serde_json::Value>(&requests[1].body).unwrap(),
            serde_json::json!({"settings":{"hideOfflineApps":true}}));
        assert!(!serde_json::to_string(&saved).unwrap().contains("access-1"));
    }

    // @spec CLIENT-111 CLIENT-107 CLIENT-108
    #[tokio::test]
    async fn migration_retries_one_conflict_with_same_id_and_server_value_wins() {
        use crate::profile::ProfileOutcome;

        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        let explicit_false = profile_json("instance-a", Some(false));
        fortress.profiles.lock().unwrap().extend([
            profile_response(200, "\"p0\"", profile_json("instance-a", None)),
            (412, vec![], String::new()),
            profile_response(200, "\"p1\"", explicit_false.clone()),
            profile_response(200, "\"p2\"", serde_json::json!({"outcome":"skipped","profile":explicit_false})),
        ]);
        let dir = tempfile::tempdir().unwrap();
        let session = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = fortress.server.origin();
        sign_in(&session, &origin).await;

        let loaded = session.refresh_profile(&origin).await;
        let migrated = session.migrate_hide_offline_apps(
            &origin, loaded.scope.as_deref().unwrap(), "123e4567-e89b-42d3-a456-426614174000", true,
        ).await;
        assert_eq!(migrated.outcome, Some(ProfileOutcome::Skipped));
        assert!(!migrated.hide_offline_apps);
        assert!(migrated.is_set);
        let requests = fortress.profile_requests();
        assert_eq!(requests.len(), 4);
        assert_eq!(requests[1].body, requests[3].body);
        assert_eq!(requests[1].header("if-match"), Some("\"p0\""));
        assert_eq!(requests[3].header("if-match"), Some("\"p1\""));
    }

    // @spec CLIENT-111 CLIENT-108
    #[tokio::test]
    async fn migration_conflict_does_not_retry_against_a_replaced_instance() {
        use crate::profile::ProfileOutcome;

        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        fortress.profiles.lock().unwrap().extend([
            profile_response(200, "\"a0\"", profile_json("instance-a", None)),
            (412, vec![], String::new()),
            profile_response(200, "\"b0\"", profile_json("instance-b", None)),
        ]);
        let dir = tempfile::tempdir().unwrap();
        let session = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = fortress.server.origin();
        sign_in(&session, &origin).await;
        let loaded = session.refresh_profile(&origin).await;
        let migrated = session.migrate_hide_offline_apps(
            &origin, loaded.scope.as_deref().unwrap(), "123e4567-e89b-42d3-a456-426614174000", true,
        ).await;
        assert_eq!(migrated.outcome, Some(ProfileOutcome::Failed));
        assert_ne!(migrated.scope, loaded.scope);
        assert_eq!(fortress.profile_requests().len(), 3);
    }

    // @spec CLIENT-130 CLIENT-131 CLIENT-132
    #[tokio::test]
    async fn saved_tabs_wait_for_current_validation_and_clear_on_sign_out() {
        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        fortress.profiles.lock().unwrap().extend([
            profile_response(200, "\"p0\"", profile_json("instance-a", None)),
            profile_response(200, "\"p0\"", profile_json("instance-a", None)),
        ]);
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(MemoryCredentialStore::default());
        let session = manager(dir.path(), store.clone());
        let origin = fortress.server.origin();
        sign_in(&session, &origin).await;
        let profile = session.refresh_profile(&origin).await;
        let mut tabs = crate::cache::SavedTabs::default();
        tabs.select_or_add("managed:media");
        session.save_tabs(&origin, profile.scope.as_deref().unwrap(), &tabs).await.unwrap();
        assert!(session.save_tabs(&origin, "wrong-scope", &tabs).await.is_err());
        let restarted = manager(dir.path(), store.clone());
        restarted.startup(&origin).await;
        assert_eq!(restarted.saved_tabs(&origin).await.unwrap(), None);
        restarted.refresh(&origin).await;
        assert_eq!(restarted.saved_tabs(&origin).await.unwrap(), None);
        restarted.refresh_profile(&origin).await;
        assert_eq!(restarted.saved_tabs(&origin).await.unwrap().unwrap().1, tabs);
        let scope = restarted.tab_restoration_scope(&origin).await.unwrap();
        assert!(restarted.restoration_site(&origin, &scope, "managed:media").await.unwrap().is_some());
        assert!(restarted.restoration_site(&origin, "obsolete-scope", "managed:media").await.is_err());
        restarted.state.lock().await.active.as_mut().unwrap().profile_ready = false;
        assert_eq!(restarted.tab_restoration_scope(&origin).await, None);
        assert!(restarted.embedded_site(&origin, "managed:media").await.is_some());
        assert!(restarted.restoration_site(&origin, &scope, "managed:media").await.is_err());
        restarted.state.lock().await.active.as_mut().unwrap().profile_ready = true;
        restarted.state.lock().await.active.as_mut().unwrap().manifest_ready = false;
        assert!(restarted.restoration_site(&origin, &scope, "managed:media").await.is_err());
        let owner = store.load().unwrap().unwrap().account;
        restarted.sign_out().await.unwrap();
        assert!(!crate::cache::tabs_path(dir.path(), &owner, "instance-a").exists());
    }

    // @spec CLIENT-130 CLIENT-132
    #[tokio::test]
    async fn tab_saving_reports_memory_only_storage_and_instance_changes_clear_old_tabs() {
        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        fortress.profiles.lock().unwrap().extend([
            profile_response(200, "\"p0\"", profile_json("instance-a", None)),
            profile_response(200, "\"p1\"", profile_json("instance-b", None)),
            profile_response(200, "\"p1\"", profile_json("instance-b", None)),
        ]);
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(MemoryCredentialStore::default());
        let session = manager(dir.path(), store.clone());
        let origin = fortress.server.origin();
        sign_in(&session, &origin).await;
        let first = session.refresh_profile(&origin).await;
        let mut tabs = crate::cache::SavedTabs::default();
        tabs.select_or_add("managed:media");
        session.save_tabs(&origin, first.scope.as_deref().unwrap(), &tabs).await.unwrap();
        let owner = store.load().unwrap().unwrap().account;
        session.refresh_profile(&origin).await;
        assert!(!crate::cache::tabs_path(dir.path(), &owner, "instance-a").exists());
        let memory = manager(dir.path(), Arc::new(MemoryCredentialStore::unavailable()));
        sign_in(&memory, &origin).await;
        let profile = memory.refresh_profile(&origin).await;
        assert!(memory.save_tabs(&origin, profile.scope.as_deref().unwrap(), &tabs).await.unwrap_err().contains("memory only"));
    }

    // @spec CLIENT-100 CLIENT-110 CLIENT-108 CLIENT-109
    // @spec CLIENT-131 CLIENT-132
    #[tokio::test]
    async fn failed_previous_instance_tab_cleanup_invalidates_old_profile_until_retry() {
        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        fortress.profiles.lock().unwrap().extend([
            profile_response(200, "\"p0\"", profile_json("instance-a", None)),
            profile_response(200, "\"p1\"", profile_json("instance-b", None)),
            profile_response(200, "\"p1\"", profile_json("instance-b", None)),
        ]);
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(MemoryCredentialStore::default());
        let session = manager(dir.path(), store.clone());
        let origin = fortress.server.origin();
        sign_in(&session, &origin).await;
        let first = session.refresh_profile(&origin).await;
        let stored = store.load().unwrap().unwrap();
        let path = crate::cache::tabs_path(dir.path(), &stored.account, "instance-a");
        std::fs::create_dir_all(&path).unwrap();
        let failed = session.refresh_profile(&origin).await;
        assert!(failed.error.as_ref().unwrap().contains("previous instance"));
        assert_ne!(session.tab_scope(&origin).await, first.scope);
        assert!(session.saved_tabs(&origin).await.unwrap().is_none());
        assert!(session.restoration_site(&origin, first.scope.as_deref().unwrap(), "managed:media").await.is_err());
        {
            let state = session.state.lock().await;
            let active = state.active.as_ref().unwrap();
            assert!(active.cached_profile.is_none());
            assert!(!active.profile_ready);
            assert_eq!(active.stored.profile_instance_id.as_deref(), Some("instance-a"));
        }
        std::fs::remove_dir(&path).unwrap();
        let retried = session.refresh_profile(&origin).await;
        assert!(retried.error.is_none());
        assert_ne!(retried.scope, first.scope);
        assert_eq!(store.load().unwrap().unwrap().profile_instance_id.as_deref(), Some("instance-b"));
    }

    // @spec CLIENT-100 CLIENT-110 CLIENT-108 CLIENT-109
    #[tokio::test]
    async fn encrypted_profile_cache_is_scoped_stale_and_independent_of_manifest_key_rotation() {
        use crate::profile::ProfileStatus;

        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        let mut profile = profile_json("instance-a", Some(true));
        let id = "123e4567-e89b-42d3-a456-426614174000";
        profile["sites"][id] = serde_json::json!({"name":"Personal cache","url":"https://personal.test"});
        fortress.profiles.lock().unwrap().push(profile_response(200, "\"p0\"", profile));
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(MemoryCredentialStore::default());
        let session = manager(dir.path(), store.clone());
        let origin = fortress.server.origin();
        sign_in(&session, &origin).await;
        let loaded = session.refresh_profile(&origin).await;
        assert!(loaded.hide_offline_apps);
        let stored = store.load().unwrap().unwrap();
        let path = crate::cache::profile_cache_path(dir.path(), &stored.account, "instance-a");
        let ciphertext = std::fs::read(&path).unwrap();
        assert!(!String::from_utf8_lossy(&ciphertext).contains("hideOfflineApps"));
        assert!(!String::from_utf8_lossy(&ciphertext).contains("Personal cache"));
        assert!(!crate::cache::profile_cache_path(dir.path(), &stored.account, "instance-b").exists());

        let manifest_path = crate::cache::cache_path(dir.path(), &stored.account);
        std::fs::remove_file(&manifest_path).unwrap();
        std::fs::create_dir(&manifest_path).unwrap();
        let generation = session.live_generation(&origin).await.unwrap();
        session.invalidate_if_current(&origin, generation).await.unwrap();
        assert_ne!(store.load().unwrap().unwrap().cache_key, stored.cache_key);
        let restarted = manager(dir.path(), store);
        let cached = restarted.profile_startup(&origin).await;
        assert_eq!(cached.status, ProfileStatus::Stale);
        assert!(!cached.can_write);
        assert!(cached.hide_offline_apps);
        assert_eq!(cached.sites, loaded.sites);
        assert!(restarted.embedded_site(&origin, &format!("personal:{id}")).await.is_some());
        assert!(restarted.startup(&origin).await.manifest.is_none());
    }

    // @spec CLIENT-100 CLIENT-110 CLIENT-108
    #[tokio::test]
    async fn profile_cache_is_not_persisted_without_secure_credentials() {
        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        fortress.profiles.lock().unwrap().push(profile_response(200, "\"p0\"", profile_json("instance-a", Some(false))));
        let dir = tempfile::tempdir().unwrap();
        let session = manager(dir.path(), Arc::new(MemoryCredentialStore::unavailable()));
        let origin = fortress.server.origin();
        sign_in(&session, &origin).await;
        let profile = session.refresh_profile(&origin).await;
        assert!(profile.is_set);
        assert!(!profile.hide_offline_apps);
        assert!(!dir.path().join(crate::cache::PROFILE_CACHE_DIR).exists());
    }

    // @spec CLIENT-100 CLIENT-111 CLIENT-108
    #[tokio::test]
    async fn changing_instance_replaces_the_cache_and_rejects_the_old_scope() {
        use crate::profile::{ProfileOutcome, ProfileStatus};

        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        fortress.profiles.lock().unwrap().extend([
            profile_response(200, "\"a0\"", profile_json("instance-a", Some(true))),
            profile_response(200, "\"b0\"", profile_json("instance-b", Some(false))),
        ]);
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(MemoryCredentialStore::default());
        let session = manager(dir.path(), store.clone());
        let origin = fortress.server.origin();
        sign_in(&session, &origin).await;
        let first = session.refresh_profile(&origin).await;
        let stored = store.load().unwrap().unwrap();
        let account = stored.account;
        let old_key = stored.profile_cache_key.unwrap();
        let first_path = crate::cache::profile_cache_path(dir.path(), &account, "instance-a");
        assert!(first_path.exists());

        let second = session.refresh_profile(&origin).await;
        assert_ne!(first.scope, second.scope);
        assert!(!second.hide_offline_apps);
        assert_ne!(store.load().unwrap().unwrap().profile_cache_key.unwrap(), old_key);
        assert!(!first_path.exists());
        let rejected = session.migrate_hide_offline_apps(
            &origin, first.scope.as_deref().unwrap(), "123e4567-e89b-42d3-a456-426614174000", true,
        ).await;
        assert_eq!(rejected.outcome, Some(ProfileOutcome::Failed));
        assert_eq!(fortress.profile_requests().len(), 2);
        let cached = manager(dir.path(), store).profile_startup(&origin).await;
        assert_eq!(cached.status, ProfileStatus::Stale);
        assert_eq!(cached.scope, second.scope);
        assert!(!cached.hide_offline_apps);
    }

    // @spec CLIENT-100 CLIENT-108 CLIENT-109
    #[tokio::test]
    async fn failed_instance_metadata_and_cache_removal_invalidate_old_credentials() {
        use crate::profile::ProfileStatus;

        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        fortress.profiles.lock().unwrap().extend([
            profile_response(200, "\"a0\"", profile_json("instance-a", Some(true))),
            profile_response(200, "\"b0\"", profile_json("instance-b", Some(false))),
        ]);
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(FaultingCredentialStore::default());
        let session = manager(dir.path(), store.clone());
        let origin = fortress.server.origin();
        sign_in(&session, &origin).await;
        session.refresh_profile(&origin).await;
        let account = store.load().unwrap().unwrap().account;
        let path = crate::cache::profile_cache_path(dir.path(), &account, "instance-a");
        std::fs::remove_file(&path).unwrap();
        std::fs::create_dir(&path).unwrap();
        store.set_failures(true, false);

        let current = session.refresh_profile(&origin).await;
        assert_eq!(current.status, ProfileStatus::UpToDate);
        assert!(!current.hide_offline_apps);
        assert!(current.error.is_some());
        assert!(store.load().unwrap().is_none());
        assert_eq!(manager(dir.path(), store).profile_startup(&origin).await.status, ProfileStatus::SignedOut);
    }

    // @spec CLIENT-100 CLIENT-108 CLIENT-109
    #[tokio::test]
    async fn instance_change_invalidates_old_credentials_after_refresh_token_persistence_fails() {
        use crate::profile::ProfileStatus;

        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        fortress.profiles.lock().unwrap().extend([
            profile_response(200, "\"a0\"", profile_json("instance-a", Some(true))),
            (401, vec![], String::new()),
            profile_response(200, "\"b0\"", profile_json("instance-b", Some(false))),
        ]);
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(FaultingCredentialStore::default());
        let session = manager(dir.path(), store.clone());
        let origin = fortress.server.origin();
        sign_in(&session, &origin).await;
        session.refresh_profile(&origin).await;
        let account = store.load().unwrap().unwrap().account;
        let path = crate::cache::profile_cache_path(dir.path(), &account, "instance-a");
        std::fs::remove_file(&path).unwrap();
        std::fs::create_dir(&path).unwrap();
        store.set_failures(true, false);

        let current = session.refresh_profile(&origin).await;
        assert_eq!(current.status, ProfileStatus::UpToDate);
        assert!(!current.hide_offline_apps);
        assert!(current.error.is_some());
        assert_eq!(fortress.profile_requests()[2].header("authorization"), Some("Bearer access-2"));
        assert!(store.load().unwrap().is_none());
        assert_eq!(manager(dir.path(), store).profile_startup(&origin).await.status, ProfileStatus::SignedOut);
    }

    // @spec CLIENT-100 CLIENT-108 CLIENT-109
    #[tokio::test]
    async fn instance_change_fails_closed_when_old_cache_and_credentials_cannot_be_invalidated() {
        use crate::profile::ProfileStatus;

        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        fortress.profiles.lock().unwrap().extend([
            profile_response(200, "\"a0\"", profile_json("instance-a", Some(true))),
            profile_response(200, "\"b0\"", profile_json("instance-b", Some(false))),
            profile_response(200, "\"b1\"", profile_json("instance-b", Some(false))),
        ]);
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(FaultingCredentialStore::default());
        let session = manager(dir.path(), store.clone());
        let origin = fortress.server.origin();
        sign_in(&session, &origin).await;
        session.refresh_profile(&origin).await;
        let account = store.load().unwrap().unwrap().account;
        let path = crate::cache::profile_cache_path(dir.path(), &account, "instance-a");
        std::fs::remove_file(&path).unwrap();
        std::fs::create_dir(&path).unwrap();
        store.set_failures(true, true);

        let rejected = session.refresh_profile(&origin).await;
        assert_eq!(rejected.status, ProfileStatus::Failed);
        assert_eq!(rejected.scope, None);
        assert!(!rejected.can_write);
        assert!(rejected.error.unwrap().contains("previous instance"));
        store.set_failures(false, false);
        let retried = session.refresh_profile(&origin).await;
        assert_eq!(retried.status, ProfileStatus::UpToDate);
        assert!(!retried.hide_offline_apps);
        assert_eq!(store.load().unwrap().unwrap().profile_instance_id.as_deref(), Some("instance-b"));
    }

    // @spec CLIENT-100 CLIENT-108
    #[tokio::test]
    async fn changing_account_clears_the_previous_profile_and_rejects_old_writes() {
        use crate::profile::{ProfileOutcome, ProfileStatus};

        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        fortress.profiles.lock().unwrap().extend([
            profile_response(200, "\"a0\"", profile_json("instance-a", Some(true))),
            profile_response(200, "\"b0\"", profile_json("instance-a", Some(false))),
        ]);
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(MemoryCredentialStore::default());
        let session = manager(dir.path(), store.clone());
        let origin = fortress.server.origin();
        sign_in(&session, &origin).await;
        let alice = session.refresh_profile(&origin).await;
        let alice_account = store.load().unwrap().unwrap().account;
        let alice_path = crate::cache::profile_cache_path(dir.path(), &alice_account, "instance-a");

        idp.behavior.lock().unwrap().subject_override = Some("bob".into());
        sign_in(&session, &origin).await;
        assert!(!alice_path.exists());
        let startup = session.profile_startup(&origin).await;
        assert_eq!(startup.status, ProfileStatus::Loading);
        assert_eq!(startup.scope, None);
        let rejected = session.save_hide_offline_apps(&origin, alice.scope.as_deref().unwrap(), true).await;
        assert_eq!(rejected.outcome, Some(ProfileOutcome::Failed));
        assert_eq!(fortress.profile_requests().len(), 1);
        let bob = session.refresh_profile(&origin).await;
        assert_ne!(alice.scope, bob.scope);
        assert!(!bob.hide_offline_apps);
        session.sign_out().await.unwrap();
        assert_eq!(session.profile_startup(&origin).await.status, ProfileStatus::SignedOut);
    }

    // @spec CLIENT-110 CLIENT-107 CLIENT-108
    #[tokio::test]
    async fn stale_save_refetches_and_requires_an_explicit_retry() {
        use crate::profile::ProfileOutcome;

        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        fortress.profiles.lock().unwrap().extend([
            profile_response(200, "\"p0\"", profile_json("instance-a", None)),
            (412, vec![], String::new()),
            profile_response(200, "\"p1\"", profile_json("instance-a", Some(false))),
            profile_response(200, "\"p2\"", profile_json("instance-a", Some(true))),
        ]);
        let dir = tempfile::tempdir().unwrap();
        let session = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = fortress.server.origin();
        sign_in(&session, &origin).await;
        let loaded = session.refresh_profile(&origin).await;
        let scope = loaded.scope.unwrap();

        let conflict = session.save_hide_offline_apps(&origin, &scope, true).await;
        assert_eq!(conflict.outcome, Some(ProfileOutcome::Conflict));
        assert!(conflict.can_write);
        assert!(!conflict.hide_offline_apps);
        assert_eq!(fortress.profile_requests().len(), 3);
        let saved = session.save_hide_offline_apps(&origin, &scope, true).await;
        assert_eq!(saved.outcome, Some(ProfileOutcome::Saved));
        assert_eq!(fortress.profile_requests()[3].header("if-match"), Some("\"p1\""));
    }

    // @spec CLIENT-110 CLIENT-107 CLIENT-109
    #[tokio::test]
    async fn a_failed_save_is_not_queued_and_authentication_failures_keep_the_cache() {
        use crate::profile::{ProfileOutcome, ProfileStatus};

        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        fortress.profiles.lock().unwrap().extend([
            profile_response(200, "\"p0\"", profile_json("instance-a", Some(true))),
            (503, vec![], String::new()),
            (401, vec![], String::new()),
            (401, vec![], String::new()),
        ]);
        let dir = tempfile::tempdir().unwrap();
        let session = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = fortress.server.origin();
        sign_in(&session, &origin).await;
        let loaded = session.refresh_profile(&origin).await;
        let scope = loaded.scope.unwrap();
        let failed = session.save_hide_offline_apps(&origin, &scope, false).await;
        assert_eq!(failed.status, ProfileStatus::Stale);
        assert_eq!(failed.outcome, Some(ProfileOutcome::Failed));
        assert!(failed.hide_offline_apps);
        assert!(!failed.can_write);
        session.save_hide_offline_apps(&origin, &scope, false).await;
        assert_eq!(fortress.profile_requests().len(), 2);
        let auth = session.refresh_profile(&origin).await;
        assert_eq!(auth.status, ProfileStatus::SignInRequired);
        assert!(auth.hide_offline_apps);
        assert_eq!(fortress.profile_requests()[3].header("authorization"), Some("Bearer access-2"));
    }

    // @spec CLIENT-111 CLIENT-107 CLIENT-109
    #[tokio::test]
    async fn unconfirmed_save_and_invalid_refresh_never_replace_the_last_valid_value() {
        use crate::profile::{ProfileOutcome, ProfileStatus};

        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        fortress.profiles.lock().unwrap().extend([
            profile_response(200, "\"p0\"", profile_json("instance-a", Some(false))),
            profile_response(200, "\"p1\"", profile_json("instance-a", Some(false))),
            profile_response(200, "\"p2\"", serde_json::json!({"schemaVersion":2,"instanceId":"instance-a","settings":{},"sites":{}})),
            profile_response(200, "W/\"p3\"", profile_json("instance-a", Some(true))),
        ]);
        let dir = tempfile::tempdir().unwrap();
        let session = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = fortress.server.origin();
        sign_in(&session, &origin).await;
        let loaded = session.refresh_profile(&origin).await;
        let failed = session.save_hide_offline_apps(&origin, loaded.scope.as_deref().unwrap(), true).await;
        assert_eq!(failed.outcome, Some(ProfileOutcome::Failed));
        assert!(!failed.hide_offline_apps);
        let invalid = session.refresh_profile(&origin).await;
        assert_eq!(invalid.status, ProfileStatus::Stale);
        assert!(!invalid.hide_offline_apps);
        assert!(invalid.error.unwrap().contains("invalid"));
        let weak_etag = session.refresh_profile(&origin).await;
        assert_eq!(weak_etag.status, ProfileStatus::Stale);
        assert!(!weak_etag.hide_offline_apps);
        assert!(weak_etag.error.unwrap().contains("invalid"));
    }

    // @spec CLIENT-016 CLIENT-038 CLIENT-039
    #[tokio::test]
    async fn signs_in_fetches_manifest_and_persists_session() {
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(MemoryCredentialStore::default());
        let manager = manager(dir.path(), store.clone());

        let view = sign_in(&manager, &digital_fortress.server.origin()).await;
        assert_eq!(view.status, SessionStatus::UpToDate);
        assert_eq!(view.manifest.unwrap().name, "Home");
        assert_eq!(view.warning, None);
        let request = &digital_fortress.manifest_requests()[0];
        assert_eq!(request.method, "GET");
        assert_eq!(request.header("authorization"), Some("Bearer access-1"));
        assert_eq!(request.header("if-none-match"), None);

        let stored = store.load().unwrap().unwrap();
        assert_eq!(stored.account.subject, "alice");
        assert_eq!(stored.account.issuer, idp.issuer());
        assert_eq!(stored.account.origin, digital_fortress.server.origin().as_str());
        assert_eq!(stored.refresh_token.as_deref(), Some("refresh-1"));
    }

    // @spec CLIENT-106
    #[tokio::test]
    async fn sign_in_without_refresh_token_warns_that_session_will_not_survive_restart() {
        let idp = mock_idp().await;
        idp.behavior.lock().unwrap().omit_refresh_token = true;
        let digital_fortress = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(MemoryCredentialStore::default());
        let manager = manager(dir.path(), store.clone());

        let view = sign_in(&manager, &digital_fortress.server.origin()).await;

        assert_eq!(view.status, SessionStatus::UpToDate);
        assert_eq!(view.warning.as_deref(), Some(NOT_PERSISTED_WARNING));
        assert_eq!(store.load().unwrap().unwrap().refresh_token, None);
    }

    // @spec CLIENT-121
    #[tokio::test]
    async fn profile_views_identify_the_session_they_belong_to() {
        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let manager = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = fortress.server.origin();

        assert_eq!(manager.profile_startup(&origin).await.session, None);
        sign_in(&manager, &origin).await;
        let first = manager.refresh_profile(&origin).await.session;
        assert_eq!(first, manager.live_generation(&origin).await);
        sign_in(&manager, &origin).await;
        let second = manager.refresh_profile(&origin).await.session;

        assert!(first.is_some() && second.is_some() && first != second);
        assert_eq!(second, manager.live_generation(&origin).await);
    }

    // @spec CLIENT-084
    #[tokio::test]
    async fn session_views_have_increasing_revisions() {
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let manager = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = digital_fortress.server.origin();

        let startup = manager.startup(&origin).await;
        let refresh = manager.refresh(&origin).await;

        assert!(refresh.revision > startup.revision);
    }

    // @spec CLIENT-050 CLIENT-063
    #[tokio::test]
    async fn embedded_site_is_resolved_only_from_the_active_manifest_and_requires_https() {
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let manager = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = digital_fortress.server.origin();
        sign_in(&manager, &origin).await;

        let embedded = manager.embedded_site(&origin, "media").await.unwrap();
        assert_eq!(embedded.site_name, "Media");
        assert_eq!(embedded.site_url.as_str(), "https://media.example.com/watch");
        assert_eq!(embedded.issuer_origin, idp.issuer());
        assert!(manager.embedded_site(&origin, "unknown").await.is_none());
        assert!(manager.embedded_site(&origin, "legacy").await.is_none());
        assert!(manager.embedded_site(&origin, "malformed").await.is_none());
        assert!(manager.embedded_site(&origin, "credentialed").await.is_none());

        let other_origin = DigitalFortressOrigin::parse("https://other.example.com", OriginPolicy::HttpsOnly).unwrap();
        assert!(manager.embedded_site(&other_origin, "media").await.is_none());
    }

    // @spec CLIENT-090 CLIENT-091
    #[tokio::test]
    async fn launch_destinations_are_resolved_only_from_available_active_manifest_sites() {
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![]).await;
        let mut manifest: serde_json::Value = serde_json::from_str(MANIFEST).unwrap();
        manifest["sites"][0]["apps"] = serde_json::json!([{
            "name": "Player",
            "scheme": "player://open",
            "store": "google",
            "storeId": "https://store.example/player"
        }]);
        *digital_fortress.manifest.lock().unwrap() = manifest.to_string();
        let dir = tempfile::tempdir().unwrap();
        let manager = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = digital_fortress.server.origin();
        sign_in(&manager, &origin).await;

        assert_eq!(
            manager.registered_site_app(&origin, "media", "Player", "google", "player://open", "https://store.example/player").await.unwrap(),
            SiteApp {
                name: "Player".to_owned(),
                scheme: "player://open".to_owned(),
                store: "google".to_owned(),
                store_id: "https://store.example/player".to_owned(),
            }
        );
        assert!(manager.registered_site_app(&origin, "media", "Other", "google", "player://open", "https://store.example/player").await.is_none());
        assert!(manager.registered_site_app(&origin, "legacy", "Player", "google", "player://open", "https://store.example/player").await.is_none());
        assert!(manager.registered_site_app(&origin, "media", "Player", "google", "player://open", "https://other.example/player").await.is_none());
        let other_origin =
            DigitalFortressOrigin::parse("https://other.example.com", OriginPolicy::HttpsOnly).unwrap();
        assert!(manager.registered_site_app(&other_origin, "media", "Player", "google", "player://open", "https://store.example/player").await.is_none());

        manifest["sites"][0]["isAvailable"] = serde_json::json!(false);
        *digital_fortress.manifest.lock().unwrap() = manifest.to_string();
        manager.refresh(&origin).await;
        assert!(manager.registered_site_app(&origin, "media", "Player", "google", "player://open", "https://store.example/player").await.is_none());
    }

    // @spec CLIENT-090
    #[tokio::test]
    async fn catalog_refresh_rejects_stale_app_selection_before_opening() {
        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![(200, Some("\"v1\"")), (200, Some("\"v2\""))]).await;
        let dir = tempfile::tempdir().unwrap();
        let manager = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = fortress.server.origin();
        let mut manifest = Manifest::parse(MANIFEST.as_bytes()).unwrap();
        let original = SiteApp {
            name: "Player".into(),
            scheme: "player://open".into(),
            store: "google".into(),
            store_id: "https://store.example/player".into(),
        };
        manifest.sites[0].apps = vec![original.clone()];
        *fortress.manifest.lock().unwrap() = serde_json::to_string(&manifest).unwrap();
        assert_eq!(sign_in(&manager, &origin).await.status, SessionStatus::UpToDate);

        let updated = SiteApp { scheme: "player://updated".into(), ..original.clone() };
        manifest.sites[0].apps = vec![updated.clone()];
        *fortress.manifest.lock().unwrap() = serde_json::to_string(&manifest).unwrap();
        assert_eq!(manager.refresh(&origin).await.status, SessionStatus::UpToDate);

        let mut opened = Vec::new();
        let stale = manager.launch_site_app(&origin, "managed:media", &original, |uri| {
            opened.push(uri.to_owned());
            Ok(())
        }).await;
        assert!(opened.is_empty(), "a stale selection must not open the app or store");
        assert_eq!(stale.unwrap_err(), "This app is not available in the active catalog.");

        manager.launch_site_app(&origin, "managed:media", &updated, |uri| {
            opened.push(uri.to_owned());
            Ok(())
        }).await.unwrap();
        assert_eq!(opened, ["player://updated"]);
    }

    // @spec CLIENT-091
    #[tokio::test]
    async fn browser_launch_resolves_only_valid_http_sites_from_active_manifest() {
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![]).await;
        let mut manifest: serde_json::Value = serde_json::from_str(MANIFEST).unwrap();
        manifest["sites"][3]["url"] = serde_json::json!("http://user@credentialed.example");
        *digital_fortress.manifest.lock().unwrap() = manifest.to_string();
        let dir = tempfile::tempdir().unwrap();
        let manager = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = digital_fortress.server.origin();
        sign_in(&manager, &origin).await;

        assert_eq!(manager.http_site_url(&origin, "legacy").await.unwrap().as_str(), "http://legacy.example.com/");
        for site_id in ["media", "malformed", "credentialed", "unknown"] {
            assert!(manager.http_site_url(&origin, site_id).await.is_none(), "{site_id}");
        }
        let other_origin =
            DigitalFortressOrigin::parse("https://other.example.com", OriginPolicy::HttpsOnly).unwrap();
        assert!(manager.http_site_url(&other_origin, "legacy").await.is_none());

        manifest["sites"][1]["isAvailable"] = serde_json::json!(false);
        *digital_fortress.manifest.lock().unwrap() = manifest.to_string();
        manager.refresh(&origin).await;
        assert!(manager.http_site_url(&origin, "legacy").await.is_none());
    }

    // @spec CLIENT-139 CLIENT-141
    #[tokio::test]
    async fn private_sites_resolve_only_in_memory_private_mode_and_sign_out_ends_it() {
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![]).await;
        let mut manifest: serde_json::Value = serde_json::from_str(MANIFEST).unwrap();
        for index in [0, 1] {
            manifest["sites"][index]["isPrivate"] = serde_json::json!(true);
        }
        manifest["sites"][0]["apps"] = serde_json::json!([{
            "name": "Player", "scheme": "player://open", "store": "google", "storeId": "https://store.example/player"
        }]);
        *digital_fortress.manifest.lock().unwrap() = manifest.to_string();
        let dir = tempfile::tempdir().unwrap();
        let manager = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = digital_fortress.server.origin();
        assert!(!sign_in(&manager, &origin).await.private_mode);
        let app = || manager.registered_site_app(&origin, "media", "Player", "google", "player://open", "https://store.example/player");

        assert!(manager.embedded_site(&origin, "managed:media").await.is_none());
        assert!(app().await.is_none());
        assert!(manager.http_site_url(&origin, "legacy").await.is_none());
        // Tab privacy is refreshed from the manifest regardless of the current mode.
        let ids = manager.private_site_ids(&origin).await.unwrap();
        assert_eq!(ids.len(), 2);
        assert!(ids.contains(&"managed:media".to_owned()));

        let before = manager.refresh(&origin).await.revision;
        let revision = manager.set_private_mode(true);
        assert!(revision > before);
        assert!(manager.private_mode());
        let view = manager.refresh(&origin).await;
        assert!(view.private_mode && view.revision > revision);
        let site = manager.embedded_site(&origin, "managed:media").await.unwrap();
        assert!(site.is_private);
        assert!(app().await.is_some());
        assert!(manager.http_site_url(&origin, "legacy").await.is_some());

        assert!(!manager.sign_out().await.unwrap().private_mode);
        assert!(!manager.private_mode());
    }

    // @spec CLIENT-075 CLIENT-076
    #[tokio::test]
    async fn offline_sites_remain_cached_but_cannot_open_embedded() {
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![]).await;
        let mut manifest: serde_json::Value = serde_json::from_str(MANIFEST).unwrap();
        manifest["sites"][0]["isAvailable"] = serde_json::json!(false);
        *digital_fortress.manifest.lock().unwrap() = manifest.to_string();
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(MemoryCredentialStore::default());
        let session = manager(dir.path(), store.clone());
        let origin = digital_fortress.server.origin();
        let view = sign_in(&session, &origin).await;
        assert_eq!(view.manifest.unwrap().sites[0].id, "media");
        assert!(session.embedded_site(&origin, "media").await.is_none());
        let restored = manager(dir.path(), store);
        assert!(restored.embedded_site(&origin, "media").await.is_none());
    }

    // @spec CLIENT-018 CLIENT-019 CLIENT-106
    #[tokio::test]
    async fn restart_shows_cache_then_revalidates_with_etag() {
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![(200, Some("\"v1\"")), (304, None)]).await;
        let dir = tempfile::tempdir().unwrap();
        let store: Arc<dyn CredentialStore> = Arc::new(MemoryCredentialStore::default());
        let origin = digital_fortress.server.origin();
        sign_in(&manager(dir.path(), store.clone()), &origin).await;

        let restarted = manager(dir.path(), store.clone());
        let startup = restarted.startup(&origin).await;
        assert_eq!(startup.status, SessionStatus::Refreshing);
        assert_eq!(startup.manifest.as_ref().unwrap().name, "Home");

        let view = restarted.refresh(&origin).await;
        assert_eq!(view.status, SessionStatus::UpToDate);
        assert_eq!(view.manifest.unwrap().name, "Home");
        let requests = digital_fortress.manifest_requests();
        assert_eq!(requests[1].header("if-none-match"), Some("\"v1\""));
        // Restart has no access token, so it refreshed with the stored refresh token.
        assert_eq!(requests[1].header("authorization"), Some("Bearer access-2"));
        assert_eq!(store.load().unwrap().unwrap().refresh_token.as_deref(), Some("refresh-2"));

        let restarted_again = manager(dir.path(), store);
        assert_eq!(restarted_again.startup(&origin).await.status, SessionStatus::Refreshing);
        assert_eq!(restarted_again.refresh(&origin).await.status, SessionStatus::UpToDate);
        let token_requests = idp.token_requests();
        assert_eq!(
            token_requests.last().unwrap().form().get("refresh_token").map(String::as_str),
            Some("refresh-2"),
        );
    }

    // @spec CLIENT-047
    #[tokio::test]
    async fn restart_does_not_send_refresh_token_to_a_changed_issuer() {
        let original_idp = mock_idp().await;
        let changed_idp = mock_idp().await;
        let digital_fortress = digital_fortress(&original_idp, vec![(200, Some("\"v1\""))]).await;
        let dir = tempfile::tempdir().unwrap();
        let store: Arc<dyn CredentialStore> = Arc::new(MemoryCredentialStore::default());
        let origin = digital_fortress.server.origin();
        sign_in(&manager(dir.path(), store.clone()), &origin).await;

        digital_fortress.set_issuer(changed_idp.issuer());
        let restarted = manager(dir.path(), store);
        assert_eq!(restarted.startup(&origin).await.manifest.unwrap().name, "Home");
        let view = restarted.refresh(&origin).await;

        assert_eq!(view.status, SessionStatus::SignInRequired);
        assert_eq!(view.manifest.unwrap().name, "Home");
        assert_eq!(
            original_idp.token_requests().len(),
            1,
            "original issuer should see only the sign-in exchange"
        );
        assert!(
            changed_idp.token_requests().is_empty(),
            "changed issuer must not receive the stored refresh token"
        );
        assert_eq!(
            digital_fortress.manifest_requests().len(),
            1,
            "manifest request must wait for fresh sign-in"
        );
    }

    // @spec CLIENT-020
    #[tokio::test]
    async fn retries_once_after_401_then_requires_sign_in() {
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![(200, Some("\"v1\"")), (401, None), (200, Some("\"v2\""))]).await;
        let dir = tempfile::tempdir().unwrap();
        let manager = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = digital_fortress.server.origin();
        sign_in(&manager, &origin).await;

        assert_eq!(manager.refresh(&origin).await.status, SessionStatus::UpToDate);
        assert_eq!(digital_fortress.manifest_requests()[2].header("authorization"), Some("Bearer access-2"));

        digital_fortress.script.lock().unwrap().extend([(401, None), (401, None)]);
        let view = manager.refresh(&origin).await;
        assert_eq!(view.status, SessionStatus::SignInRequired);
        assert_eq!(view.manifest.unwrap().name, "Home", "stale manifest stays visible");
        assert_eq!(digital_fortress.manifest_requests().len(), 5);

        idp.behavior.lock().unwrap().refresh_fails = true;
        let view = manager.refresh(&origin).await;
        assert_eq!(view.status, SessionStatus::SignInRequired);
        assert_eq!(digital_fortress.manifest_requests().len(), 5, "no request without a token");
    }

    // @spec CLIENT-018
    #[tokio::test]
    async fn keeps_stale_manifest_when_offline_or_failed() {
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![(200, Some("\"v1\"")), (500, None)]).await;
        let dir = tempfile::tempdir().unwrap();
        let manager = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = digital_fortress.server.origin();
        let signed_in = sign_in(&manager, &origin).await;

        let failed = manager.refresh(&origin).await;
        assert_eq!(failed.status, SessionStatus::Failed);
        assert_eq!(failed.refreshed_at, signed_in.refreshed_at);
        assert!(failed.manifest.is_some());

        drop(digital_fortress);
        let offline_origin = DigitalFortressOrigin::parse("http://127.0.0.1:9", OriginPolicy::AllowHttpLoopback).unwrap();
        // A different origin never sees this account's cache.
        assert_eq!(manager.refresh(&offline_origin).await.status, SessionStatus::SignedOut);
    }

    // @spec CLIENT-075 CLIENT-076
    #[tokio::test]
    async fn manifest_503_invalidates_cache_but_keeps_credentials_until_recovery() {
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![(200, Some("\"v1\"")), (503, None), (200, Some("\"v2\""))]).await;
        let dir = tempfile::tempdir().unwrap();
        let store: Arc<dyn CredentialStore> = Arc::new(MemoryCredentialStore::default());
        let manager = manager(dir.path(), store.clone());
        let origin = digital_fortress.server.origin();
        sign_in(&manager, &origin).await;
        let account = store.load().unwrap().unwrap().account;

        let unavailable = manager.refresh(&origin).await;
        assert_eq!(unavailable.status, SessionStatus::Unavailable);
        assert_eq!(unavailable.manifest, None);
        assert!(!crate::cache::cache_path(dir.path(), &account).exists());
        assert!(store.load().unwrap().is_some(), "credentials are retained");
        assert!(manager.embedded_site(&origin, "media").await.is_none());

        let restarted = self::manager(dir.path(), store.clone());
        assert_eq!(restarted.startup(&origin).await.manifest, None, "restart cannot restore invalid data");

        let recovered = manager.refresh(&origin).await;
        assert_eq!(recovered.status, SessionStatus::UpToDate);
        assert_eq!(recovered.manifest.unwrap().name, "Home");
        assert_eq!(digital_fortress.manifest_requests()[2].header("if-none-match"), None);
        assert!(manager.embedded_site(&origin, "media").await.is_some());
    }

    fn sse(body: &str) -> crate::test_server::Response {
        (200, vec![("Content-Type".into(), "text/event-stream".into())], body.into())
    }

    fn live_options() -> crate::live::LiveOptions {
        crate::live::LiveOptions {
            initial_backoff: Duration::from_millis(10),
            max_backoff: Duration::from_millis(20),
            coalesce: Duration::from_millis(50),
            read_timeout: Duration::from_secs(1),
        }
    }

    // @spec CLIENT-078 CLIENT-079 CLIENT-080 CLIENT-082
    #[tokio::test]
    async fn live_updates_refresh_on_changes_and_invalidate_on_unavailable() {
        use crate::live::{LiveConnection, LiveUpdate, live_client, run_live_updates};
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let store: Arc<dyn CredentialStore> = Arc::new(MemoryCredentialStore::default());
        let manager = manager(dir.path(), store.clone());
        let origin = digital_fortress.server.origin();
        sign_in(&manager, &origin).await;
        let account = store.load().unwrap().unwrap().account;
        digital_fortress.changes.lock().unwrap().extend([
            (401, vec![], String::new()),
            sse(": heartbeat\n\nevent: changed\ndata: changed\n\n: heartbeat\n\nevent: changed\ndata: changed\n\n"),
            sse("event: unavailable\ndata: unavailable\n\n"),
        ]);
        let generation = manager.live_generation(&origin).await.unwrap();
        let updates = Arc::new(StdMutex::new(Vec::new()));
        let published = updates.clone();

        let _ = tokio::time::timeout(
            Duration::from_millis(800),
            run_live_updates(&manager, &live_client().unwrap(), &origin, generation, live_options(), move |update| {
                published.lock().unwrap().push(update)
            }),
        )
        .await;

        let changes = digital_fortress.change_requests();
        assert_eq!(changes[0].header("authorization"), Some("Bearer access-1"));
        assert_eq!(changes[1].header("authorization"), Some("Bearer access-2"), "401 renews the token");
        assert!(changes.iter().all(|request| request.query.is_empty()));
        assert_eq!(changes[1].header("accept"), Some("text/event-stream"));
        // Sign-in, connect + one coalesced change, then reconnect revalidation.
        assert_eq!(digital_fortress.manifest_requests().len(), 4);

        let updates = updates.lock().unwrap();
        assert!(updates.contains(&LiveUpdate::Connection(LiveConnection::Connected)));
        assert!(updates.contains(&LiveUpdate::Connection(LiveConnection::Reconnecting)));
        let views: Vec<&SessionView> = updates
            .iter()
            .filter_map(|update| match update {
                LiveUpdate::View(view) => Some(view),
                LiveUpdate::Connection(_) => None,
            })
            .collect();
        assert_eq!(views.len(), 4);
        assert!(views[..3].iter().all(|view| view.status == SessionStatus::UpToDate && view.manifest.is_some()));
        assert_eq!(views[3].status, SessionStatus::Unavailable);
        assert_eq!(views[3].manifest, None);
        assert!(!crate::cache::cache_path(dir.path(), &account).exists());
        assert!(store.load().unwrap().is_some());
    }

    // @spec CLIENT-079 CLIENT-082
    #[tokio::test]
    async fn unavailable_event_is_not_coalesced_away_by_following_changed_event() {
        use crate::live::{LiveUpdate, live_client, run_live_updates};

        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(
            &idp,
            vec![(200, Some("\"v1\"")), (200, Some("\"v2\"")), (500, None)],
        )
        .await;
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(MemoryCredentialStore::default());
        let manager = manager(dir.path(), store.clone());
        let origin = digital_fortress.server.origin();
        sign_in(&manager, &origin).await;
        let account = store.load().unwrap().unwrap().account;
        digital_fortress.changes.lock().unwrap().push(sse(
            "event: unavailable\ndata: unavailable\n\nevent: changed\ndata: changed\n\n",
        ));
        let generation = manager.live_generation(&origin).await.unwrap();
        let updates = Arc::new(StdMutex::new(Vec::new()));
        let published = updates.clone();

        let _ = tokio::time::timeout(
            Duration::from_millis(300),
            run_live_updates(&manager, &live_client().unwrap(), &origin, generation, live_options(), move |update| {
                published.lock().unwrap().push(update)
            }),
        )
        .await;

        let views: Vec<SessionView> = updates
            .lock()
            .unwrap()
            .iter()
            .filter_map(|update| match update {
                LiveUpdate::View(view) => Some(view.clone()),
                LiveUpdate::Connection(_) => None,
            })
            .collect();
        assert!(views.iter().any(|view| view.status == SessionStatus::Unavailable && view.manifest.is_none()));
        assert!(views.last().is_some_and(|view| view.manifest.is_none()));
        assert!(!crate::cache::cache_path(dir.path(), &account).exists());
        assert!(store.load().unwrap().is_some(), "unavailability retains credentials");
    }

    // @spec CLIENT-080
    #[tokio::test]
    async fn second_live_stream_unauthorized_publishes_sign_in_required_and_stops() {
        use crate::live::{LiveConnection, LiveUpdate, live_client, run_live_updates};

        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let manager = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = digital_fortress.server.origin();
        sign_in(&manager, &origin).await;
        digital_fortress.changes.lock().unwrap().extend([
            (401, vec![], String::new()),
            (401, vec![], String::new()),
            sse("event: changed\ndata: changed\n\n"),
        ]);
        let generation = manager.live_generation(&origin).await.unwrap();
        let updates = Arc::new(StdMutex::new(Vec::new()));
        let published = updates.clone();

        let _ = tokio::time::timeout(
            Duration::from_millis(500),
            run_live_updates(
                &manager,
                &live_client().unwrap(),
                &origin,
                generation,
                live_options(),
                move |update| published.lock().unwrap().push(update),
            ),
        )
        .await;

        let changes = digital_fortress.change_requests();
        assert_eq!(
            changes.len(),
            2,
            "subscription stops instead of retrying unauthorized requests"
        );
        let updates = updates.lock().unwrap();
        assert!(updates.iter().any(|update| matches!(
            update,
            LiveUpdate::View(SessionView {
                status: SessionStatus::SignInRequired,
                ..
            })
        )));
        assert!(updates.contains(&LiveUpdate::Connection(LiveConnection::Stopped)));
    }

    fn profile_views(updates: &[crate::live::ProfileLiveUpdate]) -> Vec<crate::profile::ProfileView> {
        updates
            .iter()
            .filter_map(|update| match update {
                crate::live::ProfileLiveUpdate::View(view) => Some(view.clone()),
                crate::live::ProfileLiveUpdate::Connection(_) => None,
            })
            .collect()
    }

    // @spec CLIENT-117 CLIENT-118 CLIENT-119
    #[tokio::test]
    async fn profile_live_updates_reread_on_changes_and_keep_state_when_unavailable() {
        use crate::live::{LiveConnection, ProfileLiveUpdate, live_client, run_profile_updates};
        use crate::profile::ProfileStatus;

        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let manager = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = fortress.server.origin();
        sign_in(&manager, &origin).await;
        let manifest_reads = fortress.manifest_requests().len();
        fortress.profiles.lock().unwrap().extend([
            profile_response(200, "\"p1\"", profile_json("instance-a", Some(false))),
            profile_response(200, "\"p2\"", profile_json("instance-a", Some(true))),
            profile_response(200, "\"p3\"", profile_json("instance-a", Some(true))),
        ]);
        fortress.profile_changes.lock().unwrap().extend([
            (401, vec![], String::new()),
            sse(": heartbeat\n\nevent: changed\ndata: changed\n\n: heartbeat\n\nevent: changed\ndata: changed\n\n"),
            sse("event: unavailable\ndata: unavailable\n\n"),
        ]);
        let generation = manager.live_generation(&origin).await.unwrap();
        let updates = Arc::new(StdMutex::new(Vec::new()));
        let published = updates.clone();

        let _ = tokio::time::timeout(
            Duration::from_millis(800),
            run_profile_updates(&manager, &live_client().unwrap(), &origin, generation, live_options(), move |update| {
                published.lock().unwrap().push(update)
            }),
        )
        .await;

        let changes = fortress.profile_change_requests();
        assert_eq!(changes[0].header("authorization"), Some("Bearer access-1"));
        assert_eq!(changes[1].header("authorization"), Some("Bearer access-2"), "401 renews the token");
        assert_eq!(changes[1].header("accept"), Some("text/event-stream"));
        assert!(changes.iter().all(|request| request.query.is_empty()));
        assert!(fortress.change_requests().is_empty(), "the catalog stream is separate");
        // Connect + one coalesced change, then the reconnect re-read.
        assert_eq!(fortress.profile_requests().len(), 3);
        assert_eq!(fortress.manifest_requests().len(), manifest_reads, "profile events never touch the catalog");

        let updates = updates.lock().unwrap().clone();
        let views = profile_views(&updates);
        assert_eq!(views.len(), 3);
        assert!(views.iter().all(|view| view.status == ProfileStatus::UpToDate));
        assert!(views.windows(2).all(|pair| pair[0].revision < pair[1].revision));
        assert!(views[2].hide_offline_apps);
        let unavailable = updates
            .iter()
            .rposition(|update| *update == ProfileLiveUpdate::Connection(LiveConnection::Reconnecting))
            .unwrap();
        assert!(updates[..unavailable].contains(&ProfileLiveUpdate::Connection(LiveConnection::Connected)));
        let current = manager.profile_startup(&origin).await;
        assert!(current.hide_offline_apps, "unavailable keeps the last valid profile");
        assert_eq!(current.sites, views[2].sites);
        assert!(manager.embedded_site(&origin, "media").await.is_some(), "unavailable keeps the catalog");
    }

    // @spec CLIENT-119
    #[tokio::test]
    async fn second_profile_stream_unauthorized_requires_sign_in_and_keeps_profile() {
        use crate::live::{LiveConnection, ProfileLiveUpdate, live_client, run_profile_updates};
        use crate::profile::ProfileStatus;

        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let manager = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = fortress.server.origin();
        sign_in(&manager, &origin).await;
        fortress
            .profiles
            .lock()
            .unwrap()
            .push(profile_response(200, "\"p1\"", profile_json("instance-a", Some(true))));
        assert_eq!(manager.refresh_profile(&origin).await.status, ProfileStatus::UpToDate);
        fortress.profile_changes.lock().unwrap().extend([
            (401, vec![], String::new()),
            (401, vec![], String::new()),
            sse("event: changed\ndata: changed\n\n"),
        ]);
        let generation = manager.live_generation(&origin).await.unwrap();
        let updates = Arc::new(StdMutex::new(Vec::new()));
        let published = updates.clone();

        tokio::time::timeout(
            Duration::from_millis(500),
            run_profile_updates(&manager, &live_client().unwrap(), &origin, generation, live_options(), move |update| {
                published.lock().unwrap().push(update)
            }),
        )
        .await
        .expect("the profile subscription stops");

        assert_eq!(fortress.profile_change_requests().len(), 2);
        let updates = updates.lock().unwrap();
        let views = profile_views(&updates);
        assert_eq!(views.len(), 1);
        assert_eq!(views[0].status, ProfileStatus::SignInRequired);
        assert!(views[0].hide_offline_apps, "the last valid profile remains visible");
        assert!(!views[0].can_write);
        assert_eq!(updates.last(), Some(&ProfileLiveUpdate::Connection(LiveConnection::Stopped)));
    }

    // @spec CLIENT-119
    #[tokio::test]
    async fn profile_stream_reconnects_after_unavailable_or_failed_read_on_an_open_stream() {
        use crate::live::{LiveConnection, ProfileLiveUpdate, live_client, run_profile_updates};
        use crate::profile::ProfileStatus;
        use crate::test_server::HOLD_OPEN;

        let held = |body: &str| {
            let (status, mut headers, body) = sse(body);
            headers.push((HOLD_OPEN.into(), "1".into()));
            (status, headers, body)
        };
        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let manager = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = fortress.server.origin();
        sign_in(&manager, &origin).await;
        fortress.profiles.lock().unwrap().extend([
            profile_response(200, "\"p1\"", profile_json("instance-a", Some(true))),
            (500, vec![], String::new()),
            profile_response(200, "\"p2\"", profile_json("instance-a", Some(true))),
        ]);
        fortress.profile_changes.lock().unwrap().extend([
            held("event: unavailable\ndata: unavailable\n\n: heartbeat\n\n"),
            held(": heartbeat\n\n"),
            held(": heartbeat\n\n"),
        ]);
        let generation = manager.live_generation(&origin).await.unwrap();
        let updates = Arc::new(StdMutex::new(Vec::new()));
        let published = updates.clone();

        let _ = tokio::time::timeout(
            Duration::from_millis(600),
            run_profile_updates(&manager, &live_client().unwrap(), &origin, generation, live_options(), move |update| {
                published.lock().unwrap().push(update)
            }),
        )
        .await;

        // unavailable and the failed re-read each close the open stream and reconnect.
        assert_eq!(fortress.profile_change_requests().len(), 3);
        let updates = updates.lock().unwrap().clone();
        let views = profile_views(&updates);
        assert_eq!(views.iter().map(|view| view.status).collect::<Vec<_>>(),
            [ProfileStatus::UpToDate, ProfileStatus::Stale, ProfileStatus::UpToDate]);
        assert!(views.iter().all(|view| view.hide_offline_apps), "a failed read keeps the last valid profile");
        let last_connection = updates.iter().rev().find(|update| matches!(update, ProfileLiveUpdate::Connection(_)));
        assert_eq!(last_connection, Some(&ProfileLiveUpdate::Connection(LiveConnection::Connected)));
    }

    // @spec CLIENT-120
    #[tokio::test]
    async fn profile_live_updates_stop_and_reject_reads_after_sign_out() {
        let idp = mock_idp().await;
        let fortress = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let manager = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = fortress.server.origin();
        sign_in(&manager, &origin).await;
        let generation = manager.live_generation(&origin).await.unwrap();
        manager.sign_out().await.unwrap();

        let updates = Arc::new(StdMutex::new(Vec::new()));
        let published = updates.clone();
        tokio::time::timeout(
            Duration::from_secs(1),
            crate::live::run_profile_updates(
                &manager,
                &crate::live::live_client().unwrap(),
                &origin,
                generation,
                live_options(),
                move |update| published.lock().unwrap().push(update),
            ),
        )
        .await
        .expect("a stale subscription ends immediately");

        assert!(updates.lock().unwrap().is_empty());
        assert!(fortress.profile_change_requests().is_empty());
        assert!(fortress.profile_requests().is_empty());
        assert_eq!(manager.refresh_profile_if_current(&origin, generation).await, None);
        assert_eq!(manager.profile_sign_in_required_if_current(&origin, generation).await, None);
    }

    // @spec CLIENT-081
    #[tokio::test]
    async fn live_updates_stop_and_reject_events_after_sign_out() {
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let manager = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = digital_fortress.server.origin();
        sign_in(&manager, &origin).await;
        let generation = manager.live_generation(&origin).await.unwrap();
        manager.sign_out().await.unwrap();

        let updates = Arc::new(StdMutex::new(Vec::new()));
        let published = updates.clone();
        tokio::time::timeout(
            Duration::from_secs(1),
            crate::live::run_live_updates(
                &manager,
                &crate::live::live_client().unwrap(),
                &origin,
                generation,
                live_options(),
                move |update| published.lock().unwrap().push(update),
            ),
        )
        .await
        .expect("a stale subscription ends immediately");

        assert!(updates.lock().unwrap().is_empty());
        assert!(digital_fortress.change_requests().is_empty());
        assert_eq!(manager.refresh_if_current(&origin, generation).await, None);
        assert_eq!(manager.invalidate_if_current(&origin, generation).await, None);
    }

    // @spec CLIENT-059
    #[tokio::test]
    async fn invalid_home_network_refresh_keeps_the_valid_cached_manifest() {
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![(200, Some("\"v1\"")), (200, Some("\"v2\""))]).await;
        let dir = tempfile::tempdir().unwrap();
        let store: Arc<dyn CredentialStore> = Arc::new(MemoryCredentialStore::default());
        let manager = manager(dir.path(), store.clone());
        let origin = digital_fortress.server.origin();
        let original = sign_in(&manager, &origin).await;

        *digital_fortress.manifest.lock().unwrap() =
            r#"{"schemaVersion":1,"name":"Broken","description":"Family","sites":[],"homeNetworkCidrs":["bad"]}"#.into();
        let failed = manager.refresh(&origin).await;

        assert_eq!(failed.status, SessionStatus::Failed);
        assert_eq!(failed.manifest, original.manifest);
        let restarted = self::manager(dir.path(), store);
        assert_eq!(restarted.startup(&origin).await.manifest, original.manifest);
    }

    // @spec CLIENT-021 CLIENT-039
    #[tokio::test]
    async fn sign_out_clears_cache_and_credentials() {
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(MemoryCredentialStore::default());
        let manager = manager(dir.path(), store.clone());
        let origin = digital_fortress.server.origin();
        sign_in(&manager, &origin).await;
        let account = store.load().unwrap().unwrap().account;

        assert_eq!(manager.sign_out().await.unwrap().status, SessionStatus::SignedOut);
        assert!(store.load().unwrap().is_none());
        assert!(!crate::cache::cache_path(dir.path(), &account).exists());
        assert_eq!(manager.startup(&origin).await.status, SessionStatus::SignedOut);
    }

    // @spec CLIENT-021 CLIENT-039
    #[tokio::test]
    async fn failed_credential_deletion_keeps_sign_out_retryable_across_restart() {
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(FaultingCredentialStore::default());
        let origin = digital_fortress.server.origin();
        let session = manager(dir.path(), store.clone());
        sign_in(&session, &origin).await;

        store.set_failures(false, true);
        assert_eq!(session.sign_out().await, Err(SignInError::CredentialDelete));
        assert!(store.load().unwrap().is_some());

        let restarted = manager(dir.path(), store.clone());
        assert_eq!(restarted.startup(&origin).await.status, SessionStatus::Refreshing);
        assert!(restarted.startup(&origin).await.manifest.is_some());

        store.set_failures(false, false);
        assert_eq!(session.sign_out().await.unwrap().status, SessionStatus::SignedOut);
        assert_eq!(manager(dir.path(), store).startup(&origin).await.status, SessionStatus::SignedOut);
    }

    // @spec CLIENT-022 CLIENT-038
    #[tokio::test]
    async fn unavailable_credential_store_keeps_session_in_memory_only() {
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![(200, Some("\"v1\"")), (500, None), (500, None)]).await;
        let dir = tempfile::tempdir().unwrap();
        let manager = manager(dir.path(), Arc::new(MemoryCredentialStore::unavailable()));
        let view = sign_in(&manager, &digital_fortress.server.origin()).await;
        assert_eq!(view.status, SessionStatus::UpToDate);
        assert_eq!(view.warning.as_deref(), Some(NOT_PERSISTED_WARNING));
        assert!(!dir.path().join(crate::cache::CACHE_DIR).exists());

        let failed = manager.refresh(&digital_fortress.server.origin()).await;
        assert_eq!(failed.status, SessionStatus::Failed);
        assert_eq!(failed.manifest.as_ref().unwrap().name, "Home");
        assert_eq!(manager.refresh(&digital_fortress.server.origin()).await.manifest.unwrap().name, "Home");
        assert_eq!(digital_fortress.manifest_requests()[2].header("if-none-match"), Some("\"v1\""));
    }

    // @spec CLIENT-019
    #[tokio::test]
    async fn keeps_new_manifest_in_memory_when_cache_write_fails() {
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(
            &idp,
            vec![(200, Some("\"v1\"")), (200, Some("\"v2\"")), (500, None)],
        )
        .await;
        let dir = tempfile::tempdir().unwrap();
        let manager = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = digital_fortress.server.origin();
        sign_in(&manager, &origin).await;

        let cache_dir = dir.path().join(crate::cache::CACHE_DIR);
        std::fs::remove_dir_all(&cache_dir).unwrap();
        std::fs::write(&cache_dir, "not a directory").unwrap();

        let updated = manager.refresh(&origin).await;
        assert_eq!(updated.status, SessionStatus::UpToDate);
        assert_eq!(updated.manifest.as_ref().unwrap().name, "Home");
        assert!(updated.warning.is_some());

        let failed = manager.refresh(&origin).await;
        assert_eq!(failed.status, SessionStatus::Failed);
        assert_eq!(failed.manifest.unwrap().name, "Home");
        assert_eq!(digital_fortress.manifest_requests()[2].header("if-none-match"), Some("\"v2\""));
    }

    // @spec CLIENT-038
    #[tokio::test]
    async fn failed_account_save_invalidates_previous_persisted_session() {
        let idp = mock_idp().await;
        let digital_fortress_a = digital_fortress(&idp, vec![]).await;
        let digital_fortress_b = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(FaultingCredentialStore::default());
        let session = manager(dir.path(), store.clone());
        let origin_a = digital_fortress_a.server.origin();
        let origin_b = digital_fortress_b.server.origin();
        sign_in(&session, &origin_a).await;
        assert!(store.load().unwrap().is_some());

        store.set_failures(true, false);
        let memory_only = sign_in(&session, &origin_b).await;

        assert_eq!(memory_only.status, SessionStatus::UpToDate);
        assert_eq!(memory_only.warning.as_deref(), Some(NOT_PERSISTED_WARNING));
        assert!(store.load().unwrap().is_none());
        let restarted = manager(dir.path(), store);
        assert_eq!(restarted.startup(&origin_a).await.status, SessionStatus::SignedOut);
        assert_eq!(restarted.startup(&origin_b).await.status, SessionStatus::SignedOut);
    }

    // @spec CLIENT-038
    #[tokio::test]
    async fn failed_refresh_rotation_and_account_save_still_invalidate_old_credentials() {
        let idp = mock_idp().await;
        let digital_fortress_a = digital_fortress(
            &idp,
            vec![(200, Some("\"v1\"")), (401, None), (200, Some("\"v2\""))],
        )
        .await;
        let digital_fortress_b = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(FaultingCredentialStore::default());
        let session = manager(dir.path(), store.clone());
        let origin_a = digital_fortress_a.server.origin();
        let origin_b = digital_fortress_b.server.origin();
        sign_in(&session, &origin_a).await;
        assert!(store.load().unwrap().is_some());

        store.set_failures(true, false);
        let refreshed = session.refresh(&origin_a).await;
        assert_eq!(refreshed.status, SessionStatus::UpToDate);
        assert_eq!(refreshed.warning.as_deref(), Some(NOT_PERSISTED_WARNING));
        assert_eq!(store.load().unwrap().unwrap().refresh_token.as_deref(), Some("refresh-1"));

        let memory_only = sign_in(&session, &origin_b).await;
        assert_eq!(memory_only.status, SessionStatus::UpToDate);
        assert_eq!(memory_only.warning.as_deref(), Some(NOT_PERSISTED_WARNING));
        assert!(store.load().unwrap().is_none());

        let restarted = manager(dir.path(), store);
        assert_eq!(restarted.startup(&origin_a).await.status, SessionStatus::SignedOut);
        assert_eq!(restarted.startup(&origin_b).await.status, SessionStatus::SignedOut);
    }

    // @spec CLIENT-036
    #[tokio::test]
    async fn sign_in_finishes_at_commit_before_initial_manifest_refresh() {
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(MemoryCredentialStore::default());
        let session = manager(dir.path(), store.clone());
        let origin = digital_fortress.server.origin();
        let url = session.begin_sign_in(&origin, DESKTOP_REDIRECT_URI).await.unwrap();
        let callback = authorize(&crate::http_client().unwrap(), &url, DESKTOP_REDIRECT_URI).await;

        let committed = session.complete_sign_in(&origin, &callback).await.unwrap();
        assert_eq!(committed.status, SessionStatus::Refreshing);
        assert_eq!(digital_fortress.manifest_requests().len(), 0);
        assert!(store.load().unwrap().is_some());

        assert_eq!(session.refresh(&origin).await.status, SessionStatus::UpToDate);
        assert_eq!(digital_fortress.manifest_requests().len(), 1);
    }

    // @spec CLIENT-038
    #[tokio::test]
    async fn failed_credential_invalidation_rejects_account_switch() {
        let idp = mock_idp().await;
        let digital_fortress_a = digital_fortress(&idp, vec![]).await;
        let digital_fortress_b = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(FaultingCredentialStore::default());
        let session = manager(dir.path(), store.clone());
        let origin_a = digital_fortress_a.server.origin();
        let origin_b = digital_fortress_b.server.origin();
        sign_in(&session, &origin_a).await;
        let previous = store.load().unwrap();
        store.set_failures(true, true);

        let url = session.begin_sign_in(&origin_b, DESKTOP_REDIRECT_URI).await.unwrap();
        let callback = authorize(&crate::http_client().unwrap(), &url, DESKTOP_REDIRECT_URI).await;
        assert_eq!(
            session.complete_sign_in(&origin_b, &callback).await,
            Err(SignInError::CredentialStore)
        );

        assert_eq!(store.load().unwrap(), previous);
        assert_eq!(session.startup(&origin_a).await.status, SessionStatus::Refreshing);
        assert_eq!(session.startup(&origin_b).await.status, SessionStatus::SignedOut);
    }

    // @spec CLIENT-036
    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn cancellation_during_token_exchange_prevents_session_commit() {
        let idp = mock_idp().await;
        idp.behavior.lock().unwrap().token_delay = Duration::from_millis(100);
        let digital_fortress = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(MemoryCredentialStore::default());
        let manager = Arc::new(manager(dir.path(), store.clone()));
        let origin = digital_fortress.server.origin();
        let url = manager.begin_sign_in(&origin, DESKTOP_REDIRECT_URI).await.unwrap();
        let callback = authorize(&crate::http_client().unwrap(), &url, DESKTOP_REDIRECT_URI).await;
        let completing = {
            let manager = manager.clone();
            tokio::spawn(async move { manager.complete_sign_in(&origin, &callback).await })
        };
        while idp.token_requests().is_empty() {
            tokio::task::yield_now().await;
        }
        manager.cancel_sign_in().await;

        assert_eq!(completing.await.unwrap(), Err(SignInError::Cancelled));
        assert!(store.load().unwrap().is_none());
    }

    // @spec CLIENT-036
    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn expiry_during_token_exchange_prevents_session_commit() {
        let idp = mock_idp().await;
        idp.behavior.lock().unwrap().token_delay = Duration::from_millis(100);
        let digital_fortress = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(MemoryCredentialStore::default());
        let session = Arc::new(manager(dir.path(), store.clone()));
        let origin = digital_fortress.server.origin();
        let url = session.begin_sign_in(&origin, DESKTOP_REDIRECT_URI).await.unwrap();
        let callback = authorize(&crate::http_client().unwrap(), &url, DESKTOP_REDIRECT_URI).await;
        {
            let mut state = session.state.lock().await;
            state.pending.as_mut().unwrap().expire_after(Duration::from_millis(30));
        }
        let completing = {
            let session = session.clone();
            tokio::spawn(async move { session.complete_sign_in(&origin, &callback).await })
        };
        while idp.token_requests().is_empty() {
            tokio::task::yield_now().await;
        }

        assert_eq!(completing.await.unwrap(), Err(SignInError::Expired));
        assert!(store.load().unwrap().is_none());
    }

    // @spec CLIENT-036
    #[tokio::test]
    async fn cancelled_sign_in_rejects_the_callback() {
        let idp = mock_idp().await;
        let digital_fortress = digital_fortress(&idp, vec![]).await;
        let dir = tempfile::tempdir().unwrap();
        let manager = manager(dir.path(), Arc::new(MemoryCredentialStore::default()));
        let origin = digital_fortress.server.origin();
        let url = manager.begin_sign_in(&origin, DESKTOP_REDIRECT_URI).await.unwrap();
        let callback = authorize(&crate::http_client().unwrap(), &url, DESKTOP_REDIRECT_URI).await;
        manager.cancel_sign_in().await;
        assert_eq!(manager.complete_sign_in(&origin, &callback).await, Err(SignInError::Cancelled));
        assert!(idp.token_requests().is_empty());
    }
}
