import assert from 'node:assert/strict';
import { test } from 'node:test';
import { times } from '../../src/time.ts';
import { ada, bram, problem } from '../../testing/index.ts';
import { connect, fake, reported, setup, until, wait } from './page.ts';

setup();

const pageId = '0c000000-0000-4000-8000-0000000000aa';
const scope = { name: 'case-form', key: ada };
const other = { name: 'case-form', key: bram };
const form = { scopes: [scope] };

/** What the server got, without the age. */
const sent = () => fake.callsTo('presence').map(call => call.json.scopes.map((entry: any) => [entry.key, entry.details]));

function named(id = pageId): void {
  fake.onStream = stream => stream.send('ready', { refused: [], present: true, page: id }, '1');
}

test('a view says what its user does, once for each value, and takes it back', async () => {
  named();
  const view = connect().mount(form, {});
  view.setPresence({ part: 'address' });
  await until(() => sent().length === 1);
  const [call] = fake.callsTo('presence');
  assert.equal(call?.method, 'POST');
  assert.equal(call?.json.page, pageId);
  const [entry] = call?.json.scopes;
  assert.deepEqual({ name: entry.name, key: entry.key, details: entry.details }, { ...scope, details: { part: 'address' } });
  assert.ok(entry.age >= 0 && entry.age < 3000);

  view.setPresence({ part: 'address' });
  // Of values in one piece of page code only the last one is of interest.
  view.setPresence({ part: 'a' });
  view.setPresence({ part: 'payment' });
  await until(() => sent().length === 2);
  view.setPresence(null);
  await until(() => sent().length === 3);
  await wait(50);
  assert.deepEqual(sent(), [[[ada, { part: 'address' }]], [[ada, { part: 'payment' }]], [[ada, null]]]);
  assert.deepEqual(reported, []);
});

test('nothing is repeated while the connection lives, and the next one gets the details again with their age', async () => {
  named();
  const view = connect().mount(form, {});
  view.setPresence({ part: 'address' });
  await until(() => sent().length === 1);
  fake.lastStream.raw(': alive\n\n');
  await wait(100);
  assert.equal(sent().length, 1);

  named(ada);
  fake.lastStream.end('time');
  await until(() => sent().length === 2);
  const again = fake.callsTo('presence').at(-1)?.json;
  assert.equal(again.page, ada);
  assert.deepEqual(again.scopes[0].details, { part: 'address' });
  assert.ok(again.scopes[0].age >= 100);

  // The server lost what it knew.
  fake.lastStream.send('ready', { refused: [] }, '2');
  await until(() => sent().length === 3);
  assert.equal(fake.callsTo('presence').at(-1)?.json.page, ada);
});

test('of two views on one scope the last one speaks, and the other again after it is closed', async () => {
  named();
  const client = connect();
  const first = client.mount(form, {});
  // It keeps the connection when the second view is closed.
  client.mount({ scopes: [other] }, {});
  const second = client.mount({ scopes: [scope, other] }, {});
  first.setPresence({ part: 'address' });
  await wait(5);
  second.setPresence({ part: 'payment' });
  const last = (key: string) => sent().flat().findLast(([known]: [string]) => known === key)?.[1];
  await until(() => last(ada)?.part === 'payment' && last(bram)?.part === 'payment');
  second.close();
  await until(() => last(ada)?.part === 'address' && last(bram) === null);
  assert.equal(fake.streams.length, 1);
  first.setPresence(null);
  await until(() => last(ada) === null);
});

test('a server that gives the page no name is told nothing', async () => {
  const view = connect().mount(form, {});
  view.setPresence({ part: 'address' });
  await until(() => fake.streams.length === 1);
  await wait(50);
  assert.deepEqual(sent(), []);
  assert.deepEqual(reported, []);
});

test('a refused value is reported once, and a passing failure is tried again', async () => {
  times.poll = 20;
  named();
  fake.onPresence = () => problem(400, 'invalid');
  const view = connect().mount(form, {});
  view.setPresence({ part: 1 });
  await until(() => reported.length === 1);
  await wait(60);
  assert.equal(sent().length, 1);

  let failures = 1;
  fake.onPresence = () => (failures-- > 0 ? problem(409, 'conflict') : { status: 204 });
  view.setPresence({ part: 'address' });
  await until(() => sent().length === 3);
  assert.equal(reported.length, 1);
  assert.deepEqual(sent().at(-1), [[ada, { part: 'address' }]]);
});

test('a page that polls repeats its name and sends between two questions', async () => {
  Object.assign(times, { ready: 20, poll: 200 });
  fake.onStream = () => undefined;
  fake.onPoll = () => ({ json: { events: [], position: '1', reset: null, refused: [], present: true, page: pageId } });
  const view = connect().mount(form, {});
  const polls = () => fake.callsTo('events').map(call => String(call.headers['accept'])).filter(accept => accept.includes('presence'));
  await until(() => polls().length === 1);
  await wait(20);
  view.setPresence({ part: 'address' });
  await until(() => sent().length === 1);
  await until(() => polls().length === 3);
  assert.equal(polls()[0], 'application/json; presence=1');
  assert.equal(polls()[2], `application/json; presence=1; page=${pageId}`);
  assert.equal(sent().length, 1);
});

test('closing the page ends the attempts', async () => {
  times.poll = 10;
  named();
  fake.onPresence = () => problem(409, 'conflict');
  const view = connect().mount(form, {});
  view.setPresence({ part: 'address' });
  await until(() => sent().length >= 1);
  view.close();
  view.setPresence({ part: 'payment' });
  await wait(30);
  const count = sent().length;
  await wait(50);
  assert.equal(sent().length, count);
  assert.deepEqual(reported, []);
});

test('when views change their details together, the last call wins even on a coarse clock', async t => {
  named();
  const client = connect();
  const first = client.mount(form, {});
  const second = client.mount(form, {});
  await until(() => fake.streams.length);
  const clock = performance.now();
  t.mock.method(performance, 'now', () => clock);
  const wall = Date.now();
  t.mock.method(Date, 'now', () => wall);
  second.setPresence({ part: 'a' });
  first.setPresence({ part: 'b' });
  t.mock.restoreAll();
  await until(() => sent().length);
  assert.deepEqual(sent(), [[[ada, { part: 'b' }]]]);
});
