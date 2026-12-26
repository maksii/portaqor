// Brings every row back to the state after the start: the quick way to separate tests. It compares the rows with those it
// has read at the start and writes only the differences, in one transaction, so that signed-in visitors, signing keys
// and mapped users stay as they are.
import { manyToMany, organizations, portals, tables } from './model.mjs';
import { changeSet, dataverse, fault, throttle } from '../tools.mjs';

// Parents before children: rows are created in this order and deleted in the opposite one.
// The tables of the enhanced data model, which an organization without such a site does not have.
const OF_ENHANCED_SITES = ['powerpagesite', 'powerpagecomponent', 'powerpagesusermapping'];
const TABLES = [
  'account', 'contact', 'adx_website', 'adx_sitesetting', 'adx_webrole', 'adx_entitypermission', ...OF_ENHANCED_SITES, 'smp_location', 'smp_case',
  ...Object.keys(tables).map((name) => name.toLowerCase()).filter((name) => !['smp_location', 'smp_case'].includes(name)),
  'annotation', 'serviceendpoint', 'sdkmessageprocessingstep',
];
// Users cannot be deleted, and only this column of them matters to a test.
const USER = 'systemuser';
const USER_COLUMNS = ['isdisabled'];
// Pages and files are left out: they are large, and no test changes them.
const QUERIES = {
  [USER]: '?$select=isdisabled',
  powerpagecomponent: '?$filter=powerpagecomponenttype eq 9 or powerpagecomponenttype eq 11 or powerpagecomponenttype eq 18',
};
// The last one is a list that Mirage adds to permissions. The link table holds the same.
const IGNORED = ['ownerid', 'owneridtype', 'adx_entitypermission_webrole'];
// The web roles of contacts on the enhanced data model. The model does not list it, because Dataverse has it already.
const LINKS_OF_ENHANCED_SITES = [{ name: 'powerpagecomponent_mspp_webrole_contact', first: 'powerpagecomponent', second: 'contact' }];

async function read(organization, path) {
  const rows = [];
  for (let next = path; next;) {
    const response = await dataverse('setup', next, { organization, headers: { prefer: 'odata.include-annotations="Microsoft.Dynamics.CRM.*"' } });
    const body = await response.json();
    if (!response.ok) throw new Error(`${next} answered ${response.status}: ${JSON.stringify(body).slice(0, 300)}`);
    rows.push(...body.value);
    next = body['@odata.nextLink']?.split('/api/data/v9.2/')[1];
  }
  return rows;
}

const readRows = (organization, definitions) => Promise.all(Object.values(definitions).map(async ({ name, set, id }) =>
  [name, new Map((await read(organization, set + (QUERIES[name] ?? ''))).map((row) => [row[id], row]))])).then(Object.fromEntries);

const readLinks = (organization, relationships, sets) => Promise.all(relationships.map(async ({ name, first, second }) =>
  [name, new Set((await read(organization, sets[name])).map((row) => `${row[`${first}id`]} ${row[`${second}id`]}`))])).then(Object.fromEntries);

/** Reads what restoreBaseline brings back. */
export async function takeBaseline(organization) {
  const enhanced = organizations[organization].portals.some((portal) => portals[portal].dataModel === 'enhanced');
  const names = [...TABLES, USER].filter((name) => enhanced || !OF_ENHANCED_SITES.includes(name));
  const relationships = enhanced ? [...manyToMany, ...LINKS_OF_ENHANCED_SITES] : manyToMany;
  const filter = [...names, ...relationships.map(({ name }) => name)].map((name) => `LogicalName eq '${name}'`).join(' or ');
  const entities = await read(organization, `EntityDefinitions?$select=LogicalName,EntitySetName,PrimaryIdAttribute&$filter=${filter}`
    + '&$expand=Attributes($select=LogicalName,IsValidForUpdate)');
  const entity = (name) => entities.find((entry) => entry.LogicalName === name);
  const definitions = Object.fromEntries(names.map((name) => [name, { name, set: entity(name).EntitySetName, id: entity(name).PrimaryIdAttribute,
    columns: name === USER ? USER_COLUMNS : entity(name).Attributes.filter((column) => column.IsValidForUpdate && !IGNORED.includes(column.LogicalName))
      .map((column) => column.LogicalName) }]));
  const linkSets = Object.fromEntries(relationships.map(({ name }) => [name, entity(name).EntitySetName]));
  return { definitions, relationships, linkSets, rows: await readRows(organization, definitions), links: await readLinks(organization, relationships, linkSets) };
}

const NAVIGATION = '@Microsoft.Dynamics.CRM.associatednavigationproperty';
const TARGET = '@Microsoft.Dynamics.CRM.lookuplogicalname';

/** The columns of `wanted` that differ from `current`, as the body of a write. */
function difference(definitions, columns, wanted, current) {
  const body = {};
  for (const column of columns) {
    const lookup = `_${column}_value`;
    if (lookup in wanted || lookup in current) {
      if ((wanted[lookup] ?? null) === (current[lookup] ?? null)) continue;
      const navigation = wanted[lookup + NAVIGATION] ?? current[lookup + NAVIGATION];
      body[`${navigation}@odata.bind`] = wanted[lookup] ? `/${definitions[wanted[lookup + TARGET]].set}(${wanted[lookup]})` : null;
    } else if ((wanted[column] ?? null) !== (current[column] ?? null)) body[column] = wanted[column] ?? null;
  }
  // Dataverse wants both, and a reason that fits the state.
  if ('statecode' in body || 'statuscode' in body) Object.assign(body, { statecode: wanted.statecode, statuscode: wanted.statuscode });
  return body;
}

function repairs({ definitions, relationships, rows: wanted, links: wantedLinks }, rows, links) {
  const deletes = [], creates = [], updates = [];
  for (const { name, set, id, columns } of Object.values(definitions)) {
    if (name !== USER)
      for (const key of rows[name].keys()) if (!wanted[name].has(key)) deletes.unshift({ method: 'DELETE', path: `${set}(${key})` });
    for (const [key, row] of wanted[name]) {
      const current = rows[name].get(key);
      // A new row gets its lookups afterwards, because two missing rows can point to each other.
      const plain = columns.filter((column) => !(`_${column}_value` in row));
      if (!current) creates.push({ method: 'POST', path: set, body: { [id]: key, ...difference(definitions, plain, row, {}) } });
      const body = difference(definitions, columns, row, current ?? Object.fromEntries(plain.map((column) => [column, row[column]])));
      if (Object.keys(body).length) updates.push({ method: 'PATCH', path: `${set}(${key})`, body });
    }
  }
  for (const { name, first, second } of relationships) {
    const [left, right] = [definitions[first].set, definitions[second].set];
    for (const pair of links[name].symmetricDifference(wantedLinks[name])) {
      const [a, b] = pair.split(' ');
      // The rows of a link that a deleted row had are gone already.
      if (!wantedLinks[name].has(pair)) {
        if (wanted[first].has(a) && wanted[second].has(b)) updates.push({ method: 'DELETE', path: `${left}(${a})/${name}(${b})/$ref` });
      } else updates.push({ method: 'POST', path: `${left}(${a})/${name}/$ref`, reference: `${right}(${b})` });
    }
  }
  return [...deletes, ...creates, ...updates];
}

/** Restores rows and links, removes webhooks, the request limit and faults. Changed security roles need a restart. */
export async function restoreBaseline(organization, baseline) {
  await throttle(null, organization);
  await fault(null, 1, organization);
  // The second round finds what an earlier write changed as well, for example a link that went with a deleted row.
  for (let round = 0; round < 3; round += 1) {
    const [rows, links] = await Promise.all([readRows(organization, baseline.definitions), readLinks(organization, baseline.relationships, baseline.linkSets)]);
    const operations = repairs(baseline, rows, links);
    if (!operations.length) return;
    // Dataverse takes at most 1,000 writes in one change set.
    for (let from = 0; from < operations.length; from += 1000) await changeSet(organization, operations.slice(from, from + 1000));
  }
  throw new Error('The rows keep changing. Is a test still running?');
}
