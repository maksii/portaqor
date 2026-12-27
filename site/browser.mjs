// Optional check of the production files. Reuse the Playwright version of the browser client.
import assert from 'node:assert/strict';
import { readdirSync } from 'node:fs';
import { createRequire } from 'node:module';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { tab } from '../tests/browser/reflow.mjs';
import { pages, pageUrl, website } from './pages.mjs';

const { chromium } = createRequire(new URL('../src/client/package.json', import.meta.url))('playwright');
const dist = fileURLToPath(new URL('../artifacts/site', import.meta.url));
const files = new Set(readdirSync(dist, { recursive: true }).map(name => name.replaceAll('\\', '/')));
const local = 'https://site.example.test' + website.pathname;
const axe = process.env.PORTAQOR_TESTS_AXE;

async function check(page, label) {
  const layout = await page.evaluate(() => {
    const bar = document.querySelector('.VPNavBar .content-body');
    // A table can fit the page by breaking even short words across several lines.
    const tables = [...document.querySelectorAll('main table')];
    const split = [], missingLabels = [];
    const range = document.createRange();
    for (const table of tables) {
      const headers = table.rows[0].cells;
      if (headers.length > 3 && innerWidth <= 640) {
        for (const cell of table.querySelectorAll('tbody td')) {
          const label = headers[cell.cellIndex].textContent;
          if (cell.dataset.label !== label || getComputedStyle(cell, '::before').content === 'none') missingLabels.push(label);
        }
      }
      // A path may span text nodes. Short endpoints should still fit on one line.
      for (const code of table.querySelectorAll('td code')) {
        const value = code.textContent;
        if (['/health/live', '/health/ready'].includes(value) || (innerWidth > 640 && value === '/health/dependencies')) {
          range.selectNodeContents(code);
          if (new Set([...range.getClientRects()].filter(r => r.width).map(r => r.top)).size > 1) split.push(value);
        }
      }
      const text = document.createTreeWalker(table, NodeFilter.SHOW_TEXT);
      for (let node; (node = text.nextNode());) {
        const code = node.parentElement.closest('code');
        const path = code?.querySelector('wbr');
        if (code && !path && node.data.length > 8 && !['Authorization', 'order.changed'].includes(node.data)) continue;
        const words = path ? /[\w.]+/g : code ? /^\S+$/g : /[A-Za-z]{3,}/g;
        for (const match of node.data.matchAll(words)) {
          range.setStart(node, match.index);
          range.setEnd(node, match.index + match[0].length);
          if (range.getClientRects().length > 1) split.push(match[0]);
        }
      }
    }
    return {
      overflow: document.documentElement.scrollWidth - innerWidth,
      brokenImages: [...document.querySelectorAll('main img')].filter(img => img.complete && !img.naturalWidth).map(img => img.src),
      wideTable: tables.some(table => table.scrollWidth > table.clientWidth),
      split, missingLabels,
      clipped: [...bar.children].some(child => {
        const { left, right } = child.getBoundingClientRect();
        return left < -1 || right > innerWidth + 1;
      }),
      prefetched: document.querySelectorAll('link[rel=prefetch]').length,
    };
  });
  assert.deepEqual(layout, { overflow: 0, brokenImages: [], wideTable: false, split: [], missingLabels: [], clipped: false, prefetched: 0 }, label);
  if (!axe) return;
  if (!await page.evaluate(() => !!window.axe)) await page.addScriptTag({ path: path.join(axe, 'axe.min.js') });
  const issues = await page.evaluate(async () => (await window.axe.run()).violations.map(v => [v.id, v.nodes.map(n => n.target)]));
  assert.deepEqual(issues, [], label);
}

async function search(page, label) {
  await tab(page, page.locator('a[href="#VPContent"]'));
  await page.keyboard.press('Enter');
  await page.locator('#VPContent:focus').waitFor();
  const button = page.getByRole('button', { name: 'Search', exact: true });
  const field = page.getByRole('dialog').getByRole('combobox');
  await button.focus();
  await page.keyboard.press('Enter');
  await page.locator('[role="combobox"]:focus').waitFor();
  await check(page, label + ' search dialog');
  await page.keyboard.press('Escape');
  await page.locator('#local-search button:focus').waitFor();
  const link = page.locator('main a[href$="/try.html"]').first();
  await link.focus();
  await page.keyboard.press('Control+k');
  await page.locator('[role="combobox"]:focus').waitFor();
  await page.keyboard.press('Escape');
  await page.locator('main a[href$="/try.html"]:focus').waitFor();
  for (const [query, route] of [['implicit grant', 'guides/implicit-grant'], ['Power Platform', 'guides/power-platform']]) {
    await page.keyboard.press('Control+k');
    await field.fill(query);
    const selected = page.getByRole('option', { selected: true });
    await selected.waitFor();
    const url = pageUrl(route);
    assert.equal((await selected.getAttribute('href')).split('#')[0], new URL(url).pathname, label);
    await check(page, label + ' search results for ' + query);
    await page.keyboard.press('Enter');
    await page.waitForURL(local + route + '.html#*');
    await field.waitFor({ state: 'hidden' });
    await page.waitForFunction(() => !!document.getElementById(decodeURIComponent(location.hash.slice(1))));
    assert.equal(await page.locator('link[rel=canonical]').getAttribute('href'), url, label);
    assert.equal(await page.locator('meta[property="og:url"]').getAttribute('content'), url, label);
    assert.equal(await page.locator('meta[property="og:title"]').getAttribute('content'), pages.find(p => p.route === route).title, label);
    assert.doesNotMatch(await page.locator('meta[name=robots]').getAttribute('content'), /noindex|none/i, label);
  }
}

async function dashboard(page, label) {
  const preview = page.locator('.home-preview img');
  assert.equal(await preview.getAttribute('loading'), 'lazy', label);
  await preview.scrollIntoViewIfNeeded();
  await preview.evaluate(image => image.decode());
  const full = await page.locator('.home-preview a').getAttribute('href');
  assert.equal(full, website.pathname + 'images/overview-desktop.webp', label);
  await page.evaluate(() => window.scrollTo(0, 0));
}

async function integrationLinks(page, label) {
  const links = await page.locator('.home-guides strong a').evaluateAll(items => items.map(link => {
    const icon = getComputedStyle(link, '::after');
    return {
      label: link.textContent,
      visible: icon.content !== 'none' && parseFloat(icon.width) > 0,
      clipped: icon.maskImage !== 'none' && icon.clipPath !== 'none',
    };
  }));
  assert.deepEqual(links.filter(link => !link.visible || link.clipped), [], label);
}

// Inspect the built SVG directly. Two resting screenshots cannot detect a stalled dash offset.
async function checkFlow(page, url) {
  await page.goto(url);
  assert.equal(await page.evaluate(() => document.getAnimations().length), 0, 'reduced motion');
  await page.emulateMedia({ reducedMotion: 'no-preference' });
  const trails = await page.evaluate(() => document.getAnimations().map(animation => {
    animation.pause();
    const { duration, endTime } = animation.effect.getComputedTiming();
    const offsets = [0, .25, .5, .75].map(fraction => {
      animation.currentTime = duration * fraction;
      return parseFloat(getComputedStyle(animation.effect.target).strokeDashoffset);
    });
    return { offsets, endTime };
  }));
  assert.ok(trails.length > 0, 'expected flowing connections');
  for (const { offsets, endTime } of trails) {
    assert.ok(endTime <= 5000, 'motion should settle within five seconds');
    assert.ok(offsets.slice(1).every((offset, i) => offset < offsets[i]), 'the light must move along the path');
  }
}

const browser = await chromium.launch();
try {
  const errors = [];
  let checked = 0;
  let searches = 0;
  const tablet = ['index', 'guides/implicit-grant', 'guides/power-platform', 'guides/operations'];
  for (const [width, colorScheme, routes] of [
    // A non-overlay scrollbar can take 15 pixels out of a narrow desktop window.
    [305, 'light', ['index']], [753, 'dark', ['index']],
    [320, 'light'], [1440, 'dark'], [768, 'light', tablet], [820, 'dark', tablet], [320, 'dark'], [1440, 'light'],
    // At these widths the table changes layout and the sidebar first appears.
    [641, 'light', ['setup']], [960, 'dark', ['setup']],
  ]) {
    const page = await browser.newPage({ viewport: { width, height: 900 }, colorScheme, reducedMotion: 'reduce', serviceWorkers: 'block' });
    page.setDefaultTimeout(8000);
    page.on('pageerror', error => errors.push(error.message));
    // Serve only the generated files. Even an accidental third-party request cannot leave the browser.
    await page.route('**/*', route => {
      const url = route.request().url();
      const file = decodeURIComponent(url.slice(local.length)).replace(/(^|\/)$/, '$1index.html');
      if (url.startsWith(local) && files.has(file)) return route.fulfill({ path: path.join(dist, file) });
      errors.push('Unexpected request ' + url);
      return route.abort();
    });
    for (const { route } of pages) {
      if (routes && !routes.includes(route)) continue;
      const label = `${route} at ${width}px in ${colorScheme} mode`;
      const response = await page.goto(pageUrl(route).replace(website.href, local));
      assert.equal(response.status(), 200, label);
      await check(page, label);
      if (route === 'index') {
        await integrationLinks(page, label);
        await dashboard(page, label);
        const diagram = await page.locator('.home-figure img').evaluate(image => image.src);
        await search(page, label);
        if (width === 305) await checkFlow(page, diagram);
        searches += 2;
      }
      assert.deepEqual(errors, [], label);
      checked++;
    }
    await page.close();
  }
  console.log(`site: ${checked} page checks and ${searches} keyboard searches passed ${axe ? 'with axe' : 'without axe'}`);
} finally {
  await browser.close();
}
