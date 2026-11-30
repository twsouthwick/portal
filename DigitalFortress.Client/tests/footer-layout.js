// @spec CLIENT-074
export function verifyFooterAlignment() {
  const footer = document.querySelector('.app-footer');
  const content = document.querySelector('.app-content');
  const app = document.getElementById('app-version');
  const website = document.getElementById('website-version');
  if (!footer || !content || !app || !website) throw new Error('Version footer is missing.');

  const original = {
    app: app.textContent,
    website: website.textContent,
    websiteHidden: website.hidden,
    maxWidth: footer.style.maxWidth,
  };
  const check = (condition, message) => {
    if (!condition) throw new Error(message);
  };
  const lines = element => {
    const range = document.createRange();
    range.selectNodeContents(element);
    return Array.from(range.getClientRects()).filter(rect => rect.width > 0);
  };
  const aligned = (actual, expected) => Math.abs(actual - expected) <= 1;

  function verify(name, appText, websiteText, wrapped = []) {
    app.textContent = appText;
    website.textContent = websiteText;
    website.hidden = !websiteText;
    const bounds = footer.getBoundingClientRect();
    const appLines = appText ? lines(app) : [];
    const websiteLines = websiteText ? lines(website) : [];

    check(content.getBoundingClientRect().bottom <= bounds.top + 1, `${name}: footer obscures content`);
    check(bounds.bottom <= window.innerHeight + 1, `${name}: footer is outside the viewport`);
    if (appText) {
      check(appLines.length > 0, `${name}: app version is not visible`);
      check(appLines.every(line => aligned(line.left, bounds.left)), `${name}: app version is not left-aligned`);
    }
    if (websiteText) {
      check(websiteLines.length > 0, `${name}: website version is not visible`);
      check(websiteLines.every(line => aligned(line.right, bounds.right)), `${name}: website version is not right-aligned`);
      check(['none', 'normal'].includes(getComputedStyle(website, '::before').content), `${name}: unexpected separator`);
    }
    if (appText && websiteText) {
      const appBounds = app.getBoundingClientRect();
      const websiteBounds = website.getBoundingClientRect();
      check(
        appBounds.right <= websiteBounds.left + 1 || appBounds.bottom <= websiteBounds.top + 1,
        `${name}: version labels overlap`,
      );
    }
    if (wrapped.includes('app')) check(appLines.length > 1, `${name}: app version did not wrap`);
    if (wrapped.includes('website')) check(websiteLines.length > 1, `${name}: website version did not wrap`);
  }

  try {
    verify('full width', 'App: 1.2.3', 'Website: 1.4.0');
    footer.style.maxWidth = '284px';
    verify('narrow width', 'App: 1.2.3', 'Website: 1.4.0');
    verify('app only', 'App: 1.2.3', '');
    verify('website only', '', 'Website: 1.4.0');
    const longApp = `App: 1.2.3-${'W'.repeat(58)}`;
    const longWebsite = `Website: 1.4.0-${'W'.repeat(58)}`;
    verify('long app', longApp, 'Website: 1.4.0', ['app']);
    verify('long website', 'App: 1.2.3', longWebsite, ['website']);
    verify('both long', longApp, longWebsite, ['app', 'website']);
  } finally {
    app.textContent = original.app;
    website.textContent = original.website;
    website.hidden = original.websiteHidden;
    footer.style.maxWidth = original.maxWidth;
  }
  return true;
}
