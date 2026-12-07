use std::net::IpAddr;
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
    #[cfg(not(target_os = "android"))]
    load: Arc<Mutex<LoadState>>,
    #[cfg(not(target_os = "android"))]
    title: Arc<Mutex<TitleState>>,
    site_name: Arc<Mutex<Option<String>>>,
    site: Arc<Mutex<Option<digital_fortress_session::EmbeddedSite>>>,
    lifecycle: Arc<tokio::sync::Mutex<()>>,
}

#[cfg(not(target_os = "android"))]
fn build_frame(
    app: &AppHandle,
    site: &digital_fortress_session::EmbeddedSite,
    navigation: Arc<Mutex<Option<NavigationPolicy>>>,
    load: Arc<Mutex<LoadState>>,
    title: Arc<Mutex<TitleState>>,
) -> Result<(), String> {
    let frontend = app
        .get_webview("main")
        .ok_or("The Digital Fortress window is unavailable.")?
        .url()
        .map_err(|error| format!("Could not identify the Digital Fortress frontend: {error}"))?;
    let frame = WebviewWindowBuilder::new(
        app,
        FRAME_LABEL,
        WebviewUrl::App("embedded-frame.html".into()),
    )
    .title(format!("{} - Digital Fortress", site.site_name))
    .inner_size(1024.0, 768.0)
    .min_inner_size(320.0, 240.0)
    .visible(false)
    .on_navigation(move |url| is_frame_url(&frontend, url))
    .on_new_window(|_, _| NewWindowResponse::Deny)
    .build()
    .map_err(|error| format!("Could not create the Digital Fortress frame: {error}"))?;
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
        WINDOW_LABEL,
        WebviewUrl::External(site.site_url.clone()),
    )
    .on_navigation(move |url| navigation_allowed(&navigation_app, &navigation, url))
    // @spec CLIENT-087 CLIENT-088 CLIENT-095 CLIENT-096
    .on_page_load(move |view, payload| {
        if view.label() != WINDOW_LABEL {
            return;
        }
        let finished = payload.event() == PageLoadEvent::Finished;
        if let Ok(mut state) = load.lock() {
            if state.record(finished) {
                let _ = view.show();
            }
            let _ = load_app.emit_to(FRAME_LABEL, "embedded-loading", *state);
        }
        if let Ok(mut state) = load_title.lock() {
            if finished {
                state.load_finished();
            } else {
                state.load_started();
            }
        }
        emit_title(&load_app, &load_navigation, &load_title, payload.url());
    })
    // @spec CLIENT-087 CLIENT-088
    .on_document_title_changed(move |view, raw| {
        if view.label() != WINDOW_LABEL {
            return;
        }
        if let Ok(mut state) = title.lock() {
            state.changed(raw);
        }
        if let Ok(url) = view.url() {
            emit_title(&title_app, &title_navigation, &title, &url);
        }
    })
    .on_new_window(move |url, _| {
        open_external(&new_window_app, &url);
        NewWindowResponse::Deny
    });
    #[cfg(any(target_os = "linux", target_os = "windows"))]
    let builder = builder.data_directory(profile_directory(app)?);
    let site_view = frame
        .as_ref()
        .window()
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
                        if state.record(finished) {
                            let _ = view.show();
                        }
                        let _ = app.emit_to(FRAME_LABEL, "embedded-loading", *state);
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
                            emit_title(&title_app, &navigation, &title, &url);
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
    if load_state.lock().is_ok_and(|state| state.loaded) {
        site_view
            .show()
            .map_err(|error| format!("Could not reveal the embedded site view: {error}"))?;
    }
    frame
        .show()
        .and_then(|_| frame.set_focus())
        .map_err(|error| format!("Could not show the Digital Fortress frame: {error}"))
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
fn emit_title(
    app: &AppHandle,
    navigation: &Mutex<Option<NavigationPolicy>>,
    title: &Mutex<TitleState>,
    url: &Url,
) {
    let shown = current_title(navigation, title, url);
    let _ = app.emit_to(FRAME_LABEL, "embedded-title", shown);
}

#[cfg(not(target_os = "android"))]
fn is_frame_url(frontend: &Url, candidate: &Url) -> bool {
    candidate.scheme() == frontend.scheme()
        && candidate.host_str() == frontend.host_str()
        && candidate.port() == frontend.port()
        && candidate.path() == "/embedded-frame.html"
}

async fn close_active_site(app: &AppHandle) -> Result<(), String> {
    #[cfg(target_os = "android")]
    {
        tauri_plugin_embedded_cookie_clear::close_site(app).await
    }
    #[cfg(not(target_os = "android"))]
    {
        close_active_view(app).map(|_| ())
    }
}

fn close_active_view<R: tauri::Runtime>(app: &AppHandle<R>) -> Result<bool, String> {
    #[cfg(not(target_os = "android"))]
    let label = FRAME_LABEL;
    #[cfg(target_os = "android")]
    let label = WINDOW_LABEL;
    if let Some(view) = app.get_webview(label) {
        view.window()
            .destroy()
            .map_err(|error| format!("Could not close the embedded site: {error}"))?;
        return Ok(true);
    }
    Ok(false)
}

#[cfg(not(target_os = "android"))]
fn close_active_view_for_home<R: tauri::Runtime>(app: &AppHandle<R>) -> Result<(), String> {
    if !close_active_view(app)? {
        return Err("No embedded site is open.".to_owned());
    }
    Ok(())
}

fn require_frame<R: tauri::Runtime>(caller: &tauri::Webview<R>) -> Result<(), String> {
    if caller.label() != FRAME_LABEL || caller.window().label() != FRAME_LABEL {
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

    // @spec CLIENT-063 CLIENT-065
    #[test]
    fn frame_navigation_rejects_remote_content_and_closes_multi_webview_window() {
        let app = mock_builder().build(mock_context(noop_assets())).unwrap();
        let frame = WebviewWindowBuilder::new(
            &app,
            FRAME_LABEL,
            WebviewUrl::App("embedded-frame.html".into()),
        )
        .build()
        .unwrap();
        let remote = frame
            .as_ref()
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
        assert!(require_frame(frame.as_ref()).is_ok());
        assert!(require_frame(&remote).is_err());
        assert!(app.get_webview_window(FRAME_LABEL).is_none());
        assert!(close_active_view(app.handle()).unwrap());
    }

    // @spec CLIENT-122
    #[test]
    fn home_requires_an_active_frame_after_teardown() {
        let app = mock_builder().build(mock_context(noop_assets())).unwrap();
        assert!(close_active_view_for_home(app.handle()).is_err());
        WebviewWindowBuilder::new(
            &app,
            FRAME_LABEL,
            WebviewUrl::App("embedded-frame.html".into()),
        )
        .build()
        .unwrap();
        assert!(close_active_view_for_home(app.handle()).is_ok());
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
    let site_name = embedded
        .site_name
        .lock()
        .map_err(|_| "The embedded site name is unavailable.")?
        .clone()
        .ok_or("No embedded site is open.")?;
    let page_title = current_page_title(&app, &embedded);
    #[cfg(not(target_os = "android"))]
    let load = *embedded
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

fn current_page_title(app: &AppHandle, embedded: &EmbeddedViewState) -> Option<String> {
    #[cfg(not(target_os = "android"))]
    {
        let url = app.get_webview(WINDOW_LABEL)?.url().ok()?;
        current_title(&embedded.navigation, &embedded.title, &url)
    }
    #[cfg(target_os = "android")]
    {
        let _ = (app, embedded);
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
        let site = app
            .get_webview(WINDOW_LABEL)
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

/// @spec CLIENT-065 CLIENT-066 CLIENT-122
#[tauri::command]
pub async fn close_embedded_site(
    caller: tauri::Webview,
    app: AppHandle,
    embedded: State<'_, EmbeddedViewState>,
) -> Result<(), String> {
    require_frame(&caller)?;
    let _lifecycle = embedded.lifecycle.lock().await;
    close_and_restore_digital_fortress(&app)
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
    app.get_webview(WINDOW_LABEL)
        .ok_or("No embedded site is open.")?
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
    let site = embedded
        .site
        .lock()
        .map_err(|_| "The embedded site details are unavailable.")?
        .clone()
        .ok_or("No embedded site is open.")?;

    #[cfg(not(target_os = "android"))]
    {
        close_active_view_for_home(&app)?;
        let navigation = NavigationPolicy::new(site.site_url.as_str(), &site.issuer_origin)?;
        *embedded
            .navigation
            .lock()
            .map_err(|_| "The embedded navigation policy is unavailable.")? = Some(navigation);
        *embedded
            .load
            .lock()
            .map_err(|_| "The embedded load state is unavailable.")? = LoadState::opening();
        *embedded
            .title
            .lock()
            .map_err(|_| "The embedded page title is unavailable.")? = TitleState::default();
        if let Err(error) = build_frame(
            &app,
            &site,
            embedded.navigation.clone(),
            embedded.load.clone(),
            embedded.title.clone(),
        ) {
            let _ = close_and_restore_digital_fortress(&app);
            report_open_error(&app, &error);
            return Err(error);
        }
        Ok(())
    }

    #[cfg(target_os = "android")]
    {
        tauri_plugin_embedded_cookie_clear::home_site(&app, site.site_url.as_str()).await
    }
}

fn close_and_restore_digital_fortress(app: &AppHandle) -> Result<(), String> {
    close_active_view(app)?;
    let digital_fortress = app
        .get_webview_window("main")
        .ok_or("The Digital Fortress window is unavailable.")?;
    digital_fortress
        .show()
        .and_then(|_| digital_fortress.set_focus())
        .map_err(|error| format!("Could not return to Digital Fortress: {error}"))
}

/// @spec CLIENT-064 CLIENT-066
#[tauri::command]
pub async fn embedded_site_back(
    caller: tauri::Webview,
    app: AppHandle,
    embedded: State<'_, EmbeddedViewState>,
) -> Result<(), String> {
    require_frame(&caller)?;
    let _lifecycle = embedded.lifecycle.lock().await;
    let site = app
        .get_webview(WINDOW_LABEL)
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
        close_and_restore_digital_fortress(&app)?;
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

/// @spec CLIENT-050 CLIENT-051 CLIENT-052 CLIENT-063 CLIENT-066 CLIENT-070 CLIENT-105 CLIENT-116
#[tauri::command]
pub async fn open_site_in_app(
    app: AppHandle,
    site_id: String,
    session: State<'_, SessionManager>,
    embedded: State<'_, EmbeddedViewState>,
) -> Result<(), String> {
    let _lifecycle = embedded.lifecycle.lock().await;
    let origin = crate::saved_origin(&app)?;
    let site = session
        .embedded_site(&origin, &site_id)
        .await
        .ok_or("This site is not available for embedded browsing.")?;
    #[cfg(not(target_os = "android"))]
    let policy = NavigationPolicy::new(site.site_url.as_str(), &site.issuer_origin)?;
    #[cfg(target_os = "android")]
    let (_, issuer_origin) = embedded_origins(site.site_url.as_str(), &site.issuer_origin)?;
    close_active_site(&app).await?;
    *embedded
        .site_name
        .lock()
        .map_err(|_| "The embedded site name is unavailable.")? = Some(site.site_name.clone());
    *embedded
        .site
        .lock()
        .map_err(|_| "The embedded site details are unavailable.")? = Some(site.clone());
    #[cfg(not(target_os = "android"))]
    {
        *embedded
            .navigation
            .lock()
            .map_err(|_| "The embedded navigation policy is unavailable.")? = Some(policy);
        *embedded
            .load
            .lock()
            .map_err(|_| "The embedded load state is unavailable.")? = LoadState::opening();
        *embedded
            .title
            .lock()
            .map_err(|_| "The embedded page title is unavailable.")? = TitleState::default();
    }

    #[cfg(not(target_os = "android"))]
    let result = build_frame(
        &app,
        &site,
        embedded.navigation.clone(),
        embedded.load.clone(),
        embedded.title.clone(),
    );
    #[cfg(target_os = "android")]
    let result = tauri_plugin_embedded_cookie_clear::open_site(
        &app,
        site.site_url.as_str(),
        &issuer_origin,
        &site.site_name,
    )
    .await;
    if let Err(error) = result {
        if let Err(cleanup_error) = close_active_site(&app).await {
            return Err(format!("{error} {cleanup_error}"));
        }
        return Err(error);
    }
    Ok(())
}

/// Clears the separate browser session before removing Digital Fortress credentials.
/// @spec CLIENT-021 CLIENT-053
pub async fn sign_out(
    app: &AppHandle,
    session: &SessionManager,
    embedded: &EmbeddedViewState,
) -> Result<SessionView, String> {
    let _lifecycle = embedded.lifecycle.lock().await;
    clear_session_unlocked(app, embedded).await?;
    session.sign_out().await.map_err(|error| error.to_string())
}

async fn clear_session_unlocked(
    app: &AppHandle,
    embedded: &EmbeddedViewState,
) -> Result<(), String> {
    close_active_site(app).await?;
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
    *embedded
        .site_name
        .lock()
        .map_err(|_| "The embedded site name is unavailable.")? = None;
    Ok(())
}
