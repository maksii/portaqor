#!/usr/bin/env node
// Puts a browser file of this package into the source of a Power Pages site, as `pac pages download` writes it: the file and its record.
// It changes only that folder and talks to nobody. The package has it as the command portaqor-web-file.
import { createHash, randomUUID } from 'node:crypto';
import { existsSync, readFileSync, statSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';

const usage = `Usage: portaqor-web-file --site <folder> [--like <web file>] [client | client.classic | core | core.classic | browser | browser.classic]...

  --site  Folder of the site that "pac pages download" has written. It contains web-files.
  --like  A web file of the site. The new one gets its parent page and publishing state. Default: bootstrap.min.css or theme.css`;

const variants = { client: '', 'client.classic': '.classic', core: '.core', 'core.classic': '.core.classic', browser: '.browser', 'browser.classic': '.browser.classic' };
const defaults = ['bootstrap.min.css', 'theme.css'];

function unquote(text) {
  const quote = text[0];
  return text.length > 1 && (quote === '"' || quote === "'") && text.endsWith(quote) ? text.slice(1, -1) : text;
}

/** The fields of one record. Only the first colon separates the name and value. */
function read(path) {
  const fields = new Map();
  for (const line of readFileSync(path, 'utf8').split(/\r?\n/)) {
    const colon = line.indexOf(':');
    if (colon < 1) continue;
    const name = unquote(line.slice(0, colon).trim());
    if (!/^\w+$/.test(name)) continue;
    const value = line.slice(colon + 1).trim();
    fields.set(name, unquote(value.endsWith(',') ? value.slice(0, -1).trimEnd() : value));
  }
  return fields;
}

/** Microsoft does not document the fields, so the record follows one of the site and takes over only what is known here. */
function recordLike(fields, name) {
  const id = randomUUID();
  const own = {
    webfileid: id, name, partialurl: name, hiddenfromsitemap: true, excludefromsearch: true,
    annotationid: randomUUID(), objectid: id, filename: name, mimetype: 'text/javascript',
  };
  const kept = new Set(['parentpageid', 'publishingstateid', 'isdocument', 'objecttypecode']);
  const lines = [];
  const seen = new Set();
  for (const [field, value] of fields) {
    const short = field.replace(/^(adx|mspp)_/, '');
    seen.add(short);
    if (Object.hasOwn(own, short)) lines.push(`${field}: ${own[short]}`);
    else if (kept.has(short)) lines.push(`${field}: ${value}`);
  }
  for (const needed of ['webfileid', 'name', 'partialurl', 'parentpageid', 'publishingstateid']) {
    if (!seen.has(needed)) throw new Error(`The record has no ${needed}. Choose another web file with --like.`);
  }
  return lines.join('\n') + '\n';
}

function main() {
  const { values, positionals } = parseArgs({
    options: { site: { type: 'string' }, like: { type: 'string' }, help: { type: 'boolean' } }, allowPositionals: true,
  });
  if (values.help) return console.log(usage);
  if (!values.site) throw new Error(usage);
  const folder = join(values.site, 'web-files');
  if (!existsSync(folder) || !statSync(folder).isDirectory()) throw new Error(`${folder} does not exist. Run pac pages download first.`);
  const source = fileURLToPath(new URL('web/', import.meta.url));
  const { version, files } = JSON.parse(readFileSync(join(source, 'integrity.json'), 'utf8'));
  const record = name => join(folder, `${name}.webfile.yml`);

  // Check everything before the first file is written.
  const work = (positionals.length ? positionals : ['client']).map(variant => {
    if (!Object.hasOwn(variants, variant)) throw new Error(`Unknown file ${variant}.\n\n${usage}`);
    const name = `portaqor-client-${version}${variants[variant]}.js`;
    const content = readFileSync(join(source, name));
    if ('sha384-' + createHash('sha384').update(content).digest('base64') !== files[name]) throw new Error(`${name} does not match integrity.json.`);
    if (existsSync(record(name))) return { name, content };
    const like = values.like ?? defaults.find(file => existsSync(record(file)));
    if (!like || !existsSync(record(like))) throw new Error('Name a web file of the site with --like.');
    return { name, content, text: recordLike(read(record(like)), name) };
  });
  for (const { name, content, text } of work) {
    writeFileSync(join(folder, name), content);
    // An existing record keeps its ID, so the upload changes it and adds no second one.
    if (text) writeFileSync(record(name), text);
    console.log(`${join(folder, name)}  ${files[name]}`);
  }
}

try {
  main();
} catch (error) {
  console.error(error.message);
  process.exitCode = 1;
}
