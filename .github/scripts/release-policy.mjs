const stableTagPattern = /^v(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/;
const versionPattern = /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-((?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*))*))?$/;

export function isMinVerVersion(version) {
  return typeof version === 'string' && versionPattern.test(version);
}

// @spec DELIVERY-039 CLIENT-007
export function windowsMsiConfig(version) {
  const match = typeof version === 'string' && versionPattern.exec(version);
  if (!match) throw new Error(`Invalid MinVer version: ${version}`);
  const [, major, minor, patch] = match;
  if (Number(major) > 255 || Number(minor) > 255 || Number(patch) > 65535) {
    throw new Error(`MinVer version exceeds WiX version limits: ${version}`);
  }
  return { version, bundle: { windows: { wix: { version: `${major}.${minor}.${patch}` } } } };
}

export function releaseChannel(run) {
  if (run?.event !== 'push') return null;
  if (run.head_branch === 'main') return 'dev';
  return stableTagPattern.test(run.head_branch ?? '') ? 'stable' : null;
}

export function containerTags(version, channel) {
  const match = versionPattern.exec(version);
  if (!match) throw new Error(`Invalid MinVer version: ${version}`);
  const [, major, minor, patch, prerelease] = match;
  if (channel === 'stable') {
    if (prerelease) throw new Error('Expected stable version');
    return [version, `${major}.${minor}`, major, 'latest'];
  }
  if (channel === 'dev') {
    if (!prerelease) throw new Error('Expected prerelease version');
    return [version, 'dev'];
  }
  throw new Error(`Unknown release channel: ${channel}`);
}
