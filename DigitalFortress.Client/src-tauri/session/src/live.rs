//! Live catalog and profile updates from the authenticated `/api/manifest/changes`
//! and `/api/profile/changes` SSE streams.

use std::time::Duration;
use tokio::time::Instant;

use reqwest::header::{ACCEPT, AUTHORIZATION, CONTENT_TYPE};
use reqwest::{Client, StatusCode, redirect};
use serde::Serialize;

use digital_fortress_onboarding::{DigitalFortressOrigin, PROBE_TIMEOUT};

use crate::profile::{ProfileStatus, ProfileView};
use crate::session::{LiveToken, SessionManager, SessionView};

pub const CHANGES_PATH: &str = "/api/manifest/changes";
const MAX_LINE_BYTES: usize = 1024;

/// A catalog notification; only the type is meaningful, never its data.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ChangeEvent {
    Changed,
    Unavailable,
}

#[derive(Debug, PartialEq, Eq)]
pub struct StreamTooLarge;

/// Incremental, bounded `text/event-stream` parser for catalog notifications.
/// @spec CLIENT-079
#[derive(Default)]
pub struct SseParser {
    line: Vec<u8>,
    event: Option<ChangeEvent>,
    after_cr: bool,
}

impl SseParser {
    pub fn push(&mut self, bytes: &[u8]) -> Result<Vec<ChangeEvent>, StreamTooLarge> {
        let mut events = Vec::new();
        for &byte in bytes {
            if self.after_cr {
                self.after_cr = false;
                if byte == b'\n' {
                    continue;
                }
            }
            match byte {
                b'\r' | b'\n' => {
                    self.after_cr = byte == b'\r';
                    self.finish_line(&mut events);
                }
                _ if self.line.len() >= MAX_LINE_BYTES => return Err(StreamTooLarge),
                _ => self.line.push(byte),
            }
        }
        Ok(events)
    }

    fn finish_line(&mut self, events: &mut Vec<ChangeEvent>) {
        let line = std::mem::take(&mut self.line);
        if line.is_empty() {
            events.extend(self.event.take());
            return;
        }
        // Comments, including heartbeats, never dispatch.
        if line[0] == b':' {
            return;
        }
        let (field, value) = match line.iter().position(|&b| b == b':') {
            Some(index) => {
                let value = &line[index + 1..];
                (&line[..index], value.strip_prefix(b" ").unwrap_or(value))
            }
            None => (&line[..], &[][..]),
        };
        if field == b"event" {
            self.event = match value {
                b"changed" => Some(ChangeEvent::Changed),
                b"unavailable" => Some(ChangeEvent::Unavailable),
                _ => None,
            };
        }
    }
}

/// Connection state reported to the frontend.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum LiveConnection {
    Connected,
    Reconnecting,
    Stopped,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum LiveUpdate {
    View(SessionView),
    Connection(LiveConnection),
}

#[derive(Clone, Copy, Debug)]
pub struct LiveOptions {
    pub initial_backoff: Duration,
    pub max_backoff: Duration,
    /// Quiet period that merges burst notifications into one refresh.
    pub coalesce: Duration,
    /// Longest silence tolerated; the server sends heartbeats well within it.
    pub read_timeout: Duration,
}

impl Default for LiveOptions {
    fn default() -> Self {
        Self {
            initial_backoff: Duration::from_secs(1),
            max_backoff: Duration::from_secs(60),
            coalesce: Duration::from_millis(250),
            read_timeout: Duration::from_secs(45),
        }
    }
}

/// Streaming client: no redirects and a connect timeout, but no total timeout.
pub fn live_client() -> reqwest::Result<Client> {
    Client::builder().redirect(redirect::Policy::none()).connect_timeout(PROBE_TIMEOUT).build()
}

enum Connect {
    Stream(reqwest::Response),
    Unauthorized,
    Unavailable,
    Failed,
}

async fn connect(
    client: &Client,
    origin: &DigitalFortressOrigin,
    path: &str,
    token: &str,
    header_timeout: Duration,
) -> Connect {
    let response = match tokio::time::timeout(
        header_timeout,
        client
            .get(origin.join(path))
            .header(ACCEPT, "text/event-stream")
            .header(AUTHORIZATION, format!("Bearer {token}"))
            .send(),
    )
    .await
    {
        Ok(Ok(response)) => response,
        _ => return Connect::Failed,
    };
    match response.status() {
        StatusCode::OK => {}
        StatusCode::UNAUTHORIZED => return Connect::Unauthorized,
        StatusCode::SERVICE_UNAVAILABLE => return Connect::Unavailable,
        _ => return Connect::Failed,
    }
    let is_event_stream = response
        .headers()
        .get(CONTENT_TYPE)
        .and_then(|value| value.to_str().ok())
        .is_some_and(|value| value.trim_start().to_ascii_lowercase().starts_with("text/event-stream"));
    if is_event_stream { Connect::Stream(response) } else { Connect::Failed }
}

// @spec CLIENT-079 CLIENT-116
fn queue_changed(
    pending: &mut Option<ChangeEvent>,
    flush_deadline: &mut Option<Instant>,
    coalesce: Duration,
) {
    if pending.is_none() {
        *flush_deadline = Some(Instant::now() + coalesce);
    }
    *pending = Some(ChangeEvent::Changed);
}

/// What the subscription does after applying a notification.
enum Flow {
    Continue,
    /// Close this stream and reconnect with backoff, keeping current state.
    Reconnect,
    /// The session generation changed; end silently.
    Stale,
    /// Sign-in is required; the feed already published its final view.
    Stop,
}

/// A notification stream whose events trigger session reads; only event types are trusted.
trait Feed {
    type Update;
    const PATH: &'static str;

    fn connection(&mut self, state: LiveConnection) -> Self::Update;

    async fn changed(
        &mut self,
        manager: &SessionManager,
        origin: &DigitalFortressOrigin,
        generation: u64,
        publish: &impl Fn(Self::Update),
    ) -> Flow;

    async fn unavailable(
        &mut self,
        manager: &SessionManager,
        origin: &DigitalFortressOrigin,
        generation: u64,
        publish: &impl Fn(Self::Update),
    ) -> Flow;

    /// The view to publish before stopping when sign-in is required; `None` if stale.
    async fn sign_in_required(
        &mut self,
        manager: &SessionManager,
        origin: &DigitalFortressOrigin,
        generation: u64,
        token_unavailable: bool,
    ) -> Option<Self::Update>;
}

struct CatalogFeed;

impl Feed for CatalogFeed {
    type Update = LiveUpdate;
    const PATH: &'static str = CHANGES_PATH;

    fn connection(&mut self, state: LiveConnection) -> LiveUpdate {
        LiveUpdate::Connection(state)
    }

    async fn changed(
        &mut self,
        manager: &SessionManager,
        origin: &DigitalFortressOrigin,
        generation: u64,
        publish: &impl Fn(LiveUpdate),
    ) -> Flow {
        match manager.refresh_if_current(origin, generation).await {
            Some(view) => {
                publish(LiveUpdate::View(view));
                Flow::Continue
            }
            None => Flow::Stale,
        }
    }

    async fn unavailable(
        &mut self,
        manager: &SessionManager,
        origin: &DigitalFortressOrigin,
        generation: u64,
        publish: &impl Fn(LiveUpdate),
    ) -> Flow {
        match manager.invalidate_if_current(origin, generation).await {
            Some(view) => {
                publish(LiveUpdate::View(view));
                Flow::Continue
            }
            None => Flow::Stale,
        }
    }

    async fn sign_in_required(
        &mut self,
        manager: &SessionManager,
        origin: &DigitalFortressOrigin,
        generation: u64,
        token_unavailable: bool,
    ) -> Option<LiveUpdate> {
        let view = if token_unavailable {
            manager.refresh_if_current(origin, generation).await
        } else {
            manager.require_sign_in_if_current(origin, generation).await
        };
        view.map(LiveUpdate::View)
    }
}

pub const PROFILE_CHANGES_PATH: &str = "/api/profile/changes";

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum ProfileLiveUpdate {
    View(ProfileView),
    Connection(LiveConnection),
}

/// Profile notifications never invalidate state; `degraded` tracks whether
/// delivery is currently unreliable so recovery can be reported.
#[derive(Default)]
struct ProfileFeed {
    degraded: bool,
}

impl ProfileFeed {
    fn degrade(&mut self, publish: &impl Fn(ProfileLiveUpdate)) {
        if !self.degraded {
            self.degraded = true;
            publish(ProfileLiveUpdate::Connection(LiveConnection::Reconnecting));
        }
    }
}

impl Feed for ProfileFeed {
    type Update = ProfileLiveUpdate;
    const PATH: &'static str = PROFILE_CHANGES_PATH;

    fn connection(&mut self, state: LiveConnection) -> ProfileLiveUpdate {
        self.degraded = state != LiveConnection::Connected;
        ProfileLiveUpdate::Connection(state)
    }

    async fn changed(
        &mut self,
        manager: &SessionManager,
        origin: &DigitalFortressOrigin,
        generation: u64,
        publish: &impl Fn(ProfileLiveUpdate),
    ) -> Flow {
        let Some(view) = manager.refresh_profile_if_current(origin, generation).await else {
            return Flow::Stale;
        };
        let status = view.status;
        publish(ProfileLiveUpdate::View(view));
        match status {
            ProfileStatus::UpToDate => {
                if self.degraded {
                    publish(self.connection(LiveConnection::Connected));
                }
                Flow::Continue
            }
            ProfileStatus::SignInRequired | ProfileStatus::SignedOut => {
                publish(self.connection(LiveConnection::Stopped));
                Flow::Stop
            }
            _ => {
                self.degrade(publish);
                Flow::Reconnect
            }
        }
    }

    async fn unavailable(
        &mut self,
        manager: &SessionManager,
        origin: &DigitalFortressOrigin,
        generation: u64,
        publish: &impl Fn(ProfileLiveUpdate),
    ) -> Flow {
        if manager.live_generation(origin).await != Some(generation) {
            return Flow::Stale;
        }
        self.degrade(publish);
        Flow::Reconnect
    }

    async fn sign_in_required(
        &mut self,
        manager: &SessionManager,
        origin: &DigitalFortressOrigin,
        generation: u64,
        _token_unavailable: bool,
    ) -> Option<ProfileLiveUpdate> {
        manager
            .profile_sign_in_required_if_current(origin, generation)
            .await
            .map(ProfileLiveUpdate::View)
    }
}

async fn apply<F: Feed>(
    feed: &mut F,
    manager: &SessionManager,
    origin: &DigitalFortressOrigin,
    generation: u64,
    event: ChangeEvent,
    publish: &impl Fn(F::Update),
) -> Flow {
    match event {
        ChangeEvent::Changed => feed.changed(manager, origin, generation, publish).await,
        ChangeEvent::Unavailable => feed.unavailable(manager, origin, generation, publish).await,
    }
}

async fn listen<F: Feed>(
    feed: &mut F,
    manager: &SessionManager,
    origin: &DigitalFortressOrigin,
    generation: u64,
    options: &LiveOptions,
    mut response: reqwest::Response,
    publish: &impl Fn(F::Update),
) -> Flow {
    let mut parser = SseParser::default();
    let mut pending: Option<ChangeEvent> = None;
    let mut flush_deadline: Option<Instant> = None;
    loop {
        let wait = flush_deadline
            .map(|deadline| deadline.saturating_duration_since(Instant::now()))
            .unwrap_or(options.read_timeout);
        let chunk = tokio::time::timeout(wait, response.chunk()).await;
        let bytes = match chunk {
            Err(_) if pending.is_some() => {
                let event = pending.take().expect("pending event");
                flush_deadline = None;
                match apply(feed, manager, origin, generation, event, publish).await {
                    Flow::Continue => continue,
                    end => return end,
                }
            }
            Ok(Ok(Some(bytes))) => bytes,
            _ => {
                if let Some(event) = pending.take() {
                    match apply(feed, manager, origin, generation, event, publish).await {
                        Flow::Continue => {}
                        end => return end,
                    }
                }
                return Flow::Continue;
            }
        };
        match parser.push(&bytes) {
            Ok(events) => {
                for event in events {
                    if event == ChangeEvent::Unavailable {
                        pending = None;
                        flush_deadline = None;
                        match apply(feed, manager, origin, generation, event, publish).await {
                            Flow::Continue => {}
                            end => return end,
                        }
                    } else {
                        queue_changed(&mut pending, &mut flush_deadline, options.coalesce);
                    }
                }
            }
            Err(StreamTooLarge) => return Flow::Continue,
        }
    }
}

async fn run<F: Feed>(
    mut feed: F,
    manager: &SessionManager,
    client: &Client,
    origin: &DigitalFortressOrigin,
    generation: u64,
    options: LiveOptions,
    publish: impl Fn(F::Update),
) {
    let mut backoff = options.initial_backoff;
    let mut force_token = false;
    let mut retried_unauthorized = false;
    loop {
        let token = match manager.live_token(origin, generation, force_token).await {
            LiveToken::Token(token) => token,
            LiveToken::Stale => return,
            LiveToken::SignInRequired => {
                if let Some(view) = feed.sign_in_required(manager, origin, generation, true).await {
                    publish(view);
                }
                publish(feed.connection(LiveConnection::Stopped));
                return;
            }
            LiveToken::Retry => {
                publish(feed.connection(LiveConnection::Reconnecting));
                tokio::time::sleep(backoff).await;
                backoff = (backoff * 2).min(options.max_backoff);
                continue;
            }
        };
        force_token = false;
        match connect(client, origin, F::PATH, &token, PROBE_TIMEOUT).await {
            Connect::Stream(response) => {
                retried_unauthorized = false;
                publish(feed.connection(LiveConnection::Connected));
                let flow = match apply(&mut feed, manager, origin, generation, ChangeEvent::Changed, &publish).await {
                    // A failed initial read keeps growing the backoff instead of reconnecting hot.
                    Flow::Continue => {
                        backoff = options.initial_backoff;
                        listen(&mut feed, manager, origin, generation, &options, response, &publish).await
                    }
                    flow => flow,
                };
                if matches!(flow, Flow::Stale | Flow::Stop) {
                    return;
                }
            }
            Connect::Unauthorized if !retried_unauthorized => {
                retried_unauthorized = true;
                force_token = true;
                continue;
            }
            Connect::Unauthorized => {
                let Some(view) = feed.sign_in_required(manager, origin, generation, false).await else {
                    return;
                };
                publish(view);
                publish(feed.connection(LiveConnection::Stopped));
                return;
            }
            Connect::Unavailable => {
                match apply(&mut feed, manager, origin, generation, ChangeEvent::Unavailable, &publish).await {
                    Flow::Continue | Flow::Reconnect => {}
                    Flow::Stale | Flow::Stop => return,
                }
            }
            Connect::Failed => {}
        }
        publish(feed.connection(LiveConnection::Reconnecting));
        tokio::time::sleep(backoff).await;
        backoff = (backoff * 2).min(options.max_backoff);
    }
}

/// Maintains the account's live subscription until the session generation changes
/// or sign-in is required. Callers cancel it by dropping or aborting the future.
/// @spec CLIENT-078 CLIENT-079 CLIENT-080 CLIENT-081 CLIENT-082
pub async fn run_live_updates(
    manager: &SessionManager,
    client: &Client,
    origin: &DigitalFortressOrigin,
    generation: u64,
    options: LiveOptions,
    publish: impl Fn(LiveUpdate),
) {
    run(CatalogFeed, manager, client, origin, generation, options, publish).await;
}

/// Maintains the account's profile subscription, separate from the catalog stream,
/// until the session generation changes or sign-in is required. Profile
/// `unavailable` keeps the current profile and only reports degraded delivery.
/// @spec CLIENT-115 CLIENT-116 CLIENT-117 CLIENT-118
pub async fn run_profile_updates(
    manager: &SessionManager,
    client: &Client,
    origin: &DigitalFortressOrigin,
    generation: u64,
    options: LiveOptions,
    publish: impl Fn(ProfileLiveUpdate),
) {
    run(ProfileFeed::default(), manager, client, origin, generation, options, publish).await;
}

#[cfg(test)]
mod tests {
    use super::*;

    // @spec CLIENT-079
    #[tokio::test]
    async fn repeated_changes_do_not_extend_the_first_flush_deadline() {
        let mut pending = None;
        let mut flush_deadline = None;
        queue_changed(
            &mut pending,
            &mut flush_deadline,
            Duration::from_millis(100),
        );
        let first_deadline = flush_deadline;
        tokio::time::sleep(Duration::from_millis(10)).await;
        queue_changed(
            &mut pending,
            &mut flush_deadline,
            Duration::from_millis(100),
        );
        assert_eq!(flush_deadline, first_deadline);
        assert_eq!(pending, Some(ChangeEvent::Changed));
    }

    // @spec CLIENT-079
    #[test]
    fn parses_split_events_and_ignores_heartbeats_and_unknown_types() {
        let mut parser = SseParser::default();
        assert_eq!(parser.push(b": heartbeat\n\nevent: chan").unwrap(), vec![]);
        assert_eq!(parser.push(b"ged\r\ndata: changed\r\n\r").unwrap(), vec![ChangeEvent::Changed]);
        assert_eq!(parser.push(b"\nevent: other\ndata: x\n\n").unwrap(), vec![]);
        assert_eq!(
            parser.push(b"event:unavailable\n\nevent: changed\n\n").unwrap(),
            vec![ChangeEvent::Unavailable, ChangeEvent::Changed]
        );
        assert_eq!(parser.push(b"data: only\n\n").unwrap(), vec![]);
    }

    // @spec CLIENT-079
    #[test]
    fn rejects_oversized_lines() {
        let mut parser = SseParser::default();
        assert_eq!(parser.push(&vec![b'a'; MAX_LINE_BYTES + 1]), Err(StreamTooLarge));
    }

    #[tokio::test]
    async fn bounds_wait_for_stream_response_headers() {
        use digital_fortress_onboarding::OriginPolicy;
        use tokio::io::{AsyncReadExt, AsyncWriteExt};

        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let address = listener.local_addr().unwrap();
        let server = tokio::spawn(async move {
            let (mut socket, _) = listener.accept().await.unwrap();
            let mut request = [0; 1024];
            let _ = socket.read(&mut request).await;
            tokio::time::sleep(Duration::from_millis(100)).await;
            let _ = socket
                .write_all(b"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: 0\r\n\r\n")
                .await;
        });
        let origin = DigitalFortressOrigin::parse(
            &format!("http://{address}"),
            OriginPolicy::AllowHttpLoopback,
        )
        .unwrap();

        let result = connect(
            &live_client().unwrap(),
            &origin,
            CHANGES_PATH,
            "access-token",
            Duration::from_millis(20),
        )
        .await;
        assert!(matches!(result, Connect::Failed));
        server.await.unwrap();
    }
}
