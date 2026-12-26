// Seeds one organization with the invented rows of model.mjs. Mirage loads this module as a data pack.
import { contactId, organizations, portals } from './model.mjs';
import { pluginTypes } from './plugins.mjs';
import { websiteRows } from './sources.mjs';

const organization = organizations[process.env.SAMPLE_ORGANIZATION ?? 'main'];

// Who has which web role, stored as Dataverse stores it: one relationship table for each data model.
const memberships = { adx_webrole_contact: [], powerpagecomponent_mspp_webrole_contact: [] };
for (const person of organization.people)
  for (const [key, names] of Object.entries(person.roles))
    for (const name of names) {
      const portal = portals[key];
      const [table, column] = portal.dataModel === 'enhanced'
        ? ['powerpagecomponent_mspp_webrole_contact', 'powerpagecomponentid']
        : ['adx_webrole_contact', 'adx_webroleid'];
      const role = portal.roles.find((entry) => entry.name === name).id;
      memberships[table].push({ [`${table}id`]: `${role.slice(0, 24)}${role.slice(-6)}${contactId(person.n).slice(-6)}`,
        [column]: role, contactid: contactId(person.n) });
    }

export default {
  id: 'sample',
  name: 'Portaqor sample',
  pluginTypes,
  description: 'Invented accounts, contacts, cases and access rows',
  matches: ({ portal }) => organization.portals.some((key) => portals[key].websiteId === portal?.website?.id),
  presets: () => ({
    sample: {
      name: 'Portaqor sample',
      description: 'The state every test starts from',
      permissionSource: 'exported',
      // Mirage names the set of this link table as Dataverse does ("…set") when it derives the rows itself. For rows that a
      // data pack brings, the name has to be given.
      mappings: {
        powerpagecomponent_mspp_webrole_contact: {
          entitySet: 'powerpagecomponent_mspp_webrole_contactset', idColumn: 'powerpagecomponent_mspp_webrole_contactid', intersect: true,
          fields: Object.fromEntries(['powerpagecomponent_mspp_webrole_contactid', 'powerpagecomponentid', 'contactid']
            .map((name) => [name, { dataverseType: 'uniqueidentifier' }])),
        },
      },
      tables: structuredClone({ ...organization.rows, ...organization.links, ...websiteRows(organization.portals), ...memberships }),
    },
  }),
};
