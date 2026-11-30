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
pub fn init<R: Runtime>() -> TauriPlugin<R> {
    Builder::new("embedded-cookie-clear")
        .setup(|app, api| {
            let handle = api
                .register_android_plugin("app.swick.digitalfortress.client", "EmbeddedCookieClearPlugin")?;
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
