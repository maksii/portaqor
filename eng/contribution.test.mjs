import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { copyFileSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { resolve, join } from 'node:path';
import { test } from 'node:test';

const checker = resolve('eng/contribution.mjs');

test('the same subjects work for commits and squash titles', () => {
  for (const title of ['fix: close the stream', 'feat(client)!: rename send', 'chore(npm): bump the test runner']) {
    const result = spawnSync(process.execPath, [checker, 'title'], { env: { ...process.env, PR_TITLE: title } });
    assert.equal(result.status, 0, String(result.stderr));
  }
  for (const title of ['', 'Bump a dependency', 'fix(): bad scope', 'ci:  ', 'fix: text\nmore', 'feat(scope) : gap']) {
    assert.equal(spawnSync(process.execPath, [checker, 'title'], { env: { ...process.env, PR_TITLE: title } }).status, 1);
  }
});

test('Git runs the tracked hooks on the staged content and the proposed message', t => {
  const cwd = mkdtempSync(join(tmpdir(), 'portaqor hooks '));
  t.after(() => rmSync(cwd, { recursive: true, force: true }));
  // This test also runs inside a hook. Do not inherit its index or repository.
  const env = Object.fromEntries(Object.entries(process.env).filter(([key]) => !key.startsWith('GIT_')));
  delete env.NODE_TEST_CONTEXT;
  const git = (...args) => spawnSync('git', args, { cwd, env, encoding: 'utf8' });
  const ok = (...args) => {
    const result = git(...args);
    assert.equal(result.status, 0, result.stderr);
  };
  ok('init', '-q');
  ok('config', 'user.name', 'Test');
  ok('config', 'user.email', 'test@example.invalid');
  ok('config', 'commit.gpgSign', 'false');
  ok('config', 'core.hooksPath', resolve('.githooks'));
  const file = join(cwd, 'a file.mjs');
  writeFileSync(file, 'const invalid = ;\n');
  ok('add', '.');
  writeFileSync(file, 'export const value = 1;\n');
  assert.match(git('commit', '-m', 'test: check the index').stderr, /SyntaxError/);
  writeFileSync(join(cwd, 'example.ts'), 'export const number: number = 1;\n');
  ok('add', '.');
  assert.match(git('commit', '-m', 'missing type').stderr, /Conventional/);
  assert.match(git('commit', '-m', 'fix: something\nno gap').stderr, /blank line/);
  ok('commit', '-m', 'fix(api)!: test body', '-m', 'BREAKING CHANGE: test only');
  const tip = git('rev-parse', 'HEAD').stdout.trim();
  writeFileSync(file, 'export const value = 2;\n');
  writeFileSync(join(cwd, 'push-input'), `HEAD ${tip} refs/heads/fixture ${tip}\n`);
  assert.match(git('hook', 'run', '--to-stdin=push-input', 'pre-push', '--', 'origin').stderr, /tracked changes/);
  // The packaging tests run git init in other directories. They must never inherit the caller's Git directory.
  ok('restore', 'a file.mjs');
  mkdirSync(join(cwd, 'eng'));
  writeFileSync(join(cwd, 'eng/contribution.test.mjs'), `
    import assert from 'node:assert/strict';
    assert.equal(process.env.GIT_DIR, undefined);
    assert.equal(process.env.GIT_INDEX_FILE, undefined);
    throw new Error('isolated Git environment'); // Stop the hook before the build.
  `);
  const result = spawnSync('git', ['hook', 'run', '--to-stdin=push-input', 'pre-push', '--', 'origin'], {
    cwd, env: { ...env, GIT_DIR: '.git', GIT_INDEX_FILE: '.git/index' }, encoding: 'utf8',
  });
  assert.equal(result.status, 1);
  assert.match(result.stdout + result.stderr, /Error: isolated Git environment/);
  // Model an integration failure after the hook tests pass. No branch or tag should be sent.
  writeFileSync(join(cwd, 'eng/contribution.test.mjs'), '');
  writeFileSync(join(cwd, 'eng/verify-push.sh'), 'echo "validation $*" >&2\nexit 23\n');
  writeFileSync(join(cwd, 'push-input'), `HEAD ${tip} refs/heads/fixture ${tip}\nHEAD ${tip} refs/tags/test ${tip}\n`);
  const blocked = git('hook', 'run', '--to-stdin=push-input', 'pre-push', '--', 'origin');
  assert.notEqual(blocked.status, 0);
  assert.match(blocked.stderr, /validation --hook origin/);
  writeFileSync(join(cwd, 'eng/verify-push.sh'), 'echo "checking $*" >&2\n');
  const verified = git('hook', 'run', '--to-stdin=push-input', 'pre-push', '--', 'origin');
  assert.equal(verified.status, 0, verified.stderr);
  assert.equal(verified.stderr.match(/checking --hook origin/g)?.length, 1);
  writeFileSync(join(cwd, 'push-input'), `(delete) ${'0'.repeat(40)} refs/heads/fixture ${tip}\n`);
  const deletion = git('hook', 'run', '--to-stdin=push-input', 'pre-push', '--', 'origin');
  assert.equal(deletion.status, 0);
  assert.doesNotMatch(deletion.stderr, /checking/);
  writeFileSync(join(cwd, '.env.local'), 'TEST=example\n');
  ok('add', '-f', '.env.local');
  assert.match(git('commit', '-m', 'test: reject private files').stderr, /private file/);
});

test('the index checker requires an absolute Git executable', () => {
  for (const command of [undefined, 'git', './git', resolve('unrelated')]) {
    const args = [checker, 'staged'];
    if (command) args.push(command);
    const result = spawnSync(process.execPath, args, { encoding: 'utf8' });
    assert.equal(result.status, 1);
    assert.match(result.stderr, /absolute path to Git/);
  }
});

test('push validation runs the complete matrix and consumes only a matching success', t => {
  const cwd = mkdtempSync(join(tmpdir(), 'portaqor verify '));
  t.after(() => rmSync(cwd, { recursive: true, force: true }));
  const env = Object.fromEntries(Object.entries(process.env).filter(([key]) => !key.startsWith('GIT_')));
  delete env.NODE_TEST_CONTEXT;
  const run = (command, ...args) => spawnSync(command, args, { cwd, env, encoding: 'utf8' });
  const git = (...args) => {
    const result = run('git', ...args);
    assert.equal(result.status, 0, result.stderr);
    return result.stdout.trim();
  };
  git('init', '-q', '-b', 'main');
  git('config', 'user.name', 'Test');
  git('config', 'user.email', 'test@example.invalid');
  git('config', 'commit.gpgSign', 'false');
  mkdirSync(join(cwd, 'eng/sonar-js'), { recursive: true });
  mkdirSync(join(cwd, 'src/client'), { recursive: true });
  writeFileSync(join(cwd, 'src/client/package.json'), JSON.stringify({ scripts: { 'test:safari': 'node safari.mjs' } }));
  writeFileSync(join(cwd, 'src/client/safari.mjs'), 'console.log("native Safari"); process.exitCode = Number(process.env.SAFARI_EXIT_STATUS ?? 0);\n');
  writeFileSync(join(cwd, 'src/client/package-lock.json'), '{"lockfileVersion":3,"packages":{"":{}}}');
  writeFileSync(join(cwd, 'eng/sonar-dotnet.test.mjs'), '');
  writeFileSync(join(cwd, 'eng/sonar-js/changes.test.mjs'), '');
  writeFileSync(join(cwd, 'eng/sonar-js/tools.test.mjs'), '');
  copyFileSync('eng/verify-push.sh', join(cwd, 'eng/verify-push.sh'));
  writeFileSync(join(cwd, 'eng/lint-workflows.sh'), 'echo lint\n');
  for (const language of ['js', 'dotnet']) {
    writeFileSync(join(cwd, 'eng/sonar-' + language + '.mjs'), `console.log('${language}', process.argv[2]);\n`);
  }
  writeFileSync(join(cwd, 'eng/check.sh'), 'echo "checks $*"\nexit "${EXIT_STATUS:-0}"\n');
  git('add', '.');
  git('commit', '-qm', 'test: first');
  const base = git('rev-parse', 'HEAD');
  const verify = (...args) => run('bash', 'eng/verify-push.sh', ...args);
  const push = () => verify('--hook', 'origin');
  const full = `js ${base}\ndotnet ${base}\nchecks --release\n` + (process.platform === 'darwin' ? 'native Safari\n' : '');
  const first = verify();
  assert.equal(first.status, 0, first.stderr);
  assert.ok(first.stdout.startsWith('lint\n'));
  assert.ok(first.stdout.includes(full));
  assert.match(push().stdout, /Using the completed local checks/);
  env.EXIT_STATUS = '19';
  assert.equal(push().status, 19);
  assert.equal(verify().status, 19);
  assert.equal(push().status, 19);
  delete env.EXIT_STATUS;
  if (process.platform === 'darwin') {
    env.SAFARI_EXIT_STATUS = '18';
    assert.equal(verify().status, 18);
    assert.equal(push().status, 18);
    delete env.SAFARI_EXIT_STATUS;
  }
  assert.equal(verify().status, 0);
  git('switch', '-qc', 'feature');
  git('commit', '--allow-empty', '-qm', 'test: another revision');
  const changed = push();
  assert.equal(changed.status, 0, changed.stderr);
  assert.ok(changed.stdout.endsWith(full));
});
