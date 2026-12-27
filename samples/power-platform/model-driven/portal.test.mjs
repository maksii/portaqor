import assert from 'node:assert/strict';
import test from 'node:test';
import { connect, fake, navigation, reported, setup, until } from '../../../src/client/tests/unit/page.ts';
import './portal.js';

setup();
const { mount } = globalThis.PortaqorOrderReview;
const first = 'abcdef00-0000-4000-8000-000000000001';
const second = 'abcdef00-0000-4000-8000-000000000002';
const element = orderId => ({ dataset: { orderId }, textContent: 'stale' });
const review = key => ({ type: 'order.review.requested', scope: 'order', key, data: {} });

test('no subscription for a missing element, malformed key or cancelled page', () => {
  const client = { mount: () => assert.fail('Unexpected subscription') };
  mount(client, null)();
  for (const raw of [undefined, '', first + '}', '00000000-0000-0000-0000-000000000000', 'not-an-order']) {
    const output = element(raw);
    mount(client, output)();
    assert.equal(output.textContent, '');
  }
  mount(client, element(first), AbortSignal.abort())();
});

test('the real client shares the stream, filters by order and ignores site broadcasts and other types', async () => {
  const client = connect();
  const a = element('{' + first.toUpperCase() + '}'), b = element(second), c = element(first);
  const closeA = mount(client, a);
  mount(client, b);
  mount(client, c);
  await until(() => fake.streams.length);
  assert.deepEqual(fake.lastStream.call.json, {
    jobs: [], scopes: [{ name: 'order', key: first }, { name: 'order', key: second }], after: null,
  });
  const stream = fake.lastStream;
  stream.send('message', { type: 'order.review.requested', data: {} });
  stream.send('message', { ...review(first), type: 'something.else' });
  stream.send('message', { ...review(first), scope: 'case' });
  stream.send('message', review(second));
  await until(() => b.textContent);
  assert.equal(a.textContent, '');
  assert.equal(c.textContent, '');
  stream.send('message', { ...review(first), data: { text: '<private>' } });
  await until(() => a.textContent && c.textContent);
  assert.equal(a.textContent, 'A review was requested for this order.');
  closeA();
  assert.equal(a.textContent, '');
  assert.equal(c.textContent, b.textContent);
  stream.send('ready', { refused: [0] }, '2');
  await until(() => !c.textContent);
  assert.ok(b.textContent);
  assert.equal(fake.streams.length, 1);
  client.endSession();
  assert.equal(b.textContent, '');
  assert.deepEqual(reported, []);
});

test('reset, suspension, parent abort and remount clear the old notice without closing the client', async () => {
  const client = connect();
  const output = element(first);
  const page = new AbortController();
  const old = mount(client, output);
  output.dataset.orderId = second;
  mount(client, output, page.signal);
  await until(() => fake.streams.length);
  assert.deepEqual(fake.lastStream.call.json.scopes, [{ name: 'order', key: second }]);
  const show = async () => {
    fake.lastStream.send('message', review(second));
    await until(() => output.textContent);
  };
  await show();
  old();
  assert.ok(output.textContent);
  fake.lastStream.send('reset', { reason: 'position' });
  await until(() => !output.textContent);
  await show();
  navigation('pagehide');
  assert.equal(output.textContent, '');
  navigation('pageshow');
  await until(() => fake.streams.length > 1);
  await show();
  page.abort();
  assert.equal(output.textContent, '');
  await until(() => fake.lastStream.closed);
  mount(client, output);
  await until(() => fake.streams.length > 2);
  await show();
  navigation('pagehide', false);
  assert.equal(output.textContent, '');
  await until(() => fake.lastStream.closed);
  assert.deepEqual(reported, []);
});

test('a replay before reauthorization only shows a notice for an accepted order', async () => {
  const shown = [];
  const output = {
    dataset: { orderId: first },
    set textContent(value) { if (value) shown.push(value); },
  };
  const allowed = element(second);
  const client = connect();
  mount(client, output);
  mount(client, allowed);
  await until(() => fake.streams.length);
  fake.lastStream.send('message', review(first));
  await until(() => shown.length);
  navigation('pagehide');
  fake.onStream = stream => {
    stream.send('message', review(first));
    stream.send('message', review(second));
    stream.send('ready', { refused: [0] }, '2');
  };
  navigation('pageshow');
  await until(() => allowed.textContent);
  assert.equal(shown.length, 1);
  assert.deepEqual(reported, []);
});
