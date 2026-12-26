// Checks that a running environment does what docs/guides/paqvilo.md says: every person, right and command.
//   node check.mjs              against SAMPLE_PORTS or SAMPLE_ENVIRONMENT
//   node check.mjs --outside    the environment is in Docker and this is not, so no webhook can arrive here
//   node check.mjs --restart    also starts Mirage again
// It changes rows and resets them, so do not run it next to other tests.
import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import * as tools from './tools.mjs';

const outside = process.argv.includes('--outside');
const { environment } = tools;
const { main, second } = environment.organizations;
const id = (prefix, n) => `${prefix}-0000-4000-8000-${n.toString(16).padStart(12, '0')}`;
const caseId = (n) => id('ca5e0000', n);

let failures = 0;
async function check(name, work) {
  const start = performance.now();
  try { await work(); console.log(`ok    ${name} (${Math.round(performance.now() - start)} ms)`); }
  catch (error) { failures += 1; console.log(`FAIL  ${name}\n      ${error.message.replaceAll('\n', '\n      ')}`); }
}

/** Sends a command to the control address, as a test in another language does. */
async function command(name, ...values) {
  const response = await fetch(`${environment.control}/${name}`, { method: 'POST', headers: { 'x-sample': '1' }, body: JSON.stringify(values) });
  const body = await response.json();
  if (!response.ok) throw new Error(`${name}: ${body}`);
  return body;
}
async function json(identity, address, options) {
  const response = await tools.dataverse(identity, address, options);
  const text = await response.text();
  assert.ok(response.ok, `${identity} ${address}: ${response.status} ${text.slice(0, 200)}`);
  return text ? JSON.parse(text) : null;
}
const status = async (identity, address, options) => (await tools.dataverse(identity, address, options)).status;

/** What a portal's own Web API returns to a contact: the values of one column, or the status of a refusal. */
async function seen(contact, portal, set, column) {
  const { status, body } = await command('portal', contact, portal, `/_api/${set}?$select=${column}`);
  return status === 200 ? body.value.map((row) => row[column]).sort() : status;
}
const cases = async (contact, portal) => {
  const numbers = await seen(contact, portal, 'smp_cases', 'smp_number');
  return Array.isArray(numbers) ? numbers.map((number) => Number(number.slice(2))) : numbers;
};

await check('the control address describes the environment and refuses a call without its header', async () => {
  const description = await (await fetch(environment.control)).json();
  assert.equal(description.organizations.main.portals.customers.origin, main.portals.customers.origin);
  assert.equal((await fetch(`${environment.control}/reset`, { method: 'POST' })).status, 403);
  assert.deepEqual(await command('describe'), description);
});

// ---------------------------------------------------------------- people

const CASES = {
  customers: { ada: [1001, 1002, 1007], bram: [1001, 1002, 1003, 1007], cleo: [1004, 1008], dario: [], greta: [1005, 1006], hugo: [1006], ines: [], iris: [1002, 1009] },
  partners: { dario: [1001, 1002, 1007], elin: [], ines: [], petra: [], cora: [], oona: [], vera: [], theo: [], uma: [] },
  suppliers: { jonas: [1009], kaia: [1004, 1009, 1010], uma: [1001, 1006, 1009] },
  field: { ada2: [1101, 1102], mira: [1102], twin: [1103] },
};
for (const [portal, people] of Object.entries(CASES))
  await check(`cases on ${portal}`, async () => {
    for (const [contact, expected] of Object.entries(people)) assert.deepEqual(await cases(contact, portal), expected, contact);
  });
await check('work orders, locations, orders and comments', async () => {
  const orders = (contact, portal) => seen(contact, portal, 'smp_workorders', 'smp_name');
  assert.deepEqual(await orders('ada', 'customers'), ['Inspect pump', 'Order spare part']);
  assert.equal(await orders('bram', 'customers'), 403);
  assert.equal((await orders('dario', 'customers')).length, 5);
  assert.deepEqual(await orders('dario', 'partners'), ['Fit new door', 'Inspect pump']);
  const locations = await seen('theo', 'partners', 'smp_locations', 'smp_name');
  assert.deepEqual([locations.length, locations.includes('Level 12')], [11, false]);
  assert.deepEqual(await seen('ada', 'customers', 'smp_orders', 'smp_number'), ['SO-1001', 'SO-1002']);
  assert.deepEqual(await seen('bram', 'customers', 'smp_orders', 'smp_number'), ['SO-1001', 'SO-1002']);
  assert.equal(await seen('cleo', 'customers', 'smp_orders', 'smp_number'), 403);
  assert.equal((await seen('ada', 'customers', 'smp_comments', 'smp_text')).length, 3);
});
await check('who may write what on a portal', async () => {
  const write = async (contact, portal, method, address, body) => {
    const { origin } = { ...main.portals, ...second.portals }[portal];
    let cookie = await command('cookie', contact, portal);
    const form = await fetch(`${origin}/_layout/tokenhtml`, { headers: { cookie } });
    cookie = [cookie, ...form.headers.getSetCookie().map((entry) => entry.split(';')[0])].join('; ');
    const [, token] = (await form.text()).match(/value="([^"]+)"/);
    const response = await fetch(`${origin}/_api/${address}`, { method, body: body && JSON.stringify(body),
      headers: { cookie, __RequestVerificationToken: token, 'content-type': 'application/json' } });
    return [response.status, response.headers.get('entityid')];
  };
  const title = { smp_title: 'Written by the check' };
  const account = (n) => ({ 'smp_AccountId@odata.bind': `/accounts(${id('0a000000', n)})` });
  const contact = (key) => ({ 'smp_ContactId@odata.bind': `/contacts(${main.contacts[key]})` });
  const allowed = async (...call) => { const [code, row] = await write(...call); assert.equal(code, 204, call.join(' ')); return row; };
  const denied = async (...call) => assert.equal((await write(...call))[0], 403, call.slice(0, 4).join(' '));

  await allowed('cleo', 'customers', 'POST', 'smp_cases', { ...title, ...contact('cleo') });
  await denied('cleo', 'customers', 'POST', 'smp_cases', { ...title, ...contact('cleo'), ...account(4) });
  const made = await allowed('ada', 'customers', 'POST', 'smp_cases', { ...title, ...account(2) });
  await allowed('ada', 'customers', 'PATCH', `smp_cases(${made})`, title);
  await allowed('ada', 'customers', 'DELETE', `smp_cases(${made})`);
  await allowed('ada', 'customers', 'POST', 'smp_orders', { smp_number: 'SO-2002', ...account(2) });
  await denied('bram', 'customers', 'POST', 'smp_orders', { smp_number: 'SO-2003', ...account(2) });
  await allowed('bram', 'customers', 'PATCH', `smp_cases(${caseId(2)})`, title);
  await denied('bram', 'customers', 'PATCH', `smp_cases(${caseId(1)})`, title);
  await allowed('jonas', 'suppliers', 'PATCH', `smp_cases(${caseId(9)})`, title);
  await denied('jonas', 'suppliers', 'PATCH', `smp_cases(${caseId(4)})`, title);
  await denied('kaia', 'suppliers', 'PATCH', `smp_cases(${caseId(9)})`, title);
  await command('reset');
});
await check('farid cannot sign in, and nobody without a mapped user reads on suppliers', async () => {
  await assert.rejects(() => command('claims', 'farid', 'customers'));
  assert.equal(await cases('liam', 'suppliers'), 403);
});

// ---------------------------------------------------------------- tokens and keys

const verify = (token, key) => {
  const [header, claims, signature] = token.split('.');
  return crypto.verify('RSA-SHA256', Buffer.from(`${header}.${claims}`), key, Buffer.from(signature, 'base64url'));
};
const publicKey = async (portal) => (await fetch(portal.publicKey)).text();
await check('claims and signature of a portal token', async () => {
  const token = await command('token', 'ada', 'customers');
  const claims = tools.claimsOf(token);
  assert.deepEqual([claims.iss, claims.aud, claims.sub, claims.exp - claims.iat],
    [main.portals.customers.issuer, 'portaqor', main.contacts.ada, 900]);
  assert.notEqual(claims.scp, main.portals.customers.websiteId);
  assert.ok(verify(token, await publicKey(main.portals.customers)));
  assert.ok(!verify(token, await publicKey(second.portals.field)));
  assert.equal(tools.claimsOf(await command('token', 'twin', 'field')).sub, main.contacts.ada);
  assert.deepEqual(await command('claims', 'ada', 'customers').then(({ sub }) => sub), main.contacts.ada);
});
await check('every portal signs with a key of its own', async () => {
  const keys = await Promise.all([...Object.values(main.portals), ...Object.values(second.portals)].map(publicKey));
  assert.equal(new Set(keys).size, keys.length);
});
await check('field has two keys and signs with the chosen one', async () => {
  const { a, b } = (await command('describe')).organizations.second.portals.field.publicKeys;
  assert.ok(verify(await command('token', 'mira', 'field'), a));
  await command('signing-key', 'field', 'b');
  const token = await command('token', 'mira', 'field');
  assert.deepEqual([verify(token, a), verify(token, b), verify(token, await publicKey(second.portals.field))], [false, true, true]);
  await command('signing-key', 'field', 'a');
});
await check('keys are written to files', async () => {
  const folder = fs.mkdtempSync(path.join(os.tmpdir(), 'sample-keys-'));
  try {
    await tools.writeKeys(folder);
    assert.deepEqual(fs.readdirSync(folder).sort(), ['customers.pem', 'field-a.pem', 'field-b.pem', 'field.pem', 'partners.pem', 'suppliers.pem']);
    assert.ok(verify(await command('token', 'dario', 'partners'), fs.readFileSync(path.join(folder, 'partners.pem'))));
  } finally { fs.rmSync(folder, { recursive: true }); }
});

// ---------------------------------------------------------------- Dataverse

await check('pages may read what Portaqor needs', async () => {
  for (const set of ['adx_websites', 'adx_webroles', 'adx_entitypermissions', 'adx_webrole_contactset', 'adx_entitypermission_webroleset',
    'powerpagesites', 'powerpagecomponents', 'powerpagecomponent_mspp_webrole_contactset', 'powerpagesusermappings',
    'accounts', 'contacts', 'organizations', 'systemusers', 'roles', 'teams',
    'smp_cases', 'smp_workorders', 'smp_accesses', 'smp_orders', 'smp_comments', 'smp_locations', 'annotations'])
    await json('pages', `${set}?$top=1`);
  const me = await json('pages', 'WhoAmI');
  const { systemuserroles_association: roles } = await json('pages', `systemusers(${me.UserId})?$select=fullname&$expand=systemuserroles_association($select=name)`);
  assert.deepEqual(roles.map(({ name }) => name).sort(), ['Portaqor Act For Contacts', 'Portaqor Service', 'Sample Business']);
});
await check('no identity has more rights than it should', async () => {
  const account = { method: 'POST', body: { name: 'Invented' } };
  assert.equal(await status('pages', 'accounts', account), 403);
  assert.equal(await status('jobs', 'accounts', account), 204);
  assert.equal(await status('staffcheck', 'smp_cases'), 403);
  assert.equal(await status('staffcheck', 'contacts'), 403);
});

const { value: mappings } = await json('pages', 'powerpagesusermappings?$select=_contact_value,_systemuser_value,_siteid_value');
const mapped = (contact) => mappings.find((row) => row._contact_value === main.contacts[contact]);
await check('mapped users of the suppliers, and one incomplete row', async () => {
  assert.equal(mapped('jonas')._siteid_value, main.portals.suppliers.websiteId);
  assert.equal(mapped('kaia')._siteid_value, main.portals.suppliers.websiteId);
  assert.ok(mappings.some((row) => !row._contact_value && !row._systemuser_value && row._siteid_value === main.portals.partners.websiteId));
  const user = await json('pages', `systemusers(${mapped('jonas')._systemuser_value})?$select=isdisabled,systemmanagedusertype`);
  assert.deepEqual([user.isdisabled, user.systemmanagedusertype], [false, 1]);
});
await check('the security roles and record filters that the portal generated for a mapped user', async () => {
  const records = await json('pages', 'powerpagecomponents?$select=name,content&$filter=powerpagecomponenttype eq 11 and '
    + `_powerpagesiteid_value eq ${main.portals.suppliers.websiteId}`);
  const named = records.value.map((row) => JSON.parse(row.content).securityrole);
  assert.ok(named.length > 0 && named.every(Boolean));
  const user = mapped('kaia')._systemuser_value;
  const { systemuserroles_association: held } = await json('pages', `systemusers(${user})?$select=fullname&$expand=systemuserroles_association($select=roleid)`);
  assert.ok(held.length > 0 && held.every(({ roleid }) => named.includes(roleid)));
  const filters = [];
  for (const { roleid } of held) {
    const { RolePrivileges: privileges } = await json('pages', `RetrieveRolePrivilegesRole(RoleId=${roleid})`);
    filters.push(...privileges.filter((p) => p.PrivilegeName.toLowerCase() === 'prvreadsmp_case' && p.Depth === 'RecordFilter').map((p) => p.RecordFilterId));
  }
  assert.ok(filters.length > 0);
  const { fetchxml } = await json('pages', `recordfilters(${filters[0]})?$select=fetchxml`);
  assert.match(fetchxml, /eq-userid/);
  assert.equal(await status('staffcheck', `recordfilters(${filters[0]})`), 403);
  const { UserId } = await json('pages', 'WhoAmI');
  assert.ok((await json('pages', `systemusers(${UserId})/Microsoft.Dynamics.CRM.RetrieveUserPrivileges()`)).RolePrivileges.length > 0);
});
await check('change tracking, alternate keys and row versions', async () => {
  const track = { headers: { prefer: 'odata.track-changes' } };
  assert.ok((await json('jobs', 'smp_orders?$select=smp_number', track))['@odata.deltaLink']);
  assert.equal(await status('jobs', 'smp_cases?$select=smp_number', track), 400);
  await json('jobs', "smp_orders(smp_number='SO-2001')", { method: 'PATCH', body: { smp_total: 5 } });
  await json('jobs', "smp_orders(smp_number='SO-2001')", { method: 'PATCH', body: { smp_total: 6 } });
  assert.deepEqual((await json('jobs', "smp_orders?$select=smp_total&$filter=smp_number eq 'SO-2001'")).value.map((row) => row.smp_total), [6]);
  assert.equal(await status('jobs', `smp_cases(${caseId(1)})`, { method: 'PATCH', body: { smp_title: 'x' }, headers: { 'if-match': 'W/"1"' } }), 412);
});
await check('access rows by contact', async () => {
  const rows = await json('pages', 'smp_accesses?$select=_smp_granteecontactid_value,smp_role,statecode', { headers: { prefer: 'odata.include-annotations="*"' } });
  const roles = (contact) => rows.value.filter((row) => row._smp_granteecontactid_value === main.contacts[contact])
    .map((row) => row['smp_role@OData.Community.Display.V1.FormattedValue'] ?? null).sort();
  assert.deepEqual(['petra', 'cora', 'elin', 'oona', 'vera'].map(roles), [['Admin'], ['Client'], ['Branch manager', 'Viewer'], ['Operator'], ['Viewer']]);
  assert.equal(roles('ines').length, 4);
});
await check('notes with and without the portal markers', async () => {
  const { value } = await json('pages', `annotations?$select=subject,notetext,filename&$filter=_objectid_value eq ${caseId(1)}`);
  const names = (test) => value.filter(test).map((row) => row.filename).sort();
  assert.deepEqual(names((row) => !row.notetext.startsWith('*WEB*')), ['internal.txt']);
  assert.deepEqual(names((row) => row.subject.endsWith('*PRIVATE*')), ['private-ada.txt', 'private-bram.txt']);
  assert.deepEqual(names((row) => row.filename.endsWith('.azure.txt')), ['drawing.pdf.azure.txt']);
});

// ---------------------------------------------------------------- staff

await check('staff sign in over TLS and have the documented roles', async () => {
  for (const [user, role] of [['admin', 'Portaqor Admin'], ['viewer', 'Portaqor Viewer'], ['neither', null], ['teamadmin', 'Portaqor Admin']]) {
    const answer = await command('staff', user);
    assert.ok(JSON.stringify(answer).includes(main.staff[user]), user);
    const { value } = await json('staffcheck', `RetrieveAadUserRoles(DirectoryObjectId=${main.staff[user]})?$select=name`);
    assert.deepEqual(value.map(({ name }) => name).filter((name) => name.startsWith('Portaqor')), role ? [role] : [], user);
  }
  assert.match(await command('certificate'), /BEGIN CERTIFICATE/);
});

// ---------------------------------------------------------------- pages

await check('pages and files of every portal', async () => {
  for (const [name, portal] of [...Object.entries(main.portals), ...Object.entries(second.portals)]) {
    for (const address of ['/', '/workspace', '/cases', '/orders', '/status']) {
      const response = await fetch(portal.origin + address);
      const text = await response.text();
      assert.equal(response.status, 200, name + address);
      assert.ok(text.includes(environment.backend) && text.includes(name), name + address);
    }
    for (const file of ['sample.js', 'sample-cases.js', 'sample-orders.js', 'sample-status.js', 'portaqor-client.js'])
      assert.match((await fetch(`${portal.origin}/${file}`)).headers.get('content-type') ?? '', /javascript/, name + file);
  }
});

// ---------------------------------------------------------------- commands that change something

await check('revoke and grant', async () => {
  await command('revoke', 'ada', 'customers', 'Case Manager');
  assert.deepEqual(await cases('ada', 'customers'), [1001]);
  await command('grant', 'ada', 'customers', 'Case Manager');
  assert.deepEqual(await cases('ada', 'customers'), [1001, 1002, 1007]);
});
await check('permission', async () => {
  await command('permission', 'customers', 'Account cases read', { read: false });
  assert.deepEqual(await cases('bram', 'customers'), [1002, 1003]);
  await command('permission', 'customers', 'Account cases read');
  assert.deepEqual(await cases('bram', 'customers'), [1001, 1002, 1003, 1007]);
});
await check('mapping', async () => {
  const website = main.portals.suppliers.websiteId;
  assert.equal((await command('mapping', 'jonas', 'suppliers', 'empty')).website, null);
  assert.equal((await command('mapping', 'jonas', 'suppliers', 'filled')).website, website);
  const made = await command('mapping', 'cora', 'suppliers');
  assert.deepEqual([made.contact, made.website, Boolean(made.user)], [main.contacts.cora, website, true]);
});
await check('webhooks', async () => {
  const received = [];
  const server = http.createServer(async (request, response) => {
    let text = '';
    for await (const part of request) text += part;
    received.push({ url: request.url, key: request.headers['x-portaqor-key'], body: JSON.parse(text) });
    response.end();
  }).listen(0, '127.0.0.1');
  await new Promise((resolve) => server.once('listening', resolve));
  try {
    await command('webhooks', `http://127.0.0.1:${server.address().port}`);
    await json('jobs', `smp_cases(${caseId(4)})`, { method: 'PATCH', body: { smp_title: 'Changed' } });
    await command('grant', 'cleo', 'customers', 'Auditor');
    const events = ['case-changed', 'roles-changed'];
    const all = () => events.every((event) => received.some(({ url }) => url === `/v1/hooks/dataverse/${event}`));
    for (const end = Date.now() + 15_000; !outside && !all() && Date.now() < end;) await new Promise((resolve) => setTimeout(resolve, 100));
    if (outside) return;
    assert.ok(all(), `Only these arrived: ${received.map(({ url }) => url)}`);
    assert.deepEqual([...new Set(received.map(({ key }) => key))], ['invented-webhook-key-for-tests-only']);
    const change = received.find(({ url }) => url.endsWith('case-changed')).body;
    assert.deepEqual([change.MessageName, change.PrimaryEntityName, change.PrimaryEntityId], ['Update', 'smp_case', caseId(4)]);
  } finally { server.close(); }
});
await check('the plug-in of the sample', async () => {
  const comments = async () => (await json('setup', `smp_comments?$select=smp_text&$filter=_smp_caseid_value eq ${caseId(4)}`)).value.length;
  const description = async () => (await json('setup', `smp_cases(${caseId(4)})?$select=smp_description`)).smp_description;
  const before = await comments();
  await command('plugin');
  await command('plugin');
  await json('jobs', `smp_cases(${caseId(4)})`, { method: 'PATCH', body: { smp_title: 'Retitled' } });
  assert.deepEqual([await comments() - before, await description()], [1, 'Followed up after the new title: Retitled']);
  await json('jobs', `smp_cases(${caseId(4)})`, { method: 'PATCH', body: { smp_description: 'Changed again' } });
  assert.equal(await comments() - before, 1);
  await command('reset');
});
await check('many rows at once, read page by page', async () => {
  const rows = Array.from({ length: 6000 }, () => ({ smp_tagid: crypto.randomUUID(), smp_name: 'Loaded' }));
  await command('rows', 'smp_tag', rows);
  const read = [];
  for (let next = "smp_tags?$select=smp_name&$filter=smp_name eq 'Loaded'"; next;) {
    const page = await json('pages', next);
    read.push(...page.value.map((row) => row.smp_tagid));
    next = page['@odata.nextLink']?.split('/api/data/v9.2/')[1];
  }
  assert.deepEqual(read.sort(), rows.map((row) => row.smp_tagid).sort());
  assert.ok(JSON.stringify(await command('staff', 'admin')).includes(main.staff.admin));
  await command('restart');
  assert.equal((await json('setup', 'smp_tags?$select=smp_name')).value.length, 2);
});
await check('throttle', async () => {
  await command('throttle', '1');
  await status('pages', 'WhoAmI');
  const refused = await tools.dataverse('pages', 'WhoAmI');
  assert.deepEqual([refused.status, refused.headers.has('retry-after')], [429, true]);
  await command('throttle', 'off');
  assert.equal(await status('pages', 'WhoAmI'), 200);
});

await check('faults', async () => {
  await command('fault', '503');
  assert.equal((await tools.dataverse('pages', 'WhoAmI')).status, 503);
  await command('fault', 'drop');
  await assert.rejects(tools.dataverse('pages', 'WhoAmI'));
  await command('fault', 'off');
  assert.equal(await status('pages', 'WhoAmI'), 200);
});

await check('reset brings everything back', async () => {
  const token = await command('token', 'ada', 'customers');
  await json('jobs', `smp_cases(${caseId(2)})`, { method: 'DELETE' });
  await command('signing-key', 'field', 'b');
  await command('fault', '500');
  await command('reset');
  assert.deepEqual(await cases('ada', 'customers'), CASES.customers.ada);
  assert.deepEqual(await cases('kaia', 'suppliers'), CASES.suppliers.kaia);
  assert.equal((await json('setup', `smp_cases(${caseId(4)})?$select=smp_title`)).smp_title, 'Broken window');
  assert.deepEqual((await json('setup', "smp_orders?$filter=smp_number eq 'SO-2001'")).value, []);
  assert.deepEqual((await json('setup', "accounts?$filter=name eq 'Invented'")).value, []);
  assert.deepEqual((await json('setup', 'serviceendpoints')).value, []);
  const { value } = await json('setup', 'powerpagesusermappings?$select=_contact_value,_siteid_value');
  assert.deepEqual(value.map((row) => [row._contact_value, row._siteid_value]).sort(), [[null, main.portals.partners.websiteId],
    [main.contacts.jonas, main.portals.suppliers.websiteId], [main.contacts.kaia, main.portals.suppliers.websiteId]].sort());
  assert.ok(verify(token, await publicKey(main.portals.customers)));
  assert.ok(verify(await command('token', 'mira', 'field'), (await command('describe')).organizations.second.portals.field.publicKeys.a));
});
if (process.argv.includes('--restart'))
  await check('restart starts again from the same state', async () => {
    const before = await publicKey(main.portals.partners);
    await json('jobs', `smp_cases(${caseId(2)})`, { method: 'DELETE' });
    await command('restart');
    assert.deepEqual(await cases('ada', 'customers'), CASES.customers.ada);
    assert.deepEqual(await cases('jonas', 'suppliers'), CASES.suppliers.jonas);
    assert.equal(await publicKey(main.portals.partners), before);
  });

console.log(failures ? `${failures} failed.` : 'Everything works.');
process.exitCode = failures ? 1 : 0;
