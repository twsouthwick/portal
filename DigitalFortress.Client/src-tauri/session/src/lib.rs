//! Native sign-in, authenticated manifest refresh, and encrypted manifest
//! cache for the Digital Fortress client (issue #12). Tauri-free so it can be
//! tested without a WebView.

pub mod cache;
pub mod credentials;
mod external;
mod home_network;
pub mod live;
pub mod loopback;
pub mod manifest;
pub mod metadata;
pub mod oidc;
pub mod profile;
pub mod session;
#[cfg(test)]
mod test_server;

pub use external::{ExternalKind, validate_external};
pub use home_network::{home_network_status, matches_home_network};
pub use credentials::{
    Account, CredentialError, CredentialStore, KeyringCredentialStore, MemoryCredentialStore, StoredSession,
};
pub use live::{
    LiveConnection, LiveOptions, LiveUpdate, ProfileLiveUpdate, live_client, run_live_updates, run_profile_updates,
};
pub use loopback::CallbackListener;
pub use manifest::{Manifest, Site, SiteApp};
pub use oidc::{ANDROID_REDIRECT_URI, DESKTOP_REDIRECT_URI, SIGN_IN_TIMEOUT, SignInError};
pub use profile::ProfileView;
pub use session::{EmbeddedSite, SessionManager, SessionStatus, SessionView};

/// HTTP client for Digital Fortress and identity-provider requests: no redirects and a
/// bounded timeout.
pub fn http_client() -> reqwest::Result<reqwest::Client> {
    digital_fortress_onboarding::probe_client(digital_fortress_onboarding::PROBE_TIMEOUT)
}
