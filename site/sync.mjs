// Write the Portaqor and Paqvilo versions into the files that carry them.
import { readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { apply, marked, projectOf } from './lib/status.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const project = projectOf(root);
const changed = [];
for (const file of marked) {
  const text = readFileSync(path.join(root, file), 'utf8').replaceAll('\r\n', '\n');
  const next = apply(file, text, project);
  if (next === text) continue;
  writeFileSync(path.join(root, file), next);
  changed.push(file);
}
console.log(`Version ${project.version}; changed: ${changed.join(', ') || 'nothing'}`);
