// run.mjs sets what this needs. One worker: the tests change the same system. ComposeTests runs a few specs inside the offline
// system instead, with PORTAQOR_TESTS_LOCAL set: then the browser runs where the tests run.
import path from 'node:path';
import { defineConfig, devices } from './playwright.mjs';

const ports = process.env.SAMPLE_PORTS ?? '86';
const local = process.env.PORTAQOR_TESTS_LOCAL === '1';
const server = (offset) => (local ? {} : { connectOptions: { wsEndpoint: `ws://127.0.0.1:${ports}${offset}/` } });
/** The main flows run in every browser, the rest in Chromium, which shows the most of what a test can see. */
const everywhere = /@every-browser/;
const project = (name, device, offset = 40, options = {}) => ({
  name, grep: name === 'chromium' ? undefined : everywhere,
  use: { ...devices[device], ...server(offset), ...options },
});

export default defineConfig({
  testDir: import.meta.dirname,
  testMatch: '*.spec.mjs',
  // One folder for each system: Playwright empties it at its start, and two runs can go side by side.
  outputDir: local ? '/tmp/results' : path.join(import.meta.dirname, '../../artifacts/browser', `results-${ports}`),
  workers: 1,
  forbidOnly: true,
  retries: 0,
  timeout: 120_000,
  expect: { timeout: 20_000 },
  // What a failed test did, call by call. It holds tokens of the invented people, and stays in the ignored artifacts folder.
  use: { trace: 'retain-on-failure' },
  reporter: 'list',
  projects: [
    project('chromium', 'Desktop Chrome'),
    project('firefox', 'Desktop Firefox'),
    project('webkit', 'Desktop Safari'),
    // The branded browsers, from the image of branded.Dockerfile.
    ...(process.env.PORTAQOR_TESTS_BRANDED
      ? [project('chrome', 'Desktop Chrome', 41, { channel: 'chrome' }), project('msedge', 'Desktop Edge', 41, { channel: 'msedge' })]
      : []),
  ],
});
