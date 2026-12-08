use digital_fortress_onboarding::DigitalFortressOrigin;
use digital_fortress_session::cache::SavedTabs;
use std::net::IpAddr;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};

#[cfg(not(target_os = "android"))]
use digital_fortress_session::{ExternalKind, validate_external};
use digital_fortress_session::{SessionManager, SessionView};
use tauri::{AppHandle, Manager, State};
#[cfg(not(target_os = "android"))]
use tauri::{
    Emitter, WebviewUrl,
    webview::{NewWindowResponse, PageLoadEvent, WebviewWindow, WebviewWindowBuilder},
};
#[cfg(not(target_os = "android"))]
use tauri_plugin_opener::OpenerExt;
use url::{Host, Url};

#[cfg(not(target_os = "android"))]
const WINDOW_LABEL: &str = "embedded-site";
const FRAME_LABEL: &str = "embedded-frame";

#[cfg(any(not(target_os = "android"), test))]
#[derive(Clone, Debug)]
pub struct NavigationPolicy {
    site_origin: String,
    issuer_origin: String,
    allow_about_blank: bool,
}

#[cfg(any(not(target_os = "android"), test))]
impl NavigationPolicy {
    pub fn new(site_url: &str, issuer_url: &str) -> Result<Self, String> {
        let (site_origin, issuer_origin) = embedded_origins(site_url, issuer_url)?;
        Ok(Self {
            site_origin,
            issuer_origin,
            allow_about_blank: false,
        })
    }

    #[cfg(not(target_os = "android"))]
    fn cleanup() -> Self {
        Self {
            site_origin: String::new(),
            issuer_origin: String::new(),
            allow_about_blank: true,
        }
    }

    pub fn allows(&self, url: &Url) -> bool {
        if self.allow_about_blank && url.as_str() == "about:blank" {
            return true;
        }
        web_origin(url.as_str())
            .is_ok_and(|origin| origin == self.site_origin || origin == self.issuer_origin)
    }
}

#[cfg(any(not(target_os = "android"), test))]
const MAX_TITLE_CHARS: usize = 80;

/// Chooses the frame's page title for the current main-frame location.
#[cfg(any(not(target_os = "android"), test))]
// @spec CLIENT-087 CLIENT-088
fn frame_title(policy: &NavigationPolicy, url: &Url, raw: Option<&str>) -> Option<String> {
    let origin = web_origin(url.as_str()).ok()?;
    if origin == policy.issuer_origin && origin != policy.site_origin {
        return Some("Sign in".to_owned());
    }
    if origin != policy.site_origin {
        return None;
    }
    let title = raw?
        .split(|c: char| c.is_whitespace() || c.is_control())
        .filter(|part| !part.is_empty())
        .collect::<Vec<_>>()
        .join(" ");
    let without_scheme = url.as_str().split_once("://").map(|(_, rest)| rest);
    if title.is_empty() || title == url.as_str() || Some(title.as_str()) == without_scheme {
        return None;
    }
    if title.chars().count() > MAX_TITLE_CHARS {
        let kept: String = title.chars().take(MAX_TITLE_CHARS - 1).collect();
        return Some(format!("{kept}…"));
    }
    Some(title)
}

/// Tracks the remote document title so a previous page's title does not outlive the next load.
#[cfg(any(not(target_os = "android"), test))]
#[derive(Clone, Debug, Default)]
struct TitleState {
    title: Option<String>,
    pending: bool,
}

#[cfg(any(not(target_os = "android"), test))]
impl TitleState {
    fn load_started(&mut self) {
        self.pending = true;
    }

    fn changed(&mut self, title: String) {
        self.title = Some(title);
        self.pending = false;
    }

    // @spec CLIENT-087
    fn load_finished(&mut self) {
        if std::mem::take(&mut self.pending) {
            self.title = None;
        }
    }

    fn current(&self) -> Option<&str> {
        self.title.as_deref()
    }
}

fn embedded_origins(site_url: &str, issuer_url: &str) -> Result<(String, String), String> {
    let site = Url::parse(site_url).map_err(|_| "The embedded site URL is invalid.")?;
    if site.scheme() != "https" {
        return Err("The embedded site must use HTTPS.".to_owned());
    }
    Ok((web_origin(site_url)?, web_origin(issuer_url)?))
}

fn web_origin(value: &str) -> Result<String, String> {
    let url =
        Url::parse(value).map_err(|_| "The embedded site or identity provider URL is invalid.")?;
    let secure = url.scheme() == "https" || (url.scheme() == "http" && is_loopback(&url));
    if !secure || url.host().is_none() || !url.username().is_empty() || url.password().is_some() {
        return Err("The embedded site and identity provider URL is not secure.".to_owned());
    }
    Ok(url.origin().ascii_serialization())
}

fn is_loopback(url: &Url) -> bool {
    match url.host() {
        Some(Host::Domain(domain)) => domain.eq_ignore_ascii_case("localhost"),
        Some(Host::Ipv4(ip)) => IpAddr::V4(ip).is_loopback(),
        Some(Host::Ipv6(ip)) => IpAddr::V6(ip).is_loopback(),
        None => false,
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LoadState {
    loading: bool,
    loaded: bool,
}

impl LoadState {
    #[cfg(any(not(target_os = "android"), test))]
    fn opening() -> Self {
        Self {
            loading: true,
            loaded: false,
        }
    }

    /// Records a main-frame load event and returns whether the remote view should now be revealed.
    #[cfg(any(not(target_os = "android"), test))]
    // @spec CLIENT-095 CLIENT-096
    fn record(&mut self, finished: bool) -> bool {
        self.loading = !finished;
        let reveal = finished && !self.loaded;
        self.loaded |= finished;
        reveal
    }
}

#[derive(Clone, Default)]
pub struct EmbeddedViewState {
    #[cfg(not(target_os = "android"))]
    navigation: Arc<Mutex<Option<NavigationPolicy>>>,
    pub(crate) lifecycle: Arc<tokio::sync::Mutex<()>>,
    #[cfg(not(target_os = "android"))]
    viewer_visible: Arc<AtomicBool>,
    #[cfg(not(target_os = "android"))]
    overview_open: Arc<AtomicBool>,
    #[cfg(not(target_os = "android"))]
    frame_top: Arc<Mutex<f64>>,
    tabs: Arc<Mutex<Vec<OpenTab>>>,
    selected: Arc<Mutex<Option<String>>>,
    scope: Arc<Mutex<Option<String>>>,
    restored: Arc<Mutex<Option<String>>>,
    saved: Arc<Mutex<Option<SavedTabs>>>,
    warning: Arc<Mutex<Option<String>>>,
    pending_restore: Arc<Mutex<Option<SavedTabs>>>,
    closed_before_restore: Arc<Mutex<Vec<String>>>,
    /// Leaving private mode could not close every tab; Close all must be retried.
    close_pending: Arc<AtomicBool>,
    #[cfg(target_os = "android")]
    private_preview_revision: Arc<AtomicU64>,
    #[cfg(any(target_os = "android", test))]
    native_close_all_revision: Arc<Mutex<Option<u64>>>,
}

#[derive(Clone)]
struct OpenTab {
    id: String,
    label: String,
    site: digital_fortress_session::EmbeddedSite,
    #[cfg(not(target_os = "android"))]
    navigation: Arc<Mutex<Option<NavigationPolicy>>>,
    load: Arc<Mutex<LoadState>>,
    #[cfg(not(target_os = "android"))]
    title: Arc<Mutex<TitleState>>,
    visible: Arc<AtomicBool>,
}

static NEXT_TAB: AtomicU64 = AtomicU64::new(1);

#[derive(Clone, Debug, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct TabInfo {
    id: String,
    site_name: String,
}

#[derive(Clone, Debug, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct TabSnapshot {
    tabs: Vec<TabInfo>,
    selected_id: Option<String>,
    warning: Option<String>,
    restoration_pending: bool,
    viewer_visible: bool,
    window_focused: bool,
    hidden_tabs: bool,
    close_pending: bool,
}

#[derive(Clone, Debug, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct PrivateModeChange {
    revision: u64,
    private_mode: bool,
}

fn selected_tab(embedded: &EmbeddedViewState) -> Result<OpenTab, String> {
    let id = embedded
        .selected
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .clone();
    embedded
        .tabs
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .iter()
        .find(|tab| Some(&tab.id) == id.as_ref())
        .cloned()
        .ok_or_else(|| "No embedded site is selected.".into())
}

fn selected_webview<R: tauri::Runtime>(
    app: &AppHandle<R>,
    embedded: &EmbeddedViewState,
) -> Result<tauri::Webview<R>, String> {
    let tab = selected_tab(embedded)?;
    app.get_webview(&tab.label)
        .ok_or_else(|| "No embedded site is open.".into())
}

// @spec CLIENT-135
#[cfg(not(target_os = "android"))]
fn build_frame(app: &AppHandle, tab: &OpenTab) -> Result<(), String> {
    let site = &tab.site;
    let navigation = tab.navigation.clone();
    let load = tab.load.clone();
    let title = tab.title.clone();
    let visible = tab.visible.clone();
    let title_visible = visible.clone();
    #[cfg(target_os = "linux")]
    let native_visible = visible.clone();
    let label = tab.label.clone();
    let load_label = label.clone();
    let title_label = label.clone();
    let frontend = app
        .get_webview("main")
        .ok_or("The Digital Fortress window is unavailable.")?
        .url()
        .map_err(|error| format!("Could not identify the Digital Fortress frontend: {error}"))?;
    let new_frame = app.get_webview(FRAME_LABEL).is_none();
    let frame = app
        .get_webview("main")
        .ok_or("The Digital Fortress window is unavailable.")?
        .window();
    let result = (|| {
        if new_frame {
            let size = frame.inner_size().map_err(|error| error.to_string())?;
            let scale = frame.scale_factor().map_err(|error| error.to_string())?;
            let chrome = frame
                .add_child(
                    tauri::webview::WebviewBuilder::new(
                        FRAME_LABEL,
                        WebviewUrl::App("embedded-frame.html".into()),
                    )
                    .on_navigation(move |url| is_frame_url(&frontend, url))
                    .on_new_window(|_, _| NewWindowResponse::Deny),
                    tauri::LogicalPosition::new(0.0, 0.0),
                    tauri::LogicalSize::new(
                        f64::from(size.width) / scale,
                        f64::from(size.height) / scale,
                    ),
                )
                .map_err(|error| format!("Could not create the Digital Fortress frame: {error}"))?;
            chrome
                .set_auto_resize(true)
                .map_err(|error| format!("Could not size the viewer: {error}"))?;
            chrome
                .hide()
                .map_err(|error| format!("Could not prepare the viewer: {error}"))?;
            #[cfg(target_os = "linux")]
            chrome
                .with_webview(|view| {
                    use gtk::prelude::*;
                    view.inner().set_no_show_all(true);
                })
                .map_err(|error| format!("Could not configure the viewer: {error}"))?;
        }
        let navigation_app = app.clone();
        let new_window_app = app.clone();
        let load_app = app.clone();
        let title_app = app.clone();
        let load_navigation = navigation.clone();
        let title_navigation = navigation.clone();
        let load_title = title.clone();
        let load_state = load.clone();
        #[cfg(target_os = "linux")]
        let native_title = title.clone();
        #[cfg(target_os = "linux")]
        let native_navigation = navigation.clone();
        let builder = tauri::webview::WebviewBuilder::new(
            &label,
            WebviewUrl::External(site.site_url.clone()),
        )
        .on_navigation(move |url| navigation_allowed(&navigation_app, &navigation, url))
        // @spec CLIENT-087 CLIENT-088 CLIENT-095 CLIENT-096
        .on_page_load(move |view, payload| {
            if view.label() != load_label {
                return;
            }
            let finished = payload.event() == PageLoadEvent::Finished;
            if let Ok(mut state) = load.lock() {
                if state.record(finished) && visible.load(Ordering::SeqCst) {
                    let _ = view.show();
                }
                if visible.load(Ordering::SeqCst) {
                    let _ = load_app.emit_to(FRAME_LABEL, "embedded-loading", *state);
                }
            }
            if let Ok(mut state) = load_title.lock() {
                if finished {
                    state.load_finished();
                } else {
                    state.load_started();
                }
            }
            if visible.load(Ordering::SeqCst) {
                emit_title(
                    &load_app,
                    &load_navigation,
                    &load_title,
                    payload.url(),
                    &visible,
                );
            }
        })
        // @spec CLIENT-087 CLIENT-088
        .on_document_title_changed(move |view, raw| {
            if view.label() != title_label {
                return;
            }
            if let Ok(mut state) = title.lock() {
                state.changed(raw);
            }
            if title_visible.load(Ordering::SeqCst)
                && let Ok(url) = view.url()
            {
                emit_title(&title_app, &title_navigation, &title, &url, &title_visible);
            }
        })
        .on_new_window(move |url, _| {
            open_external(&new_window_app, &url);
            NewWindowResponse::Deny
        });
        #[cfg(any(target_os = "linux", target_os = "windows"))]
        let builder = builder.data_directory(profile_directory(app)?);
        let site_view = frame
            .add_child(
                builder,
                tauri::LogicalPosition::new(0.0, 100.0),
                tauri::LogicalSize::new(1024.0, 668.0),
            )
            .map_err(|error| format!("Could not create the embedded site view: {error}"))?;
        #[cfg(target_os = "linux")]
        site_view
            .with_webview({
                let load = load_state.clone();
                let app = app.clone();
                move |platform_view| {
                    use gtk::prelude::*;
                    use webkit2gtk::{LoadEvent, WebViewExt};

                    let native = platform_view.inner();
                    // Tao's window show recursively reveals GTK children unless they opt out.
                    native.set_no_show_all(true);
                    let title = native_title.clone();
                    let navigation = native_navigation.clone();
                    let title_app = app.clone();
                    native.connect_load_changed(move |view, event| {
                        if !matches!(event, LoadEvent::Started | LoadEvent::Finished) {
                            return;
                        }
                        let finished = event == LoadEvent::Finished;
                        if let Ok(mut state) = load.lock() {
                            if state.record(finished) && native_visible.load(Ordering::SeqCst) {
                                let _ = view.show();
                            }
                            if native_visible.load(Ordering::SeqCst) {
                                let _ = app.emit_to(FRAME_LABEL, "embedded-loading", *state);
                            }
                        }
                        if let Ok(mut state) = title.lock() {
                            if finished {
                                state.load_finished();
                            } else {
                                state.load_started();
                            }
                        }
                        if finished {
                            if let Some(url) = view.uri().and_then(|uri| Url::parse(&uri).ok()) {
                                emit_title(&title_app, &navigation, &title, &url, &native_visible);
                            }
                        }
                    });
                }
            })
            .map_err(|error| format!("Could not configure the embedded site view: {error}"))?;
        // @spec CLIENT-095
        site_view
            .hide()
            .map_err(|error| format!("Could not prepare the embedded site view: {error}"))?;
        if tab.visible.load(Ordering::SeqCst) && load_state.lock().is_ok_and(|state| state.loaded) {
            site_view
                .show()
                .map_err(|error| format!("Could not reveal the embedded site view: {error}"))?;
        }
        Ok(())
    })();
    finish_frame_creation(app, &tab.label, new_frame, result)
}

#[cfg(not(target_os = "android"))]
fn finish_frame_creation<R: tauri::Runtime>(
    app: &AppHandle<R>,
    label: &str,
    new_frame: bool,
    result: Result<(), String>,
) -> Result<(), String> {
    if let Err(error) = result {
        if let Some(child) = app.get_webview(label) {
            child.close().map_err(|cleanup| {
                format!("{error}; could not discard the incomplete website: {cleanup}")
            })?;
        }
        if new_frame && let Some(frame) = app.get_webview(FRAME_LABEL) {
            frame.close().map_err(|cleanup| {
                format!("{error}; could not discard the empty viewer: {cleanup}")
            })?;
        }
        return Err(error);
    }
    Ok(())
}

#[cfg(not(target_os = "android"))]
fn current_title(
    navigation: &Mutex<Option<NavigationPolicy>>,
    title: &Mutex<TitleState>,
    url: &Url,
) -> Option<String> {
    let policy = navigation.lock().ok()?.clone()?;
    let raw = title.lock().ok()?.current().map(str::to_owned);
    frame_title(&policy, url, raw.as_deref())
}

#[cfg(not(target_os = "android"))]
fn emit_title<R: tauri::Runtime>(
    app: &AppHandle<R>,
    navigation: &Mutex<Option<NavigationPolicy>>,
    title: &Mutex<TitleState>,
    url: &Url,
    visible: &AtomicBool,
) {
    if visible.load(Ordering::SeqCst) {
        let shown = current_title(navigation, title, url);
        let _ = app.emit_to(FRAME_LABEL, "embedded-title", shown);
    }
}

#[cfg(not(target_os = "android"))]
fn is_frame_url(frontend: &Url, candidate: &Url) -> bool {
    candidate.scheme() == frontend.scheme()
        && candidate.host_str() == frontend.host_str()
        && candidate.port() == frontend.port()
        && candidate.path() == "/embedded-frame.html"
}

async fn close_active_site<R: tauri::Runtime>(app: &AppHandle<R>) -> Result<(), String> {
    #[cfg(target_os = "android")]
    {
        tauri_plugin_embedded_cookie_clear::close_site(app).await
    }
    #[cfg(not(target_os = "android"))]
    {
        close_active_view(app).map(|_| ())
    }
}

#[cfg(not(target_os = "android"))]
fn close_active_view<R: tauri::Runtime>(app: &AppHandle<R>) -> Result<bool, String> {
    let label = FRAME_LABEL;
    for (name, view) in app.webviews() {
        if name.starts_with("embedded-tab-") || name == WINDOW_LABEL {
            view.close()
                .map_err(|error| format!("Could not close the website tab: {error}"))?;
        }
    }
    if let Some(view) = app.get_webview(label) {
        view.close()
            .map_err(|error| format!("Could not close the embedded site: {error}"))?;
        return Ok(true);
    }
    Ok(false)
}

fn require_frame<R: tauri::Runtime>(caller: &tauri::Webview<R>) -> Result<(), String> {
    if caller.label() != FRAME_LABEL || caller.window().label() != "main" {
        return Err(
            "Embedded navigation is available only from the Digital Fortress frame.".to_owned(),
        );
    }
    Ok(())
}

#[cfg(test)]
mod load_tests {
    use super::LoadState;

    // @spec CLIENT-095 CLIENT-096
    #[test]
    fn first_load_end_reveals_once_and_later_loads_only_toggle_progress() {
        let mut state = LoadState::opening();
        assert!(!state.record(false));
        assert_eq!(
            state,
            LoadState {
                loading: true,
                loaded: false
            }
        );
        assert!(state.record(true));
        assert_eq!(
            state,
            LoadState {
                loading: false,
                loaded: true
            }
        );
        assert!(!state.record(false));
        assert_eq!(
            state,
            LoadState {
                loading: true,
                loaded: true
            }
        );
        assert!(!state.record(true));
        assert_eq!(
            state,
            LoadState {
                loading: false,
                loaded: true
            }
        );
    }
}

#[cfg(all(test, not(target_os = "android")))]
mod frame_tests {
    use super::*;
    use tauri::test::{mock_builder, mock_context, noop_assets};

    // @spec CLIENT-125 CLIENT-129 CLIENT-133
    #[tokio::test]
    async fn failed_native_open_confirmation_rolls_back_or_keeps_the_tab_retryable() {
        let embedded = EmbeddedViewState::default();
        let tab = test_tab("managed:new");
        let rolled_back = Arc::new(AtomicBool::new(false));
        let called = rolled_back.clone();
        let error = confirm_native_open(
            &embedded,
            &tab,
            Some(0),
            Err("Snapshot timed out.".into()),
            || async move {
                called.store(true, Ordering::SeqCst);
                Ok(())
            },
        )
        .await
        .unwrap_err();
        assert!(error.contains("Snapshot timed out"));
        assert!(rolled_back.load(Ordering::SeqCst));
        assert!(tab_list(&embedded).unwrap().ids.is_empty());
        let error = confirm_native_open(
            &embedded,
            &tab,
            Some(0),
            Err("Snapshot rejected.".into()),
            || async { Err("Native close failed.".into()) },
        )
        .await
        .unwrap_err();
        assert!(error.contains("Native close failed"));
        assert_eq!(tab_list(&embedded).unwrap().ids, ["managed:new"]);
        assert_eq!(
            tab_list(&embedded).unwrap().selected_id.as_deref(),
            Some("managed:new")
        );
        assert_eq!(
            embedded.warning.lock().unwrap().as_deref(),
            Some(error.as_str())
        );
        let app = mock_builder().build(mock_context(noop_assets())).unwrap();
        close_all_unlocked(app.handle(), &embedded).await.unwrap();
        assert!(tab_list(&embedded).unwrap().ids.is_empty());
        assert!(
            confirm_native_open(&embedded, &tab, Some(0), Ok(1), || async { Ok(()) })
                .await
                .is_err()
        );
        assert!(tab_list(&embedded).unwrap().ids.is_empty());
    }

    // @spec CLIENT-125 CLIENT-133
    #[test]
    fn failed_frame_creation_discards_only_partial_resources() {
        for new_frame in [false, true] {
            let app = mock_builder().build(mock_context(noop_assets())).unwrap();
            let frame = WebviewWindowBuilder::new(
                &app,
                FRAME_LABEL,
                WebviewUrl::App("embedded-frame.html".into()),
            )
            .build()
            .unwrap()
            .as_ref()
            .window();
            if !new_frame {
                frame
                    .add_child(
                        tauri::webview::WebviewBuilder::new(
                            "existing",
                            WebviewUrl::External(
                                Url::parse("https://existing.example.com").unwrap(),
                            ),
                        ),
                        tauri::LogicalPosition::new(0.0, 100.0),
                        tauri::LogicalSize::new(100.0, 100.0),
                    )
                    .unwrap();
            }
            frame
                .add_child(
                    tauri::webview::WebviewBuilder::new(
                        "incomplete",
                        WebviewUrl::External(Url::parse("https://failed.example.com").unwrap()),
                    ),
                    tauri::LogicalPosition::new(0.0, 100.0),
                    tauri::LogicalSize::new(100.0, 100.0),
                )
                .unwrap();
            assert!(
                finish_frame_creation(
                    app.handle(),
                    "incomplete",
                    new_frame,
                    Err("Configuration failed.".into())
                )
                .is_err()
            );
            assert!(app.get_webview("incomplete").is_none());
            if !new_frame {
                assert!(app.get_webview(FRAME_LABEL).is_some());
            }
            assert_eq!(app.get_webview("existing").is_some(), !new_frame);
        }
    }

    // @spec CLIENT-087 CLIENT-126
    #[test]
    fn background_tab_titles_do_not_replace_the_selected_breadcrumb() {
        use tauri::Listener;
        let app = mock_builder().build(mock_context(noop_assets())).unwrap();
        let events = Arc::new(Mutex::new(Vec::<Option<String>>::new()));
        let captured = events.clone();
        app.listen_any("embedded-title", move |event| {
            captured
                .lock()
                .unwrap()
                .push(serde_json::from_str(event.payload()).unwrap());
        });
        let tab = test_tab("managed:a");
        *tab.navigation.lock().unwrap() = Some(
            NavigationPolicy::new(tab.site.site_url.as_str(), &tab.site.issuer_origin).unwrap(),
        );
        tab.title.lock().unwrap().changed("Background title".into());
        emit_title(
            app.handle(),
            &tab.navigation,
            &tab.title,
            &tab.site.site_url,
            &tab.visible,
        );
        assert!(events.lock().unwrap().is_empty());
        tab.visible.store(true, Ordering::SeqCst);
        emit_title(
            app.handle(),
            &tab.navigation,
            &tab.title,
            &tab.site.site_url,
            &tab.visible,
        );
        assert_eq!(*events.lock().unwrap(), [Some("Background title".into())]);
    }

    // @spec CLIENT-066 CLIENT-122
    #[test]
    fn home_can_prepare_a_retry_after_the_old_webview_was_already_closed() {
        let app = mock_builder().build(mock_context(noop_assets())).unwrap();
        let tab = test_tab("managed:a");
        tab.title.lock().unwrap().changed("Old title".into());
        prepare_tab_home(app.handle(), &tab).unwrap();
        assert!(tab.load.lock().unwrap().loading);
        assert!(!tab.load.lock().unwrap().loaded);
        assert!(tab.title.lock().unwrap().current().is_none());
        assert!(tab.navigation.lock().unwrap().is_some());
    }

    fn test_tab(id: &str) -> OpenTab {
        OpenTab {
            id: id.into(),
            label: id.into(),
            site: digital_fortress_session::EmbeddedSite {
                site_name: id.into(),
                site_url: Url::parse("https://site.example.com").unwrap(),
                issuer_origin: "https://login.example.com".into(),
                is_private: false,
            },
            navigation: Arc::new(Mutex::new(None)),
            load: Arc::new(Mutex::new(LoadState::default())),
            title: Arc::new(Mutex::new(TitleState::default())),
            visible: Arc::new(AtomicBool::new(false)),
        }
    }

    // @spec CLIENT-139
    #[test]
    fn persisted_tabs_omit_private_tabs_and_a_private_selection() {
        let embedded = EmbeddedViewState::default();
        let mut private = test_tab("managed:secret");
        private.site.is_private = true;
        *embedded.tabs.lock().unwrap() = vec![test_tab("managed:a"), private];
        let list = SavedTabs {
            ids: vec!["managed:a".into(), "managed:secret".into(), "managed:b".into()],
            selected_id: Some("managed:secret".into()),
        };
        let saved = without_private_tabs(&embedded, &list, &[]).unwrap();
        assert_eq!(saved.ids, ["managed:a", "managed:b"]);
        // A saved list with tabs must name a selection, so the nearest public tab is chosen.
        assert_eq!(saved.selected_id.as_deref(), Some("managed:b"));
        let only_private = SavedTabs {
            ids: vec!["managed:secret".into()],
            selected_id: Some("managed:secret".into()),
        };
        assert_eq!(without_private_tabs(&embedded, &only_private, &[]).unwrap(), SavedTabs::default());
        let list = SavedTabs { selected_id: Some("managed:a".into()), ..list };
        assert_eq!(without_private_tabs(&embedded, &list, &[]).unwrap().selected_id.as_deref(), Some("managed:a"));
    }

    // @spec CLIENT-139
    #[test]
    fn persisted_tabs_omit_unrestored_tabs_the_manifest_marks_private() {
        let embedded = EmbeddedViewState::default();
        *embedded.tabs.lock().unwrap() = vec![test_tab("managed:a")];
        let pending = SavedTabs {
            ids: vec!["managed:a".into(), "managed:now-private".into()],
            selected_id: Some("managed:now-private".into()),
        };
        let saved = without_private_tabs(&embedded, &pending, &["managed:now-private".into()]).unwrap();
        assert_eq!(saved.ids, ["managed:a"]);
        assert_eq!(saved.selected_id.as_deref(), Some("managed:a"));
    }

    // @spec CLIENT-139
    #[test]
    fn tab_privacy_follows_the_current_manifest() {
        let embedded = EmbeddedViewState::default();
        let mut was_private = test_tab("managed:b");
        was_private.site.is_private = true;
        *embedded.tabs.lock().unwrap() = vec![test_tab("managed:a"), was_private, test_tab("personal:a")];
        apply_site_privacy(&embedded, &["managed:a".into(), "managed:missing".into()]).unwrap();
        let privacy: Vec<bool> = embedded.tabs.lock().unwrap().iter().map(|tab| tab.site.is_private).collect();
        assert_eq!(privacy, [true, false, false]);
    }

    // @spec CLIENT-139
    #[test]
    fn private_tabs_are_selectable_only_in_private_mode() {
        let mut private = test_tab("managed:secret");
        private.site.is_private = true;
        assert!(require_selectable(&private, false).is_err());
        assert!(require_selectable(&private, true).is_ok());
        assert!(require_selectable(&test_tab("managed:a"), false).is_ok());
    }

    // @spec CLIENT-126 CLIENT-139
    #[test]
    fn native_tab_access_excludes_private_tabs_outside_private_mode() {
        let mut private = test_tab("managed:secret");
        private.site.is_private = true;
        let tabs = vec![test_tab("managed:a"), private];

        assert_eq!(authorized_tab_ids(&tabs, false), ["managed:a"]);
        assert_eq!(authorized_tab_ids(&tabs, true), ["managed:a", "managed:secret"]);
    }

    // @spec CLIENT-126 CLIENT-130 CLIENT-131
    #[test]
    fn restoration_excludes_explicit_closures_even_when_the_durable_record_is_stale() {
        let embedded = EmbeddedViewState::default();
        embedded
            .closed_before_restore
            .lock()
            .unwrap()
            .push("managed:a".into());
        let saved = SavedTabs {
            ids: vec!["managed:a".into(), "managed:b".into()],
            selected_id: Some("managed:a".into()),
        };
        let plan = restoration_plan(&embedded, &saved).unwrap();
        assert_eq!(plan.ids, ["managed:b"]);
        assert_eq!(plan.selected_id.as_deref(), Some("managed:b"));
        assert_eq!(
            *embedded.closed_before_restore.lock().unwrap(),
            ["managed:a"]
        );
    }

    // @spec CLIENT-126 CLIENT-130 CLIENT-131
    #[test]
    fn restoration_orders_existing_and_restored_webviews_without_recreating_them() {
        let embedded = EmbeddedViewState::default();
        let early = test_tab("managed:c");
        let navigation = early.navigation.clone();
        *embedded.tabs.lock().unwrap() = vec![early, test_tab("managed:a"), test_tab("managed:b")];
        *embedded.selected.lock().unwrap() = Some("managed:c".into());
        let saved = SavedTabs {
            ids: vec!["managed:a".into(), "managed:b".into()],
            selected_id: Some("managed:b".into()),
        };
        let plan = restoration_plan(&embedded, &saved).unwrap();
        order_restored_tabs(&embedded, &plan).unwrap();
        assert_eq!(
            tab_list(&embedded).unwrap().ids,
            ["managed:a", "managed:b", "managed:c"]
        );
        assert_eq!(plan.selected_id.as_deref(), Some("managed:c"));
        assert!(Arc::ptr_eq(
            &embedded.tabs.lock().unwrap()[2].navigation,
            &navigation
        ));
    }

    // @spec CLIENT-127 CLIENT-130 CLIENT-131
    #[test]
    fn restoration_retry_preserves_pending_selection_until_an_explicit_selection_is_saved() {
        let embedded = EmbeddedViewState::default();
        embedded.tabs.lock().unwrap().push(test_tab("managed:a"));
        *embedded.selected.lock().unwrap() = Some("managed:a".into());
        let saved = SavedTabs {
            ids: vec!["managed:a".into(), "managed:b".into()],
            selected_id: Some("managed:b".into()),
        };
        *embedded.pending_restore.lock().unwrap() = Some(saved.clone());
        assert_eq!(
            restoration_plan(&embedded, &saved)
                .unwrap()
                .selected_id
                .as_deref(),
            Some("managed:b")
        );
        record_tab_selection(&embedded, None).unwrap();
        assert_eq!(
            embedded
                .pending_restore
                .lock()
                .unwrap()
                .as_ref()
                .unwrap()
                .selected_id
                .as_deref(),
            Some("managed:b")
        );
        record_tab_selection(&embedded, Some("managed:a")).unwrap();
        let explicitly_selected = embedded.pending_restore.lock().unwrap().clone().unwrap();
        assert_eq!(
            restoration_plan(&embedded, &explicitly_selected)
                .unwrap()
                .selected_id
                .as_deref(),
            Some("managed:a")
        );
    }

    // @spec CLIENT-130 CLIENT-131 CLIENT-133
    #[tokio::test]
    async fn persistence_preserves_saved_and_failed_tabs_during_early_launches_and_selection() {
        use digital_fortress_onboarding::OriginPolicy;
        use digital_fortress_session::cache::{
            CachedProfile, profile_scope, read_tabs, write_profile_cache, write_tabs,
        };
        use digital_fortress_session::credentials::CacheKey;
        use digital_fortress_session::{
            Account, CredentialStore, MemoryCredentialStore, StoredSession,
        };
        let dir = std::env::temp_dir().join(format!(
            "digital-fortress-tabs-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir(&dir).unwrap();
        let account = Account {
            origin: "https://fortress.example.com".into(),
            issuer: "https://login.example.com".into(),
            subject: "alice".into(),
        };
        let key = CacheKey::generate().unwrap();
        let store = Arc::new(MemoryCredentialStore::default());
        store
            .save(&StoredSession {
                account: account.clone(),
                refresh_token: Some("test-refresh".into()),
                cache_key: CacheKey::generate().unwrap(),
                profile_cache_key: Some(key.clone()),
                profile_instance_id: Some("instance-a".into()),
            })
            .unwrap();
        write_profile_cache(
            &dir,
            &key,
            &CachedProfile {
                account: account.clone(),
                instance_id: "instance-a".into(),
                etag: "\"p0\"".into(),
                refreshed_at: 0,
                profile: serde_json::from_value(serde_json::json!({
                    "schemaVersion": 1, "instanceId": "instance-a", "settings": {}, "sites": {}
                }))
                .unwrap(),
            },
        )
        .unwrap();
        let original = SavedTabs {
            ids: vec!["managed:a".into(), "managed:b".into()],
            selected_id: Some("managed:b".into()),
        };
        write_tabs(&dir, &key, &account, "instance-a", &original).unwrap();
        let session = SessionManager::new(
            digital_fortress_session::http_client().unwrap(),
            OriginPolicy::HttpsOnly,
            dir.clone(),
            store.clone(),
        );
        let origin =
            DigitalFortressOrigin::parse(&account.origin, OriginPolicy::HttpsOnly).unwrap();
        let scope = profile_scope(&account, "instance-a");
        let embedded = EmbeddedViewState::default();
        *embedded.scope.lock().unwrap() = Some(scope.clone());
        let mut tab = OpenTab {
            id: "managed:c".into(),
            label: "test-c".into(),
            site: digital_fortress_session::EmbeddedSite {
                site_name: "C".into(),
                site_url: Url::parse("https://site.example.com").unwrap(),
                issuer_origin: account.issuer.clone(),
                is_private: false,
            },
            navigation: Arc::new(Mutex::new(None)),
            load: Arc::new(Mutex::new(LoadState::default())),
            title: Arc::new(Mutex::new(TitleState::default())),
            visible: Arc::new(AtomicBool::new(false)),
        };
        embedded.tabs.lock().unwrap().push(tab.clone());
        *embedded.selected.lock().unwrap() = Some(tab.id.clone());
        persist_tab_record(&session, &origin, &embedded)
            .await
            .unwrap();
        assert_eq!(
            read_tabs(&dir, &key, &account, "instance-a")
                .unwrap()
                .unwrap()
                .ids,
            ["managed:a", "managed:b", "managed:c"]
        );
        assert!(session.saved_tabs(&origin).await.unwrap().is_none());
        assert!(
            require_restoration_scope(&session, &origin, &scope)
                .await
                .is_err()
        );

        tab.id = "managed:a".into();
        *embedded.tabs.lock().unwrap() = vec![tab];
        *embedded.selected.lock().unwrap() = Some("managed:a".into());
        *embedded.restored.lock().unwrap() = Some(scope);
        *embedded.pending_restore.lock().unwrap() = Some(original);
        *embedded.warning.lock().unwrap() = Some("B could not be restored.".into());
        persist_tab_record(&session, &origin, &embedded)
            .await
            .unwrap();
        assert_eq!(
            read_tabs(&dir, &key, &account, "instance-a")
                .unwrap()
                .unwrap()
                .ids,
            ["managed:a", "managed:b"]
        );
        assert!(
            embedded
                .warning
                .lock()
                .unwrap()
                .as_ref()
                .unwrap()
                .contains("could not be restored")
        );
        embedded
            .closed_before_restore
            .lock()
            .unwrap()
            .push("managed:b".into());
        embedded
            .pending_restore
            .lock()
            .unwrap()
            .as_mut()
            .unwrap()
            .close("managed:b");
        persist_tab_record(&session, &origin, &embedded)
            .await
            .unwrap();
        assert_eq!(
            read_tabs(&dir, &key, &account, "instance-a")
                .unwrap()
                .unwrap()
                .ids,
            ["managed:a"]
        );
        *embedded.tabs.lock().unwrap() = vec![test_tab("managed:c")];
        *embedded.selected.lock().unwrap() = Some("managed:c".into());
        let mut pending = SavedTabs {
            ids: vec!["managed:a".into(), "managed:c".into(), "managed:b".into()],
            selected_id: Some("managed:b".into()),
        };
        pending.close("managed:a");
        *embedded.pending_restore.lock().unwrap() = Some(pending);
        *embedded.closed_before_restore.lock().unwrap() = vec!["managed:a".into()];
        persist_tab_record(&session, &origin, &embedded)
            .await
            .unwrap();
        let saved = read_tabs(&dir, &key, &account, "instance-a")
            .unwrap()
            .unwrap();
        assert_eq!(saved.ids, ["managed:c", "managed:b"]);
        assert_eq!(saved.selected_id.as_deref(), Some("managed:b"));
        assert_eq!(
            restoration_plan(&embedded, &saved)
                .unwrap()
                .selected_id
                .as_deref(),
            Some("managed:b")
        );
        record_tab_selection(&embedded, Some("managed:c")).unwrap();
        persist_tab_record(&session, &origin, &embedded)
            .await
            .unwrap();
        assert_eq!(
            read_tabs(&dir, &key, &account, "instance-a")
                .unwrap()
                .unwrap()
                .selected_id
                .as_deref(),
            Some("managed:c")
        );
        // Native mutations persist without any catalog polling.
        reconcile_native_record(&session, &origin, &embedded, &SavedTabs::default(), 0)
            .await
            .unwrap();
        let saved = read_tabs(&dir, &key, &account, "instance-a")
            .unwrap()
            .unwrap();
        assert_eq!(saved.ids, ["managed:b"]);
        assert_eq!(saved.selected_id.as_deref(), Some("managed:b"));
        reconcile_native_record(&session, &origin, &embedded, &SavedTabs::default(), 1)
            .await
            .unwrap();
        assert!(
            read_tabs(&dir, &key, &account, "instance-a")
                .unwrap()
                .unwrap()
                .ids
                .is_empty()
        );
        let app = mock_builder().build(mock_context(noop_assets())).unwrap();
        *embedded.tabs.lock().unwrap() = vec![test_tab("managed:c")];
        *embedded.selected.lock().unwrap() = Some("managed:c".into());
        let tabs_file = digital_fortress_session::cache::tabs_path(&dir, &account, "instance-a");
        std::fs::write(&tabs_file, b"corrupt encrypted record").unwrap();
        let unreadable = read_tabs(&dir, &key, &account, "instance-a")
            .map(|record| record.map(|list| (profile_scope(&account, "instance-a"), list)))
            .map_err(|error| error.to_string());
        assert!(record_restoration_read(unreadable, &embedded).is_err());
        assert_eq!(tab_list(&embedded).unwrap().ids, ["managed:c"]);
        assert!(
            embedded
                .warning
                .lock()
                .unwrap()
                .as_ref()
                .unwrap()
                .contains("Close all")
        );
        close_all_unlocked(app.handle(), &embedded).await.unwrap();
        persist_tab_record(&session, &origin, &embedded)
            .await
            .unwrap();
        assert!(
            read_tabs(&dir, &key, &account, "instance-a")
                .unwrap()
                .unwrap()
                .ids
                .is_empty()
        );
        *embedded.tabs.lock().unwrap() = vec![test_tab("managed:c")];
        *embedded.scope.lock().unwrap() = Some("obsolete-instance".into());
        reconcile_scope_at_origin(app.handle(), &session, &embedded, &origin)
            .await
            .unwrap();
        assert!(tab_list(&embedded).unwrap().ids.is_empty());
        assert_eq!(
            *embedded.scope.lock().unwrap(),
            session.tab_scope(&origin).await
        );
        assert!(embedded.pending_restore.lock().unwrap().is_none());
        let config = dir.join("onboarding.json");
        digital_fortress_onboarding::save_origin(&config, &origin).unwrap();
        let next =
            DigitalFortressOrigin::parse("https://next.example.com", OriginPolicy::HttpsOnly)
                .unwrap();
        let pending = digital_fortress_onboarding::PendingOrigin::default();
        pending.publish_if_current(pending.begin_check(), next.clone());
        let restarted = SessionManager::new(
            digital_fortress_session::http_client().unwrap(),
            OriginPolicy::HttpsOnly,
            dir.clone(),
            store,
        );
        let tabs_path = digital_fortress_session::cache::tabs_path(&dir, &account, "instance-a");
        let saved = read_tabs(&dir, &key, &account, "instance-a")
            .unwrap()
            .unwrap();
        std::fs::remove_file(&tabs_path).unwrap();
        std::fs::create_dir(&tabs_path).unwrap();
        let blocked = crate::save_confirmed_origin(&config, next.as_str(), &pending, || {
            restarted.clear_saved_tabs()
        })
        .await
        .unwrap_err();
        assert!(blocked.contains("Could not clear"));
        assert_eq!(
            digital_fortress_onboarding::load_origin(&config, OriginPolicy::HttpsOnly).unwrap(),
            Some(origin.clone())
        );
        assert!(tabs_path.is_dir());
        std::fs::remove_dir(&tabs_path).unwrap();
        write_tabs(&dir, &key, &account, "instance-a", &saved).unwrap();
        crate::save_confirmed_origin(&config, next.as_str(), &pending, || {
            restarted.clear_saved_tabs()
        })
        .await
        .unwrap();
        assert_eq!(
            digital_fortress_onboarding::load_origin(&config, OriginPolicy::HttpsOnly).unwrap(),
            Some(next)
        );
        assert!(!digital_fortress_session::cache::tabs_path(&dir, &account, "instance-a").exists());
        std::fs::remove_dir_all(&dir).unwrap();
    }

    // @spec CLIENT-126 CLIENT-127 CLIENT-128 CLIENT-129 CLIENT-133
    #[tokio::test]
    async fn tabs_retain_their_state_return_to_catalog_and_release_independently() {
        let app = mock_builder().build(mock_context(noop_assets())).unwrap();
        let main = WebviewWindowBuilder::new(&app, "main", WebviewUrl::App("index.html".into()))
            .build()
            .unwrap();
        let frame = main
            .as_ref()
            .window()
            .add_child(
                tauri::webview::WebviewBuilder::new(
                    FRAME_LABEL,
                    WebviewUrl::App("embedded-frame.html".into()),
                ),
                tauri::LogicalPosition::new(0.0, 0.0),
                tauri::LogicalSize::new(800.0, 600.0),
            )
            .unwrap();
        let embedded = EmbeddedViewState::default();
        app.manage(embedded.clone());
        for id in ["managed:a", "managed:b", "personal:a"] {
            let tab = OpenTab {
                id: id.into(),
                label: format!("embedded-tab-test-{}", id.replace(':', "-")),
                site: digital_fortress_session::EmbeddedSite {
                    site_name: id.into(),
                    site_url: Url::parse("https://media.example.com/library").unwrap(),
                    issuer_origin: "https://login.example.com".into(),
                    is_private: false,
                },
                navigation: Arc::new(Mutex::new(Some(
                    NavigationPolicy::new("https://media.example.com", "https://login.example.com")
                        .unwrap(),
                ))),
                load: Arc::new(Mutex::new(LoadState {
                    loading: false,
                    loaded: true,
                })),
                title: Arc::new(Mutex::new(TitleState {
                    title: Some(format!("{id} page")),
                    pending: false,
                })),
                visible: Arc::new(AtomicBool::new(false)),
            };
            let remote = frame
                .window()
                .add_child(
                    tauri::webview::WebviewBuilder::new(
                        &tab.label,
                        WebviewUrl::External(tab.site.site_url.clone()),
                    ),
                    tauri::LogicalPosition::new(0.0, 100.0),
                    tauri::LogicalSize::new(800.0, 500.0),
                )
                .unwrap();
            assert!(require_trusted(&remote).is_err());
            embedded.tabs.lock().unwrap().push(tab);
        }
        select_tab_unlocked(app.handle(), &embedded, "managed:a")
            .await
            .unwrap();
        select_tab_unlocked(app.handle(), &embedded, "managed:b")
            .await
            .unwrap();
        // @spec CLIENT-123 CLIENT-126
        assert_eq!(
            selected_webview(app.handle(), &embedded).unwrap().label(),
            "embedded-tab-test-managed-b"
        );
        select_tab_unlocked(app.handle(), &embedded, "personal:a")
            .await
            .unwrap();
        assert_eq!(
            selected_webview(app.handle(), &embedded).unwrap().label(),
            "embedded-tab-test-personal-a"
        );
        select_tab_unlocked(app.handle(), &embedded, "managed:b")
            .await
            .unwrap();
        let a = embedded.tabs.lock().unwrap()[0].clone();
        assert!(!a.visible.load(Ordering::SeqCst));
        assert_eq!(a.title.lock().unwrap().current(), Some("managed:a page"));
        assert!(a.load.lock().unwrap().loaded);
        assert_eq!(app.windows().len(), 1);
        set_overview_unlocked(app.handle(), &embedded, true).unwrap();
        assert!(
            !selected_tab(&embedded)
                .unwrap()
                .visible
                .load(Ordering::SeqCst)
        );
        select_tab_unlocked(app.handle(), &embedded, "managed:a")
            .await
            .unwrap();
        assert!(embedded.overview_open.load(Ordering::SeqCst));
        assert!(!a.visible.load(Ordering::SeqCst));
        select_tab_unlocked(app.handle(), &embedded, "managed:b")
            .await
            .unwrap();
        close_tab_unlocked(app.handle(), &embedded, "managed:b")
            .await
            .unwrap();
        assert!(embedded.overview_open.load(Ordering::SeqCst));
        assert!(
            !selected_tab(&embedded)
                .unwrap()
                .visible
                .load(Ordering::SeqCst)
        );
        set_overview_unlocked(app.handle(), &embedded, false).unwrap();
        assert!(
            selected_tab(&embedded)
                .unwrap()
                .visible
                .load(Ordering::SeqCst)
        );
        show_catalog_unlocked(app.handle()).await.unwrap();
        assert_eq!(tab_list(&embedded).unwrap().ids.len(), 2);
        assert_eq!(selected_tab(&embedded).unwrap().id, "personal:a");
        close_tab_unlocked(app.handle(), &embedded, "personal:a")
            .await
            .unwrap();
        assert_eq!(selected_tab(&embedded).unwrap().id, "managed:a");
        select_tab_unlocked(app.handle(), &embedded, "managed:a")
            .await
            .unwrap();
        assert!(embedded.viewer_visible.load(Ordering::SeqCst));
        close_all_unlocked(app.handle(), &embedded).await.unwrap();
        assert!(!embedded.viewer_visible.load(Ordering::SeqCst));
        assert!(!embedded.overview_open.load(Ordering::SeqCst));
        assert!(app.get_webview("main").is_some());
        assert!(tab_list(&embedded).unwrap().ids.is_empty());
        assert!(selected_tab(&embedded).is_err());
    }

    // @spec CLIENT-063
    #[test]
    fn chrome_navigation_stays_on_its_local_document() {
        for frontend in ["tauri://localhost/index.html", "http://localhost:1420/"] {
            let frontend = Url::parse(frontend).unwrap();
            assert!(is_frame_url(
                &frontend,
                &frontend.join("/embedded-frame.html").unwrap()
            ));
            for candidate in [
                "https://media.example.com/embedded-frame.html",
                "http://localhost:1421/embedded-frame.html",
                "data:text/html,remote",
                "tauri://localhost/index.html",
            ] {
                assert!(!is_frame_url(&frontend, &Url::parse(candidate).unwrap()));
            }
        }
    }

    // @spec CLIENT-087 CLIENT-088
    #[test]
    fn page_title_is_shown_only_for_the_site_and_hides_provider_details() {
        let policy = NavigationPolicy::new(
            "https://media.example.com",
            "https://login.example.com/oidc",
        )
        .unwrap();
        let page = Url::parse("https://media.example.com/library?token=secret").unwrap();
        assert_eq!(
            frame_title(&policy, &page, Some("Library")).as_deref(),
            Some("Library")
        );
        assert_eq!(frame_title(&policy, &page, None), None);
        let provider = Url::parse("https://login.example.com/oidc/authorize?code=secret").unwrap();
        assert_eq!(
            frame_title(&policy, &provider, Some("Acme login")).as_deref(),
            Some("Sign in")
        );
        assert_eq!(
            frame_title(&policy, &provider, None).as_deref(),
            Some("Sign in")
        );
        let other = Url::parse("https://other.example.com/private").unwrap();
        assert_eq!(frame_title(&policy, &other, Some("Private")), None);
    }

    // @spec CLIENT-088
    #[test]
    fn page_title_is_normalized_shortened_and_ignores_url_placeholders() {
        let policy =
            NavigationPolicy::new("https://media.example.com", "https://login.example.com")
                .unwrap();
        let page = Url::parse("https://media.example.com/movies").unwrap();
        let title = |raw: &str| frame_title(&policy, &page, Some(raw));
        assert_eq!(
            title("  Movies\n\t\u{7}–  Media ").as_deref(),
            Some("Movies – Media")
        );
        assert_eq!(title(" \n\t "), None);
        assert_eq!(title("https://media.example.com/movies"), None);
        assert_eq!(title("media.example.com/movies"), None);
        assert_eq!(
            title(&"a".repeat(80)).as_deref(),
            Some("a".repeat(80).as_str())
        );
        assert_eq!(title(&"é".repeat(81)), Some(format!("{}…", "é".repeat(79))));
    }

    // @spec CLIENT-087
    #[test]
    fn previous_title_is_cleared_when_a_load_ends_without_a_new_title() {
        let mut title = TitleState::default();
        title.changed("First".to_owned());
        title.load_started();
        assert_eq!(title.current(), Some("First"));
        title.load_finished();
        assert_eq!(title.current(), None);

        title.load_started();
        title.changed("Second".to_owned());
        title.load_finished();
        assert_eq!(title.current(), Some("Second"));
        title.changed("Third".to_owned());
        assert_eq!(title.current(), Some("Third"));
    }

    // @spec CLIENT-063 CLIENT-065 CLIENT-135
    #[test]
    fn frame_navigation_rejects_remote_content_and_closes_multi_webview_window() {
        let app = mock_builder().build(mock_context(noop_assets())).unwrap();
        let main = WebviewWindowBuilder::new(&app, "main", WebviewUrl::App("index.html".into()))
            .build()
            .unwrap();
        let frame = main
            .as_ref()
            .window()
            .add_child(
                tauri::webview::WebviewBuilder::new(
                    FRAME_LABEL,
                    WebviewUrl::App("embedded-frame.html".into()),
                ),
                tauri::LogicalPosition::new(0.0, 0.0),
                tauri::LogicalSize::new(800.0, 600.0),
            )
            .unwrap();
        let remote = frame
            .window()
            .add_child(
                tauri::webview::WebviewBuilder::new(
                    WINDOW_LABEL,
                    WebviewUrl::External(Url::parse("https://media.example.com").unwrap()),
                ),
                tauri::LogicalPosition::new(0.0, 100.0),
                tauri::LogicalSize::new(800.0, 500.0),
            )
            .unwrap();
        assert!(require_frame(&frame).is_ok());
        assert!(require_frame(&remote).is_err());
        assert!(app.get_webview_window(FRAME_LABEL).is_none());
        assert!(close_active_view(app.handle()).unwrap());
        assert!(app.get_webview("main").is_some());
        assert!(app.get_webview(FRAME_LABEL).is_none());
        assert!(app.get_webview(WINDOW_LABEL).is_none());
    }
}

#[derive(serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct FrameInfo {
    site_name: String,
    page_title: Option<String>,
    #[serde(flatten)]
    load: LoadState,
}

/// @spec CLIENT-063 CLIENT-087 CLIENT-088 CLIENT-095 CLIENT-096
#[tauri::command]
pub async fn embedded_frame_info(
    caller: tauri::Webview,
    app: AppHandle,
    embedded: State<'_, EmbeddedViewState>,
) -> Result<FrameInfo, String> {
    require_frame(&caller)?;
    let _lifecycle = embedded.lifecycle.lock().await;
    let tab = selected_tab(&embedded)?;
    let site_name = tab.site.site_name.clone();
    let page_title = current_page_title(&app, &tab);
    #[cfg(not(target_os = "android"))]
    let load = *tab
        .load
        .lock()
        .map_err(|_| "The embedded load state is unavailable.")?;
    #[cfg(target_os = "android")]
    let load = LoadState::default();
    Ok(FrameInfo {
        site_name,
        page_title,
        load,
    })
}

fn current_page_title<R: tauri::Runtime>(app: &AppHandle<R>, tab: &OpenTab) -> Option<String> {
    #[cfg(not(target_os = "android"))]
    {
        let url = app.get_webview(&tab.label)?.url().ok()?;
        current_title(&tab.navigation, &tab.title, &url)
    }
    #[cfg(target_os = "android")]
    {
        let _ = (app, tab);
        None
    }
}

/// @spec CLIENT-063 CLIENT-066
#[tauri::command]
pub async fn resize_embedded_site(
    caller: tauri::Webview,
    app: AppHandle,
    embedded: State<'_, EmbeddedViewState>,
    top: f64,
) -> Result<(), String> {
    require_frame(&caller)?;
    let _lifecycle = embedded.lifecycle.lock().await;
    #[cfg(not(target_os = "android"))]
    {
        let window = caller.window();
        let size = window.inner_size().map_err(|error| error.to_string())?;
        let scale = window.scale_factor().map_err(|error| error.to_string())?;
        let height = f64::from(size.height) / scale;
        if !top.is_finite() || top <= 0.0 || top >= height {
            return Err(
                "The Digital Fortress frame does not leave room for the embedded site.".to_owned(),
            );
        }
        *embedded
            .frame_top
            .lock()
            .map_err(|_| "The viewer layout is unavailable.")? = top;
        let tab = selected_tab(&embedded)?;
        let site = app
            .get_webview(&tab.label)
            .ok_or("No embedded site is open.")?;
        site.set_position(tauri::LogicalPosition::new(0.0, top))
            .and_then(|_| {
                site.set_size(tauri::LogicalSize::new(
                    f64::from(size.width) / scale,
                    height - top,
                ))
            })
            .map_err(|error| format!("Could not resize the embedded site: {error}"))
    }
    #[cfg(target_os = "android")]
    {
        let _ = (app, top);
        Err("Android embedded layout is managed by its native frame.".to_owned())
    }
}

// @spec CLIENT-126 CLIENT-134
#[tauri::command]
pub async fn set_embedded_overview(
    caller: tauri::Webview,
    app: AppHandle,
    embedded: State<'_, EmbeddedViewState>,
    open: bool,
) -> Result<(), String> {
    require_frame(&caller)?;
    let _lifecycle = embedded.lifecycle.lock().await;
    #[cfg(not(target_os = "android"))]
    {
        set_overview_unlocked(&app, &embedded, open)
    }
    #[cfg(target_os = "android")]
    {
        let _ = (app, open);
        Err("Android tab overview is managed by its native frame.".to_owned())
    }
}

#[cfg(not(target_os = "android"))]
fn set_overview_unlocked<R: tauri::Runtime>(
    app: &AppHandle<R>,
    embedded: &EmbeddedViewState,
    open: bool,
) -> Result<(), String> {
    if embedded.overview_open.load(Ordering::SeqCst) == open {
        return Ok(());
    }
    if !embedded.viewer_visible.load(Ordering::SeqCst) {
        return Ok(());
    }
    let tab = selected_tab(embedded)?;
    let view = app
        .get_webview(&tab.label)
        .ok_or("The website tab is unavailable.")?;
    if open {
        tab.visible.store(false, Ordering::SeqCst);
        view.hide()
            .map_err(|error| format!("Could not show the tab overview: {error}"))?;
    } else {
        tab.visible.store(true, Ordering::SeqCst);
        if tab
            .load
            .lock()
            .map_err(|_| "The website load state is unavailable.")?
            .loaded
        {
            view.show()
                .map_err(|error| format!("Could not resume the website: {error}"))?;
        }
    }
    embedded.overview_open.store(open, Ordering::SeqCst);
    Ok(())
}

/// @spec CLIENT-065 CLIENT-066 CLIENT-122 CLIENT-128
#[tauri::command]
pub async fn close_embedded_site(
    caller: tauri::Webview,
    app: AppHandle,
    embedded: State<'_, EmbeddedViewState>,
) -> Result<(), String> {
    require_frame(&caller)?;
    let _lifecycle = embedded.lifecycle.lock().await;
    let id = selected_tab(&embedded)?.id;
    close_tab_unlocked(&app, &embedded, &id).await?;
    persist_tabs(&app, &embedded).await
}

/// @spec CLIENT-123 CLIENT-066
#[tauri::command]
pub async fn embedded_site_refresh(
    caller: tauri::Webview,
    app: AppHandle,
    embedded: State<'_, EmbeddedViewState>,
) -> Result<(), String> {
    require_frame(&caller)?;
    let _lifecycle = embedded.lifecycle.lock().await;
    selected_webview(&app, &embedded)?
        .reload()
        .map_err(|error| format!("Could not refresh the embedded site: {error}"))
}

/// Recreates the embedded view at its manifest URL so the new webview has no prior history.
/// @spec CLIENT-122
#[tauri::command]
pub async fn embedded_site_home(
    caller: tauri::Webview,
    app: AppHandle,
    embedded: State<'_, EmbeddedViewState>,
) -> Result<(), String> {
    require_frame(&caller)?;
    let _lifecycle = embedded.lifecycle.lock().await;
    let tab = selected_tab(&embedded)?;
    #[cfg(target_os = "android")]
    let site = &tab.site;

    #[cfg(not(target_os = "android"))]
    {
        prepare_tab_home(&app, &tab)?;
        if let Err(error) = build_frame(&app, &tab) {
            if let Err(restore) = show_catalog_unlocked(&app).await {
                report_open_error(&app, &restore);
            }
            report_open_error(&app, &error);
            return Err(error);
        }
        select_tab_unlocked(&app, &embedded, &tab.id).await
    }

    #[cfg(target_os = "android")]
    {
        tauri_plugin_embedded_cookie_clear::home_site(&app, site.site_url.as_str()).await
    }
}

#[cfg(not(target_os = "android"))]
fn prepare_tab_home<R: tauri::Runtime>(app: &AppHandle<R>, tab: &OpenTab) -> Result<(), String> {
    if let Some(view) = app.get_webview(&tab.label) {
        view.close()
            .map_err(|error| format!("Could not reset the site: {error}"))?;
    }
    *tab.navigation
        .lock()
        .map_err(|_| "The embedded navigation policy is unavailable.")? = Some(
        NavigationPolicy::new(tab.site.site_url.as_str(), &tab.site.issuer_origin)?,
    );
    *tab.load
        .lock()
        .map_err(|_| "The embedded load state is unavailable.")? = LoadState::opening();
    *tab.title
        .lock()
        .map_err(|_| "The embedded page title is unavailable.")? = TitleState::default();
    Ok(())
}

/// @spec CLIENT-064 CLIENT-066 CLIENT-127
#[tauri::command]
pub async fn embedded_site_back(
    caller: tauri::Webview,
    app: AppHandle,
    embedded: State<'_, EmbeddedViewState>,
) -> Result<(), String> {
    require_frame(&caller)?;
    let _lifecycle = embedded.lifecycle.lock().await;
    #[cfg(not(target_os = "android"))]
    if embedded.overview_open.load(Ordering::SeqCst) {
        return set_overview_unlocked(&app, &embedded, false);
    }
    let tab = selected_tab(&embedded)?;
    let site = app
        .get_webview(&tab.label)
        .ok_or("No embedded site is open.")?;
    let (send, receive) = tokio::sync::oneshot::channel();
    site.with_webview(move |view| {
        #[cfg(target_os = "linux")]
        let result = {
            use webkit2gtk::WebViewExt;
            let native = view.inner();
            let can_go_back = native.can_go_back();
            if can_go_back {
                native.go_back();
            }
            Ok::<_, String>(can_go_back)
        };
        #[cfg(target_os = "windows")]
        let result = (|| {
            // The controller and its COM interfaces are accessed on the webview thread.
            unsafe {
                let native = view
                    .controller()
                    .CoreWebView2()
                    .map_err(|error| error.to_string())?;
                let mut can_go_back = Default::default();
                native
                    .CanGoBack(&mut can_go_back)
                    .map_err(|error| error.to_string())?;
                if can_go_back.as_bool() {
                    native.GoBack().map_err(|error| error.to_string())?;
                }
                Ok::<_, String>(can_go_back.as_bool())
            }
        })();
        #[cfg(not(any(target_os = "linux", target_os = "windows")))]
        let result = {
            let _ = view;
            Err::<bool, _>("Embedded frame commands are unavailable on this platform.".to_owned())
        };
        let _ = send.send(result);
    })
    .map_err(|error| format!("Could not access embedded history: {error}"))?;
    let went_back = tokio::time::timeout(std::time::Duration::from_secs(10), receive)
        .await
        .map_err(|_| "Timed out navigating the embedded site.")?
        .map_err(|_| "Embedded history did not respond.")??;
    if !went_back {
        show_catalog_unlocked(&app).await?;
    }
    Ok(())
}

#[cfg(any(target_os = "linux", target_os = "windows"))]
fn profile_directory(app: &AppHandle) -> Result<std::path::PathBuf, String> {
    let directory = app
        .path()
        .app_data_dir()
        .map_err(|error| format!("Could not locate the embedded browser profile: {error}"))?
        .join("embedded-webview");
    std::fs::create_dir_all(&directory)
        .map_err(|error| format!("Could not create the embedded browser profile: {error}"))?;
    Ok(directory)
}

#[cfg(not(target_os = "android"))]
fn report_open_error(app: &AppHandle, message: &str) {
    if let Err(emit_error) = app.emit("embedded-site-error", message) {
        eprintln!("{message}; could not notify the Digital Fortress window: {emit_error}");
    }
}

#[cfg(not(target_os = "android"))]
fn open_external(app: &AppHandle, url: &Url) {
    let Some(url) = validate_external(url.as_str(), ExternalKind::Web) else {
        return;
    };
    if app.opener().open_url(url.as_str(), None::<&str>).is_err() {
        report_open_error(app, "Could not open the link in the system browser.");
    }
}

#[cfg(not(target_os = "android"))]
fn navigation_allowed(
    app: &AppHandle,
    navigation: &Mutex<Option<NavigationPolicy>>,
    url: &Url,
) -> bool {
    match navigation.lock() {
        Ok(policy) if policy.as_ref().is_some_and(|policy| policy.allows(url)) => true,
        Ok(_) => {
            open_external(app, url);
            false
        }
        Err(_) => {
            report_open_error(app, "The embedded navigation policy is unavailable.");
            false
        }
    }
}

#[cfg(not(target_os = "android"))]
fn build_window(
    app: &AppHandle,
    url: Url,
    navigation: Arc<Mutex<Option<NavigationPolicy>>>,
    visible: bool,
) -> Result<WebviewWindow, String> {
    let navigation_app = app.clone();
    let new_window_app = app.clone();
    let builder = WebviewWindowBuilder::new(app, WINDOW_LABEL, WebviewUrl::External(url))
        .title("Digital Fortress site")
        .inner_size(1024.0, 768.0)
        .visible(visible)
        .on_navigation(move |url| navigation_allowed(&navigation_app, &navigation, url))
        .on_new_window(move |url, _| {
            open_external(&new_window_app, &url);
            NewWindowResponse::Deny
        });

    #[cfg(any(target_os = "linux", target_os = "windows"))]
    let builder = builder.data_directory(profile_directory(app)?);

    builder
        .build()
        .map_err(|error| format!("Could not open the embedded site: {error}"))
}

/// @spec CLIENT-050 CLIENT-051 CLIENT-052 CLIENT-063 CLIENT-066 CLIENT-070 CLIENT-105 CLIENT-116 CLIENT-125
#[tauri::command]
pub async fn open_site_in_app(
    caller: tauri::Webview,
    app: AppHandle,
    site_id: String,
    session: State<'_, SessionManager>,
    embedded: State<'_, EmbeddedViewState>,
) -> Result<(), String> {
    require_trusted(&caller)?;
    let _lifecycle = embedded.lifecycle.lock().await;
    reconcile_scope(&app, &session, &embedded).await?;
    open_tab_unlocked(&app, &session, &embedded, &site_id, None).await?;
    record_tab_selection(&embedded, Some(&site_id))?;
    persist_tabs(&app, &embedded).await
}

// @spec CLIENT-125 CLIENT-133
async fn open_tab_unlocked(
    app: &AppHandle,
    session: &SessionManager,
    embedded: &EmbeddedViewState,
    site_id: &str,
    restoration_scope: Option<&str>,
) -> Result<(), String> {
    let origin = crate::saved_origin(&app)?;
    let opening_scope = session.tab_scope(&origin).await;
    if let Some(scope) = restoration_scope {
        require_restoration_scope(session, &origin, scope).await?;
    }
    let id = if site_id.starts_with("managed:") || site_id.starts_with("personal:") {
        site_id.to_owned()
    } else {
        format!("managed:{site_id}")
    };
    let existing = embedded
        .tabs
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .iter()
        .any(|tab| tab.id == id);
    if existing {
        return select_tab_unlocked(app, embedded, &id).await;
    }
    let site = match restoration_scope {
        Some(scope) => session.restoration_site(&origin, scope, &id).await?,
        None => session.embedded_site(&origin, &id).await,
    }
    .ok_or("This site is not available for embedded browsing.")?;
    #[cfg(not(target_os = "android"))]
    let policy = NavigationPolicy::new(site.site_url.as_str(), &site.issuer_origin)?;
    #[cfg(target_os = "android")]
    let (_, issuer_origin) = embedded_origins(site.site_url.as_str(), &site.issuer_origin)?;
    let tab = OpenTab {
        id: id.clone(),
        label: format!("embedded-tab-{}", NEXT_TAB.fetch_add(1, Ordering::SeqCst)),
        site: site.clone(),
        #[cfg(not(target_os = "android"))]
        navigation: Arc::new(Mutex::new(Some(policy))),
        load: Arc::new(Mutex::new(LoadState {
            loading: true,
            loaded: false,
        })),
        #[cfg(not(target_os = "android"))]
        title: Arc::new(Mutex::new(TitleState::default())),
        visible: Arc::new(AtomicBool::new(false)),
    };
    #[cfg(not(target_os = "android"))]
    let result = build_frame(app, &tab);
    #[cfg(target_os = "android")]
    let native_revision = *embedded
        .native_close_all_revision
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?;
    #[cfg(target_os = "android")]
    let result = tauri_plugin_embedded_cookie_clear::open_tab(
        &app,
        &id,
        site.site_url.as_str(),
        &issuer_origin,
        &site.site_name,
    )
    .await;
    result?;
    #[cfg(target_os = "android")]
    {
        confirm_native_open(
            embedded,
            &tab,
            native_revision,
            tauri_plugin_embedded_cookie_clear::tabs(app)
                .await
                .map(|native| native.close_all_revision),
            || tauri_plugin_embedded_cookie_clear::close_tab(app, &id),
        )
        .await?;
    }
    if session.tab_scope(&origin).await != opening_scope
        || (restoration_scope.is_some()
            && session.tab_restoration_scope(&origin).await.as_deref() != restoration_scope)
    {
        #[cfg(not(target_os = "android"))]
        if let Some(view) = app.get_webview(&tab.label) {
            view.close()
                .map_err(|error| format!("Could not discard an obsolete website tab: {error}"))?;
        }
        #[cfg(target_os = "android")]
        tauri_plugin_embedded_cookie_clear::close_tab(app, &id).await?;
        return Err("The account changed while the website was opening.".into());
    }
    embedded
        .closed_before_restore
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .retain(|closed| closed != &id);
    embedded
        .tabs
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .push(tab);
    select_tab_unlocked(app, embedded, &id).await
}

#[cfg(any(target_os = "android", test))]
async fn confirm_native_open<F, Fut>(
    embedded: &EmbeddedViewState,
    tab: &OpenTab,
    previous_revision: Option<u64>,
    snapshot: Result<u64, String>,
    rollback: F,
) -> Result<(), String>
where
    F: FnOnce() -> Fut,
    Fut: std::future::Future<Output = Result<(), String>>,
{
    let error = match snapshot {
        Ok(revision) if previous_revision.is_none_or(|previous| previous == revision) => {
            *embedded
                .native_close_all_revision
                .lock()
                .map_err(|_| "Open tabs are unavailable.")? = Some(revision);
            return Ok(());
        }
        Ok(_) => "Close all was selected while website tabs were opening.".to_owned(),
        Err(error) => format!("Could not confirm the opened website tab: {error}"),
    };
    if let Err(cleanup) = rollback().await {
        let error =
            format!("{error}; could not close the opened tab: {cleanup}. Close the tab to retry.");
        tab.visible.store(true, Ordering::SeqCst);
        embedded
            .tabs
            .lock()
            .map_err(|_| "Open tabs are unavailable.")?
            .push(tab.clone());
        *embedded
            .selected
            .lock()
            .map_err(|_| "Open tabs are unavailable.")? = Some(tab.id.clone());
        *embedded
            .warning
            .lock()
            .map_err(|_| "Open tabs are unavailable.")? = Some(error.clone());
        return Err(error);
    }
    Err(error)
}

fn require_trusted<R: tauri::Runtime>(caller: &tauri::Webview<R>) -> Result<(), String> {
    if (caller.label() == "main" && caller.window().label() == "main")
        || (caller.label() == FRAME_LABEL && caller.window().label() == "main")
    {
        Ok(())
    } else {
        Err("Website tabs can be controlled only from Digital Fortress.".into())
    }
}

// @spec CLIENT-126 CLIENT-133
/// Every selection path, including reopening and close fallback, refuses private tabs outside private mode.
/// @spec CLIENT-139
fn require_selectable(tab: &OpenTab, private_mode: bool) -> Result<(), String> {
    if tab.site.is_private && !private_mode {
        return Err("That website is not available.".into());
    }
    Ok(())
}

async fn select_tab_unlocked<R: tauri::Runtime>(
    app: &AppHandle<R>,
    embedded: &EmbeddedViewState,
    id: &str,
) -> Result<(), String> {
    let tabs = embedded
        .tabs
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .clone();
    let selected = tabs
        .iter()
        .find(|tab| tab.id == id)
        .ok_or("This tab is no longer open.")?;
    require_selectable(
        selected,
        app.try_state::<SessionManager>()
            .is_some_and(|session| session.private_mode()),
    )?;
    #[cfg(not(target_os = "android"))]
    {
        let overview_open = embedded.overview_open.load(Ordering::SeqCst);
        for tab in &tabs {
            tab.visible.store(false, Ordering::SeqCst);
            if let Some(view) = app.get_webview(&tab.label) {
                view.hide()
                    .map_err(|error| format!("Could not hide a website tab: {error}"))?;
            }
        }
        selected.visible.store(!overview_open, Ordering::SeqCst);
        if !overview_open
            && selected
                .load
                .lock()
                .map_err(|_| "The tab load state is unavailable.")?
                .loaded
        {
            app.get_webview(&selected.label)
                .ok_or("This website tab is unavailable.")?
                .show()
                .map_err(|error| format!("Could not display the website tab: {error}"))?;
        }
        let frame = app
            .get_webview(FRAME_LABEL)
            .ok_or("The website viewer is unavailable.")?;
        let main = app
            .get_webview("main")
            .ok_or("The catalog is unavailable.")?;
        main.hide()
            .map_err(|error| format!("Could not hide the catalog: {error}"))?;
        frame
            .show()
            .and_then(|_| frame.set_focus())
            .map_err(|error| format!("Could not focus the website viewer: {error}"))?;
        embedded.viewer_visible.store(true, Ordering::SeqCst);
        let window = frame.window();
        let size = window.inner_size().map_err(|error| error.to_string())?;
        let scale = window.scale_factor().map_err(|error| error.to_string())?;
        let top = (*embedded
            .frame_top
            .lock()
            .map_err(|_| "The viewer layout is unavailable.")?)
        .max(56.0);
        if let Some(site) = app.get_webview(&selected.label) {
            site.set_position(tauri::LogicalPosition::new(0.0, top))
                .and_then(|_| {
                    site.set_size(tauri::LogicalSize::new(
                        f64::from(size.width) / scale,
                        (f64::from(size.height) / scale - top).max(1.0),
                    ))
                })
                .map_err(|error| format!("Could not size the website: {error}"))?;
        }
        app.emit_to(
            FRAME_LABEL,
            "embedded-title",
            current_page_title(app, selected),
        )
        .map_err(|error| error.to_string())?;
        let load = *selected
            .load
            .lock()
            .map_err(|_| "The tab load state is unavailable.")?;
        app.emit_to(FRAME_LABEL, "embedded-loading", load)
            .map_err(|error| error.to_string())?;
    }
    #[cfg(target_os = "android")]
    {
        let _ = selected;
        tauri_plugin_embedded_cookie_clear::select_tab(app, id).await?;
    }
    *embedded
        .selected
        .lock()
        .map_err(|_| "Open tabs are unavailable.")? = Some(id.to_owned());
    Ok(())
}

async fn show_catalog_unlocked<R: tauri::Runtime>(app: &AppHandle<R>) -> Result<(), String> {
    #[cfg(target_os = "android")]
    {
        tauri_plugin_embedded_cookie_clear::show_catalog(app).await
    }
    #[cfg(not(target_os = "android"))]
    {
        let embedded = app.state::<EmbeddedViewState>();
        for tab in embedded
            .tabs
            .lock()
            .map_err(|_| "Open tabs are unavailable.")?
            .iter()
        {
            tab.visible.store(false, Ordering::SeqCst);
            if let Some(view) = app.get_webview(&tab.label) {
                view.hide()
                    .map_err(|error| format!("Could not hide a website tab: {error}"))?;
            }
        }
        if let Some(frame) = app.get_webview(FRAME_LABEL) {
            frame
                .hide()
                .map_err(|error| format!("Could not hide the website viewer: {error}"))?;
        }
        let main = app
            .get_webview("main")
            .ok_or("The catalog is unavailable.")?;
        main.show()
            .and_then(|_| main.set_focus())
            .map_err(|error| format!("Could not return to the catalog: {error}"))?;
        embedded.viewer_visible.store(false, Ordering::SeqCst);
        embedded.overview_open.store(false, Ordering::SeqCst);
        Ok(())
    }
}

// @spec CLIENT-128
async fn close_tab_unlocked<R: tauri::Runtime>(
    app: &AppHandle<R>,
    embedded: &EmbeddedViewState,
    id: &str,
) -> Result<(), String> {
    #[cfg(not(target_os = "android"))]
    let was_visible = embedded.viewer_visible.load(Ordering::SeqCst);
    #[cfg(not(target_os = "android"))]
    let overview_was_open = embedded.overview_open.load(Ordering::SeqCst);
    let tab = embedded
        .tabs
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .iter()
        .find(|tab| tab.id == id)
        .cloned()
        .ok_or("This tab is no longer open.")?;
    #[cfg(target_os = "android")]
    let _ = &tab;
    #[cfg(not(target_os = "android"))]
    if let Some(view) = app.get_webview(&tab.label) {
        view.close()
            .map_err(|error| format!("Could not close the website tab: {error}"))?;
    }
    #[cfg(target_os = "android")]
    tauri_plugin_embedded_cookie_clear::close_tab(app, id).await?;
    embedded
        .closed_before_restore
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .push(id.to_owned());
    if let Some(pending) = embedded
        .pending_restore
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .as_mut()
    {
        pending.close(id);
    }
    let mut list = tab_list(embedded)?;
    let was_selected = list.selected_id.as_deref() == Some(id);
    list.close(id);
    if !app
        .try_state::<SessionManager>()
        .is_some_and(|session| session.private_mode())
    {
        list.selected_id = without_ids(&list, &private_tab_ids(embedded)?).selected_id;
    }
    embedded
        .tabs
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .retain(|tab| tab.id != id);
    *embedded
        .selected
        .lock()
        .map_err(|_| "Open tabs are unavailable.")? = list.selected_id.clone();
    if list.ids.is_empty() {
        #[cfg(not(target_os = "android"))]
        close_active_site(app).await?;
        show_catalog_unlocked(app).await?;
    } else if was_selected && list.selected_id.is_none() {
        // Only hidden private tabs remain.
        show_catalog_unlocked(app).await?;
    } else if was_selected {
        #[cfg(not(target_os = "android"))]
        select_tab_unlocked(
            app,
            embedded,
            list.selected_id.as_deref().ok_or("No tab is selected.")?,
        )
        .await?;
        #[cfg(not(target_os = "android"))]
        if !was_visible {
            show_catalog_unlocked(app).await?;
        } else if overview_was_open {
            set_overview_unlocked(app, embedded, true)?;
        }
        record_tab_selection(embedded, list.selected_id.as_deref())?;
    }
    Ok(())
}

// @spec CLIENT-129 CLIENT-132
async fn close_all_unlocked<R: tauri::Runtime>(
    app: &AppHandle<R>,
    embedded: &EmbeddedViewState,
) -> Result<(), String> {
    // Keep failures represented in the registry until the platform confirms release.
    close_active_site(app).await?;
    #[cfg(not(target_os = "android"))]
    if embedded.viewer_visible.load(Ordering::SeqCst) {
        show_catalog_unlocked(app).await?;
    }
    #[cfg(target_os = "android")]
    {
        let native = tauri_plugin_embedded_cookie_clear::tabs(app).await?;
        *embedded
            .native_close_all_revision
            .lock()
            .map_err(|_| "Open tabs are unavailable.")? = Some(native.close_all_revision);
    }
    embedded
        .tabs
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .clear();
    *embedded
        .selected
        .lock()
        .map_err(|_| "Open tabs are unavailable.")? = None;
    *embedded
        .pending_restore
        .lock()
        .map_err(|_| "Open tabs are unavailable.")? = None;
    *embedded
        .warning
        .lock()
        .map_err(|_| "Open tabs are unavailable.")? = None;
    embedded.close_pending.store(false, Ordering::SeqCst);
    *embedded
        .restored
        .lock()
        .map_err(|_| "Open tabs are unavailable.")? = embedded
        .scope
        .lock()
        .map_err(|_| "The tab account is unavailable.")?
        .clone();
    embedded
        .closed_before_restore
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .clear();
    Ok(())
}

pub(crate) async fn close_tabs_for_origin_change_unlocked(
    app: &AppHandle,
    embedded: &EmbeddedViewState,
) -> Result<(), String> {
    close_all_unlocked(app, embedded).await
}

fn tab_list(embedded: &EmbeddedViewState) -> Result<SavedTabs, String> {
    Ok(SavedTabs {
        ids: embedded
            .tabs
            .lock()
            .map_err(|_| "Open tabs are unavailable.")?
            .iter()
            .map(|tab| tab.id.clone())
            .collect(),
        selected_id: embedded
            .selected
            .lock()
            .map_err(|_| "Open tabs are unavailable.")?
            .clone(),
    })
}

fn record_tab_selection(embedded: &EmbeddedViewState, id: Option<&str>) -> Result<(), String> {
    if let Some(id) = id
        && let Some(pending) = embedded
            .pending_restore
            .lock()
            .map_err(|_| "Open tabs are unavailable.")?
            .as_mut()
    {
        pending.selected_id = Some(id.to_owned());
    }
    Ok(())
}

fn merge_pending_tabs(record: &SavedTabs, live: &SavedTabs, closed: &[String]) -> SavedTabs {
    let mut merged = record.merge_live(live, closed);
    merged.selected_id = record
        .selected_id
        .as_ref()
        .filter(|id| merged.ids.contains(id))
        .cloned()
        .or(merged.selected_id);
    merged
}

fn private_tab_ids(embedded: &EmbeddedViewState) -> Result<Vec<String>, String> {
    Ok(embedded
        .tabs
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .iter()
        .filter(|tab| tab.site.is_private)
        .map(|tab| tab.id.clone())
        .collect())
}

/// Removes the given tabs, moving a removed selection to the nearest remaining tab.
fn without_ids(list: &SavedTabs, ids: &[String]) -> SavedTabs {
    let mut remaining = list.clone();
    for id in ids {
        remaining.close(id);
    }
    remaining
}

/// Private tabs never reach durable storage; a private selection is saved as the nearest public tab.
/// @spec CLIENT-139
fn without_private_tabs(
    embedded: &EmbeddedViewState,
    list: &SavedTabs,
    manifest_private_ids: &[String],
) -> Result<SavedTabs, String> {
    let mut ids = private_tab_ids(embedded)?;
    ids.extend(manifest_private_ids.iter().cloned());
    Ok(without_ids(list, &ids))
}

/// Refreshes managed tab privacy from the current manifest.
/// @spec CLIENT-139
fn apply_site_privacy(embedded: &EmbeddedViewState, private_ids: &[String]) -> Result<(), String> {
    for tab in embedded
        .tabs
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .iter_mut()
        .filter(|tab| tab.id.starts_with("managed:"))
    {
        tab.site.is_private = private_ids.contains(&tab.id);
    }
    Ok(())
}

/// Outside private mode, a tab that became private is deselected and its viewer hidden.
/// @spec CLIENT-139
async fn enforce_tab_privacy<R: tauri::Runtime>(
    app: &AppHandle<R>,
    session: &SessionManager,
    embedded: &EmbeddedViewState,
    origin: &DigitalFortressOrigin,
) -> Result<(), String> {
    if let Some(ids) = session.private_site_ids(origin).await {
        apply_site_privacy(embedded, &ids)?;
    }
    if session.private_mode() {
        #[cfg(target_os = "android")]
        set_native_tab_access(app, embedded, true).await?;
        return Ok(());
    }
    let private = private_tab_ids(embedded)?;
    let list = tab_list(embedded)?;
    if list.selected_id.as_ref().is_some_and(|id| private.contains(id)) {
        *embedded
            .selected
            .lock()
            .map_err(|_| "Open tabs are unavailable.")? = without_ids(&list, &private).selected_id;
        show_catalog_unlocked(app).await?;
    }
    #[cfg(target_os = "android")]
    set_native_tab_access(app, embedded, false).await?;
    Ok(())
}

#[cfg(target_os = "android")]
async fn set_native_tab_access<R: tauri::Runtime>(
    app: &AppHandle<R>,
    embedded: &EmbeddedViewState,
    private_mode: bool,
) -> Result<(), String> {
    let ids = {
        let tabs = embedded
            .tabs
            .lock()
            .map_err(|_| "Open tabs are unavailable.")?;
        authorized_tab_ids(&tabs, private_mode)
    };
    tauri_plugin_embedded_cookie_clear::set_authorized_tab_ids(app, &ids).await
}

#[cfg(any(target_os = "android", test))]
fn authorized_tab_ids(tabs: &[OpenTab], private_mode: bool) -> Vec<String> {
    tabs.iter()
        .filter(|tab| private_mode || !tab.site.is_private)
        .map(|tab| tab.id.clone())
        .collect()
}

async fn persist_tabs(app: &AppHandle, embedded: &EmbeddedViewState) -> Result<(), String> {
    persist_tab_record(
        &app.state::<SessionManager>(),
        &crate::saved_origin(app)?,
        embedded,
    )
    .await
}

async fn persist_tab_record(
    session: &SessionManager,
    origin: &DigitalFortressOrigin,
    embedded: &EmbeddedViewState,
) -> Result<(), String> {
    let manifest_private_ids = session.private_site_ids(origin).await;
    if let Some(ids) = &manifest_private_ids {
        apply_site_privacy(embedded, ids)?;
    }
    let manifest_private_ids = manifest_private_ids.unwrap_or_default();
    let live = tab_list(embedded)?;
    let scope = embedded
        .scope
        .lock()
        .map_err(|_| "The tab account is unavailable.")?
        .clone()
        .ok_or("Connect and refresh your profile before saving open tabs.")?;
    let restored = embedded
        .restored
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .clone();
    let pending = embedded
        .pending_restore
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .clone();
    let closed = embedded
        .closed_before_restore
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .clone();
    let baseline = if let Some(pending) = pending.as_ref() {
        Some(pending.clone())
    } else if restored.as_ref() != Some(&scope) {
        match session.tab_record(origin).await? {
            Some((record_scope, record)) if record_scope == scope => Some(record),
            Some(_) => return Err("The account changed before open tabs could be saved.".into()),
            None => None,
        }
    } else {
        None
    };
    let list = baseline.map_or_else(
        || live.clone(),
        |record| {
            if pending.is_some() {
                merge_pending_tabs(&record, &live, &closed)
            } else {
                record.merge_live(&live, &closed)
            }
        },
    );
    let result = session
        .save_tabs(origin, &scope, &without_private_tabs(embedded, &list, &manifest_private_ids)?)
        .await;
    *embedded
        .saved
        .lock()
        .map_err(|_| "Open tabs are unavailable.")? = Some(live);
    if pending.is_some() {
        *embedded
            .pending_restore
            .lock()
            .map_err(|_| "Open tabs are unavailable.")? = Some(list);
        if let Err(error) = &result {
            let mut warning = embedded
                .warning
                .lock()
                .map_err(|_| "Open tabs are unavailable.")?;
            *warning = Some(format!("Some tabs could not be restored. {error}"));
        }
    } else {
        *embedded
            .warning
            .lock()
            .map_err(|_| "Open tabs are unavailable.")? = result.as_ref().err().cloned();
    }
    if result.is_ok() && pending.is_none() && restored.as_ref() == Some(&scope) {
        embedded
            .closed_before_restore
            .lock()
            .map_err(|_| "Open tabs are unavailable.")?
            .clear();
    }
    result
}

async fn reconcile_scope(
    app: &AppHandle,
    session: &SessionManager,
    embedded: &EmbeddedViewState,
) -> Result<(), String> {
    reconcile_scope_at_origin(app, session, embedded, &crate::saved_origin(app)?).await
}

async fn reconcile_scope_at_origin<R: tauri::Runtime>(
    app: &AppHandle<R>,
    session: &SessionManager,
    embedded: &EmbeddedViewState,
    origin: &DigitalFortressOrigin,
) -> Result<(), String> {
    let scope = session.tab_scope(origin).await;
    let previous = embedded
        .scope
        .lock()
        .map_err(|_| "The tab account is unavailable.")?
        .clone();
    if previous != scope {
        close_all_unlocked(app, embedded).await?;
        *embedded
            .scope
            .lock()
            .map_err(|_| "The tab account is unavailable.")? = scope;
        *embedded
            .restored
            .lock()
            .map_err(|_| "The tab account is unavailable.")? = None;
        *embedded
            .saved
            .lock()
            .map_err(|_| "Open tabs are unavailable.")? = None;
        *embedded
            .warning
            .lock()
            .map_err(|_| "Open tabs are unavailable.")? = None;
        *embedded
            .pending_restore
            .lock()
            .map_err(|_| "Open tabs are unavailable.")? = None;
    }
    enforce_tab_privacy(app, session, embedded, origin).await
}

// @spec CLIENT-132
pub fn session_tabs_changed(app: &AppHandle) {
    let app = app.clone();
    tauri::async_runtime::spawn(async move {
        let embedded = app.state::<EmbeddedViewState>();
        let _lifecycle = embedded.lifecycle.lock().await;
        if let Err(error) = reconcile_scope(&app, &app.state::<SessionManager>(), &embedded).await {
            match embedded.warning.lock() {
                Ok(mut warning) => *warning = Some(error.clone()),
                Err(_) => eprintln!("The website tab warning state is unavailable."),
            }
            #[cfg(target_os = "android")]
            report_native_tab_failure(&app, error).await;
            #[cfg(not(target_os = "android"))]
            report_open_error(&app, &error);
        }
    });
}

// @spec CLIENT-126 CLIENT-130 CLIENT-131 CLIENT-132 CLIENT-133 CLIENT-139
#[tauri::command]
pub async fn get_embedded_tabs(
    caller: tauri::Webview,
    app: AppHandle,
    embedded: State<'_, EmbeddedViewState>,
    session: State<'_, SessionManager>,
) -> Result<TabSnapshot, String> {
    require_trusted(&caller)?;
    let _lifecycle = embedded.lifecycle.lock().await;
    reconcile_scope(&app, &session, &embedded).await?;
    #[cfg(target_os = "android")]
    let viewer_was_visible = sync_native_tabs(&app, &embedded).await?;
    #[cfg(not(target_os = "android"))]
    let viewer_was_visible = embedded.viewer_visible.load(Ordering::SeqCst);
    let origin = crate::saved_origin(&app)?;
    let restored_scope = embedded
        .restored
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .clone();
    let current_scope = embedded
        .scope
        .lock()
        .map_err(|_| "The tab account is unavailable.")?
        .clone();
    let restoration = if restored_scope != current_scope {
        match record_restoration_read(session.saved_tabs(&origin).await, &embedded) {
            Ok(record) => record,
            Err(_) => None, // The snapshot retains the explicit storage warning and live tabs.
        }
    } else {
        None
    };
    if let Some((scope, list)) = restoration
        && restored_scope.as_ref() != Some(&scope)
    {
        *embedded
            .restored
            .lock()
            .map_err(|_| "Open tabs are unavailable.")? = Some(scope.clone());
        let restoration_succeeded = restore_list(&app, &session, &embedded, &scope, &list)
            .await
            .is_ok();
        if !viewer_was_visible {
            // Restore the list without taking the user's catalog away during startup.
            show_catalog_unlocked(&app).await?;
        }
        let current = tab_list(&embedded)?;
        let pending = embedded
            .pending_restore
            .lock()
            .map_err(|_| "Open tabs are unavailable.")?
            .is_some();
        if restoration_succeeded && list.ids.is_empty() && current.ids.is_empty() {
            *embedded
                .saved
                .lock()
                .map_err(|_| "Open tabs are unavailable.")? = Some(current);
        } else if restoration_succeeded && !pending {
            let _ = persist_tabs(&app, &embedded).await; // The snapshot below carries any storage failure.
        }
    }
    #[cfg(not(target_os = "android"))]
    let viewer_was_visible = embedded.viewer_visible.load(Ordering::SeqCst);
    // Outside private mode, private tabs stay hidden from the catalog's tab list.
    let show_private = session.private_mode();
    let all_tabs = embedded
        .tabs
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .clone();
    let hidden_tabs = !show_private && all_tabs.iter().any(|tab| tab.site.is_private);
    let tabs: Vec<OpenTab> = all_tabs
        .into_iter()
        .filter(|tab| show_private || !tab.site.is_private)
        .collect();
    // Viewer time in an unfocused desktop window is idle time for private mode.
    #[cfg(not(target_os = "android"))]
    let window_focused = app
        .get_window("main")
        .and_then(|window| window.is_focused().ok())
        .unwrap_or(true);
    #[cfg(target_os = "android")]
    let window_focused = true;
    let selected_id = embedded
        .selected
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .clone()
        .filter(|id| tabs.iter().any(|tab| &tab.id == id));
    Ok(TabSnapshot {
        tabs: tabs
            .iter()
            .map(|tab| TabInfo {
                id: tab.id.clone(),
                site_name: tab.site.site_name.clone(),
            })
            .collect(),
        selected_id,
        warning: embedded
            .warning
            .lock()
            .map_err(|_| "Open tabs are unavailable.")?
            .clone(),
        restoration_pending: embedded
            .pending_restore
            .lock()
            .map_err(|_| "Open tabs are unavailable.")?
            .is_some(),
        viewer_visible: viewer_was_visible,
        window_focused,
        hidden_tabs,
        close_pending: embedded.close_pending.load(Ordering::SeqCst),
    })
}

#[cfg(target_os = "android")]
// @spec CLIENT-130 CLIENT-133 CLIENT-145
pub fn install_native_tab_listener(app: &AppHandle) {
    let app = app.clone();
    tauri::async_runtime::spawn(async move {
        let listener_app = app.clone();
        let result = tauri_plugin_embedded_cookie_clear::register_tab_listener(&app, move |snapshot| {
            let app = listener_app.clone();
            tauri::async_runtime::spawn(async move {
                if let Err(error) = refresh_native_tabs(&app).await {
                    report_native_tab_failure(&app, error).await;
                }
                if snapshot.overview_requested {
                    let _ = tauri::Emitter::emit(&app, "tab-overview-requested", ());
                }
            });
        })
        .await;
        if let Err(error) = result {
            report_native_tab_failure(&app, error).await;
        } else if let Err(error) = refresh_native_tabs(&app).await {
            report_native_tab_failure(&app, error).await;
        }
    });
}

#[cfg(target_os = "android")]
async fn refresh_native_tabs(app: &AppHandle) -> Result<(), String> {
    let embedded = app.state::<EmbeddedViewState>();
    let _lifecycle = embedded.lifecycle.lock().await;
    if embedded
        .scope
        .lock()
        .map_err(|_| "The tab account is unavailable.")?
        .is_none()
    {
        return Ok(());
    }
    reconcile_scope(app, &app.state::<SessionManager>(), &embedded).await?;
    if embedded
        .scope
        .lock()
        .map_err(|_| "The tab account is unavailable.")?
        .is_some()
    {
        // Read the latest native state after host commands have completed.
        sync_native_tabs(app, &embedded).await?;
    }
    Ok(())
}

#[cfg(target_os = "android")]
async fn report_native_tab_failure(app: &AppHandle, error: String) {
    eprintln!("Could not synchronize native website tabs: {error}");
    match app.state::<EmbeddedViewState>().warning.lock() {
        Ok(mut warning) => *warning = Some(error.clone()),
        Err(_) => eprintln!("The native website tab warning state is unavailable."),
    }
    if let Err(error) = tauri_plugin_embedded_cookie_clear::set_tab_warning(app, Some(&error)).await
    {
        eprintln!("Could not display the native website tab warning: {error}");
    }
}

#[cfg(target_os = "android")]
async fn sync_native_tabs(app: &AppHandle, embedded: &EmbeddedViewState) -> Result<bool, String> {
    let native = tauri_plugin_embedded_cookie_clear::tabs(app).await?;
    reconcile_native_record(
        &app.state::<SessionManager>(),
        &crate::saved_origin(app)?,
        embedded,
        &SavedTabs {
            ids: native.tabs.iter().map(|tab| tab.id.clone()).collect(),
            selected_id: native.selected_id.clone(),
        },
        native.close_all_revision,
    )
    .await?;
    let session = app.state::<SessionManager>();
    set_native_tab_access(app, embedded, session.private_mode()).await?;
    let viewer_visible = if !session.private_mode()
        && native.selected_id.as_ref().is_some_and(|id| {
            private_tab_ids(embedded).is_ok_and(|private| private.contains(id))
        }) {
        // @spec CLIENT-139: a private tab selected natively outside private mode is hidden.
        enforce_tab_privacy(app, &session, embedded, &crate::saved_origin(app)?).await?;
        show_catalog_unlocked(app).await?;
        false
    } else {
        native.viewer_visible
    };
    let warning = embedded
        .warning
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .clone();
    tauri_plugin_embedded_cookie_clear::set_tab_warning(app, warning.as_deref()).await?;
    Ok(viewer_visible)
}

#[cfg(any(target_os = "android", test))]
async fn reconcile_native_record(
    session: &SessionManager,
    origin: &DigitalFortressOrigin,
    embedded: &EmbeddedViewState,
    native: &SavedTabs,
    close_all_revision: u64,
) -> Result<(), String> {
    let previous_revision = embedded
        .native_close_all_revision
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .replace(close_all_revision);
    if previous_revision.is_some_and(|revision| revision != close_all_revision) {
        *embedded
            .pending_restore
            .lock()
            .map_err(|_| "Open tabs are unavailable.")? = None;
        *embedded
            .restored
            .lock()
            .map_err(|_| "Open tabs are unavailable.")? = embedded
            .scope
            .lock()
            .map_err(|_| "The tab account is unavailable.")?
            .clone();
        embedded
            .closed_before_restore
            .lock()
            .map_err(|_| "Open tabs are unavailable.")?
            .clear();
    } else {
        let closed: Vec<String> = embedded
            .tabs
            .lock()
            .map_err(|_| "Open tabs are unavailable.")?
            .iter()
            .filter(|tab| !native.ids.contains(&tab.id))
            .map(|tab| tab.id.clone())
            .collect();
        embedded
            .closed_before_restore
            .lock()
            .map_err(|_| "Open tabs are unavailable.")?
            .extend(closed.iter().cloned());
        if let Some(pending) = embedded
            .pending_restore
            .lock()
            .map_err(|_| "Open tabs are unavailable.")?
            .as_mut()
        {
            for id in closed {
                pending.close(&id);
            }
        }
    }
    embedded
        .tabs
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .retain(|tab| native.ids.contains(&tab.id));
    let selection_changed = embedded
        .selected
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .as_ref()
        != native.selected_id.as_ref();
    if selection_changed {
        record_tab_selection(embedded, native.selected_id.as_deref())?;
    }
    *embedded
        .selected
        .lock()
        .map_err(|_| "Open tabs are unavailable.")? = native.selected_id.clone();
    let saved = embedded
        .saved
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .clone();
    let live = tab_list(embedded)?;
    let closed_all = previous_revision.is_some_and(|revision| revision != close_all_revision);
    if closed_all || ((saved.is_some() || !live.ids.is_empty()) && saved.as_ref() != Some(&live)) {
        if let Err(error) = persist_tab_record(session, origin, embedded).await {
            *embedded
                .warning
                .lock()
                .map_err(|_| "Open tabs are unavailable.")? = Some(error);
        }
    }
    Ok(())
}

fn restoration_plan(embedded: &EmbeddedViewState, list: &SavedTabs) -> Result<SavedTabs, String> {
    let closed = embedded
        .closed_before_restore
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .clone();
    let live = tab_list(embedded)?;
    if embedded
        .pending_restore
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .is_some()
    {
        Ok(merge_pending_tabs(list, &live, &closed))
    } else {
        Ok(list.merge_live(&live, &closed))
    }
}

fn order_restored_tabs(embedded: &EmbeddedViewState, list: &SavedTabs) -> Result<(), String> {
    embedded
        .tabs
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .sort_by_key(|tab| {
            list.ids
                .iter()
                .position(|id| id == &tab.id)
                .unwrap_or(list.ids.len())
        });
    Ok(())
}

async fn restore_list(
    app: &AppHandle,
    session: &SessionManager,
    embedded: &EmbeddedViewState,
    scope: &str,
    list: &SavedTabs,
) -> Result<(), String> {
    let origin = crate::saved_origin(app)?;
    let result = restore_list_in_scope(app, session, embedded, scope, list).await;
    if session.tab_scope(&origin).await.as_deref() != Some(scope) {
        reconcile_scope(app, session, embedded).await?;
        let error = "The account or instance changed while restoring website tabs.".to_owned();
        *embedded
            .warning
            .lock()
            .map_err(|_| "Open tabs are unavailable.")? = Some(error.clone());
        return Err(error);
    }
    if let Err(error) = &result {
        *embedded
            .pending_restore
            .lock()
            .map_err(|_| "Open tabs are unavailable.")? = Some(list.clone());
        *embedded
            .warning
            .lock()
            .map_err(|_| "Open tabs are unavailable.")? = Some(error.clone());
    }
    result
}

async fn require_restoration_scope(
    session: &SessionManager,
    origin: &DigitalFortressOrigin,
    scope: &str,
) -> Result<(), String> {
    if session.tab_restoration_scope(origin).await.as_deref() != Some(scope) {
        return Err(
            "Refresh the current catalog and profile before restoring website tabs.".into(),
        );
    }
    Ok(())
}

fn record_restoration_read(
    result: Result<Option<(String, SavedTabs)>, String>,
    embedded: &EmbeddedViewState,
) -> Result<Option<(String, SavedTabs)>, String> {
    if let Err(error) = &result {
        *embedded
            .warning
            .lock()
            .map_err(|_| "Open tabs are unavailable.")? = Some(format!(
            "Saved website tabs could not be read: {error}. Retry saving after fixing storage, or use Close all to discard the saved list."
        ));
    }
    result
}

async fn restore_list_in_scope(
    app: &AppHandle,
    session: &SessionManager,
    embedded: &EmbeddedViewState,
    scope: &str,
    list: &SavedTabs,
) -> Result<(), String> {
    let origin = crate::saved_origin(app)?;
    require_restoration_scope(session, &origin, scope).await?;
    let list = restoration_plan(embedded, list)?;
    for id in &list.ids {
        require_restoration_scope(session, &origin, scope).await?;
        if session
            .restoration_site(&origin, scope, id)
            .await?
            .is_some()
            && let Err(error) = open_tab_unlocked(app, session, embedded, id, Some(scope)).await
        {
            order_restored_tabs(embedded, &list)?;
            #[cfg(target_os = "android")]
            tauri_plugin_embedded_cookie_clear::reorder_tabs(app, &list.ids).await?;
            *embedded
                .pending_restore
                .lock()
                .map_err(|_| "Open tabs are unavailable.")? = Some(list.clone());
            *embedded
                .warning
                .lock()
                .map_err(|_| "Open tabs are unavailable.")? =
                Some(format!("Could not restore open tabs: {error}"));
            *embedded
                .saved
                .lock()
                .map_err(|_| "Open tabs are unavailable.")? = Some(tab_list(embedded)?);
            return Ok(());
        }
        order_restored_tabs(embedded, &list)?;
        #[cfg(target_os = "android")]
        tauri_plugin_embedded_cookie_clear::reorder_tabs(app, &list.ids).await?;
    }
    if let Some(id) = list.selected_id.as_deref()
        && tab_list(embedded)?.ids.iter().any(|open| open == id)
    {
        require_restoration_scope(session, &origin, scope).await?;
        select_tab_unlocked(app, embedded, id).await?;
    }
    *embedded
        .pending_restore
        .lock()
        .map_err(|_| "Open tabs are unavailable.")? = None;
    Ok(())
}

#[tauri::command]
// @spec CLIENT-131 CLIENT-133
pub async fn restore_embedded_tabs(
    caller: tauri::Webview,
    app: AppHandle,
    embedded: State<'_, EmbeddedViewState>,
) -> Result<(), String> {
    require_trusted(&caller)?;
    let _lifecycle = embedded.lifecycle.lock().await;
    let session = app.state::<SessionManager>();
    reconcile_scope(&app, &session, &embedded).await?;
    let scope = embedded
        .restored
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .clone()
        .ok_or("There is no validated restoration scope.")?;
    require_restoration_scope(&session, &crate::saved_origin(&app)?, &scope).await?;
    let list = embedded
        .pending_restore
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .clone()
        .ok_or("There are no tabs waiting for restoration.")?;
    restore_list(&app, &session, &embedded, &scope, &list).await?;
    let pending = embedded
        .pending_restore
        .lock()
        .map_err(|_| "Open tabs are unavailable.")?
        .is_some();
    if !pending {
        persist_tabs(&app, &embedded).await?;
    }
    Ok(())
}

#[tauri::command]
// @spec CLIENT-126 CLIENT-133
pub async fn select_embedded_tab(
    caller: tauri::Webview,
    app: AppHandle,
    embedded: State<'_, EmbeddedViewState>,
    site_id: String,
) -> Result<(), String> {
    require_trusted(&caller)?;
    let _lifecycle = embedded.lifecycle.lock().await;
    reconcile_scope(&app, &app.state::<SessionManager>(), &embedded).await?;
    select_tab_unlocked(&app, &embedded, &site_id).await?;
    record_tab_selection(&embedded, Some(&site_id))?;
    persist_tabs(&app, &embedded).await
}

#[tauri::command]
// @spec CLIENT-128 CLIENT-133
pub async fn close_embedded_tab(
    caller: tauri::Webview,
    app: AppHandle,
    embedded: State<'_, EmbeddedViewState>,
    site_id: String,
) -> Result<(), String> {
    require_trusted(&caller)?;
    let _lifecycle = embedded.lifecycle.lock().await;
    reconcile_scope(&app, &app.state::<SessionManager>(), &embedded).await?;
    close_tab_unlocked(&app, &embedded, &site_id).await?;
    persist_tabs(&app, &embedded).await
}

/// Changes the in-memory private-mode flag under the tab lifecycle lock. Exiting hides the
/// viewer and closes every tab; a failed close keeps a warning so Close all can be retried.
// @spec CLIENT-137 CLIENT-139 CLIENT-140 CLIENT-148 CLIENT-149
#[tauri::command]
pub async fn set_private_mode(
    caller: tauri::Webview,
    app: AppHandle,
    embedded: State<'_, EmbeddedViewState>,
    session: State<'_, SessionManager>,
    enabled: bool,
) -> Result<PrivateModeChange, String> {
    require_trusted(&caller)?;
    let _lifecycle = embedded.lifecycle.lock().await;
    #[cfg(target_os = "android")]
    sync_native_tabs(&app, &embedded).await?;
    reconcile_scope(&app, &session, &embedded).await?;
    #[cfg(target_os = "android")]
    {
        if enabled {
            tauri_plugin_embedded_cookie_clear::protect_private_preview(&app).await?;
        }
        set_native_tab_access(&app, &embedded, enabled).await?;
    }
    let revision = session.set_private_mode(enabled);
    #[cfg(target_os = "android")]
    embedded.private_preview_revision.store(revision, Ordering::SeqCst);
    if !enabled {
        let closed = async {
            show_catalog_unlocked(&app).await?;
            close_all_unlocked(&app, &embedded).await
        }
        .await;
        let _ = persist_tabs(&app, &embedded).await; // The tab snapshot carries any storage failure.
        if let Err(error) = closed {
            *embedded
                .warning
                .lock()
                .map_err(|_| "Open tabs are unavailable.")? =
                Some(format!("Some tabs could not be closed. {error}"));
            embedded.close_pending.store(true, Ordering::SeqCst);
            let _ = show_catalog_unlocked(&app).await;
        }
    }
    Ok(PrivateModeChange {
        revision,
        private_mode: session.private_mode(),
    })
}

/// Called only after the trusted frontend has rendered its normal-mode reset.
// @spec CLIENT-149
#[tauri::command]
pub async fn finish_private_preview(
    caller: tauri::Webview,
    app: AppHandle,
    embedded: State<'_, EmbeddedViewState>,
    session: State<'_, SessionManager>,
    revision: u64,
) -> Result<(), String> {
    require_trusted(&caller)?;
    #[cfg(target_os = "android")]
    {
        let _lifecycle = embedded.lifecycle.lock().await;
        if session.private_mode()
            || revision < embedded.private_preview_revision.load(Ordering::SeqCst)
        {
            return Err("The Android preview completion is older than the private-mode state.".into());
        }
        if embedded.close_pending.load(Ordering::SeqCst) {
            return Err("Close all website tabs before releasing Android preview protection.".into());
        }
        tauri_plugin_embedded_cookie_clear::finish_private_preview(&app).await
    }
    #[cfg(not(target_os = "android"))]
    {
        let _ = (app, embedded, session, revision);
        Ok(())
    }
}

// @spec CLIENT-129
#[tauri::command]
pub async fn close_all_embedded_tabs(
    caller: tauri::Webview,
    app: AppHandle,
    embedded: State<'_, EmbeddedViewState>,
) -> Result<(), String> {
    require_trusted(&caller)?;
    let _lifecycle = embedded.lifecycle.lock().await;
    reconcile_scope(&app, &app.state::<SessionManager>(), &embedded).await?;
    close_all_unlocked(&app, &embedded).await?;
    show_catalog_unlocked(&app).await?;
    persist_tabs(&app, &embedded).await
}

// @spec CLIENT-127
#[tauri::command]
pub async fn embedded_site_catalog(
    caller: tauri::Webview,
    app: AppHandle,
    embedded: State<'_, EmbeddedViewState>,
) -> Result<(), String> {
    require_frame(&caller)?;
    let _lifecycle = embedded.lifecycle.lock().await;
    show_catalog_unlocked(&app).await
}

#[tauri::command]
pub async fn save_embedded_tabs(
    caller: tauri::Webview,
    app: AppHandle,
    embedded: State<'_, EmbeddedViewState>,
) -> Result<(), String> {
    require_trusted(&caller)?;
    let _lifecycle = embedded.lifecycle.lock().await;
    persist_tabs(&app, &embedded).await
}

/// Clears the separate browser session before removing Digital Fortress credentials.
/// @spec CLIENT-021 CLIENT-053 CLIENT-132
pub async fn sign_out(
    app: &AppHandle,
    session: &SessionManager,
    embedded: &EmbeddedViewState,
) -> Result<SessionView, String> {
    let _lifecycle = embedded.lifecycle.lock().await;
    clear_session_unlocked(app, embedded).await?;
    session.clear_saved_tabs().await?;
    session.sign_out().await.map_err(|error| error.to_string())
}

async fn clear_session_unlocked(
    app: &AppHandle,
    embedded: &EmbeddedViewState,
) -> Result<(), String> {
    close_all_unlocked(app, embedded).await?;
    #[cfg(target_os = "android")]
    tauri_plugin_embedded_cookie_clear::clear_all_cookies(app).await?;

    #[cfg(not(target_os = "android"))]
    {
        if let Some(window) = app.get_webview_window(WINDOW_LABEL) {
            window
                .destroy()
                .map_err(|error| format!("Could not close the embedded site: {error}"))?;
        }
        *embedded
            .navigation
            .lock()
            .map_err(|_| "The embedded navigation policy is unavailable.")? =
            Some(NavigationPolicy::cleanup());
        let blank = Url::parse("about:blank").expect("the about:blank URL is valid");
        let window = build_window(app, blank, embedded.navigation.clone(), false)?;
        window
            .clear_all_browsing_data()
            .map_err(|error| format!("Could not clear embedded webview data: {error}"))?;
        window
            .destroy()
            .map_err(|error| format!("Could not close the embedded site: {error}"))?;
    }

    #[cfg(not(target_os = "android"))]
    {
        *embedded
            .navigation
            .lock()
            .map_err(|_| "The embedded navigation policy is unavailable.")? = None;
    }
    Ok(())
}
