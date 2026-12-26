// The version that a release builds, on the standard output. It fails when the tag, the files that carry the version and the change log do not
// agree (eng/README.md). It needs no installed package.  node site/release-version.mjs [tag [notes-file]]
import { writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { projectOf, releaseNotes, releaseProblems } from './lib/status.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const problems = releaseProblems(root, process.argv[2] || undefined);
for (const problem of problems) console.error(`PROBLEM ${problem}`);
if (problems.length) process.exit(1);
const project = projectOf(root);
if (process.argv[2] && process.argv[3]) {
  const repository = `${process.env.GITHUB_SERVER_URL || 'https://github.com'}/${process.env.GITHUB_REPOSITORY || 'maksii/portaqor'}`;
  writeFileSync(process.argv[3], releaseNotes(project, repository));
}
console.log(project.version);
