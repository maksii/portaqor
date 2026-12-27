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

test('the Create button passes the selected account ID without a user ID or account number', () => {
  const button = formula('CreateForAccount');
  assert.ok(button.includes('If(IsBlank(AccountPicker.Selected.accountid),"",IfError('));
  assert.ok(button.includes('Environment.smp_CreateOrder({OrderNumber:NumberInput.Text,AccountGuid:Text(AccountPicker.Selected.accountid)}).CreatedNumber'));
  assert.doesNotMatch(button, /User\(|accountnumber/i);
});

test('the Dataverse function resolves an account GUID before writing the order and invokes no nested action', () => {
  const create = formula('CreateOrder');
  const column = tables.smp_Order.name.toLowerCase();
  assert.deepEqual(tables.smp_Order.keys.smp_OrderNumberKey, [column]);
  assert.equal(tables.smp_Order.columns.smp_AccountId.target, 'account');
  assert.equal(tables.smp_Order.columns.smp_AccountId.relationship, 'smp_account_smp_order');
  assert.ok(create.includes('accountKey:IfError(GUID(TrimEnds(AccountGuid)),Blank())'));
  assert.ok(create.includes('IsBlank(accountKey)||accountKey=GUID("00000000-0000-0000-0000-000000000000")'));
  assert.ok(create.includes('parentAccount:IfError(LookUp(Accounts,accountid=accountKey),Blank())'));
  const insert = 'Collect(smp_order,{' + column + ':numberToCreate,smp_accountid:parentAccount})';
  assert.equal(create.match(/Collect\(/g)?.length, 1);
  assert.ok(create.includes('If(IsBlank(parentAccount.accountid),{CreatedNumber:""},IfError(' + insert + ',{CreatedNumber:""},{CreatedNumber:numberToCreate})'));
  assert.doesNotMatch(create, /Defaults\(|Environment\.|User\(|accountnumber/i);
});
