use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};

use chacha20poly1305::aead::{Aead, KeyInit, Payload};
use chacha20poly1305::{XChaCha20Poly1305, XNonce};
use serde::{Deserialize, Serialize, de::DeserializeOwned};
use sha2::{Digest, Sha256};

use crate::credentials::{Account, CacheKey};
use crate::manifest::Manifest;
use crate::profile::{Profile, strong_etag};

const NONCE_LEN: usize = 24;
pub const CACHE_DIR: &str = "manifest-cache";
pub const PROFILE_CACHE_DIR: &str = "profile-cache";

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct SavedTabs {
    pub ids: Vec<String>,
    pub selected_id: Option<String>,
}

impl SavedTabs {
    pub fn merge_live(&self, live: &Self, closed: &[String]) -> Self {
        let mut baseline = self.clone();
        for id in closed { baseline.close(id); }
        let mut ids = baseline.ids;
        for id in &live.ids {
            if !ids.contains(id) && !closed.contains(id) { ids.push(id.clone()); }
        }
        let selected_id = live.selected_id.as_ref().filter(|id| ids.contains(id))
            .or_else(|| baseline.selected_id.as_ref().filter(|id| ids.contains(id)))
            .cloned().or_else(|| ids.first().cloned());
        Self { ids, selected_id }
    }

    pub fn select_or_add(&mut self, id: &str) {
        if !self.ids.iter().any(|existing| existing == id) {
            self.ids.push(id.to_owned());
        }
        self.selected_id = Some(id.to_owned());
    }

    pub fn close(&mut self, id: &str) {
        let Some(index) = self.ids.iter().position(|existing| existing == id) else { return };
        self.ids.remove(index);
        if self.selected_id.as_deref() == Some(id) {
            self.selected_id = self.ids.get(index).or_else(|| self.ids.last()).cloned();
        }
    }

    fn valid(&self) -> bool {
        self.ids.iter().all(|id| !id.is_empty()
            && (id.starts_with("managed:") || id.starts_with("personal:")))
            && self.ids.iter().enumerate().all(|(i, id)| !self.ids[..i].contains(id))
            && match &self.selected_id {
                Some(id) => self.ids.contains(id),
                None => self.ids.is_empty(),
            }
    }
}

pub fn tabs_path(data_dir: &Path, account: &Account, instance: &str) -> PathBuf {
    data_dir.join("open-tabs").join(format!("{}.bin", profile_scope(account, instance)))
}

// @spec CLIENT-130 CLIENT-131
pub fn write_tabs(data_dir: &Path, key: &CacheKey, account: &Account, instance: &str, tabs: &SavedTabs) -> Result<(), CacheError> {
    if !tabs.valid() { return Err(CacheError::Invalid) }
    let path = tabs_path(data_dir, account, instance);
    let name = path.file_name().and_then(|name| name.to_str()).ok_or(CacheError::Invalid)?;
    write_value(&path, name, key, tabs)
}

pub fn read_tabs(data_dir: &Path, key: &CacheKey, account: &Account, instance: &str) -> Result<Option<SavedTabs>, CacheError> {
    let path = tabs_path(data_dir, account, instance);
    let name = path.file_name().and_then(|name| name.to_str()).ok_or(CacheError::Invalid)?;
    let tabs: Option<SavedTabs> = read_value(&path, name, key)?;
    if tabs.as_ref().is_some_and(|tabs| !tabs.valid()) { return Err(CacheError::Invalid) }
    Ok(tabs)
}

// @spec CLIENT-132
pub fn delete_tabs(data_dir: &Path, account: &Account, instance: &str) -> Result<(), CacheError> {
    match fs::remove_file(tabs_path(data_dir, account, instance)) {
        Err(error) if error.kind() != std::io::ErrorKind::NotFound => Err(error.into()),
        _ => Ok(()),
    }
}

/// Decrypted cache contents for one `(origin, iss, sub)` account.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CachedManifest {
    pub account: Account,
    pub etag: Option<String>,
    /// Unix seconds of the last successful refresh.
    pub refreshed_at: u64,
    pub manifest: Manifest,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CachedProfile {
    pub account: Account,
    pub instance_id: String,
    pub etag: String,
    pub refreshed_at: u64,
    pub profile: Profile,
}

#[derive(Debug, thiserror::Error)]
pub enum CacheError {
    #[error("Could not access encrypted Digital Fortress cache: {0}")]
    Io(#[from] std::io::Error),
    #[error("Could not protect or read encrypted Digital Fortress cache.")]
    Crypto,
    #[error("The encrypted Digital Fortress cache is invalid.")]
    Invalid,
}

/// @spec CLIENT-039
pub fn cache_file_name(account: &Account) -> String {
    let mut hasher = Sha256::new();
    for part in [&account.origin, &account.issuer, &account.subject] {
        hasher.update((part.len() as u64).to_be_bytes());
        hasher.update(part.as_bytes());
    }
    format!("{}.bin", hex::encode(hasher.finalize()))
}

pub fn cache_path(data_dir: &Path, account: &Account) -> PathBuf {
    data_dir.join(CACHE_DIR).join(cache_file_name(account))
}

/// @spec CLIENT-100 CLIENT-108
pub fn profile_scope(account: &Account, instance_id: &str) -> String {
    let mut hasher = Sha256::new();
    for part in [&account.origin, &account.issuer, &account.subject, instance_id] {
        hasher.update((part.len() as u64).to_be_bytes());
        hasher.update(part.as_bytes());
    }
    hex::encode(hasher.finalize())
}

pub fn profile_cache_path(data_dir: &Path, account: &Account, instance_id: &str) -> PathBuf {
    data_dir.join(PROFILE_CACHE_DIR).join(format!("{}.bin", profile_scope(account, instance_id)))
}

/// @spec CLIENT-017 CLIENT-022 CLIENT-039
pub fn write_cache(data_dir: &Path, key: &CacheKey, cached: &CachedManifest) -> Result<(), CacheError> {
    write_encrypted(data_dir, key, &cached.account, cached)
}

fn write_encrypted(
    data_dir: &Path,
    key: &CacheKey,
    file_account: &Account,
    cached: &CachedManifest,
) -> Result<(), CacheError> {
    let path = cache_path(data_dir, file_account);
    let name = cache_file_name(file_account);
    write_value(&path, &name, key, cached)
}

fn write_value<T: Serialize>(path: &Path, name: &str, key: &CacheKey, cached: &T) -> Result<(), CacheError> {
    let plaintext = serde_json::to_vec(cached).map_err(|_| CacheError::Crypto)?;
    let mut nonce = [0u8; NONCE_LEN];
    getrandom::fill(&mut nonce).map_err(|_| CacheError::Crypto)?;
    let cipher = XChaCha20Poly1305::new(key.as_bytes().into());
    let ciphertext = cipher
        .encrypt(
            &XNonce::from(nonce),
            Payload { msg: &plaintext, aad: name.as_bytes() },
        )
        .map_err(|_| CacheError::Crypto)?;

    let dir = path.parent().expect("cache path has a parent");
    fs::create_dir_all(dir)?;
    let temp = dir.join(format!("{name}.tmp"));
    {
        let mut file = fs::File::create(&temp)?;
        file.write_all(&nonce)?;
        file.write_all(&ciphertext)?;
        file.sync_all()?;
    }
    fs::rename(&temp, path)?;
    Ok(())
}

fn read_value<T: DeserializeOwned>(path: &Path, name: &str, key: &CacheKey) -> Result<Option<T>, CacheError> {
    let bytes = match fs::read(path) {
        Ok(bytes) => bytes,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(error) => return Err(error.into()),
    };
    if bytes.len() < NONCE_LEN {
        return Err(CacheError::Invalid);
    }
    let (nonce, ciphertext) = bytes.split_at(NONCE_LEN);
    let cipher = XChaCha20Poly1305::new(key.as_bytes().into());
    let plaintext = cipher
        .decrypt(&XNonce::try_from(nonce).map_err(|_| CacheError::Invalid)?, Payload { msg: ciphertext, aad: name.as_bytes() })
        .map_err(|_| CacheError::Crypto)?;
    serde_json::from_slice(&plaintext).map(Some).map_err(|_| CacheError::Invalid)
}

/// Returns the cache only if it decrypts under `key` and belongs to `account`.
/// @spec CLIENT-018 CLIENT-039
pub fn read_cache(data_dir: &Path, key: &CacheKey, account: &Account) -> Option<CachedManifest> {
    let name = cache_file_name(account);
    let cached: CachedManifest = read_value(&cache_path(data_dir, account), &name, key).ok()??;
    (cached.account == *account).then_some(cached)
}

/// @spec CLIENT-100 CLIENT-108
pub fn write_profile_cache(data_dir: &Path, key: &CacheKey, cached: &CachedProfile) -> Result<(), CacheError> {
    let path = profile_cache_path(data_dir, &cached.account, &cached.instance_id);
    let name = path.file_name().and_then(|name| name.to_str()).ok_or(CacheError::Invalid)?;
    write_value(&path, name, key, cached)
}

/// @spec CLIENT-099 CLIENT-100 CLIENT-108
pub fn read_profile_cache(
    data_dir: &Path, key: &CacheKey, account: &Account, instance_id: &str,
) -> Result<Option<CachedProfile>, CacheError> {
    let path = profile_cache_path(data_dir, account, instance_id);
    let name = path.file_name().and_then(|name| name.to_str()).ok_or(CacheError::Invalid)?;
    let Some(cached): Option<CachedProfile> = read_value(&path, name, key)? else { return Ok(None) };
    let value = serde_json::to_value(&cached.profile).map_err(|_| CacheError::Invalid)?;
    let profile = Profile::parse(value).map_err(|_| CacheError::Invalid)?;
    if cached.account != *account || cached.instance_id != instance_id
        || profile.instance_id() != instance_id || !strong_etag(&cached.etag)
    {
        return Err(CacheError::Invalid);
    }
    Ok(Some(cached))
}

/// @spec CLIENT-100 CLIENT-108
pub fn delete_profile_cache(data_dir: &Path, account: &Account, instance_id: &str) -> Result<(), CacheError> {
    match fs::remove_file(profile_cache_path(data_dir, account, instance_id)) {
        Err(error) if error.kind() != std::io::ErrorKind::NotFound => Err(error.into()),
        _ => Ok(()),
    }
}

/// @spec CLIENT-021
pub fn delete_cache(data_dir: &Path, account: &Account) -> Result<(), CacheError> {
    match fs::remove_file(cache_path(data_dir, account)) {
        Err(error) if error.kind() != std::io::ErrorKind::NotFound => Err(error.into()),
        _ => Ok(()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::manifest::Manifest;

    // @spec CLIENT-130 CLIENT-131 CLIENT-132
    #[test]
    fn tab_cache_is_encrypted_scoped_and_clearable() {
        let dir = tempfile::tempdir().unwrap();
        let key = CacheKey::generate().unwrap();
        let owner = account("alice");
        let tabs = SavedTabs {
            ids: vec!["managed:media".into(), "personal:abc".into()],
            selected_id: Some("personal:abc".into()),
        };
        write_tabs(dir.path(), &key, &owner, "instance-a", &tabs).unwrap();
        assert_eq!(read_tabs(dir.path(), &key, &owner, "instance-a").unwrap(), Some(tabs));
        assert_eq!(read_tabs(dir.path(), &key, &owner, "instance-b").unwrap(), None);
        assert_eq!(read_tabs(dir.path(), &key, &account("bob"), "instance-a").unwrap(), None);
        assert!(read_tabs(dir.path(), &CacheKey::generate().unwrap(), &owner, "instance-a").is_err());
        let path = tabs_path(dir.path(), &owner, "instance-a");
        assert!(!fs::read(&path).unwrap().windows(7).any(|part| part == b"managed"));
        delete_tabs(dir.path(), &owner, "instance-a").unwrap();
        assert_eq!(read_tabs(dir.path(), &key, &owner, "instance-a").unwrap(), None);
    }

    // @spec CLIENT-125 CLIENT-128 CLIENT-130
    #[test]
    fn tab_list_reuses_identities_and_selects_neighbors_when_closed() {
        let mut tabs = SavedTabs::default();
        tabs.select_or_add("managed:a");
        tabs.select_or_add("managed:b");
        tabs.select_or_add("personal:a");
        tabs.select_or_add("managed:b");
        assert_eq!(tabs.ids, ["managed:a", "managed:b", "personal:a"]);
        tabs.close("managed:b");
        assert_eq!(tabs.selected_id.as_deref(), Some("personal:a"));
        tabs.close("personal:a");
        assert_eq!(tabs.selected_id.as_deref(), Some("managed:a"));
        tabs.close("managed:a");
        assert_eq!(tabs.selected_id, None);
        assert!(tabs.ids.is_empty());
    }

    // @spec CLIENT-130 CLIENT-131
    #[test]
    fn live_tab_changes_preserve_unrestored_identities_until_explicitly_closed() {
        let saved = SavedTabs { ids: vec!["managed:a".into(), "managed:b".into()], selected_id: Some("managed:b".into()) };
        let live = SavedTabs { ids: vec!["managed:a".into(), "managed:c".into()], selected_id: Some("managed:a".into()) };
        let merged = saved.merge_live(&live, &[]);
        assert_eq!(merged.ids, ["managed:a", "managed:b", "managed:c"]);
        assert_eq!(merged.selected_id.as_deref(), Some("managed:a"));
        let closed = saved.merge_live(&live, &["managed:b".into()]);
        assert_eq!(closed.ids, ["managed:a", "managed:c"]);
    }

    fn account(subject: &str) -> Account {
        Account {
            origin: "https://digital-fortress.example.com".into(),
            issuer: "https://id.example.com".into(),
            subject: subject.into(),
        }
    }

    fn cached(account: Account) -> CachedManifest {
        CachedManifest {
            account,
            etag: Some("\"abc\"".into()),
            refreshed_at: 42,
            manifest: Manifest {
                schema_version: 1,
                name: "Home".into(),
                description: "Sites".into(),
                home_network_cidrs: None,
                sites: vec![],
            },
        }
    }

    // @spec CLIENT-017 CLIENT-039 CLIENT-059
    #[test]
    fn round_trips_encrypted_cache_for_the_same_account() {
        let dir = tempfile::tempdir().unwrap();
        let key = CacheKey::generate().unwrap();
        let mut entry = cached(account("alice"));
        entry.manifest = Manifest::parse(
            br#"{"schemaVersion":1,"name":"Home","description":"Sites","sites":[],"homeNetworkCidrs":["10.1.2.3/8","fd42::1/48"]}"#,
        ).unwrap();
        write_cache(dir.path(), &key, &entry).unwrap();

        let raw = fs::read(cache_path(dir.path(), &entry.account)).unwrap();
        assert!(!String::from_utf8_lossy(&raw).contains("Home"));
        let restored = read_cache(dir.path(), &key, &entry.account);
        assert_eq!(restored, Some(entry));
        assert_eq!(
            serde_json::to_value(restored.unwrap().manifest).unwrap()["homeNetworkCidrs"],
            serde_json::json!(["10.1.2.3/8", "fd42::1/48"])
        );
        assert!(!dir.path().join(CACHE_DIR).read_dir().unwrap().any(|file| {
            file.unwrap().path().extension().is_some_and(|ext| ext == "tmp")
        }));
    }

    // @spec CLIENT-018 CLIENT-021 CLIENT-039
    #[test]
    fn does_not_display_cache_with_another_key_or_account() {
        let dir = tempfile::tempdir().unwrap();
        let key = CacheKey::generate().unwrap();
        let alice = cached(account("alice"));
        write_cache(dir.path(), &key, &alice).unwrap();

        assert_eq!(read_cache(dir.path(), &CacheKey::generate().unwrap(), &alice.account), None);
        assert_eq!(read_cache(dir.path(), &key, &account("bob")), None);

        // A file copied to another account's name fails authentication.
        fs::copy(
            cache_path(dir.path(), &alice.account),
            cache_path(dir.path(), &account("bob")),
        )
        .unwrap();
        assert_eq!(read_cache(dir.path(), &key, &account("bob")), None);

        // Authentic ciphertext whose contents name another account is rejected.
        write_encrypted(dir.path(), &key, &account("carol"), &alice).unwrap();
        assert_eq!(read_cache(dir.path(), &key, &account("carol")), None);

        delete_cache(dir.path(), &alice.account).unwrap();
        assert_eq!(read_cache(dir.path(), &key, &alice.account), None);
        delete_cache(dir.path(), &alice.account).unwrap();
    }

    // @spec CLIENT-039
    #[test]
    fn scopes_file_name_by_origin_issuer_and_subject() {
        let base = account("alice");
        let mut other_origin = base.clone();
        other_origin.origin = "https://other.example.com".into();
        assert_ne!(cache_file_name(&base), cache_file_name(&other_origin));
        assert_ne!(cache_file_name(&base), cache_file_name(&account("alice2")));
    }
}
