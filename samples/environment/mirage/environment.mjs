// Addresses and ids of one environment. start.mjs, tools.mjs and tests read the same description. It holds no secret.
import crypto from 'node:crypto';
import net from 'node:net';
import { contactId, organizations, portals } from './model.mjs';

export const local = (port, scheme = 'http') => `${scheme}://127.0.0.1${port === 80 ? '' : `:${port}`}`;

const OFFSETS = {
  backend: 0, customers: 1, partners: 2, suppliers: 3, control: 5, main: 10, mainTls: 11, mainTds: 12,
  field: 21, second: 30, secondTls: 31, secondTds: 32,
};

/** `prefix` is the first digits of every port: 81 gives 8100 to 8132. */
export const portsOf = (prefix, dataversePort) => ({
  ...Object.fromEntries(Object.entries(OFFSETS).map(([name, offset]) => [name, Number(prefix) * 100 + offset])),
  ...(dataversePort ? { main: Number(dataversePort) } : {}),
});

/**
 * Finds a prefix whose ports are all free and keeps others from taking the same one until `release` is called. The ports
 * lie below those that operating systems give to outgoing connections, so no connection can take one meanwhile.
 */
export async function claimPrefix() {
  const listen = (port) => new Promise((resolve) => {
    const server = net.createServer().once('error', () => resolve(null)).listen(port, '127.0.0.1', () => resolve(server));
  });
  const close = (server) => new Promise((resolve) => server.close(resolve));
  for (let attempt = 0; attempt < 200; attempt += 1) {
    // FreePort.Next in the .NET test kit assigns ports from 20000 while Mirage starts or restarts.
    const prefix = crypto.randomInt(110, 200);
    const { control, ...others } = portsOf(prefix);
    const claim = await listen(control);
    if (!claim) continue;
    const servers = await Promise.all(Object.values(others).map(listen));
    await Promise.all(servers.filter(Boolean).map(close));
    if (servers.every(Boolean)) return { prefix: String(prefix), release: () => close(claim) };
    await close(claim);
  }
  throw new Error('No free ports were found.');
}

export function describe(ports, selected = Object.keys(organizations), backend = local(ports.backend)) {
  return {
    backend,
    control: local(ports.control),
    organizations: Object.fromEntries(selected.map((key) => {
      const { tenantId, organizationId, identities, staff, adminApp, people, portals: members } = organizations[key];
      const [first] = members;
      return [key, {
        tenantId, organizationId,
        dataverse: local(ports[key]),
        managedIdentity: `${local(ports[key])}/metadata/identity/oauth2/token`,
        staffAuthority: `${local(ports[`${key}Tls`], 'https')}/${tenantId}/v2.0`,
        certificateAuthority: `${local(ports[first])}/_sim/api/dataverse/certificate`,
        identities: Object.fromEntries(identities.map((identity) => [identity.key, identity.clientId])),
        adminClientId: adminApp?.appId,
        staff: Object.fromEntries(staff.map((user) => [user.key, user.objectId])),
        contacts: Object.fromEntries(people.map((person) => [person.key, contactId(person.n)])),
        portals: Object.fromEntries(members.map((name) => [name, {
          origin: local(ports[name]), issuer: `127.0.0.1:${ports[name]}`, clientId: 'portaqor', websiteId: portals[name].websiteId,
          publicKey: `${local(ports[name])}/_services/auth/publickey`,
          dataModel: portals[name].dataModel, enhancedAuthorization: portals[name].authorization === 3,
        }])),
      }];
    })),
  };
}
