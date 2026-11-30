use std::net::IpAddr;
use std::sync::{Arc, Mutex};

use portal_session::{ExternalKind, SessionManager, SessionView, validate_external};
use tauri::{
    AppHandle, Emitter, Manager, State, WebviewUrl,
    webview::{NewWindowResponse, WebviewWindow, WebviewWindowBuilder},
};
use tauri_plugin_opener::OpenerExt;
use url::{Host, Url};

const WINDOW_LABEL: &str = "embedded-site";

#[derive(Clone, Debug)]
pub struct NavigationPolicy {
    site_origin: String,
    issuer_origin: String,
    allow_about_blank: bool,
}

impl NavigationPolicy {
    pub fn new(site_url: &str, issuer_url: &str) -> Result<Self, String> {
        let site = Url::parse(site_url).map_err(|_| "The embedded site URL is invalid.")?;
        if site.scheme() != "https" {
            return Err("The embedded site must use HTTPS.".to_owned());
        }
        Ok(Self {
            site_origin: web_origin(site_url)?,
            issuer_origin: web_origin(issuer_url)?,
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

#[derive(Clone, Default)]
pub struct EmbeddedViewState {
    navigation: Arc<Mutex<Option<NavigationPolicy>>>,
    lifecycle: Arc<tokio::sync::Mutex<()>>,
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

fn report_open_error(app: &AppHandle, message: &'static str) {
    if let Err(emit_error) = app.emit("embedded-site-error", message) {
        eprintln!("{message}; could not notify the Portal window: {emit_error}");
    }
}

fn open_external(app: &AppHandle, url: &Url) {
    let Some(url) = validate_external(url.as_str(), ExternalKind::Web) else {
        return;
    };
    if app.opener().open_url(url.as_str(), None::<&str>).is_err() {
        report_open_error(app, "Could not open the link in the system browser.");
    }
}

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

fn build_window(
    app: &AppHandle,
    url: Url,
    navigation: Arc<Mutex<Option<NavigationPolicy>>>,
    visible: bool,
) -> Result<WebviewWindow, String> {
    let navigation_app = app.clone();
    let new_window_app = app.clone();
    let builder = WebviewWindowBuilder::new(app, WINDOW_LABEL, WebviewUrl::External(url))
        .title("Portal site")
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

/// @spec CLIENT-050 CLIENT-051 CLIENT-052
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
    let policy = NavigationPolicy::new(site.site_url.as_str(), &site.issuer_origin)?;
    *embedded
        .navigation
        .lock()
        .map_err(|_| "The embedded navigation policy is unavailable.")? = Some(policy);

    if let Some(window) = app.get_webview_window(WINDOW_LABEL) {
        window
            .navigate(site.site_url)
            .map_err(|error| format!("Could not navigate to the embedded site: {error}"))?;
        window
            .show()
            .map_err(|error| format!("Could not show the embedded site: {error}"))?;
        window
            .set_focus()
            .map_err(|error| format!("Could not focus the embedded site: {error}"))?;
    } else {
        build_window(&app, site.site_url, embedded.navigation.clone(), true)?;
    }
    Ok(())
}

/// Clears the separate browser session before removing Portal credentials.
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
    #[cfg(target_os = "android")]
    if let Some(window) = app.get_webview_window(WINDOW_LABEL) {
        window
            .destroy()
            .map_err(|error| format!("Could not close the embedded site: {error}"))?;
    }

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

    *embedded
        .navigation
        .lock()
        .map_err(|_| "The embedded navigation policy is unavailable.")? = None;
    Ok(())
}
