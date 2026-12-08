---
parent: high-level-design
prefix: UX
---
# Digital Fortress Experience

## Context and Design Philosophy

The web experience presents the composed site catalog through an interactive
Blazor Server UI. Browser capabilities affect which site and app options are
shown. Browser and JavaScript interop are isolated behind browser-session
interfaces; the components do not own provider source configuration.

## Discovery and Navigation

The home page renders the site grid. Users can search, switch view modes, and
group/order sites by the available categories and usage frequency. Cards
display site metadata and may open usage instructions in a Markdown modal.
Main layout provides the Digital Fortress header and logout action.

### Category-first navigation (owner-approved 2026-11-28)

Initial catalog browsing shows category buttons and site counts instead of
all site cards. Selecting a category shows only that category's sites, with
a Back to categories action. Categories keep the web Digital Fortress's alphabetical
ordering; uncategorized sites use the visible name `Other`. A site belonging
to multiple categories remains available in each. Search continues to filter
the catalog and counts; a category removed by filtering returns navigation to
the category chooser. Keyboard focus follows navigation and returns to the
activating category. Existing card launch and usage-modal behavior is unchanged.

The 2026-12-04 adaptive browsing decision below supersedes the fixed
Categories initial view.

### Adaptive category browsing (owner-approved 2026-12-04; issue #136)

Small catalogs open sites directly; larger catalogs keep category browsing.
The header's single View by list offers Automatic, Categories, All sites, and
Most Used. Automatic, Categories, and All sites are the browsing preference.
The preference is stored in browser-local storage. Automatic applies when no
valid preference is saved. Most Used remains a per-visit choice and is not
remembered; each visit starts from the saved browsing preference.

Automatic counts distinct visible sites after role, private-browser, and
Hide offline apps filtering, but before text search. The web shows internal
sites disabled instead of hiding them, so they count. Automatic shows category
browsing when more than eight sites remain. Otherwise it shows all sites.
Search does not switch the layout. Categories always uses category browsing.
All sites always shows the flat view.

The flat view shows each visible site once, ordered alphabetically by name,
under a `Sites` heading. Its cards have the same launch and usage actions.
When the effective layout changes from category browsing to the flat view, the
category selection is discarded. Focus moves to the View by control, or stays
there if it started the change. When the layout changes to category browsing,
the category chooser is shown. Search, membership, and the remaining category
selection rules are unchanged. The View by list remains available when the
catalog is empty.

### Owner-approved layout restoration

The Fluent UI v5 migration preserves the existing responsive grid and its
24px inter-card gap, rather than introducing a new layout. Cards fill their
grid row (at least 250px high), with launch actions at the bottom; longer
content can increase the row height without clipping. The header sizes to its
contents so its title, view selector, and sign-out action remain visible,
including when they stack on narrow screens. Category and site headings use
the v5 text component to retain a visual hierarchy above body descriptions.

The deployed regression was confirmed in the browser: v5 cards use
`height: fit-content` inside 250px wrappers, while the layout header defaults
to a 44px row and the old label `Typo` parameter is no longer supported.
Responsive column counts and the grid gap were working and are not changed.

### Version footer (owner-approved 2026-11-28)

Both the signed-in main layout and the signed-out layout end with a footer
showing `Version {version}`. The version is DigitalFortress.Web's MinVer SemVer: the
assembly informational version with any `+` build metadata (such as the
commit SHA appended by the .NET SDK) removed. A single `DigitalFortressVersion`
service supplies the value so the footer and the manifest `Digital-Fortress-Version`
header (AUTH-023) always agree. Local unversioned builds show MinVer's
default pre-release version rather than hiding the footer.

**[owner-approved 2026-11-28]** Both layouts reserve a non-scrolling footer
row inside a viewport-height shell. The main content scrolls independently,
so the version remains visible even with a large catalog or long signed-out
content. The footer can wrap and respects mobile safe-area insets without
covering the content.

### Brand mark and icons (owner-selected 2026-11-30)

The web service uses the native client's concentric-walls mark (CLIENT-057)
so the browser, home screen, and installed client look the same. The client's
`DigitalFortress.Client/src-tauri/icon-source/app-icon.svg` is the single
source. `DigitalFortress.Web/wwwroot` holds a byte-identical `icon.svg` and
PNG renders generated from it, and a test keeps the copy in sync.

- **Favicon.** The page head links `icon.svg` (SVG favicon) and
  `favicon.png` (PNG fallback). `/favicon.png` keeps its path because the
  Kubernetes readiness probe requests it.
- **Header.** The main layout header shows the mark, without a background
  change for dark mode, before the instance name and description. The mark
  is decorative (`aria-hidden`), because the title text already names the
  instance. The signed-out layout has no header and only gets the favicon.
- **Home screen.** The head links a 180px `apple-touch-icon.png` and a
  `manifest.webmanifest` naming `Digital Fortress`, with 192px and 512px
  icons and a 512px maskable icon whose mark fits the maskable safe zone.
  The manifest uses `display: browser`, so launching from the home screen
  opens a normal browser tab and app-protocol launch, private-mode detection,
  and sign-in behave as they do today. It adds no service worker or offline
  support.

All of these are static assets, which are already served anonymously, so they
load on signed-out pages as well.

## Browser-Aware Presentation and Launch

### Offline apps (owner-approved 2026-11-30)

The web catalog retains offline apps. A muted/grayscale card and visible
`Offline` label distinguish them without color alone. Card clicks and site/app
launch buttons, including those in the usage guide, do nothing while offline;
usage guides remain accessible.
Existing private/internal behavior and role filtering still apply.

Below search and above the catalog, a compact, right-aligned toolbar contains
the labeled `Hide offline apps` Fluent switch, using the existing theme's
surface and border. Its thumb position reflects the switch state. It fits
narrow screens without horizontal overflow. The switch is off when no preference
exists, and remembers the user's choice
in the authenticated account profile. Filtering happens before
category counts, category membership, search, and Most Used; switching it off
restores offline apps without a catalog reload. Empty filtered views leave the
switch reachable. Profile and migration errors are visible as described below.
Availability reflects the current catalog load, not a
background URL probe.

`SiteProvider` obtains browser information after first render, filters private
sites based on incognito detection, filters app-store options by platform, and
provides site/browser state to descendants. `SiteCard` disables internal sites
when a remote-IP state is present. The owner approved this behavior (issue
#116): private sites appear only in private browsing, and internal sites remain
visible but cannot launch from a remote connection. These are UI behaviors, not
authorization boundaries; content and manifest endpoints authorize by roles
alone (AUTH-004, AUTH-011).

Clicking the site card attempts configured app protocols in order and opens the
site URL if those attempts fail. The separate app-launch button attempts its
configured protocol and opens the corresponding store URL if it fails. Most
Used launch counts are synchronized to the signed-in account (see Account Most
Used synchronization). Browser detection and app launch
are implemented in `DigitalFortress.Web/ts/` and called through `IClientBrowserSession`.

Browser module imports and new-tab launches log JavaScript exceptions and
rethrow them to the caller; they do not turn a failed operation into success.
Preference toolbar event handlers rely on Blazor's event rendering and the
preference model's change notifications, including asynchronous loading and
completion, rather than issuing duplicate renders.

### Browser personal sites (approved under owner delegation; issue #96)

The web experience combines the caller's personal profile with the
administrator-managed catalog only at the UI boundary. Personal entries use
source-qualified identity and cannot acquire managed roles, content,
availability checks, app protocols, or Most Used counts. When the managed
catalog explicitly reports unavailable but the profile is valid, the UI
retains usable personal sites and reports the catalog failure separately;
managed sites remain unavailable. A profile-storage failure does not turn
into an empty profile or a false success.

A circuit-scoped `BrowserPersonalSites` model reads the profile through
`UserProfileService` with the circuit's authenticated principal and projects
its `sites` map into `SiteInfo` entries with `Source = Personal`, the
server-issued UUID as `Id`, `bi bi-globe` when no icon is set, and
`IsAvailable = true` because personal sites have no availability signal. They
have no roles, content, usage guide, app protocols, private/internal flags, or
click tracking. `SiteInfo.Source` defaults to `Managed`, is not read from
manifests, and is part of every web identity comparison, so a personal UUID
and a managed ID with the same text remain distinct cards. Personal data is
never written into the shared provider snapshot.

`SiteProvider` owns composition per circuit. It loads the managed catalog and
the personal model independently, applies role, private-browser, and platform
filtering only to managed sites, and cascades managed plus personal entries.
Live managed-catalog changes recompose with the current personal entries, and
personal-site changes recompose with the last managed result. When the managed
catalog is unavailable, managed sites and their launch actions are removed. If
the profile is loaded, the layout and personal sites stay usable below a
managed-catalog-unavailable alert; otherwise the existing full unavailable
state is shown. Authentication changes clear personal entries before reloading
the new account and discard late results for the old account.

The home page presents personal sites only as part of the existing category,
search, and site-card views; it does not have a separate Personal sites section
or editing controls. A header **Settings** link opens `/settings`, which
contains the Personal sites manager whether or not any sites are visible. The
manager has a labeled form (name, URL, description, Bootstrap icon class, and
comma-separated categories), a list of personal sites with Edit and Delete
actions, Delete confirmation, and a Refresh personal sites action. The form
checks required name, absolute HTTP(S) URL without user information, icon
pattern, and limits before submitting; the server remains authoritative and its
validation, authentication, and storage errors are shown with the draft kept.
Creates use the conditional `POST` and edits/deletes use a site-scoped merge
patch with the current ETag. A stale (`412`) or missing (`404`) write keeps the
draft, refreshes the list and validator, and asks the user to review and save
again, so nothing is silently overwritten. Successful profile writes from the
personal-site model and the Hide offline apps preference publish the new
snapshot within the circuit so the other model adopts its ETag when it has no
pending edit, avoiding self-inflicted conflicts. Native personal sites are
specified separately; whole-profile reset (UX-026) is separate.

### Browser account preference (approved under owner delegation; issue #94)

The browser uses `UserProfileService` in process with the circuit's authenticated
principal. Initial interactive loading and an explicit Refresh preference action
read the server, and account-scoped notifications refresh already-open sessions
as described below. Saving uses the last read ETag and patches only this setting.
A stale save refetches the validator but preserves the visibly unsaved draft;
the user must retry explicitly rather than overwriting another session silently.
Loading and unavailable states disable edits. Refresh discards an unsaved draft.
Authentication changes clear the component's account state immediately, and
results from operations started for an old identity are discarded.

The server profile is authoritative for Hide offline apps when it contains an
explicit value, including `false`. The existing browser-local
`hideOfflineApps` value is considered only for the one-time migration. The
migration is attempted at most once per local browser store, not reused after
the user switches account or Digital Fortress instance. The UI explains that
the legacy key is not account-scoped and can belong to a prior user. A local
migration marker records pending, complete, or safely skipped state; the
legacy value is retained until the server confirms import or a safe skip.
The browser uses a failure-aware migration journal separate from the old
fallback-returning storage helpers. Missing, boolean true, boolean false,
malformed JSON/nonboolean values, and storage errors remain distinct. A Web
Locks exclusive critical section claims the journal across tabs; browsers
without this capability report migration unavailable instead of guessing.
The journal contains an opaque hash of instance/issuer/subject, a separate
opaque issuer/subject account hash, a UUID, the original boolean, and
pending/complete/abandoned state. Before loading the profile, the client
abandons a pending journal owned by a different account, so an identity change
is honored even when the new account's profile cannot load. No legacy value
means no import and no terminal marker. Invalid reads never create a marker.
The client uses the persisted idempotency ID with the shared service operation
behind `POST /api/profile/migrations/hide-offline-apps`; an uncertain request can be
retried with the same ID only for its original account and instance. After a
confirmed import or skip, the client records a terminal local migration marker
before removing the legacy key. Cleanup failures remain visible
and can be retried without another import. Switching account or instance while
a request is pending atomically abandons that local migration without erasing
the value, so it is never sent to the new account. On migration conflict the
browser refetches and retries once with the original operation ID; the server's
explicit value or reset wins and is shown even if the retry fails. Failed/uncertain
writes retain the pending journal and legacy value for a later refresh; a
profile-storage failure during migration also disables editing like a failed load. No local legacy value is applied as though
it were saved to the account.

Preference changes and personal-site create/edit/remove operations require a
connected profile service and use the current profile ETag. While the profile
service is unavailable, the UI keeps managed-catalog and sign-in behavior
usable, presents customization as unavailable, and does not report unsaved
changes as persisted. Personal-site forms use the profile's shared name, URL,
icon, description, category, and size validation. Existing web category
ordering stays alphabetical; uncategorized personal sites use `Other`.
Personal and managed sites whose category labels match exactly, including
case, share a group; case variants remain distinct to preserve current
behavior.

### Live browser profile updates (approved under owner delegation; issue #131)

Each interactive circuit subscribes through `UserProfileService` with its
authenticated principal before any initial profile read. The existing
account-scoped in-process subscription carries invalidations only; no browser
bearer token, polling, or second notification infrastructure is introduced.
The initial read and each changed or recovered notification read the complete
profile. The bounded subscription coalesces bursts, and a notification during
a read causes a later read. Reads overtaken by a newer accepted read or local
write are discarded and retried. A successful write response overtaken by an
accepted snapshot is also followed by a fresh read; if that read fails, the
confirmed write is reported separately from the unavailable current profile.
Opaque ETags are never treated as ordered versions. Account changes, sign-out,
instance changes, and circuit disposal retire the subscription and make its
delayed reads and notifications inert.

Accepted snapshots update the circuit's existing personal-site and preference
models on the Blazor renderer. Personal entries are recomposed with the current
filtered managed catalog, never stored in its shared snapshot. Search, category
membership and selection, Most Used, and Hide offline apps are recalculated
without losing navigation that remains valid. A usage dialog whose actions
could become stale closes when profile state changes, as it does for managed
catalog changes.

An automatic refresh keeps personal-site drafts and failed preference edits.
Each pending edit or delete retains the ETag from when it began, even if a
newer profile is displayed. A stale conditional save reports the conflict,
refreshes the profile and validator, and requires another explicit save; it
never silently reapplies the draft. If a remotely deleted site is being
edited, its input is retained and the user is told before it can be added
again. A delete confirmation for a site already removed elsewhere is closed.
Manual preference refresh retains its existing discard-draft behavior.

Monitoring unavailability is visible and does not itself imply that profile
storage or the managed catalog failed. Profile-read failures and recovery are
shown separately from managed-catalog failures and recovery: a valid profile
remains usable when managed synchronization fails, while profile failure never
hides an available managed catalog.

### Account Most Used synchronization (approved under owner delegation; issue #126)

Most Used counts belong to the signed-in account and the configured instance,
not to one browser. The circuit-scoped `BrowserSiteUsage` model replaces the
former browser-local click tracker. Launch tracking is recorded synchronously in
memory and never awaited before a launch: a card or launcher click starts the
app or URL even when usage storage is slow, unavailable, or unconfigured.
Counts use source-qualified keys, `managed:<id>` and `personal:<id>`, so a
personal UUID can never receive or share a managed site's count. This increment
records managed sites only (personal sites remain untracked, matching UX-025);
the `personal:` namespace reserves room for later personal or native tracking.
Same-URL sites with different identities have separate counts.

Launches accumulate as pending increments. About three seconds after the first
pending launch, the model sends one batch with a fresh version 7 UUID to the server usage
service. Only one batch is in flight per circuit. A failed or uncertain batch is
retried with the same UUID and increments, with backoff capped at one minute,
so a retry after a lost response cannot double count. New launches during a
retry wait in the next batch. A batch the service rejects as invalid or as a
possible evicted replay is dropped. Usage reads, batch saves, and clears run
one at a time so a late response cannot restore cleared or stale counts. The displayed count is the last server count plus
in-flight and pending increments. While a batch is unsynchronized because of an
error, the Most Used view shows that the counts are not yet saved; launches
remain enabled. When the circuit ends, the model waits for an in-flight batch and then makes
one best-effort flush;
launches that cannot be saved after the circuit ends are lost, which is an
accepted limitation of a server-side circuit. There are no live usage
notifications: counts are read when the account loads and when Most Used is
shown, so another browser's launches appear on the next view or refresh.

The model is scoped to the account and instance used for profile storage. An
account or instance change, or a sign-out, immediately discards counts,
pending increments, and in-flight results from the previous scope; late results
cannot alter the new scope. Unconfigured or denied storage discards pending increments, while a transient
load failure keeps them for retry and opening Most Used again reloads. If usage
storage is unavailable or unconfigured, or the identity lacks a unique issuer
and subject, the Most Used view explains
that counts cannot be loaded or saved and continues to sort by the counts it
has. Logs never contain site URLs or count keys.

The Most Used view offers **Clear Most Used** with an explicit confirmation.
Clearing waits for an in-flight save, then removes the account's stored
counts and pending increments, so an earlier batch cannot restore them. Counts are retained until
cleared. Counts for sites that were removed from the catalog are retained but
ignored, and reappear if the same site ID returns. Resetting the profile does
not clear usage.

#### No legacy import

Before account sync, each browser stored counts under the local-storage key
`digitalFortress:site-clicks` without an owner. Those counts are not imported or
migrated (owner decision for issue #126): Most Used starts fresh for each
account, and the legacy key is ignored. This avoids attributing a shared
browser's history to an account and removes the migration journal and import
contract entirely.

## Live Catalog Presentation (owner-approved design, 2026-11-30)

The owner selected live web updates backed by the server's Kubernetes snapshot
and `IChangeToken` contract. `SiteProvider` subscribes with `ChangeToken.OnChange`
before its initial catalog read and disposes the registration with the
component. Notifications marshal onto the Blazor renderer with `InvokeAsync`;
no additional browser polling or browser-to-Kubernetes connection is added.

Each update reads the latest complete catalog and reapplies current
authentication, private-browser, and platform filtering. Browser detection
remains initialization work, not a side effect of every catalog update.
Existing category/search selection is retained while valid and otherwise
returns to a valid parent using existing navigation behavior. Initial loading
and synchronization failures have explicit visible states. An unavailable
catalog clears previously displayed managed site data and launch actions rather
than leaving stale sites interactive; a recovery notification restores the
filtered catalog. The owner approved this design, and it is implemented. Issue
#96 revises the unavailable state to distinguish sources: a loaded personal
profile keeps personal sites usable under a managed-catalog alert, and a profile
failure does not hide the managed catalog.

An open usage dialog is also closed on any catalog change. The dialog is
rendered outside the `SiteProvider` subtree, so it cannot safely inherit the
newly filtered catalog; closing it prevents stale instructions or launch
actions from surviving removal, authorization changes, availability changes,
or synchronization failure. The user can reopen the guide from the refreshed
catalog.

## Decisions & Alternatives

| Decision | Current approach | Alternatives considered | Rationale |
|---|---|---|---|
| Rendering model | Interactive Server Blazor components. **[inferred]** | Static pages or client-side SPA. | Configured in `DigitalFortress.Web/Program.cs` and component routes. |
| Browser boundary | Components consume `IClientBrowserSession`; TypeScript is bundled separately. **[inferred]** | Direct JS calls from each component. | Existing interface isolates JS interop (`DigitalFortress.Web/Browser/`). |
| Version display | Footer in every layout with MinVer SemVer, build metadata removed. **[owner-selected 2026-11-28]** | Signed-in layout only; SemVer plus commit SHA. | Owner chose SemVer only, shown on both main and signed-out pages. |
| Brand icons | Reuse the client's concentric-walls SVG for the favicon, header mark, apple-touch icon, and a `display: browser` web manifest. **[owner-selected 2026-11-30]** | Keep the existing favicon; a separate web mark; a standalone PWA. | The owner wants one abstract mark across the client and web service. `display: browser` adds home-screen icons without changing how launches behave. |
| Category browsing | View by offers Automatic, Categories, All sites, and Most Used. Automatic uses categories only for more than eight visible sites. Only the first three choices are remembered in browser-local storage. **[owner-selected 2026-12-04]** | A separate toolbar control; also remembering Most Used; always starting in Categories. | Small catalogs no longer need an extra step. A single control keeps the header compact and preserves the Most Used choice. |
| Most Used storage | A separate account-private usage resource and batched writes with UUID idempotency; counts start fresh with no legacy import. **[owner decision for issue #126]** | Counts inside the profile resource; one write per launch; automatic or opt-in legacy import; keeping counts browser-local. | A separate resource keeps profile validators, conflicts, and #129 notifications unaffected. Batching bounds writes, and UUIDs make retries safe. The owner chose to start fresh rather than migrate browser-local counts. |
| Private/internal visibility | Hide private sites outside private browsing; show internal sites disabled for remote connections. **[owner-approved; issue #116]** | Show all sites with badges; match the native private-mode toggle and CIDR detection; enforce on the server. | Keeps private sites out of everyday views and explains why internal sites cannot launch remotely. Roles remain the access boundary (`SiteProvider.razor`, `SiteCard.razor`). |

## Open Questions & Future Decisions

### Deferred

1. What is the intended source and trust model for `RemoteIP`?
2. Should app launches fall back to the website, store link, or both for each
   platform?
3. What behavior should apply when local-storage or browser detection fails?
4. Markdown rendering and launch interactions have no direct component/browser
   tests in the inspected test projects.

## References

- HLD: `docs/high-level-design.md` — Approach and System Design
- EARS: `docs/intent/digital-fortress-experience/digital-fortress-experience-specs.md`
- UI components: `DigitalFortress.Web/Components/`
- Browser abstractions: `DigitalFortress.Web/Browser/`
- Browser modules and styles: `DigitalFortress.Web/ts/`, `DigitalFortress.Web/css/`,
  `DigitalFortress.Web/webpack.config.js`, `DigitalFortress.Web/tsconfig.json`,
  `DigitalFortress.Web/package.json`
- Usage example: `DigitalFortress.Web/sites/site1/usage.md`
- Related access policy: `docs/intent/identity-and-access/identity-and-access-design.md`
