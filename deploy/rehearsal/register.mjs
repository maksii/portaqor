// Registers the certificates of the two applications at the first simulated organization, and writes what the host needs from Mirage: its certificate
// authority and the public keys of the portals.
import fs from 'node:fs';
import { publicCertificate } from './certificate.mjs';
import path from 'node:path';
import { certificateAuthority, environment, writeKeys } from '/sample/tools.mjs';

// Applications of their own, with the security roles of the managed identities of the simulation.
const applications = [
  { purpose: 'pages', appId: 'a9900000-0000-4000-8000-000000000021', roles: ['Portaqor Service', 'Portaqor Act For Contacts', 'Sample Business'] },
  { purpose: 'jobs', appId: 'a9900000-0000-4000-8000-000000000022', roles: ['Portaqor Service', 'Portaqor Act For Contacts', 'Sample Business', 'Sample Master Data'] },
];
const folder = process.argv[2];
fs.mkdirSync(path.join(folder, 'ca', 'main'), { recursive: true });
await writeKeys(folder);
fs.writeFileSync(path.join(folder, 'ca', 'main', 'mirage.pem'), await certificateAuthority('main'));

{
  const [name, organization] = ['main', environment.organizations.main];
  const api = `${Object.values(organization.portals)[0].origin}/_sim/api`;
  const { csrf } = await (await fetch(`${api}/status`)).json();
  const post = async (address, body) => {
    const response = await fetch(api + address, { method: 'POST', redirect: 'error', headers: { 'content-type': 'application/json', 'x-sim-csrf': csrf }, body: JSON.stringify(body) });
    if (!response.ok && response.status !== 409) throw new Error(`${name} ${address}: ${response.status} ${(await response.text()).slice(0, 300)}`);
  };
  for (const { purpose, appId, roles } of applications) {
    await post('/dataverse/applications', { appId, displayName: `Portaqor ${purpose} with a certificate`, roles });
    await post(`/dataverse/applications/${appId}/certificates`, { certificatePem: publicCertificate(fs.readFileSync(path.join(folder, `${purpose}.crt`))) });
  }
}
console.log('registered');
