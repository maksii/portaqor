'use strict';
// Shows times in the zone of the reader and sends the changes. Everything else works without it. Text from the server is only ever set as
// textContent, and the policy of the page refuses anything that would make markup from text.

const day = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium' });
const clock = new Intl.DateTimeFormat(undefined, { timeStyle: 'medium' });
for (const time of document.querySelectorAll('time[datetime]')) {
  const value = new Date(time.dateTime);
  // A narrow column breaks between the two, and not inside the date.
  time.textContent = `${day.format(value).replaceAll(' ', '\u00a0')} ${clock.format(value)}`;
}

const result = document.getElementById('result');
const show = (text, failed) => {
  result.textContent = text;
  result.classList.toggle('bad', failed);
  if (failed) result.scrollIntoView({ block: 'nearest' });
};

// The page is read again after a change. What happened is told then, a moment later, or a screen reader would miss it.
const kept = sessionStorage.getItem('portaqor-staff-result');
if (kept !== null) {
  sessionStorage.removeItem('portaqor-staff-result');
  setTimeout(() => show(kept, false), 100);
}

let busy = false;
const send = async (address, content, control) => {
  if (busy) return;
  busy = true;
  control.setAttribute('aria-disabled', 'true');
  show('Working…', false);
  try {
    const response = await fetch(address, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Portaqor-Staff': '1' },
      body: JSON.stringify(content),
      signal: AbortSignal.timeout(30_000),
    });
    const answer = await response.json();
    if (response.status === 401) {
      location.assign(`/admin/sign-in?return=${encodeURIComponent(location.pathname + location.search)}`);
    } else if (response.ok) {
      sessionStorage.setItem('portaqor-staff-result', answer.message);
      if (answer.next) location.assign(answer.next);
      else location.reload();
    } else {
      show(answer.message, true);
    }
  } catch {
    show('There was no answer. Look whether it was done before you try again.', true);
  } finally {
    busy = false;
    control.removeAttribute('aria-disabled');
  }
};

// A dialog tells later that it was closed, when the next question may already be open. So its own button sends the change.
const dialog = document.getElementById('confirm');
let asked = null;
document.addEventListener('click', event => {
  const button = event.target instanceof Element ? event.target.closest('button[data-post]') : null;
  if (button === null) return;
  if (button.dataset.question) {
    asked = button;
    document.getElementById('confirm-text').textContent = button.dataset.question;
    dialog.showModal();
  } else {
    send(button.dataset.post, {}, button);
  }
});
dialog?.addEventListener('click', event => {
  if (!(event.target instanceof HTMLButtonElement)) return;
  dialog.close();
  if (event.target.value === 'yes') {
    const { post, state, attempt, revision, schedule } = asked.dataset;
    send(post, revision === undefined ? { schedule } : { state, attempt: Number(attempt), revision: Number(revision) }, asked);
  }
});
document.addEventListener('submit', event => {
  const address = event.target.dataset.post;
  if (address === undefined) return;
  event.preventDefault();
  send(address, Object.fromEntries(new FormData(event.target)), event.submitter ?? event.target);
});
