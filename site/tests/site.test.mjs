// Each way the site step is meant to fail, tried once with a small repository of its own.
import assert from 'node:assert/strict';
import { randomBytes } from 'node:crypto';
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { after, test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { landing } from '../lib/landing.mjs';
import { slug } from '../lib/markdown.mjs';
import { checkOutput } from '../lib/output.mjs';
import { prepare } from '../lib/prepare.mjs';
import { apply, marked, projectOf, releaseNotes, releaseProblems } from '../lib/status.mjs';
import { pages, pageUrl, website } from '../pages.mjs';
import { readClient } from '../../samples/environment/mirage/sources.mjs';

const folders = [];
after(() => folders.forEach(folder => rmSync(folder, { recursive: true, force: true })));

function folder(files) {
  const root = mkdtempSync(path.join(tmpdir(), 'portaqor-site-'));
  folders.push(root);
  for (const [file, text] of Object.entries(files)) {
    mkdirSync(path.dirname(path.join(root, file)), { recursive: true });
    writeFileSync(path.join(root, file), text);
  }
  return root;
}

const page = (route, source, part = {}) => ({ route, source, menu: route, title: route, description: `About ${route}`, ...part });
const repository = 'https://github.com/example/project';

function run(files, pages = [page('index', 'docs/a.md'), page('b', 'docs/b.md')]) {
  const all = { 'docs/a.md': '# A\n', 'docs/b.md': '# B\n\n## Part one\n', ...files };
  const root = folder(all);
  const out = path.join(root, '.pages');
  const problems = prepare({ root, out, pages, repository, files: new Set(Object.keys(all)) });
  return { problems, read: file => readFileSync(path.join(out, file), 'utf8') };
}

test('a link that works on GitHub works on the site, and a file that is no page leads to GitHub', () => {
  const { problems, read } = run({
    'docs/a.md': '# A\n\n[one](b.md#part-one) [`code`](../src/x.cs) [doc](../notes/paper.md) [web](https://example.com)\n\n```\n[no](nothing.md)\n```\n',
    'notes/paper.md': '# Paper\n',
    'src/x.cs': '',
  });
  assert.deepEqual(problems, []);
  const text = read('index.md');
  assert.match(text, /\[one\]\(\/b\.md#part-one\)/);
  assert.match(text, /\[`code`\]\(https:\/\/github\.com\/example\/project\/blob\/main\/src\/x\.cs\)/);
  assert.match(text, /\/blob\/main\/notes\/paper\.md/);
  assert.match(text, /\[no\]\(nothing\.md\)/);
  assert.match(read('b.md'), /## Part one \{#part-one\}/);
});

test('a dead link fails: a file, a heading, and a file on GitHub', () => {
  for (const [link, why] of [
    ['nothing.md', /leads to no file/],
    ['b.md#no-such-part', /leads to no heading/],
    ['#no-such-part', /leads to no heading/],
    [`${repository}/blob/main/docs/nothing.md`, /does not have/],
    [`${repository}/blob/main/docs/b.md#no-such-part`, /does not have/],
  ]) {
    const { problems } = run({ 'docs/a.md': `# A\n\n[x](${link})\n` });
    assert.equal(problems.length, 1, link);
    assert.match(problems[0], why);
  }
});

test('a picture from another server fails', () => {
  assert.match(run({ 'docs/a.md': '# A\n\n![badge](https://img.example.com/x.svg)\n' }).problems[0], /picture from another server/);
});

test('a guide embeds the preview and links to a local full-size screenshot', () => {
  const { problems, read } = run({
    'docs/b.md': '# B\n\n![Dashboard](images/preview.webp)\n\n[Desktop](images/desktop.webp)\n',
    'docs/images/preview.webp': 'small',
    'docs/images/desktop.webp': 'large',
    'docs/images/unused.webp': 'unused',
  }, [page('index', 'docs/a.md'), page('guides/b', 'docs/b.md')]);
  assert.deepEqual(problems, []);
  const text = read('guides/b.md');
  assert.ok(text.includes('![Dashboard](../_images/docs/images/preview.webp)'));
  assert.ok(text.includes('[Desktop](/images/desktop.webp)'));
  assert.equal(read('_images/docs/images/preview.webp'), 'small');
  assert.equal(read('public/images/desktop.webp'), 'large');
  assert.throws(() => read('public/images/unused.webp'), { code: 'ENOENT' });
});

test('a document without a place in the menu fails', () => {
  assert.match(run({ 'docs/new.md': '# New\n' }).problems[0], /docs\/new\.md: the document has no page/);
});

test('a page without a title or description fails', () => {
  const problems = run({}, [page('index', 'docs/a.md', { title: ' ' }), page('b', 'docs/b.md', { description: undefined })]).problems;
  assert.deepEqual(problems, ['index: the page has no title', 'b: the page has no description']);
});

test('a file is divided at its headings, and a link finds the page that holds the heading', () => {
  const { problems, read } = run({
    'docs/a.md': '# A\n\n[x](b.md#later)\n',
    'docs/b.md': '# B\n\n## First\n\n[up](#later)\n\n## Second\n\n### Later\n',
  }, [page('index', 'docs/a.md'), page('one', 'docs/b.md', { to: 'Second' }), page('two', 'docs/b.md', { from: 'Second' })]);
  assert.deepEqual(problems, []);
  assert.match(read('index.md'), /\(\/two\.md#later\)/);
  assert.match(read('one.md'), /\(\/two\.md#later\)/);
  assert.match(read('two.md'), /^# Second \{#second\}$/m);
});

test('anchors are those of GitHub', () => {
  assert.equal(slug('6. Settings'), '6-settings');
  assert.equal(slug('`dataverse` in [Entra](x.md), what?'), 'dataverse-in-entra-what');
});

const built = (body, head = '') => `<html><head><title>T | Portaqor</title><meta name="description" content="About">${head}</head><body>${body}</body></html>`;

test('a comment never conceals a following resource or joins two fragments into a new tag', () => {
  const check = body => checkOutput({ dist: folder({ 'index.html': built(body) }), base: '/base/', routes: ['index'] });
  const image = '<img src="https://example.com/image.png">';
  assert.deepEqual(check(`<!-- ${image} -->`), []);
  assert.deepEqual(check('<im<!-- note -->g src="https://example.com/image.png">'), []);
  assert.match(check(`<!-- note --!>${image}<!-- end -->`).join(), /from elsewhere/);
});

test('resource checks use the parsed elements and attributes a browser sees', () => {
  const check = body => checkOutput({ dist: folder({ 'index.html': built(body) }), base: '/base/', routes: ['index'] });
  assert.match(check('<img SRC = https://example.com/image.png>').join(), /from elsewhere/);
  assert.match(check('<img src="https&#58;//example.com/image.png">').join(), /from elsewhere/);
  assert.deepEqual(check('<script>const text = \'<img src="elsewhere.png">\';</script>'), []);
  assert.deepEqual(check("<a href='#details'>Go</a><p id='details'>Details</p>"), []);
  assert.match(check('<!-- <p id="missing"> --> <a href="#missing">Page</a>').join(), /no heading/);
});

test('the built site: everything in it exists, and nothing is loaded from elsewhere', () => {
  const good = folder({ 'index.html': built('<h2 id="x">x</h2><a href="/base/#x">x</a><a href="https://example.com">out</a><img src="data:image/png;base64,">') });
  assert.deepEqual(checkOutput({ dist: good, base: '/base/', routes: ['index'] }), []);
  for (const [body, why] of [
    ['<script src="https://cdn.example.com/x.js"></script>', /from elsewhere/],
    ['<link rel="stylesheet" href="//fonts.example.com/a.css">', /from elsewhere/],
    ['<img src="https://example.com/x.png">', /from elsewhere/],
    ['<style>@import "https://example.com/a.css";</style>', /from elsewhere/],
    ['<style>a{background:url(https://example.com/a.png)}</style>', /from elsewhere/],
    ['<a href="/base/missing.html">x</a>', /leads to no file/],
    ['<a href="#missing">x</a>', /leads to no heading/],
    ['<a href="/other/x.html">x</a>', /outside \/base\//],
  ]) {
    const problems = checkOutput({ dist: folder({ 'index.html': built(body) }), base: '/base/', routes: ['index'] });
    assert.equal(problems.length, 1, body);
    assert.match(problems[0], why);
  }
});

test('the built site: a page outside the menu, without a title or without a description fails', () => {
  const dist = folder({ 'index.html': built(''), 'extra.html': '<html><head><title>Portaqor</title></head></html>' });
  const problems = checkOutput({ dist, base: '/base/', routes: ['index', 'gone'] });
  assert.deepEqual(problems, ['gone.html: the page of the menu was not built', 'extra.html: the page has no place in the menu',
    'extra.html: the page has no title', 'extra.html: the page has no description']);
});

test('published URLs use the project path, directory indexes and the actual HTML filenames', () => {
  assert.equal(pageUrl('index'), 'https://maksii.github.io/portaqor/');
  assert.equal(pageUrl('guides/index'), 'https://maksii.github.io/portaqor/guides/');
  assert.equal(pageUrl('guides/implicit-grant'), 'https://maksii.github.io/portaqor/guides/implicit-grant.html');
  assert.equal(new Set(pages.map(page => pageUrl(page.route))).size, pages.length);
});

test('the public build catches broken search, social, accessibility and size regressions', () => {
  const title = '<main><h1>Title</h1></main>';
  const url = website.href;
  const html = built(title, [
    '<link rel="canonical" href="' + url + '">',
    '<meta property="og:url" content="' + url + '">',
    '<meta property="og:title" content="T"><meta property="og:description" content="About">',
    '<meta property="og:image" content="' + url + 'social.png"><meta property="og:image:alt" content="Card">',
    '<meta property="og:image:width" content="1200"><meta property="og:image:height" content="630">',
    '<meta name="twitter:card" content="summary_large_image">',
  ].join(''));
  const files = {
    'index.html': html, '404.html': built('', '<meta name="robots" content="noindex">'),
    'sitemap.xml': '<urlset><url><loc>' + url + '</loc></url></urlset>',
    'social.png': readFileSync(new URL('../social.png', import.meta.url)),
  };
  const check = changed => checkOutput({ dist: folder({ ...files, ...changed }), website, routes: ['index'] });
  assert.deepEqual(check({}), []);
  for (const [changed, why] of [
    [{ 'index.html': html.replace(url, 'https://example.com/') }, /canonical/],
    [{ 'index.html': html.replace('</head>', '<meta name="robots" content="noindex"></head>') }, /noindex/],
    [{ 'index.html': html.replace('T | Portaqor', 'Stale title | Portaqor') }, /og:title/],
    [{ 'index.html': html.replace('About', 'Other') }, /og:description/],
    [{ 'index.html': html.replace('social.png', 'absent.png') }, /og:image/],
    [{ 'social.png': 'broken' }, /social.png/],
    [{ '404.html': built('') }, /404.*noindex/],
    [{ 'sitemap.xml': files['sitemap.xml'].replace(url, url + '404.html') }, /sitemap/],
    [{ 'index.html': html.replace(title, '') }, /h1/],
    [{ 'index.html': html.replace('</h1>', '</h1><h3>Skipped</h3>') }, /heading level/],
    [{ 'index.html': html.replace(title, '<img src="social.png">') }, /alt/],
    [{ 'index.html': html.replace(title, title + '<script src="/portaqor/large.js"></script>'), 'large.js': randomBytes(200_000) }, /gzip/],
  ]) assert.match(check(changed).join(), why);
});

test('Paqvilo is installed with the same command everywhere', () => {
  const command = 'bash eng/install-paqvilo.sh';
  for (const file of ['.github/actions/setup/action.yml', 'docs/guides/paqvilo.md', 'docs/guides/tutorial.md', 'eng/README.md']) {
    const commands = source(file).split('\n').map(line => line.trim()).filter(line => line.includes('install-paqvilo.sh'));
    assert.deepEqual(commands, file === 'docs/guides/paqvilo.md' ? [command, '- run: ' + command] : [command], file);
  }
});

test('a source build keeps the numeric candidate number and one dev identifier', () => {
  const project = { version: '2.0.0-rc.1', released: true };
  const source = 'export VERSION=1.0.0-dev.g$(git -C x rev-parse --short HEAD)\ndotnet add package Portaqor --version $VERSION\n';
  for (const file of ['docs/guides/installation.md', 'docs/guides/tutorial.md', 'docs/guides/upgrade.md']) {
    assert.ok(marked.includes(file), file);
    const candidate = apply(file, source, project);
    assert.equal(candidate, source.replace('1.0.0-dev', '2.0.0-rc.1.dev'));
    assert.equal(apply(file, candidate, { version: '2.0.0-rc.1.dev' }), candidate);
    assert.equal(apply(file, candidate, { version: '2.0.0-dev' }), source.replace('1.0.0-dev', '2.0.0-dev'));
    assert.equal(apply(file, candidate, { version: '1.0.0', released: true }), source);
  }
  assert.equal(apply('README.md', 'Version <!--version-->1.0.0<!--/-->.', project), 'Version <!--version-->2.0.0-rc.1<!--/-->.');
});

/** Where a version is written again, because the tool that reads the file cannot take it from the one place. */
const copies = [
  'docs/guides/browser-integration.md',
  'src/client/package.json', 'src/client/package-lock.json', 'src/client/src/version.ts', 'src/client/README.md',
  'docs/guides/installation.md', 'deploy/dataverse-solution/Other/Solution.xml', 'deploy/power-automate/portaqor.swagger.json', 'README.md', 'docs/README.md',
];

test('the version is set in one place, and sync writes it into everything that carries it', () => {
  const root = fileURLToPath(new URL('../..', import.meta.url));
  const project = projectOf(root);
  assert.match(source('Directory.Build.props'), new RegExp(`<Version>${project.version}</Version>`));
  for (const file of ['src/Portaqor/Portaqor.csproj', 'src/Portaqor.Admin/Portaqor.Admin.csproj', 'src/Portaqor.Testing/Portaqor.Testing.csproj', 'src/Portaqor.Tool/Portaqor.Tool.csproj']) assert.doesNotMatch(source(file), /<Version>/);
  const next = { ...project, version: '9.8.7-rc.6', released: true };
  const written = Object.fromEntries(copies.map(file => [file, apply(file, source(file), next)]));
  for (const file of copies) {
    assert.ok(marked.includes(file), file);
    assert.equal(apply(file, source(file), project), source(file), `${file} does not carry ${project.version}`);
  }
  const json = file => JSON.parse(written[file]);
  assert.equal(json('src/client/package.json').version, next.version);
  assert.equal(json('src/client/package.json').exports['.'].default, './dist/portaqor-client-9.8.7-rc.6.js');
  assert.equal(json('src/client/package.json').exports['./browser'].default, './dist/portaqor-client-9.8.7-rc.6.browser.js');
  assert.equal(json('src/client/package.json').exports['./core'].default, './dist/portaqor-client-9.8.7-rc.6.core.js');
  assert.equal(json('src/client/package.json').jsdelivr, './dist/portaqor-client-9.8.7-rc.6.classic.js');
  assert.equal(json('src/client/package-lock.json').version, next.version);
  assert.equal(json('src/client/package-lock.json').packages[''].version, next.version);
  assert.match(written['src/client/src/version.ts'], /version = '9\.8\.7-rc\.6';/);
  // A solution of Dataverse has numbers only, so a pre-release and its release carry the same.
  assert.match(written['deploy/dataverse-solution/Other/Solution.xml'], /<Version>9\.8\.7\.0<\/Version>/);
  assert.equal(json('deploy/power-automate/portaqor.swagger.json').info.version, next.version);
  for (const file of ['README.md', 'docs/README.md']) assert.match(written[file], /<!--version-->9\.8\.7-rc\.6<!--\/-->/, file);
  for (const file of ['src/client/README.md', 'docs/guides/installation.md'])
    for (const name of written[file].match(/portaqor-client-\d[\w.-]*?(?=(\.(?:browser|core))?(\.classic)?\.(js|tgz))/g) ?? []) assert.equal(name, 'portaqor-client-9.8.7-rc.6', file);
});

test('switching from a development build to a release and back keeps the browser and core suffixes', () => {
  const scripts = version => ['browser', 'core'].map(name =>
    `portaqor-client-${version}.${name}.js portaqor-client-${version}.${name}.classic.js`).join(' ');
  const released = apply('src/client/README.md', scripts('2.0.0-rc.1.dev'), { version: '2.0.0' });
  assert.equal(released, scripts('2.0.0'));
  assert.equal(apply('src/client/README.md', released, { version: '2.0.1-dev' }), scripts('2.0.1-dev'));
});

test('between releases the install and upgrade guides use the last documented release and the tutorial uses the checkout', () => {
  const version = '2.0.0-rc.3.dev';
  const files = {
    'Directory.Build.props': `<Version>${version}</Version>`,
    'eng/paqvilo/package.json': source('eng/paqvilo/package.json'),
    'CHANGELOG.md': '## [Unreleased]\nNew work.\n\n## [2.0.0-rc.2] - 2026-01-15\nCandidate.\n\n## [1.0.0]\nFirst.\n',
  };
  const project = projectOf(folder(files));
  assert.equal(project.released, false);
  assert.equal(project.changes, undefined);
  const first = projectOf(folder({ ...files, 'CHANGELOG.md': '## [Unreleased]\nNew work.\n' }));
  const sync = file => {
    const text = apply(file, source(file), project);
    assert.equal(apply(file, text, project), text, file);
    return text;
  };
  for (const file of ['docs/guides/installation.md', 'docs/guides/upgrade.md']) {
    assert.ok(apply(file, source(file), first).includes('git -C portaqor checkout origin/main &&'), file);
    const guide = sync(file);
    assert.ok(guide.includes('git -C portaqor checkout v2.0.0-rc.2 &&'), file);
    assert.ok(guide.includes('version=2.0.0-rc.2.dev.g$(git'), file);
    assert.ok(!guide.includes(version), file);
  }
  const setup = sync('docs/guides/installation.md');
  assert.ok(setup.includes('version=2.0.0-rc.2\nmkdir -p release'));
  assert.ok(setup.includes('npm pack "portaqor@$version" --ignore-scripts --pack-destination release'));
  assert.ok(sync('docs/guides/browser-integration.md').includes('npm install portaqor@2.0.0-rc.2'));
  assert.ok(setup.includes('version=2.0.0-rc.2\ngh release download v$version'));
  assert.ok(setup.includes('tar -xzf release/portaqor-client-2.0.0-rc.2.tgz package/dist/web\n'));
  assert.ok(setup.includes('`package/dist/web/portaqor-client-2.0.0-rc.2.js`'));
  assert.ok(setup.includes("from '/portaqor-client-2.0.0-rc.2.js'"));
  const tutorial = sync('docs/guides/tutorial.md');
  assert.ok(tutorial.includes(`export VERSION=${version}.g$(git`));
  const home = landing(sync('docs/README.md'), project);
  assert.ok(home.includes(`[In development <!--version-->${version}<!--/-->](../CHANGELOG.md)`));
  const next = { ...project, released: true, version: '2.0.0-rc.4' };
  assert.ok(sync('src/client/README.md').includes(`portaqor-client-${version}.classic.js`));
  for (const file of ['src/client/README.md', 'src/client/package.json']) {
    const dev = sync(file);
    assert.ok(dev.includes(`portaqor-client-${version}.js`));
    const released = apply(file, dev, next);
    assert.ok(released.includes('portaqor-client-2.0.0-rc.4.js'));
    assert.ok(!released.includes(version));
  }
  assert.ok(apply('docs/guides/tutorial.md', tutorial, next).includes('export VERSION=2.0.0-rc.4.dev.g$(git'));
});

test('a tag releases only the version that everything carries and that the change log has a heading for', () => {
  const root = fileURLToPath(new URL('../..', import.meta.url));
  // A number that no release has, so that this works in a release too.
  const version = '9.8.7-rc.6';
  const files = Object.fromEntries([...marked, 'eng/paqvilo/package.json', 'Directory.Build.props', 'CHANGELOG.md'].map(file => [file, source(file)]));
  files['Directory.Build.props'] = files['Directory.Build.props'].replace(/<Version>[^<]+/, `<Version>${version}`);
  const project = { paqvilo: projectOf(root).paqvilo, version, released: true };
  const details = '### Details\nKeep `$(date)` as text.';
  files['CHANGELOG.md'] += `\n## [${version}]\n\nSee [upgrade](docs/upgrade.md#steps) or [help](https://example.org).\n\n${details}\n\n## [0.1.0]\nOlder entry.\n`;
  const all = Object.fromEntries(Object.entries(files).map(([file, text]) => [file, marked.includes(file) ? apply(file, text, project) : text]));
  assert.deepEqual(releaseProblems(folder(all), `v${version}`), []);
  const notes = releaseNotes(projectOf(folder(all)), repository);
  assert.ok(notes.startsWith(`See [upgrade](${repository}/blob/v${version}/docs/upgrade.md#steps) or [help](https://example.org).\n\n${details}\n`));
  assert.doesNotMatch(notes, /Older entry/);
  assert.ok(notes.includes(`${repository}/blob/v${version}/eng/README.md#verify-what-you-download`));
  const empty = { ...all, 'CHANGELOG.md': `## [${version}]\n\n## [1.0.0]\nOlder entry.\n` };
  assert.match(releaseProblems(folder(empty), `v${version}`).join(), /no release notes/);
  assert.match(releaseProblems(folder(all), 'v9.8.7').join(), /the tag v9\.8\.7 is not v9\.8\.7-rc\.6/);
  const unwritten = { ...all, 'src/client/package.json': all['src/client/package.json'].replace(`"version": "${version}"`, '"version": "0.0.1"') };
  assert.match(releaseProblems(folder(unwritten), `v${version}`).join(), /src\/client\/package\.json/);
  const simulator = { ...all, 'eng/paqvilo/package.json': JSON.stringify({ devDependencies: { paqvilo: '9.8.7' } }) };
  assert.match(releaseProblems(folder(simulator), `v${version}`).join(), /docs\/guides\/paqvilo\.md/);
  const unlogged = { ...all, 'CHANGELOG.md': all['CHANGELOG.md'].replace(`## [${version}]`, '## Unreleased') };
  assert.match(releaseProblems(folder(unlogged), `v${version}`).join(), /CHANGELOG\.md has no heading/);
  // Without a tag, as a run by hand, only the copies count.
  assert.deepEqual(releaseProblems(folder(all)), []);
  assert.match(source('eng/release-build.sh'), /node site\/release-version\.mjs "\$tag"/);
});

/** Every Markdown file of the repository. */
function documents(folder = '') {
  const skipped = new Set(['node_modules', '.git', '.pages', '.portaqor', 'artifacts', 'bin', 'obj', 'dist', 'test-results', 'TestResults']);
  return readdirSync(new URL(`../../${folder}`, import.meta.url), { withFileTypes: true }).flatMap(entry => {
    const file = folder + entry.name;
    if (entry.isDirectory()) return skipped.has(entry.name) ? [] : documents(`${file}/`);
    return file.endsWith('.md') ? [file] : [];
  });
}

const source = file => readFileSync(new URL(`../../${file}`, import.meta.url), 'utf8').replaceAll('\r\n', '\n');

test('sync writes the exact npm version of Paqvilo into every document that names it', () => {
  const project = projectOf(fileURLToPath(new URL('../..', import.meta.url)));
  assert.equal(project.paqvilo, JSON.parse(source('eng/paqvilo/package.json')).devDependencies.paqvilo);
  assert.match(project.paqvilo, /^\d+\.\d+\.\d+$/);
  const guides = documents().filter(file => source(file).includes('paqvilo@'));
  for (const file of ['docs/guides/paqvilo.md', 'samples/environment/README.md']) assert.ok(guides.includes(file), file);
  for (const file of guides) {
    const text = source(file);
    assert.ok(marked.includes(file), file);
    assert.ok(text.includes('paqvilo@' + project.paqvilo), file);
    assert.equal(apply(file, text, project), text, file);
    assert.equal(apply(file, text, { ...project, paqvilo: '9.8.7' }), text.replaceAll('paqvilo@' + project.paqvilo, 'paqvilo@9.8.7'), file);
  }
});

test('a reused Compose volume serves the package entry even when a previous client sorts last', () => {
  const module = 'portaqor-client-1.1.0-rc.2.dev.js';
  const previous = 'portaqor-client-1.1.0-rc.2.js';
  const volume = name => folder({
    [previous]: 'old flat volume',
    'package.json': JSON.stringify({ name, exports: { '.': { default: './dist/' + module } } }),
    ['dist/' + previous]: 'previous',
    ['dist/' + module]: 'current',
  });
  const root = volume('portaqor');
  assert.equal(readClient(root), 'current');
  assert.equal(readClient(volume('@portaqor/client')), 'current');
  assert.throws(() => readClient(path.join(root, 'dist')), /Several browser clients/);
  assert.equal(readClient(path.join(root, 'dist', previous)), 'previous');
  assert.equal(readClient(folder({ [previous]: 'release', 'portaqor-client-2.0.0.browser.js': 'helper' })), 'release');
  const compose = source('deploy/compose.yml');
  assert.match(compose, /cp, -r, \/client\/dist, \/client\/package\.json, \/out\//);
  // A second "compose up" must refresh both the image that fills the volume
  // and the simulator that reads it once at startup.
  const client = compose.split('\n  client:\n')[1].split('\n\n')[0];
  assert.match(client, /pull_policy: build/);
  assert.match(compose, /client: \{ condition: service_completed_successfully, restart: true \}/);
});

test('CI pulls the pinned Compose image for the same release as the npm package', () => {
  const { paqvilo } = projectOf(fileURLToPath(new URL('../..', import.meta.url)));
  const pull = /^ +docker pull (ghcr\.io\/maksii\/paqvilo:([\d.]+)-slim@sha256:[0-9a-f]{64})$/m.exec(source('.github/actions/setup/action.yml'));
  assert.ok(pull, 'CI must pull the slim image by digest');
  assert.equal(pull[2], paqvilo);
  for (const file of ['samples/environment/compose.mirage.yml', 'deploy/compose.yml', 'deploy/compose.single-host.mirage.yml'])
    assert.ok(source(file).includes('${SAMPLE_PAQVILO_IMAGE:-' + pull[1] + '}'), file);
});

test('the home pages, setup guide and release notes link to all three public packages', () => {
  const notes = releaseNotes({ version: '1.1.1', changes: 'Changes' }, 'https://github.com/maksii/portaqor');
  for (const text of [source('README.md'), source('docs/README.md'), source('docs/guides/installation.md'), notes]) {
    for (const url of ['www.nuget.org/packages/Portaqor', 'www.nuget.org/packages/Portaqor.Admin', 'www.npmjs.com/package/portaqor'])
      assert.ok(text.includes(`](https://${url})`), url);
  }
});

test('the tutorial and installation guide reserve Portaqor package names for the local feed', () => {
  for (const [file, feed, key] of [['tutorial.md', 'packages', 'workshop'], ['installation.md', 'release', 'portaqor']]) {
    const config = source('docs/guides/' + file).match(/<configuration>[^]*?<\/configuration>/)?.[0];
    assert.ok(config, file);
    assert.ok(config.includes(`<add key="${key}" value="${feed}" />`), file);
    assert.ok(config.includes(`<packageSource key="${key}"><package pattern="Portaqor" /><package pattern="Portaqor.*" /></packageSource>`), file);
    assert.ok(config.includes('<packageSource key="nuget.org"><package pattern="*" /></packageSource>'), file);
  }
});

// Each command in a pasted block must depend on the success of the one before it.
test('the commands that update a build from source work before and after the first release, and stop at the first error', () => {
  const git = (cwd, ...args) => execFileSync('git', ['-c', 'user.name=t', '-c', 'user.email=t@example.invalid', ...args], { cwd, stdio: 'pipe' }).toString().trim();
  for (const file of ['docs/guides/installation.md', 'docs/guides/upgrade.md']) {
    for (const released of [false, true]) {
      const root = folder({});
      const upstream = path.join(root, 'upstream');
      mkdirSync(upstream);
      git(upstream, 'init', '-q', '-b', 'main');
      const commit = name => (writeFileSync(path.join(upstream, name), name), git(upstream, 'add', '-A'), git(upstream, 'commit', '-q', '-m', name));
      commit('first');
      const installing = file.endsWith('installation.md');
      if (!installing) {
        // The clone that the setup guide left: of a branch before the first release, of a tag afterwards.
        if (released) git(upstream, 'tag', 'v1.0.0');
        git(root, 'clone', '-q', upstream, 'portaqor');
        if (released) git(path.join(root, 'portaqor'), 'checkout', '-q', 'v1.0.0');
        commit('second');
      }
      if (released) git(upstream, 'tag', 'v1.1.0');
      const text = apply(file, source(file), { version: '1.1.0', released });
      const blocks = [...text.matchAll(/^ *```bash\n([^]*?)^ *```/gm)].map(found => found[1]);
      const block = blocks.find(code => /git -C portaqor checkout/.test(code));
      assert.ok(block, file);
      // On macOS, packing through /tmp and its physical path /private/tmp can split the restore graph.
      assert.ok(block.trimStart().startsWith('cd -P . &&'), file);
      if (!installing) {
        // Build the client from the upgraded checkout. Restore together so that the old Admin package
        // never has to resolve against a new, possibly lower, development version of the library.
        const commands = block.split('&&').map(command => command.trim());
        const client = commands.indexOf('(cd portaqor/src/client');
        assert.ok(client > commands.findIndex(command => command.startsWith('git -C portaqor checkout')));
        assert.deepEqual(commands.slice(client + 1, client + 3), ['npm ci', 'npm run build)']);
        const update = [
          '(cd ServiceDesk',
          'dotnet add package Portaqor --version $version --no-restore',
          'dotnet add package Portaqor.Admin --version $version --no-restore',
          'dotnet restore',
          'dotnet build -c Release --no-restore)',
        ];
        assert.deepEqual(commands.slice(client + 3), update);
        // A downloaded release needs exactly the same host update without a checkout or source build.
        const downloaded = blocks.filter(code => code.trimStart().startsWith('(cd ServiceDesk'));
        assert.equal(downloaded.length, 1);
        assert.deepEqual(downloaded[0].split('&&').map(command => command.trim()), update);
      }
      const lines = block.split('\n').map(line => line.replace(/(^|\s)#.*$/, '').trim()).filter(Boolean);
      assert.deepEqual(lines.slice(0, -1).filter(line => !line.endsWith('&&')), [], `${file}: every command but the last ends with &&`);
      for (const line of lines.filter(line => line.startsWith('git '))) {
        const args = line.replace(/ *&&$/, '').split(/ +/).slice(1);
        // The clone of the guide takes its folder from the address.
        git(root, ...args.flatMap(arg => (arg.startsWith('https://') ? [upstream, 'portaqor'] : [arg])));
      }
      assert.equal(git(path.join(root, 'portaqor'), 'rev-parse', 'HEAD'), git(upstream, 'rev-parse', 'HEAD'), `${file}, released ${released}`);
    }
  }
});

test('the home page wraps its parts for the layout', () => {
  assert.equal(landing('<!--home:cards-->\n- a\n<!--/home-->'), '<div class="home-cards">\n- a\n</div>');
});

// The page promises a minimum. Each of its rows has to be one that an accepted run on Azure, with instances of 2 cores and 4 GB, reached.
test('the performance page claims nothing that the accepted runs do not prove', () => {
  const run = (scenario, instances = 1) => {
    const result = JSON.parse(source(`tests/Portaqor.Performance/azure/accepted/${scenario}.json`));
    assert.equal(result.dirty, false, scenario);
    assert.ok(!result.load?.disturbed && !result.slowOnPurpose, scenario);
    assert.deepEqual([Number(result.settings.instances), result.settings.cpus, result.settings.memory], [instances, '2', '4g'], scenario);
    const value = name => {
      const metric = result.metrics.find(entry => entry.name === name);
      assert.ok(metric, `${scenario} ${name}`);
      return metric.value;
    };
    return { value, settings: result.settings };
  };
  const rows = new Map([...source('docs/performance.md').matchAll(/^\| ([^|]+) \| ([^|]+) \|$/gm)]
    .map(([, what, claim]) => [what.trim(), claim.trim()]).filter(([what]) => what !== 'What' && !what.startsWith('---')));
  const claimed = what => {
    const cell = rows.get(what);
    assert.ok(cell, what);
    rows.delete(what);
    return Number(/[\d,.]+/.exec(cell)[0].replaceAll(',', ''));
  };
  const atLeast = (what, proven) => assert.ok(claimed(what) <= proven, `${what}: the accepted run reached ${proven}`);
  const atMost = (what, proven) => assert.ok(claimed(what) >= proven, `${what}: the accepted run needed ${proven}`);

  atLeast('Calls that need no Dataverse', run('throughput').value('calls'));
  assert.equal(run('throughput').value('failed'), 0);
  atMost('Time that Portaqor adds to a call that reads', run('calls').value('added.p95'));
  atMost('Time that Portaqor adds to a call that saves', run('save').value('added.p95'));
  const streams = run('streams-5000');
  atLeast('Open pages with live updates', streams.value('streams.ready'));
  // The page says seconds.
  atMost('Delay of a live update', Math.max(streams.value('events.p95'), streams.value('news.p95')) / 1000);
  const jobs = run('jobrate');
  assert.equal(jobs.settings.duration, '1h');
  assert.equal(jobs.value('jobs.unfinished'), 0);
  atLeast('Small jobs', Math.round(jobs.value('jobs.accepted') / 3600));
  const three = run('streams-15000', 3);
  atLeast('Open pages with three instances', three.value('streams.ready'));
  assert.ok(three.value('news.p95') <= 500 && three.value('events.p95') <= 500);
  assert.deepEqual([...rows.keys()], [], 'a row of the page that nothing here proves');
});
