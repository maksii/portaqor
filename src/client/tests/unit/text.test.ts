import assert from 'node:assert/strict';
import { test } from 'node:test';
import { fileName } from '../../src/files.ts';
import { EventParser } from '../../src/sse.ts';

test('file names lose folders, control characters and tricks', () => {
  const cases: [string, string][] = [
    ['', 'download'],
    ['attachment', 'download'],
    ['attachment; filename=report.pdf', 'report.pdf'],
    ['attachment; filename="a b.txt"; filename*=UTF-8\'\'%C3%BCber.txt', 'über.txt'],
    ["attachment; filename=plain.txt; filename*=UTF-8''%ff", 'plain.txt'],
    ['attachment; filename="say \\"hi\\".txt"', 'say _hi_.txt'],
    ["attachment; filename*=UTF-8''..%2F..%2Fetc%2Fpasswd", '_.._etc_passwd'],
    ["attachment; filename*=UTF-8''..", 'download'],
    ["attachment; filename*=UTF-8''a%0D%0Ab%00.txt", 'a__b_.txt'],
    ["attachment; filename*=UTF-8''invoice%E2%80%AEfdp.exe", 'invoice_fdp.exe'],
    [`attachment; filename="${'x'.repeat(300)}"`, 'x'.repeat(200)],
  ];
  for (const [disposition, expected] of cases) {
    assert.equal(fileName(disposition), expected);
  }
});

test('events are found wherever the text is cut', () => {
  const text = ': alive\n\nevent: a\nid: 1\ndata: {"x":\ndata: 1}\n\nid: 2\n\ndata\n\nevent:b\rdata:  two\r\rretry: 5\r\ndata: c\r\n\r\n.';
  const expected = [
    { id: '1', event: 'a', data: '{"x":\n1}' },
    { id: undefined, event: '', data: '' },
    { id: undefined, event: 'b', data: ' two' },
    { id: undefined, event: '', data: 'c' },
  ];
  for (let cut = 0; cut <= text.length; cut++) {
    const parser = new EventParser();
    assert.deepEqual([...parser.push(text.slice(0, cut)), ...parser.push(text.slice(cut))], expected, `cut at ${cut}`);
  }
});

test('a carriage return ends an event without waiting for more bytes', () => {
  const parser = new EventParser();
  assert.deepEqual(parser.push('event: ready\rdata: {}\r\r'), [{ event: 'ready', data: '{}', id: undefined }]);
  assert.deepEqual(parser.push('\ndata: 1\r'), []);
  assert.deepEqual(parser.push('\ndata: 2\r\r'), [{ event: '', data: '1\n2', id: undefined }]);
});

test('a long fragmented event survives one-character chunks, empty chunks and split line endings', () => {
  const parser = new EventParser();
  const data = '☀️'.repeat(4096);
  const text = 'id: 42\r\nevent: message\rdata: ' + data + '\r\ndata: next\n\n';
  const events = [];
  for (const piece of text) {
    events.push(...parser.push(piece), ...parser.push(''));
  }
  assert.deepEqual(events, [{ id: '42', event: 'message', data: data + '\nnext' }]);
});
