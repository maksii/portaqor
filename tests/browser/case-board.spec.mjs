import { fileURLToPath } from 'node:url';
import { test, expect } from './playwright.mjs';

// Exercise the sample with a delayed job commit, independent of the worker's actual speed.
test('the board waits for a pending start, stops retrying on forget or unmount and never resubmits @every-browser', async ({ page }) => {
  await page.clock.install({ time: new Date('2026-01-01T08:00:00Z') });
  await page.clock.pauseAt(new Date('2026-01-01T09:00:00Z'));
  await page.addScriptTag({ path: fileURLToPath(new URL('../../samples/browser/case-board.js', import.meta.url)) });
  await page.evaluate(() => {
    window.lookups = window.starts = window.forgotten = 0;
    window.mountBoard = () => {
      const board = document.createElement('portaqor-case-board');
      board.dataset.caseId = 'ABCDEF01-1234-1234-1234-1234567890AB';
      document.body.replaceChildren(board);
      board.connect({
        mount(topics, handlers) {
          const controller = new AbortController();
          window.pauseBoard = () => handlers.onMode('paused');
          window.refreshBoard = () => handlers.onData({ row: {}, presence: {}, board: { items: [] } });
          queueMicrotask(window.refreshBoard);
          return { signal: controller.signal, once: (_, work) => work(controller.signal), close: () => controller.abort() };
        },
        async resumeJob(slot, onPending) {
          if (++window.lookups !== 3) return onPending?.();
          return { finished: async report => report({ state: 'succeeded' }) };
        },
        async startJob() { window.starts++; },
        forgetJob() { window.forgotten++; },
      });
    };
    window.mountBoard();
  });
  const start = page.getByRole('button', { name: 'Run checks' });
  const forget = page.getByRole('button', { name: 'Forget pending checks' });
  const counts = () => page.evaluate(() => [window.lookups, window.starts, window.forgotten]);
  await expect(start).toBeDisabled({ timeout: 1000 });
  await expect(forget).toBeVisible();
  await page.evaluate(() => window.pauseBoard());
  await page.clock.fastForward(10_000);
  expect(await counts()).toEqual([1, 0, 0]);
  await page.evaluate(() => window.refreshBoard());
  await expect(start).toBeDisabled();
  expect(await counts()).toEqual([2, 0, 0]);
  await page.clock.fastForward(2000);
  await expect(page.getByText('Checks: succeeded')).toBeVisible();
  await expect(start).toBeEnabled();
  await expect(forget).toBeHidden();
  await page.evaluate(() => window.mountBoard());
  let attempts = 4;
  for (const delay of [1000, 2000, 4000, 8000, 16000, 30000, 30000]) {
    await page.clock.fastForward(delay - 1);
    expect(await counts()).toEqual([attempts++, 0, 0]);
    await page.clock.fastForward(1);
  }
  expect(await counts()).toEqual([11, 0, 0]);
  await forget.click();
  await expect(start).toBeEnabled();
  await page.clock.fastForward(60_000);
  expect(await counts()).toEqual([11, 0, 1]);
  await page.evaluate(() => window.mountBoard());
  await expect(forget).toBeVisible();
  await page.evaluate(() => document.body.replaceChildren());
  await page.clock.fastForward(60_000);
  expect(await counts()).toEqual([12, 0, 1]);
});

test('a refused comment rechecks case access before showing a draft again @every-browser', async ({ page }) => {
  await page.addScriptTag({ path: fileURLToPath(new URL('../../samples/browser/case-board.js', import.meta.url)) });
  await page.evaluate(() => {
    const board = document.createElement('portaqor-case-board');
    board.dataset.caseId = 'ABCDEF01-1234-1234-1234-1234567890AB';
    document.body.append(board);
    window.reads = 0;
    board.connect({
      mount(topics, handlers) {
        const controller = new AbortController();
        window.confirmRead = () => handlers.read(controller.signal).then(handlers.onData);
        window.beginRead = () => {
          const earlier = handlers.read(controller.signal);
          window.finishRead = () => earlier.then(handlers.onData);
        };
        window.refuseRead = () => handlers.onError({ code: 'denied' });
        queueMicrotask(window.confirmRead);
        return {
          signal: controller.signal, once: (_, work) => work(controller.signal), close: () => controller.abort(),
          refresh: () => window.reads++,
        };
      },
      async resumeJob() {},
      async run(name) {
        if (name === 'case.comment') throw Object.assign(new Error(), { code: 'denied' });
        if (name === 'case.read') return { smp_title: 'My case' };
        if (name === 'case.comments') return { items: [] };
        return {};
      },
    });
  });
  const draft = page.getByLabel('Comment');
  await draft.fill('Private draft');
  for (const reads of [1, 2]) {
    await page.evaluate(() => window.beginRead());
    await page.getByRole('button', { name: 'Post' }).click();
    expect(await page.evaluate(() => window.reads)).toBe(reads);
    // A read started before the refusal cannot confirm current access.
    await page.evaluate(() => window.finishRead());
    await expect(draft).toBeDisabled();
    await expect(draft).toHaveValue('');
    await expect(page.getByRole('heading')).toBeEmpty();
    if (reads === 1) {
      await page.evaluate(() => window.confirmRead());
      await expect(draft).toHaveValue('Private draft');
      await expect(draft).toBeEnabled();
    } else {
      await page.evaluate(() => window.refuseRead());
      await expect(page.locator('portaqor-case-board')).toHaveText('Board closed.');
    }
  }
});
