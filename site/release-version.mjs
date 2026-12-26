// The version that a release builds, on the standard output. It fails when the tag, the files that carry the version and the change log do not
// agree (eng/README.md). It needs no installed package.  node site/release-version.mjs [tag]
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { projectOf, releaseProblems } from './lib/status.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const problems = releaseProblems(root, process.argv[2] || undefined);
for (const problem of problems) console.error(`PROBLEM ${problem}`);
if (problems.length) process.exit(1);
console.log(projectOf(root).version);
