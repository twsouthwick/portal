# Digital Fortress - Intranet Digital Fortress System

A Blazor-based intranet Digital Fortress built with .NET 11 and Aspire. Digital Fortress brings
multiple subsites together with OpenID Connect authentication and role-based
access control.

## Features

- **Role-based access control** for subsites and their static content
- **OpenID Connect authentication** with an identity provider
- **Static content** served alongside each subsite
- **Markdown usage guides** for subsites
- **App protocol launching** with app-store fallbacks
- **Native catalog launch** to platform-matched apps; sites without a matching
  app open HTTPS in the isolated viewer or HTTP in the system browser, with
  separate Details and usage-guide access
- **Web private mode detection** to show private sites only in incognito mode
- **Native private mode** reveals otherwise-visible private sites after five
  taps on the header brand mark (or Ctrl+Shift+P on desktop). Click **Private**
  on the bottom header divider to leave the mode and close all website tabs
  without clearing their sign-in cookies. On Android, private mode conceals
  the whole app in the system Recent apps preview. Android 13+ adds no
  screenshot or recording restriction; Android 7–12 also restricts them
  while private mode is protected.
- **Native home-network visibility** for internal sites
- **Category-first browsing** in native apps and the web digital fortress: select a
  category to see its sites, then return with Back to categories
- **Always-visible version footer** in the web digital fortress; native apps
  show versions on their Settings page
- **Native embedded-site frame** showing Back, the site name, and the page title;
  Back follows site history before returning to Digital Fortress. Home resets
  site history to the entry page; on Android, Back during Home loading returns
  to Digital Fortress.
  Refresh beside Home reloads the current page without clearing history or
  cookies; Android also supports pulling down to refresh at the top of the page.
- **Native website tabs** on Android, Windows, and Linux: keep multiple websites
  open in the same app window, use the grid button in the viewer or catalog
  to open a tab overview, resume a website, close one tab, or immediately
  **Close all**. Opening a site again resumes its existing tab. Catalog and
  Back at the start of history keep tabs open; Close removes only the selected
  tab. Closing the final tab or Close all returns to the catalog without
  clearing website cookies. After restart, encrypted account-scoped tabs reopen
  at their current entry pages once the catalog and profile are validated;
  previous page/history state is not restored. Sign-out clears tabs and cookies.

## Getting started

1. Create a sites directory or ZIP file with a root `manifest.json`.
2. Add a directory and `manifest.json` for each subsite.
3. Optionally add a `usage.md` guide and a `content/` directory to each subsite.
4. Configure `SITE_PATH` to the directory or ZIP file.
5. Configure OIDC as described in [Authentication](#authentication).
6. Deploy Digital Fortress with Docker or the [Helm chart](chart/README.md).

See [Subsite configuration](#subsite-configuration) for manifest details. For
local development and contribution instructions, see the
[developer guide](developer.md).

## Native development builds

Successful `main` builds create versioned prereleases on the
[GitHub Releases page](https://github.com/twsouthwick/portal/releases).
Stable `vMAJOR.MINOR.PATCH` tags create immutable releases. Prerelease tags and
all release titles use the exact MinVer semantic version. Both channels include
Linux AppImages and Windows MSI installers for x86_64 and ARM64 plus a signed
Android APK containing `arm64-v8a` and `x86_64`; checksums and build
provenance accompany the assets. The Android APK is smoke-tested on an x86_64
emulator, while the ARM64 libraries are inspected but not device-tested.

The desktop packages are unsigned. Windows MSI installation uses a WebView2
download bootstrapper and needs an internet connection if WebView2 is not
already installed. Linux needs a compatible desktop, `xdg-utils` for URL
registration, and AppImage/FUSE support (or extraction); Flatpak is not provided.
Windows and Linux desktop packages register `digital-fortress://`; opening a
link launches the client without routing or acting on the URL.
Enter a Digital Fortress address and select **Connect** to check it, save the
resolved address, and open browser sign-in automatically. The client then
displays the authorized site catalog. See the [developer guide](developer.md#ci-and-contribution-checks)
for release channels, verification, provenance, and signing details.

## Authentication

Digital Fortress uses the OpenID Connect authorization code flow with PKCE. Anonymous
requests are challenged immediately, and the resulting identity is stored in
an HTTP-only application cookie.

Configure a confidential OIDC client with this redirect URI:

```text
https://<digital-fortress-host>/signin-oidc
```

The ID token must contain a `groups` claim whose values match the roles in site
manifests. The `name` claim is used as the display name.

Configure the application with:

- `Oidc__Authority`: OIDC authority, including the realm or tenant path
- `Oidc__ClientId`: confidential client identifier
- `Oidc__ClientSecret`: confidential client secret
- `Oidc__RequireHttpsMetadata`: defaults to `true`; disable only for local development

Signing out clears only the Digital Fortress application cookie and leaves the
identity-provider session active. The signed-out page provides a link to start
a new local session.

## Configuration

### Site sources

When `SITE_PATH` is set, Digital Fortress reads sites from that directory or ZIP file.
When running in Kubernetes or when a kubeconfig is present, it can also read
`DigitalFortressSite` resources from all namespaces. `DIGITAL_FORTRESS_KUBERNETES_NAMESPACE` is no
longer used.
If both sources contain the same site ID, the file entry wins. Digital Fortress name and
description come from the file source when present. If neither source is
configured, the bundled `sites` directory is used.

Kubernetes uses the in-cluster service account or the default kubeconfig. The
service account needs permission to list DigitalFortressSites cluster-wide and get
referenced ConfigMaps in their respective namespaces. The chart grants
ConfigMap access cluster-wide. Optional `podSelector.matchLabels` tracks pods
in the DigitalFortressSite's namespace. A site is online when at least one
matching pod is Running, Ready, and not terminating. Offline apps remain
visible with muted styling and an Offline label in the web and native clients;
launch actions are disabled, but usage guides and authorized static content
stay available. The **Hide offline apps** switch starts off and saves your
choice to your account on this instance in both the browser and native client.
**Refresh preference** in the browser or **Refresh** in the native client reads
the latest server setting. Open browser sessions also update automatically when
the account changes elsewhere; the native client still requires a refresh.
The browser reports when live profile updates are unavailable. Failed saves
remain unsaved and require an explicit retry. The native client
shows its encrypted cached preference as stale and read-only when disconnected.
Legacy browser and native values are automatically imported only when the
account has never set or reset the preference. Those old values are not
account-scoped and may have been left by another user. Migration failures retain
the old value and are shown for retry; pending migrations are not reused after
an account or instance switch.
Signed-in users can add, edit, and delete **personal sites** from Settings in
the browser and native apps. The same account-backed sites appear in the
existing category and app views alongside the managed catalog, with a Personal
label, and remain visible when the managed catalog is unavailable. Personal
sites have no roles, usage guides, app links, availability checks, or click
tracking. A save that fails or conflicts with another session keeps your entry
and asks you to save again; automatic updates retain an in-progress edit, and
**Refresh personal sites** (browser) or **Refresh** (native) reloads the server
copy. Disconnected native encrypted copies are labeled stale and read-only.
HTTP and HTTPS personal sites can open in the system browser, while HTTPS also
supports **Open in app** in the isolated viewer.
Sites without a selector are considered online.
Pod reads require `list` permission, supplied by the chart.
This replaces `workloadRef`; migrate existing resources and update CRD/RBAC
together. See [pod selectors](chart/README.md#pod-selectors) for an example.
Site IDs must be unique across namespaces, even for offline sites.
Once configured, Kubernetes errors are surfaced rather than silently ignored.
File manifests are loaded on first use and require a restart to refresh.

The [Helm chart](chart/README.md) installs the CRD and configures these
permissions. Digital Fortress watches these resources, their referenced
ConfigMaps, and selected pods, so open web pages and signed-in native
clients update live. While it cannot synchronize with Kubernetes, the catalog
fails closed (UI error, manifest `503`) instead of serving stale data.

### Digital Fortress manifest

Create a `manifest.json` in the root of your sites directory:

```json
{
  "name": "Family Home Digital Fortress",
  "description": "Central hub for family resources and home services",
  "homeNetworkCidrs": ["192.168.50.0/24", "fd42:1234:5678::/48"]
}
```

`homeNetworkCidrs` is an optional array of IPv4 or IPv6 CIDR strings. A
nonempty list replaces the defaults; an omitted or empty list uses
`10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`, and `fc00::/7`.
Loopback and link-local addresses are excluded by default but may be
explicitly configured. Invalid entries or a non-array value fail catalog
loading. CIDRs may include host bits, which are ignored when matching.
Kubernetes-only deployments use the defaults unless a root manifest is
supplied through `SITE_PATH`.

The native client hides internal sites unless an assigned local interface
address matches a range. VPN and virtual interfaces count too, so a match
does **not** prove that the device is on the home network or grant access;
server-side role authorization remains authoritative. The web digital fortress's
separate remote-IP behavior is unchanged.

### Subsite configuration

Each subsite requires its own directory with a `manifest.json` file:

```text
sites/
├── manifest.json
├── home-assistant/
│   ├── manifest.json
│   ├── usage.md (optional)
│   └── content/ (optional)
└── jellyfin/
    ├── manifest.json
    ├── usage.md (optional)
    └── content/ (optional)
```

Example subsite manifest:

```json
{
  "id": "audiobooks",
  "name": "Audiobookshelf",
  "description": "Audiobook and podcast library management",
  "icon": "bi bi-headphones",
  "url": "https://audiobooks.example.com",
  "apps": [
    {
      "name": "Audiobookshelf",
      "scheme": "audiobookshelf://",
      "store": "google",
      "storeId": "https://play.google.com/store/apps/details?id=com.audiobookshelf.app"
    }
  ],
  "categories": ["entertainment"],
  "roles": ["audiobookshelf"]
}
```

Manifest properties:

- `id` (required): Unique identifier matching the directory name
- `name` (required): Display name
- `description`: Brief description
- `url`: Primary HTTP or HTTPS URL for the subsite
- `apps`: Apps that can be launched for the subsite. Each app has a display
  `name`, a protocol `scheme`, a single `store` string, and a required
  `storeId` (a store URL or ID opened when the protocol launch fails). `store`
  is one of `none` (default), `apple`, `macos`, `google`, `microsoft`,
  `windows`, or `linux`, case-insensitive. Apps appear only on matching
  platforms: `apple` on iOS and macOS, `google` on Android, and `microsoft` or
  `windows` on Windows. An unknown `store`, an array, or a missing `storeId`
  makes the whole file catalog fail to load.
- `icon`: Bootstrap icon class (default: `bi bi-globe`)
- `categories`: Categories the subsite belongs to
- `roles`: Required roles for access; an empty or missing list allows any
  authenticated user
- `isPrivate`: Show the site only in private browsing mode
- `isInternal`: Disable the site for clients with a public IP address

### Usage guides and static content

Add a `usage.md` file to a subsite directory for Markdown instructions. Place
files in its `content/` subdirectory; they are served at
`/{subsite-id}/content/{path}`. For example:

```text
home-assistant/
├── manifest.json
├── usage.md
└── content/
    ├── logo.png
    └── guides/
        └── setup.pdf
```

The PDF above is available at
`https://digital-fortress.example.com/home-assistant/content/guides/setup.pdf`.

### Role-based access

Add a `roles` array to a subsite manifest to restrict access:

```json
{
  "id": "router-admin",
  "name": "Router Admin",
  "url": "https://router.example.com",
  "roles": ["admin"]
}
```

Users need at least one matching role to see the subsite or access its static
content. Empty or missing `roles` makes both public.

### Managing subsites

Add a subsite directory and its manifest under the configured sites directory,
then restart Digital Fortress to load file-based changes. No application code changes are
needed.

### Icons

The `icon` property accepts Bootstrap Icons classes. Common examples are
`bi bi-house-door`, `bi bi-camera-video`, `bi bi-film`, `bi bi-router`,
`bi bi-cloud-sun`, `bi bi-shield-check`, and `bi bi-server`. See the full
[Bootstrap Icons](https://icons.getbootstrap.com/) set.

## Deployment

Example `docker-compose.yml`:

```yaml
services:
  digital-fortress:
    image: ghcr.io/twsouthwick/digital-fortress:latest
    ports:
      - "8080:8080"
    environment:
      - SITE_PATH=/sites
    volumes:
      - ./my-sites:/sites:ro
    restart: unless-stopped
```

Authenticate Docker to GHCR before starting a private image. Configure the OIDC
settings above for the deployed Digital Fortress. Behind a TLS-terminating reverse proxy,
also set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`. For Kubernetes, see the
[deployment guide](docs/deployment.md), which covers versions, registry
access, the CRD and RBAC without Helm, file-backed deployments, Authelia and
Traefik, health checks, and migrating to `DigitalFortressSite` resources. The
[Helm chart documentation](chart/README.md) covers the chart.

Main builds publish the mutable `dev` image tag; stable `vMAJOR.MINOR.PATCH`
releases publish version, major/minor, major, and `latest` tags. No stable
release exists yet, so `latest` is not published; pin an exact main-build
version instead. The Helm chart uses its matching `appVersion` by default.
Server containers are compiled with Native AOT for Linux x86_64 and ARM64 and
use the .NET 11 Ubuntu Resolute chiseled-extra `runtime-deps` base image.

## Further documentation

- [Developer guide](developer.md): local setup, architecture, build, tests, and CI
- [Deployment guide](docs/deployment.md): operating Digital Fortress on Kubernetes
- [Helm chart](chart/README.md): Kubernetes installation and configuration
