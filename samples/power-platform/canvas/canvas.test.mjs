import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { tables } from '../../environment/mirage/model.mjs';

// These are source contracts. They don't run Power Apps or a Dataverse environment.
const formula = name => readFileSync(new URL(name + '.fx', import.meta.url), 'utf8').replace(/\s+/g, '');
const plugin = readFileSync(new URL('../../DataversePlugin/OrderReview.cs', import.meta.url), 'utf8');
const direct = formula('Submit');
const flow = formula('SubmitViaFlow');

test('only Prepare creates a request ID, with a way to restore a previous ID', () => {
  const prepare = formula('Prepare');
  assert.ok(prepare.includes('GUID(TrimEnds(OrderInput.Text))'));
  assert.ok(prepare.includes('IsBlank(TrimEnds(RequestInput.Text)),GUID(),IfError(GUID(TrimEnds(RequestInput.Text))'));
  for (const submit of [direct, flow]) {
    assert.doesNotMatch(submit, /GUID\(|Set\(review(?:Request|Order)Id,|User\(|FirstError/i);
    assert.ok(submit.startsWith('If(!reviewBusy&&!IsBlank(reviewRequestId)&&IsBlank(reviewReference),'));
  }
});

test('both buttons send only the prepared pair and consume the same receipt', () => {
  const name = plugin.match(/MessageName: "([^"]+)", Mode: 0/)[1];
  const parameters = [...plugin.matchAll(/Parameter\(context, "([^"]+)"\)/g)].map(match => match[1]);
  const output = plugin.match(/OutputParameters\["([^"]+)"\]/)[1];
  assert.deepEqual(parameters, ['OrderId', 'RequestId']);
  const action = `Environment.${name}({OrderId:reviewOrderId,RequestId:reviewRequestId}).${output}`;
  const run = 'SubmitReview.Run(Text(reviewOrderId),Text(reviewRequestId)).reference';
  assert.ok(direct.includes('IfError(Text(' + action + '),"")'));
  assert.equal(direct.replace(action, run), flow);
  const pattern = direct.match(/IsMatch\(receipt,"([^"]+)"\)/)[1];
  const receipt = new RegExp('^' + pattern + '$');
  assert.match('4HK9-VTZ2', receipt);
  for (const invalid of ['', 'No response', '<error>', 'ABCD-EFGI']) assert.doesNotMatch(invalid, receipt);
});

test('the Dataverse function inserts only the sample order number and invokes no nested action', () => {
  const create = formula('CreateOrder');
  const column = tables.smp_Order.name.toLowerCase();
  assert.deepEqual(tables.smp_Order.keys.smp_OrderNumberKey, [column]);
  assert.ok(create.includes('Collect(smp_order,{' + column + ':numberToCreate})'));
  assert.doesNotMatch(create, /Defaults\(|Environment\.|User\(/i);
});
