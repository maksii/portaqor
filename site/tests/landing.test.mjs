import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { landing } from '../lib/landing.mjs';

test('the home page distinguishes stable, candidate, prerelease and unreleased documentation', () => {
  for (const [version, released, label] of [
    ['2.0.0', true, 'Version'],
    ['2.0.0-rc.2', true, 'Release candidate'],
    ['2.0.0-preview.1', true, 'Prerelease'],
    ['2.0.0', false, 'In development'],
    ['2.0.0-rc.2', false, 'In development'],
  ]) {
    const marker = `<!--version-->${version}<!--/-->`;
    const home = readFileSync(new URL('../../docs/README.md', import.meta.url), 'utf8')
      .replace(/<!--version-->[^<]+<!--\/-->/, marker);
    assert.ok(landing(home, { version, released }).includes(`${label} ${marker}`));
  }
});

test('the landing page links each integration to its setup or working sample', () => {
  const home = readFileSync(new URL('../../docs/README.md', import.meta.url), 'utf8');
  const links = new Map([...home.matchAll(/\[([^\]]+)\]\(([^)]+)\)/g)].map(([, text, url]) => [url, text]));
  for (const [url, name] of [
    ['guides/implicit-grant.md', /OAuth 2\.0 implicit grant flow/],
    ['guides/browser-integration.md#plain-power-pages', /Power Pages/],
    ['guides/browser-integration.md#typed-javascript-apps', /single-page apps/i],
    ['guides/browser-integration.md#power-apps-code-apps', /code apps/i],
    ['../samples/power-platform/model-driven/README.md', /model-driven/i],
    ['../samples/power-platform/canvas/README.md', /canvas/i],
    ['../samples/DataversePlugin/README.md', /Dataverse plug-ins/i],
    ['guides/integrations.md#power-automate', /Power Automate/],
    ['guides/implicit-grant.md#call-an-external-service', /external APIs/i],
    ['guides/operations.md#read-the-dashboard', /dashboard/i],
  ]) assert.match(links.get(url) ?? '', name, url);
});

test('the homepage and sharing card use the same diagram for two-way calls and outgoing notifications', () => {
  const read = file => readFileSync(new URL(file, import.meta.url), 'utf8');
  const diagram = read('../../docs/README.md').match(/!\[[^\]]*\]\((images\/[^)]+\.svg)\)/)[1];
  assert.ok(read('../social.html').includes(`src="../docs/${diagram}"`));
  const svg = read('../../docs/' + diagram);
  const routes = svg.match(/<g id="exchange">([^]*?)<\/g>/)?.[1] ?? '';
  assert.equal(routes.match(/<path\b/g)?.length, 4);
  assert.match(svg, /<marker\b[^>]*orient="auto-start-reverse"/);
  const outgoing = svg.match(/<g [^>]*marker-end="url\(#arrow\)"[^>]*>([^]*?)<\/g>/)?.[1] ?? '';
  assert.match(outgoing, /<use href="#exchange" marker-start="url\(#arrow\)"/);
  assert.match(outgoing, /<use href="#delivery"\s*\/>/);
});
