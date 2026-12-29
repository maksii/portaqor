import assert from 'node:assert/strict';
import test from 'node:test';
import { tool } from './tools.mjs';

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
