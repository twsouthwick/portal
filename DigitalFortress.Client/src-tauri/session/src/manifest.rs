use reqwest::header::{ACCEPT, AUTHORIZATION, ETAG, IF_NONE_MATCH};
use reqwest::{Client, StatusCode};
use serde::{Deserialize, Serialize};

use digital_fortress_onboarding::DigitalFortressOrigin;

pub const MANIFEST_PATH: &str = "/api/manifest";
pub const SUPPORTED_SCHEMA_VERSION: u32 = 1;
const MANIFEST_MAX_BYTES: usize = 4 * 1024 * 1024;

/// The client manifest DTO (SITE-018). Unknown fields are dropped so only the
/// documented DTO is cached.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Manifest {
    pub schema_version: u32,
    pub name: String,
    pub description: String,
    #[serde(default, deserialize_with = "deserialize_home_network_cidrs", skip_serializing_if = "Option::is_none")]
    pub home_network_cidrs: Option<Vec<String>>,
    pub sites: Vec<Site>,
}

fn deserialize_home_network_cidrs<'de, D>(deserializer: D) -> Result<Option<Vec<String>>, D::Error>
where
    D: serde::Deserializer<'de>,
{
    let ranges = Vec::<String>::deserialize(deserializer)?;
    crate::home_network::validate_ranges(&ranges).map_err(serde::de::Error::custom)?;
    Ok(Some(ranges))
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Site {
    pub id: String,
    pub name: String,
    pub description: String,
    pub url: Option<String>,
    pub icon: String,
    pub categories: Vec<String>,
    pub usage_instructions: String,
    #[serde(default)]
    pub is_internal: bool,
    #[serde(default)]
    pub is_private: bool,
    #[serde(default = "available_by_default")]
    pub is_available: bool,
    pub apps: Vec<SiteApp>,
}

fn available_by_default() -> bool {
    true
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SiteApp {
    pub name: String,
    pub scheme: String,
    pub store: String,
    pub store_id: String,
}

impl Manifest {
    /// @spec CLIENT-019 CLIENT-059 CLIENT-071
    pub fn parse(body: &[u8]) -> Result<Self, String> {
        let manifest: Manifest =
            serde_json::from_slice(body).map_err(|error| format!("Invalid manifest: {error}"))?;
        if manifest.schema_version != SUPPORTED_SCHEMA_VERSION {
            return Err(format!(
                "Unsupported manifest schema version {}.",
                manifest.schema_version
            ));
        }
        Ok(manifest)
    }
}

#[derive(Debug, PartialEq, Eq)]
pub enum FetchOutcome {
    Updated { manifest: Manifest, etag: Option<String> },
    NotModified,
    Unauthorized,
    Failed(FetchFailure),
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum FetchFailure {
    /// Transport failure: DNS, connection, TLS, or timeout.
    Network,
    /// The Digital Fortress answered with a non-success status, including `503`.
    Server(u16),
    /// The body was not a complete, valid manifest.
    Invalid,
}

/// @spec CLIENT-016 CLIENT-019
pub async fn fetch_manifest(
    client: &Client,
    origin: &DigitalFortressOrigin,
    access_token: &str,
    if_none_match: Option<&str>,
) -> FetchOutcome {
    let mut request = client
        .get(origin.join(MANIFEST_PATH))
        .header(ACCEPT, "application/json")
        .header(AUTHORIZATION, format!("Bearer {access_token}"));
    if let Some(etag) = if_none_match {
        request = request.header(IF_NONE_MATCH, etag);
    }
    let response = match request.send().await {
        Ok(response) => response,
        Err(_) => return FetchOutcome::Failed(FetchFailure::Network),
    };
    match response.status() {
        StatusCode::OK => {}
        StatusCode::NOT_MODIFIED => return FetchOutcome::NotModified,
        StatusCode::UNAUTHORIZED => return FetchOutcome::Unauthorized,
        status => return FetchOutcome::Failed(FetchFailure::Server(status.as_u16())),
    }
    let etag = response
        .headers()
        .get(ETAG)
        .and_then(|value| value.to_str().ok())
        .map(str::to_owned);
    if response
        .content_length()
        .is_some_and(|length| length > MANIFEST_MAX_BYTES as u64)
    {
        return FetchOutcome::Failed(FetchFailure::Invalid);
    }
    let body = match read_limited(response).await {
        Ok(body) => body,
        Err(failure) => return FetchOutcome::Failed(failure),
    };
    match Manifest::parse(&body) {
        Ok(manifest) => FetchOutcome::Updated { manifest, etag },
        Err(_) => FetchOutcome::Failed(FetchFailure::Invalid),
    }
}

async fn read_limited(mut response: reqwest::Response) -> Result<Vec<u8>, FetchFailure> {
    let mut body = Vec::new();
    while let Some(chunk) = response.chunk().await.map_err(|_| FetchFailure::Network)? {
        if body.len() + chunk.len() > MANIFEST_MAX_BYTES {
            return Err(FetchFailure::Invalid);
        }
        body.extend_from_slice(&chunk);
    }
    Ok(body)
}

#[cfg(test)]
mod tests {
    use super::*;

    pub(crate) const SAMPLE: &str = r#"{
        "schemaVersion": 1,
        "name": "Home",
        "description": "Family services",
        "extra": "ignored",
        "sites": [{
            "id": "media", "name": "Media", "description": "Movies",
            "url": "https://media.example.com", "icon": "bi bi-film",
            "categories": ["Entertainment"], "usageInstructions": "Use **it**",
            "isInternal": true, "isPrivate": false,
            "apps": [{"name": "Jellyfin", "scheme": "jellyfin://", "store": "google", "storeId": "org.jellyfin"}]
        }]
    }"#;

    // @spec CLIENT-017 CLIENT-019
    #[test]
    fn parses_manifest_and_drops_unknown_fields() {
        let manifest = Manifest::parse(SAMPLE.as_bytes()).unwrap();
        assert_eq!(manifest.sites[0].apps[0].store, "google");
        assert!(manifest.sites[0].is_internal);
        let json = serde_json::to_string(&manifest).unwrap();
        assert!(!json.contains("extra"));
    }

    // @spec CLIENT-071
    #[test]
    fn preserves_availability_in_cache_and_defaults_older_manifests_to_available() {
        let older = Manifest::parse(SAMPLE.as_bytes()).unwrap();
        assert_eq!(serde_json::to_value(older).unwrap()["sites"][0]["isAvailable"], true);
        let mut document: serde_json::Value = serde_json::from_str(SAMPLE).unwrap();
        document["sites"][0]["isAvailable"] = serde_json::json!(false);
        let manifest = Manifest::parse(&serde_json::to_vec(&document).unwrap()).unwrap();
        let cached = serde_json::to_vec(&manifest).unwrap();
        assert_eq!(serde_json::to_value(Manifest::parse(&cached).unwrap()).unwrap()["sites"][0]["isAvailable"], false);
        for invalid in [serde_json::json!(null), serde_json::json!("false"), serde_json::json!(0)] {
            document["sites"][0]["isAvailable"] = invalid;
            assert!(Manifest::parse(&serde_json::to_vec(&document).unwrap()).is_err());
        }
    }

    // @spec CLIENT-019
    #[test]
    fn rejects_incomplete_or_unsupported_manifests() {
        assert!(Manifest::parse(br#"{"schemaVersion":1,"name":"x","description":"y"}"#).is_err());
        assert!(
            Manifest::parse(br#"{"schemaVersion":2,"name":"x","description":"y","sites":[]}"#)
                .is_err()
        );
        assert!(Manifest::parse(b"not json").is_err());
    }

    // @spec CLIENT-059
    #[test]
    fn preserves_configured_and_empty_home_networks_and_accepts_older_manifests() {
        let mut document: serde_json::Value = serde_json::from_str(SAMPLE).unwrap();
        for ranges in [
            serde_json::json!(["10.1.2.3/8", "fd42::1/48"]),
            serde_json::json!(["0.0.0.0/0", "192.0.2.1/32", "::/0", "2001:db8::1/128", "::ffff:192.0.2.1/120"]),
            serde_json::json!([]),
        ] {
            document["homeNetworkCidrs"] = ranges.clone();
            let manifest = Manifest::parse(&serde_json::to_vec(&document).unwrap()).unwrap();
            assert_eq!(serde_json::to_value(manifest).unwrap()["homeNetworkCidrs"], ranges);
        }

        let older = Manifest::parse(SAMPLE.as_bytes()).unwrap();
        assert!(serde_json::to_value(older).unwrap().get("homeNetworkCidrs").is_none());
    }

    // @spec CLIENT-059
    #[test]
    fn rejects_invalid_home_network_fields_instead_of_dropping_them() {
        let mut document: serde_json::Value = serde_json::from_str(SAMPLE).unwrap();
        for ranges in [
            serde_json::json!(null),
            serde_json::json!("10.0.0.0/8"),
            serde_json::json!([null]),
            serde_json::json!(["10.0.0.0/8", "invalid"]),
            serde_json::json!(["10.0.0.0/33"]),
            serde_json::json!(["fd00::/129"]),
            serde_json::json!(["10.0.0.1"]),
            serde_json::json!(["192.168.001.001/24"]),
            serde_json::json!(["::ffff:192.168.01.1/120"]),
            serde_json::json!(["fe80::1%2/64"]),
            serde_json::json!(["1:2:3:4:5:6:7::8/64"]),
            serde_json::json!(["10.0.0.1/000"]),
            serde_json::json!(["::1/0000"]),
            serde_json::json!([" 10.0.0.0/8"]),
        ] {
            document["homeNetworkCidrs"] = ranges.clone();
            assert!(
                Manifest::parse(&serde_json::to_vec(&document).unwrap()).is_err(),
                "accepted invalid ranges: {ranges}"
            );
        }
    }
}
