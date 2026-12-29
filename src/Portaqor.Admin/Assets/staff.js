'use strict';
// Reading and filtering also work without JavaScript. Set server text only as textContent.
const menu = document.getElementById('menu');
if (menu) {
  menu.hidden = false;
  menu.addEventListener('click', () => menu.setAttribute('aria-expanded', menu.getAttribute('aria-expanded') !== 'true'));
  menu.closest('header').addEventListener('keydown', event => {
    if (event.key === 'Escape' && menu.offsetWidth && menu.getAttribute('aria-expanded') === 'true') {
      menu.setAttribute('aria-expanded', 'false');
      menu.focus();
    }
  });
}

const day = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium' });
const clock = new Intl.DateTimeFormat(undefined, { timeStyle: 'medium' });
const zone = document.getElementById('zone');
if (zone) zone.textContent = clock.resolvedOptions().timeZone;
const minute = 60_000;
const offset = new Intl.DateTimeFormat(undefined, { timeZoneName: 'shortOffset' });
// When the clocks go back, one hour comes twice. Its times need the offset to be told apart.
const isRepeated = value => [-180, 180].some(shift => {
  const change = new Date(value.getTime() + shift * minute).getTimezoneOffset() - value.getTimezoneOffset();
  if (!change) return false;
  const twin = new Date(value.getTime() + change * minute);
  return twin.getTimezoneOffset() !== value.getTimezoneOffset() && day.format(twin) === day.format(value) && clock.format(twin) === clock.format(value);
});
function localTimes(container) {
  for (const time of container.querySelectorAll('time[datetime]')) {
    const value = new Date(time.dateTime);
    // A narrow column breaks between the two, and not inside the date.
    const text = clock.format(value) + (isRepeated(value) ? ` ${offset.formatToParts(value).find(part => part.type === 'timeZoneName').value}` : '');
    time.textContent = time.closest('.short-time') ? text : `${day.format(value).replaceAll(' ', '\u00a0')} ${text}`;
  }
}
localTimes(document);

// The fields of a period show local time. The address keeps UTC, so it means the same for everybody.
const wallTime = value => new Date(value.getTime() - value.getTimezoneOffset() * minute).toISOString().slice(0, value.getTime() % minute ? 23 : 16);
for (const input of document.querySelectorAll('.moment input')) {
  const sent = document.createElement('input');
  sent.type = 'hidden';
  sent.name = input.name;
  sent.value = input.value && `${input.value}Z`;
  input.removeAttribute('name');
  if (sent.value) input.value = wallTime(new Date(sent.value));
  input.after(sent);
  // Only an edited time is read again. In the repeated hour it could mean the other of the two.
  input.addEventListener('change', () => {
    sent.value = input.value && new Date(input.value).toISOString();
  });
  input.closest('.moment').querySelector('.utc').remove();
}

// Preserve native paste, editing and Enter submission. Show the complete ID only when the input clips it.
for (const preview of document.querySelectorAll('.id-preview')) {
  const input = preview.previousElementSibling;
  const update = () => {
    preview.textContent = input.scrollWidth > input.clientWidth ? input.value : '';
  };
  input.addEventListener('input', update);
  window.addEventListener('pageshow', update);
  new ResizeObserver(update).observe(input);
}

document.querySelector('.filters [aria-invalid="true"]')?.focus();
const logging = document.querySelector('.logging');
if (logging) {
  const kind = logging.elements.kind;
  const field = logging.elements.value;
  const update = () => {
    field.labels[0].textContent = { contact: 'Contact ID', job: 'Job ID or job type', operation: 'Operation name' }[kind.value];
    if (kind.value === 'contact') field.removeAttribute('list');
    else field.setAttribute('list', 'l-' + kind.value);
  };
  update();
  kind.addEventListener('change', () => {
    field.value = '';
    field.dispatchEvent(new Event('input', { bubbles: true }));
    update();
  });
}

const result = document.getElementById('result');
const show = (text, failed) => {
  result.textContent = text;
  result.classList.toggle('bad', failed);
  result.scrollIntoView({ block: 'nearest' });
};

// Announce the result after the new page loads, including when the browser restores a scroll position.
const receipt = 'portaqor-staff-result';
try {
  const kept = sessionStorage.getItem(receipt);
  if (kept !== null) {
    sessionStorage.removeItem(receipt);
    window.addEventListener('load', () => setTimeout(() => {
      if (!result.textContent) show(kept, false);
    }, 100));
  }
} catch {
  // Blocking browser storage must not disable actions such as signing out.
}

const controls = document.querySelectorAll('button[data-post], form[data-post] button[type="submit"]');
let busy = false;
const setBusy = value => {
  busy = value;
  for (const control of controls) {
    if (value) control.setAttribute('aria-disabled', 'true');
    else control.removeAttribute('aria-disabled');
  }
};

const showError = (message, field) => {
  if (!field) {
    show(message, true);
    result.tabIndex = -1;
    result.focus();
    return;
  }
  // Keep the error visible beside the invalid field on long forms.
  const error = document.createElement('p');
  error.className = 'error';
  error.id = 'field-error';
  error.textContent = message;
  field.after(error);
  field.setAttribute('aria-invalid', 'true');
  field.setAttribute('aria-describedby', error.id);
  field.focus();
  result.textContent = message;
  result.classList.add('bad');
};
const clearError = () => {
  const field = document.querySelector('[aria-describedby="field-error"]');
  if (!field) return;
  field.removeAttribute('aria-invalid');
  field.removeAttribute('aria-describedby');
  document.getElementById('field-error').remove();
  result.textContent = '';
};
logging?.addEventListener('input', clearError);

const send = async (address, content, form) => {
  if (busy) return;
  clearError();
  setBusy(true);
  show('Working…', false);
  try {
    const response = await fetch(address, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Portaqor-Staff': '1' },
      body: JSON.stringify(content),
      signal: AbortSignal.timeout(30_000),
    });
    if (response.status === 401) {
      // Sign out may already have happened in another tab. Do not start a fresh session.
      if (address === '/admin/api/sign-out') location.replace('/admin/signed-out');
      else location.assign(`/admin/sign-in?return=${encodeURIComponent(location.pathname + location.search)}`);
      return;
    }
    const answer = await response.json();
    if (response.ok && answer.file) {
      // The page stays as it is, with its filters.
      const link = document.createElement('a');
      link.href = URL.createObjectURL(new Blob([answer.file.content], { type: answer.file.type }));
      link.download = answer.file.name;
      link.click();
      setTimeout(() => URL.revokeObjectURL(link.href), 60_000);
      show(answer.message, false);
      setBusy(false);
      return;
    }
    if (response.ok) {
      try {
        sessionStorage.setItem(receipt, answer.message);
      } catch {
        // A completed change must still open its destination.
      }
      if (answer.next) location.assign(answer.next);
      else location.reload();
      return;
    }
    showError(answer.message, answer.field && form?.elements.namedItem(answer.field));
  } catch {
    showError('No response received. Check the current status before trying again.');
  }
  setBusy(false);
};

// A dialog tells later that it was closed, when the next question may already be open. Its own button sends the change.
const dialog = document.getElementById('confirm');
const reason = document.getElementById('confirm-reason');
let asked = null;
document.addEventListener('click', event => {
  const button = event.target instanceof Element ? event.target.closest('button[data-post]') : null;
  if (!button || busy) return;
  if (button.dataset.question) {
    asked = button;
    document.getElementById('confirm-title').textContent = button.textContent;
    document.getElementById('confirm-text').textContent = button.dataset.question;
    const yes = dialog.querySelector('[value="yes"]');
    yes.textContent = button.dataset.confirm;
    yes.classList.toggle('danger', button.classList.contains('danger'));
    reason.value = '';
    dialog.showModal();
  } else {
    void send(button.dataset.post, {});
  }
});
dialog?.addEventListener('click', event => {
  if (!(event.target instanceof HTMLButtonElement)) return;
  // The browser says what is missing and keeps the question open.
  if (event.target.value === 'yes' && !reason.reportValidity()) return;
  dialog.close();
  if (event.target.value === 'yes') {
    const { post, state, attempt, revision, schedule, environment } = asked.dataset;
    const content = revision === undefined ? { schedule, environment } : { state, attempt: Number(attempt), revision: Number(revision) };
    void send(post, { ...content, reason: reason.value });
  }
});
document.addEventListener('submit', event => {
  const address = event.target.dataset.post;
  if (address === undefined) return;
  event.preventDefault();
  void send(address, Object.fromEntries(new FormData(event.target)), event.target);
});
for (const control of controls) control.disabled = false;
window.addEventListener('pageshow', event => {
  if (event.persisted && busy) location.reload();
});

// Use the same signed-in, server-rendered page as an ordinary visit. The browser
// returns a document, so there is no HTML string to interpret or script to run.
const dashboard = document.getElementById('dashboard');
if (dashboard) {
  // Only the two filters validated by the server belong on the next request.
  const filters = new URLSearchParams();
  for (const name of ['environment', 'site']) {
    const value = dashboard.dataset[name];
    if (value) filters.set(name, value);
  }
  const overview = filters.size ? '/admin?' + filters : '/admin';
  const update = document.getElementById('update-state');
  const pause = document.getElementById('pause-updates');
  const refresh = document.getElementById('refresh');
  const tools = document.getElementById('updates');
  let paused = false;
  let ended = false;
  let pending;
  let timer;

  const state = (text, tone) => {
    if (update.textContent !== text) update.textContent = text;
    update.className = 'state ' + tone;
    dashboard.classList.toggle('live', tone === 'good');
  };
  const ready = () => paused ? state('Paused', 'quiet') : state('Live · 10 s', 'good');
  const schedule = () => {
    clearTimeout(timer);
    if (!document.hidden && !paused && !ended) timer = setTimeout(() => read(false), 10_000);
  };
  // Do not move a keyboard user, interrupt copying, or close an open breakdown.
  const reading = (replaceOpen = false) => dashboard.contains(document.activeElement) ||
    !document.getSelection().isCollapsed || (!replaceOpen && dashboard.querySelector('details[open]'));

  function read(manual) {
    if (pending || ended || document.hidden) return;
    if (busy || (!manual && reading())) {
      state('On hold', 'quiet');
      schedule();
      return;
    }

    clearTimeout(timer);
    // Refresh now may replace an already open breakdown, but leave one opened during the wait alone.
    const replaceOpen = manual && !!dashboard.querySelector('details[open]');
    const request = pending = new XMLHttpRequest();
    request.open('GET', overview);
    request.setRequestHeader('X-Portaqor-Staff', '1');
    request.responseType = 'document';
    request.timeout = 20_000;
    if (manual) state('Updating', 'quiet');
    refresh.setAttribute('aria-disabled', 'true');
    request.onloadend = () => {
      pending = null;
      refresh.removeAttribute('aria-disabled');
      schedule();
      if (busy || document.hidden) {
        state(paused ? 'Paused' : 'On hold', 'quiet');
        return;
      }
      if (request.status === 401) {
        clearTimeout(timer);
        ended = true;
        state('Session ended', 'bad');
        // Move focus only if the control being used is about to disappear.
        const account = document.querySelector('.account');
        const moveFocus = [tools, dashboard, account].some(area => area.contains(document.activeElement));
        pause.hidden = refresh.hidden = true;
        dashboard.replaceChildren();
        account.remove();
        const signIn = document.getElementById('sign-in-again');
        signIn.href = overview;
        signIn.hidden = false;
        if (moveFocus) signIn.focus();
        return;
      }
      const next = request.response?.getElementById('dashboard');
      if (request.status !== 200 || !next || request.responseURL !== location.origin + overview) {
        state('Stale', 'bad');
        return;
      }
      // A change of role or account also changes the navigation and notices.
      if (next.dataset.confirmed !== dashboard.dataset.confirmed ||
          request.response.querySelector('.who')?.textContent !== document.querySelector('.who').textContent) {
        location.reload();
        return;
      }
      if (reading(replaceOpen)) {
        state(paused ? 'Paused' : 'On hold', 'quiet');
        return;
      }
      localTimes(next);
      dashboard.replaceChildren(...next.childNodes);
      ready();
    };
    request.send();
  }

  pause.addEventListener('click', () => {
    paused = !paused;
    pause.querySelector('span').textContent = paused ? 'Resume updates' : 'Pause updates';
    pause.classList.toggle('paused', paused);
    pending?.abort();
    if (paused) {
      ready();
      clearTimeout(timer);
    } else {
      state('Updating', 'quiet');
      read(false);
    }
  });
  refresh.addEventListener('click', () => read(true));
  document.addEventListener('visibilitychange', () => {
    if (document.hidden) {
      clearTimeout(timer);
      pending?.abort();
    } else if (!paused) read(false);
  });
  tools.hidden = false;
  ready();
  schedule();
}
