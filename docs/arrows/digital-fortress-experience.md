# Arrow: Digital Fortress Experience

Interactive site discovery, browser-aware presentation, usage guidance, and
launch behavior in the web Digital Fortress.

## Work Tracking

Status, next steps, and verification gaps are tracked in GitHub Issues under
[#108](https://github.com/twsouthwick/portal/issues/108). This page is
navigation only; update it when references or spec ranges change.

## References

### HLD
- `docs/high-level-design.md` — Approach and System Design

### LLD
- `docs/intent/digital-fortress-experience/digital-fortress-experience-design.md`

### EARS
- `docs/intent/digital-fortress-experience/digital-fortress-experience-specs.md`

### Tests
- `DigitalFortress.Web.Tests/BrowserOfflinePreferenceTests.cs` and
  `DigitalFortress.Web/ts/preference-migration.test.mjs` — account-backed
  preference, conditional-save failures, scoped legacy migration and retries
  (UX-024, UX-028).
- `DigitalFortress.Web.Tests/BrowserPersonalSitesTests.cs` — browser personal-site
  CRUD, validation, conflicts, shared ETags, scope isolation, and concurrent
  profile updates (UX-025, UX-027, UX-029, UX-031–UX-035); source-qualified
  composition and live renderer behavior are in
  `DigitalFortressExperienceTests.cs` (UX-020, UX-027, UX-030–UX-035).
- `DigitalFortress.Web.Tests/DigitalFortressExperienceTests.cs` — static component rendering
  regression for card height and heading markup (UX-009, UX-011), version
  metadata stripping, the signed-out version footer (UX-012), and category
  rendering, selection/Back, and filtered membership events (UX-013), the brand
  mark and anonymously served icon/manifest assets (UX-014), and offline cards,
  card and usage-modal launch controls, toolbar placement, and filter
  persistence and restoration (UX-015–016), live catalog invalidation of open
  usage dialogs (UX-021), and adaptive category or all-sites browsing with its
  remembered preference (UX-022–023).
- `DigitalFortress.Web.Tests/SiteUsageTests.cs` — account Most Used counts,
  batched retries, and clearing (UX-036–UX-039).
- No browser automation tests cover viewport sizing or computed layout.
- Related server test: `DigitalFortress.Web.Tests/AuthenticationTests.cs`

### Code
- `DigitalFortress.Web/Components/`
- `DigitalFortress.Web/Services/BrowserPersonalSites.cs`,
  `BrowserOfflinePreference.cs`, `BrowserProfileObserver.cs`,
  `PersonalSiteDraft.cs`, `BrowserProfileSnapshots.cs`, `BrowserSiteUsage.cs`
- `DigitalFortress.Web/Browser/`
- `DigitalFortress.Web/ts/`
- `DigitalFortress.Web/css/`
- `DigitalFortress.Web/sites/site1/usage.md`

## Architecture

**Purpose:** Let authenticated users search, group, inspect, and launch the
sites made available by the catalog.

**Key components:** Interactive Blazor routes and layout; site provider/filter;
search, grouping, and card components; Markdown usage modal; browser-session
abstraction; TypeScript launch, detection, and storage modules.

## Spec Coverage

| Category | Spec IDs |
|---|---|
| Discovery, browser filtering, launch, usage | UX-001, UX-002, UX-003, UX-004, UX-005, UX-006, UX-007, UX-008 |
| Card layout, header sizing, typography | UX-009, UX-010, UX-011 |
| Version footer | UX-012 |
| Brand mark and icons | UX-014 |
| Category-first navigation | UX-013 |
| Adaptive browsing layout and preference | UX-022, UX-023 |
| Offline cards and persisted filtering | UX-015, UX-016 |
| Live catalog presentation | UX-018, UX-019, UX-020, UX-021 |
| Server-backed preferences and personal sites | UX-024–UX-035 |
| Account Most Used counts | UX-036–UX-040 |
| Settings-based personal-site management | UX-041 |

## Key Findings

1. `SiteProvider` filters by roles, private browsing state, and platform
   (`DigitalFortress.Web/Components/SiteProvider.razor:61-98`).
2. Internal-site disabling depends on a remote-IP cascading value and is
   presentation behavior (`DigitalFortress.Web/Components/SiteCard.razor:43-56`).
3. App protocol attempts, store fallback, and site navigation are implemented
   in the site launcher/browser abstraction; no direct UI test was found.
4. Fluent UI v5 cards require explicit row filling; header height is automatic,
   and category/site headings use the supported text component. The repair
   preserves grid breakpoints and its 24px gap.
5. Offline cards stay visible with muted styling and an Offline label. Launch
   actions are disabled while guides remain available. Hide offline apps is
   applied with search before category/frequency views and saved to the account.
