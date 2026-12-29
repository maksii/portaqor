// The bridge protocol in the pinned jar assigns 1 to main files and 2 to tests.
// Test projects are tests throughout. A helper beside a JS test can still be a source file.
export function fileType(path) {
  return path.startsWith('tests/') || /\.(?:test|spec)\.[^.]+$/.test(path) ? 2 : 1;
}

export function profileRules(metadata) {
  const rules = [];
  for (const { sqKey, scope, compatibleLanguages, defaultQualityProfiles } of metadata) {
    for (const language of compatibleLanguages) {
      const profiles = defaultQualityProfiles[language] ?? defaultQualityProfiles;
      if (profiles.includes('Sonar way') || profiles.includes('Sonar agentic AI')) {
        rules.push({
          key: sqKey, language: language === 'ts' ? 2 : 1, analysisModes: [1],
          fileTypeTargets: [scope === 'Tests' ? 2 : 1],
        });
      }
    }
  }
  return rules;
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
