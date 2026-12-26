import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';

// The examples are copied into portal pages as they stand.
test('every control of the examples in the README has a name for a screen reader', () => {
  const readme = readFileSync(new URL('../../README.md', import.meta.url), 'utf8');
  const examples = [...readme.matchAll(/^```html\r?\n(.*?)^```/gms)].map(match => match[1]!.replace(/<script.*?<\/script>/gs, ''));
  const nameless = examples.flatMap(markup => {
    const labelled = markup.replace(/<label[\s>].*?<\/label>/gs, '');
    const controls = [...labelled.matchAll(/<(input|select|textarea|progress)\b[^>]*>/g)].map(match => match[0]);
    return controls.filter(
      control =>
        !/\s(aria-label|aria-labelledby|title)=|type="(hidden|submit|button)"/.test(control) &&
        !markup.includes(`<label for="${/\sid="([^"]+)"/.exec(control)?.[1]}"`),
    );
  });
  assert.ok(examples.length > 0);
  assert.deepEqual(nameless, []);
});
