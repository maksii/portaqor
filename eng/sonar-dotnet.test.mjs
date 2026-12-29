import assert from 'node:assert/strict';
import { test } from 'node:test';
import { pathToFileURL } from 'node:url';
import { changes, inspect } from './sonar-dotnet.mjs';

const diff = changes([
  '+++ b/src/Portaqor.Testing/Example.cs',
  '@@ -4,0 +5,2 @@',
  '@@ -12 +14 @@',
  '@@ -20,4 +22,0 @@',
  '+++ b/tests/Example.cs',
  '@@ -0,0 +1,2 @@',
].join('\n'));

function location(file, startLine, endLine = startLine) {
  return { physicalLocation: { artifactLocation: { uri: pathToFileURL(file).href }, region: { startLine, endLine } } };
}

const product = 'src/Portaqor.Testing/Example.cs';
const fixture = 'tests/Example.cs';
const rule = (id, category, ...tags) => ({ id, properties: { category, tags } });
const rules = [
  rule('S3776', 'Critical Code Smell', 'SonarWay', 'MainSourceScope', 'TestSourceScope'),
  rule('S2701', 'Critical Code Smell', 'SonarWay', 'TestSourceScope'),
  rule('S6444', 'Minor Vulnerability', 'SonarWay', 'MainSourceScope'),
  rule('S3358', 'Major Code Smell', 'SonarWay', 'MainSourceScope'),
  rule('IDE0028', 'Style'),
];
const issue = (ruleIndex, ...locations) => ({
  ruleId: rules[ruleIndex].id, ruleIndex, locations, message: { text: 'Example' }, level: 'warning',
});
function report(...results) {
  const active = { descriptor: { id: 'S3776' }, configuration: { level: 'warning' } };
  return { tool: { driver: { rules } }, invocations: [{ ruleConfigurationOverrides: [active] }], results };
}

test('match changed ranges in product and test sources, including multiline reports and compiler notes', () => {
  const result = inspect(report(
    issue(0, location(product, 4, 5)),
    issue(0, location(product, 7)),
    issue(0, location(product, 22)),
    issue(1, location(fixture, 2)),
    issue(2, location(product, 6)),
    issue(2, location(fixture, 1)),
    issue(3, location(product, 5)),
    { ...issue(4, location(product, 14)), level: 'note' },
    { ...issue(4, location(product, 14)), suppressions: [{ kind: 'inSource' }] },
  ), diff);
  assert.deepEqual(result.filter(r => r.blocking).map(r => r.id), ['S3776', 'S2701', 'S6444', 'IDE0028']);
  assert.ok(result.some(r => !r.blocking && r.id === 'S3358'));
});

test('reject missing configuration, analyzer failures and missing source locations on compiler errors', () => {
  assert.throws(() => inspect({ ...report(), invocations: [] }, diff), /S3776/);
  assert.throws(() => inspect({ ...report(), tool: { driver: { rules: [] } } }, diff), /S3776/);
  assert.throws(() => inspect(report({ ruleId: 'AD0001', level: 'warning' }), diff), /AD0001/);
  assert.throws(() => inspect(report({ ruleId: 'CS8032', level: 'error' }), diff), /CS8032/);
});

test('flag complexity on an unchanged declaration when a related branch changed', () => {
  const method = issue(0, location(product, 2));
  method.relatedLocations = [location(product, 3), location(product, 14)];
  assert.deepEqual(inspect(report(method), diff), [
    { file: product, line: 2, id: 'S3776', blocking: true, text: 'Example' },
  ]);
});
