// Calls at a fixed arrival rate (k6). Settings come from the environment:
//   BASES   instances, comma separated        RATE      calls a second         DURATION  for example 60s
//   MIX     JSON, such as [{"op":"ping","weight":1},{"op":"read","weight":1}]  PAYLOAD   characters of a message
// Every call takes the next contact and a random instance, so there are no sticky sessions. The summary goes to standard output as JSON.
import http from 'k6/http';
import exec from 'k6/execution';
import { SharedArray } from 'k6/data';
import { Counter, Rate, Trend } from 'k6/metrics';

const contacts = new SharedArray('contacts', () => JSON.parse(open('/load/contacts.json')));
const bases = __ENV.BASES.split(',');
const mix = JSON.parse(__ENV.MIX);
const total = mix.reduce((sum, entry) => sum + entry.weight, 0);
const text = 'x'.repeat(Number(__ENV.PAYLOAD));
const rate = Number(__ENV.RATE);

const times = {};
for (const entry of mix) times[entry.op] = new Trend(`op_${entry.op}`, true);
const added = new Trend('added', true);
const failed = new Rate('failed_calls');
const statuses = {};
for (const status of [0, 400, 401, 403, 409, 429, 500, 503]) statuses[status] = new Counter(`status_${status}`);

const bodies = {
  ping: () => ({ echo: text }),
  read: (who) => ({ itemId: who.items[0] }),
  list: () => ({}),
  save: (who) => ({ itemId: who.items[0], payload: text }),
  notify: (who) => ({ itemId: who.items[0] }),
};
const writes = { save: true, notify: true };

export const options = {
  summaryTrendStats: ['count', 'avg', 'p(50)', 'p(95)', 'p(99)', 'max'],
  scenarios: {
    load: {
      executor: 'constant-arrival-rate',
      rate,
      timeUnit: '1s',
      duration: __ENV.DURATION,
      preAllocatedVUs: Math.max(50, rate / 4),
      maxVUs: Math.max(200, rate * 2),
    },
  },
};

export default function () {
  const n = exec.scenario.iterationInTest;
  const who = contacts[n % contacts.length];
  let pick = Math.random() * total;
  const { op } = mix.find((entry) => (pick -= entry.weight) < 0) ?? mix[0];
  const headers = {
    Authorization: `Bearer ${who.token}`,
    Origin: 'https://customers.portaqor.test',
    'Portaqor-Client': '1.0.0',
    'Content-Type': 'application/json',
  };
  if (writes[op]) headers['Idempotency-Key'] = `k6-${exec.vu.idInTest}-${n}-${Date.now()}`;
  const base = bases[Math.floor(Math.random() * bases.length)];
  const response = http.post(`${base}/v1/customers/operations/${op}`, JSON.stringify(bodies[op](who)), { headers, tags: { name: op } });

  times[op].add(response.timings.duration);
  const header = response.headers['Perf-Added-Ms'];
  if (header !== undefined) added.add(Number(header));
  failed.add(response.status !== 200);
  if (response.status !== 200 && statuses[response.status]) statuses[response.status].add(1);
}

export function handleSummary(data) {
  return { stdout: JSON.stringify(data.metrics) };
}
