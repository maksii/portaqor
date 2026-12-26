// Starts jobs at a fixed or changing arrival rate (k6). Settings come from the environment:
//   BASE      one instance that answers pages
//   STAGES    JSON, such as [{"seconds":60,"rate":100},{"seconds":20,"rate":1000,"ramp":true}]; a stage without ramp starts at its rate
//   MS        how long each job takes
// Every start takes the next contact. The summary goes to standard output as JSON; api_bNN is the time of the start call in the NN-th ten seconds.
import http from 'k6/http';
import exec from 'k6/execution';
import { SharedArray } from 'k6/data';
import { Counter, Trend } from 'k6/metrics';

const contacts = new SharedArray('contacts', () => JSON.parse(open('/load/contacts.json')));
const stages = JSON.parse(__ENV.STAGES);
const total = stages.reduce((sum, stage) => sum + stage.seconds, 0);
const accepted = new Counter('accepted');
const refused = new Counter('refused');
const limited = new Counter('limited');
const startTime = new Trend('start_call', true);
const buckets = [];
for (let i = 0; i <= Math.ceil(total / 10); i++) buckets.push(new Trend(`api_b${String(i).padStart(2, '0')}`, true));

const steps = [];
let previous = stages[0].rate;
for (const stage of stages) {
  if (!stage.ramp && stage.rate !== previous) steps.push({ duration: '0s', target: stage.rate });
  steps.push({ duration: `${stage.seconds}s`, target: stage.rate });
  previous = stage.rate;
}
const peak = Math.max(...stages.map((stage) => stage.rate));

export const options = {
  summaryTrendStats: ['count', 'avg', 'p(50)', 'p(95)', 'p(99)', 'max'],
  scenarios: {
    load: {
      executor: 'ramping-arrival-rate',
      startRate: stages[0].rate,
      timeUnit: '1s',
      stages: steps,
      preAllocatedVUs: Math.max(50, Math.ceil(peak / 4)),
      maxVUs: Math.max(200, peak * 2),
    },
  },
};

export default function () {
  const n = exec.scenario.iterationInTest;
  const who = contacts[n % contacts.length];
  const response = http.post(`${__ENV.BASE}/v1/customers/jobs/tick`, JSON.stringify({ milliseconds: Number(__ENV.MS) }), {
    headers: {
      Authorization: `Bearer ${who.token}`,
      Origin: 'https://customers.portaqor.test',
      'Portaqor-Client': '1.0.0',
      'Content-Type': 'application/json',
      'Idempotency-Key': `job-${exec.vu.idInTest}-${n}-${Date.now()}`,
    },
  });

  if (response.status === 202) accepted.add(1);
  else if (response.status === 429) limited.add(1);
  else refused.add(1);
  startTime.add(response.timings.duration);
  const bucket = Math.floor((Date.now() - exec.scenario.startTime) / 10000);
  if (bucket >= 0 && bucket < buckets.length) buckets[bucket].add(response.timings.duration);
}

export function handleSummary(data) {
  return { stdout: JSON.stringify(data.metrics) };
}
