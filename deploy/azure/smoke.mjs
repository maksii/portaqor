// Smoke test of a deployed sample host, from outside, as the pages of a portal see it. It needs Node 24 or newer.
//
//   node deploy/azure/smoke.mjs url=https://<service> origin=https://<portal> site=<site> case-number=<number> postcode=<postcode>
//
// case-number and postcode name one case that exists in your test data: the public status and its job are asked about it.
// Optional: case-id=<ID of that case> with the variable PORTAQOR_FLOW_KEY sends one note as the caller "flow", which writes a comment on the
// case. The variable PORTAQOR_TOKEN, a portal token of a test contact, adds the signed-in calls. Neither is printed.
// It takes about four minutes, because it follows a stream until the service ends it. The sample allows five public calls about one case
// number an hour and a run makes three, so a second run within the hour answers 429 to some of them.
import { randomBytes, randomUUID } from 'node:crypto';

const settings = Object.fromEntries(process.argv.slice(2).map((argument) => argument.split(/=(.*)/s).slice(0, 2)));
const missing = ['url', 'origin', 'site', 'case-number', 'postcode'].filter((name) => !settings[name]);
if (missing.length) {
  console.error(`Missing: ${missing.join(', ')}. See the head of this file.`);
  process.exit(2);
}

const { url, origin, site } = settings;
let failed = 0;
function check(name, good, seen = '') {
  console.log(`${good ? 'ok  ' : 'FAIL'} ${name} ${seen}`);
  if (!good) failed++;
}

const key = () => randomBytes(32).toString('base64url');
const page = { Origin: origin, 'Content-Type': 'application/json', 'Portaqor-Client': '1.0.0', Accept: 'application/json' };

async function status(name, expected, path, { method, body, headers, base = url } = {}) {
  const response = await fetch(new URL(path, base), {
    method: method ?? (body === undefined ? 'GET' : 'POST'),
    headers,
    body: body === undefined ? undefined : JSON.stringify(body),
    redirect: 'manual',
    signal: AbortSignal.timeout(60_000),
  });
  const text = await response.text();
  check(name, response.status === expected, `[${response.status}]`);
  return { response, text, json: () => (text ? JSON.parse(text) : {}) };
}

await status('health/live', 200, '/health/live');
await status('health/ready', 200, '/health/ready');
const dependencies = await status('health/dependencies', 200, '/health/dependencies');
check('Dataverse and PostgreSQL are available', !dependencies.text.includes('unavailable'), dependencies.text);
await status('plain HTTP is sent to HTTPS', 301, '/health/live', { base: url.replace(/^https:/, 'http:') });
await status('the staff page asks for a sign-in', 302, '/admin');
const signIn = await status('the staff sign-in goes to the identity provider', 302, '/admin/sign-in');
check('that is Microsoft Entra ID', signIn.response.headers.get('location')?.startsWith('https://login.microsoftonline.com/') === true);

const list = `/v1/${site}/operations/case.list`;
const preflight = await status('preflight of the portal', 204, list, { method: 'OPTIONS', headers: { Origin: origin, 'Access-Control-Request-Method': 'POST' } });
check('the preflight allows the portal', preflight.response.headers.get('access-control-allow-origin') === origin);
await status('a foreign origin', 403, list, { body: {}, headers: { ...page, Origin: 'https://other.example' } });
await status('a signed-in operation without a token', 401, list, { body: {}, headers: { ...page, 'Idempotency-Key': key() } });
await status('a token of nobody', 401, list, { body: {}, headers: { ...page, Authorization: 'Bearer not-a-token', 'Idempotency-Key': key() } });

const question = { caseNumber: settings['case-number'], postcode: settings.postcode, captcha: 'person' };
await status('public operation, right postcode', 200, `/v1/${site}/operations/case.status`, { body: question, headers: page });
await status('public operation, wrong postcode', 403, `/v1/${site}/operations/case.status`, { body: { ...question, postcode: '00000' }, headers: page });

const jobKey = key();
const job = await status('public job starts', 202, `/v1/${site}/jobs/case.report`, { body: question, headers: { ...page, 'Idempotency-Key': jobKey } });
if (job.response.status === 202) {
  const { id } = job.json();
  const headers = { ...page, 'Portaqor-Job-Key': jobKey };
  const started = Date.now();
  const seconds = () => (Date.now() - started) / 1000;
  const stream = await fetch(new URL(`/v1/${site}/events`, url), {
    method: 'POST',
    headers: { ...headers, Accept: 'text/event-stream' },
    body: JSON.stringify({ jobs: [id] }),
    signal: AbortSignal.timeout(300_000),
  });
  check('the live stream opens', stream.status === 200, `[${stream.status}]`);
  let pending = '', heartbeats = 0, timedOut = false;
  let first, current;
  for await (const chunk of stream.body.pipeThrough(new TextDecoderStream())) {
    const frames = (pending + chunk).split(/\r?\n\r?\n/);
    pending = frames.pop();
    for (const frame of frames) {
      if (frame === ': alive') heartbeats++;
      const event = /^event: (.+)$/m.exec(frame)?.[1];
      if (!event) continue;
      const data = JSON.parse(/^data: (.+)$/m.exec(frame)[1]);
      if (event === 'ready' && first === undefined) {
        first = seconds();
        check('the job subscription is allowed', data.refused.length === 0);
      }
      // The job can finish before the stream opens. Its earlier events are not replayed.
      if ((event === 'ready' && !current) || event === 'reset') {
        const read = await status('the visitor reads the job', 200, `/v1/${site}/jobs/${id}`, { headers });
        if (read.response.ok) current = read.json();
      }
      if (event === 'job' && data.id === id && data.version > (current?.version ?? -1)) current = data;
      if (event === 'end') timedOut = data.reason === 'time';
    }
  }
  const lasted = seconds();
  check('the stream is ready at once', first < 5, `${first?.toFixed(2)} s`);
  check('the job succeeded', current?.id === id && current.state === 'succeeded');
  check('heartbeats', heartbeats >= 10, String(heartbeats));
  check('the stream ends by itself after about 200 s', timedOut && lasted > 190 && lasted < 220, `${lasted.toFixed(1)} s`);
}

await status('a webhook of Dataverse with a wrong key', 401, '/v1/hooks/dataverse/case-changed', { body: {}, headers: { 'Content-Type': 'application/json', 'x-portaqor-key': key() } });

if (settings['case-id'] && process.env.PORTAQOR_FLOW_KEY) {
  const note = { caseId: settings['case-id'], text: `Smoke test note ${randomBytes(4).toString('hex')}` };
  const headers = { 'Content-Type': 'application/json', 'x-api-key': process.env.PORTAQOR_FLOW_KEY, 'x-event-id': randomUUID() };
  await status('flow with a wrong key', 401, '/v1/hooks/flow/case.note', { body: note, headers: { ...headers, 'x-api-key': key() } });
  await status('flow sends a note', 202, '/v1/hooks/flow/case.note', { body: note, headers });
  await status('flow sends it again', 202, '/v1/hooks/flow/case.note', { body: note, headers });
  console.log(`     the case has one comment "${note.text}"`);
} else {
  console.log('skip the call of the caller "flow": case-id and PORTAQOR_FLOW_KEY');
}

if (process.env.PORTAQOR_TOKEN) {
  const signed = () => ({ ...page, Authorization: `Bearer ${process.env.PORTAQOR_TOKEN}`, 'Idempotency-Key': key() });
  const cases = await status('the contact lists its cases', 200, list, { body: {}, headers: signed() });
  const [mine] = cases.json().items ?? [];
  if (mine) await status('the contact reads a case', 200, `/v1/${site}/operations/case.read`, { body: { id: mine.smp_caseid }, headers: signed() });
  await status('a case that is not the contact\'s', 403, `/v1/${site}/operations/case.read`, { body: { id: randomUUID() }, headers: signed() });
} else {
  console.log('skip the signed-in calls: PORTAQOR_TOKEN');
}

console.log(failed ? `${failed} failed` : 'all passed');
process.exitCode = failed ? 1 : 0;
