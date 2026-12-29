import { loadRows } from '../../samples/environment/tools.mjs';
import { expect, test } from './playwright.mjs';

test('fixture import starts over with current rows only for a Mirage state conflict', async () => {
  const request = globalThis.fetch;
  const submitted = [];
  let generation = 0, conflict = 'StateConflict';
  globalThis.fetch = (url, options) => {
    expect(options.redirect).toBe('error');
    const { pathname } = new URL(url);
    if (pathname === '/_sim/api/status') return Promise.resolve(Response.json({ csrf: 'sample' }));
    if (pathname === '/_sim/api/state/export') {
      generation++;
      return Promise.resolve(Response.json({ tables: { item: [{ itemid: 1, generation }] } }));
    }
    expect(pathname).toBe('/_sim/api/state/import');
    expect(options.method).toBe('POST');
    expect(options.headers['x-sim-csrf']).toBe('sample');
    submitted.push(JSON.parse(options.body).tables.item);
    if (generation === 2) return Promise.resolve(Response.json({}));
    return Promise.resolve(Response.json({ error: { code: conflict } }, { status: 409 }));
  };
  try {
    await loadRows('item', [{ itemid: 2 }]);
    expect(submitted).toEqual([1, 2].map(generation => [{ itemid: 1, generation }, { itemid: 2, generation }]));
    conflict = 'DuplicateKey';
    await expect(loadRows('item', [{ itemid: 2 }])).rejects.toThrow(/DuplicateKey/);
    expect(generation).toBe(3);
  } finally {
    globalThis.fetch = request;
  }
});
