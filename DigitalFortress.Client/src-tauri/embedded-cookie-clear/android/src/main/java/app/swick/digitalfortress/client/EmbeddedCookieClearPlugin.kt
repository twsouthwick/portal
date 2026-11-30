package app.swick.digitalfortress.client

import android.app.Activity
import android.webkit.CookieManager
import app.tauri.annotation.Command
import app.tauri.annotation.TauriPlugin
import app.tauri.plugin.Invoke
import app.tauri.plugin.Plugin

@TauriPlugin
class EmbeddedCookieClearPlugin(private val activity: Activity) : Plugin(activity) {
    // @spec CLIENT-053
    @Command
    fun clearCookies(invoke: Invoke) {
        activity.runOnUiThread {
            try {
                val manager = CookieManager.getInstance()
                manager.removeAllCookies {
                    try {
                        manager.flush()
                        invoke.resolve()
                    } catch (error: Exception) {
                        invoke.reject(error.message ?: "Could not flush Android WebView cookies.")
                    }
                }
            } catch (error: Exception) {
                invoke.reject(error.message ?: "Could not clear Android WebView cookies.")
            }
        }
    }
}
