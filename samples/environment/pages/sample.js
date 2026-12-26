// What all pages share: the client, short access to elements, and texts for errors.
import { createClient } from '/portaqor-client.js';

const { backend, site, clientId } = document.body.dataset;
/** Without a client ID, as on the public page, the client asks for no token. */
export const portaqor = createClient({ url: backend, site, clientId, information: { page: location.pathname } });

export const element = (id) => document.getElementById(id);

/** Texts always become text nodes, never HTML: they come from data. */
export function create(name, properties = {}, ...content) {
  const node = Object.assign(document.createElement(name), properties);
  node.append(...content);
  return node;
}

export const signedIn = element('visitor').dataset.signedIn === 'true';

portaqor.addEventListener('signedout', () => {
  // The next person at this browser must not find what was shown to this one, also not in hidden parts of the page.
  for (const dialog of document.querySelectorAll('dialog[open]')) dialog.close();
  for (const node of document.querySelectorAll('[data-private]')) node.replaceChildren();
  for (const form of document.querySelectorAll('form')) form.reset();
  element('visitor').textContent = 'Not signed in.';
  element('app').hidden = true;
  element('signed-out').hidden = false;
  // What had the focus is gone. On the way to sign in again, a screen reader also hears that something has happened.
  element('sign-in').focus();
});
portaqor.addEventListener('otheruser', () => location.reload());

export function explain(error) {
  switch (error.code) {
    case 'invalid': return Object.values(error.fields ?? {}).flat().join(' ') || 'Please check your input.';
    case 'denied': return 'You may not do this, or it does not exist.';
    case 'conflict': return 'Somebody else has changed this. Close it and open it again.';
    case 'sign_in': return 'Please sign in again.';
    case 'too_large': return 'The file is too large.';
    case 'limited': return `Too many attempts. Try again in ${error.retryAfter ?? 60} seconds.`;
    case 'outcome_unknown': return 'It is not certain that this was saved. Please check.';
    default: return `This did not work (${error.code ?? error.message}). Reference: ${error.reference ?? 'none'}`;
  }
}

/**
 * Shows the new entries of a list without losing the place of a keyboard user. An unchanged list stays as it is, and the reading
 * position with it. Otherwise the focus goes to the button with the same `data-key`, else to the one now in its place, else to
 * `otherwise`. True when the list has changed.
 */
export function renew(list, entries, otherwise) {
  const before = [...list.children];
  if (before.length === entries.length && entries.every((entry, index) => entry.isEqualNode(before[index]))) return false;
  const buttons = () => [...list.querySelectorAll('button')];
  const focused = document.activeElement, place = buttons().indexOf(focused);
  list.replaceChildren(...entries);
  if (place >= 0) {
    const left = buttons();
    (left.find((button) => button.dataset.key === focused.dataset.key) ?? left[Math.min(place, left.length - 1)] ?? otherwise).focus();
  }
  return true;
}

/** Runs the work of a button, and nothing on a second click meanwhile: after the first answer that would be new work. */
export async function once(button, work) {
  // Not `disabled`: a disabled button loses the keyboard focus.
  if (button.ariaDisabled === 'true') return;
  button.ariaDisabled = 'true';
  try { await work(); } finally { button.ariaDisabled = null; }
}

/** Runs the work of a form: one message, and no second click meanwhile. */
export function submit(form, message, busy, work) {
  return once(form.querySelector('button:not([type])'), async () => {
    message.textContent = busy;
    try { message.textContent = (await work()) ?? ''; }
    catch (error) { message.textContent = explain(error); }
  });
}
