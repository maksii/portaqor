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

## Check the generated pages

The build checks titles, descriptions, canonical URLs, the sitemap, social preview, heading order and image alt attributes.
It reports the gzip size of the home page and the largest page, including each directly linked resource once. The limits
are 112 KiB for the home page and 160 KiB for each document. This leaves room for examples on the longest reference
pages. The local search index loads when someone opens search. The browser does not prefetch the sidebar.

For keyboard, layout and navigation checks, run these commands in `site/` after the build. The script uses the
Playwright version from the browser client. Install Chromium once if it is missing.

```bash
npm --prefix ../src/client ci --ignore-scripts
node ../src/client/node_modules/playwright/cli.js install chromium
node browser.mjs
```

To include an accessibility scan, set `PORTAQOR_TESTS_AXE` to a folder containing `axe.min.js` before running
`node browser.mjs`. The test serves files from `artifacts/site` through Playwright and fails on unexpected requests.
It checks all pages at 320 and 1440 pixels in both color schemes, plus the home page and OAuth guide at 768 and 820 pixels.
Try searching for `implicit grant` with Ctrl+K. The first result should open the guide.

## Publish

The public address in `pages.mjs` determines the project path, canonical links and [sitemap](https://maksii.github.io/portaqor/sitemap.xml).
Directory indexes use a trailing slash. Other pages keep their `.html` extension. The error page has `noindex`.
A [robots.txt file](https://developers.google.com/crawling/docs/robots-txt/create-robots-txt) belongs at the host root,
outside the `/portaqor/` project. The project publishes no host-wide crawl rules.

[`site.yml`](../.github/workflows/site.yml) publishes to GitHub Pages, after a release or by hand. See [a release](../eng/README.md#a-release).
