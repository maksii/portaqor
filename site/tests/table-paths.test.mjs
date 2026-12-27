import assert from 'node:assert/strict';
import { test } from 'node:test';
import { createMarkdownRenderer } from 'vitepress';
import config from '../.vitepress/config.mjs';

test('table paths can wrap after a slash without inserting text or changing other code', async () => {
  const md = await createMarkdownRenderer(process.cwd(), config.markdown);
  const html = md.render([
    '| Route | Value |',
    '| --- | --- |',
    '| `/health/dependencies` | `https://api.example.com/admin/signin-oidc?a=1&b=2` |',
    '| `Authorization` | `AccountId/ContactId` |',
    '| Port | `http://127.0.0.1:8101` |',
    '',
    'Outside the table: `/health/dependencies`.',
    '',
    '```text',
    '/health/dependencies',
    '```',
  ].join('\n'));
  assert.ok(html.includes('<code>/health/<wbr>dependencies</code>'));
  assert.ok(html.includes('<code>https://api.example.com/<wbr>admin/<wbr>signin-oidc?a=1&amp;b=2</code>'));
  assert.ok(html.includes('<code>http://127.0.0.1:<wbr>8101</code>'));
  assert.equal(html.split('<wbr>').length - 1, 4);
  assert.ok(html.includes('<code>AccountId/ContactId</code>'));
  assert.ok(html.includes('Outside the table: <code>/health/dependencies</code>'));
});
