use url::Url;

use crate::manifest::SiteApp;

const BLOCKED_APP_SCHEMES: [&str; 4] = ["javascript", "data", "file", "vbscript"];

/// @spec CLIENT-043 CLIENT-044 CLIENT-046
pub fn validate_web_url(input: &str) -> Option<Url> {
    let url = Url::parse(input.trim()).ok()?;
    (matches!(url.scheme(), "http" | "https") && url.host().is_some()).then_some(url)
}

fn validate_app_uri(input: &str) -> Option<Url> {
    let url = Url::parse(input.trim()).ok()?;
    (!BLOCKED_APP_SCHEMES.contains(&url.scheme())).then_some(url)
}

pub(crate) fn open_registered_app(
    app: &SiteApp,
    mut open: impl FnMut(&str) -> Result<(), String>,
) -> Result<(), String> {
    let app_uri = validate_app_uri(&app.scheme);
    let store_url = validate_web_url(&app.store_id)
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

#[cfg(test)]
mod tests {
    use super::*;

    // @spec CLIENT-043 CLIENT-044 CLIENT-046
    #[test]
    fn web_accepts_only_http_and_https() {
        assert!(validate_web_url("https://media.example/").is_some());
        assert!(validate_web_url("http://media.example/x").is_some());
        for input in ["javascript:alert(1)", "file:///etc/passwd", "mailto:a@b", "plex://x", "not a url"] {
            assert!(validate_web_url(input).is_none(), "{input}");
        }
    }

    // @spec CLIENT-045
    #[test]
    fn app_rejects_dangerous_schemes() {
        assert!(validate_app_uri("plex://open").is_some());
        assert!(validate_app_uri("https://app.example/").is_some());
        for input in ["javascript:alert(1)", "JavaScript:alert(1)", "data:text/html,x", "file:///x", "vbscript:x", "nope"] {
            assert!(validate_app_uri(input).is_none(), "{input}");
        }
    }

    fn player(scheme: &str, store_id: &str) -> SiteApp {
        SiteApp {
            name: "Player".into(),
            scheme: scheme.into(),
            store: "google".into(),
            store_id: store_id.into(),
        }
    }

    // @spec CLIENT-090
    #[test]
    fn registered_app_opens_its_uri_and_falls_back_to_https_installation() {
        let app = player("player://open", "https://store.example/player");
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
        assert_eq!(opened, ["player://open", "https://store.example/player"]);
    }

    // @spec CLIENT-090
    #[test]
    fn registered_app_does_not_open_the_installation_destination_after_success() {
        let app = player("player://open", "https://store.example/player");
        let mut opened = Vec::new();
        open_registered_app(&app, |url| {
            opened.push(url.to_owned());
            Ok(())
        }).unwrap();
        assert_eq!(opened, ["player://open"]);
    }

    // @spec CLIENT-090
    #[test]
    fn registered_app_reports_when_the_handler_and_installation_destination_fail() {
        let app = player("player://open", "https://store.example/player");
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
        let app = player("javascript:alert(1)", "https://store.example/player");
        let mut opened = Vec::new();
        open_registered_app(&app, |url| {
            opened.push(url.to_owned());
            Ok(())
        }).unwrap();
        assert_eq!(opened, ["https://store.example/player"]);
    }

    // @spec CLIENT-090
    #[test]
    fn registered_app_rejects_missing_or_non_https_destinations() {
        let app = player("javascript:alert(1)", "https://user@store.example/player");
        let mut opened = false;
        let error = open_registered_app(&app, |_| {
            opened = true;
            Ok(())
        }).unwrap_err();
        assert!(error.contains("no valid launch or installation destination"));
        assert!(!opened);
    }
}
