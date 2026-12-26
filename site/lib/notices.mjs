// The licences of the packages whose code ends up in the built site. Each must be one that eng/licences.json allows.
import { existsSync, readFileSync, readdirSync } from 'node:fs';
import path from 'node:path';

export function notices(root, modules) {
  const allowed = JSON.parse(readFileSync(path.join(root, 'eng/licences.json'), 'utf8')).allowed;
  const problems = [];
  const folders = new Map();
  for (const id of modules) {
    const match = /^(?:\0[^/]*)?(.*\/node_modules\/(?:@[^/]+\/)?[^/?]+)\//.exec(id.replaceAll('\\', '/'));
    if (!match) continue;
    const about = JSON.parse(readFileSync(path.join(match[1], 'package.json'), 'utf8'));
    folders.set(`${about.name} ${about.version}`, { folder: match[1], licence: about.license });
  }
  const parts = [...folders].sort().map(([name, { folder, licence }]) => {
    if (!allowed.includes(licence)) problems.push(`third-party notices: ${name} has the licence "${licence}", which eng/licences.json does not allow`);
    const file = existsSync(folder) && readdirSync(folder).find(entry => /^licen[cs]e(\.md|\.txt)?$/i.test(entry));
    if (!file) problems.push(`third-party notices: ${name} has no licence file`);
    return `${'='.repeat(78)}\n${name} (${licence})\n${'='.repeat(78)}\n\n${file ? readFileSync(path.join(folder, file), 'utf8').trim() : ''}\n`;
  });
  if (!parts.length) problems.push('third-party notices: no package was found in the built code');
  return { text: `The website of Portaqor contains code of these packages.\n\n${parts.join('\n')}`, problems };
}
