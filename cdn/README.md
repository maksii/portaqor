# Portaqor browser files

[Choose a client and delivery method](../docs/guides/browser-integration.md#cdn-or-self-hosting).
Use a full commit ID for jsDelivr. The URL pins the files to that revision, even if a later commit
uses the same development version. A commit must be in the public Portaqor repository before the
CDN can serve it. Development builds are for testing.

Use `client.js` for the full client, `core.js` for operations, jobs and presence without
conversations, and `browser.js` for the browser helpers. Each has a `.classic.js` version
for pages that load ordinary script tags.

Run this command from the root of a checkout of the published revision. It prints the classic
script tags and optional module preload hints, with SHA-384 hashes of the committed files.

```bash
node src/client/scripts/cdn.mjs --html
```

For offline use, serve the selected files from this directory. Keep the hashes in
[integrity.json](integrity.json) with their scripts. The npm package has the same files with versioned
names in `dist/web`. The files in its `dist` folder include a source map reference and have different hashes.

## Update the files

After changing the client or its version, run these commands from the repository root.

```bash
cd src/client
npm ci
npm run build
node scripts/cdn.mjs --write
node scripts/cdn.mjs --check
```

Commit the generated scripts and manifest alongside the source change. Edit the
[TypeScript source](../src/client/src) and leave these generated files to the build.
