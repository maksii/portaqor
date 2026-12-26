// Starts an import of orders and shows its progress. A reload finds the imports that still run. Somebody who approves an
// import of another person opens /orders?job=<id>.
import { isFinal } from '/portaqor-client.js';
import { create, element, explain, followPage, once, portaqor, signedIn, submit } from '/sample.js';

const TEXTS = {
  queued: 'Waiting to start', running: 'Running', waiting: 'Waiting for approval', succeeded: 'Finished',
  partly_succeeded: 'Finished, but some orders failed', failed: 'Failed', cancelled: 'Stopped', denied: 'You may not do this any longer',
};

/**
 * An own import cannot be approved by the one who started it, so it gets a link for somebody else instead of the buttons.
 * `known` is the state from the list of jobs.
 */
function show(job, own, known) {
  const item = element('job').content.firstElementChild.cloneNode(true);
  const part = (name) => item.querySelector(`.${name}`), progress = item.querySelector('progress');
  item.dataset.job = job.id;
  item.tabIndex = -1;
  part('approver').querySelector('a').href = `/orders?job=${job.id}`;
  element('jobs').prepend(item);
  // A screen reader hears how a running import goes on. The ones that have ended are only there to be read.
  if (!(known && isFinal(known.state))) part('state').role = 'status';

  const act = (work) => (event) => once(event.currentTarget, async () => {
    try { await work(); part('message').textContent = ''; }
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
    progress.hidden = isFinal(state.state);
    if (state.percent !== undefined && state.percent !== null) progress.value = state.percent;
    part('approve').hidden = part('reject').hidden = own || state.state !== 'waiting';
    part('approver').hidden = !own || state.state !== 'waiting';
    part('cancel').hidden = isFinal(state.state);
    // A button that goes away would take the keyboard focus with it.
    if (focused.hidden && item.contains(focused)) item.focus();
  };
  // An import that has ended changes no more, and the list says all about it. Reading each one again would use up the
  // limit for calls, and then the import that still runs would wait for its turn.
  const followed = known && isFinal(known.state) ? Promise.resolve(known) : job.finished(update);
  followed.then((end) => {
    update(end);
    if (end.result) part('result').textContent = `${end.result.imported} imported, ${end.result.rejected} not imported.`;
    if (end.state === 'failed')
      part('message').textContent = [end.message, end.reference && `Reference: ${end.reference}`].filter(Boolean).join(' ');
  }, (error) => {
    progress.hidden = true;
    part('message').textContent = explain(error);
  });
}

const form = element('import-form');
form.addEventListener('submit', (event) => {
  event.preventDefault();
  submit(form, element('import-message'), 'Uploading…', async () => {
    const { account, dryRun, file } = form.elements;
    show(await portaqor.startJob('orders.import', { accountId: account.value, dryRun: dryRun.checked }, { file: file.files[0] }), true);
    file.value = '';
    return 'The import has started. You may close this page.';
  });
});

async function start() {
  try {
    const [{ items }, jobs] = await Promise.all([portaqor.run('account.list', {}), portaqor.jobs()]);
    form.elements.account.replaceChildren(...items.map((row) => create('option', { value: row.accountid }, row.name)));
    const own = new Map(jobs.filter((state) => state.type === 'orders.import').map((state) => [state.id, state]));
    const asked = new URLSearchParams(location.search).get('job')?.toLowerCase();
    // The list comes newest first, and each import is put at the top.
    for (const state of [...own.values()].reverse()) show(portaqor.job(state.id), true, state);
    if (asked && !own.has(asked)) show(portaqor.job(asked), false);
  } catch (error) { element('import-message').textContent = explain(error); }
}
if (signedIn) {
  followPage({ name: 'page', key: 'orders' }, 'orders.opened', {});
  start();
}
