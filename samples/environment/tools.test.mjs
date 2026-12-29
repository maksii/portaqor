import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { describe, portsOf } from './mirage/environment.mjs';
import { portalKey } from './mirage/keys.mjs';
import { answerCommand } from './tools.mjs';

function folder(t) {
  const temp = fs.mkdtempSync(path.join(os.tmpdir(), 'sample-tools-'));
  t.after(() => fs.rmSync(temp, { recursive: true, force: true }));
  return temp;
}

async function fromFile(file, fixture) {
  const before = process.env.SAMPLE_ENVIRONMENT;
  try {
    fs.writeFileSync(file, JSON.stringify(fixture));
    process.env.SAMPLE_ENVIRONMENT = file;
    return (await import(`./tools.mjs?fixture=${crypto.randomUUID()}`)).environment;
  } finally {
    if (before === undefined) delete process.env.SAMPLE_ENVIRONMENT;
    else process.env.SAMPLE_ENVIRONMENT = before;
  }
}

test('the control address runs registered commands only', () => {
  const own = Object.assign(Object.create({ inherited: () => 'wrong' }), { reset: (...args) => args });
  assert.deepEqual(answerCommand('reset', [null, 1], own), [undefined, 1]);
  for (const name of ['inherited', 'constructor', 'toString', '__proto__', ['reset']])
    assert.throws(() => answerCommand(name, [], own), /no command/i);
  assert.throws(() => answerCommand('reset', {}, own), /array/i);
});

test('the description keeps selected organizations, a custom port, backend and public keys', async (t) => {
  const temp = folder(t);
  const fixture = describe(portsOf('119', '80'), ['main', 'second'], 'http://localhost:8109');
  assert.equal(typeof fixture.organizations.main.adminClientId, 'string');
  assert.equal(Object.hasOwn(fixture.organizations.second, 'adminClientId'), false);
  fixture.organizations.second.portals.field.publicKeys = { a: portalKey(path.join(temp, 'keys', 'a.pem')) };
  for (const value of [fixture, describe(portsOf('93'), ['second'])]) {
    const actual = await fromFile(path.join(temp, 'environment.json'), value);
    assert.deepEqual(actual, value);
  }
});

test('a modified description cannot supply new request destinations or identities', async (t) => {
  const file = path.join(folder(t), 'environment.json');
  for (const change of [
    (f) => { f.control = 'https://example.invalid:8105'; },
    (f) => { f.backend = 'https://example.invalid'; },
    (f) => { f.organizations.main.dataverse = 'http://127.0.0.1:8101@other.invalid'; },
    (f) => { f.organizations.main.managedIdentity = 'http://127.0.0.1:8110/other'; },
    (f) => { f.organizations.main.certificateAuthority = 'http://127.0.0.1:8102/other'; },
    (f) => { f.organizations.main.staffAuthority = 'https://example.invalid'; },
    (f) => { f.organizations.main.portals.customers.origin = 'http://127.0.0.1:9999'; },
    (f) => { f.organizations.main.identities.pages = 'not-an-identity'; },
    (f) => { f.organizations.second.adminClientId = null; },
    (f) => { f.organizations.second.portals.field.publicKeys = { other: 'not-a-key' }; },
    (f) => { f.organizations.constructor = {}; },
  ]) {
    const fixture = describe(portsOf('81'));
    change(fixture);
    await assert.rejects(() => fromFile(file, fixture), /sample environment/i);
  }
});

test('portal keys stay private and stable across starts', (t) => {
  const temp = folder(t);
  const file = path.join(temp, 'field.pem');
  const first = portalKey(file);
  assert.match(first, /^-----BEGIN PUBLIC KEY-----/);
  assert.equal(first, portalKey(file));
  assert.deepEqual(fs.readdirSync(temp), ['field.pem']);
  if (process.platform !== 'win32') {
    assert.equal(fs.statSync(file).mode & 0o777, 0o600);
    const link = path.join(temp, 'linked.pem');
    fs.symlinkSync(file, link);
    assert.throws(() => portalKey(link));
  }
});

test('a concurrent start that published a key first keeps it', (t) => {
  const temp = folder(t);
  const winner = path.join(temp, 'first.pem');
  const expected = portalKey(winner);
  const link = fs.linkSync;
  t.mock.method(fs, 'linkSync', (from, to) => {
    fs.renameSync(winner, to);
    link(from, to);
  });
  assert.equal(portalKey(path.join(temp, 'field.pem')), expected);
  assert.deepEqual(fs.readdirSync(temp), ['field.pem']);
});

test('reject off-site command addresses before signing in or registering a webhook', async (t) => {
  const sent = t.mock.method(globalThis, 'fetch', () => { throw new Error('Unexpected request'); });
  const external = 'https://other.invalid/path';
  await assert.rejects(answerCommand('call', ['ada', 'customers', external], {}), /loopback/);
  await assert.rejects(answerCommand('portal', ['ada', 'customers', '//other.invalid/path'], {}), /portal path/);
  await assert.rejects(answerCommand('webhook', [external], {}), /loopback/);
  assert.equal(sent.mock.callCount(), 0);
});

test('requests use the generated endpoints without following redirects', async (t) => {
  const paths = [];
  t.mock.method(globalThis, 'fetch', (address, options) => {
    assert.equal(options.redirect, 'error');
    const url = new URL(address);
    assert.equal(url.hostname, '127.0.0.1');
    paths.push(url.pathname);
    if (url.pathname === '/metadata/identity/oauth2/token') return Response.json({ access_token: 'fixture' });
    return Response.json({});
  });
  await answerCommand('dataverse', ['pages', 'WhoAmI'], {});
  await answerCommand('certificate', [], {});
  await answerCommand('reset', [], {});
  assert.deepEqual(paths, ['/metadata/identity/oauth2/token', '/api/data/v9.2/WhoAmI', '/_sim/api/dataverse/certificate', '/reset']);
});
