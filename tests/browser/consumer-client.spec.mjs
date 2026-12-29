import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { stageClient } from './consumer-client.mjs';
import { expect, test } from './playwright.mjs';

test('consumer packages ignore a previous build and leave it available to parallel suites', async () => {
  const folder = await mkdtemp(path.join(tmpdir(), 'pq-client-stage-'));
  try {
    const checkout = await stageClient(path.resolve(import.meta.dirname, '../..'), folder);
    await mkdir(path.join(checkout, 'dist/types'), { recursive: true });
    const previous = path.join(checkout, 'dist/types/index.d.ts');
    await writeFile(previous, 'stale');
    const client = await stageClient(folder, path.join(folder, 'worker'));
    await expect(readFile(path.join(client, 'dist/types/index.d.ts'))).rejects.toMatchObject({ code: 'ENOENT' });
    expect(await readFile(previous, 'utf8')).toBe('stale');
    for (const input of ['src/index.ts', 'testing/index.ts', 'tsconfig.testing.json', '../../cdn/integrity.json']) {
      expect(await readFile(path.join(client, input), 'utf8')).toBe(await readFile(path.join(checkout, input), 'utf8'));
    }
  } finally {
    await rm(folder, { recursive: true, force: true });
  }
});
