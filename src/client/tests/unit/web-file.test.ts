import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { copyFileSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test, type TestContext } from 'node:test';

const guid = (last: number) => `0c000000-0000-4000-8000-00000000000${last}`;
const name = 'portaqor-client-2.0.0-test.js';
const content = '/*! License */\n"client";\n';

function site(t: TestContext) {
  const root = mkdtempSync(join(tmpdir(), 'portaqor-web-'));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  const web = join(root, 'package/web');
  const folder = join(root, 'site/web-files');
  mkdirSync(web, { recursive: true });
  mkdirSync(folder, { recursive: true });
  copyFileSync(new URL('../../scripts/web-file.mjs', import.meta.url), join(root, 'package/web-file.mjs'));
  writeFileSync(join(web, name), content);
  writeFileSync(join(web, 'integrity.json'), JSON.stringify({
    version: '2.0.0-test', files: { [name]: 'sha384-' + createHash('sha384').update(content).digest('base64') },
  }));
  return {
    web, folder,
    run: (...args: string[]) => spawnSync(process.execPath, [join(root, 'package/web-file.mjs'), '--site', join(root, 'site'), ...args], { encoding: 'utf8' }),
    record: () => readFileSync(join(folder, `${name}.webfile.yml`), 'utf8'),
  };
}

test('the web file is the published one, and its record follows a web file of the site', t => {
  const { folder, run, record } = site(t);
  writeFileSync(join(folder, 'theme.css.webfile.yml'), [
    'adx_name: theme.css', 'adx_hiddenfromsitemap: false', `adx_parentpageid: ${guid(1)}`, 'adx_partialurl: theme.css', `adx_publishingstateid: ${guid(2)}`,
    'adx_summary: Colours of the site', `adx_webfileid: ${guid(3)}`, `annotationid: ${guid(4)}`, 'filename: theme.css', 'isdocument: true',
    'mimetype: text/css', `objectid: ${guid(3)}`, 'objecttypecode: adx_webfile', '',
  ].join('\r\n'));
  const { status, stdout } = run();
  assert.equal(status, 0);
  assert.match(stdout, /sha384-/);
  assert.equal(readFileSync(join(folder, name), 'utf8'), content);
  const text = record();
  const id = /^adx_webfileid: ([\da-f-]{36})$/m.exec(text)![1]!;
  assert.notEqual(id, guid(3));
  assert.ok(!text.includes(guid(4)));
  assert.equal(text.replace(/^annotationid: .*$/m, 'annotationid: x').replaceAll(id, 'ID'), [
    `adx_name: ${name}`, 'adx_hiddenfromsitemap: true', `adx_parentpageid: ${guid(1)}`, `adx_partialurl: ${name}`, `adx_publishingstateid: ${guid(2)}`,
    'adx_webfileid: ID', 'annotationid: x', `filename: ${name}`, 'isdocument: true', 'mimetype: text/javascript', 'objectid: ID',
    'objecttypecode: adx_webfile', '',
  ].join('\n'));

  // The second time only the content is written, so that the record stays the same one.
  writeFileSync(join(folder, name), 'old');
  assert.equal(run().status, 0);
  assert.equal(record(), text);
  assert.equal(readFileSync(join(folder, name), 'utf8'), content);
});

test('a site without a usable web file, an unknown name and a changed file write nothing', t => {
  const { web, folder, run } = site(t);
  assert.match(run().stderr, /--like/);
  writeFileSync(join(folder, 'app.css.webfile.yml'), `{\n  "adx_webfileid": "${guid(3)}",\n  "adx_name": "app.css"\n}\n`);
  assert.match(run('--like', 'app.css').stderr, /partialurl/);
  assert.match(run('--like', 'none.css').stderr, /--like/);
  assert.match(run('server').stderr, /Unknown file/);
  writeFileSync(join(folder, 'theme.css.webfile.yml'), `{\n  "adx_webfileid": "${guid(3)}",\n  "adx_name": "a",\n  "adx_partialurl": "a",
  "adx_parentpageid": "${guid(1)}",\n  "adx_publishingstateid": "${guid(2)}"\n}\n`);
  writeFileSync(join(web, name), content + '// changed');
  const { status, stderr } = run();
  assert.equal(status, 1);
  assert.match(stderr, /does not match/);
  assert.deepEqual(readdirSync(folder).sort(), ['app.css.webfile.yml', 'theme.css.webfile.yml']);
  writeFileSync(join(web, name), content);
  assert.equal(run().status, 0);
});

test('records accept quoted fields and long values without copying inherited or malformed keys', t => {
  const { folder, run, record } = site(t);
  const padding = ' '.repeat(40_000);
  writeFileSync(join(folder, 'theme.css.webfile.yml'), [
    'adx_name: a', 'adx_partialurl: a', `adx_webfileid: ${guid(1)}`,
    `  "adx_parentpageid": "${guid(2)}" ,   `, `adx_publishingstateid: '${guid(3)}'`,
    `adx_objecttypecode: "before:${padding}after"`, 'constructor: ignore', 'adx_toString: ignore',
    '"adx_parentpageid: missing end quote', 'adx_publishingstateid": missing start quote',
  ].join('\n'));
  assert.equal(run().status, 0);
  const text = record();
  assert.ok(text.includes(`adx_parentpageid: ${guid(2)}\n`));
  assert.ok(text.includes(`adx_publishingstateid: ${guid(3)}\n`));
  assert.ok(text.includes(`adx_objecttypecode: before:${padding}after\n`));
  assert.doesNotMatch(text, /constructor|toString|missing/);
});
