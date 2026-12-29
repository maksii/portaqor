import assert from 'node:assert/strict';
import test from 'node:test';
import { resolve } from 'node:path';
import { addedIssues, fileType, profileRules, projectContext, reportedSource } from './changes.mjs';

test('a promise reported on a whole test changes when only the test body changes', () => {
  const source = ["test('stream', async () => {", '  await open();', '});'];
  const diagnostic = (lines, line) => ({
    path: 'example.mjs', ruleId: 'S9383', message: 'Unhandled promise', line,
    source: reportedSource(lines, { line, endLine: line + 2 }),
  });
  const before = diagnostic(source, 1);
  const moved = diagnostic(['', ...source], 2);
  const changed = diagnostic([source[0], '  await reconnect();', source[2]], 1);
  assert.deepEqual(addedIssues([before], [moved]), []);
  assert.deepEqual(addedIssues([before], [changed]), [changed]);
  assert.equal(reportedSource(source, { line: 2 }), 'await open();');
});

test('a change inside an existing function can raise its complexity at the same declaration', () => {
  const before = { path: 'site/page.mjs', line: 12, source: 'function check() {', ruleId: 'S3776', message: 'Complexity 18' };
  const raised = { ...before, message: 'Complexity 22' };
  const moved = { ...before, line: 14 };
  assert.deepEqual(addedIssues([before], [moved, raised]), [raised]);
  assert.deepEqual(addedIssues([before], [moved, before]), [before]);
  const elsewhere = { ...before, path: 'site/other.mjs' };
  assert.deepEqual(addedIssues([before], [elsewhere]), [elsewhere]);
});

test('both published profiles apply, respecting per-language defaults and rule scope', () => {
  const rules = profileRules([
    { sqKey: 'one', scope: 'Tests', compatibleLanguages: ['ts', 'js'], defaultQualityProfiles: { ts: ['Sonar way'], js: [] } },
    { sqKey: 'two', scope: 'Main', compatibleLanguages: ['js'], defaultQualityProfiles: ['Sonar agentic AI'] },
    { sqKey: 'both', scope: 'All', compatibleLanguages: ['ts'], defaultQualityProfiles: ['Sonar way extended'] },
  ]);
  assert.deepEqual(rules.map(rule => [rule.key, rule.language, rule.fileTypeTargets]), [['one', 2, [2]], ['two', 1, [1]], ['both', 2, [1, 2]]]);
});

test('test projects and test files use test rules, ordinary helpers retain source checks', () => {
  assert.equal(fileType('tests/Product.Tests/browser.ts'), 2);
  assert.equal(fileType('eng/check.test.mjs'), 2);
  assert.equal(fileType('site/page.spec.js'), 2);
  assert.equal(fileType('src/client/tests/unit/helper.ts'), 1);
  assert.equal(fileType('samples/example.ts'), 1);
});

test('config discovery stays in tracked projects and prunes ignored directories themselves', () => {
  const { tsConfigPaths, jsTsExclusions } = projectContext([
    'src/client/tsconfig.json', '.portaqor/example/tsconfig.json', 'tests/artifacts/tsconfig.json',
  ]);
  assert.deepEqual(tsConfigPaths, [resolve('src/client/tsconfig.json')]);
  assert.ok(jsTsExclusions.values.includes('**/.portaqor'));
  assert.ok(jsTsExclusions.values.includes('**/.portaqor/**'));
});
