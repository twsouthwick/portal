// @spec CLIENT-001 CLIENT-011 CLIENT-012 CLIENT-013 CLIENT-025 CLIENT-026 CLIENT-028 CLIENT-030 CLIENT-032 CLIENT-033 CLIENT-071 CLIENT-072
import type { CheckResult, ProbeOutcome, ProbeOutcomeKind } from './types.ts';

const invoke = window.__TAURI__?.core?.invoke;

const form = document.getElementById('digital-fortress-url-form') as HTMLFormElement;
const input = document.getElementById('digital-fortress-url') as HTMLInputElement;
const status = document.getElementById('digital-fortress-status') as HTMLElement;
const connect = document.getElementById('digital-fortress-connect') as HTMLButtonElement;
const appVersion = document.getElementById('app-version') as HTMLElement;
const websiteVersion = document.getElementById('website-version') as HTMLElement;

let connecting = false;

type OutcomeMessages = {
  [Kind in ProbeOutcomeKind]: (origin: string, outcome: ProbeOutcome<Kind>) => string;
};

const outcomeMessages: OutcomeMessages = {
  signInRequired: origin => `Found a Digital Fortress at ${origin}. Opening sign-in…`,
  reachable: origin => `Reached ${origin}. Opening sign-in…`,
  tls: origin => `Could not establish a secure connection to ${origin}. Check that its certificate is valid and trusted by this device.`,
  network: origin => `Could not reach ${origin}. Check the address and your network connection.`,
  timeout: origin => `${origin} did not respond within 10 seconds.`,
  authentication: (origin, { status }) => `${origin} rejected the request before reaching Digital Fortress (HTTP ${status}). A proxy or gateway may require separate authentication.`,
  redirect: (origin, { status }) => `${origin} redirected the request (HTTP ${status}). Redirects are not followed; enter your Digital Fortress server's own address.`,
  unexpectedResponse: (origin, { status }) => `${origin} did not respond like a Digital Fortress server (HTTP ${status}).`,
  discoveryInvalid: origin => `The discovery document at ${origin} is invalid or does not contain a valid Digital Fortress address.`,
  discoveryTooLarge: origin => `The discovery document at ${origin} exceeds the 8 KiB limit.`,
  discoveryResponse: (origin, { status }) => `The discovery document at ${origin} returned HTTP ${status}. Redirects are not followed.`,
};

function describeOutcome<Kind extends ProbeOutcomeKind>(origin: string, outcome: ProbeOutcome<Kind>): string {
  const message: OutcomeMessages[Kind] = outcomeMessages[outcome.kind];
  return message(origin, outcome);
}

function showWebsiteVersion(version: string | null | undefined) {
  websiteVersion.hidden = !version;
  websiteVersion.textContent = version ? `Website: ${version}` : '';
}

function showStatus(message: string, state?: string) {
  status.textContent = message;
  if (state) {
    status.dataset.state = state;
  } else {
    delete status.dataset.state;
  }
}

let checkGeneration = 0;

form.addEventListener('submit', async event => {
  event.preventDefault();
  if (connecting) return;
  const generation = ++checkGeneration;
  showWebsiteVersion(null);
  if (!invoke) {
    showStatus('Digital Fortress connection checks are available only in the native app.', 'error');
    return;
  }
  connecting = true;
  connect.disabled = true;
  connect.textContent = 'Connecting…';
  showStatus('Checking…', 'checking');
  try {
    const { origin, outcome, digitalFortressVersion } = await invoke<CheckResult>('check_digital_fortress_url', { input: input.value });
    if (generation !== checkGeneration) return;
    const succeeded = outcome.kind === 'signInRequired' || outcome.kind === 'reachable';
    showWebsiteVersion(succeeded ? digitalFortressVersion : null);
    showStatus(describeOutcome(origin, outcome), succeeded ? 'success' : 'error');
    if (succeeded) {
      input.disabled = true;
      input.value = origin;
      const savedOrigin = await invoke<string>('save_digital_fortress_url', { origin });
      await window.digitalFortressApp.showDigitalFortress(savedOrigin, { autoSignIn: true });
    }
  } catch (error) {
    if (generation !== checkGeneration) return;
    showStatus(String(error), 'error');
  } finally {
    if (generation === checkGeneration) {
      connecting = false;
      input.disabled = false;
      connect.disabled = false;
      connect.textContent = 'Connect';
    }
  }
});

function invalidateCheck() {
  ++checkGeneration;
  connecting = false;
  connect.disabled = false;
  connect.textContent = 'Connect';
  showWebsiteVersion(null);
  showStatus('');
}

input.addEventListener('input', () => {
  if (!input.disabled) invalidateCheck();
});

window.digitalFortressOnboarding = {
  leave() {
    if (input.disabled) return false;
    invalidateCheck();
    return true;
  },
};

if (invoke) {
  invoke<string>('app_version').then(version => {
    appVersion.textContent = `App: ${version}`;
  }, () => {});
  const startupGeneration = checkGeneration;
  invoke<string | null>('saved_digital_fortress_version').then(version => {
    if (startupGeneration === checkGeneration) showWebsiteVersion(version);
  }, () => {});
}
