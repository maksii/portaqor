// Makes the pages of the website from the Markdown of the repository, and reports every link that leads nowhere on GitHub or on the site.
import { execFileSync } from 'node:child_process';
import { copyFileSync, existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { headings, lines, links } from './markdown.mjs';

/** All files that Git would keep, as the check of private names sees them, so that nothing else can reach the site. */
export const repositoryFiles = root => new Set(execFileSync('git', ['-c', 'core.quotepath=off', 'ls-files', '-z', '--cached', '--others', '--exclude-standard'],
  { cwd: root, encoding: 'utf8', maxBuffer: 1 << 26 }).split('\0').filter(file => file && existsSync(path.join(root, file))));

/** The part of a source that a page shows: the lines [start, end) of the file. */
function range(page, found, count, problems) {
  const at = name => {
    const heading = found.find(entry => entry.level === 2 && entry.text === name);
    if (!heading) problems.push(`${page.route}: ${page.source} has no heading "## ${name}"`);
    return heading?.index ?? 0;
  };
  return [page.from ? at(page.from) : 0, page.to ? at(page.to) : count];
}

/**
 * Writes the pages into <out>. Returns the problems; with problems the pages are not to be used.
 * @param render changes the whole text of a source before it is divided, to put in values.
 */
export function prepare({ root, out, pages, repository, files = repositoryFiles(root), render = (_, text) => text }) {
  const problems = [];
  const read = file => render(file, readFileSync(path.join(root, file), 'utf8').replaceAll('\r\n', '\n'));
  const sources = new Map();
  const source = file => {
    if (!sources.has(file)) {
      const text = read(file);
      sources.set(file, { text, lines: text.split('\n'), headings: headings(text), parts: [] });
    }
    return sources.get(file);
  };

  const routes = new Set();
  for (const page of pages) {
    for (const key of ['route', 'source', 'menu', 'title', 'description'])
      if (!page[key]?.trim()) problems.push(`${page.route || page.source}: the page has no ${key}`);
    if (routes.has(page.route)) problems.push(`${page.route}: two pages have this address`);
    routes.add(page.route);
    if (!files.has(page.source)) { problems.push(`${page.route}: ${page.source} is not a file of the repository`); continue; }
    const entry = source(page.source);
    const [start, end] = range(page, entry.headings, entry.lines.length, problems);
    entry.parts.push({ page, start, end });
  }
  for (const file of files)
    if (file.startsWith('docs/') && file.endsWith('.md') && !sources.has(file))
      problems.push(`${file}: the document has no page in the menu (site/pages.mjs)`);

  const folders = new Set([...files].flatMap(file => file.split('/').slice(0, -1).map((_, i, parts) => parts.slice(0, i + 1).join('/'))));
  const anchors = new Map();
  const anchorsOf = file => {
    if (!anchors.has(file)) anchors.set(file, new Set(headings(readFileSync(path.join(root, file), 'utf8')).map(entry => entry.anchor)));
    return anchors.get(file);
  };

  /** The page that shows a line of a source: its first page, or the one whose part holds the anchor. */
  const pageOf = (file, anchor) => {
    const { parts, headings: found } = sources.get(file);
    const heading = anchor && found.find(entry => entry.anchor === anchor);
    const part = heading ? parts.find(p => heading.index >= p.start && heading.index < p.end) : parts.toSorted((a, b) => a.start - b.start)[0];
    return part?.page;
  };

  const images = new Set();
  const screenshots = new Set();
  const target = (from, page, link, isImage) => {
    const fail = why => { problems.push(`${from}: the link ${link} ${why}`); return link; };
    const github = new RegExp(`^${repository.replaceAll('.', '\\.')}/(?:blob|tree)/main/([^#?]*)(#.*)?$`).exec(link);
    if (github) {
      const file = decodeURIComponent(github[1]).replace(/\/$/, '');
      if (!files.has(file) && !folders.has(file)) return fail('names a file that the repository does not have');
      if (github[2] && file.endsWith('.md') && !anchorsOf(file).has(github[2].slice(1))) return fail('names a heading that the file does not have');
      return link;
    }
    if (/^[a-z][a-z+.-]*:/i.test(link) || link.startsWith('//')) {
      if (isImage) return fail('is a picture from another server');
      return link;
    }
    if (link.startsWith('/')) return fail('starts with "/", which GitHub does not resolve as the site does');

    const [before, anchor] = link.split('#', 2);
    let file = before ? path.posix.join(path.posix.dirname(from), decodeURIComponent(before)).replace(/\/$/, '') : from;
    if (file.startsWith('..')) return fail('leaves the repository');
    if (!files.has(file) && !folders.has(file)) return fail('leads to no file');
    if (anchor !== undefined && file.endsWith('.md') && !anchorsOf(file).has(anchor)) return fail('leads to no heading');
    if (isImage) { images.add(file); return path.posix.relative(path.posix.dirname(`x/${page.route}`), `x/_images/${file}`); }
    // Keep full-size screenshots on this site, loading them only when the reader follows a link.
    if (files.has(file) && file.startsWith('docs/images/') && file.endsWith('.webp')) {
      const address = file.slice('docs/'.length);
      screenshots.add(address);
      return `/${address}`;
    }
    if (folders.has(file) && sources.has(`${file}/README.md`)) file = `${file}/README.md`;
    if (sources.has(file)) {
      const to = pageOf(file, anchor);
      if (to === page && anchor) return `#${anchor}`;
      return `/${to.route}.md${anchor ? `#${anchor}` : ''}`;
    }
    return `${repository}/${folders.has(file) ? 'tree' : 'blob'}/main/${file}${anchor !== undefined ? `#${anchor}` : ''}`;
  };

  // A drawing with rules for a dark theme follows the theme of the computer, as on GitHub. The website has a switch of its own, so it shows one of
  // two files, made from the one: without the rules, and with them always in force.
  const dark = /<style>@media \(prefers-color-scheme: dark\) \{([^]*)\}<\/style>/;
  const drawings = new Set();
  const themed = (body, page) => body.replace(/!\[((?:[^[\]]|\[[^\]]*\])*)\]\(([^()\s]+)\.svg\)/g, (whole, alt, name) => {
    const file = path.posix.join(path.posix.dirname(`x/${page.route}`), `${name}.svg`).replace('x/_images/', '');
    if (!images.has(file) || !dark.test(read(file))) return whole;
    drawings.add(file);
    return `![${alt}](${name}.light.svg){.light-only}![${alt}](${name}.dark.svg){.dark-only}`;
  });

  rmSync(out, { recursive: true, force: true });
  for (const [file, { lines: all, headings: found, parts }] of sources) {
    for (const { page, start, end } of parts) {
      // Every heading gets the anchor that GitHub gives it, so that one link works in both places.
      const marked = all.slice(start, end);
      for (const heading of found.filter(entry => entry.index >= start && entry.index < end))
        marked[heading.index - start] = `${'#'.repeat(heading.level)} ${heading.text} {#${heading.anchor}}`;
      // A part that begins with "## X" gets X as its title, so the headings under it move up a level, until the next "## ".
      if (marked[0].startsWith('## ')) {
        for (const heading of found.filter(entry => entry.index > start && entry.index < end)) {
          if (heading.level === 2) break;
          marked[heading.index - start] = marked[heading.index - start].slice(1);
        }
      }
      let body = marked.join('\n').trimEnd();
      // A part of a file begins with a heading of the second level; it is the title of its page.
      if (!/^# /m.test(lines(body).filter(l => !l.code).map(l => l.line).join('\n')))
        body = body.startsWith('## ') ? body.slice(1) : `# ${page.title}\n\n${body}`;
      body = themed(links(body, (link, isImage) => target(file, page, link, isImage)), page);
      const front = ['---', `title: ${JSON.stringify(page.title)}`, `description: ${JSON.stringify(page.description)}`, `source: ${JSON.stringify(file)}`, ...(page.front ?? []), '---'];
      const to = path.join(out, `${page.route}.md`);
      mkdirSync(path.dirname(to), { recursive: true });
      writeFileSync(to, `${front.join('\n')}\n\n${body}\n`);
    }
  }
  for (const address of screenshots) {
    const to = path.join(out, 'public', address);
    mkdirSync(path.dirname(to), { recursive: true });
    copyFileSync(path.join(root, 'docs', address), to);
  }
  for (const image of images) {
    const to = path.join(out, '_images', image);
    mkdirSync(path.dirname(to), { recursive: true });
    copyFileSync(path.join(root, image), to);
    if (drawings.has(image)) {
      const drawing = read(image);
      writeFileSync(to.replace(/\.svg$/, '.light.svg'), drawing.replace(dark, ''));
      writeFileSync(to.replace(/\.svg$/, '.dark.svg'), drawing.replace(dark, '<style>$1</style>'));
    }
  }
  return problems;
}
