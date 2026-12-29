// Looks at the built site as a reader's browser would: every address inside it exists, every page has a title and a description of its own and a
// place in the menu, and nothing is loaded from another server.
import { existsSync, readFileSync, readdirSync } from 'node:fs';
import path from 'node:path';
import { gzipSync } from 'node:zlib';

const decode = text => text.replace(/&(amp|lt|gt|quot|#39|#x27);/g, (_, name) => ({ amp: '&', lt: '<', gt: '>', quot: '"' })[name] ?? '\'');
const attributes = tag => Object.fromEntries([...tag.matchAll(/([a-zA-Z:-]+)(?:=(?:"([^"]*)"|'([^']*)'))?/g)].slice(1).map(m => [m[1].toLowerCase(), decode(m[2] ?? m[3] ?? '')]));
const elsewhere = address => /^(?:[a-z][a-z+.-]*:|\/\/)/i.test(address) && !address.startsWith('data:');

/**
 * @param dist the built folder, base the path below which it is served, routes the pages that have a place in the menu.
 * @param website the production URL when checking a complete publication, including sitemap, sharing and initial resources.
 * @returns the problems.
 */
export function checkOutput({ dist, website, base = website?.pathname, routes, report = () => {} }) {
  const problems = [];
  const all = readdirSync(dist, { recursive: true, withFileTypes: true }).filter(entry => entry.isFile())
    .map(entry => path.relative(dist, path.join(entry.parentPath, entry.name)).replaceAll('\\', '/'));
  const files = new Set(all);
  const pages = new Map(all.filter(file => file.endsWith('.html')).map(file => [file, readFileSync(path.join(dist, file), 'utf8')]));
  const ids = new Map([...pages].map(([file, html]) => [file, new Set([...html.matchAll(/\sid="([^"]*)"/g)].map(m => decode(m[1])))]));

  for (const route of routes) if (!files.has(`${route}.html`)) problems.push(`${route}.html: the page of the menu was not built`);
  const titles = new Map();
  const descriptions = new Map();
  const sizes = new Map();
  const initial = new Map();
  const read = file => readFileSync(path.join(dist, file));
  const size = file => {
    if (!sizes.has(file)) sizes.set(file, gzipSync(read(file)).length);
    return sizes.get(file);
  };
  if (website) {
    if (!files.has('404.html')) problems.push('404.html is missing');
    const image = files.has('social.png') && read('social.png');
    if (!image || image.length < 24 || image.readUInt32BE(0) !== 0x89504e47 || image.readUInt32BE(16) !== 1200 || image.readUInt32BE(20) !== 630)
      problems.push('social.png: expected a 1200 by 630 PNG');
    const sitemap = files.has('sitemap.xml') ? read('sitemap.xml').toString() : '';
    const urls = [...sitemap.matchAll(/<loc>([^<]+)<\/loc>/g)].map(m => decode(m[1]));
    const expected = routes.map(route => new URL(`${route}.html`.replace(/(^|\/)index\.html$/, '$1'), website).href);
    if (urls.length !== expected.length || expected.some(url => !urls.includes(url)))
      problems.push('sitemap.xml: expected exactly one URL per page in the menu');
  }
  for (const [file, html] of pages) {
    const route = file.slice(0, -5);
    const resources = new Set([file]);
    const head = html.split('</head>', 1)[0];
    const meta = [...head.matchAll(/<meta\b[^>]*>/g)].map(m => attributes(m[0]));
    const title = decode(/<title>([^<]*)<\/title>/.exec(head)?.[1].trim() ?? '');
    if (website) checkPage(file, html, head, title, meta, website, problems);
    if (route !== '404') {
      if (!routes.includes(route)) problems.push(`${file}: the page has no place in the menu`);
      if (!title || title === 'Portaqor') problems.push(`${file}: the page has no title`);
      else if (titles.has(title)) problems.push(`${file}: the title is that of ${titles.get(title)}`);
      else titles.set(title, file);
      const description = meta.find(a => a.name === 'description')?.content?.trim();
      if (!description) problems.push(`${file}: the page has no description`);
      else if (descriptions.has(description)) problems.push(`${file}: the description is that of ${descriptions.get(description)}`);
      else descriptions.set(description, file);
    }

    // Tokenize comments alongside tags. Removing them first can splice fragments into a resource URL.
    const tags = /<!--(?:-?>|[^]*?(?:--!?>|$))|<([a-zA-Z][a-zA-Z0-9-]*)\b(?:[^>"']|"[^"]*"|'[^']*')*>/g;
    for (const [tag, element] of html.matchAll(tags)) {
      if (!element) continue;
      const name = element.toLowerCase();
      const found = attributes(tag);
      if (website && name === 'img' && found.alt === undefined) problems.push(`${file}: image without alt text`);
      for (const attribute of ['src', 'href', 'srcset', 'poster', 'data']) {
        const value = found[attribute];
        if (value === undefined || (attribute === 'data' && name !== 'object')) continue;
        // A link that a reader follows may lead anywhere. What the browser loads by itself may not.
        const followed = attribute === 'href' && (name === 'a' || name === 'area' || (name === 'link' && /canonical|alternate|author|license/.test(found.rel ?? '')));
        for (const address of attribute === 'srcset' ? value.split(',').map(part => part.trim().split(/\s+/)[0]) : [value]) {
          if (elsewhere(address)) {
            if (!followed) problems.push(`${file}: <${name}> loads ${address} from elsewhere`);
            continue;
          }
          if (address.startsWith('data:')) continue;
          const [pathname, anchor] = address.split('#', 2);
          let to = file;
          if (pathname) {
            const clean = decodeURIComponent(pathname.split('?')[0]);
            if (clean.startsWith('/') && !clean.startsWith(base)) { problems.push(`${file}: ${address} is outside ${base}`); continue; }
            to = clean.startsWith('/') ? clean.slice(base.length) : path.posix.join(path.posix.dirname(file), clean);
            if (to === '' || to === '.' || to.endsWith('/')) to = `${to === '.' ? '' : to}index.html`;
            if (!files.has(to)) { problems.push(`${file}: ${address} leads to no file`); continue; }
          }
          if (!followed && found.rel !== 'sitemap') resources.add(to);
          if (anchor && pages.has(to) && !ids.get(to).has(decodeURIComponent(anchor))) problems.push(`${file}: ${address} leads to no heading`);
        }
      }
    }
    if (website && route !== '404') {
      const bytes = [...resources].reduce((total, resource) => total + size(resource), 0);
      initial.set(file, bytes);
      const limit = file === 'index.html' ? 112 : 160;
      if (bytes > limit * 1024) problems.push(`${file}: ${bytes} bytes gzip exceeds ${limit} KiB for HTML and linked resources`);
    }
    for (const style of html.matchAll(/<style\b[^>]*>([^]*?)<\/style>/g)) styles(file, style[1]);
  }

  if (initial.size) {
    const [largest, bytes] = [...initial].sort((a, b) => b[1] - a[1])[0];
    report(`site: HTML and linked resources (gzip): home ${initial.get('index.html')} bytes, largest ${largest} ${bytes} bytes`);
  }

  function styles(file, css) {
    for (const [, , address] of css.matchAll(/(?:url\(|@import\s+)\s*(["']?)([^"')\s;]+)\1/g))
      if (elsewhere(address)) problems.push(`${file}: the style loads ${address} from elsewhere`);
  }
  for (const file of all.filter(f => f.endsWith('.css'))) styles(file, readFileSync(path.join(dist, file), 'utf8'));
  if (!existsSync(path.join(dist, 'index.html'))) problems.push('index.html is missing');
  return problems;
}

function checkPage(file, html, head, title, meta, website, problems) {
  const complain = reason => problems.push(`${file}: ${reason}`);
  const canonical = [...head.matchAll(/<link\b[^>]*>/g)].map(m => attributes(m[0])).filter(a => a.rel === 'canonical');
  const noindex = meta.some(a => a.name === 'robots' && /\b(noindex|none)\b/i.test(a.content));
  if (file === '404.html') {
    if (!noindex || canonical.length) complain('expected noindex and no canonical on the error page');
    return;
  }
  if (noindex) complain('noindex hides the page');
  const url = new URL(file.replace(/(^|\/)index\.html$/, '$1'), website).href;
  if (canonical.length !== 1 || canonical[0].href !== url) complain('expected one canonical link to ' + url);
  const value = key => meta.find(tag => (tag.property ?? tag.name) === key)?.content;
  if (value('og:url') !== url) complain('og:url differs from the public address');
  if (!value('og:title') || title !== `${value('og:title')} | Portaqor`) complain('og:title differs from the page title');
  if (value('og:description') !== value('description')) complain('og:description differs from the page description');
  if (value('og:image') !== new URL('social.png', website).href || !value('og:image:alt') ||
      value('og:image:width') !== '1200' || value('og:image:height') !== '630' || value('twitter:card') !== 'summary_large_image')
    complain('incomplete og:image or sharing card');

  const main = /<main\b[^>]*>([^]*?)<\/main>/.exec(html)?.[1] ?? '';
  const levels = [...main.matchAll(/<h([1-6])\b/g)].map(m => Number(m[1]));
  if (levels[0] !== 1 || levels.lastIndexOf(1) !== 0) complain('main content must start with a single h1 heading');
  if (levels.some((level, index) => level > levels[index - 1] + 1)) complain('skipped heading level');
}
