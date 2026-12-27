// Case list with live updates, and one case in a dialog: form, files and comments.
import { saveFile } from '/portaqor-client.js';
import { accountOptions, create, element, explain, followPage, once, portaqor, renew, signedIn, submit, useNoticeScope } from '/sample.js';

const dialog = element('case'), form = element('case-form'), search = element('search');

// An answer can come after the visitor has gone on: searched again, or opened another case. It must not show then.
let opened = 0;
const asked = {};
/** Ask before a question of the kind; what it returns says later whether the answer is still the newest of the case that is shown. */
function question(kind) {
  const mine = (asked[kind] = (asked[kind] ?? 0) + 1), at = opened;
  return () => dialog.open && mine === asked[kind] && at === opened;
}

// ---------------------------------------------------------------- list

let shown = [], pages = 1, query = '', listUpdates, followed = [];

const withKey = (key, button) => { button.dataset.key = key; return button; };

/** The button of a case in the list. */
const rowButton = (id) => element('cases').querySelector(`button[data-key="${id}"]`);

let newest;
/** Reads the pages that the visitor has asked for, from the first one. Done when the newest question has its answer. */
const readList = () => (newest = askList());

async function askList() {
  // The list is not a part of the dialog, so only a newer question about the list makes this one old.
  const mine = (asked.list = (asked.list ?? 0) + 1);
  try {
    let items = [], token, left = pages;
    do {
      const answer = await portaqor.run('case.list', { search: query, page: token });
      if (element('app').hidden) return;
      if (mine !== asked.list) return newest;
      items = [...items, ...answer.items];
      token = answer.nextToken;
    } while (token && --left > 0);
    shown = items;
    renew(element('cases'), shown.map((row) => create('tr', {},
      create('td', {}, row.smp_number ?? ''),
      create('td', {}, withKey(row.smp_caseid, create('button', { type: 'button', onclick: () => open(row.smp_caseid) }, row.smp_title || 'Untitled case'))),
      create('td', {}, create('span', { className: 'badge' }, row['statuscode@label'] || 'Unknown')))), element('new'));
    // The last page takes "Show more" away, and the keyboard focus with it.
    if (!token && document.activeElement === element('more')) ([...element('cases').querySelectorAll('button')].at(-1) ?? element('new')).focus();
    element('more').hidden = !token;
    element('list-message').textContent = shown.length ? ''
      : query ? 'No matching cases. Try a different title or clear the search.' : 'You have no cases.';
  } catch (error) {
    if (mine !== asked.list) return newest;
    element('list-message').textContent = explain(error);
  }
}

/** A page can follow 50 topics, so the first 49 rows are live and one topic is left for the dialog. */
async function showList() {
  await readList();
  if (element('app').hidden) return;
  const scopes = shown.slice(0, 49).map((row) => ({ name: 'case', key: row.smp_caseid }));
  // A refresh can bring another case into view. Keep the subscription when its own ready event reads the same rows.
  if (scopes.length === followed.length && scopes.every((scope, i) => scope.key === followed[i].key)) return;
  listUpdates?.close();
  followed = scopes;
  useNoticeScope(scopes[0]);
  if (!scopes.length) return;
  // One reconnect can refuse many scopes at once. Read the list once for the whole answer.
  let queued = false;
  const refresh = () => {
    if (queued) return;
    queued = true;
    queueMicrotask(() => { queued = false; showList(); });
  };
  listUpdates = portaqor.follow({ scopes }, {
    onReady: refresh, onChanged: refresh, onReset: refresh, onRefused: refresh,
    onEnd() { followed = []; },
  });
}

// Live changes must use the last submitted filter, even while another search is being typed.
search.addEventListener('submit', (event) => {
  event.preventDefault();
  query = search.elements.search.value;
  element('filter-query').textContent = query;
  element('active-filter').hidden = !query;
  shown = [];
  // A slow or failed search must never put the new filter above results of the old one.
  element('cases').replaceChildren();
  element('more').hidden = true;
  pages = 1;
  element('list-message').textContent = 'Searching…';
  showList();
});
element('clear-filter').addEventListener('click', () => {
  search.elements.search.value = '';
  search.elements.search.focus();
  search.requestSubmit();
});
search.elements.search.addEventListener('input', () => {
  if (query && !search.elements.search.value) search.requestSubmit();
});
element('more').addEventListener('click', () => { pages++; showList(); });

// ---------------------------------------------------------------- one case

let caseId, version, updates, edited;
/** While the case is on its way, in either direction, what is typed would be lost. */
const lock = (locked) => {
  form.elements.title.readOnly = form.elements.description.readOnly = locked;
  form.elements.account.disabled = locked;
};

async function open(id) {
  updates?.close();
  updates = undefined;
  opened++;
  caseId = id;
  form.reset();
  fileForm.reset();
  commentForm.reset();
  edited = false;
  version = undefined;
  lock(!!id);
  for (const name of ['case-message', 'file-message', 'comment-message', 'case-read', 'files-read', 'comments-read']) element(name).textContent = '';
  for (const name of ['files', 'comments']) {
    element(name).replaceChildren();
    element(`no-${name}`).hidden = true;
  }
  element('files-section').hidden = element('comments-section').hidden = !id;
  element('case-heading').textContent = id ? 'Case' : 'New case';
  element('case-notes').hidden = !id;
  if (id) element('case-notes').querySelector('a').href = `/case-notes?id=${encodeURIComponent(id)}`;
  element('delete-case').hidden = true;
  element('case-account').hidden = true;
  element('account-pages').hidden = true;
  element('account-pages').replaceChildren();
  form.elements.account.replaceChildren();
  if (!dialog.open) dialog.showModal();
  dialog.scrollTop = 0;
  if (!id) {
    form.elements.title.focus();
    return readAccounts();
  }
  const read = () => Promise.all([readCase(), readFiles(), readComments()]);
  updates = followPage({ name: 'case', key: id }, 'case.opened', { caseId: id }, {
    onReady: read, onReset: read, onChanged: read,
    onMessage: ({ type }) => { if (type === 'comment') readComments(); },
    onRefused: unavailable,
  });
}

const show = (name, error) => { element(name).textContent = explain(error); };

// A change may succeed even if reading the new state fails. Keep both outcomes until the next read.
function readFailed(part, error) {
  if (part !== 'case') element(`no-${part}`).hidden = true;
  const section = part === 'case' ? 'case details' : part;
  const reason = error.code === 'failed' && error.reference ? `Reference: ${error.reference}` : explain(error);
  element(`${part}-read`).textContent = `Could not refresh ${section}. ${reason}`;
}

async function readAccounts() {
  const current = question('accounts');
  try {
    const accounts = await portaqor.run('account.list', {});
    if (!current() || !accounts.items.length) return;
    // Read access alone does not grant permission to create a case under an account.
    accountOptions(form.elements.account, accounts, current);
    element('case-account').hidden = false;
  } catch (error) {
    if (current() && error.code !== 'denied') show('case-message', error);
  }
}

// The case has disappeared or this contact has lost access. Other tabs can still have its editor open.
function unavailable() {
  updates?.close();
  form.reset();
  for (const name of ['files', 'comments']) element(name).replaceChildren();
  dialog.close();
  showList();
}

async function readCase() {
  const current = question('case');
  try {
    const row = await portaqor.run('case.read', { id: caseId });
    if (!current()) return;
    element('case-read').textContent = '';
    element('case-heading').textContent = `Case ${row.smp_number}`;
    if (edited) {
      if (row['@version'] !== version) element('case-message').textContent = 'Someone else updated this case. Your changes are still here, unsaved.';
      return;
    }
    if (version === undefined) lock(false);
    version = row['@version'];
    element('delete-case').hidden = !version;
    form.elements.title.value = row.smp_title ?? '';
    form.elements.description.value = row.smp_description ?? '';
  } catch (error) {
    if (!current()) return;
    if (error.code === 'denied') unavailable();
    else readFailed('case', error);
  }
}

/**
 * Runs the work of a form of the dialog. When the dialog shows something else by the time it ends, it says nothing:
 * `work` asks `gone()` before it changes anything there, and calls `stay()` after it has changed what the dialog shows itself.
 */
function inDialog(target, message, busy, work) {
  let at = opened;
  const current = () => dialog.open && at === opened;
  return submit(target, element(message), busy, () => work(() => !current(), () => { at = opened; }), current);
}

form.addEventListener('input', () => { edited = true; });
form.addEventListener('submit', (event) => {
  event.preventDefault();
  inDialog(form, 'case-message', 'Saving…', async (gone, stay) => {
    const { title: { value: title }, description: { value: description } } = form.elements;
    if (caseId) {
      if (version === undefined) return 'The case is not loaded.';
      lock(true);
      try {
        await portaqor.run('case.update', { caseId, title, description, version });
        if (!gone()) {
          edited = false;
          await readCase();
        }
      } finally {
        if (!gone()) lock(false);
      }
    } else {
      const accountId = form.elements.account.value;
      lock(true);
      const creation = accountId
        ? portaqor.run('case.create-for-account', { accountId, title, description })
        : portaqor.run('case.create', { title, description });
      const { id } = await creation.finally(() => { if (!gone()) lock(false); });
      if (!gone()) {
        open(id);
        stay();
      }
    }
    await showList();
    return 'Saved.';
  });
});
element('delete-case').addEventListener('click', () => {
  if (!caseId || !version || form.querySelector('[aria-disabled="true"]')) return;
  if (!window.confirm(`Delete ${element('case-heading').textContent} and its related records? This cannot be undone.`)) return;
  inDialog(form, 'case-message', 'Deleting…', async (gone) => {
    lock(true);
    try {
      await portaqor.run('case.delete', { caseId, version });
      if (!gone()) dialog.close();
      await showList();
    } finally {
      if (!gone()) lock(false);
    }
  });
});
element('close').addEventListener('click', () => dialog.close());
dialog.addEventListener('close', () => {
  // The event is queued. A new visit may already have replaced the one that closed.
  if (dialog.open) return;
  opened++;
  updates?.close();
  updates = undefined;
  // The browser gives the focus back to the button that opened the dialog, unless the list was built again meanwhile.
  // Then the focus is nowhere: on the body, or still inside the closed dialog until the browser notices.
  const focused = document.activeElement;
  if (focused === document.body || dialog.contains(focused)) (rowButton(caseId) ?? element('new')).focus();
});

// ---------------------------------------------------------------- files of the case

async function readFiles() {
  const current = question('files');
  try {
    const { items } = await portaqor.run('case.files.list', { recordId: caseId });
    if (!current()) return;
    element('files-read').textContent = '';
    element('no-files').hidden = items.length !== 0;
    renew(element('files'), items.map((file) => create('li', {},
      withKey(`open ${file.id}`, create('button', { type: 'button', onclick: () => download(file) }, file.name)),
      create('span', { className: 'muted' }, `${file.size.toLocaleString()} bytes`),
      ...(file.mine ? [withKey(`delete ${file.id}`,
        create('button', { type: 'button', className: 'danger', ariaLabel: `Delete ${file.name}`, onclick: (event) => once(event.currentTarget, () => remove(file)) }, 'Delete'))] : []))), element('files-heading'));
  } catch (error) { if (current()) readFailed('files', error); }
}
async function download(file) {
  const at = opened;
  try { saveFile(await portaqor.download('case.files.download', { recordId: caseId, fileId: file.id })); }
  catch (error) { if (at === opened) show('file-message', error); }
}
async function remove(file) {
  if (!window.confirm(`Delete “${file.name}” from this case? This cannot be undone.`)) return;
  const at = opened;
  try {
    await portaqor.run('case.files.delete', { recordId: caseId, fileId: file.id });
    if (at !== opened) return;
    element('file-message').textContent = 'Deleted.';
    await readFiles();
  } catch (error) { if (at === opened) show('file-message', error); }
}
const fileForm = element('file-form');
fileForm.addEventListener('submit', (event) => {
  event.preventDefault();
  inDialog(fileForm, 'file-message', 'Uploading…', async (gone) => {
    const file = fileForm.elements.file.files[0];
    await portaqor.run('case.files.upload', { recordId: caseId }, { file });
    if (gone()) return;
    if (fileForm.elements.file.files[0] === file) fileForm.reset();
    await readFiles();
    return 'Uploaded.';
  });
});

// ---------------------------------------------------------------- comments of the case

async function readComments() {
  const current = question('comments');
  try {
    const { items } = await portaqor.run('case.comments', { caseId });
    if (!current()) return;
    element('comments-read').textContent = '';
    element('no-comments').hidden = items.length !== 0;
    const list = element('comments');
    const entries = items.map((row) => create('li', { className: row.mine ? 'mine' : '' },
      create('strong', {}, row.author || 'Case update'), create('span', {}, row.smp_text)));
    if (renew(list, entries)) list.scrollTop = list.scrollHeight;
  } catch (error) {
    if (!current()) return;
    readFailed('comments', error);
  }
  // The list or a refresh error can push the confirmation below a short dialog.
  const message = element('comment-message');
  if (message.textContent && document.activeElement === commentForm.querySelector('button')) message.scrollIntoView({ block: 'nearest' });
}
const commentForm = element('comment-form');
commentForm.addEventListener('submit', (event) => {
  event.preventDefault();
  inDialog(commentForm, 'comment-message', 'Sending…', async (gone) => {
    const { value: text } = commentForm.elements.text;
    await portaqor.run('case.comment', { caseId, text });
    if (gone()) return;
    // The next comment may be typed already.
    if (commentForm.elements.text.value === text) commentForm.reset();
    // A live update can supersede this read. The write already succeeded either way.
    readComments();
    return 'Comment sent.';
  });
});

element('new').addEventListener('click', () => open());
const announce = element('announce');
announce?.addEventListener('submit', (event) => {
  event.preventDefault();
  submit(announce, element('sent'), 'Sending…', async () => {
    await portaqor.run('maintenance.announce', { minutes: announce.elements.minutes.valueAsNumber });
    return 'Notice sent.';
  });
});
portaqor.addEventListener('signedout', () => {
  element('new').hidden = true;
  element('case-notes').querySelector('a').removeAttribute('href');
});
if (signedIn) showList();
