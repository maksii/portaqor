import { defineConfig, devices } from '@playwright/test';

// This test pairs the Chromium fixture with a second browser it launches itself.
const crossEngine = '**/cross-engine.spec.ts';

export default defineConfig({
  testDir: 'tests/browser',
  outputDir: 'artifacts/playwright',
  fullyParallel: true,
  workers: 3,
  forbidOnly: true,
  retries: 0,
  timeout: 30_000,
  reporter: 'list',
  projects: [
    { name: 'chromium', use: devices['Desktop Chrome'] },
    { name: 'firefox', use: devices['Desktop Firefox'], testIgnore: crossEngine },
    { name: 'webkit', use: devices['Desktop Safari'], testIgnore: crossEngine },
  ],
});
