import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { landing } from '../lib/landing.mjs';

test('the home page distinguishes stable, candidate, prerelease and unreleased documentation', () => {
  for (const [version, released, label] of [
    ['2.0.0', true, 'Version'],
    ['2.0.0-rc.2', true, 'Release candidate'],
    ['2.0.0-preview.1', true, 'Prerelease'],
    ['2.0.0', false, 'In development'],
    ['2.0.0-rc.2', false, 'In development'],
  ]) {
    const marker = `<!--version-->${version}<!--/-->`;
    const home = readFileSync(new URL('../../docs/README.md', import.meta.url), 'utf8')
      .replace(/<!--version-->[^<]+<!--\/-->/, marker);
    assert.ok(landing(home, { version, released }).includes(`${label} ${marker}`));
  }
});
