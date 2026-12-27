// Starts an import of orders and shows its progress. A reload finds the imports that still run. Somebody who approves an
// import of another person opens /orders?job=<id>.
import { isFinal } from '/portaqor-client.js';
import { accountOptions, create, element, explain, followPage, once, portaqor, signedIn, submit } from '/sample.js';

const TEXTS = {
  queued: 'Waiting to start', running: 'Running', waiting: 'Waiting for approval', succeeded: 'Finished',
  partly_succeeded: 'Finished, but some orders failed', failed: 'Failed', cancelled: 'Stopped', denied: 'Access ended',
};

/**
 * An own import cannot be approved by the one who started it, so it gets a link for somebody else instead of the buttons.
 * `known` is the state from the list of jobs.
 */
function show(job, own, known, check = false) {
  const item = element('job').content.firstElementChild.cloneNode(true);
  const part = (name) => item.querySelector(`.${name}`), progress = item.querySelector('progress');
  item.dataset.job = job.id;
  // The list does not include the input. A completed file check identifies itself in the result.
  const number = `#${job.id.slice(-8).toUpperCase()}`;
  part('job-number').textContent = `${known ? 'Run' : check ? 'File check' : 'Import'} ${number}`;
  element('jobs-message').textContent = '';
  item.tabIndex = -1;
  const link = part('approver').querySelector('a');
  link.href = `/orders?job=${job.id}`;
  part('copy').addEventListener('click', async () => {
    try {
      await navigator.clipboard.writeText(link.href);
      if (!part('copy').hidden) part('message').textContent = 'Approval link copied.';
    } catch {
      if (!part('copy').hidden) part('message').textContent = 'Use the menu on the approval link to copy its address.';
    }
  });
  element('jobs').prepend(item);
  // A screen reader hears how a running import goes on. The ones that have ended are only there to be read.
  if (!(known && isFinal(known.state))) part('state').role = 'status';

  const act = (work) => (event) => once(event.currentTarget, async () => {
    part('message').textContent = '';
    try { await work(); }
    catch (error) { part('message').textContent = explain(error); }
  });
  const answer = (accepted) => act(() => job.sendInput('approval', { accepted, comment: null }));
  part('approve').addEventListener('click', answer(true));
  part('reject').addEventListener('click', answer(false));
  part('cancel').addEventListener('click', act(() => job.cancel()));

  const update = (state) => {
    const focused = document.activeElement;
    item.dataset.state = state.state;
    part('state').textContent = TEXTS[state.state] ?? state.state;
    part('step').textContent = isFinal(state.state) ? '' : state.step ?? '';
    progress.hidden = state.state !== 'running';
    if (state.percent !== undefined && state.percent !== null) progress.value = state.percent;
    part('review').hidden = part('approve').hidden = part('reject').hidden = own || state.state !== 'waiting';
    part('approver').hidden = part('copy').hidden = !own || state.state !== 'waiting';
    part('cancel').hidden = !own || isFinal(state.state);
    part('actions').hidden = part('approve').hidden && part('cancel').hidden;
    // A button that goes away would take the keyboard focus with it.
    if (item.contains(focused) && focused.closest('[hidden]')) item.focus();
  };
  // An import that has ended changes no more, and the list says all about it. Reading each one again would use up the
  // limit for calls, and then the import that still runs would wait for its turn.
  const followed = known && isFinal(known.state) ? Promise.resolve(known) : job.finished(update);
  followed.then((end) => {
    update(end);
    if (end.result) {
      const { imported, rejected, rowsChecked } = end.result;
      if (rowsChecked != null) {
        part('job-number').textContent = `File check ${number}`;
        const rows = count => count === 1 ? 'row' : 'rows';
        part('result').textContent = `${rowsChecked} ${rows(rowsChecked)} checked. ${rejected} invalid or duplicate ${rows(rejected)}. No orders added.`;
      } else part('result').textContent = `${imported} imported, ${rejected} not imported.`;
    }
    if (end.state === 'failed')
      part('message').textContent = [end.message, end.reference && `Reference: ${end.reference}`].filter(Boolean).join(' ');
  }, (error) => {
    progress.hidden = part('actions').hidden = part('approver').hidden = part('review').hidden = true;
    part('message').textContent = explain(error);
  });
}

const form = element('import-form');
form.elements.dryRun.addEventListener('change', () => {
  element('start-label').textContent = form.elements.dryRun.checked ? 'Check the file' : 'Start the import';
});
form.addEventListener('submit', (event) => {
  event.preventDefault();
  submit(form, element('import-message'), 'Uploading…', async () => {
    const { account, dryRun, file } = form.elements;
    const selected = file.files[0], check = dryRun.checked;
    const job = await portaqor.startJob('orders.import', { accountId: account.value, dryRun: check }, { file: selected });
    if (element('app').hidden) return;
    show(job, true, undefined, check);
    if (file.files[0] === selected) file.value = '';
    if (check) return 'File check started. No orders will be added.';
    return 'The import has started. You may close this page.';
  });
});

async function start() {
  try {
    const [accounts, jobs] = await Promise.all([
      form.hidden ? null : portaqor.run('account.list', {}).catch((error) => {
        element('import-message').textContent = explain(error);
        return { items: [] };
      }),
      portaqor.jobs().catch(() => null),
    ]);
    if (element('app').hidden) return;
    if (accounts) {
      if (accounts.items.length) accountOptions(form.elements.account, accounts, () => !element('app').hidden);
      else {
        form.elements.account.replaceChildren(create('option', { value: '' }, 'No accounts available'));
        for (const control of form.elements) control.disabled = true;
        element('import-message').textContent ||= 'You need access to an account to import orders.';
      }
    }
    if (!jobs) {
      element('jobs-message').textContent = 'We could not load your import history. Reload the page to try again.';
      return;
    }
    const own = new Map(jobs.filter((state) => state.type === 'orders.import').map((state) => [state.id, state]));
    const asked = new URLSearchParams(location.search).get('job')?.toLowerCase();
    // The list comes newest first, and each import is put at the top.
    for (const state of [...own.values()].reverse()) show(portaqor.job(state.id), true, state);
    if (asked && !own.has(asked)) show(portaqor.job(asked), false);
    if (!asked && !own.size) element('jobs-message').textContent = form.hidden
      ? 'Open the approval link from the person who started the import.' : 'No imports yet.';
  } catch (error) { element('jobs-message').textContent = explain(error); }
}
if (signedIn) {
  followPage({ name: 'page', key: 'orders' }, 'orders.opened', {}, {
    onMessage({ type }) {
      if (type === 'orders.changed') element('order-alert').textContent = 'An order changed. Check your order data before importing.';
    },
  });
  start();
}
