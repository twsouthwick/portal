// @spec CLIENT-077 CLIENT-085
export function verifyHeaderLayout() {
  const shell = document.querySelector('.app-shell');
  const header = document.querySelector('.app-header');
  const content = document.querySelector('.app-content');
  const footer = document.querySelector('.app-footer');
  const name = document.getElementById('manifest-name');
  const description = document.getElementById('manifest-description');
  const controls = document.getElementById('catalog-header-controls');
  const status = document.getElementById('refresh-status');
  const signIn = document.getElementById('header-signin');
  const offline = document.getElementById('hide-offline-apps');
  const original = {
    width: shell.style.width,
    height: shell.style.height,
    name: name.textContent,
    description: description.textContent,
    descriptionHidden: description.hidden,
    controlsHidden: controls.hidden,
    status: status.textContent,
    signInHidden: signIn.hidden,
    scrollTop: header.scrollTop,
  };
  const check = (condition, message) => {
    if (!condition) throw new Error(message);
  };

  try {
    shell.style.width = '320px';
    shell.style.height = `${Math.min(568, window.innerHeight)}px`;
    name.textContent = 'Family Fortress';
    description.textContent = 'Our sites';
    description.hidden = false;
    controls.hidden = false;
    status.textContent = 'Up to date · updated just now';
    signIn.hidden = false;

    for (const long of [false, true]) {
      if (long) {
        name.textContent = 'LongFortressName'.repeat(15);
        description.textContent = 'Description '.repeat(30);
      }
      const bounds = header.getBoundingClientRect();
      const contentBounds = content.getBoundingClientRect();
      check(header.scrollWidth <= header.clientWidth + 1, 'header overflows horizontally');
      check(contentBounds.top - bounds.bottom >= 12, 'header has insufficient spacing');
      check(contentBounds.height > 0, 'header obscures scrolling content');
      check(footer.getBoundingClientRect().bottom <= shell.getBoundingClientRect().bottom + 1, 'footer is outside the shell');
      offline.scrollIntoView({ block: 'nearest', inline: 'nearest' });
      const switchBounds = offline.getBoundingClientRect();
      check(switchBounds.top >= bounds.top - 1 && switchBounds.bottom <= bounds.bottom + 1, 'offline switch is unreachable');
    }
  } finally {
    shell.style.width = original.width;
    shell.style.height = original.height;
    name.textContent = original.name;
    description.textContent = original.description;
    description.hidden = original.descriptionHidden;
    controls.hidden = original.controlsHidden;
    status.textContent = original.status;
    signIn.hidden = original.signInHidden;
    header.scrollTop = original.scrollTop;
  }
  return true;
}
