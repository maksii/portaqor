// What all pages share: the client, short access to elements, and texts for errors.
import { createClient } from '/portaqor-client.js';

const { backend, site, clientId } = document.body.dataset;
/** Without a client ID, as on the public page, the client asks for no token. */
export const portaqor = createClient({
  url: backend, site, clientId, information: { page: location.pathname },
  // Only the visitor's report opts into recovery after a reload.
  jobStorage: clientId ? undefined : () => sessionStorage,
  onStorageError(error) {
    if (error.code === 'invalid') element('message').textContent = 'The previous report could not be reopened. Enter the details from your letter to check the status.';
    else element('report-help').textContent = 'Keep this tab open. Your browser cannot resume the report after a reload.';
  },
});

export const element = (id) => document.getElementById(id);

/** Texts always become text nodes, never HTML: they come from data. */
export function create(name, properties = {}, ...content) {
  const node = Object.assign(document.createElement(name), properties);
  node.append(...content);
  return node;
}

export const signedIn = element('visitor').dataset.signedIn === 'true';

// Liquid gives whole seconds. Round up and count from navigation so a slow device clock cannot revive a replay.
const renderedAt = new Date(document.querySelector('header [data-maintenance]').dataset.renderedAt).getTime() + 1000;
let expiry, maintenanceAt;
/** All connected pages can read this public notice. A modal dialog makes the header inaccessible, so it has a copy. */
export function maintenance({ type, data }) {
  if (type !== 'maintenance') return;
  const start = new Date(data.startsAt);
  const remaining = start.getTime() - renderedAt - performance.now();
  if (!(remaining > 0) || maintenanceAt === start.getTime()) return;
  maintenanceAt = start.getTime();
  const show = (text) => {
    for (const notice of document.querySelectorAll('[data-maintenance]')) notice.textContent = text;
  };
  const day = start.toLocaleDateString(undefined, { month: 'short', day: 'numeric', year: 'numeric' });
  const time = start.toLocaleTimeString(undefined, { hour: 'numeric', minute: '2-digit', timeZoneName: 'short' });
  show(`Planned maintenance starts at ${time} on ${day}. Please save your work.`);
  clearTimeout(expiry);
  expiry = setTimeout(() => show(''), remaining);
}

// Keep notices alive across searches and even before the first list arrives. Visitors follow only their report.
let scopedNotices;
if (clientId && signedIn) {
  try {
    portaqor.follow({ messages: true }, { onMessage: maintenance });
  } catch (error) {
    if (error.code !== 'invalid') throw error;
    scopedNotices = followNoticeScope();
  }
}

// The 1.0 client requires a topic. Reuse a row's scope to leave all 49 rows and the dialog live.
function followNoticeScope(row) {
  return portaqor.follow({ scopes: [row ?? { name: 'page', key: 'notices' }] }, {
    onMessage: maintenance,
    onRefused: row ? () => useNoticeScope() : undefined,
  });
}

export function useNoticeScope(row) {
  if (!scopedNotices) return;
  const previous = scopedNotices;
  scopedNotices = followNoticeScope(row);
  previous.close();
}

/** One opening per visit, even if the shared stream reconnects. Ignore replay from before this visit. */
export function followPage(scope, operation, input, handlers = {}) {
  const notice = element('opened');
  const visitId = crypto.randomUUID();
  let opening, warning, retried = false, closed = false, started = false;
  const current = () => !closed && element('visitor').dataset.signedIn === 'true' && !notice.closest('dialog:not([open])');
  const unavailable = () => {
    if (current() && !started && !notice.textContent) notice.textContent = 'Page opening notices are unavailable.';
  };
  const subscription = portaqor.follow({ scopes: [scope] }, {
    ...handlers,
    onReady() {
      if (!current()) return;
      handlers.onReady?.();
      if (opening) return;
      opening = portaqor.run(operation, { ...input, visitId });
      opening.catch(unavailable);
      // Even the replacement can be lost. Keep waiting for the marker without ever repeating the opening.
      warning = setTimeout(() => {
        if (!current() || started) return;
        const retry = notice.closest('dialog') ? 'close and reopen this case' : 'reload this page';
        notice.textContent = `Page opening notices are unavailable. Save your work, then ${retry} to try again.`;
      }, 10_000);
    },
    onReset() {
      // A delay also causes resets, even while older openings are still on their way. Only a marker starts this visit.
      if (opening && !started && !retried) {
        retried = true;
        opening.then(() => {
          if (current() && !started) return portaqor.run(`${operation}.marker`, { ...input, visitId });
        }).catch(unavailable);
      }
      handlers.onReset?.();
    },
    onMessage(message) {
      if (!current()) return;
      if (message.type === 'visit.started') {
        if (!started && message.data.visitId === visitId) {
          started = true;
          clearTimeout(warning);
          notice.textContent = '';
        }
        return;
      }
      if (message.type !== 'page.opened') return handlers.onMessage?.(message);
      if (started) notice.textContent = 'Someone else opened this page.';
    },
  });
  return { close() { closed = true; clearTimeout(warning); subscription.close(); notice.textContent = ''; } };
}

portaqor.addEventListener('signedout', () => {
  clearTimeout(expiry);
  // The next person at this browser must not find what was shown to this one, also not in hidden parts of the page.
  for (const dialog of document.querySelectorAll('dialog[open]')) dialog.close();
  for (const node of document.querySelectorAll('[data-private]')) node.replaceChildren();
  for (const form of document.querySelectorAll('form')) form.reset();
  element('visitor').dataset.signedIn = 'false';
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
    case 'denied': return 'This item is unavailable or you do not have permission to continue.';
    case 'conflict': return 'Someone else made a change. Copy any unsaved text, then close and reopen this item.';
    case 'sign_in': return 'Please sign in again.';
    case 'too_large': return 'The file is too large.';
    case 'limited': return `Too many attempts. Try again in ${error.retryAfter ?? 60} seconds.`;
    case 'outcome_unknown': return 'We could not confirm the save. Check your changes before trying again.';
    default: return error.reference ? `We could not complete your request. Reference: ${error.reference}`
      : 'We could not complete your request. Check your connection and try again.';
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

/** A page of readable accounts. The form keeps the selected ID even when the next search does not include it. */
export function accountOptions(select, first, current) {
  function show(items) {
    const selected = select.selectedOptions[0];
    const options = [];
    if (!select.required) options.push(create('option', { value: '' }, 'Personal case'));
    if (selected?.value && !items.some(row => row.accountid === selected.value)) options.push(selected);
    // Names can repeat across pages. Lengthen short references only if two IDs share the same ending.
    const ids = items.map(row => row.accountid);
    if (options.includes(selected)) ids.push(selected.value);
    let length = 8;
    while (length < 36 && new Set(ids.map(id => id.slice(-length))).size < ids.length) length += 4;
    const names = new Map();
    for (const { name } of items) names.set(name?.trim(), (names.get(name?.trim()) ?? 0) + 1);
    for (const { name, accountid } of items) {
      const label = name?.trim();
      const distinguish = first.nextToken || !label || names.get(label) > 1 || label === 'Personal case';
      const text = distinguish ? `${label || 'Unnamed account'} · ${accountid.slice(-length)}` : label;
      options.push(create('option', { value: accountid }, text));
    }
    select.replaceChildren(...options);
    if (selected?.value) select.value = selected.value;
  }
  show(first.items);
  if (!first.nextToken) return;

  const tools = element('account-pages');
  const input = create('input', { type: 'search', maxLength: 50, ariaLabel: 'Find an account', placeholder: 'Account name' });
  const status = create('span', { role: 'status', className: 'muted' }, 'Page 1');
  const button = (text, onclick) => create('button', { type: 'button', className: 'secondary', onclick }, text);
  let search = '', next = first.nextToken, pages = [undefined], request = 0;
  const find = () => load(input.value.trim(), [undefined]);
  const clear = button('Clear', () => { input.value = ''; find(); });
  const previous = button('Previous', () => load(search, pages.slice(0, -1)));
  const more = button('Next', () => load(search, [...pages, next]));
  previous.ariaLabel = 'Previous accounts';
  more.ariaLabel = 'Next accounts';
  previous.hidden = clear.hidden = true;
  input.addEventListener('keydown', event => {
    if (event.key !== 'Enter' || event.isComposing) return;
    event.preventDefault();
    find();
  });
  tools.replaceChildren(create('div', { className: 'actions' }, input, button('Find', find), clear),
    create('div', { className: 'actions' }, previous, more, status));
  tools.hidden = false;

  async function load(term, tokens) {
    if (select.disabled) return;
    const mine = ++request;
    status.textContent = 'Loading accounts…';
    try {
      const answer = await portaqor.run('account.list', { search: term, page: tokens.at(-1) });
      if (!current() || mine !== request) return;
      show(answer.items);
      search = term;
      pages = tokens;
      next = answer.nextToken;
      const focused = document.activeElement;
      previous.hidden = pages.length === 1;
      more.hidden = !next;
      clear.hidden = !search;
      status.textContent = answer.items.length ? `Page ${pages.length}${search ? ` for “${search}”` : ''}` : 'No matching accounts.';
      if (tools.contains(focused) && (focused.hidden || answer.items.length)) select.focus();
    } catch (error) {
      if (current() && mine === request) status.textContent = explain(error);
    }
  }
}

/** Runs the work of a button, and nothing on a second click meanwhile: after the first answer that would be new work. */
export async function once(button, work) {
  // Not `disabled`: a disabled button loses the keyboard focus.
  if (button.ariaDisabled === 'true') return;
  button.ariaDisabled = 'true';
  try { await work(); } finally { button.ariaDisabled = null; }
}

/** Runs the work of a form: one message, and no second click meanwhile. */
export function submit(form, message, busy, work, current = () => true) {
  const button = form.querySelector('button:not([type])');
  return once(button, async () => {
    message.textContent = busy;
    try {
      const result = await work();
      if (current()) message.textContent = result ?? '';
    } catch (error) { if (current()) message.textContent = explain(error); }
    // A reply below the button can fall outside a short page or dialog. Do not follow people to a different task.
    if (current() && message.textContent && document.activeElement === button) message.scrollIntoView({ block: 'nearest' });
  });
}
