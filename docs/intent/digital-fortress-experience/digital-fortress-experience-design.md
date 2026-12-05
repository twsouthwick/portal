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
when a remote-IP state is present. These are UI behaviors, not authorization
boundaries.

Clicking the site card attempts configured app protocols in order and opens the
site URL if those attempts fail. The separate app-launch button attempts its
configured protocol and opens the corresponding store URL if it fails. Click
frequency is stored in browser local storage. Browser detection and app launch
are implemented in `DigitalFortress.Web/ts/` and called through `IClientBrowserSession`.

### Server-backed preferences and personal sites (proposed for issue #93)

The web experience combines the caller's personal profile with the
administrator-managed catalog only at the UI boundary. Personal entries use
source-qualified identity and cannot acquire managed roles, content,
availability checks, app protocols, or Most Used counts. When the managed
catalog explicitly reports unavailable but the profile is valid, the UI
retains usable personal sites and reports the catalog failure separately;
managed sites remain unavailable. A profile-storage failure does not turn
into an empty profile or a false success.

### Browser account preference (approved under owner delegation; issue #94)

The browser uses `UserProfileService` in process with the circuit's authenticated
principal. Initial interactive loading and an explicit Refresh preference action
read the server; automatic notifications in already-open sessions are separate
work in #131. Saving uses the last read ETag and patches only this setting.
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
The journal contains an opaque hash of instance/issuer/subject, a UUID,
the original boolean, and pending/complete/abandoned state. No legacy value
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
explicit value or reset wins. Failed/uncertain writes retain the pending journal
and legacy value for a later refresh. No local legacy value is applied as though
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

### Browser personal sites (approved under owner delegation; issue #96)

One circuit-scoped `BrowserAccountProfile` holds the circuit's account-profile
snapshot, ETag, Hide offline apps preference, personal sites, and their
pending or failed operations. Sharing one snapshot keeps preference and
personal-site writes from invalidating each other's ETags. `SiteProvider`
starts the initial load, attaches the authentication-change handler, and
recomposes the presentation whenever either the profile or the managed catalog
changes. The search toolbar exposes the profile's refresh and preference
controls; it neither owns nor clears the shared state.

Personal sites stay out of `IDigitalFortressProvider` and its global snapshot.
`SiteProvider` maps each profile entry to a web-only `PersonalSiteInfo` that
keeps the server-issued UUID, name, URL, optional description, icon
(`bi bi-globe` when absent), and categories. It has no roles, usage content,
app protocols, private or internal flags, and no availability probe, so it is
treated as available. Presentation, keys, and de-duplication use a
source-qualified key (`managed:` or `personal:` plus the ID), so a managed ID
that matches a personal UUID remains a separate site, and two entries with the
same URL remain separate. Personal sites never record or read Most Used click
counts, which are keyed by managed ID only. Composition appends personal
sites after authorized managed sites. Category grouping is unchanged: exact,
case-sensitive labels, alphabetical web order, and `Other` for sites without
categories. A visible Personal label distinguishes personal cards.

The home route always renders the search toolbar, even when no site is
available. The toolbar has a Manage my sites control that opens an inline
personal-sites panel; the empty-catalog notification appears below the
toolbar. The panel lists the account's personal sites with Edit and Remove
actions and has an Add site action. Its form has labelled Name, URL,
Description, Icon, and Categories (comma-separated) fields. Before sending,
the form checks the profile's shared rules locally. Name and an absolute
`http`/`https` URL without user information are required. It shows the
specific field message next to the field and never fetches the URL. The
server-side shared validation remains authoritative. Add uses the
server-issued ID returned by the conditional create operation. Edit sends a
merge patch for that ID, with `null` removing cleared optional fields. Remove
requires an inline confirmation and then patches the site to `null`. Every
write uses the current snapshot ETag.

The form stays open with the user's input until the server confirms the write.
Validation, authentication or authorization, missing-site, size, storage, and
stale-ETag failures each show a specific message. On a stale write, the model
refetches the snapshot without applying the draft, and the user must submit
again explicitly. A storage failure clears the snapshot, so the panel shows
customization as unavailable until Refresh. A failed write is never shown as
saved. A successful write replaces the snapshot and recomposes the catalog.
The new state is visible after a reload in another browser, because every
load reads the server profile.

Profile and catalog failures are independent. When the profile cannot be
loaded, managed sites continue to render and the toolbar reports that
customization is unavailable. When the managed catalog is unavailable,
`SiteProvider` shows the catalog-unavailable alert and removes managed sites
and their launch actions. If the profile is loaded, it still renders the page
with personal sites only, under the last known instance name or `Digital
Fortress`, so the user can view and manage them. A catalog recovery
notification recomposes managed sites with the current personal entries.
Authentication changes and circuit disposal clear the shared state. Late
results from an old identity are discarded, and an open form or draft closes
when the account changes. Automatic updates for already-open sessions remain
separate work (#131). The native client is separate work (#95).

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
catalog clears previously displayed managed site data and launch actions rather than
leaving stale sites interactive; a recovery notification restores the filtered
catalog. The owner approved this design, and it is implemented. Personal sites
from a loaded account profile remain usable during catalog unavailability
(issue #96).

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
| Private/internal visibility | Filter or disable in the UI based on browser state. **[inferred]** | Enforce only on the server or expose all sites. | Observed in `SiteProvider.razor` and `SiteCard.razor`; security implications remain open. |

## Open Questions & Future Decisions

### Deferred

1. Is private-mode filtering a product requirement or only a current browser
   behavior?
2. What is the intended source and trust model for `RemoteIP`?
3. Should app launches fall back to the website, store link, or both for each
   platform?
4. What behavior should apply when local-storage or browser detection fails?
5. UI filtering, Markdown rendering, and launch interactions have no direct
   component/browser tests in the inspected test projects.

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
