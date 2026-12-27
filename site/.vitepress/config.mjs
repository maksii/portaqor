import { writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { defineConfig } from 'vitepress';
import { notices } from '../lib/notices.mjs';
import { pageUrl, repository, sections, website } from '../pages.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const modules = new Set();
const link = page => `/${page.route === 'index' ? '' : page.route.replace(/(^|\/)index$/, '$1')}`;
const href = page => page.route.endsWith('index') ? link(page) : `${link(page)}`;
const find = route => sections.flatMap(section => section.pages).find(page => page.route === route);
const top = (text, route) => ({ text, link: href(find(route)) });

export default defineConfig({
  title: 'Portaqor',
  description: find('index').description,
  lang: 'en-US',
  base: website.pathname,
  // A visible sidebar can otherwise download most of the manual before the reader opens a second page.
  router: { prefetchLinks: false },
  head: [
    ['link', { rel: 'icon', type: 'image/svg+xml', href: `${website.pathname}mark.svg` }],
    ['meta', { name: 'theme-color', content: '#1949E8' }],
    ['link', { rel: 'sitemap', type: 'application/xml', href: `${website.pathname}sitemap.xml` }],
    // The built-in 404 has no Markdown. Each real page overrides this directive.
    ['meta', { name: 'robots', content: 'noindex' }],
    ['meta', { property: 'og:site_name', content: 'Portaqor' }],
    ['meta', { property: 'og:image', content: new URL('social.png', website).href }],
    ['meta', { property: 'og:image:width', content: '1200' }],
    ['meta', { property: 'og:image:height', content: '630' }],
    ['meta', { property: 'og:image:alt', content: 'Portaqor exchanges data with Power Pages, Power Platform, Dataverse and external APIs, and sends live notifications.' }],
    ['meta', { name: 'twitter:card', content: 'summary_large_image' }],
  ],
  // Front matter updates both the pre-rendered HTML and the head after client-side navigation.
  transformPageData({ relativePath, frontmatter, title, description }) {
    const route = relativePath.replace(/\.md$/, '');
    const url = pageUrl(route);
    frontmatter.head = [
      ['meta', { name: 'robots', content: 'max-image-preview:large' }],
      ['link', { rel: 'canonical', href: url }],
      ['meta', { property: 'og:url', content: url }],
      ['meta', { property: 'og:type', content: route === 'index' ? 'website' : 'article' }],
      ['meta', { property: 'og:title', content: title }],
      ['meta', { property: 'og:description', content: description }],
    ];
  },
  srcDir: '.pages',
  outDir: process.env.SITE_OUT ?? '../artifacts/site',
  // Every address is checked by lib/prepare.mjs and lib/output.mjs; this build checks its own once more.
  ignoreDeadLinks: false,
  markdown: {
    attrs: { allowedAttributes: ['id', 'class', 'loading'] },
    // The default colors of code do not have enough contrast.
    theme: { light: 'github-light-high-contrast', dark: 'github-dark-high-contrast' },
    config(md) {
      // Keep standard fence names in Markdown for GitHub and the compiled documentation examples.
      const fence = md.renderer.rules.fence;
      md.renderer.rules.fence = (...args) => fence(...args)
        .replace('<span class="lang">csharp</span>', '<span class="lang">C#</span>')
        .replace('<span class="lang">js</span>', '<span class="lang">JavaScript</span>');
      // Break paths between segments or before a port number, keeping the leading slash and URL scheme intact.
      const inline = md.renderer.rules.code_inline;
      md.renderer.rules.code_inline = (tokens, i, ...args) => {
        const html = inline(tokens, i, ...args);
        return tokens[i].meta?.tablePath ? html.replace(/(?<=[\w.-])(?:\/(?=[\w.-])|:(?=\d))/g, '$&<wbr>') : html;
      };
      // On a phone, wide tables show each row with its column labels next to the values.
      md.core.ruler.push('table-labels', ({ tokens, Token }) => {
        let labels = [], column = 0;
        tokens.forEach((token, i) => {
          if (token.type === 'table_open') labels = [];
          if (token.type === 'tr_open') column = 0;
          if (token.type === 'th_open') {
            const label = tokens[i + 1].children.map(child => child.content).join('');
            labels.push(label);
            // An empty corner cell is not a header.
            if (!label) token.tag = tokens[i + 2].tag = 'td';
          }
          if (token.type === 'td_open') {
            const value = tokens[i + 1].children;
            for (const child of value) {
              if (child.type === 'code_inline' && /^(?:\/|https?:\/\/)/.test(child.content)) {
                child.meta = { ...child.meta, tablePath: true };
              }
            }
            if (labels.length <= 3) return;
            token.attrSet('data-label', labels[column++]);
            value.unshift(new Token('span_open', 'span', 1));
            value.push(new Token('span_close', 'span', -1));
          }
        });
      });
    },
  },
  vite: {
    // The search runs in the browser with an index of this site, so the styles of the search service that the theme imports are left out.
    resolve: { alias: [{ find: /^@docsearch\/css$/, replacement: fileURLToPath(new URL('./no-docsearch.css', import.meta.url)) }] },
    build: { chunkSizeWarningLimit: 1500 },
    plugins: [{
      // VitePress 1.6 marks the entire search dialog as a button containing other buttons.
      // Give the listbox controls to the search field and preserve the existing focus trap.
      name: 'portaqor-search-dialog',
      enforce: 'pre',
      transform(source, id) {
        if (!id.endsWith('/VPLocalSearchBox.vue')) return;
        const code = source
          // Record the opener before focusing the input, so Escape returns to the original control.
          .replace(/onMounted\(\(\) => \{\s*focusSearchInput\(\)\s*\}\)/, '')
          .replace('useFocusTrap(el, {', 'useFocusTrap(el, { onPostActivate: () => focusSearchInput(),')
          .replace(/role="button"\s+:aria-owns=[^>]+?aria-haspopup="listbox"/, 'role="dialog" aria-modal="true"')
          .replace('ref="searchInput"', 'ref="searchInput" role="combobox" :aria-expanded="results.length > 0"')
          // Make the link itself the selectable option.
          .replace(/(:id="'localsearch-item-'[^>]+?role="option")\s*>\s*<a\b/, 'role="presentation"><a $1 tabindex="-1"')
          .replace(/:aria-label="\[\.\.\.p\.titles,[^"]+"/, '')
          .replace('class="title-icon"', 'class="title-icon" aria-hidden="true"')
          .replaceAll('<kbd :aria-label=', '<kbd role="img" :aria-label=');
        if (!code.includes('onPostActivate:') || !code.includes('role="dialog"') || !code.includes('role="combobox"') || !code.includes('role="presentation"><a'))
          throw new Error('Review the local search dialog after updating VitePress.');
        return code;
      },
    }, {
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
      { text: 'Get started', items: [
        top('Try it locally', 'try'), top('Build your first service', 'tutorial'),
        top('Connect your portal', 'setup'), top('How it works', 'architecture'),
      ] },
      top('Guides', 'guides/index'),
      { text: 'Reference', items: [
        top('Configuration', 'configuration'), top('.NET', 'reference/dotnet'),
        top('HTTP API', 'reference/http'), top('Browser client', 'reference/client'), top('Performance', 'performance'),
      ] },
      top('Security', 'security/recommendations'), { text: 'GitHub', link: repository },
    ],
    sidebar: sections.map(section => ({ text: section.text, items: section.pages.map(page => ({ text: page.menu, link: href(page) })) })),
    outline: [2, 3],
    search: { provider: 'local' },
    editLink: { pattern: ({ frontmatter }) => `https://github.com/maksii/portaqor/blob/main/${frontmatter.source}`, text: 'This page on GitHub' },
  },
});
