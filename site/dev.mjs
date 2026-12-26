// The website on this computer, made anew when a Markdown file changes.
import { watch } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { createServer } from 'vitepress';
import { prepareSite } from './build.mjs';

const site = path.dirname(fileURLToPath(import.meta.url));
const make = () => {
  for (const problem of prepareSite()) console.error(`PROBLEM ${problem}`);
};
make();
let pending;
watch(path.resolve(site, '..'), { recursive: true }, (_, file) => {
  if (!file?.endsWith('.md') || /(^|[\\/])(node_modules|artifacts|bin|obj|\.portaqor|\.pages)([\\/]|$)/.test(file)) return;
  clearTimeout(pending);
  pending = setTimeout(make, 300);
});
const server = await createServer(site);
await server.listen();
server.printUrls();
