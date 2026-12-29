// Read the built pages as HTML. Quoted text, comments and scripts may contain examples of markup.
import { readFileSync, readdirSync } from 'node:fs';
import path from 'node:path';
import { gzipSync } from 'node:zlib';
import { parse } from 'parse5';

const decode = text => text.replace(/&(amp|lt|gt|quot|#39|#x27);/g, (_, name) => ({ amp: '&', lt: '<', gt: '>', quot: '"' })[name] ?? '\'');
const elsewhere = address => /^(?:[a-z][a-z+.-]*:|\/\/)/i.test(address) && !address.startsWith('data:');
const pageUrl = (file, website) => new URL(file.replace(/(^|\/)index\.html$/, '$1'), website).href;
const attributes = node => Object.fromEntries(node.attrs.map(({ name, value }) => [name, value]));
const text = node => node.childNodes.map(child => child.value ?? '').join('');

function* elements(node) {
  for (const child of node.content?.childNodes ?? node.childNodes) {
    if (!child.tagName) continue;
    yield child;
    yield* elements(child);
  }
}

// Keep the link targets and resource references for cross-page checks, without retaining every DOM.
function readPage(file, html) {
  const page = { file, ids: new Set(), title: '', meta: [], canonical: [], levels: [], tags: [], styles: [] };
  for (const node of elements(parse(html))) {
    const name = node.tagName;
    const attrs = attributes(node);
    if (attrs.id) page.ids.add(attrs.id);
    if (node.parentNode.tagName === 'head') readHead(page, node, attrs);
    if (name === 'main') page.levels = [...elements(node)].filter(item => /^h[1-6]$/.test(item.tagName)).map(item => Number(item.tagName[1]));
    if (name === 'style') page.styles.push(text(node));
    if (attrs.style) page.styles.push(attrs.style);
    if (name === 'img' || resourceKeys.some(key => key in attrs)) page.tags.push({ name, attrs });
  }
  return page;
}

function readHead(page, node, attrs) {
  if (node.tagName === 'title') page.title = text(node).trim();
  if (node.tagName === 'meta') page.meta.push(attrs);
  if (node.tagName === 'link' && attrs.rel === 'canonical') page.canonical.push(attrs);
}

function checkPublication({ files, read, website, routes, problems }) {
  if (!files.has('404.html')) problems.push('404.html is missing');
  const image = files.has('social.png') && read('social.png');
  if (!image || image.length < 24 || image.readUInt32BE(0) !== 0x89504e47 || image.readUInt32BE(16) !== 1200 || image.readUInt32BE(20) !== 630)
    problems.push('social.png: expected a 1200 by 630 PNG');
  const sitemap = files.has('sitemap.xml') ? read('sitemap.xml').toString() : '';
  const urls = [...sitemap.matchAll(/<loc>([^<]+)<\/loc>/g)].map(m => decode(m[1]));
  const unique = new Set(urls);
  if (urls.length !== routes.size || [...routes].some(route => !unique.has(pageUrl(`${route}.html`, website))))
    problems.push('sitemap.xml: expected exactly one URL per page in the menu');
}

function checkMenu({ file, title, meta }, { routes, titles, descriptions, problems }) {
  if (!routes.has(file.slice(0, -5))) problems.push(`${file}: the page has no place in the menu`);
  if (!title || title === 'Portaqor') problems.push(`${file}: the page has no title`);
  else if (titles.has(title)) problems.push(`${file}: the title is that of ${titles.get(title)}`);
  else titles.set(title, file);
  const description = meta.find(a => a.name === 'description')?.content?.trim();
  if (!description) problems.push(`${file}: the page has no description`);
  else if (descriptions.has(description)) problems.push(`${file}: the description is that of ${descriptions.get(description)}`);
  else descriptions.set(description, file);
}

const resourceKeys = ['src', 'href', 'srcset', 'poster', 'data'];

// Links readers follow can leave the site. Resources loaded by the browser must stay local.
function followedByReader(name, rel) {
  return name === 'a' || name === 'area' || (name === 'link' && /canonical|alternate|author|license/.test(rel ?? ''));
}

function checkTag(site, file, { name, attrs }, resources) {
  if (site.website && name === 'img' && attrs.alt === undefined) site.problems.push(`${file}: image without alt text`);
  for (const key of resourceKeys) {
    const value = attrs[key];
    if (value === undefined || (key === 'data' && name !== 'object')) continue;
    const followed = key === 'href' && followedByReader(name, attrs.rel);
    const addresses = key === 'srcset' ? value.split(',').map(part => part.trim().split(/\s+/)[0]) : [value.trim()];
    for (const address of addresses) {
      const to = checkAddress(site, file, name, address, followed);
      if (to && !followed && attrs.rel !== 'sitemap') resources.add(to);
    }
  }
}

function destination(file, clean, base) {
  const to = clean.startsWith('/') ? clean.slice(base.length) : path.posix.join(path.posix.dirname(file), clean);
  if (!to || to === '.') return 'index.html';
  return to.endsWith('/') ? to + 'index.html' : to;
}

function checkAddress({ base, files, pages, problems }, file, name, address, followed) {
  if (elsewhere(address)) {
    if (!followed) problems.push(`${file}: <${name}> loads ${address} from elsewhere`);
    return;
  }
  if (address.startsWith('data:')) return;
  const [pathname, anchor] = address.split('#', 2);
  const clean = decodeURIComponent(pathname.split('?')[0]);
  if (clean.startsWith('/') && !clean.startsWith(base)) {
    problems.push(`${file}: ${address} is outside ${base}`);
    return;
  }
  const to = clean ? destination(file, clean, base) : file;
  if (!files.has(to)) {
    problems.push(`${file}: ${address} leads to no file`);
    return;
  }
  if (anchor && pages.has(to) && !pages.get(to).ids.has(decodeURIComponent(anchor))) problems.push(`${file}: ${address} leads to no heading`);
  return to;
}

function checkSize({ initial, sizes, read, problems }, file, resources) {
  let bytes = 0;
  for (const resource of resources) {
    if (!sizes.has(resource)) sizes.set(resource, gzipSync(read(resource)).length);
    bytes += sizes.get(resource);
  }
  initial.set(file, bytes);
  const limit = file === 'index.html' ? 112 : 160;
  if (bytes > limit * 1024) problems.push(`${file}: ${bytes} bytes gzip exceeds ${limit} KiB for HTML and linked resources`);
}

function checkResources(site, page) {
  const { file } = page;
  const resources = new Set([file]);
  if (site.website) checkPage(page, site.website, site.problems);
  if (file !== '404.html') checkMenu(page, site);
  for (const tag of page.tags) checkTag(site, file, tag, resources);
  for (const css of page.styles) styles(file, css, site.problems);
  if (site.website && file !== '404.html') checkSize(site, file, resources);
}

/** Check the built folder, menu and local links, and optionally the production URL and initial page sizes. */
export function checkOutput({ dist, website, base = website?.pathname, routes, report = () => {} }) {
  const problems = [];
  const all = readdirSync(dist, { recursive: true, withFileTypes: true }).filter(entry => entry.isFile())
    .map(entry => path.relative(dist, path.join(entry.parentPath, entry.name)).replaceAll('\\', '/'));
  const files = new Set(all);
  const read = file => readFileSync(path.join(dist, file));
  const pages = new Map(all.filter(file => file.endsWith('.html')).map(file => [file, readPage(file, read(file).toString())]));
  const initial = new Map();
  const site = { files, pages, read, base, website, routes: new Set(routes), problems, initial, sizes: new Map(), titles: new Map(), descriptions: new Map() };
  for (const route of routes) if (!files.has(`${route}.html`)) problems.push(`${route}.html: the page of the menu was not built`);
  if (website) checkPublication(site);
  for (const page of pages.values()) checkResources(site, page);
  if (initial.size) {
    const [largest, bytes] = [...initial].sort((a, b) => b[1] - a[1])[0];
    report(`site: HTML and linked resources (gzip): home ${initial.get('index.html')} bytes, largest ${largest} ${bytes} bytes`);
  }
  for (const file of all.filter(f => f.endsWith('.css'))) styles(file, read(file).toString(), problems);
  if (!files.has('index.html')) problems.push('index.html is missing');
  return problems;
}

function styles(file, css, problems) {
  for (const [, , address] of css.matchAll(/(?:url\(|@import\b)\s*(["']?)([^"')\s;]+)\1/gi))
    if (elsewhere(address)) problems.push(`${file}: the style loads ${address} from elsewhere`);
}

function checkPage({ file, title, meta, canonical, levels }, website, problems) {
  const complain = reason => problems.push(`${file}: ${reason}`);
  const noindex = meta.some(a => a.name === 'robots' && /\b(noindex|none)\b/i.test(a.content));
  if (file === '404.html') {
    if (!noindex || canonical.length) complain('expected noindex and no canonical on the error page');
    return;
  }
  if (noindex) complain('noindex hides the page');
  const url = pageUrl(file, website);
  if (canonical.length !== 1 || canonical[0].href !== url) complain('expected one canonical link to ' + url);
  checkSharing(meta, title, website, url, complain);
  if (levels[0] !== 1 || levels.lastIndexOf(1) !== 0) complain('main content must start with a single h1 heading');
  if (levels.some((level, index) => level > levels[index - 1] + 1)) complain('skipped heading level');
}

function checkSharing(meta, title, website, url, complain) {
  const value = key => meta.find(tag => (tag.property ?? tag.name) === key)?.content;
  if (value('og:url') !== url) complain('og:url differs from the public address');
  if (!value('og:title') || title !== `${value('og:title')} | Portaqor`) complain('og:title differs from the page title');
  if (value('og:description') !== value('description')) complain('og:description differs from the page description');
  if (value('og:image') !== new URL('social.png', website).href || !value('og:image:alt') ||
      value('og:image:width') !== '1200' || value('og:image:height') !== '630' || value('twitter:card') !== 'summary_large_image')
    complain('incomplete og:image or sharing card');
}
