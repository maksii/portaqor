import { resolve } from 'node:path';

const excluded = new Set(['node_modules', 'bin', 'obj', 'dist', '.portaqor', 'artifacts', '.sonarqube', '.git']);

export function included(path) {
  return !path.split('/').some(part => excluded.has(part));
}

export function projectContext(configs) {
  // Prune entire directories before discovery, including ignored nested checkouts.
  const exclusions = [...excluded].flatMap(dir => ['**/' + dir, '**/' + dir + '/**']);
  const tsConfigPaths = configs.filter(included).map(file => resolve(file));
  return { tsConfigPaths, exclusions, jsTsExclusions: { values: exclusions }, skipNodeModuleLookupOutsideBaseDir: true };
}

// The bridge protocol in the pinned jar assigns 1 to main files and 2 to tests.
// Test projects are tests throughout. A helper beside a JS test can still be a source file.
export function fileType(path) {
  return path.startsWith('tests/') || /\.(?:test|spec)\.[^.]+$/.test(path) ? 2 : 1;
}

const targets = { Main: [1], Tests: [2], All: [1, 2] };
const published = new Set(['Sonar way', 'Sonar way extended', 'Sonar agentic AI']);

export function profileRules(metadata) {
  const rules = [];
  for (const { sqKey, scope, compatibleLanguages, defaultQualityProfiles } of metadata) {
    if (!Object.hasOwn(targets, scope)) throw new Error('Unknown rule scope ' + scope);
    for (const language of compatibleLanguages) {
      const profiles = defaultQualityProfiles[language] ?? defaultQualityProfiles;
      if (profiles.some(name => published.has(name))) {
        rules.push({
          key: sqKey, language: language === 'ts' ? 2 : 1, analysisModes: [1],
          fileTypeTargets: targets[scope],
        });
      }
    }
  }
  return rules;
}

// The bridge counts both endpoints, starting at line one. A call may span a whole test.
export function reportedSource(lines, { line, endLine }) {
  return lines.slice(line - 1, endLine ?? line).join('\n').trim();
}

// Cloud findings may point to a declaration well before the edited lines. Compare
// diagnostics including their messages and source, allowing line numbers to move.
export function addedIssues(before, after) {
  const existing = new Map();
  const key = issue => JSON.stringify([issue.path, issue.ruleId, issue.message, issue.source]);
  for (const issue of before) {
    const id = key(issue);
    existing.set(id, (existing.get(id) ?? 0) + 1);
  }
  return after.filter(issue => {
    const id = key(issue);
    const count = existing.get(id);
    if (!count) return true;
    existing.set(id, count - 1);
    return false;
  });
}
