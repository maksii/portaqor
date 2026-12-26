// Looks at the built site as a reader's browser would: every address inside it exists, every page has a title and a description of its own and a
// place in the menu, and nothing is loaded from another server.
import { existsSync, readFileSync, readdirSync } from 'node:fs';
import path from 'node:path';

const decode = text => text.replace(/&(amp|lt|gt|quot|#39|#x27);/g, (_, name) => ({ amp: '&', lt: '<', gt: '>', quot: '"' })[name] ?? '\'');
const attributes = tag => Object.fromEntries([...tag.matchAll(/([a-zA-Z:-]+)(?:=(?:"([^"]*)"|'([^']*)'))?/g)].slice(1).map(m => [m[1].toLowerCase(), decode(m[2] ?? m[3] ?? '')]));
const elsewhere = address => /^(?:[a-z][a-z+.-]*:|\/\/)/i.test(address) && !address.startsWith('data:');

/**
 * @param dist the built folder, base the path below which it is served, routes the pages that have a place in the menu.
 * @returns the problems.
 */
export function checkOutput({ dist, base, routes }) {
  const problems = [];
  const all = readdirSync(dist, { recursive: true, withFileTypes: true }).filter(entry => entry.isFile())
    .map(entry => path.relative(dist, path.join(entry.parentPath, entry.name)).replaceAll('\\', '/'));
  const files = new Set(all);
  const pages = new Map(all.filter(file => file.endsWith('.html')).map(file => [file, readFileSync(path.join(dist, file), 'utf8')]));
  const ids = new Map([...pages].map(([file, html]) => [file, new Set([...html.matchAll(/\sid="([^"]*)"/g)].map(m => decode(m[1])))]));

  for (const route of routes) if (!files.has(`${route}.html`)) problems.push(`${route}.html: the page of the menu was not built`);
  const descriptions = new Map();
  for (const [file, html] of pages) {
    const route = file.slice(0, -5);
    if (route !== '404') {
      if (!routes.includes(route)) problems.push(`${file}: the page has no place in the menu`);
      const title = /<title>([^<]*)<\/title>/.exec(html)?.[1].trim();
      if (!title || title === 'Portaqor') problems.push(`${file}: the page has no title`);
      const description = [...html.matchAll(/<meta\b[^>]*>/g)].map(m => attributes(m[0])).find(a => a.name === 'description')?.content?.trim();
      if (!description) problems.push(`${file}: the page has no description`);
      else if (descriptions.has(description)) problems.push(`${file}: the description is that of ${descriptions.get(description)}`);
      else descriptions.set(description, file);
    }

    for (const [tag, name] of [...html.replace(/<!--[^]*?-->/g, '').matchAll(/<([a-zA-Z][a-zA-Z0-9-]*)\b(?:[^>"']|"[^"]*"|'[^']*')*>/g)].map(m => [m[0], m[1].toLowerCase()])) {
      const found = attributes(tag);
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
          if (anchor && pages.has(to) && !ids.get(to).has(decodeURIComponent(anchor))) problems.push(`${file}: ${address} leads to no heading`);
        }
      }
    }
    for (const style of html.matchAll(/<style\b[^>]*>([^]*?)<\/style>/g)) styles(file, style[1]);
  }

  function styles(file, css) {
    for (const [, , address] of css.matchAll(/(?:url\(|@import\s+)\s*(["']?)([^"')\s;]+)\1/g))
      if (elsewhere(address)) problems.push(`${file}: the style loads ${address} from elsewhere`);
  }
  for (const file of all.filter(f => f.endsWith('.css'))) styles(file, readFileSync(path.join(dist, file), 'utf8'));
  if (!existsSync(path.join(dist, 'index.html'))) problems.push('index.html is missing');
  return problems;
}
