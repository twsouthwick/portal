#[cfg(target_os = "android")]
use std::time::Duration;

#[cfg(target_os = "android")]
use tauri::{
    AppHandle, Manager, Runtime,
    plugin::{Builder, PluginHandle, TauriPlugin},
};

#[cfg(target_os = "android")]
struct CookieClearer<R: Runtime> {
    handle: PluginHandle<R>,
}

#[cfg(target_os = "android")]
#[derive(serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct OpenSiteArgs<'a> {
    site_url: &'a str,
    issuer_origin: &'a str,
    site_name: &'a str,
}

#[cfg(target_os = "android")]
#[derive(serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct HomeSiteArgs<'a> {
    site_url: &'a str,
}

#[cfg(target_os = "android")]
/// @spec CLIENT-051 CLIENT-066 CLIENT-070
pub async fn open_site<R: Runtime>(
    app: &AppHandle<R>,
    site_url: &str,
    issuer_origin: &str,
    site_name: &str,
) -> Result<(), String> {
    let plugin = app.state::<CookieClearer<R>>();
    tokio::time::timeout(
        Duration::from_secs(10),
        plugin.handle.run_mobile_plugin_async::<()>(
            "openSite",
            OpenSiteArgs {
                site_url,
                issuer_origin,
                site_name,
            },
        ),
    )
    .await
    .map_err(|_| "Timed out opening the embedded site.".to_owned())?
    .map_err(|error| format!("Could not open the embedded site: {error}"))
}

#[cfg(target_os = "android")]
/// @spec CLIENT-053 CLIENT-065 CLIENT-070
pub async fn close_site<R: Runtime>(app: &AppHandle<R>) -> Result<(), String> {
    let plugin = app.state::<CookieClearer<R>>();
    tokio::time::timeout(
        Duration::from_secs(10),
        plugin.handle.run_mobile_plugin_async::<()>("closeSite", ()),
    )
    .await
    .map_err(|_| "Timed out closing the embedded site.".to_owned())?
    .map_err(|error| format!("Could not close the embedded site: {error}"))
}

#[cfg(target_os = "android")]
/// @spec CLIENT-122
pub async fn home_site<R: Runtime>(app: &AppHandle<R>, site_url: &str) -> Result<(), String> {
    let plugin = app.state::<CookieClearer<R>>();
    tokio::time::timeout(
        Duration::from_secs(10),
        plugin.handle.run_mobile_plugin_async::<()>("homeSite", HomeSiteArgs { site_url }),
    )
    .await
    .map_err(|_| "Timed out returning to the embedded site's home page.".to_owned())?
    .map_err(|error| format!("Could not return to the embedded site's home page: {error}"))
}

#[cfg(target_os = "android")]
pub fn init<R: Runtime>() -> TauriPlugin<R> {
    Builder::new("embedded-cookie-clear")
        .setup(|app, api| {
            let handle = api.register_android_plugin(
                "app.swick.digitalfortress.client",
                "EmbeddedCookieClearPlugin",
            )?;
            app.manage(CookieClearer { handle });
            Ok(())
        })
        .build()
}

#[cfg(target_os = "android")]
/// @spec CLIENT-053
pub async fn clear_all_cookies<R: Runtime>(app: &AppHandle<R>) -> Result<(), String> {
    let clearer = app.state::<CookieClearer<R>>();
    tokio::time::timeout(
        Duration::from_secs(10),
        clearer
            .handle
            .run_mobile_plugin_async::<()>("clearCookies", ()),
    )
    .await
    .map_err(|_| "Timed out clearing embedded webview cookies.".to_owned())?
    .map_err(|error| format!("Could not clear embedded webview cookies: {error}"))
}
