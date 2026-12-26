import { writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { defineConfig } from 'vitepress';
import { notices } from '../lib/notices.mjs';
import { repository, sections } from '../pages.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const modules = new Set();
const link = page => `/${page.route === 'index' ? '' : page.route.replace(/(^|\/)index$/, '$1')}`;
const href = page => page.route.endsWith('index') ? link(page) : `${link(page)}`;
const find = route => sections.flatMap(section => section.pages).find(page => page.route === route);
const top = (text, route) => ({ text, link: href(find(route)) });

export default defineConfig({
  title: 'Portaqor',
  description: '.NET backend library for Power Pages.',
  lang: 'en-US',
  head: [['link', { rel: 'icon', type: 'image/svg+xml', href: '/portaqor/mark.svg' }]],
  base: '/portaqor/',
  srcDir: '.pages',
  outDir: process.env.SITE_OUT ?? '../artifacts/site',
  // Every address is checked by lib/prepare.mjs and lib/output.mjs; this build checks its own once more.
  ignoreDeadLinks: false,
  markdown: {
    attrs: { allowedAttributes: ['id', 'class'] },
    // The default colors of code do not have enough contrast.
    theme: { light: 'github-light-high-contrast', dark: 'github-dark-high-contrast' },
    config(md) {
      // A table whose first column has no name has an empty cell there, which is no header.
      md.core.ruler.push('empty-table-header', ({ tokens }) => {
        tokens.forEach((token, i) => {
          if (token.type === 'th_open' && tokens[i + 1].content === '') token.tag = tokens[i + 2].tag = 'td';
        });
      });
    },
  },
  vite: {
    // The search runs in the browser with an index of this site, so the styles of the search service that the theme imports are left out.
    resolve: { alias: [{ find: /^@docsearch\/css$/, replacement: fileURLToPath(new URL('./no-docsearch.css', import.meta.url)) }] },
    build: { chunkSizeWarningLimit: 1500 },
    plugins: [{
      name: 'portaqor-notices',
      generateBundle(_, bundle) {
        for (const chunk of Object.values(bundle)) for (const id of chunk.moduleIds ?? []) modules.add(id);
      },
    }],
  },
  buildEnd({ outDir }) {
    const { text, problems } = notices(root, modules);
    if (problems.length) throw new Error(problems.join('\n'));
    writeFileSync(path.join(outDir, 'third-party-notices.txt'), text);
  },
  themeConfig: {
    logo: { src: '/mark.svg', alt: '' },
    nav: [
      top('Try it', 'try'), top('Set it up', 'setup'), top('Guides', 'guides/index'), top('Reference', 'configuration'),
      top('Security', 'security/recommendations'), top('Performance', 'performance'), { text: 'GitHub', link: repository },
    ],
    sidebar: sections.map(section => ({ text: section.text, items: section.pages.map(page => ({ text: page.menu, link: href(page) })) })),
    outline: [2, 3],
    search: { provider: 'local' },
    editLink: { pattern: ({ frontmatter }) => `https://github.com/maksii/portaqor/blob/main/${frontmatter.source}`, text: 'This page on GitHub' },
  },
});
