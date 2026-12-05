# Identity and Access Specifications

These brownfield EARS specifications record behavior observed in the current
implementation. `[x]` means the behavior exists; it does not mean a test
currently cites the ID. Traceability is partial.

- [x] **AUTH-001** When an unauthenticated request reaches an application endpoint covered by the fallback policy, the application shall require an authenticated identity. Evidence: `DigitalFortress.Web/Program.cs:67-73`; test: `DigitalFortress.Web.Tests/AuthenticationTests.cs:23-48`.
- [x] **AUTH-002** When OIDC authentication is configured, the application shall use the authorization-code flow with PKCE and map the `groups` claim to role claims. Evidence: `DigitalFortress.Web/Program.cs:36-65`; test: `DigitalFortress.Web.Tests/AuthenticationTests.cs:52-60`.
- [x] **AUTH-003** When a site has no required roles, the site-role policy shall allow any authenticated principal; when it has required roles, the policy shall allow a principal with at least one matching role. Evidence: `DigitalFortress.Web/Services/SiteDetailsExtensions.cs:34-68`, `DigitalFortress.Web/Components/SiteProvider.razor:61-77`.
- [x] **AUTH-004** When an authenticated principal requests site content, the content endpoint shall resolve the site and enforce that site's role requirements before serving a file. Evidence: `DigitalFortress.Web/Services/SiteDetailsExtensions.cs:70-101`; test: `DigitalFortress.Web.Tests/SiteContentTests.cs:21-63`.
- [x] **AUTH-005** When a content request refers to an unknown site, invalid path, or missing file, the endpoint shall not return the requested file. Evidence: `DigitalFortress.Web/Services/SiteDetailsExtensions.cs:72-109`.
- [x] **AUTH-006** When an authenticated user submits the logout POST, the application shall validate antiforgery, clear its local cookie, and redirect to the signed-out route. Evidence: `DigitalFortress.Web/Program.cs:116-122`, `DigitalFortress.Web/Components/Layout/MainLayout.razor:25-31`.
- [x] **AUTH-007** When the local Authelia client issues a Digital Fortress ID token, it shall include the user's `groups` and `name` claims. Evidence: `DigitalFortress.AppHost/Authelia/configuration.yml`; representative users: `DigitalFortress.AppHost/Authelia/users.yml`. Token claim handling is tested in `DigitalFortress.Web.Tests/AuthenticationTests.cs`; real provider issuance was checked manually, not by an automated integration test.

## Client manifest endpoint (issue #7)

These requirements use the issue #6 client manifest contract and schema
metadata merged in PR #54.

- [x] **AUTH-008** When a request to the client manifest endpoint lacks a valid access token, the endpoint shall return `401` with RFC 9457 problem details and a bearer challenge and shall not redirect to the identity provider (SITE-017).
- [x] **AUTH-009** When the manifest endpoint receives a bearer token, it shall accept it only if its issuer, signature, expiry, and configured API audience are valid, and shall map its `groups` claim to roles; an ID token with a different audience shall not be accepted.
- [x] **AUTH-010** When an authenticated principal requests the manifest, the endpoint shall derive sites from a single `IDigitalFortressProvider.GetSiteDetailsAsync` result and include only sites for which `SiteInfo.IsAuthorized(ClaimsPrincipal)` is true.
- [x] **AUTH-011** When the manifest includes an authorized site, the endpoint shall include its `IsPrivate` and `IsInternal` values as metadata rather than excluding the site for those flags.
- [x] **AUTH-012** When the manifest endpoint returns a representation, it shall include a strong ETag computed from that principal's filtered serialized representation.
- [x] **AUTH-013** When a manifest request's `If-None-Match` matches the ETag of the principal's current filtered representation, including weak comparison, a list, or `*`, the endpoint shall return `304` without a body; otherwise it shall return `200` with the representation.
- [x] **AUTH-014** When the manifest endpoint returns a representation (`200` or `304`), it shall mark the response `Cache-Control: private, no-cache`, vary on `Authorization` and `Cookie`, and shall not store it in the shared output cache.
- [x] **AUTH-015** When the provider fails while building the manifest, the endpoint shall return `503` with RFC 9457 problem details and shall not return a partial or unfiltered manifest (SITE-017).
- [x] **AUTH-016** While the manifest endpoint is enabled, the application shall preserve AUTH-001 through AUTH-006 for Blazor routes, logout, and `/{siteId}/content/{**path}`.
- [x] **AUTH-017** When DigitalFortress.Web runs in Development, it shall expose a generated OpenAPI document requiring an authenticated application session and describing the manifest endpoint, including its bearer security scheme, response status codes, and the issue #6 DTO schema.
- [x] **AUTH-018** When DigitalFortress.Web runs outside Development, it shall not map the OpenAPI document endpoint.
- [D] **AUTH-019** Issue #7 shall not add a Swagger or Scalar UI.
- [x] **AUTH-023** When the manifest endpoint sends any response, including a `401` bearer challenge, `304`, or `503`, it shall include a `Digital-Fortress-Version` header whose value equals the version shown by the Digital Fortress footer (UX-012).

## Native OIDC configuration discovery (issue #12)

- [x] **AUTH-020** When `GET /.well-known/digital-fortress-native-oidc` is requested and `Oidc:NativeClientId` is configured, the endpoint shall require no authentication and return `issuer`, `clientId`, `apiAudience`, and `scopes` from the configured OIDC authority, native public client ID, API audience, and native scopes; it shall not include a client secret, token, or redirect URI, and shall set `Cache-Control: no-cache`.
- [x] **AUTH-021** When `GET /.well-known/digital-fortress-native-oidc` is requested without a configured `Oidc:NativeClientId`, the endpoint shall return `404` and shall not expose native OIDC metadata.
- [x] **AUTH-022** When `Oidc:NativeScopes` contains non-whitespace characters, the endpoint shall return its whitespace-separated scope names in order as nonempty `scopes` entries; when the setting is absent, empty, or whitespace-only, it shall return `openid` and `groups`.

## Live Manifest Notifications

Owner-approved design, 2026-11-30; requirements are implemented.

- [x] **AUTH-024** When `GET /api/manifest/changes` is requested, it shall require the existing manifest JWT bearer policy and return AUTH-008's 401 problem challenge for missing or invalid tokens, without accepting the web cookie or redirecting to OIDC; a valid request shall receive an SSE stream.
- [x] **AUTH-025** When a notification stream connects or its composed provider's `IChangeToken` changes, it shall emit only a generic current-state `changed` or `unavailable` notification without site IDs, roles, content, tokens, or provider data; subscribing before its initial state notification shall avoid lost updates, and pending invalidations shall use bounded memory.
- [x] **AUTH-026** While the stream is open, it shall send heartbeat comments without catalog invalidations, disable caching and response buffering, and retain notification capability through catalog unavailability and recovery; reconnecting clients shall receive current state without requiring an event replay log.
- [x] **AUTH-027** When the bearer token expires, the request is cancelled, or the host shuts down, the stream shall close and release subscriptions; stream lifetime shall not extend beyond the token's validated expiry.
- [x] **AUTH-028** When Development OpenAPI is generated, it shall describe the notification endpoint's bearer policy, SSE response, and 401 response without changing the manifest DTO or schema version; manifest re-fetches shall continue applying existing role filtering and per-user ETags.

## User profile API (proposed for issue #93)

- [ ] **AUTH-029** When a profile operation is invoked, the server shall scope it to the configured immutable Digital Fortress instance ID and the validated OIDC issuer-plus-subject; it shall not accept an instance/account selector from the client or join identities by email or display name. Blazor shall call the shared service under its authenticated circuit principal; native HTTP requests shall use the validated bearer-token boundary.
- [x] **AUTH-030** When a native profile HTTP request lacks a valid bearer access token, the endpoint shall return `401` with RFC 9457 problem details and a bearer challenge, without redirecting to OIDC or accepting the Digital Fortress cookie as bearer authentication.
- [x] **AUTH-031** When `GET /api/profile` succeeds, it shall return the complete effective profile, including `schemaVersion`, server-owned `instanceId`, sparse settings, and personal sites, with a strong ETag reflecting the representation and stored generation, including a stable absent-profile validator; it shall set `Cache-Control: private, no-store` and shall not enter a shared cache.
- [x] **AUTH-032** When `PATCH /api/profile` is requested, it shall accept only `application/merge-patch+json`, require a specific current strong ETag in `If-Match`, reject wildcard or weak validators, and atomically apply the validated patch; it shall return `428` when the precondition is missing and `412` when stale, without a partial write.
- [x] **AUTH-033** When a client creates a personal site or resets its profile, the endpoint shall require a specific current strong ETag in `If-Match`, return `428` if missing and `412` if stale, and reject wildcard or weak validators; site creation shall accept `application/json` editable fields, treating optional `description`, `icon`, or `categories` set to `null` as omitted, and return `201` with those normalized fields plus the server-issued UUID in `id` and a new ETag, and reset shall return `204` with a new ETag while retaining a generation-bearing record and migration state.
- [x] **AUTH-034** When `POST /api/profile/migrations/hide-offline-apps` is requested, the server shall accept exactly an `application/json` object with UUID `idempotencyId` and boolean `hideOfflineApps`, require a specific strong ETag in `If-Match`, return `428` if missing, and reject wildcard or weak validators. It shall atomically preserve an existing explicit preference or intentional reset, or import the submitted boolean when eligible; it shall record the outcome, check an identical replay before returning `412` for a stale ETag, reject reuse of the ID with a different body as `409`, and return `{ "outcome": "imported" | "skipped", "profile": { ... } }` with the current ETag.
- [x] **AUTH-035** When profile storage is unconfigured or unavailable, the profile API shall return `503` problem details and shall not report a successful empty read or write; when a request is invalid, oversized, has an unsupported media type, conflicts, or names an unknown site, it shall return an explicit `400`, `413`, `415`, `409`, or `404` problem respectively without exposing another account's profile existence.
- [x] **AUTH-036** When the Development-only OpenAPI document is generated, it shall describe the profile endpoints, bearer security, conditional headers, success and error responses, and profile schema without changing `/api/manifest` authorization or adding a Swagger or Scalar UI.
- [ ] **AUTH-037** Before enabling shared profile use across web and native clients for an OIDC provider, validation shall establish that the same person has a compatible issuer-plus-subject identity in the web ID token and native access token; if the values differ, the system shall keep them isolated and shall not infer equivalence from other claims.

## Live profile notifications (issue #129)

- [x] **AUTH-038** When `GET /api/profile/changes` is requested, it shall require the existing bearer-only profile policy and validated account identity, return the existing `401` bearer challenge for missing or invalid credentials, reject an invalid account identity, and return `503` when profile storage is unconfigured; a successful response shall be an account-scoped SSE stream with private no-store caching and disabled proxy buffering.
- [x] **AUTH-039** While the profile stream is open, it shall send only generic `changed` or `unavailable` invalidation events and heartbeat comments, send the current monitor state on connection, and close and release its subscription on bearer-token expiry, request cancellation, or host shutdown; it shall not put credentials in URLs, expose profile data or another account's update timing, or signal the catalog stream.
- [ ] **AUTH-040** When a client uses profile notifications, it shall subscribe before the initial profile read and re-read on connection, reconnection, and invalidation; a notification during a read shall cause another read, obsolete account or request responses shall not replace current state, and writes shall use the latest accepted strong ETag with an explicit retry after a stale precondition.
- [x] **AUTH-041** When Development OpenAPI is generated, it shall describe the profile notification stream, its bearer policy, event-stream response, and authentication and availability errors without changing the existing profile or manifest representations.
