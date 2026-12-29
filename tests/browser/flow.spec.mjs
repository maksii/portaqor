import { readFileSync } from 'node:fs';
import { caseId } from '../../samples/environment/mirage/model.mjs';
import { rows, unique } from './data.mjs';
import { compose, composeProxy, expect, openCase, test } from './pw.mjs';

// Send the connector request from outside the browser. Only the test process knows the key.
const connector = JSON.parse(readFileSync(new URL('../../deploy/power-automate/portaqor.swagger.json', import.meta.url)));
const [route, operation] = Object.entries(connector.paths).find(([, path]) => path.post.operationId === 'SendEvent');
// Check the published contract against the requests. Never let a document choose a destination or credential header.
const keyHeader = 'x-api-key';
const eventHeader = 'x-event-id';
const contentType = 'application/json';

test.beforeAll(() => {
  expect(route).toBe('/v1/hooks/{caller}/{event}');
  expect(connector.securityDefinitions.api_key).toMatchObject({ in: 'header', name: keyHeader });
  expect(operation.post.parameters.find(parameter => parameter.in === 'header')?.name).toBe(eventHeader);
  expect(connector.consumes[0]).toBe(contentType);
});

test('a connector job sends the Order Desk notice only to its role', async ({ open }) => {
  const ada = await open('ada', '/orders');
  const bram = await open('bram', '/orders');
  for (const page of [ada, bram]) {
    await page.evaluate(async () => {
      const { portaqor } = await import('/sample.js');
      window.orderUpdates = [];
      await new Promise((resolve, reject) => portaqor.follow({ scopes: [{ name: 'page', key: 'orders' }] }, {
        onReady: resolve, onEnd: reject,
        onMessage(message) { if (message.type === 'orders.changed') window.orderUpdates.push(message.data); },
      }));
    });
  }

  const orderUrl = new URL('/v1/hooks/orderflow/order.changed', composeProxy());
  const body = JSON.stringify({ number: 'SO-1001', eventId: unique(), roles: ['Order Approver'] });
  const send = key => fetch(orderUrl, {
    method: 'POST', redirect: 'error', body, headers: { 'content-type': contentType, [keyHeader]: key },
  });
  expect((await send(process.env.PQ_FLOW_KEY)).status).toBe(401);
  const answer = await send(process.env.PQ_ORDER_KEY);
  expect(answer.status).toBe(202);
  await expect(ada.locator('#order-alert')).toHaveText('An order changed. Check your order data before importing.');
  // Wait for a later message to pass through both streams before checking the count.
  await ada.evaluate(async () => (await import('/sample.js')).portaqor.run('maintenance.announce', { minutes: 15 }));
  for (const page of [ada, bram]) await expect(page.locator('header [data-maintenance]')).toHaveText(/^Planned maintenance/);
  expect(await ada.evaluate(() => window.orderUpdates)).toEqual([{}]);
  expect(await bram.evaluate(() => window.orderUpdates)).toEqual([]);
});

test('a Power Automate event reaches the open case once after a retry @every-browser', async ({ open }) => {
  const first = await openCase(await open('ada'), 'C-1001');
  const other = await openCase(await open('bram'), 'C-1002');
  await expect(first.locator('#comments li').first()).toBeVisible();
  await expect(other.locator('#comments li').first()).toBeVisible();

  const url = new URL('/v1/hooks/flow/case.note', composeProxy());
  const text = `From a flow ${unique()}`;
  const eventId = `flow-${unique()}`;
  const send = (headers) => fetch(url, {
    method: 'POST', redirect: 'error',
    headers: { 'content-type': contentType, ...headers },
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
