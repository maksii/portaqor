// Case list with live updates, and one case in a dialog: form, files and comments.
import { saveFile } from '/portaqor-client.js';
import { create, element, explain, once, portaqor, renew, signedIn, submit } from '/sample.js';

const dialog = element('case'), form = element('case-form'), search = element('search');

// An answer can come after the visitor has gone on: searched again, or opened another case. It must not show then.
let opened = 0;
const asked = {};
/** Ask before a question of the kind; what it returns says later whether the answer is still the newest of the case that is shown. */
function question(kind) {
  const mine = (asked[kind] = (asked[kind] ?? 0) + 1), at = opened;
  return () => mine === asked[kind] && at === opened;
}

// ---------------------------------------------------------------- list

let shown = [], pages = 1, listUpdates;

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
      const answer = await portaqor.run('case.list', { search: search.elements.search.value, page: token });
      if (mine !== asked.list) return newest;
      items = [...items, ...answer.items];
      token = answer.nextToken;
    } while (token && --left > 0);
    shown = items;
    renew(element('cases'), shown.map((row) => create('tr', {},
      create('td', {}, row.smp_number ?? ''),
      create('td', {}, withKey(row.smp_caseid, create('button', { type: 'button', onclick: () => open(row.smp_caseid) }, row.smp_title ?? ''))),
      create('td', {}, row['statuscode@label'] ?? ''))), element('new'));
    // The last page takes "Show more" away, and the keyboard focus with it.
    if (!token && document.activeElement === element('more')) ([...element('cases').querySelectorAll('button')].at(-1) ?? element('new')).focus();
    element('more').hidden = !token;
    element('list-message').textContent = shown.length ? ''
      : search.elements.search.value ? 'No case title contains this.' : 'You have no cases.';
  } catch (error) {
    if (mine !== asked.list) return newest;
    element('list-message').textContent = explain(error);
  }
}

/** A page can follow 50 topics, so the first 49 rows are live and one topic is left for the dialog. */
async function showList() {
  await readList();
  listUpdates?.close();
  const scopes = shown.slice(0, 49).map((row) => ({ name: 'case', key: row.smp_caseid }));
  if (scopes.length) listUpdates = portaqor.follow({ scopes }, { onReady: readList, onChanged: readList, onReset: readList });
}

search.addEventListener('submit', (event) => { event.preventDefault(); shown = []; pages = 1; showList(); });
element('more').addEventListener('click', () => { pages++; showList(); });

// ---------------------------------------------------------------- one case

let caseId, version, updates, edited;
/** While the case is on its way, in either direction, what is typed would be lost. */
const lock = (locked) => { form.elements.title.readOnly = form.elements.description.readOnly = locked; };

async function open(id) {
  opened++;
  caseId = id;
  form.reset();
  edited = false;
  version = undefined;
  lock(!!id);
  for (const name of ['case-message', 'file-message', 'comment-message']) element(name).textContent = '';
  for (const name of ['files', 'comments']) element(name).replaceChildren();
  element('files-section').hidden = element('comments-section').hidden = !id;
  element('case-heading').textContent = id ? 'Case' : 'New case';
  element('case-notes').hidden = !id;
  if (id) element('case-notes').querySelector('a').href = `/case-notes?id=${encodeURIComponent(id)}`;
  if (!dialog.open) dialog.showModal();
  if (!id) return;
  const read = () => Promise.all([readCase(), readFiles(), readComments()]);
  updates = portaqor.follow({ scopes: [{ name: 'case', key: id }] },
    { onReady: read, onReset: read, onChanged: read, onMessage: readComments, onRefused: () => show('case-message', { code: 'denied' }) });
}

const show = (name, error) => { element(name).textContent = explain(error); };

async function readCase() {
  const current = question('case');
  try {
    const row = await portaqor.run('case.read', { id: caseId });
    if (!current()) return;
    element('case-heading').textContent = `Case ${row.smp_number}`;
    if (edited) {
      if (row['@version'] !== version) element('case-message').textContent = 'Somebody else has changed this case. Your changes are not saved.';
      return;
    }
    if (version === undefined) lock(false);
    version = row['@version'];
    form.elements.title.value = row.smp_title ?? '';
    form.elements.description.value = row.smp_description ?? '';
  } catch (error) { if (current()) show('case-message', error); }
}

/**
 * Runs the work of a form of the dialog. When the dialog shows something else by the time it ends, it says nothing:
 * `work` asks `gone()` before it changes anything there, and calls `stay()` after it has changed what the dialog shows itself.
 */
function inDialog(target, message, busy, work) {
  let at = opened;
  return submit(target, element(message), busy, async () => {
    const gone = () => at !== opened;
    try {
      const said = await work(gone, () => { at = opened; });
      return gone() ? '' : said;
    } catch (error) { if (!gone()) throw error; }
  });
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
      const { id } = await portaqor.run('case.create', { title, description });
      if (!gone()) {
        open(id);
        stay();
      }
    }
    await showList();
    return 'Saved.';
  });
});
element('close').addEventListener('click', () => dialog.close());
dialog.addEventListener('close', () => {
  opened++;
  updates?.close();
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
    renew(element('files'), items.map((file) => create('li', {},
      withKey(`open ${file.id}`, create('button', { type: 'button', onclick: () => download(file) }, file.name)), ` ${file.size} bytes `,
      ...(file.mine ? [withKey(`delete ${file.id}`,
        create('button', { type: 'button', ariaLabel: `Delete ${file.name}`, onclick: (event) => once(event.currentTarget, () => remove(file)) }, 'Delete'))] : []))), element('files-heading'));
  } catch (error) { if (current()) show('file-message', error); }
}
async function download(file) {
  const at = opened;
  try { saveFile(await portaqor.download('case.files.download', { recordId: caseId, fileId: file.id })); }
  catch (error) { if (at === opened) show('file-message', error); }
}
async function remove(file) {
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
    await portaqor.run('case.files.upload', { recordId: caseId }, { file: fileForm.elements.file.files[0] });
    if (gone()) return;
    fileForm.reset();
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
    const list = element('comments');
    const entries = items.map((row) => create('li', { className: row.mine ? 'mine' : '' }, `${row.author ?? 'Somebody'}: ${row.smp_text}`));
    if (renew(list, entries)) list.scrollTop = list.scrollHeight;
  } catch (error) { if (current()) show('comment-message', error); }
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
    await readComments();
  });
});

element('new').addEventListener('click', () => open());
if (signedIn) showList();
