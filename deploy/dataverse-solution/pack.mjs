// Packs the unpacked solution of this folder into the .zip that Dataverse imports. No packages are needed.
//   node pack.mjs <out.zip> [--no-standard-data-model | --no-enhanced-data-model]
// A security role can only name privileges of tables that the environment has: leave out the data model that yours does not have.
import { mkdirSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { crc32, deflateRawSync } from 'node:zlib';

const root = path.dirname(fileURLToPath(import.meta.url));
const read = (file) => readFileSync(path.join(root, file), 'utf8').replace(/^﻿?<\?xml[^>]*\?>\s*/, '');

const args = process.argv.slice(2);
const flags = args.filter((arg) => arg.startsWith('--'));
const [out, ...rest] = args.filter((arg) => !arg.startsWith('--'));
const models = { '--no-standard-data-model': /^\s*<RolePrivilege name="prv[A-Za-z]+adx_[^\n]*\n/gm, '--no-enhanced-data-model': /^\s*<RolePrivilege name="prv[A-Za-z]+powerpage[^\n]*\n/gm };
if (!out || rest.length || flags.length > 1 || flags.some((flag) => !models[flag])) {
  console.error(`usage: node pack.mjs <out.zip> [${Object.keys(models).join(' | ')}]`);
  process.exit(2);
}

const roles = readdirSync(path.join(root, 'Roles')).filter((file) => file.endsWith('.xml')).sort()
  .map((file) => flags.reduce((xml, flag) => xml.replace(models[flag], ''), read(`Roles/${file}`)));
const solution = read('Other/Solution.xml');
// Every role is a component of the solution and nothing else is: a role that is missing there would not be imported.
const ids = (xml, pattern) => [...xml.matchAll(pattern)].map((match) => match[1].toLowerCase()).sort().join();
if (ids(roles.join(), /<Role id="\{([^}]+)\}"/g) !== ids(solution, /<RootComponent type="20" id="\{([^}]+)\}"/g))
  throw new Error('Other/Solution.xml and Roles/ do not name the same roles.');
const customizations = read('Other/Customizations.xml').replace('<Roles />', () => `<Roles>\n${roles.join('')}  </Roles>`);
if (!customizations.includes('<Role id=')) throw new Error('Other/Customizations.xml has no <Roles /> for the roles.');

const declaration = '<?xml version="1.0" encoding="utf-8"?>\n';
const files = {
  '[Content_Types].xml': '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="xml" ContentType="application/octet-stream" /></Types>\n',
  'solution.xml': solution,
  'customizations.xml': customizations,
};

// ZIP with deflate. The date of every entry is 1980-01-01, so the same source gives the same bytes.
const parts = [];
const directory = [];
let offset = 0;
for (const [name, text] of Object.entries(files)) {
  const data = Buffer.from(declaration + text, 'utf8');
  const packed = deflateRawSync(data);
  const header = Buffer.alloc(30);
  header.writeUInt32LE(0x04034b50, 0);
  header.writeUInt16LE(20, 4);
  header.writeUInt16LE(8, 8);
  header.writeUInt16LE(0x21, 12);
  header.writeUInt32LE(crc32(data), 14);
  header.writeUInt32LE(packed.length, 18);
  header.writeUInt32LE(data.length, 22);
  header.writeUInt16LE(name.length, 26);
  const entry = Buffer.alloc(46);
  entry.writeUInt32LE(0x02014b50, 0);
  entry.writeUInt16LE(20, 4);
  header.copy(entry, 6, 4, 30);
  entry.writeUInt32LE(offset, 42);
  parts.push(header, Buffer.from(name), packed);
  directory.push(entry, Buffer.from(name));
  offset += header.length + name.length + packed.length;
}
const size = directory.reduce((sum, part) => sum + part.length, 0);
const end = Buffer.alloc(22);
end.writeUInt32LE(0x06054b50, 0);
end.writeUInt16LE(Object.keys(files).length, 8);
end.writeUInt16LE(Object.keys(files).length, 10);
end.writeUInt32LE(size, 12);
end.writeUInt32LE(offset, 16);
mkdirSync(path.dirname(path.resolve(out)), { recursive: true });
writeFileSync(out, Buffer.concat([...parts, ...directory, end]));
console.log(`Packed ${roles.length} roles into ${path.resolve(out)}`);
