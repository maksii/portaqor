import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { parseFragment, serializeOuter, type DefaultTreeAdapterTypes as Html } from 'parse5';

function elements(parent: Html.ParentNode): Html.Element[] {
  return parent.childNodes.flatMap(child => ('tagName' in child ? [child, ...elements(child)] : []));
}

const attr = (node: Html.Element, name: string) => node.attrs.find(attribute => attribute.name === name)?.value;
const isControl = (node: Html.Element) => ['input', 'select', 'textarea', 'progress'].includes(node.tagName);

// Parse each example in isolation. Script bodies and comments are text, never controls or labels.
function nameless(html: string) {
  const nodes = elements(parseFragment(html));
  const controls = nodes.filter(isControl);
  const labelled = new Set(nodes.filter(node => node.tagName === 'label').map(label => {
    const target = attr(label, 'for');
    return target === undefined ? elements(label).find(isControl) : controls.find(control => attr(control, 'id') === target);
  }));
  return controls.filter(control =>
    !labelled.has(control) &&
    !['aria-label', 'aria-labelledby', 'title'].some(name => attr(control, name)?.trim()) &&
    !(control.tagName === 'input' && ['hidden', 'submit', 'button'].includes(attr(control, 'type')?.toLowerCase() ?? '')),
  ).map(control => serializeOuter(control));
}

// The examples are copied into portal pages as they stand.
test('every control of the examples in the README has a name for a screen reader', () => {
  const readme = readFileSync(new URL('../../README.md', import.meta.url), 'utf8');
  const examples = [...readme.matchAll(/^```html\r?\n(.*?)^```/gms)].map(match => match[1]!);
  assert.ok(examples.length > 0);
  assert.deepEqual(examples.flatMap(nameless), []);
});

test('script and comment text cannot add controls or label a real control', () => {
  assert.deepEqual(nameless('<SCRIPT>const field = "<input>"</SCRIPT ><!--<select>-->'), []);
  assert.equal(nameless(`<script>'<label for="a">'</script ><INPUT id=a>`).length, 1);
  assert.equal(nameless('<label for="other">A<input></label>').length, 1);
  assert.deepEqual(nameless('<label class="note" for="a">A</label><textarea id=a></textarea>'), []);
});
