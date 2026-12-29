import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { tool, verifiedArchive } from './tools.mjs';

test('Windows uses native tools and accepts absolute paths from Git Bash with or without the exe suffix', () => {
  const env = { SystemRoot: 'C:\\Windows', PORTAQOR_GIT: 'D:/Git Bash/bin/git', PORTAQOR_DOTNET: 'C:/sdk/dotnet.exe' };
  assert.equal(tool('git', env, 'win32'), 'D:/Git Bash/bin/git.exe');
  assert.equal(tool('dotnet', env, 'win32'), 'C:/sdk/dotnet.exe');
  assert.equal(tool('tar', env, 'win32'), 'C:\\Windows\\System32\\tar.exe');
});

test('rejects a relative path or the wrong executable', () => {
  assert.throws(() => tool('git', { PORTAQOR_GIT: './git' }, 'linux'), /absolute/);
  assert.throws(() => tool('dotnet', { PORTAQOR_DOTNET: '/usr/bin/git' }, 'darwin'), /absolute/);
  assert.equal(tool('git', { PORTAQOR_GIT: '/opt/bin/git' }, 'linux'), '/opt/bin/git');
});

function archives(t) {
  const cache = mkdtempSync(join(tmpdir(), 'portaqor archives '));
  t.after(() => rmSync(cache, { force: true, recursive: true }));
  const digest = createHash('sha256').update('verified').digest('hex');
  const name = 'plugin.zip';
  return {
    shared: join(cache, name),
    load: download => verifiedArchive(mkdtempSync(join(cache, 'run-')), name, digest, download),
  };
}

test('both a download and an offline cache hit yield a private verified copy for extraction', t => {
  const { load, shared } = archives(t);
  const fresh = load(path => writeFileSync(path, 'verified'));
  const reused = load(assert.fail);
  writeFileSync(shared, 'changed');
  assert.equal(readFileSync(fresh, 'utf8'), 'verified');
  assert.equal(readFileSync(reused, 'utf8'), 'verified');
  assert.throws(() => load(assert.fail), /checksum/);
});

test('a concurrent cache fill cannot replace another download or the file about to be extracted', t => {
  const { load, shared } = archives(t);
  const local = load(path => {
    writeFileSync(shared, 'concurrent');
    writeFileSync(path, 'verified');
  });
  assert.equal(readFileSync(shared, 'utf8'), 'concurrent');
  assert.equal(readFileSync(local, 'utf8'), 'verified');
});

test('damaged and incomplete downloads never reach the cache', t => {
  const { load, shared } = archives(t);
  assert.throws(() => load(path => writeFileSync(path, 'broken')), /checksum/);
  assert.throws(() => load(() => { throw new Error('interrupted'); }), /interrupted/);
  assert.throws(() => readFileSync(shared), { code: 'ENOENT' });
});
