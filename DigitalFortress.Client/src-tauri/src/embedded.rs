use std::net::IpAddr;
use std::sync::{Arc, Mutex};

use digital_fortress_session::{ExternalKind, SessionManager, SessionView, validate_external};
use tauri::{
    AppHandle, Emitter, Manager, State, WebviewUrl,
    webview::{NewWindowResponse, WebviewWindow, WebviewWindowBuilder},
};
use tauri_plugin_opener::OpenerExt;
use url::{Host, Url};

const WINDOW_LABEL: &str = "embedded-site";
const FRAME_LABEL: &str = "embedded-frame";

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
    site_name: Arc<Mutex<Option<String>>>,
    lifecycle: Arc<tokio::sync::Mutex<()>>,
}

#[cfg(not(target_os = "android"))]
fn build_frame(
    app: &AppHandle,
    site: &digital_fortress_session::EmbeddedSite,
    navigation: Arc<Mutex<Option<NavigationPolicy>>>,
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
    let builder = tauri::webview::WebviewBuilder::new(
        WINDOW_LABEL,
        WebviewUrl::External(site.site_url.clone()),
    )
    .on_navigation(move |url| navigation_allowed(&navigation_app, &navigation, url))
    .on_new_window(move |url, _| {
        open_external(&new_window_app, &url);
        NewWindowResponse::Deny
    });
    #[cfg(any(target_os = "linux", target_os = "windows"))]
    let builder = builder.data_directory(profile_directory(app)?);
    frame
        .as_ref()
        .window()
        .add_child(
            builder,
            tauri::LogicalPosition::new(0.0, 100.0),
            tauri::LogicalSize::new(1024.0, 668.0),
        )
        .map_err(|error| format!("Could not create the embedded site view: {error}"))?;
    frame
        .show()
        .and_then(|_| frame.set_focus())
        .map_err(|error| format!("Could not show the Digital Fortress frame: {error}"))
}

#[cfg(not(target_os = "android"))]
fn is_frame_url(frontend: &Url, candidate: &Url) -> bool {
    candidate.scheme() == frontend.scheme()
        && candidate.host_str() == frontend.host_str()
        && candidate.port() == frontend.port()
        && candidate.path() == "/embedded-frame.html"
}

#[cfg(target_os = "android")]
async fn attach_android_frame(window: &WebviewWindow, site_name: String) -> Result<(), String> {
    let (send, receive) = tokio::sync::oneshot::channel();
    window
        .with_webview(move |view| {
            view.jni_handle().exec(move |env, activity, webview| {
                use jni::objects::{JClass, JObject, JValue};
                let result = (|| -> jni::errors::Result<()> {
                    let loader = env
                        .call_method(activity, "getClassLoader", "()Ljava/lang/ClassLoader;", &[])?
                        .l()?;
                    let class_name =
                        JObject::from(env.new_string("app.swick.digitalfortress.client.EmbeddedFrame")?);
                    let class = env
                        .call_method(
                            loader,
                            "loadClass",
                            "(Ljava/lang/String;)Ljava/lang/Class;",
                            &[JValue::Object(&class_name)],
                        )?
                        .l()?;
                    let name = JObject::from(env.new_string(site_name)?);
                    env.call_static_method(
                        JClass::from(class),
                        "attach",
                        "(Landroid/app/Activity;Landroid/webkit/WebView;Ljava/lang/String;)V",
                        &[
                            JValue::Object(activity),
                            JValue::Object(webview),
                            JValue::Object(&name),
                        ],
                    )?;
                    Ok(())
                })()
                .map_err(|error| format!("Could not attach the Android Digital Fortress frame: {error}"));
                if result.is_err() {
                    if let Err(error) = env.exception_clear() {
                        eprintln!("Could not clear the Android frame exception: {error}");
                    }
                }
                let _ = send.send(result);
            });
        })
        .map_err(|error| format!("Could not access the embedded Android view: {error}"))?;
    tokio::time::timeout(std::time::Duration::from_secs(10), receive)
        .await
        .map_err(|_| "Timed out attaching the Android Digital Fortress frame.")?
        .map_err(|_| "The Android Digital Fortress frame did not respond.")?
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

fn require_frame<R: tauri::Runtime>(caller: &tauri::Webview<R>) -> Result<(), String> {
    if caller.label() != FRAME_LABEL || caller.window().label() != FRAME_LABEL {
        return Err("Embedded navigation is available only from the Digital Fortress frame.".to_owned());
    }
    Ok(())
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
}

#[derive(serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct FrameInfo {
    site_name: String,
}

/// @spec CLIENT-063
#[tauri::command]
pub async fn embedded_frame_info(
    caller: tauri::Webview,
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
    Ok(FrameInfo { site_name })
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
            return Err("The Digital Fortress frame does not leave room for the embedded site.".to_owned());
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

/// @spec CLIENT-065 CLIENT-066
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

fn report_open_error(app: &AppHandle, message: &'static str) {
    if let Err(emit_error) = app.emit("embedded-site-error", message) {
        eprintln!("{message}; could not notify the Digital Fortress window: {emit_error}");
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

/// @spec CLIENT-050 CLIENT-051 CLIENT-052 CLIENT-063 CLIENT-066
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
    close_active_view(&app)?;
    *embedded
        .site_name
        .lock()
        .map_err(|_| "The embedded site name is unavailable.")? = Some(site.site_name.clone());
    *embedded
        .navigation
        .lock()
        .map_err(|_| "The embedded navigation policy is unavailable.")? = Some(policy);

    #[cfg(not(target_os = "android"))]
    let result = build_frame(&app, &site, embedded.navigation.clone());
    #[cfg(target_os = "android")]
    let result = async {
        let window = build_window(&app, site.site_url, embedded.navigation.clone(), true)?;
        attach_android_frame(&window, site.site_name).await
    }
    .await;
    if let Err(error) = result {
        if let Err(cleanup_error) = close_active_view(&app) {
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
    close_active_view(app)?;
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
    *embedded
        .site_name
        .lock()
        .map_err(|_| "The embedded site name is unavailable.")? = None;
    Ok(())
}
