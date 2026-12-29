import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';

test('CDN files are the exact files for a portal, refuse local map links and detect drift in any bundle or hash', t => {
  const root = mkdtempSync(join(tmpdir(), 'portaqor-cdn-'));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  const client = join(root, 'src/client');
  const cdn = join(root, 'cdn');
  const script = join(client, 'scripts/cdn.mjs');
  mkdirSync(join(client, 'scripts'), { recursive: true });
  mkdirSync(join(client, 'dist/web'), { recursive: true });
  copyFileSync(new URL('../../scripts/cdn.mjs', import.meta.url), script);
  const run = (action: string) => spawnSync(process.execPath, [script, action], { cwd: root, encoding: 'utf8' });
  const version = '2.0.0-test';
  writeFileSync(join(client, 'package.json'), JSON.stringify({ version }));
  const variants = ['client', 'client.classic', 'core', 'core.classic', 'browser', 'browser.classic'];
  const bundle = (variant: string) =>
    join(client, 'dist/web', `portaqor-client-${version}${variant.replace(/^client/, '').replace(/^(browser|core)/, '.$1')}.js`);
  for (const variant of variants) writeFileSync(bundle(variant), `/*! License */\n"${variant}";\n`);
  writeFileSync(bundle('client'), '"client";\n//# sourceMappingURL=client.js.map\n');
  assert.equal(run('--write').status, 1);
  writeFileSync(bundle('client'), '/*! License */\n"client";\n');
  assert.equal(run('--write').status, 0);
  assert.equal(run('--check').status, 0);
  const manifest = JSON.parse(readFileSync(join(cdn, 'integrity.json'), 'utf8'));
  assert.equal(manifest.version, version);
  for (const variant of variants) {
    const name = variant + '.js';
    const source = readFileSync(join(cdn, name), 'utf8');
    assert.equal(source, `/*! License */\n"${variant}";\n`);
    assert.equal(manifest.files[name], 'sha384-' + createHash('sha384').update(source).digest('base64'));
    writeFileSync(join(cdn, name), source + '// changed');
    assert.equal(run('--check').status, 1);
    writeFileSync(join(cdn, name), source);
  }
  writeFileSync(join(cdn, 'integrity.json'), '{}');
  assert.equal(run('--check').status, 1);
});
