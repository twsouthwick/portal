mod embedded;

use digital_fortress_onboarding::{OriginPolicy, PROBE_TIMEOUT, PendingOrigin, DigitalFortressOrigin, ProbeOutcome};
use digital_fortress_session::{
    CredentialStore, ExternalKind, KeyringCredentialStore, LiveOptions, LiveUpdate, MemoryCredentialStore,
    ProfileLiveUpdate, ProfileView, SIGN_IN_TIMEOUT, SessionManager, SessionStatus, SessionView, SignInError,
};
use serde::Serialize;
use std::path::PathBuf;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use tauri::{AppHandle, Emitter, Manager, State};
use tauri_plugin_opener::OpenerExt;
use tokio::sync::oneshot;
#[cfg(target_os = "android")]
use url::Url;

const CREDENTIAL_SERVICE: &str = "app.swick.digitalfortress.client";
const CREDENTIAL_USER: &str = "session";

const ORIGIN_POLICY: OriginPolicy = if cfg!(all(debug_assertions, feature = "dev-http-loopback")) {
    OriginPolicy::AllowHttpLoopback
} else {
    OriginPolicy::HttpsOnly
};

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct CheckResult {
    origin: String,
    outcome: ProbeOutcome,
    digital_fortress_version: Option<String>,
}

fn config_path(app: &AppHandle) -> Result<PathBuf, String> {
    app.path()
        .app_config_dir()
        .map(|dir| dir.join("digital-fortress.json"))
        .map_err(|error| format!("Could not locate the configuration directory: {error}"))
}

/// @spec CLIENT-008 CLIENT-009 CLIENT-010 CLIENT-011 CLIENT-012 CLIENT-023 CLIENT-024 CLIENT-025 CLIENT-026 CLIENT-031
#[tauri::command]
async fn check_digital_fortress_url(
    input: String,
    pending: State<'_, PendingOrigin>,
) -> Result<CheckResult, String> {
    let generation = pending.begin_check();
    let origin = DigitalFortressOrigin::parse(&input, ORIGIN_POLICY).map_err(|error| error.to_string())?;
    let client =
        digital_fortress_onboarding::probe_client(PROBE_TIMEOUT).map_err(|error| error.to_string())?;
    let checked = digital_fortress_onboarding::check_digital_fortress(&client, &origin, ORIGIN_POLICY).await;
    if checked.outcome.found_digital_fortress() {
        pending.publish_if_current(generation, checked.origin.clone());
    }
    Ok(CheckResult {
        origin: checked.origin.to_string(),
        outcome: checked.outcome,
        digital_fortress_version: checked.digital_fortress_version,
    })
}

/// The account's live catalog and profile subscriptions; replacing or stopping
/// them rejects their late events.
/// @spec CLIENT-078 CLIENT-081 CLIENT-117 CLIENT-120
#[derive(Default)]
struct LiveSubscription {
    current: Arc<AtomicU64>,
    tasks: Mutex<Vec<tauri::async_runtime::JoinHandle<()>>>,
}

impl LiveSubscription {
    fn stop(&self) {
        let mut tasks = self.tasks.lock().unwrap();
        self.current.fetch_add(1, Ordering::SeqCst);
        for task in tasks.drain(..) {
            task.abort();
        }
    }

    fn start(&self, app: &AppHandle, origin: DigitalFortressOrigin, generation: u64) {
        let mut tasks = self.tasks.lock().unwrap();
        let id = self.current.fetch_add(1, Ordering::SeqCst) + 1;
        for previous in tasks.drain(..) {
            previous.abort();
        }
        let Ok(client) = digital_fortress_session::live_client() else {
            return;
        };
        let current = self.current.clone();
        let catalog = (app.clone(), origin.clone(), client.clone());
        tasks.push(tauri::async_runtime::spawn(async move {
            let (app, origin, client) = catalog;
            let session = app.state::<SessionManager>();
            digital_fortress_session::run_live_updates(&session, &client, &origin, generation, LiveOptions::default(), |update| {
                if current.load(Ordering::SeqCst) != id {
                    return;
                }
                let _ = match update {
                    LiveUpdate::View(view) => {
                        embedded::session_tabs_changed(&app);
                        app.emit("session-view", view)
                    },
                    LiveUpdate::Connection(state) => app.emit("session-connection", state),
                };
            })
            .await;
        }));
        let current = self.current.clone();
        let app = app.clone();
        tasks.push(tauri::async_runtime::spawn(async move {
            let session = app.state::<SessionManager>();
            digital_fortress_session::run_profile_updates(&session, &client, &origin, generation, LiveOptions::default(), |update| {
                if current.load(Ordering::SeqCst) != id {
                    return;
                }
                let _ = match update {
                    ProfileLiveUpdate::View(view) => {
                        embedded::session_tabs_changed(&app);
                        app.emit("profile-view", view)
                    },
                    ProfileLiveUpdate::Connection(state) => app.emit("profile-connection", state),
                };
            })
            .await;
        }));
    }
}

/// Starts the live subscription for the active account, if any.
async fn start_live(app: &AppHandle, session: &SessionManager, live: &LiveSubscription, origin: &DigitalFortressOrigin) {
    match session.live_generation(origin).await {
        Some(generation) => live.start(app, origin.clone(), generation),
        None => live.stop(),
    }
}

/// @spec CLIENT-013 CLIENT-081 CLIENT-132
async fn save_confirmed_origin<F, Fut>(
    path: &std::path::Path, expected: &str, pending: &PendingOrigin, cleanup: F,
) -> Result<DigitalFortressOrigin, String>
where F: FnOnce() -> Fut, Fut: std::future::Future<Output = Result<(), String>> {
    let confirmed = pending.confirmed_origin(expected)?;
    let previous = digital_fortress_onboarding::load_origin(path, ORIGIN_POLICY)
        .map_err(|error| error.to_string())?;
    if previous.as_ref().is_some_and(|origin| origin != &confirmed) {
        cleanup().await?;
    }
    pending.save_if_confirmed(path, expected)
}

/// @spec CLIENT-013 CLIENT-081 CLIENT-132
#[tauri::command]
async fn save_digital_fortress_url(
    origin: String,
    app: AppHandle,
    pending: State<'_, PendingOrigin>,
    live: State<'_, LiveSubscription>,
    session: State<'_, SessionManager>,
    embedded: State<'_, embedded::EmbeddedViewState>,
) -> Result<String, String> {
    let _lifecycle = embedded.lifecycle.lock().await;
    let confirmed = save_confirmed_origin(&config_path(&app)?, &origin, &pending, || async {
        session.clear_saved_tabs().await?;
        embedded::close_tabs_for_origin_change_unlocked(&app, &embedded).await
    }).await?;
    live.stop();
    Ok(confirmed.to_string())
}

/// @spec CLIENT-013
#[tauri::command]
fn saved_digital_fortress_url(app: AppHandle) -> Result<Option<String>, String> {
    digital_fortress_onboarding::load_origin(&config_path(&app)?, ORIGIN_POLICY)
        .map(|origin| origin.map(|origin| origin.to_string()))
        .map_err(|error| error.to_string())
}

fn saved_origin(app: &AppHandle) -> Result<DigitalFortressOrigin, String> {
    digital_fortress_onboarding::load_origin(&config_path(app)?, ORIGIN_POLICY)
        .map_err(|error| error.to_string())?
        .ok_or_else(|| "Choose your Digital Fortress address first.".to_owned())
}

/// The in-flight sign-in: cancelling it, or (on Android) delivering the deep-link callback.
#[derive(Default)]
struct SignInSlot {
    cancel: Mutex<Option<oneshot::Sender<()>>>,
    #[cfg(target_os = "android")]
    callback: Mutex<Option<oneshot::Sender<Url>>>,
}

impl SignInSlot {
    fn cancel_in_flight(&self) {
        if let Some(cancel) = self.cancel.lock().unwrap().take() {
            let _ = cancel.send(());
        }
    }
}

/// Selects the platform credential store; without one the session is kept in memory only.
/// @spec CLIENT-022 CLIENT-038
fn credential_store() -> Arc<dyn CredentialStore> {
    #[cfg(target_os = "linux")]
    let store = zbus_secret_service_keyring_store::Store::new().map(|s| s as Arc<keyring_core::CredentialStore>);
    #[cfg(target_os = "windows")]
    let store = windows_native_keyring_store::Store::new().map(|s| s as Arc<keyring_core::CredentialStore>);
    #[cfg(target_os = "android")]
    let store = android_native_keyring_store::Store::new().map(|s| s as Arc<keyring_core::CredentialStore>);
    #[cfg(not(any(target_os = "linux", target_os = "windows", target_os = "android")))]
    let store: keyring_core::Result<Arc<keyring_core::CredentialStore>> =
        Err(keyring_core::Error::NotSupportedByStore("platform".into()));

    store
        .ok()
        .and_then(|store| {
            keyring_core::set_default_store(store);
            KeyringCredentialStore::new(CREDENTIAL_SERVICE, CREDENTIAL_USER).ok()
        })
        .map(|store| Arc::new(store) as Arc<dyn CredentialStore>)
        .unwrap_or_else(|| Arc::new(MemoryCredentialStore::unavailable()))
}

/// @spec CLIENT-018 CLIENT-039 CLIENT-078
#[tauri::command]
async fn session_startup(
    app: AppHandle,
    session: State<'_, SessionManager>,
    live: State<'_, LiveSubscription>,
) -> Result<SessionView, String> {
    let origin = saved_origin(&app)?;
    let view = session.startup(&origin).await;
    embedded::session_tabs_changed(&app);
    if view.status == SessionStatus::SignedOut {
        live.stop();
    } else {
        start_live(&app, &session, &live, &origin).await;
    }
    Ok(view)
}

/// @spec CLIENT-016 CLIENT-018 CLIENT-019 CLIENT-020 CLIENT-040
#[tauri::command]
async fn refresh_manifest(app: AppHandle, session: State<'_, SessionManager>) -> Result<SessionView, String> {
    let view = session.refresh(&saved_origin(&app)?).await;
    embedded::session_tabs_changed(&app);
    Ok(view)
}

/// @spec CLIENT-100 CLIENT-110 CLIENT-108
#[tauri::command]
async fn profile_startup(app: AppHandle, session: State<'_, SessionManager>) -> Result<ProfileView, String> {
    let view = session.profile_startup(&saved_origin(&app)?).await;
    embedded::session_tabs_changed(&app);
    Ok(view)
}

/// @spec CLIENT-099 CLIENT-108 CLIENT-109
#[tauri::command]
async fn refresh_profile(app: AppHandle, session: State<'_, SessionManager>) -> Result<ProfileView, String> {
    let view = session.refresh_profile(&saved_origin(&app)?).await;
    embedded::session_tabs_changed(&app);
    Ok(view)
}

/// @spec CLIENT-113 CLIENT-114 CLIENT-108 CLIENT-121
#[tauri::command]
async fn save_personal_site(
    app: AppHandle, session: State<'_, SessionManager>, scope: String,
    id: Option<String>, expected: Option<serde_json::Value>, fields: Option<serde_json::Value>,
) -> Result<ProfileView, String> {
    let view = session.save_personal_site(&saved_origin(&app)?, &scope, id.as_deref(), expected.as_ref(), fields).await;
    embedded::session_tabs_changed(&app);
    Ok(view)
}

/// @spec CLIENT-107 CLIENT-108
#[tauri::command]
async fn save_hide_offline_apps(
    app: AppHandle, session: State<'_, SessionManager>, scope: String, value: bool,
) -> Result<ProfileView, String> {
    let view = session.save_hide_offline_apps(&saved_origin(&app)?, &scope, value).await;
    embedded::session_tabs_changed(&app);
    Ok(view)
}

/// @spec CLIENT-111 CLIENT-108
#[tauri::command]
async fn migrate_hide_offline_apps(
    app: AppHandle, session: State<'_, SessionManager>, scope: String, id: String, value: bool,
) -> Result<ProfileView, String> {
    let view = session.migrate_hide_offline_apps(&saved_origin(&app)?, &scope, &id, value).await;
    embedded::session_tabs_changed(&app);
    Ok(view)
}

/// Opens the system browser and waits for the redirect, cancellation, or timeout.
/// @spec CLIENT-014 CLIENT-015 CLIENT-034 CLIENT-035 CLIENT-036
#[tauri::command]
async fn sign_in(
    app: AppHandle,
    session: State<'_, SessionManager>,
    slot: State<'_, SignInSlot>,
    live: State<'_, LiveSubscription>,
) -> Result<SessionView, String> {
    let origin = saved_origin(&app)?;
    let (cancel_tx, cancel_rx) = oneshot::channel();
    *slot.cancel.lock().unwrap() = Some(cancel_tx);

    #[cfg(not(target_os = "android"))]
    let (redirect, callback) = {
        let listener = digital_fortress_session::CallbackListener::bind().await.map_err(|e| e.to_string())?;
        (digital_fortress_session::DESKTOP_REDIRECT_URI, async move { Some(listener.accept_callback().await) })
    };
    #[cfg(target_os = "android")]
    let (redirect, callback) = {
        let (tx, rx) = oneshot::channel();
        *slot.callback.lock().unwrap() = Some(tx);
        (digital_fortress_session::ANDROID_REDIRECT_URI, async move { rx.await.ok() })
    };

    let url = session.begin_sign_in(&origin, redirect).await.map_err(|e| e.to_string())?;
    if let Err(error) = app.opener().open_url(url.as_str(), None::<&str>) {
        session.cancel_sign_in().await;
        return Err(format!("Could not open the system browser: {error}"));
    }

    let outcome = tokio::select! {
        result = async {
            let callback = callback.await.ok_or(SignInError::Cancelled)?;
            session.complete_sign_in(&origin, &callback).await
        } => result,
        _ = cancel_rx => Err(SignInError::Cancelled),
        _ = tokio::time::sleep(SIGN_IN_TIMEOUT) => Err(SignInError::Expired),
    };
    slot.cancel.lock().unwrap().take();
    match outcome {
        Ok(view) => {
            embedded::session_tabs_changed(&app);
            start_live(&app, &session, &live, &origin).await;
            Ok(view)
        }
        Err(error) => {
            session.cancel_sign_in().await;
            Err(error.to_string())
        }
    }
}

/// @spec CLIENT-036
#[tauri::command]
async fn cancel_sign_in(session: State<'_, SessionManager>, slot: State<'_, SignInSlot>) -> Result<(), String> {
    slot.cancel_in_flight();
    session.cancel_sign_in().await;
    Ok(())
}

/// @spec CLIENT-021 CLIENT-081
#[tauri::command]
async fn sign_out(
    app: AppHandle,
    session: State<'_, SessionManager>,
    slot: State<'_, SignInSlot>,
    embedded: State<'_, embedded::EmbeddedViewState>,
    live: State<'_, LiveSubscription>,
) -> Result<SessionView, String> {
    slot.cancel_in_flight();
    live.stop();
    let result = embedded::sign_out(&app, &session, &embedded).await;
    if result.is_err()
        && let Ok(origin) = saved_origin(&app)
    {
        start_live(&app, &session, &live, &origin).await;
    }
    result
}

/// @spec CLIENT-044 CLIENT-045 CLIENT-046
#[tauri::command]
fn open_external(app: AppHandle, url: String, kind: ExternalKind) -> Result<(), String> {
    let url = digital_fortress_session::validate_external(&url, kind).ok_or("This link can't be opened.")?;
    app.opener().open_url(url.as_str(), None::<&str>).map_err(|error| error.to_string())
}

fn platform_supports_store(store: &str) -> bool {
    #[cfg(target_os = "linux")]
    let supported = ["linux"];
    #[cfg(target_os = "windows")]
    let supported = ["windows", "microsoft"];
    #[cfg(target_os = "android")]
    let supported = ["google"];
    #[cfg(not(any(target_os = "linux", target_os = "windows", target_os = "android")))]
    let supported: [&str; 0] = [];
    supported.iter().any(|candidate| store.eq_ignore_ascii_case(candidate))
}

fn open_registered_app(
    app: &digital_fortress_session::SiteApp,
    mut open: impl FnMut(&str) -> Result<(), String>,
) -> Result<(), String> {
    let app_uri = digital_fortress_session::validate_external(&app.scheme, ExternalKind::App);
    let store_url = digital_fortress_session::validate_external(&app.store_id, ExternalKind::Web)
        .filter(|url| url.scheme() == "https" && url.username().is_empty() && url.password().is_none());

    if let Some(app_uri) = app_uri {
        return match open(app_uri.as_str()) {
            Ok(()) => Ok(()),
            Err(app_error) => match store_url {
                Some(store_url) => open(store_url.as_str()).map_err(|store_error| {
                    format!("Could not open {} or its installation destination: {store_error}", app.name)
                }),
                None => Err(format!("Could not open {}: {app_error}", app.name)),
            },
        };
    }

    if let Some(store_url) = store_url {
        return open(store_url.as_str())
            .map_err(|error| format!("Could not open the installation destination for {}: {error}", app.name));
    }
    Err(format!("{} has no valid launch or installation destination.", app.name))
}

/// Resolves an app against the active authorized manifest before using the OS opener.
/// @spec CLIENT-090
#[tauri::command]
async fn launch_site_app(
    app: AppHandle,
    session: State<'_, SessionManager>,
    site_id: String,
    app_name: String,
    store: String,
    scheme: String,
    store_id: String,
) -> Result<(), String> {
    if !platform_supports_store(&store) {
        return Err("This app is not available on the current platform.".to_owned());
    }
    let origin = saved_origin(&app)?;
    let registered = session
        .registered_site_app(&origin, &site_id, &app_name, &store, &scheme, &store_id)
        .await
        .ok_or("This app is not available in the active catalog.")?;
    open_registered_app(&registered, |url| {
        app.opener()
            .open_url(url, None::<&str>)
            .map_err(|error| error.to_string())
    })
}

/// Opens only the HTTP destination of an available site in the active manifest.
/// @spec CLIENT-091 CLIENT-116
#[tauri::command]
async fn open_site_in_browser(
    app: AppHandle,
    session: State<'_, SessionManager>,
    site_id: String,
) -> Result<(), String> {
    let origin = saved_origin(&app)?;
    let url = session
        .http_site_url(&origin, &site_id)
        .await
        .ok_or("This site is not available in the active catalog or account profile.")?;
    app.opener()
        .open_url(url.as_str(), None::<&str>)
        .map_err(|error| error.to_string())
}

/// @spec CLIENT-045
#[tauri::command]
fn platform() -> &'static str {
    std::env::consts::OS
}

/// @spec CLIENT-060 CLIENT-062
#[tauri::command]
fn home_network_status(home_network_cidrs: Option<Vec<String>>) -> Result<bool, String> {
    digital_fortress_session::home_network_status(home_network_cidrs.as_deref())
}

/// @spec CLIENT-030
#[tauri::command]
fn app_version(app: AppHandle) -> String {
    app.package_info().version.to_string()
}

/// Probes the saved origin without discovery; failures yield no version.
/// @spec CLIENT-033
#[tauri::command]
async fn saved_digital_fortress_version(app: AppHandle) -> Result<Option<String>, String> {
    let Some(origin) = digital_fortress_onboarding::load_origin(&config_path(&app)?, ORIGIN_POLICY)
        .map_err(|error| error.to_string())?
    else {
        return Ok(None);
    };
    let client =
        digital_fortress_onboarding::probe_client(PROBE_TIMEOUT).map_err(|error| error.to_string())?;
    let (outcome, version) = digital_fortress_onboarding::probe_digital_fortress(&client, &origin).await;
    Ok(version.filter(|_| outcome.found_digital_fortress()))
}

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    let builder = tauri::Builder::default().plugin(tauri_plugin_opener::init());
    #[cfg(any(target_os = "linux", target_os = "windows"))]
    let builder = builder.plugin(tauri_plugin_deep_link::init());
    #[cfg(target_os = "android")]
    let builder = builder
        .plugin(tauri_plugin_deep_link::init())
        .plugin(tauri_plugin_embedded_cookie_clear::init());
    builder
        .manage(PendingOrigin::default())
        .manage(SignInSlot::default())
        .manage(LiveSubscription::default())
        .manage(embedded::EmbeddedViewState::default())
        .setup(|app| {
            let data_dir = app.path().app_data_dir()?;
            let http = digital_fortress_session::http_client()?;
            app.manage(SessionManager::new(http, ORIGIN_POLICY, data_dir, credential_store()));

            // @spec CLIENT-151
            #[cfg(target_os = "linux")]
            {
                use tauri_plugin_deep_link::DeepLinkExt;
                app.deep_link().register_all()?;
            }

            // @spec CLIENT-035
            #[cfg(target_os = "android")]
            {
                embedded::install_native_tab_listener(app.handle());
                use tauri_plugin_deep_link::DeepLinkExt;
                let handle = app.handle().clone();
                app.deep_link().on_open_url(move |event| {
                    let expected = Url::parse(digital_fortress_session::ANDROID_REDIRECT_URI).ok();
                    for url in event.urls() {
                        let matches = expected.as_ref().is_some_and(|expected| {
                            url.scheme() == expected.scheme() && url.path() == expected.path()
                        });
                        if matches {
                            if let Some(tx) = handle.state::<SignInSlot>().callback.lock().unwrap().take() {
                                let _ = tx.send(url);
                            }
                        }
                    }
                });
            }
            Ok(())
        })
        .invoke_handler(tauri::generate_handler![
            check_digital_fortress_url,
            save_digital_fortress_url,
            saved_digital_fortress_url,
            session_startup,
            refresh_manifest,
            profile_startup,
            refresh_profile,
            save_personal_site,
            save_hide_offline_apps,
            migrate_hide_offline_apps,
            sign_in,
            cancel_sign_in,
            sign_out,
            open_external,
            launch_site_app,
            open_site_in_browser,
            platform,
            home_network_status,
            app_version,
            saved_digital_fortress_version,
            embedded::open_site_in_app,
            embedded::embedded_frame_info,
            embedded::resize_embedded_site,
            embedded::set_embedded_overview,
            embedded::embedded_site_back,
            embedded::embedded_site_home,
            embedded::embedded_site_refresh,
            embedded::close_embedded_site,
            embedded::get_embedded_tabs,
            embedded::select_embedded_tab,
            embedded::close_embedded_tab,
            embedded::close_all_embedded_tabs,
            embedded::set_private_mode,
            embedded::finish_private_preview,
            embedded::embedded_site_catalog,
            embedded::save_embedded_tabs,
            embedded::restore_embedded_tabs
        ])
        .run(tauri::generate_context!())
        .expect("error while running tauri application");
}

#[cfg(test)]
mod tests {
    use super::*;
    use url::Url;

    // @spec CLIENT-090
    #[test]
    fn registered_app_opens_its_uri_and_falls_back_to_https_installation() {
        let app = digital_fortress_session::SiteApp {
            name: "Player".to_owned(),
            scheme: "player://open".to_owned(),
            store: "google".to_owned(),
            store_id: "https://store.example/player".to_owned(),
        };
        let mut opened = Vec::new();
        open_registered_app(&app, |url| {
            opened.push(url.to_owned());
            if url == "player://open" {
                Err("No app handler".to_owned())
            } else {
                Ok(())
            }
        })
        .unwrap();
        assert_eq!(
            opened,
            vec!["player://open".to_owned(), "https://store.example/player".to_owned()]
        );
    }

    // @spec CLIENT-090
    #[test]
    fn registered_app_does_not_open_the_installation_destination_after_success() {
        let app = digital_fortress_session::SiteApp {
            name: "Player".to_owned(),
            scheme: "player://open".to_owned(),
            store: "google".to_owned(),
            store_id: "https://store.example/player".to_owned(),
        };
        let mut opened = Vec::new();
        open_registered_app(&app, |url| {
            opened.push(url.to_owned());
            Ok(())
        }).unwrap();
        assert_eq!(opened, vec!["player://open".to_owned()]);
    }

    // @spec CLIENT-090
    #[test]
    fn registered_app_reports_when_the_handler_and_installation_destination_fail() {
        let app = digital_fortress_session::SiteApp {
            name: "Player".to_owned(),
            scheme: "player://open".to_owned(),
            store: "google".to_owned(),
            store_id: "https://store.example/player".to_owned(),
        };
        let mut attempts = 0;
        let error = open_registered_app(&app, |_| {
            attempts += 1;
            Err("unavailable".to_owned())
        }).unwrap_err();
        assert_eq!(attempts, 2);
        assert!(error.contains("Could not open Player or its installation destination"));
    }

    // @spec CLIENT-090
    #[test]
    fn registered_app_uses_a_valid_store_when_launch_uri_is_invalid() {
        let app = digital_fortress_session::SiteApp {
            name: "Player".to_owned(),
            scheme: "javascript:alert(1)".to_owned(),
            store: "google".to_owned(),
            store_id: "https://store.example/player".to_owned(),
        };
        let mut opened = Vec::new();
        open_registered_app(&app, |url| {
            opened.push(url.to_owned());
            Ok(())
        }).unwrap();
        assert_eq!(opened, vec!["https://store.example/player".to_owned()]);
    }

    // @spec CLIENT-090
    #[test]
    fn registered_app_rejects_missing_or_non_https_destinations() {
        let app = digital_fortress_session::SiteApp {
            name: "Player".to_owned(),
            scheme: "javascript:alert(1)".to_owned(),
            store: "google".to_owned(),
            store_id: "https://user@store.example/player".to_owned(),
        };
        let mut opened = false;
        let error = open_registered_app(&app, |_| {
            opened = true;
            Ok(())
        }).unwrap_err();
        assert!(error.contains("no valid launch or installation destination"));
        assert!(!opened);
    }

    // @spec CLIENT-090
    #[test]
    fn registered_app_checks_the_current_platform_store() {
        #[cfg(target_os = "linux")]
        assert!(platform_supports_store("linux") && !platform_supports_store("google"));
        #[cfg(target_os = "windows")]
        assert!(platform_supports_store("microsoft") && !platform_supports_store("google"));
        #[cfg(target_os = "android")]
        assert!(platform_supports_store("google") && !platform_supports_store("linux"));
        #[cfg(not(any(target_os = "linux", target_os = "windows", target_os = "android")))]
        assert!(!platform_supports_store("google"));
    }

    // @spec CLIENT-021 CLIENT-036
    #[test]
    fn sign_out_signals_the_in_flight_sign_in_cancellation() {
        let slot = SignInSlot::default();
        let (cancel, mut cancelled) = oneshot::channel();
        *slot.cancel.lock().unwrap() = Some(cancel);

        slot.cancel_in_flight();

        assert_eq!(cancelled.try_recv(), Ok(()));
    }

    // @spec CLIENT-051
    #[test]
    fn embedded_navigation_allows_only_site_and_identity_provider_origins() {
        let policy = embedded::NavigationPolicy::new(
            "https://media.example.com/watch",
            "https://identity.example.com/issuer",
        )
        .unwrap();

        assert!(policy.allows(&Url::parse("https://media.example.com/library").unwrap()));
        assert!(policy.allows(&Url::parse("https://identity.example.com/login").unwrap()));
        assert!(!policy.allows(&Url::parse("http://media.example.com/").unwrap()));
        assert!(!policy.allows(&Url::parse("https://media.example.com.evil.test/").unwrap()));
        assert!(!policy.allows(&Url::parse("https://other.example.com/").unwrap()));
        assert!(!policy.allows(&Url::parse("https://user@media.example.com/").unwrap()));
        assert!(!policy.allows(&Url::parse("data:text/html,hi").unwrap()));
    }

    // @spec CLIENT-051
    #[test]
    fn embedded_navigation_rejects_insecure_identity_provider_origins() {
        for issuer in [
            "http://identity.example.com/issuer",
            "https://user@identity.example.com/issuer",
            "https://user:password@identity.example.com/issuer",
            "file:///issuer",
        ] {
            let error = embedded::NavigationPolicy::new("https://media.example.com/watch", issuer)
                .unwrap_err();

            assert_eq!(
                error,
                "The embedded site and identity provider URL is not secure."
            );
        }
    }

    // @spec CLIENT-051
    #[test]
    fn embedded_navigation_allows_only_a_configured_loopback_http_issuer() {
        let policy = embedded::NavigationPolicy::new(
            "https://media.example.com/watch",
            "http://127.0.0.1:8080/issuer",
        )
        .unwrap();

        assert!(policy.allows(&Url::parse("http://127.0.0.1:8080/login").unwrap()));
        assert!(!policy.allows(&Url::parse("http://127.0.0.1:8081/login").unwrap()));
        assert!(!policy.allows(&Url::parse("http://identity.example.com/login").unwrap()));
        assert!(embedded::NavigationPolicy::new(
            "http://media.example.com/watch",
            "https://identity.example.com",
        )
        .is_err());
    }
}
