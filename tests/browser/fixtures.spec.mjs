import { loadRows } from '../../samples/environment/tools.mjs';
import { expect, test } from './playwright.mjs';

test('fixture import starts over with current rows only for a Mirage state conflict', async () => {
  const request = globalThis.fetch;
  const submitted = [];
  let generation = 0, conflict = 'StateConflict';
  globalThis.fetch = async (url, options) => {
    if (url.endsWith('/status')) return Response.json({ csrf: 'sample' });
    if (url.endsWith('/state/export')) return Response.json({ tables: { item: [{ itemid: 1, generation: ++generation }] } });
    if (!url.endsWith('/state/import')) throw new Error('Unexpected request.');
    submitted.push(JSON.parse(options.body).tables.item);
    if (generation === 2) return Response.json({});
    return Response.json({ error: { code: conflict } }, { status: 409 });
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
