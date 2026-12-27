// Page and public calls at fixed arrival rates (k6). Every part that is not set is left out.
//   BASES        instances, comma separated      BIN            seconds of a time slice (0: no slices)
//   RATE         signed-in calls a second        DURATION       for example 60s
//   MIX          JSON [{"op":"ping","weight":1}]  START         when the signed-in load begins, such as 35s
//   STAGES       JSON [[rate,seconds],...]: the signed-in rate changes in these steps, instead of RATE
//   VUS          this many callers that each send the next call at once, instead of RATE
//   PUBLIC_RATE  public lookups a second, from ADDRESSES addresses (header X-Forwarded-For)
//   SLOW_RATE    calls of the slow outside service a second (operation price)
//   GREEDY_RATE  reads a second of one single contact
//   PAYLOAD      characters of a message
//   WARM         seconds at the start of the signed-in load that are not measured, in the same process and on the same connections
//   OVERLOAD     count refusal statuses and transport errors during the normal and overloaded phases
//   VUS_READY    callers that exist before the load begins, instead of a quarter of the rate
//   VUS_MOST     the most callers of an arrival rate, instead of twice the rate
//   PUBLIC_OP    the operation of the visitors: lookup (default), or hello, which needs no Dataverse
// Trends of calls that succeeded: ok (signed-in), public_ok, greedy_ok, price_ok; refused (429 or 503): refused, public_refused, ...
import http from 'k6/http';
import exec from 'k6/execution';
import { SharedArray } from 'k6/data';
import { Counter, Trend } from 'k6/metrics';
import { sleep } from 'k6';

const contacts = new SharedArray('contacts', () => JSON.parse(open('/load/contacts.json')));
const bases = __ENV.BASES.split(',');
const mix = JSON.parse(__ENV.MIX || '[{"op":"ping","weight":1}]');
const total = mix.reduce((sum, entry) => sum + entry.weight, 0);
const text = 'x'.repeat(Number(__ENV.PAYLOAD || 16));
const seconds = (value) => parseFloat(value) * (value.endsWith('h') ? 3600 : value.endsWith('m') ? 60 : 1);
const duration = __ENV.DURATION || '60s';
const stages = __ENV.STAGES ? JSON.parse(__ENV.STAGES) : null;
const bin = Number(__ENV.BIN || 0);
const length = stages ? stages.reduce((sum, stage) => sum + stage[1], 0) : seconds(duration);
const bins = bin > 0 ? Math.ceil(length / bin) + 2 : 0;

const added = new Trend('added', true);
const trends = {};
const counters = {};
for (const name of ['ok', 'refused', 'public_ok', 'public_refused', 'greedy_ok', 'greedy_refused', 'price_ok', 'price_refused']) trends[name] = new Trend(name, true);
for (const entry of mix) trends[`op_${entry.op}`] = new Trend(`op_${entry.op}`, true);
for (const name of ['errors', 'public_errors', 'greedy_errors', 'price_errors', 'saved', 'measured', 'cold', 'cold_failed', 'refused_bare']) counters[name] = new Counter(name);
const warm = Number(__ENV.WARM || 0);
const cold = new Trend('cold_ok', true);
// 0 means no HTTP response, including a reset or timeout.
const statuses = [0, 400, 401, 403, 409, 500, 502, 504];
for (const status of statuses) counters[`status_${status}`] = new Counter(`status_${status}`);
const overload = __ENV.OVERLOAD === 'true';
if (overload) {
  for (const status of [413, 415, 422, 429, 503, 'other']) counters[`status_${status}`] = new Counter(`status_${status}`);
  // k6 error codes for HTTP timeout and TCP errors. Never retain the error text.
  for (const code of [1000, 1050, 1200, 1201, 1202, 1210, 1211, 1212, 1213, 1220, 'other']) counters[`transport_${code}`] = new Counter(`transport_${code}`);
  counters.transport_eaddrnotavail = new Counter('transport_eaddrnotavail');
}
if (warm) {
  for (const status of [...statuses, 413, 415, 422, 429, 503, 'other']) counters[`cold_status_${status}`] = new Counter(`cold_status_${status}`);
  counters.cold_refused_bare = new Counter('cold_refused_bare');
}
for (let i = 0; i < bins; i++) {
  trends[`bin_ok_${i}`] = new Trend(`bin_ok_${i}`, true);
  counters[`bin_bad_${i}`] = new Counter(`bin_bad_${i}`);
}

const scenarios = {};
const arrival = (rate, exec, extra) => ({
  executor: 'constant-arrival-rate', exec, rate: Math.round(rate), timeUnit: '1s', duration: warm ? `${warm + seconds(duration)}s` : duration,
  preAllocatedVUs: Number(__ENV.VUS_READY || Math.max(20, Math.round(rate / 4))), maxVUs: Number(__ENV.VUS_MOST || Math.max(200, Math.round(rate * 2))), ...extra,
});
const start = __ENV.START ? { startTime: __ENV.START } : {};
if (stages) {
  const rates = stages.map((stage) => stage[0]);
  scenarios.signed = {
    executor: 'ramping-arrival-rate', exec: 'signed', startRate: rates[0], timeUnit: '1s',
    preAllocatedVUs: 500, maxVUs: Number(__ENV.MAX_VUS || 3000),
    stages: stages.map(([target, time]) => ({ target, duration: `${time}s` })),
  };
} else if (__ENV.VUS) {
  scenarios.signed = { executor: 'constant-vus', exec: 'signed', vus: Number(__ENV.VUS), duration, ...start };
} else if (Number(__ENV.RATE)) {
  scenarios.signed = arrival(Number(__ENV.RATE), 'signed', start);
}
if (Number(__ENV.PUBLIC_RATE)) scenarios.visitors = arrival(Number(__ENV.PUBLIC_RATE), 'visitor', start);
if (Number(__ENV.GREEDY_RATE)) scenarios.greedy = arrival(Number(__ENV.GREEDY_RATE), 'greedy', start);
if (Number(__ENV.SLOW_RATE)) scenarios.slow = arrival(Number(__ENV.SLOW_RATE), 'price', { duration: __ENV.SLOW_DURATION || duration, maxVUs: 1000 });

export const options = {
  summaryTrendStats: ['count', 'avg', 'p(50)', 'p(95)', 'p(99)', 'max'],
  scenarios,
  discardResponseBodies: true,
};

const writes = { save: true, notify: true };
const bodies = {
  ping: () => ({ echo: text }),
  read: (who) => ({ itemId: who.items[0] }),
  list: () => ({}),
  save: (who) => ({ itemId: who.items[0], payload: text }),
  notify: (who) => ({ itemId: who.items[0] }),
  price: () => ({}),
};

function call(op, who, params) {
  const headers = { Origin: 'https://customers.portaqor.test', 'Portaqor-Client': '1.0.0', 'Content-Type': 'application/json', ...params };
  if (who) headers.Authorization = `Bearer ${who.token}`;
  const base = bases[Math.floor(Math.random() * bases.length)];
  return http.post(`${base}/v1/customers/operations/${op}`, JSON.stringify(params?.body ?? bodies[op](who)), { headers, tags: { name: op }, timeout: op === 'price' ? '60s' : '30s' });
}

function record(name, response) {
  const duration = response.timings.duration;
  if (response.status === 200) trends[`${name}_ok`].add(duration);
  else if (response.status === 429 || response.status === 503) trends[`${name}_refused`].add(duration);
  else counters[`${name}_errors`].add(1);
}

export function signed() {
  const isCold = warm > 0 && exec.instance.currentTestRunDuration < warm * 1000;
  const n = exec.scenario.iterationInTest;
  // The first contact is the greedy one.
  const who = contacts[1 + (n % (contacts.length - 1))];
  let pick = Math.random() * total;
  const { op } = mix.find((entry) => (pick -= entry.weight) < 0) ?? mix[0];
  const headers = writes[op] ? { 'Idempotency-Key': `k6-${exec.vu.idInTest}-${n}-${Date.now()}` } : {};
  const response = call(op, who, headers);

  const status = response.status;
  const time = response.timings.duration;
  if (isCold) {
    counters.cold.add(1);
    if (status === 200) cold.add(time);
    else {
      counters.cold_failed.add(1);
      (counters[`cold_status_${status}`] ?? counters.cold_status_other).add(1);
      if ((status === 429 || status === 503) && !response.headers['Retry-After']) counters.cold_refused_bare.add(1);
    }
    return;
  }
  if (warm) counters.measured.add(1);
  trends[`op_${op}`].add(time);
  if (status === 200) {
    trends.ok.add(time);
    if (op === 'save') counters.saved.add(1);
    const header = response.headers['Perf-Added-Ms'];
    if (header !== undefined) added.add(Number(header));
  } else if (status === 429 || status === 503) {
    trends.refused.add(time);
    if (overload) counters[`status_${status}`].add(1);
    if (!response.headers['Retry-After']) counters.refused_bare.add(1);
    // As the browser client does, a little apart from each other.
    if (__ENV.PATIENT === 'true') sleep(Number(response.headers['Retry-After'] || 1) * (1 + Math.random() / 4));
  } else {
    counters.errors.add(1);
    (counters[`status_${status}`] ?? counters.status_other)?.add(1);
    if (overload && status === 0) {
      // k6 groups several dial errors under 1213. Count the Linux address error separately.
      if (response.error?.includes('cannot assign requested address')) counters.transport_eaddrnotavail.add(1);
      else (counters[`transport_${response.error_code}`] ?? counters.transport_other).add(1);
    }
    if (status === 0 && __ENV.PATIENT === 'true') sleep(1 + Math.random());
  }

  if (bins) {
    const i = Math.min(bins - 1, Math.floor(exec.instance.currentTestRunDuration / 1000 / bin));
    if (status === 200) trends[`bin_ok_${i}`].add(time);
    else counters[`bin_bad_${i}`].add(1);
  }
}

// One address in ADDRESSES, as a trusted proxy would name it. Each lookup asks for another row.
export function visitor() {
  const n = exec.scenario.iterationInTest;
  const address = n % Number(__ENV.ADDRESSES || 100);
  const who = n % contacts.length;
  record('public', call(__ENV.PUBLIC_OP || 'lookup', null, { 'X-Forwarded-For': `10.200.${Math.floor(address / 250)}.${(address % 250) + 1}`, body: { name: `Item ${who}.0` } }));
}

export function greedy() {
  record('greedy', call('read', contacts[0], {}));
}

export function price() {
  const who = contacts[exec.scenario.iterationInTest % contacts.length];
  record('price', call('price', who, {}));
}

export function handleSummary(data) {
  return { stdout: JSON.stringify(data.metrics) };
}
