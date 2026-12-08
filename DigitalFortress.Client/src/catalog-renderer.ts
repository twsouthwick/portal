import DOMPurify from 'dompurify';
import { marked } from 'marked';
import { allSites, appsFor, badges, categoryTone, groupSites, iconClass, isHttpsUrl, isWebUrl, usesCategories } from './sites.ts';
import type { PlatformApp } from './sites.ts';
import type { Manifest, SessionView, Site, SiteApp } from './types.ts';
import type { ExternalKind } from './native-host.ts';
import { h } from './dom.ts';

interface CatalogRendererOptions {
  siteGroups: HTMLElement;
  detailsPanel: HTMLElement;
  appChooser: HTMLElement;
  getView(): SessionView;
  getSites(): Site[];
  getBrowsePreference(): string;
  getPlatform(): string;
  getSelectedCategory(): string | null;
  setSelectedCategory(category: string | null): void;
  getOpenSiteId(): string | null;
  setOpenSiteId(siteId: string | null): void;
  getPendingSiteId(): string | null;
  closeAppChooser(options?: { returnFocus?: boolean }): void;
  restoreLaunchFocus(siteId: string | null): void;
  launchSite(siteId: string): void;
  showCategory(category: string): void;
  hideCategory(): void;
  showDetails(siteId: string, card: HTMLElement): void;
  hideDetails(): void;
  openExternal(url: string, kind: ExternalKind, site?: Site): void;
  openSiteInApp(siteId: string): void;
  openRegisteredApp(siteId: string, app: SiteApp): void;
}

export function createCatalogRenderer(options: CatalogRendererOptions) {
  const icon = (site: Site, extra = '') =>
    h('i', { class: `${iconClass(site.icon)} ${extra}`.trim(), 'aria-hidden': 'true' });
  const badgeList = (site: Site) => {
    const labels = badges(site);
    return labels.length
      ? h('span', { class: 'badges' }, labels.map(label =>
        h('span', { class: `badge badge-${label.toLowerCase()}` }, label)))
      : null;
  };

  function renderGrid() {
    const chooserFocusSiteId = options.appChooser.hidden ? null : options.getPendingSiteId();
    if (chooserFocusSiteId !== null) options.closeAppChooser({ returnFocus: false });
    const view = options.getView();
    const manifest: Manifest | null | undefined = view.manifest;
    const sites = options.getSites();
    const groups = groupSites(sites);
    const categoryLayout = usesCategories(sites, options.getBrowsePreference());
    const selectedCategory = options.getSelectedCategory();
    const selected = categoryLayout ? groups.find(group => group.category === selectedCategory) : undefined;
    if (!selected) options.setSelectedCategory(null);
    const openable = categoryLayout
      ? selected?.sites ?? (options.getBrowsePreference() === 'automatic' ? sites : undefined)
      : sites;
    const openSiteId = options.getOpenSiteId();
    if (openSiteId !== null && !openable?.some(site => site.id === openSiteId)) options.setOpenSiteId(null);
    if (!manifest && !sites.length) {
      options.siteGroups.replaceChildren(h('p', { class: 'empty-state' },
        view.status === 'refreshing' ? 'Loading your sites…'
          : view.status === 'unavailable' ? 'Your Digital Fortress is temporarily unavailable. Your sites will return when it recovers.'
            : "Your sites couldn't be loaded yet."));
      if (chooserFocusSiteId !== null) options.restoreLaunchFocus(chooserFocusSiteId);
      return;
    }
    if (!sites.length) {
      options.siteGroups.replaceChildren(h('p', { class: 'empty-state' }, 'No sites are available to you yet.'));
      if (chooserFocusSiteId !== null) options.restoreLaunchFocus(chooserFocusSiteId);
      return;
    }
    if (!categoryLayout) {
      options.siteGroups.replaceChildren(
        h('section', { class: 'site-group' },
          h('h2', { class: 'group-title' }, 'Sites'),
          h('ul', { class: 'site-grid', role: 'list' },
            allSites(sites).map(({ site, tone }) => siteEntry(site, tone)))));
      if (chooserFocusSiteId !== null) options.restoreLaunchFocus(chooserFocusSiteId);
      return;
    }
    if (!selected) {
      options.siteGroups.replaceChildren(
        h('section', { class: 'site-group' },
          h('h2', { class: 'group-title' }, 'Categories'),
          h('ul', { class: 'site-grid category-grid', role: 'list' }, groups.map(({ category, sites }, index) => h('li', {},
            h('button', {
              class: 'category-card',
              type: 'button',
              'data-category': category,
              'data-tone': categoryTone(index),
              onclick: () => options.showCategory(category),
            },
            h('span', { class: 'category-preview', 'aria-hidden': 'true' },
              sites.slice(0, 3).map(site => h('i', { class: iconClass(site.icon) }))),
            h('span', { class: 'site-text' },
              h('span', { class: 'site-name' }, category),
              h('span', { class: 'site-description' }, `${sites.length} ${sites.length === 1 ? 'site' : 'sites'}`)),
            h('i', { class: 'bi bi-chevron-right category-chevron', 'aria-hidden': 'true' })))))));
      if (chooserFocusSiteId !== null) options.restoreLaunchFocus(chooserFocusSiteId);
      return;
    }
    const tone = categoryTone(groups.indexOf(selected));
    options.siteGroups.replaceChildren(
      h('section', { class: 'site-group', 'data-tone': tone },
        h('button', { id: 'categories-back', class: 'back-button', type: 'button', onclick: options.hideCategory },
          h('i', { class: 'bi bi-arrow-left', 'aria-hidden': 'true' }), 'Back to categories'),
        h('h2', { class: 'group-title' }, selected.category),
        h('ul', { class: 'site-grid', role: 'list' }, selected.sites.map(site => siteEntry(site, tone)))),
    );
    if (chooserFocusSiteId !== null) options.restoreLaunchFocus(chooserFocusSiteId);
  }

  function siteEntry(site: Site, tone: string | undefined) {
    return h('li', { class: 'site-entry' },
      h('button', {
        class: 'site-card',
        type: 'button',
        'data-site-id': site.id,
        'data-tone': tone,
        'data-available': String(site.isAvailable !== false),
        'aria-label': `Launch ${site.name}`,
        disabled: site.isAvailable === false,
        onclick: () => options.launchSite(site.id),
      },
      h('span', { class: 'site-icon' }, icon(site)),
      h('span', { class: 'site-text' },
        h('span', { class: 'site-name' }, site.name),
        site.description ? h('span', { class: 'site-description' }, site.description) : null),
      badgeList(site)),
      h('button', {
        class: 'site-details-action',
        type: 'button',
        'data-site-id': site.id,
        'aria-label': `View details for ${site.name}`,
        onclick: (event: Event & { currentTarget: HTMLElement }) => options.showDetails(site.id, event.currentTarget),
      }, 'Details'));
  }

  function instructions(markdown: string) {
    const container = h('div', { class: 'instructions' });
    container.innerHTML = DOMPurify.sanitize(marked.parse(markdown, { async: false }));
    container.addEventListener('click', event => {
      const link = (event.target as Element | null)?.closest?.('a');
      if (!link) return;
      event.preventDefault();
      const href = link.getAttribute('href');
      if (isWebUrl(href)) options.openExternal(href, 'web');
    });
    return container;
  }

  function detailsTone() {
    const sites = options.getSites();
    if (!usesCategories(sites, options.getBrowsePreference())) {
      return allSites(sites).find(({ site }) => site.id === options.getOpenSiteId())?.tone ?? null;
    }
    const groups = groupSites(sites);
    const index = groups.findIndex(group => group.category === options.getSelectedCategory());
    return index < 0 ? null : categoryTone(index);
  }

  function renderDetails() {
    const site = options.getSites().find(candidate => candidate.id === options.getOpenSiteId());
    if (!site) {
      options.setOpenSiteId(null);
      options.detailsPanel.hidden = true;
      return false;
    }
    const apps: PlatformApp[] = appsFor(site.apps, options.getPlatform());
    options.detailsPanel.replaceChildren(
      h('button', { id: 'details-back', class: 'back-button', type: 'button', onclick: options.hideDetails },
        h('i', { class: 'bi bi-arrow-left', 'aria-hidden': 'true' }), 'Back'),
      h('div', { class: 'details-card', 'data-tone': detailsTone() },
        h('div', { class: 'details-header' },
          h('span', { class: 'site-icon site-icon-large' }, icon(site)),
          h('div', { class: 'details-title' },
            h('h2', { id: 'details-name' }, site.name),
            badgeList(site))),
        site.description ? h('p', { class: 'details-description' }, site.description) : null,
        h('div', { class: 'details-actions' },
          isWebUrl(site.url)
            ? h('button', {
              class: 'primary-button details-open',
              type: 'button',
              disabled: site.isAvailable === false,
              onclick: () => options.openExternal(site.url!, 'web', site),
            }, 'Open site', h('i', { class: 'bi bi-box-arrow-up-right', 'aria-hidden': 'true' }))
            : null,
          isHttpsUrl(site.url)
            ? h('button', {
              class: 'secondary-button details-open-in-app',
              type: 'button',
              disabled: site.isAvailable === false,
              onclick: () => options.openSiteInApp(site.id),
            }, 'Open in app', h('i', { class: 'bi bi-window', 'aria-hidden': 'true' }))
            : null),
        apps.length ? h('section', { class: 'details-section' },
          h('h3', {}, 'Apps'),
          h('ul', { class: 'app-list', role: 'list' }, apps.map(app => h('li', { class: 'app-row' },
            h('span', { class: 'app-name' }, app.name),
            h('span', { class: 'app-actions' },
              app.launch ? h('button', {
                class: 'chip-button',
                type: 'button',
                disabled: site.isAvailable === false,
                onclick: () => options.openRegisteredApp(site.id, app),
              }, 'Open') : null,
              app.storeUrl ? h('button', {
                class: 'chip-button',
                type: 'button',
                onclick: () => options.openExternal(app.storeUrl!, 'web'),
              }, 'Get app') : null))))) : null,
        site.usageInstructions ? h('section', { class: 'details-section' },
          h('h3', {}, 'How to use'),
          instructions(site.usageInstructions)) : null),
    );
    options.detailsPanel.hidden = false;
    return true;
  }

  return { renderGrid, renderDetails };
}
