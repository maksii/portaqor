import { readFileSync } from 'node:fs';
import { caseId } from '../../samples/environment/mirage/model.mjs';
import { rows, unique } from './data.mjs';
import { backend, compose, expect, openCase, test } from './pw.mjs';

// Send the connector request from outside the browser. Only the test process knows the key.
const connector = JSON.parse(readFileSync(new URL('../../deploy/power-automate/portaqor.swagger.json', import.meta.url)));
const [route, operation] = Object.entries(connector.paths).find(([, path]) => path.post.operationId === 'SendEvent');
const url = new URL(route.replace('{caller}', 'flow').replace('{event}', 'case.note'), backend);
const keyHeader = connector.securityDefinitions.api_key.name;
const eventHeader = operation.post.parameters.find((parameter) => parameter.in === 'header').name;

test('a Power Automate event reaches the open case once after a retry @every-browser', async ({ open }) => {
  const first = await openCase(await open('ada'), 'C-1001');
  const other = await openCase(await open('bram'), 'C-1002');
  await expect(first.locator('#comments li').first()).toBeVisible();
  await expect(other.locator('#comments li').first()).toBeVisible();

  const text = `From a flow ${unique()}`;
  const eventId = `flow-${unique()}`;
  const send = (headers) => fetch(url, {
    method: 'POST', redirect: 'error',
    headers: { 'content-type': connector.consumes[0], ...headers },
    body: JSON.stringify({ caseId: caseId(1), text }),
  });
  const credentials = { [keyHeader]: process.env.PQ_FLOW_KEY };
  expect((await send({ [eventHeader]: eventId })).status).toBe(401);
  expect((await send(credentials)).status).toBe(400);
  const deliver = async () => {
    const response = await send({ ...credentials, [eventHeader]: eventId });
    expect(response.status).toBe(202);
    return (await response.json()).reference;
  };
  const reference = await deliver();
  expect(reference).toBeTruthy();
  expect(await deliver()).toBe(reference);

  const note = first.locator('#comments li').filter({ hasText: text });
  await expect(note).toBeVisible();
  await expect(note).not.toHaveClass('mine');
  await expect(other.locator('#comments li').filter({ hasText: text })).toHaveCount(0);
  const notes = await rows(`smp_comments?$select=_smp_caseid_value&$filter=smp_text eq '${text}'`);
  expect(notes.map((row) => row._smp_caseid_value)).toEqual([caseId(1)]);
  const logs = compose('logs', '--no-log-prefix', 'proxy', 'host-a', 'host-b');
  expect(logs.includes(process.env.PQ_FLOW_KEY), 'connector key in server logs').toBe(false);
});
