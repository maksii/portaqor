// The public page: one question without sign-in, and a job that only this visitor can open.
import { isFinal } from '/portaqor-client.js';
import { create, element, explain, maintenance, once, portaqor } from '/sample.js';

const form = element('status-form'), message = element('message');
const input = () => ({ caseNumber: form.elements.caseNumber.value, postcode: form.elements.postcode.value, captcha: form.elements.captcha.value });
const show = (row) => {
  message.replaceChildren(create('strong', {}, row.smp_title || 'Untitled case'), ': ',
    create('span', { className: 'badge' }, row['statuscode@label'] || 'Unknown'));
};
const reason = (error) => error.code === 'denied' ? 'No matching case. Check the case number and postcode on your letter.' : explain(error);

// Only the newest question shows: an answer to an earlier one can come later.
let questions = 0;

form.addEventListener('submit', async (event) => {
  event.preventDefault();
  const mine = ++questions;
  message.textContent = 'Searching…';
  try {
    const found = await portaqor.run('case.status', input());
    if (mine === questions) show(found);
  } catch (error) { if (mine === questions) message.textContent = reason(error); }
});

async function follow(job, mine) {
  const say = (text) => { if (mine === questions) message.textContent = text; };
  try {
    // The preview's job.finished has no message callback. Use one subscription for progress and public notices.
    const end = await new Promise((resolve, reject) => {
      const subscription = portaqor.follow({ jobs: [job] }, {
        onMessage: maintenance,
        onJob(state) {
          if (isFinal(state.state)) { subscription.close(); resolve(state); }
          else say(state.step ?? 'Waiting…');
        },
        onRefused() { subscription.close(); reject({ code: 'denied' }); },
        onEnd: reject,
      });
    });
    if (end.state !== 'succeeded') say(`The report was not created. Reference: ${end.reference ?? 'none'}`);
    else if (mine === questions) show(end.result);
  } catch (error) { say(reason(error)); }
  // A report that was started meanwhile has its own key there.
  if (sessionStorage.getItem('report')?.includes(job.id)) sessionStorage.removeItem('report');
}
element('report').addEventListener('click', (event) => once(event.currentTarget, async () => {
  if (!form.reportValidity()) return;
  const mine = ++questions;
  message.textContent = 'Starting…';
  try {
    const job = await portaqor.startJob('case.report', input());
    // The key opens the job, so it stays in this tab and never goes into an address.
    sessionStorage.setItem('report', JSON.stringify([job.id, job.key]));
    await follow(job, mine);
  } catch (error) { if (mine === questions) message.textContent = reason(error); }
}));
const running = sessionStorage.getItem('report');
if (running) follow(portaqor.job(...JSON.parse(running)), ++questions);
