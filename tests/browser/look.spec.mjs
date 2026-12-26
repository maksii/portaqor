// Every page of the sample in light and dark and on a narrow screen. The screenshots in artifacts/browser/shots are for people.
import path from 'node:path';
import { caseId } from '../../samples/environment/mirage/model.mjs';
import { expect, openCase, orderNumberFile, portals, scan, startImport, test } from './pw.mjs';

const shots = path.join(import.meta.dirname, '../../artifacts/browser/shots');
const widths = [1280, 360];

/** No page scrolls sideways, and the accessibility scan finds nothing, whatever the colours and the width. */
async function look(page, name) {
  const wrong = [];
  for (const colorScheme of ['light', 'dark'])
    for (const width of widths) {
      await page.emulateMedia({ colorScheme });
      await page.setViewportSize({ width, height: 800 });
      const overflow = await page.evaluate(() => {
        const inside = [...document.querySelectorAll('dialog[open]')].map((dialog) => dialog.scrollWidth - dialog.clientWidth);
        return Math.max(document.documentElement.scrollWidth - innerWidth, ...inside);
      });
      if (overflow > 0) wrong.push(`${name} at ${width} px is ${overflow} px too wide`);
      // The page follows the colours that the reader has chosen: dark is dark.
      // A page without a background of its own reports a transparent one, which tells nothing about what the reader sees.
      const background = await page.evaluate(() => getComputedStyle(document.documentElement).backgroundColor);
      const [red, green, blue, alpha = 1] = background.match(/[\d.]+/g).map(Number);
      if (alpha !== 1 || [red, green, blue].every((part) => part < 80) !== (colorScheme === 'dark'))
        wrong.push(`${name} in ${colorScheme} has the background ${background}`);
      await page.screenshot({ path: path.join(shots, `${name}-${colorScheme}-${width}.png`), fullPage: true });
      wrong.push(...(await scan(page)).map((violation) => `${name} ${colorScheme} ${width}: ${violation}`));
    }
  expect.soft(wrong).toEqual([]);
}

test('the pages of a signed-out visitor', async ({ open }) => {
  for (const address of ['/cases', '/orders', '/status', `/case-notes?id=${caseId(1)}`]) {
    const page = await open(null, address);
    await look(page, `signed-out-${address.split('?')[0].slice(1)}`);
  }
});

test('the pages of a signed-in visitor, with a case, an import and the notes', async ({ open }) => {
  const page = await open('ada');
  await expect(page.locator('#cases tr').first()).toBeVisible();
  await look(page, 'cases');
  const dialog = await openCase(page, 'C-1001');
  await expect(dialog.locator('#files li').first()).toBeVisible();
  await expect(dialog.locator('#comments li').first()).toBeVisible();
  await look(page, 'case');
  await dialog.getByRole('link', { name: 'Notes of this case on the portal' }).click();
  await expect(page.getByRole('heading', { level: 1 })).toHaveText('Notes of case C-1001');
  await look(page, 'case-notes');

  await page.goto(`${portals.customers}/orders`);
  const waiting = await startImport(page, 'orders.csv', orderNumberFile().buffer);
  await expect(waiting.locator('.state')).toHaveText('Waiting for approval');
  await look(page, 'orders');
  const approver = await open('bram', await waiting.getByRole('link', { name: 'Link for that person' }).getAttribute('href'));
  await expect(approver.locator('#jobs li').getByRole('button', { name: 'Approve' })).toBeVisible();
  await look(approver, 'approval');
  await waiting.getByRole('button', { name: 'Stop' }).click();

  await page.goto(`${portals.customers}/status`);
  await look(page, 'status');
});
