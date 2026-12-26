# The website

The site is built from the Markdown of the repository with VitePress. `pages.mjs` sets the pages and the menu. With Node.js 24 or later, in this
folder:

```bash
npm ci --ignore-scripts
npm run dev      # preview, rebuilt when a Markdown file changes
npm run build    # into ../artifacts/site
npm test
npm run sync     # writes the version and the simulator commit into the files that carry them
```

The build fails on a broken link, a document of `docs/` without a page, anything loaded from another server, a file that needs `sync` and a
package with a licence that `eng/licences.json` does not allow.

[`site.yml`](../.github/workflows/site.yml) publishes to GitHub Pages, after a release or by hand. See [a release](../eng/README.md#a-release).
