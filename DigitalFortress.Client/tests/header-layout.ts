// Runs in the WebView via executeScript; the Node tsconfig has no DOM lib.
declare const document: any;
declare const window: any;

// @spec CLIENT-077 CLIENT-085 CLIENT-086 CLIENT-094 CLIENT-138
export function verifyHeaderLayout() {
  const shell = document.querySelector('.app-shell');
  const header = document.querySelector('.app-header');
  const content = document.querySelector('.app-content');
  const name = document.getElementById('manifest-name');
  const description = document.getElementById('manifest-description');
  const controls = document.getElementById('catalog-header-controls');
  const signIn = document.getElementById('header-signin');
  const gear = document.getElementById('settings-button');
  const privateButton = document.getElementById('private-mode-label');
  const views = ['bootstrap-view', 'onboarding-view', 'digital-fortress-view', 'signin-panel', 'sites-panel', 'settings-panel']
    .map(id => document.getElementById(id));
  const settings = document.getElementById('settings-panel');
  const origin = document.getElementById('settings-origin');
  const status = document.getElementById('refresh-status');
  const offline = document.getElementById('hide-offline-apps');
  const browse = ['automatic', 'categories', 'all'].map(id => document.getElementById(`browse-sites-${id}`));
  const original = {
    width: shell.style.width,
    height: shell.style.height,
    name: name.textContent,
    description: description.textContent,
    descriptionHidden: description.hidden,
    controlsHidden: controls.hidden,
    signInHidden: signIn.hidden,
    privateHidden: privateButton.hidden,
    viewsHidden: views.map(view => view.hidden),
    origin: origin.textContent,
    status: status.textContent,
    scrollTop: header.scrollTop,
    contentScrollTop: content.scrollTop,
  };
  const check = (condition: unknown, message: string) => {
    if (!condition) throw new Error(message);
  };

  try {
    shell.style.width = '320px';
    shell.style.height = `${Math.min(568, window.innerHeight)}px`;
    name.textContent = 'Family Fortress';
    description.textContent = 'Our sites';
    description.hidden = false;
    controls.hidden = false;
    signIn.hidden = false;
    privateButton.hidden = false;
    const [bootstrap, onboarding, fortress, signinPanel, sites] = views;
    bootstrap.hidden = true;
    onboarding.hidden = true;
    fortress.hidden = false;
    signinPanel.hidden = true;
    sites.hidden = true;
    settings.hidden = false;
    origin.textContent = 'https://fortress.example.com';
    status.textContent = 'Up to date · updated just now';

    for (const long of [false, true]) {
      if (long) {
        name.textContent = 'LongFortressName'.repeat(15);
        description.textContent = 'Description '.repeat(30);
        origin.textContent = `https://${'long-subdomain.'.repeat(12)}example.com`;
      }
      const bounds = header.getBoundingClientRect();
      const contentBounds = content.getBoundingClientRect();
      check(header.scrollWidth <= header.clientWidth + 1, 'header overflows horizontally');
      check(contentBounds.top - bounds.bottom >= 12, 'header has insufficient spacing');
      check(contentBounds.height > 0, 'header obscures scrolling content');
      gear.scrollIntoView({ block: 'nearest', inline: 'nearest' });
      const gearBounds = gear.getBoundingClientRect();
      check(gearBounds.top >= bounds.top - 1 && gearBounds.bottom <= bounds.bottom + 1, 'settings gear is unreachable');
      privateButton.scrollIntoView({ block: 'nearest', inline: 'nearest' });
      const privateBounds = privateButton.getBoundingClientRect();
      check(privateBounds.top >= controls.getBoundingClientRect().bottom - 1, 'Private button is not at the bottom of the header');
      check(privateBounds.top >= bounds.top - 1 && privateBounds.bottom <= bounds.bottom + 1, 'Private button is unreachable');
      check(privateBounds.height >= 44, 'Private button has an insufficient touch target');
      check(parseFloat(window.getComputedStyle(privateButton, '::before').height) > 0
        && parseFloat(window.getComputedStyle(privateButton, '::after').height) > 0, 'Private button is missing its inline divider');
      check(content.scrollWidth <= content.clientWidth + 1, 'settings overflows horizontally');
      offline.scrollIntoView({ block: 'nearest', inline: 'nearest' });
      const switchBounds = offline.getBoundingClientRect();
      const visible = content.getBoundingClientRect();
      check(switchBounds.top >= visible.top - 1 && switchBounds.bottom <= visible.bottom + 1, 'offline switch is unreachable');
      for (const choice of browse) {
        choice.scrollIntoView({ block: 'nearest', inline: 'nearest' });
        const choiceBounds = choice.getBoundingClientRect();
        check(choiceBounds.top >= visible.top - 1 && choiceBounds.bottom <= visible.bottom + 1
          && choiceBounds.right <= visible.right + 1, `${choice.id} is unreachable`);
      }
    }
  } finally {
    shell.style.width = original.width;
    shell.style.height = original.height;
    name.textContent = original.name;
    description.textContent = original.description;
    description.hidden = original.descriptionHidden;
    controls.hidden = original.controlsHidden;
    signIn.hidden = original.signInHidden;
    privateButton.hidden = original.privateHidden;
    views.forEach((view, index) => { view.hidden = original.viewsHidden[index]; });
    origin.textContent = original.origin;
    status.textContent = original.status;
    header.scrollTop = original.scrollTop;
    content.scrollTop = original.contentScrollTop;
  }
  return true;
}
