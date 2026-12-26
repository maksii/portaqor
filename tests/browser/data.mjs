// Reading Dataverse as the test setup, and names that no other run has used.
import { randomBytes } from 'node:crypto';
import { dataverse } from '../../samples/environment/tools.mjs';

export { dataverse };

export async function rows(path, organization = 'main') {
  const response = await dataverse('setup', path, { organization });
  const body = await response.json();
  if (!response.ok) throw new Error(`${path} answered ${response.status}: ${JSON.stringify(body).slice(0, 300)}`);
  return body.value;
}

export async function update(path, body, organization = 'main') {
  const response = await dataverse('setup', path, { organization, method: 'PATCH', body });
  if (!response.ok) throw new Error(`PATCH ${path} answered ${response.status}: ${(await response.text()).slice(0, 300)}`);
}

export const unique = () => randomBytes(4).toString('hex');
/** A number of an order: at most 20 characters. */
export const orderNumber = () => `B-${unique()}`;
export const ordersWith = (numbers) => rows('smp_orders?$select=smp_number,smp_total,_smp_accountid_value&$filter='
  + numbers.map((number) => `smp_number eq '${number}'`).join(' or '));
