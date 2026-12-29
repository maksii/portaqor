import { cp, symlink } from 'node:fs/promises';
import { join } from 'node:path';

// Other browser suites can be serving dist, and a previous build can have the same version.
// Build and pack only the current inputs in this worker's folder. Reuse npm ci's dependencies.
export async function stageClient(root, folder) {
  const source = join(root, 'src/client');
  const client = join(folder, 'src/client');
  for (const name of ['package.json', 'LICENSE', 'README.md', 'tsconfig.json', 'tsconfig.types.json', 'tsconfig.testing.json', 'src', 'testing', 'scripts', 'tests', 'playwright.config.ts']) {
    await cp(join(source, name), join(client, name), { recursive: true });
  }
  await cp(join(root, 'cdn/integrity.json'), join(folder, 'cdn/integrity.json'));
  await cp(join(root, 'samples/browser'), join(folder, 'samples/browser'), { recursive: true });
  await symlink(join(source, 'node_modules'), join(client, 'node_modules'), 'junction');
  return client;
}
