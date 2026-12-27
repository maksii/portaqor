import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { runInNewContext } from 'node:vm';

const serverScript = readFileSync(new URL('order-changed.js', import.meta.url), 'utf8');
const pageScript = readFileSync(new URL('page.js', import.meta.url), 'utf8');
const orderId = '00000000-0000-0000-0000-00000000000a';
const order = { smp_orderid: orderId, smp_number: 'SO-1001', '@odata.etag': 'W/"42"', private: 'unused' };
const key = 'a'.repeat(64);
const reference = 'ABCD-2345';

function response(status, data, overrides) {
  return JSON.stringify({
    StatusCode: status, IsSuccessStatusCode: true, ServerError: false, Body: JSON.stringify(data), ...overrides,
  });
}

function site() {
  const reads = [], settings = [], sends = [];
  const Server = {
    User: { fullname: 'Private' },
    Context: { HttpMethod: 'POST', Body: JSON.stringify({ orderId }), QueryParameters: { url: 'ignored' } },
    SiteSetting: { Get(name) { settings.push(name); return key; } },
    Connector: {
      Dataverse: { RetrieveRecord(...args) { reads.push(args); return response(200, order); } },
      HttpClient: { async PostAsync(...args) { sends.push(args); return response(202, { reference, extra: key }); } },
    },
  };
  const logic = { Server };
  runInNewContext(serverScript, logic);
  const page = {
    shell: { getTokenDeferred: () => ({
      done(resolve) { resolve('csrf'); return this; },
      fail() {},
    }) },
    async fetch(url, request) {
      page.request = { url, ...request };
      Server.Context.Body = request.body;
      const data = await logic.post();
      return { ok: true, json: async () => ({ success: true, data }) };
    },
  };
  runInNewContext(pageScript, page);
  return { Server, reads, settings, sends, page, post: async () => JSON.parse(await logic.post()) };
}

test('the page sends only an order ID and CSRF header to this site, and receives only the reference', async () => {
  const { reads, settings, sends, page } = site();
  assert.equal(await page.notifyOrderDesk(orderId.toUpperCase()), reference);
  assert.deepEqual(structuredClone(page.request), {
    url: '/_api/serverlogics/order-changed', method: 'POST', mode: 'same-origin',
    credentials: 'same-origin', redirect: 'error',
    headers: { 'Content-Type': 'application/json', __RequestVerificationToken: 'csrf' },
    body: JSON.stringify({ orderId: orderId.toUpperCase() }),
  });
  assert.deepEqual(reads, [['smp_orders', orderId, '$select=smp_orderid,smp_number', true]]);
  assert.deepEqual(settings, ['Portaqor/OrderAlertKey']);
  assert.deepEqual(structuredClone(sends), [[
    'https://portaqor.contoso.example/v1/hooks/orderflow/order.changed',
    JSON.stringify({ number: 'SO-1001', eventId: 'pages/' + orderId + '/W/"42"' }),
    { 'x-api-key': key }, 'application/json',
  ]]);
});

test('retrying the same version repeats the event ID and a new version gets a new ID', async () => {
  const { Server, post, sends } = site();
  assert.deepEqual(await post(), { accepted: true, reference });
  await post();
  Server.Connector.Dataverse.RetrieveRecord = () => response(200, { ...order, '@odata.etag': 'W/"43"' });
  await post();
  const ids = sends.map(send => JSON.parse(send[1]).eventId);
  assert.equal(ids.length, 3);
  assert.equal(ids[0], ids[1]);
  assert.notEqual(ids[1], ids[2]);
});

test('anonymous, non-POST and malformed or expanded requests stop before lookup', async () => {
  const { Server, post, reads, settings, sends } = site();
  Server.User = null;
  assert.deepEqual(await post(), { accepted: false });
  Server.User = {};
  Server.Context.HttpMethod = 'GET';
  assert.deepEqual(await post(), { accepted: false });
  Server.Context.HttpMethod = 'POST';
  for (const body of ['{', 'null', '[]', '{}', ...[
    { orderId: [orderId] }, { orderId: orderId + '?' }, { orderId: orderId.replace('a', '0') },
    { orderId, contactId: orderId }, { orderId, number: 'SO-1' }, { orderId, eventId: 'new' },
    { orderId, url: 'ignored' }, { orderId, roles: ['Order Desk'] },
  ].map(value => JSON.stringify(value))]) {
    Server.Context.Body = body;
    assert.deepEqual(await post(), { accepted: false });
  }
  assert.deepEqual([reads, settings, sends], [[], [], []]);
});

test('a denied, incomplete or mismatched read never accesses the key or sends an event', async () => {
  const { Server, post, settings, sends } = site();
  for (const result of ['bad', response(403, order), response(200, order, { IsSuccessStatusCode: false }),
    response(200, order, { ServerError: true }), response(200, null), ...[
      { smp_orderid: orderId.replace('a', 'b') }, { smp_number: 'x'.repeat(21) },
      { smp_number: 'private text' }, { '@odata.etag': null }, { '@odata.etag': '\n' },
    ].map(fields => response(200, { ...order, ...fields }))]) {
    Server.Connector.Dataverse.RetrieveRecord = () => result;
    assert.deepEqual(await post(), { accepted: false });
  }
  assert.deepEqual([settings, sends], [[], []]);
});

test('invalid secrets and unsuccessful or malformed hook responses never return private details', async () => {
  const { Server, post, sends } = site();
  for (const value of [null, 'short', key + '\n']) {
    Server.SiteSetting.Get = () => value;
    assert.deepEqual(await post(), { accepted: false });
  }
  assert.equal(sends.length, 0);
  Server.SiteSetting.Get = () => key;
  for (const reply of [response(200, { reference }), response(401, { message: key }),
    response(202, { reference: 'ABCD-123U' }),
    response(202, { reference: key }), response(202, { reference }, { ServerError: true }), 'bad']) {
    Server.Connector.HttpClient.PostAsync = async () => reply;
    assert.deepEqual(await post(), { accepted: false });
  }
  Server.Connector.HttpClient.PostAsync = async () => { throw new Error(key); };
  assert.deepEqual(await post(), { accepted: false });
});

test('the page stops without CSRF and rejects unconfirmed receipts', async () => {
  const { page } = site();
  const failed = /Order notice unconfirmed/;
  page.shell.getTokenDeferred = () => ({ done() { return this; }, fail(reject) { reject(new Error(key)); } });
  await assert.rejects(page.notifyOrderDesk(orderId), failed);
  assert.equal(page.request, undefined);
  const other = site().page;
  for (const result of [{ success: false, data: { accepted: true, reference } },
    { success: true, data: { accepted: true, reference: 'ABCD-123O' } },
    { success: true, data: { accepted: false, reference } }, { success: true, data: key }]) {
    other.fetch = async () => ({ ok: true, json: async () => result });
    await assert.rejects(other.notifyOrderDesk(orderId), failed);
  }
});
