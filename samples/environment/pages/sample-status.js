// The public page: one question without sign-in, and a job that only this visitor can open.
import { isFinal } from '/portaqor-client.js';
import { create, element, explain, maintenance, once, portaqor } from '/sample.js';

const form = element('status-form'), message = element('message');
const input = () => ({ caseNumber: form.elements.caseNumber.value, postcode: form.elements.postcode.value, captcha: form.elements.captcha.value });
const answer = (...content) => {
  message.replaceChildren(...content);
  // On a phone the answer can be below both buttons and the help text. Leave the keyboard focus alone.
  if (document.activeElement === document.body || form.querySelector('button:focus')) message.scrollIntoView({ block: 'nearest' });
};
const show = (row) => answer(create('strong', {}, row.smp_title || 'Untitled case'), ': ',
  create('span', { className: 'badge' }, row['statuscode@label'] || 'Unknown'));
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
  } catch (error) { if (mine === questions) answer(reason(error)); }
});

// Only needed for the 1.0 client. The current client stores and validates named jobs itself.
function inTab(work) {
  try { return work(sessionStorage); }
  catch { element('report-help').textContent = 'Keep this tab open. Your browser cannot resume the report after a reload.'; }
}

async function follow(job, mine) {
  const say = (text) => { if (mine === questions) answer(text); };
  try {
    // The 1.0 client's job.finished has no message callback. One subscription carries progress and public notices.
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
  if (portaqor.forgetJob) portaqor.forgetJob('report', job);
  else inTab((tab) => {
    if (tab.getItem('report') === JSON.stringify([job.id, job.key])) tab.removeItem('report');
  });
}
element('report').addEventListener('click', (event) => once(event.currentTarget, async () => {
  if (!form.reportValidity()) return;
  const mine = ++questions;
  message.textContent = 'Starting…';
  try {
    const job = await portaqor.startJob('case.report', input(), { remember: 'report' });
    // The key opens the job, so it stays in this tab and never goes into an address.
    if (!portaqor.resumeJob) inTab((tab) => tab.setItem('report', JSON.stringify([job.id, job.key])));
    await follow(job, mine);
  } catch (error) { if (mine === questions) answer(reason(error)); }
}));
if (portaqor.resumeJob) {
  const job = await portaqor.resumeJob('report');
  if (job) follow(job, ++questions);
} else {
  const running = inTab((tab) => tab.getItem('report'));
  if (running) {
    try { follow(portaqor.job(...JSON.parse(running)), ++questions); }
    catch {
      inTab((tab) => tab.removeItem('report'));
      answer('The previous report could not be reopened. Enter the details from your letter to check the status.');
    }
  }
}
