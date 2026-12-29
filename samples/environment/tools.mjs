// Commands for the simulated environment. Run "node tools.mjs" to see them. Node tests may import the functions, and every
// other test can send the same commands to the control address, see docs/guides/paqvilo.md.
import crypto from 'node:crypto';
import fs from 'node:fs';
import https from 'node:https';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { describe, fixture, local, portsOf } from './mirage/environment.mjs';
import { organizations, plugin, portals, signingKeys, webhookKey, webhookKeyHeader, webhookSteps } from './mirage/model.mjs';
import { permissionRow } from './mirage/sources.mjs';

const ports = portsOf(process.env.SAMPLE_PORTS ?? '81', process.env.SAMPLE_DATAVERSE_PORT);
/** Addresses and ids: from the file that start.mjs has written, or from the first digits of the ports. */
export const environment = process.env.SAMPLE_ENVIRONMENT
  ? fixture(JSON.parse(fs.readFileSync(process.env.SAMPLE_ENVIRONMENT, 'utf8')))
  : describe(ports, undefined, process.env.SAMPLE_BACKEND_URL || local(ports.backend));

function endpoint(address, allowBackend = false) {
  const url = new URL(address);
  const loopback = ['127.0.0.1', 'localhost', '[::1]'].includes(url.hostname);
  if (url.username || url.password || !['http:', 'https:'].includes(url.protocol) ||
      (!loopback && !(allowBackend && url.origin === new URL(environment.backend).origin)))
    throw new Error('Use an HTTP or HTTPS loopback address for the simulator.');
  return url;
}

// Following a redirect could send credentials to a different host.
const requestLocal = (address, options) => fetch(endpoint(address), { ...options, redirect: 'error' });

function find(kind, name) {
  for (const [key, organization] of Object.entries(environment.organizations))
    if (Object.hasOwn(organization[kind], name)) return { key, organization, value: organization[kind][name] };
  throw new Error(`There is no ${name} in ${kind}.`);
}

// ---------------------------------------------------------------- Mirage's own administration, through a portal's port

async function admin(portal, method, path, body) {
  const api = `${portal.origin}/_sim/api`;
  const { csrf } = await (await requestLocal(`${api}/status`)).json();
  const response = await requestLocal(api + path, {
    method, headers: { 'content-type': 'application/json', 'x-sim-csrf': csrf }, body: body && JSON.stringify(body),
  });
  if (!response.ok) {
    const detail = response.status === 409 ? await response.clone().json().catch(() => null) : null;
    throw new Error(`${method} ${path} answered ${response.status}: ${(await response.text()).slice(0, 300)}`,
      { cause: { status: response.status, code: detail?.error?.code } });
  }
  return response;
}

// ---------------------------------------------------------------- portal visitors

/** Signs a contact in without a browser and returns the portal's session cookie. */
export async function signIn(contactKey, portalKey) {
  const { organization, value: portal } = find('portals', portalKey);
  const response = await admin(portal, 'POST', '/session/sign-in', { contactId: organization.contacts[contactKey] });
  return response.headers.getSetCookie().map((cookie) => cookie.split(';')[0]).join('; ');
}

/** The portal's token for that contact, or null for a visitor who is not signed in. */
export async function portalToken(contactKey, portalKey) {
  const { value: portal } = find('portals', portalKey);
  const query = new URLSearchParams({ client_id: portal.clientId, response_type: 'token', state: 'sample', nonce: crypto.randomBytes(8).toString('hex') });
  const response = await requestLocal(`${portal.origin}/_services/auth/token?${query}`, {
    method: 'POST',
    headers: { 'X-Requested-With': 'XMLHttpRequest', ...(contactKey ? { cookie: await signIn(contactKey, portalKey) } : {}) },
  });
  if (!response.ok) throw new Error(`The portal answered ${response.status}: ${(await response.text()).slice(0, 300)}`);
  return response.headers.has('x-responded-json') ? null : (await response.text()).trim();
}

export const claimsOf = (token) => JSON.parse(Buffer.from(token.split('.')[1], 'base64url'));

// ---------------------------------------------------------------- Dataverse as an application user

const tokens = new Map();
async function identityToken(identity, organization) {
  const target = environment.organizations[organization];
  const query = new URLSearchParams({ 'api-version': '2018-02-01', resource: target.dataverse, client_id: target.identities[identity] });
  const { access_token: token } = await (await requestLocal(`${target.managedIdentity}?${query}`, { headers: { Metadata: 'true' } })).json();
  if (!token) throw new Error(`No token for ${identity}.`);
  return token;
}

/**
 * Calls the Dataverse Web API as pages, jobs, staffcheck or setup, with a managed identity token.
 * `body` is sent as JSON; `text` makes a body of another type from the address of the API.
 */
export async function dataverse(identity, path, { method = 'GET', body, text, headers, organization = 'main' } = {}) {
  const root = `${environment.organizations[organization].dataverse}/api/data/v9.2/`;
  const key = `${organization} ${identity}`;
  const send = async () => {
    if (!tokens.has(key)) tokens.set(key, await identityToken(identity, organization));
    return requestLocal(root + path, { method, body: text ? text(root) : body && JSON.stringify(body),
      headers: { authorization: `Bearer ${tokens.get(key)}`, accept: 'application/json', 'content-type': 'application/json', ...headers } });
  };
  const response = await send();
  if (response.status !== 401) return response;
  tokens.delete(key); // the token has ended, or Mirage has started again
  return send();
}

/**
 * Sends writes as one change set: all of them happen or none. It is also much faster, because Mirage saves its state after
 * every request. `reference` instead of `body` links a row.
 */
export async function changeSet(organization, operations) {
  const parts = operations.map(({ method, path, body, reference }, i) => [
    '--set', 'Content-Type: application/http', 'Content-Transfer-Encoding: binary', `Content-ID: ${i + 1}`, '',
    `${method} {root}${path} HTTP/1.1`, ...(method === 'PATCH' ? ['If-Match: *'] : []), 'Content-Type: application/json', '',
    JSON.stringify(body ?? (reference ? { '@odata.id': `{root}${reference}` } : {})), '',
  ].join('\r\n'));
  const response = await dataverse('setup', '$batch', { organization, method: 'POST', headers: { 'content-type': 'multipart/mixed; boundary=batch' },
    text: (root) => ['--batch', 'Content-Type: multipart/mixed; boundary=set', '', ...parts, '--set--', '--batch--', ''].join('\r\n').replaceAll('{root}', root) });
  const text = await response.text();
  const failed = text.match(/HTTP\/1\.1 [45][^]*?(?=\r\n--)/)?.[0];
  if (!response.ok || failed) throw new Error(`The change set was refused: ${(failed ?? text).slice(0, 600)}`);
}

async function change(organization, path, method, body) {
  const response = await dataverse('setup', path, { organization, method, body, headers: { prefer: 'return=representation' } });
  if (!response.ok) throw new Error(`${method} ${path} answered ${response.status}: ${(await response.text()).slice(0, 400)}`);
  return response.status === 204 ? null : response.json();
}

// ---------------------------------------------------------------- many rows at once

/**
 * Puts rows straight into a table of the simulator, for tests that need thousands: the Web API takes about 10 ms for each
 * row, this a few seconds for all of them. No plug-in or webhook hears of them. Each row gets the other columns of the
 * first row of the table, which needs one. "reset" removes such rows one by one, so use "restart" after many of them.
 */
export async function loadRows(table, rows, organization = 'main') {
  const portal = Object.values(environment.organizations[organization].portals)[0];
  for (let attempt = 1; ; attempt++) {
    const state = await (await requestLocal(`${portal.origin}/_sim/api/state/export`)).json();
    const { [`${table}id`]: _, ...common } = state.tables[table][0];
    for (const row of rows) state.tables[table].push({ ...common, ...row });
    try {
      await admin(portal, 'POST', '/state/import', state);
      return;
    } catch (error) {
      // A webhook may have changed asyncoperation since the export. Mirage applied nothing. Re-read all tables.
      if (attempt === 5 || error.cause?.status !== 409 || error.cause.code !== 'StateConflict') throw error;
      await new Promise(resolve => setTimeout(resolve, 250 * attempt));
    }
  }
}

// ---------------------------------------------------------------- changes while everything runs

/** Gives a contact a web role or takes it away. The portal and Dataverse both see it at once. */
export async function setRole(contactKey, portalKey, roleName, granted) {
  const { key, organization } = find('portals', portalKey);
  const portal = portals[portalKey];
  const role = portal.roles.find((entry) => entry.name === roleName).id;
  const [set, link] = portal.dataModel === 'enhanced'
    ? ['powerpagecomponents', 'powerpagecomponent_mspp_webrole_contact']
    : ['adx_webroles', 'adx_webrole_contact'];
  const contact = organization.contacts[contactKey];
  if (granted)
    await change(key, `${set}(${role})/${link}/$ref`, 'POST', { '@odata.id': `${organization.dataverse}/api/data/v9.2/contacts(${contact})` });
  else await change(key, `${set}(${role})/${link}(${contact})/$ref`, 'DELETE');
}

/** Changes rights of a table permission, for example { read: false }. Without changes it restores the original. */
export async function setPermission(portalKey, name, changes = {}) {
  const { key } = find('portals', portalKey);
  const portal = portals[portalKey];
  const { set, id, row } = permissionRow(portal, name, changes);
  await change(key, `${set}(${id})`, 'PATCH', row);
}

/** Whether every portal gives out its public key and every Dataverse asks for a token. */
export async function isHealthy() {
  const expect = async (url, status) => (await requestLocal(url, { signal: AbortSignal.timeout(5000) })).status === status;
  const checks = Object.values(environment.organizations).flatMap((organization) => [
    expect(`${organization.dataverse}/api/data/v9.2/WhoAmI`, 401),
    ...Object.values(organization.portals).map((portal) => expect(portal.publicKey, 200)),
  ]);
  return (await Promise.all(checks.map((check) => check.catch(() => false)))).every(Boolean);
}

/**
 * Makes sure that a contact has a Dataverse user on a portal with enhanced authorization, and returns the row that maps
 * them. Mirage makes both at the first request for data. Without `site` the website stays as Mirage writes it; false
 * empties it until the contact asks the portal for data again, true fills it.
 */
export async function setMapping(contactKey, portalKey, site) {
  const { key, organization, value: portal } = find('portals', portalKey);
  const contact = organization.contacts[contactKey];
  // The simulator creates the user at the first request for data, not at sign-in.
  const visit = await requestLocal(`${portal.origin}/_api/smp_tags?$select=smp_name`, { headers: { cookie: await signIn(contactKey, portalKey) } });
  if (!visit.ok) throw new Error(`The visit answered ${visit.status}.`);
  const query = `powerpagesusermappings?$select=_systemuser_value,_siteid_value,_contact_value&$filter=_contact_value eq ${contact}`;
  const { value: [row] } = await change(key, query, 'GET');
  if (!row) throw new Error(`${portalKey} has no enhanced authorization.`);
  const mapping = `powerpagesusermappings(${row.powerpagesusermappingid})`;
  if (site != null) await change(key, mapping, 'PATCH', { 'siteid_powerpagesite@odata.bind': site ? `/powerpagesites(${portal.websiteId})` : null });
  return { mapping: row.powerpagesusermappingid, contact, user: row._systemuser_value, website: (site ?? row._siteid_value) ? portal.websiteId : null };
}

/** Waits until Mirage answers and lets the contacts that model.mjs calls "mapped" make their first visit. */
export async function prepareVisitors() {
  for (const end = Date.now() + 180_000; !(await isHealthy()); await new Promise((resolve) => setTimeout(resolve, 100)))
    if (Date.now() > end) throw new Error('Mirage did not start in three minutes.');
  for (const [key, organization] of Object.entries(environment.organizations))
    for (const [portal] of Object.entries(organization.portals).filter(([, entry]) => entry.enhancedAuthorization))
      for (const person of organizations[key].people.filter((entry) => entry.mapped)) await setMapping(person.key, portal);
}

/** Runs a command where start.mjs runs. Only that process knows the first state and can start Mirage again. */
async function control(command) {
  const response = await requestLocal(`${environment.control}/${command}`, { method: 'POST', headers: { 'x-sample': '1' } });
  if (!response.ok) throw new Error(await response.json());
}
/** Restores rows, roles and permissions, and removes webhooks, the request limit and faults. Keys, sessions and users stay. */
export const reset = () => control('reset');
/** Starts every organization again from scratch. Nobody is signed in afterwards. */
export const restart = () => control('restart');

/**
 * Dataverse posts to the address after these messages, asynchronously. Only loopback addresses are allowed. A message
 * without a table, such as Associate, is sent for every table.
 */
export async function addWebhook(url, table, organization = 'main', messages = ['Create', 'Update', 'Delete']) {
  await addWebhooks([{ url, table, messages }], organization);
}

/** Registers the steps of model.mjs for the sample's caller "dataverse". A caller belongs to one organization, so the second has its own. */
export async function addSampleWebhooks(backend = environment.backend, organization = 'main') {
  const caller = organization === 'main' ? 'dataverse' : `dataverse-${organization}`;
  await addWebhooks(webhookSteps.map(({ event, ...step }) => ({ ...step, url: `${backend}/v1/hooks/${caller}/${event}` })), organization);
}

async function addWebhooks(steps, organization) {
  for (const step of steps) endpoint(step.url);
  const oneOf = (column, values) => [...new Set(values)].map((value) => `${column} eq '${value}'`).join(' or ');
  const { value: messages } = await change(organization,
    `sdkmessages?$select=name&$filter=${oneOf('name', steps.flatMap((step) => step.messages))}`, 'GET');
  const tables = steps.flatMap(({ table }) => table ?? []);
  const { value: filters } = tables.length ? await change(organization,
    `sdkmessagefilters?$select=primaryobjecttypecode,_sdkmessageid_value&$filter=${oneOf('primaryobjecttypecode', tables)}`, 'GET') : { value: [] };
  await changeSet(organization, steps.flatMap(({ url, table, messages: names }) => {
    const name = new URL(url).pathname;
    const endpoint = crypto.randomUUID();
    return [
      { method: 'POST', path: 'serviceendpoints', body: {
        serviceendpointid: endpoint, name, contract: 8, messageformat: 2, authtype: 5, url,
        authvalue: `<settings><setting name="${webhookKeyHeader}" value="${webhookKey}" /></settings>`,
      } },
      ...names.map((message) => {
        const { sdkmessageid } = messages.find((entry) => entry.name === message);
        const filter = table && filters.find((entry) => entry.primaryobjecttypecode === table && entry._sdkmessageid_value === sdkmessageid);
        return { method: 'POST', path: 'sdkmessageprocessingsteps', body: {
          name: `${name}: ${message} of ${table ?? 'any table'}`, mode: 1, stage: 40, rank: 1, supporteddeployment: 0, asyncautodelete: true,
          'sdkmessageid@odata.bind': `/sdkmessages(${sdkmessageid})`,
          ...(filter ? { 'sdkmessagefilterid@odata.bind': `/sdkmessagefilters(${filter.sdkmessagefilterid})` } : {}),
          'eventhandler_serviceendpoint@odata.bind': `/serviceendpoints(${endpoint})`,
        } };
      }),
    ];
  }));
}

/**
 * Registers the step of the sample's plug-in, see mirage/plugins.mjs. It runs after an update of the title of a case.
 * Calling it again changes nothing.
 */
export async function addSamplePlugin(organization = 'main') {
  const { value: [message] } = await change(organization, "sdkmessages?$select=name&$filter=name eq 'Update'", 'GET');
  const { value: [filter] } = await change(organization, 'sdkmessagefilters?$select=primaryobjecttypecode'
    + `&$filter=primaryobjecttypecode eq 'smp_case' and _sdkmessageid_value eq ${message.sdkmessageid}`, 'GET');
  await change(organization, `pluginassemblies(${plugin.assemblyId})`, 'PATCH',
    { name: 'Sample.Plugins', version: '1.0.0.0', culture: 'neutral', publickeytoken: 'null', isolationmode: 2, sourcetype: 0 });
  await change(organization, `plugintypes(${plugin.typeId})`, 'PATCH', { typename: plugin.typeName, name: plugin.typeName,
    friendlyname: plugin.typeName, 'pluginassemblyid@odata.bind': `/pluginassemblies(${plugin.assemblyId})` });
  await change(organization, `sdkmessageprocessingsteps(${plugin.stepId})`, 'PATCH', {
    name: `${plugin.typeName}: Update of smp_case`, mode: 0, stage: 40, rank: 1, supporteddeployment: 0, filteringattributes: 'smp_title',
    'plugintypeid@odata.bind': `/plugintypes(${plugin.typeId})`, 'sdkmessageid@odata.bind': `/sdkmessages(${message.sdkmessageid})`,
    'sdkmessagefilterid@odata.bind': `/sdkmessagefilters(${filter.sdkmessagefilterid})`,
  });
}

/** Every application user gets 429 after this many requests in five minutes; null removes the limit. */
export const throttle = (requests, organization = 'main') =>
  admin(Object.values(environment.organizations[organization].portals)[0], 'PATCH', '/dataverse/environment', { requestsPer300s: requests });

/**
 * Lets every request of the Web API of an organization fail with 503 or 500, or lets it get no answer: "timeout" keeps the
 * connection open, "drop" closes it. A share such as 0.2 takes a part of the requests. null ends it.
 */
export const fault = (answer, share = 1, organization = 'main') =>
  admin(Object.values(environment.organizations[organization].portals)[0], 'PATCH', '/dataverse/environment',
    { faults: answer === null ? null : [{ answer: ['503', '500'].includes(answer) ? Number(answer) : answer, share }] });

// ---------------------------------------------------------------- signing keys

/** Writes the public key of every portal to `<folder>/<portal>.pem`, and both keys of a portal that has its own. */
export async function writeKeys(folder) {
  fs.mkdirSync(folder, { recursive: true });
  const { organizations: running } = await describeRunning();
  const files = await Promise.all(Object.values(running).flatMap((organization) => Object.entries(organization.portals)).flatMap(([name, portal]) => [
    [name, requestLocal(portal.publicKey).then((response) => response.text())],
    ...Object.entries(portal.publicKeys ?? {}).map(([key, pem]) => [`${name}-${key}`, pem]),
  ]).map(async ([name, pem]) => {
    const file = path.resolve(folder, `${name}.pem`);
    // A host can start and read the file at this moment, so the new one takes its place as a whole.
    fs.writeFileSync(`${file}.new`, await pem);
    fs.renameSync(`${file}.new`, file);
    return file;
  }));
  return files;
}

/** Lets a portal that has its own keys sign with the other one, as after a certificate was replaced. */
export async function useSigningKey(portalKey, key) {
  const { value: portal } = find('portals', portalKey);
  await admin(portal, 'PATCH', `/portal-settings/${encodeURIComponent('CustomCertificates/ImplicitGrantflow')}`, { value: signingKeys[key] });
}

/** The description of the running environment, with the public keys that only start.mjs knows. */
const describeRunning = async () => fixture(await (await requestLocal(environment.control)).json());

// ---------------------------------------------------------------- staff sign-in over TLS

export async function certificateAuthority(organization = 'main') {
  return (await requestLocal(environment.organizations[organization].certificateAuthority)).text();
}

/** Signs a staff user in with the authorization code flow and PKCE, as a browser would, and returns the ID token's claims. */
export async function staffSignIn(user) {
  const { staffAuthority, adminClientId, staff } = environment.organizations.main;
  const ca = await certificateAuthority();
  const call = (url, body, headers) => new Promise((resolve, reject) => {
    if (new URL(url).origin !== new URL(staffAuthority).origin) throw new Error('Unexpected origin for staff sign-in.');
    const request = https.request(url, { ca, method: body ? 'POST' : 'GET',
      headers: { ...(body ? { 'content-type': 'application/x-www-form-urlencoded' } : {}), ...headers } }, (response) => {
      let text = '';
      response.setEncoding('utf8').on('data', (part) => { text += part; }).on('end', () => resolve({ status: response.statusCode, text }));
    });
    request.on('error', reject).end(body && String(new URLSearchParams(body)));
  });
  const metadata = JSON.parse((await call(`${staffAuthority}/.well-known/openid-configuration`)).text);
  const verifier = crypto.randomBytes(32).toString('base64url');
  const request = {
    client_id: adminClientId, response_type: 'code', response_mode: 'form_post', state: 'sample', nonce: crypto.randomUUID(),
    redirect_uri: `${environment.backend}/admin/signin-oidc`,
    scope: 'openid profile',
  };
  const page = await call(metadata.authorization_endpoint, { ...request, oid: staff[user] }, { origin: new URL(staffAuthority).origin });
  const code = page.text.match(/name="code" value="([^"]+)"/)?.[1];
  if (!code) throw new Error(`Sign-in answered ${page.status}.`);
  const answer = await call(metadata.token_endpoint, {
    grant_type: 'authorization_code', code, code_verifier: verifier, redirect_uri: request.redirect_uri, client_id: adminClientId,
    client_secret: process.env.SAMPLE_ADMIN_CLIENT_SECRET ?? 'invented-admin-secret',
  });
  const claims = claimsOf(JSON.parse(answer.text).id_token);
  if (claims.nonce !== request.nonce || claims.iss !== metadata.issuer) throw new Error('The ID token does not belong to this sign-in.');
  return claims;
}

// ---------------------------------------------------------------- commands

const read = async (response) => {
  const text = await response.text();
  return { status: response.status, body: text && JSON.parse(text) };
};

async function callBackend(contact, portal, address) {
  const url = endpoint(address, true);
  return read(await fetch(url, { redirect: 'error', headers: { authorization: `Bearer ${await portalToken(contact, portal)}` } }));
}

async function callPortal(contact, portal, address) {
  const { origin } = find('portals', portal).value;
  const url = new URL(address, origin);
  if (url.origin !== origin || url.username || url.password || !url.pathname.startsWith('/_api/'))
    throw new Error('Use a portal path starting with /_api/.');
  return read(await requestLocal(url, { headers: { cookie: await signIn(contact, portal) } }));
}

const commands = new Map(Object.entries({
  describe: ['', describeRunning],
  keys: ['<folder>', writeKeys],
  claims: ['<contact> <portal>', async (contact, portal) => {
    const token = await portalToken(contact, portal);
    return token ? claimsOf(token) : 'Not signed in: the portal gives no token.';
  }],
  call: ['<contact> <portal> <url>   (calls your backend with the portal token)', callBackend],
  portal: ['<contact> <portal> </_api/...>', callPortal],
  dataverse: ['<identity> <path> [organization]', async (identity, address, organization) => read(await dataverse(identity, address, { organization }))],
  rows: ['<table> <rows as JSON> [organization]   (thousands of rows in seconds)', (table, rows, organization) =>
    loadRows(table, typeof rows === 'string' ? JSON.parse(rows) : rows, organization)],
  grant: ['<contact> <portal> <web role>', (contact, portal, role) => setRole(contact, portal, role, true)],
  revoke: ['<contact> <portal> <web role>', (contact, portal, role) => setRole(contact, portal, role, false)],
  permission: ['<portal> <permission> [{"read":false}]', (portal, name, changes) =>
    setPermission(portal, name, typeof changes === 'string' ? JSON.parse(changes) : changes)],
  mapping: ['<contact> <portal> [filled | empty]   (the website of the mapping)', (contact, portal, site) =>
    setMapping(contact, portal, site && site === 'filled')],
  'signing-key': ['<portal> <a | b>', useSigningKey],
  webhooks: ['[backend address] [organization]   (the steps of the sample)', addSampleWebhooks],
  webhook: ['<url> [table] [organization]', addWebhook],
  plugin: ['[organization]   (the plug-in step of the sample)', addSamplePlugin],
  throttle: ['<requests in 5 minutes | off> [organization]', (requests, organization) => throttle(requests === 'off' ? null : Number(requests), organization)],
  fault: ['<503 | 500 | timeout | drop | off> [share] [organization]', (answer, share, organization) =>
    fault(answer === 'off' ? null : answer, share === undefined ? 1 : Number(share), organization)],
  staff: ['<staff user>', staffSignIn],
  certificate: ['[organization]', certificateAuthority],
  reset: ['', reset],
  restart: ['', restart],
}));
// Only for tests that ask the control address. The command line never prints a token or a cookie.
const secrets = new Map([['token', portalToken], ['cookie', signIn]]);

/** Runs a command for the control address. `own` holds the commands of start.mjs itself. */
export function answerCommand(name, values, own) {
  const command = new Map(Object.entries(own)).get(name) ?? secrets.get(name) ?? commands.get(name)?.[1];
  if (typeof command !== 'function') throw new Error('There is no command by that name.');
  if (!Array.isArray(values)) throw new Error('Pass command arguments as a JSON array.');
  return command(...values.map((value) => value ?? undefined));
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) {
  const [name, ...values] = process.argv.slice(2);
  if (commands.has(name)) {
    const result = await commands.get(name)[1](...values);
    if (result !== undefined) console.log(typeof result === 'string' ? result : JSON.stringify(result, null, 2));
  } else {
    const help = [...commands].map(([key, [usage]]) => `  ${key} ${usage}`).join('\n');
    console.log(`Commands (SAMPLE_PORTS or SAMPLE_ENVIRONMENT selects the environment, default 81):\n${help}`);
  }
}
