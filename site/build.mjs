// Builds the website from the Markdown of the repository and fails on anything that a reader would find broken.
//   node build.mjs [--release]
// --release also fails when the change log has no heading for the version.
import { copyFileSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { build } from 'vitepress';
import { landing } from './lib/landing.mjs';
import { checkOutput } from './lib/output.mjs';
import { prepare, repositoryFiles } from './lib/prepare.mjs';
import { apply, marked, projectOf } from './lib/status.mjs';
import { pages, pageUrl, repository, website } from './pages.mjs';

const site = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(site, '..');

export function prepareSite({ release = false } = {}) {
  const problems = [];
  const files = repositoryFiles(root);
  const project = projectOf(root);
  if (release && !project.released) problems.push(`CHANGELOG.md has no heading "## [${project.version}]"`);
  for (const file of marked) {
    const text = readFileSync(path.join(root, file), 'utf8').replaceAll('\r\n', '\n');
    if (apply(file, text, project) !== text) problems.push(`${file}: it does not carry what the repository decides. Run "npm run sync" in site/`);
  }
  const render = (file, text) => file === 'docs/README.md' ? landing(text, project) : text;
  problems.push(...prepare({ root, out: path.join(site, '.pages'), pages, repository, files, render }));
  // The mark is the icon of the pages and of the browser's tab.
  mkdirSync(path.join(site, '.pages/public'), { recursive: true });
  copyFileSync(path.join(root, 'docs/images/mark.svg'), path.join(site, '.pages/public/mark.svg'));
  copyFileSync(path.join(site, 'social.png'), path.join(site, '.pages/public/social.png'));
  // VitePress 1.6 returns before its sitemap stream closes. Write it alongside the other public files so validation sees the complete list.
  const urls = pages.map(({ route }) => `  <url><loc>${pageUrl(route).replaceAll('&', '&amp;')}</loc></url>`);
  writeFileSync(path.join(site, '.pages/public/sitemap.xml'),
    `<?xml version="1.0" encoding="UTF-8"?>\n<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">\n${urls.join('\n')}\n</urlset>\n`);
  return problems;
}

const fail = problems => {
  if (!problems.length) return;
  for (const problem of problems) console.error(`PROBLEM ${problem}`);
  console.error(`site: failed with ${problems.length} problems`);
  process.exit(1);
};

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const args = process.argv.slice(2);
  if (args.some(arg => arg !== '--release')) fail([`unknown arguments: ${args.join(' ')}`]);
  fail(prepareSite({ release: args.includes('--release') }));
  const dist = path.resolve(root, 'artifacts', 'site');
  process.env.SITE_OUT = dist;
  await build(site);
  fail(checkOutput({ dist, website, report: console.log, routes: pages.map(page => page.route) }));
  console.log(`site: passed, ${pages.length} pages in ${path.relative(root, dist)}`);
}
