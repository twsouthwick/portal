use reqwest::header::{ACCEPT, AUTHORIZATION, CONTENT_TYPE, ETAG, IF_MATCH};
use reqwest::{Client, StatusCode};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use url::Url;

use digital_fortress_onboarding::DigitalFortressOrigin;

const PROFILE_PATH: &str = "/api/profile";
const MIGRATION_PATH: &str = "/api/profile/migrations/hide-offline-apps";
const MAX_PROFILE_BYTES: usize = 256 * 1024;
const MAX_RESPONSE_BYTES: usize = MAX_PROFILE_BYTES + 4096;

/// The complete server representation is retained so newer fields are not lost.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(transparent)]
pub struct Profile(Value);

impl Profile {
    /// @spec CLIENT-099 CLIENT-111
    pub(crate) fn parse(value: Value) -> Result<Self, ProfileFailure> {
        if serde_json::to_vec(&value).map_err(|_| ProfileFailure::Invalid)?.len() > MAX_PROFILE_BYTES {
            return Err(ProfileFailure::Invalid);
        }
        let root = value.as_object().ok_or(ProfileFailure::Invalid)?;
        if root.get("schemaVersion").and_then(Value::as_u64) != Some(1) {
            return Err(ProfileFailure::Invalid);
        }
        let instance = root.get("instanceId").and_then(Value::as_str).ok_or(ProfileFailure::Invalid)?;
        if instance.trim().is_empty() || instance != instance.trim() || instance.chars().any(char::is_control) {
            return Err(ProfileFailure::Invalid);
        }
        let settings = root.get("settings").and_then(Value::as_object).ok_or(ProfileFailure::Invalid)?;
        if settings.iter().any(|(key, value)| key != "hideOfflineApps" || !value.is_boolean()) {
            return Err(ProfileFailure::Invalid);
        }
        let sites = root.get("sites").and_then(Value::as_object).ok_or(ProfileFailure::Invalid)?;
        if sites.len() > 100 {
            return Err(ProfileFailure::Invalid);
        }
        for (id, site) in sites {
            validate_site(id, site)?;
        }
        Ok(Self(value))
    }

    pub fn instance_id(&self) -> &str {
        self.0["instanceId"].as_str().expect("validated profile instance")
    }

    pub fn hide_offline_apps(&self) -> Option<bool> {
        self.0["settings"]["hideOfflineApps"].as_bool()
    }

    pub fn sites(&self) -> &serde_json::Map<String, Value> {
        self.0["sites"].as_object().expect("validated profile sites")
    }
}

/// @spec CLIENT-113
pub(crate) fn editable_site(mut value: Value) -> Result<Value, ProfileFailure> {
    let fields = value.as_object_mut().ok_or(ProfileFailure::Validation)?;
    for key in ["name", "url", "description", "icon"] {
        if let Some(field) = fields.get_mut(key) {
            let text = field.as_str().ok_or(ProfileFailure::Validation)?.trim().to_owned();
            *field = text.into();
        }
    }
    if let Some(categories) = fields.get_mut("categories") {
        let mut names = Vec::<String>::new();
        for category in categories.as_array().ok_or(ProfileFailure::Validation)? {
            let name = category.as_str().ok_or(ProfileFailure::Validation)?.trim();
            if !names.iter().any(|existing| existing.eq_ignore_ascii_case(name)) {
                names.push(name.to_owned());
            }
        }
        *categories = json!(names);
    }
    validate_site("123e4567-e89b-42d3-a456-426614174000", &value).map_err(|_| ProfileFailure::Validation)?;
    Ok(value)
}

fn validate_site(id: &str, value: &Value) -> Result<(), ProfileFailure> {
    if !valid_uuid(id) {
        return Err(ProfileFailure::Invalid);
    }
    let site = value.as_object().ok_or(ProfileFailure::Invalid)?;
    if site.keys().any(|key| !matches!(key.as_str(), "name" | "url" | "description" | "icon" | "categories")) {
        return Err(ProfileFailure::Invalid);
    }
    let name = site.get("name").and_then(Value::as_str).ok_or(ProfileFailure::Invalid)?;
    if name.trim().is_empty() || name.chars().count() > 120 {
        return Err(ProfileFailure::Invalid);
    }
    let raw_url = site.get("url").and_then(Value::as_str).ok_or(ProfileFailure::Invalid)?;
    let url = Url::parse(raw_url).map_err(|_| ProfileFailure::Invalid)?;
    if raw_url.len() > 2048
        || !(raw_url.get(..7).is_some_and(|part| part.eq_ignore_ascii_case("http://"))
            || raw_url.get(..8).is_some_and(|part| part.eq_ignore_ascii_case("https://")))
        || !matches!(url.scheme(), "http" | "https")
        || url.host().is_none()
        || !url.username().is_empty()
        || url.password().is_some()
    {
        return Err(ProfileFailure::Invalid);
    }
    if let Some(description) = site.get("description")
        && description.as_str().is_none_or(|value| value.len() > 2000)
    {
        return Err(ProfileFailure::Invalid);
    }
    if let Some(icon) = site.get("icon") {
        let icon = icon.as_str().ok_or(ProfileFailure::Invalid)?;
        let name = icon.strip_prefix("bi bi-").ok_or(ProfileFailure::Invalid)?;
        if icon.len() > 64 || name.is_empty() || !name.bytes().all(|c| c.is_ascii_lowercase() || c.is_ascii_digit() || c == b'-') {
            return Err(ProfileFailure::Invalid);
        }
    }
    if let Some(categories) = site.get("categories") {
        let categories = categories.as_array().ok_or(ProfileFailure::Invalid)?;
        if categories.len() > 20 {
            return Err(ProfileFailure::Invalid);
        }
        let mut names = Vec::<&str>::new();
        for category in categories {
            let category = category.as_str().ok_or(ProfileFailure::Invalid)?;
            if category.trim().is_empty() || category.len() > 64
                || names.iter().any(|name| name.eq_ignore_ascii_case(category))
            {
                return Err(ProfileFailure::Invalid);
            }
            // The server checks Unicode ordinal casing; full Unicode folding can reject valid names.
            names.push(category);
        }
    }
    Ok(())
}

pub(crate) fn valid_uuid(id: &str) -> bool {
    let bytes = id.as_bytes();
    bytes.len() == 36
        && bytes.iter().enumerate().all(|(index, byte)| {
            if matches!(index, 8 | 13 | 18 | 23) { *byte == b'-' } else { byte.is_ascii_hexdigit() }
        })
        && matches!(bytes[14], b'1'..=b'8')
        && matches!(bytes[19].to_ascii_lowercase(), b'8' | b'9' | b'a' | b'b')
}

pub(crate) fn strong_etag(value: &str) -> bool {
    let bytes = value.as_bytes();
    bytes.len() >= 2 && bytes[0] == b'"' && bytes[bytes.len() - 1] == b'"'
        && bytes[1..bytes.len() - 1].iter().all(|byte| *byte == 0x21 || (0x23..=0x7e).contains(byte) || *byte >= 0x80)
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum ProfileStatus {
    SignedOut,
    Loading,
    UpToDate,
    Stale,
    SignInRequired,
    Failed,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum ProfileOutcome {
    Saved,
    Conflict,
    Imported,
    Skipped,
    Failed,
}

/// Account profile state sent to the trusted app WebView; credentials never cross this boundary.
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ProfileView {
    pub revision: u64,
    /// Host session generation the view belongs to; pushed views from a replaced session are rejected.
    pub session: Option<u64>,
    pub scope: Option<String>,
    pub status: ProfileStatus,
    pub hide_offline_apps: bool,
    pub is_set: bool,
    pub can_write: bool,
    pub refreshed_at: Option<u64>,
    pub error: Option<String>,
    pub outcome: Option<ProfileOutcome>,
    pub sites: serde_json::Map<String, Value>,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub(crate) struct ProfileSnapshot {
    pub profile: Profile,
    pub etag: String,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum ProfileFailure {
    Unauthorized,
    Authentication,
    Conflict,
    Network,
    Invalid,
    Validation,
    MissingSite,
    Server(u16),
}

impl ProfileFailure {
    pub(crate) fn message(self) -> String {
        match self {
            Self::Unauthorized => "Sign in again to use your account profile.".into(),
            Self::Authentication => "Could not validate sign-in settings. Sign in again to use your account profile.".into(),
            Self::Conflict => "The profile changed in another session.".into(),
            Self::Network => "Could not connect to your account profile.".into(),
            Self::Invalid => "The server returned an invalid or unsupported account profile.".into(),
            Self::Validation => "Check the site name, absolute HTTP(S) URL without credentials, icon and field limits; your changes are not saved.".into(),
            Self::MissingSite => "This personal site no longer exists. Refresh and review your changes.".into(),
            Self::Server(400 | 422) => "The server rejected the profile fields. Check your input, Refresh and explicitly retry; changes are not saved.".into(),
            Self::Server(413) => "The profile exceeds the server's site or field-size limits. Reduce the input, Refresh and explicitly retry; changes are not saved.".into(),
            Self::Server(status) => format!("The account profile request failed (HTTP {status}). Refresh before retrying."),
        }
    }
}

async fn response(
    request: reqwest::RequestBuilder,
    expected: StatusCode,
) -> Result<(Value, String), ProfileFailure> {
    let mut response = request.send().await.map_err(|_| ProfileFailure::Network)?;
    match response.status() {
        status if status == expected => {}
        StatusCode::UNAUTHORIZED => return Err(ProfileFailure::Unauthorized),
        StatusCode::PRECONDITION_FAILED => return Err(ProfileFailure::Conflict),
        status => return Err(ProfileFailure::Server(status.as_u16())),
    }
    let mut tags = response.headers().get_all(ETAG).iter();
    let etag = tags.next().and_then(|value| value.to_str().ok()).filter(|tag| strong_etag(tag))
        .ok_or(ProfileFailure::Invalid)?.to_owned();
    if tags.next().is_some() || response.content_length().is_some_and(|length| length > MAX_RESPONSE_BYTES as u64) {
        return Err(ProfileFailure::Invalid);
    }
    let mut body = Vec::new();
    while let Some(chunk) = response.chunk().await.map_err(|_| ProfileFailure::Network)? {
        if body.len() + chunk.len() > MAX_RESPONSE_BYTES {
            return Err(ProfileFailure::Invalid);
        }
        body.extend_from_slice(&chunk);
    }
    let value: Value = serde_json::from_slice(&body).map_err(|_| ProfileFailure::Invalid)?;
    Ok((value, etag))
}

async fn request(
    request: reqwest::RequestBuilder,
    migration: bool,
) -> Result<(ProfileSnapshot, Option<ProfileOutcome>), ProfileFailure> {
    let (value, etag) = response(request, StatusCode::OK).await?;
    let (value, outcome) = if migration {
        let outcome = match value.get("outcome").and_then(Value::as_str) {
            Some("imported") => ProfileOutcome::Imported,
            Some("skipped") => ProfileOutcome::Skipped,
            _ => return Err(ProfileFailure::Invalid),
        };
        (value.get("profile").cloned().ok_or(ProfileFailure::Invalid)?, Some(outcome))
    } else {
        (value, None)
    };
    Ok((ProfileSnapshot { profile: Profile::parse(value)?, etag }, outcome))
}

/// @spec CLIENT-113 CLIENT-108
pub(crate) async fn save_site(
    client: &Client, origin: &DigitalFortressOrigin, token: &str, previous: &ProfileSnapshot,
    id: Option<&str>, fields: Option<&Value>,
) -> Result<ProfileSnapshot, ProfileFailure> {
    if let Some(id) = id {
        if !valid_uuid(id) { return Err(ProfileFailure::Validation); }
        let fields = fields.cloned().unwrap_or(Value::Null);
        // Explicit nulls clear omitted optional fields when editing a complete form.
        let fields = if let Some(mut fields) = fields.as_object().cloned() {
            for key in ["description", "icon", "categories"] {
                fields.entry(key.to_owned()).or_insert(Value::Null);
            }
            Value::Object(fields)
        } else { fields };
        return request(client.patch(origin.join(PROFILE_PATH))
            .header(ACCEPT, "application/json").header(AUTHORIZATION, format!("Bearer {token}"))
            .header(IF_MATCH, &previous.etag).header(CONTENT_TYPE, "application/merge-patch+json")
            .body(json!({"sites":{id:fields}}).to_string()), false).await
            .map(|(snapshot, _)| snapshot)
            .map_err(|error| if error == ProfileFailure::Server(404) { ProfileFailure::MissingSite } else { error });
    }
    let fields = fields.ok_or(ProfileFailure::Validation)?;
    let (mut created, etag) = response(client.post(origin.join("/api/profile/sites"))
        .header(ACCEPT, "application/json").header(AUTHORIZATION, format!("Bearer {token}"))
        .header(IF_MATCH, &previous.etag).json(fields), StatusCode::CREATED).await?;
    let id = created.as_object_mut().ok_or(ProfileFailure::Invalid)?
        .remove("id").and_then(|id| id.as_str().map(str::to_owned)).ok_or(ProfileFailure::Invalid)?;
    validate_site(&id, &created)?;
    if previous.profile.sites().contains_key(&id) { return Err(ProfileFailure::Invalid); }
    let mut profile = previous.profile.0.clone();
    profile["sites"][&id] = created;
    Ok(ProfileSnapshot { profile: Profile::parse(profile)?, etag })
}

/// @spec CLIENT-099 CLIENT-108
pub(crate) async fn get(client: &Client, origin: &DigitalFortressOrigin, token: &str) -> Result<ProfileSnapshot, ProfileFailure> {
    request(client.get(origin.join(PROFILE_PATH)).header(ACCEPT, "application/json")
        .header(AUTHORIZATION, format!("Bearer {token}")), false).await.map(|(snapshot, _)| snapshot)
}

/// @spec CLIENT-107 CLIENT-108
pub(crate) async fn patch(
    client: &Client, origin: &DigitalFortressOrigin, token: &str, etag: &str, value: bool,
) -> Result<ProfileSnapshot, ProfileFailure> {
    request(client.patch(origin.join(PROFILE_PATH)).header(ACCEPT, "application/json")
        .header(AUTHORIZATION, format!("Bearer {token}")).header(IF_MATCH, etag)
        .header(CONTENT_TYPE, "application/merge-patch+json")
        .body(json!({"settings":{"hideOfflineApps":value}}).to_string()), false)
        .await.map(|(snapshot, _)| snapshot)
}

/// @spec CLIENT-111 CLIENT-108
pub(crate) async fn migrate(
    client: &Client, origin: &DigitalFortressOrigin, token: &str, etag: &str, id: &str, value: bool,
) -> Result<(ProfileSnapshot, ProfileOutcome), ProfileFailure> {
    if !valid_uuid(id) {
        return Err(ProfileFailure::Invalid);
    }
    let (snapshot, outcome) = request(client.post(origin.join(MIGRATION_PATH))
        .header(ACCEPT, "application/json").header(AUTHORIZATION, format!("Bearer {token}"))
        .header(IF_MATCH, etag).json(&json!({"idempotencyId":id,"hideOfflineApps":value})), true).await?;
    Ok((snapshot, outcome.expect("migration response includes an outcome")))
}

#[cfg(test)]
mod tests {
    use super::*;

    // @spec CLIENT-099 CLIENT-111
    #[test]
    fn validates_profiles_and_keeps_absent_distinct_from_false() {
        let mut value = json!({"schemaVersion":1,"instanceId":"home","settings":{},"sites":{},"future":{"untouched":true}});
        let absent = Profile::parse(value.clone()).unwrap();
        assert_eq!(absent.hide_offline_apps(), None);
        assert_eq!(serde_json::to_value(absent).unwrap()["future"]["untouched"], true);
        value["settings"]["hideOfflineApps"] = false.into();
        assert_eq!(Profile::parse(value.clone()).unwrap().hide_offline_apps(), Some(false));
        value["settings"]["hideOfflineApps"] = Value::Null;
        assert!(Profile::parse(value.clone()).is_err());
        value["settings"] = json!({});
        value["sites"] = json!({"123e4567-e89b-42d3-a456-426614174000":{"name":"bad","url":"https://user@example.com"}});
        assert!(Profile::parse(value).is_err());
    }

    // @spec CLIENT-099
    #[test]
    fn validates_nested_fields_without_rejecting_distinct_unicode_categories() {
        let mut value = json!({
            "schemaVersion": 1, "instanceId": "home", "settings": {},
            "sites": {"123e4567-e89b-42d3-a456-426614174000": {
                "name": "Site", "url": "https://site.test",
                "categories": ["\u{130}", "i\u{307}", "\u{17f}", "S", "\u{131}", "I"]
            }}
        });
        assert!(Profile::parse(value.clone()).is_ok());
        value["sites"]["123e4567-e89b-42d3-a456-426614174000"]["categories"] = json!(["Tools", "tools"]);
        assert!(Profile::parse(value.clone()).is_err());
        value["sites"]["123e4567-e89b-42d3-a456-426614174000"]["categories"] = json!([]);
        value["settings"]["unsupported"] = json!(true);
        assert!(Profile::parse(value.clone()).is_err());
        value["settings"] = json!({});
        value["sites"]["123e4567-e89b-42d3-a456-426614174000"]["unsupported"] = json!(true);
        assert!(Profile::parse(value).is_err());
    }

    // @spec CLIENT-099 CLIENT-107
    #[test]
    fn accepts_only_specific_strong_entity_tags() {
        assert!(strong_etag("\"version\""));
        for tag in ["W/\"weak\"", "*", "version", "\"a\", \"b\"", "\"a\"\n"] {
            assert!(!strong_etag(tag), "{tag}");
        }
    }
}
