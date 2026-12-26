// Layout checks shared by the portal and staff browsers. Check geometry and capture all six sizes.
// The two wider variants of the same layouts need no repeat of the accessibility scan.
export const widths = [1440, 1280, 768, 390, 360, 320];
export const scanWidths = new Set([1280, 768, 360, 320]);

/** Runs in the page. A hidden overflow on a panel must not hide an offscreen button from this check. */
export function reflow() {
  const overflow = Math.max(document.documentElement.scrollWidth - innerWidth,
    ...[...document.querySelectorAll('dialog[open], .scroll')].map(element => element.scrollWidth - element.clientWidth));
  const clipped = [...document.querySelectorAll('a[href]:not([href="#main"]), button, input, textarea, select, summary')]
    .filter(element => {
      const box = element.getBoundingClientRect();
      return box.width && (box.left < -1 || box.right > innerWidth + 1);
    });
  if (overflow > 0 || clipped.length)
    return `${overflow} px of overflow, offscreen controls: ${clipped.slice(0, 3).map(element => element.tagName + '#' + element.id).join(', ')}`;
}

/** Reflow of a 1280 x 1024 screen at 400% zoom. Check the keyboard with system colours and no motion. */
export async function highContrast(page) {
  await page.setViewportSize({ width: 320, height: 256 });
  await page.emulateMedia({ forcedColors: 'active', reducedMotion: 'reduce' });
  if (!await page.evaluate(() => matchMedia('(forced-colors: active) and (prefers-reduced-motion: reduce)').matches))
    throw new Error('The browser did not apply forced colours and reduced motion.');
  const problem = await page.evaluate(reflow);
  if (problem) throw new Error(problem);
}

/** A Tab stop needs a visible outline, and must not sit behind a sticky header or dialog footer. */
export async function tab(page, target) {
  await page.keyboard.press('Tab');
  const problem = await target.evaluate(element => {
    if (!element.matches(':focus-visible')) return 'did not receive keyboard focus';
    const style = getComputedStyle(element);
    if (parseFloat(style.outlineWidth) < 1 || style.outlineColor === 'rgba(0, 0, 0, 0)') return 'has no visible outline';
    const box = element.getBoundingClientRect();
    if (!element.contains(document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2))) return 'is obscured';
  });
  if (problem) throw new Error(`${target} ${problem}`);
}

export async function skipNavigation(page) {
  await tab(page, page.locator('a[href="#main"]'));
  await page.keyboard.press('Enter');
  await page.locator('main:focus').waitFor();
}
