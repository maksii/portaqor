import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { runInNewContext } from 'node:vm';

const script = readFileSync(new URL('./portaqor.js', import.meta.url), 'utf8');
const order = 'abcdef00-0000-4000-8000-000000000001';
const another = 'abcdef00-0000-4000-8000-000000000002';
const accepted = { ok: true, status: 200, json: async () => ({ Reference: 'W41T-0001' }) };
const form = (id = order, dirty = false, table = 'smp_order') => ({
  data: { entity: { getId: () => id, getIsDirty: () => dirty, getEntityName: () => table } },
});

function load(handle = () => accepted) {
  const requests = [], dialogs = [];
  const online = {
    execute(request) {
      assert.equal(this, online);
      requests.push(request);
      return handle(request);
    },
  };
  const page = {
    crypto,
    Xrm: {
      WebApi: { online },
      Navigation: { async openAlertDialog({ text }) { dialogs.push(text); } },
    },
  };
  runInNewContext(script, page);
  return { page, requests, dialogs, ...page.PortaqorModelDriven };
}

test('the form command posts just two GUIDs and displays the returned reference', async () => {
  const { requests, dialogs, requestReview } = load();
  assert.equal(await requestReview(form('{' + order.toUpperCase() + '}')), 'W41T-0001');
  const [request] = requests;
  assert.deepEqual(Object.keys(request), ['OrderId', 'RequestId']);
  assert.equal(request.OrderId.guid, order);
  assert.match(request.RequestId.guid, /^[\da-f-]{36}$/);
  const guid = { typeName: 'Edm.Guid', structuralProperty: 1 };
  assert.deepEqual(structuredClone(request.getMetadata()), {
    operationName: 'smp_SubmitReview', operationType: 0, boundParameter: null,
    parameterTypes: { OrderId: guid, RequestId: guid },
  });
  assert.deepEqual(dialogs, ['Review request accepted. Reference W41T-0001.']);
});

test('double clicks and repeated script loads share one request per order until the dialog closes', async () => {
  const { page, requests, dialogs, requestReview } = load();
  let close, shown;
  const opened = new Promise(resolve => { shown = resolve; });
  const dialog = new Promise(resolve => { close = resolve; });
  page.Xrm.Navigation.openAlertDialog = ({ text }) => { dialogs.push(text); shown(); return dialog; };
  const first = requestReview(form());
  runInNewContext(script, page);
  const second = page.PortaqorModelDriven.requestReview(form('{' + order + '}'));
  const other = requestReview(form(another));
  await opened;
  const third = requestReview(form());
  assert.deepEqual(requests.map(r => r.OrderId.guid), [order, another]);
  assert.notEqual(requests[0].RequestId.guid, requests[1].RequestId.guid);
  close();
  await Promise.all([first, second, third, other]);
  assert.equal(dialogs.length, 2);
  await requestReview(form());
  assert.notEqual(requests[0].RequestId.guid, requests[2].RequestId.guid);
});

test('a blocked storage API and a lost success dialog leave the in-memory request ID usable', async () => {
  const { page, requests, requestReview } = load();
  page.Xrm.Utility = { getGlobalContext: () => ({
    organizationSettings: { organizationId: another }, userSettings: { userId: order },
  }) };
  Object.defineProperty(page, 'sessionStorage', { get() { throw new Error('disabled'); } });
  page.Xrm.Navigation.openAlertDialog = async () => { throw new Error('dismissed'); };
  await assert.rejects(requestReview(form()), /dismissed/);
  page.Xrm.Navigation.openAlertDialog = async () => {};
  assert.equal(await requestReview(form()), 'W41T-0001');
  assert.equal(requests[0].RequestId.guid, requests[1].RequestId.guid);
});

test('only an explicit retry resends an unconfirmed request, keeping its ID until accepted', async () => {
  const responses = [
    () => { throw new Error('private'); },
    () => Promise.reject({ message: 'private', errorCode: 123 }),
    () => ({ ok: false, status: 403 }),
    () => ({ ...accepted, json: () => { throw new Error('private'); } }),
    () => ({ ok: true, status: 204 }),
    () => ({ ...accepted, json: () => ({ Reference: '<private>' }) }),
    () => ({ ...accepted, json: () => ({ Reference: 'pending' }) }),
    () => ({ ...accepted, json: () => ({ Reference: 'ABCD-123I' }) }),
    () => ({ ...accepted, json: () => ({ Reference: 'abcd-1234' }) }),
  ];
  const { requests, dialogs, requestReview } = load(() => responses.shift()?.() ?? accepted);
  const unconfirmed = responses.length;
  for (let i = 1; i <= unconfirmed; i++) {
    assert.equal(await requestReview(form()), undefined);
    assert.equal(requests.length, i);
    assert.match(dialogs.at(-1), /unconfirmed/);
    assert.ok(dialogs.at(-1).includes(requests[0].RequestId.guid));
    assert.doesNotMatch(dialogs.at(-1), /private/);
  }
  assert.equal(await requestReview(form()), 'W41T-0001');
  assert.equal(new Set(requests.map(r => r.RequestId.guid)).size, 1);
});

test('a same-tab reload after a timeout preserves the request only for this organization, user and order', async () => {
  const cache = new Map();
  const storage = {
    getItem: key => cache.get(key), setItem: (key, value) => cache.set(key, value), removeItem: key => cache.delete(key),
  };
  async function submit(organizationId, userId, id, timeout = false) {
    const app = load(() => timeout ? Promise.reject(new Error('timeout')) : accepted);
    app.page.sessionStorage = storage;
    app.page.Xrm.Utility = { getGlobalContext: () => ({
      organizationSettings: { organizationId }, userSettings: { userId },
    }) };
    await app.requestReview(form(id));
    assert.deepEqual(Object.keys(app.requests[0]), ['OrderId', 'RequestId']);
    return app.requests[0].RequestId.guid;
  }
  const original = await submit(order, another, order, true);
  assert.deepEqual([...cache.values()], [original]);
  assert.notEqual(await submit(another, another, order), original);
  assert.notEqual(await submit(order, order, order), original);
  assert.notEqual(await submit(order, another, another), original);
  assert.equal(await submit(order, another, order), original);
  assert.equal(cache.size, 0);
  assert.notEqual(await submit(order, another, order), original);
});

test('invalid forms, unsaved edits, missing features and offline mode cause no submission', async () => {
  const { page, requests, dialogs, requestReview } = load();
  for (const context of [null, form(''), form('{' + order), form('00000000-0000-0000-0000-000000000000'),
    form(order, true), form(order, false, 'account')]) await requestReview(context);
  assert.ok(dialogs.every(text => text.includes('save')));
  page.Xrm.Utility = { getGlobalContext: () => ({ client: { isOffline: () => true } }) };
  await requestReview(form());
  delete page.crypto;
  await requestReview(form());
  delete page.Xrm;
  await assert.rejects(requestReview(form()), /model-driven app/);
  assert.equal(requests.length, 0);
});

test('custom actions support required primitives and no-content responses', async () => {
  const { requests, defineAction } = load(() => ({ ok: true, status: 204 }));
  const send = defineAction('smp_RequestReview', { OrderId: 'Guid', RequestId: 'Guid' });
  assert.equal(await send({ OrderId: order, RequestId: another }), undefined);
  // Xrm.WebApi.online.execute serializes the guid member of each Edm.Guid parameter.
  assert.deepEqual(structuredClone(requests[0]), { OrderId: { guid: order }, RequestId: { guid: another } });
  const update = defineAction('smp_Update', { Label: 'String', Ready: 'Boolean', Count: 'Int32' });
  const input = { Label: '', Ready: false, Count: 0 };
  await update(input);
  assert.deepEqual({ ...requests[1] }, input);
  assert.equal(requests[1].getMetadata().parameterTypes.Count.typeName, 'Edm.Int32');
  for (const invalid of [{}, { ...input, Count: 2 ** 31 }, { ...input, Ready: 'false' }, { ...input, UserId: order }])
    await assert.rejects(update(invalid), /parameter/);
  assert.throws(() => defineAction('https://example.invalid'), /action/);
  assert.throws(() => defineAction('smp_Update', { getMetadata: 'String' }), /parameter/);
  assert.throws(() => defineAction('smp_Update', { Path: 'unknown' }), /parameter/);
  assert.equal(requests.length, 2);
});

test('the adapter exposes numeric error details without reflecting server messages', async () => {
  const { page, defineAction } = load(() => Promise.reject({ errorCode: 123, message: 'private' }));
  const run = defineAction('smp_Check');
  await assert.rejects(run(), error => error.errorCode === 123 && !error.message.includes('private'));
  page.Xrm.WebApi.online.execute = async () => ({ ok: false, status: 503 });
  await assert.rejects(run(), { status: 503 });
  delete page.Xrm.WebApi;
  await assert.rejects(run(), /online/);
});
