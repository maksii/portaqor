// The invented test world: two Dataverse organizations, four portals and the people who use them.
// Everything here is made up for Portaqor. sources.mjs turns it into portal exports, a Solution and data rows.

const guid = (prefix) => (n) => `${prefix}-0000-4000-8000-${n.toString(16).padStart(12, '0')}`;

export const accountId = guid('0a000000');
export const contactId = guid('0c000000');
export const caseId = guid('ca5e0000');
export const workOrderId = guid('40de0000');
export const accessId = guid('acce0000');
export const importId = guid('1a907000');
export const tagId = guid('7a600000');
export const noteId = guid('07e00000');
export const orderId = guid('04de4000');
export const commentId = guid('c0330000');
export const locationId = guid('10ca0000');
export const staffId = guid('5aff0000');
const appId = guid('a9900000');

// ---------------------------------------------------------------- tables (publisher prefix smp)

const text = (length = 100) => ({ type: 'nvarchar', length });
const memo = { type: 'ntext', length: 4000 };
const date = { type: 'datetime' };
const lookup = (target, relationship, options = {}) => ({ type: 'lookup', target, relationship, ...options });
const choice = (...labels) => ({ type: 'picklist', options: labels });

export const tables = {
  smp_Case: {
    set: 'smp_cases',
    label: 'Case',
    name: 'smp_Title',
    notes: 'smp_case_Annotations',
    columns: {
      smp_Number: text(20),
      smp_Description: memo,
      smp_Priority: choice('Low', 'Normal', 'High'),
      smp_Postcode: text(12),
      // Never meant for a portal: tests prove that an operation cannot return it.
      smp_InternalNote: memo,
      smp_ContactId: lookup('contact', 'smp_contact_smp_case'),
      smp_AccountId: lookup('account', 'smp_account_smp_case'),
      // Filled by Portaqor, so that a row shows which contact asked for the change.
      smp_RequestedById: lookup('contact', 'smp_contact_smp_case_requestedby'),
      smp_LastChangedById: lookup('contact', 'smp_contact_smp_case_lastchangedby'),
    },
    keys: { smp_CaseNumberKey: ['smp_number'] },
  },
  smp_WorkOrder: {
    set: 'smp_workorders',
    label: 'Work order',
    name: 'smp_Name',
    // Real sites have both spellings, <table>_Annotations and <Table>_Annotations, and compare them exactly.
    notes: 'smp_WorkOrder_Annotations',
    columns: {
      smp_Status: choice('Planned', 'Released', 'Done'),
      smp_ScheduledOn: date,
      smp_CaseId: lookup('smp_case', 'smp_case_smp_workorder', { cascadeDelete: true }),
      smp_AccountId: lookup('account', 'smp_account_smp_workorder'),
      smp_AssignedContactId: lookup('contact', 'smp_contact_smp_workorder'),
    },
  },
  // The consumer's own access table: who may act for which account, as what, and when.
  smp_Access: {
    set: 'smp_accesses',
    label: 'Access',
    name: 'smp_Name',
    columns: {
      smp_GranteeContactId: lookup('contact', 'smp_contact_smp_access'),
      smp_ScopeAccountId: lookup('account', 'smp_account_smp_access'),
      smp_Role: choice('Viewer', 'Branch manager', 'Admin', 'Operator', 'Client'),
      smp_ValidFrom: date,
      smp_ValidUntil: date,
    },
  },
  // Written by import jobs. The number is the key for "create or update".
  smp_Order: {
    set: 'smp_orders',
    label: 'Order',
    name: 'smp_Number',
    changeTracking: true,
    columns: {
      smp_Status: choice('Open', 'Shipped', 'Closed'),
      smp_Total: { type: 'decimal' },
      smp_ShippedOn: date,
      smp_AccountId: lookup('account', 'smp_account_smp_order'),
    },
    keys: { smp_OrderNumberKey: ['smp_number'] },
  },
  // A conversation about a case. A comment without a contact comes from staff.
  smp_Comment: {
    set: 'smp_comments',
    label: 'Comment',
    name: 'smp_Name',
    columns: {
      smp_Text: memo,
      smp_FlowKey: text(64),
      smp_CaseId: lookup('smp_case', 'smp_case_smp_comment', { cascadeDelete: true }),
      smp_ContactId: lookup('contact', 'smp_contact_smp_comment'),
    },
    keys: { smp_CommentFlowKey: ['smp_flowkey'] },
  },
  // Each location lies inside another one: the table behind the permission chain of eleven levels.
  smp_Location: {
    set: 'smp_locations',
    label: 'Location',
    name: 'smp_Name',
    columns: {
      smp_KeeperId: lookup('contact', 'smp_contact_smp_location'),
      smp_ParentId: lookup('smp_location', 'smp_location_parent'),
    },
  },
  // The only table without an owner. No contact may read it, because its two permissions are traps.
  smp_Import: {
    set: 'smp_imports',
    label: 'Import row',
    name: 'smp_Name',
    organizationOwned: true,
    changeTracking: true,
    columns: {
      smp_ExternalId: text(50),
      smp_Quantity: { type: 'int' },
      smp_Amount: { type: 'decimal' },
      smp_AccountId: lookup('account', 'smp_account_smp_import'),
    },
    keys: { smp_ImportExternalKey: ['smp_externalid'] },
  },
  smp_Tag: { set: 'smp_tags', label: 'Tag', name: 'smp_Name', organizationOwned: true, columns: {} },
};

export const manyToMany = [
  { name: 'smp_case_smp_tag', first: 'smp_case', second: 'smp_tag' },
  { name: 'smp_case_follower', first: 'smp_case', second: 'contact' },
  { name: 'smp_account_case_shared', first: 'account', second: 'smp_case' },
  { name: 'adx_webrole_contact', first: 'adx_webrole', second: 'contact' },
  { name: 'adx_entitypermission_webrole', first: 'adx_entitypermission', second: 'adx_webrole' },
];

// Standard relationships that a permission names. Mirage wants them in the Solution.
export const standardRelationships = [
  { name: 'account_parent_account', from: 'account', column: 'ParentAccountId', target: 'account', navigation: 'parentaccountid', hierarchical: true },
];

/** The columns the portal's own Web API may use. "*" is refused by Power Pages. */
export const portalColumns = (table) => {
  const custom = Object.entries(tables).find(([name]) => name.toLowerCase() === table)?.[1];
  if (table === 'annotation') return ['annotationid', 'subject', 'notetext', 'objectid', 'objecttypecode', 'isdocument', 'objectid_smp_case'];
  if (table === 'account') return ['accountid', 'name', 'parentaccountid', 'primarycontactid', 'statecode'];
  if (table === 'contact') return ['contactid', 'fullname', 'firstname', 'lastname', 'emailaddress1', 'parentcustomerid', 'statecode'];
  const names = Object.keys(custom.columns).filter((name) => name !== 'smp_InternalNote' && name !== 'smp_FlowKey');
  // A page binds a lookup by its navigation property, and the portal compares that name with its letter case. Reading it
  // takes the name in lower case, so a lookup is listed in both.
  return [...[`${table}id`, custom.name, ...names, 'statecode', 'statuscode', 'smp_case_smp_tag'].map((name) => name.toLowerCase()),
    ...names.filter((name) => custom.columns[name].type === 'lookup' && name !== name.toLowerCase())];
};

// Columns that Power Pages adds to Contact. The hash and stamp exist so that tests can prove they are never returned.
export const contactColumns = {
  adx_Identity_Username: text(100),
  adx_Identity_PasswordHash: text(128),
  adx_Identity_SecurityStamp: text(100),
  adx_Identity_LogonEnabled: { type: 'bit' },
};

const choiceValue = (table, column, label) => 192350000 + tables[table].columns[column].options.indexOf(label);

// ---------------------------------------------------------------- security roles for application users and staff

const every = (rights, ...names) => names.flatMap((name) => rights.split(' ').map((right) => `prv${right}${name}`));
const allRights = 'Create Read Write Delete Append AppendTo';

export const securityRoles = {
  // What Portaqor itself reads: websites, their settings, roles, permissions, contacts, its own user and the limits of the environment.
  // This role and the two staff roles are the ones of deploy/dataverse-solution, with the same
  // names, IDs and privileges. DataverseSolutionTests keeps them equal.
  'Portaqor Service': every('Read',
    'Account', 'Contact', 'User', 'Role', 'Team', 'Organization',
    'adx_website', 'adx_webrole', 'adx_entitypermission', 'adx_sitesetting',
    'powerpagesite', 'powerpagecomponent', 'powerpagesusermapping', 'RecordFilter',
    // Table definitions, and the state of alternate keys.
    'Entity', 'Attribute', 'Relationship', 'AsyncOperation'),
  'Sample Business': [
    ...every(allRights, 'smp_Case', 'smp_WorkOrder', 'smp_Order', 'smp_Comment', 'smp_Access', 'smp_Location', 'smp_Import', 'smp_Tag', 'Note'),
    ...every('Write Append AppendTo', 'Account', 'Contact'),
    ...every('Read', 'smp_case_smp_tag', 'smp_case_follower', 'smp_account_case_shared'),
  ],
  'Portaqor Staff Check': every('Read', 'User', 'Role', 'Team', 'BusinessUnit'),
  // The two staff roles only mark people. They carry no rights at all.
  'Portaqor Admin': [],
  'Portaqor Viewer': [],
  'Sample Master Data': every('Create Delete', 'Account', 'Contact'),
};
// Only where a portal uses enhanced authorization, as the portal "suppliers" does: Portaqor then asks for the rows of a contact as the user
// that the portal made for the contact. Also a role of deploy/dataverse-solution.
securityRoles['Portaqor Act For Contacts'] = ['prvActOnBehalfOfAnotherUser', 'prvPortalApplication'];
const solutionRoleIds = {
  'Portaqor Admin': '118ea55b-5771-454f-9682-987143a58de5',
  'Portaqor Viewer': '7531e048-3f20-4580-be41-81748def28d6',
  'Portaqor Service': 'cf1229e3-fef4-4e1f-9615-15eb9310a2d7',
  'Portaqor Act For Contacts': '61d012ba-b9ef-40d0-8cec-102e926322f5',
};
export const securityRoleId = (name) => solutionRoleIds[name] ?? guid('201e0000')(Object.keys(securityRoles).indexOf(name) + 1);

const identities = [
  { key: 'pages', clientId: appId(1), displayName: 'Portaqor pages', roles: ['Portaqor Service', 'Portaqor Act For Contacts', 'Sample Business'] },
  { key: 'jobs', clientId: appId(2), displayName: 'Portaqor jobs', roles: ['Portaqor Service', 'Portaqor Act For Contacts', 'Sample Business', 'Sample Master Data'] },
  { key: 'staffcheck', clientId: appId(3), displayName: 'Portaqor staff check', roles: ['Portaqor Staff Check'] },
  // A second application user with the rights of "pages". It has sent nothing yet when a test limits the requests of one user.
  { key: 'noimpersonation', clientId: appId(4), displayName: 'Without impersonation', roles: ['Portaqor Service', 'Sample Business'] },
  // For tests only: changes roles, permissions and rows while everything runs.
  { key: 'setup', clientId: appId(5), displayName: 'Test setup', roles: ['System Administrator'] },
];

export const staff = [
  { key: 'admin', n: 1, fullname: 'Sana Admin', roles: ['Portaqor Admin'] },
  { key: 'viewer', n: 2, fullname: 'Viktor Viewer', roles: ['Portaqor Viewer'] },
  { key: 'neither', n: 3, fullname: 'Nora Neither', roles: ['Basic User'] },
  { key: 'teamadmin', n: 4, fullname: 'Timo Team', roles: ['Basic User'] },
].map((user) => ({ ...user, objectId: staffId(user.n), domainname: `${user.key}@staff.example.test` }));

// Timo is an administrator only through this team. Mirage derives the user id from the organization and object ids.
const staffTeam = { id: guid('7ea30000')(1), name: 'Portaqor administrators', role: 'Portaqor Admin', member: '579d0f17-44c0-59c8-9ec1-8c0df9a6f3d9' };
const staffTeamRows = {
  team: [{ teamid: staffTeam.id, name: staffTeam.name, teamtype: 0, isdefault: false, statecode: 0, statuscode: 1 }],
  teamroles: [{ teamroleid: guid('7ea31000')(1), teamid: staffTeam.id, roleid: securityRoleId(staffTeam.role) }],
  teammembership: [{ teammembershipid: guid('7ea32000')(1), teamid: staffTeam.id, systemuserid: staffTeam.member }],
};
export const adminApp = {
  appId: appId(16),
  displayName: 'Portaqor administration',
  secretEnvironmentVariable: 'SAMPLE_ADMIN_CLIENT_SECRET',
};

// ---------------------------------------------------------------- accounts and contacts of "main"

export const accounts = [
  { n: 1, name: 'Fernhollow Group' },
  { n: 2, name: 'Fernhollow North', parent: 1, primary: 1 },
  { n: 3, name: 'Fernhollow North Depot', parent: 2 },
  { n: 4, name: 'Fernhollow South', parent: 1 },
  { n: 5, name: 'Ostrel Trading', primary: 7 },
  // An inactive account in the middle of the tree. The hierarchy operators of Dataverse pass through it.
  { n: 6, name: 'Fernhollow East', parent: 1, inactive: true },
  { n: 7, name: 'Fernhollow East Workshop', parent: 6 },
];

// roles: portal -> explicitly assigned web roles. Everyone signed in also has "Authenticated Users".
// mapped: the contact has visited the portal with enhanced authorization, so its Dataverse user exists from the start.
export const contacts = [
  { key: 'ada', n: 1, first: 'Ada', last: 'Lindqvist', account: 2, roles: { customers: ['Case Manager', 'Order Desk', 'Notice Publisher'] },
    note: 'Manages the cases of Fernhollow North, follows the parent chain to its work orders, imports its orders and announces maintenance.' },
  { key: 'bram', n: 2, first: 'Bram', last: 'Okafor', account: 2, roles: { customers: ['Case Reader', 'Order Approver'] },
    note: 'Reads the cases of Fernhollow North, changes only his own, and approves imports of orders.' },
  { key: 'cleo', n: 3, first: 'Cleo', last: 'Marchetti', account: 4, roles: {},
    note: 'No explicit role. Sees only her own cases and her own contact.' },
  { key: 'dario', n: 4, first: 'Dario', last: 'Vance', account: 2,
    roles: { customers: ['Coordinator'], partners: ['Coordinator', 'Field Partner'] },
    note: 'Same role name on two portals: on customers it reads every work order, on partners it reads the cases of his account.' },
  { key: 'elin', n: 5, first: 'Elin', last: 'Sorby', account: 1, roles: { partners: ['Partner Desk'] },
    note: 'Access path: branch manager of Fernhollow North (with everything below it) and viewer of Ostrel Trading.' },
  { key: 'farid', n: 6, first: 'Farid', last: 'Noor', account: 2, inactive: true, roles: { customers: ['Case Manager'] },
    note: 'Inactive contact with a strong role. Everything is denied.' },
  { key: 'greta', n: 7, first: 'Greta', last: 'Holm', roles: { customers: ['Case Manager'] },
    note: 'Case Manager without a parent account: Account access gives nothing, the parent chain starts at Ostrel Trading (primary contact).' },
  { key: 'hugo', n: 8, first: 'Hugo', last: 'Brandt', account: 5, roles: { customers: ['Legacy Reader', 'Auditor', 'Case Auditor'] },
    note: 'One inactive role, and roles whose permissions hang on an inactive parent, a missing relationship or a second role. Must see no more than Cleo does.' },
  { key: 'ines', n: 9, first: 'Ines', last: 'Duarte', account: 5, roles: { partners: ['Partner Desk', 'Retired Partner'] },
    note: 'Access rows that are expired, in the future, inactive or without a role, and an inactive web role that would allow everything.' },
  { key: 'jonas', n: 10, first: 'Jonas', last: 'Keller', account: 4, roles: { suppliers: ['Supplier Editor'] }, mapped: true,
    note: 'Enhanced authorization: creates and changes his own cases.' },
  { key: 'kaia', n: 11, first: 'Kaia', last: 'Strand', account: 4, roles: { suppliers: ['Supplier Viewer'] }, mapped: true,
    note: 'Enhanced authorization: reads the cases of Fernhollow South, changes nothing.' },
  { key: 'liam', n: 12, first: 'Liam', last: 'Petrov', account: 5, roles: {},
    note: 'Never signs in to suppliers, so he has no mapped Dataverse user there.' },
  // One role in smp_access each. None of them has a table permission for the rows that the access path reaches.
  { key: 'petra', n: 13, first: 'Petra', last: 'Adler', account: 1, roles: { partners: ['Partner Desk'] },
    note: 'Access path: admin of Fernhollow Group with everything below it.' },
  { key: 'cora', n: 14, first: 'Cora', last: 'Whitlock', account: 4, roles: { partners: ['Partner Desk'] },
    note: 'Access path: client of Fernhollow South.' },
  { key: 'oona', n: 15, first: 'Oona', last: 'Reyes', account: 3, roles: { partners: ['Partner Desk'] },
    note: 'Access path: operator of Fernhollow North Depot.' },
  { key: 'vera', n: 16, first: 'Vera', last: 'Lindgren', account: 1, roles: { partners: ['Partner Desk'] },
    note: 'Access path: viewer of Fernhollow Group with everything below it.' },
  { key: 'iris', n: 17, first: 'Iris', last: 'Maddox', account: 5, roles: { customers: ['Follower'] },
    note: 'Contact and Account access through many-to-many relationships: one case she follows and one shared with her account.' },
  { key: 'theo', n: 18, first: 'Theo', last: 'Castell', account: 5, roles: { partners: ['Site Keeper'] },
    note: 'A permission chain of eleven levels: eleven of the twelve nested locations.' },
  { key: 'uma', n: 19, first: 'Uma', last: 'Farrow', account: 5, roles: { partners: ['Custom Reader'], suppliers: ['Custom Reader'] },
    note: 'Custom Access permission for the cases of high priority. It works only with enhanced authorization: on partners it gives nothing.' },
];

export const secondAccounts = [{ n: 101, name: 'Brackenfield Clinic', primary: 101 }];
export const secondContacts = [
  { key: 'ada2', n: 101, first: 'Ada', last: 'Lindqvist', account: 101, email: 'ada.lindqvist@example.test',
    roles: { field: ['Case Reader'] },
    note: 'Another person with the same name and email address as Ada in "main". They are unrelated.' },
  { key: 'mira', n: 102, first: 'Mira', last: 'Solberg', account: 101, roles: {}, note: 'No explicit role.' },
  { key: 'twin', n: 1, first: 'Tove', last: 'Winther', account: 101, roles: {},
    note: 'Has the same contact ID as Ada in "main", and is another person.' },
];

// ---------------------------------------------------------------- business rows

const cases = [
  // n, title, account, contact, priority, description
  [1, 'Pump does not start', 2, 1, 'High', 'The circulation pump in the north plant room hums when switched on, but the pressure gauge stays at zero.'],
  [2, 'Leaking valve', 2, 2, 'Normal', 'Water is dripping from the valve above the loading bay door. The drip gets faster when the pump runs.'],
  [3, 'Replace depot door', 3, 2, 'Low', 'The bottom hinge on the depot door has split. Please measure the frame for a replacement.'],
  [4, 'Broken window', 4, 3, 'Normal', 'The window next to the south entrance has been boarded up. When can the glass be replaced?'],
  [5, 'Invoice question', 5, 7, 'Low', 'The latest invoice lists two visits on the same day. Could you check the second charge?'],
  [6, 'Heating too weak', 5, 8, 'High', 'The boiler is running, but the radiators in the waiting room are still cold.'],
  [7, 'Loading bay light flickers', 2, null, 'Normal', 'The light above loading bay three flickers for a few minutes and then goes out.'],
  [8, 'Access card stopped working', null, 3, 'Normal', 'My access card opens the front door but no longer works at the side entrance.'],
  [9, 'Supplier delivery late', 4, 10, 'High', 'The replacement seals were due this morning. Please confirm the new delivery time.'],
  [10, 'Supplier packaging', 4, 11, 'Low', 'Two cartons arrived with crushed corners. Please use reinforced boxes for the next shipment.'],
  [11, 'Gate stuck', 7, null, 'Low', 'The yard gate only opens halfway. The delivery van cannot get through.'],
];
const workOrders = [
  // n, name, case, account, assigned contact, status
  [1, 'Inspect pump', 1, 2, 4, 'Released'],
  [2, 'Order spare part', 1, 2, null, 'Planned'],
  [3, 'Fit new door', 3, 3, 4, 'Planned'],
  [4, 'Board up window', 4, 4, null, 'Done'],
  [5, 'Check boiler', 6, 5, null, 'Released'],
];
const accessRows = [
  // n, grantee, account, role, from, until, inactive
  [1, 5, 2, 'Branch manager', '2026-01-01T00:00:00Z', null],
  [2, 5, 5, 'Viewer', '2026-01-01T00:00:00Z', null],
  [3, 9, 5, 'Branch manager', '2025-01-01T00:00:00Z', '2025-12-31T00:00:00Z'],
  [4, 9, 5, 'Branch manager', '2099-01-01T00:00:00Z', null],
  [5, 9, 2, 'Admin', '2026-01-01T00:00:00Z', null, true],
  [6, 9, 4, null, '2026-01-01T00:00:00Z', null],
  [7, 4, 3, 'Admin', '2026-01-01T00:00:00Z', null],
  [8, 13, 1, 'Admin', '2026-01-01T00:00:00Z', null],
  [9, 14, 4, 'Client', '2026-01-01T00:00:00Z', null],
  [10, 15, 3, 'Operator', '2026-01-01T00:00:00Z', null],
  [11, 16, 1, 'Viewer', '2026-01-01T00:00:00Z', null],
];
const orders = [
  // n, account, status, total
  [1, 2, 'Open', 120.5],
  [2, 2, 'Shipped', 89],
  [3, 4, 'Open', 1250],
  [4, 5, 'Closed', 42.75],
];
const comments = [
  // n, case, contact (null: staff), text
  [1, 1, 1, 'The pump stopped again this morning.'],
  [2, 1, null, 'A technician will be there tomorrow morning.'],
  [3, 2, 2, 'The valve still leaks.'],
  [4, 9, 10, 'Our driver is on the way.'],
];
// How Power Pages marks a note that a contact wrote on the portal. "*WEB*" makes it visible there.
const noteOf = (contact) => `Note created on 1/15/2026 3:04:05 PM by ${contact.first} ${contact.last} [contact:${contactId(contact.n)}]`;
const byKey = (key) => contacts.find((contact) => contact.key === key);
const notes = [
  // n, record, table, file, content, subject, text
  [1, caseId(1), 'smp_case', 'pump.txt', 'Pump pressure: 0 bar', noteOf(byKey('ada')), '*WEB*Report from the machine'],
  [2, caseId(1), 'smp_case', 'internal.txt', 'Internal remark', 'Internal', 'Not marked for the portal'],
  [3, caseId(5), 'smp_case', 'invoice.txt', 'Two site visits billed on the same day.', noteOf(byKey('greta')), '*WEB*The invoice in question'],
  [4, caseId(1), 'smp_case', 'answer.txt', 'Visit booked for tomorrow morning.', 'Answer of the service desk', '*WEB*Nobody on the portal owns this note'],
  [5, caseId(1), 'smp_case', 'private-bram.txt', 'Only for Bram', `${noteOf(byKey('bram'))} *PRIVATE*`, '*WEB*Private note of another contact'],
  [6, caseId(1), 'smp_case', 'private-ada.txt', 'Only for Ada', `${noteOf(byKey('ada'))} *PRIVATE*`, '*WEB*Private note'],
  // What a portal leaves behind when it keeps the real file in Azure Blob Storage.
  [7, caseId(1), 'smp_case', 'drawing.pdf.azure.txt', 'Placeholder', noteOf(byKey('ada')), '*WEB*Stored elsewhere'],
  [8, workOrderId(1), 'smp_workorder', 'plan.txt', 'Inspect the pump and record the pressure.', noteOf(byKey('dario')), '*WEB*Plan for the visit'],
  [9, caseId(9), 'smp_case', 'delivery.txt', 'Replacement seals, two boxes.', noteOf(byKey('jonas')), '*WEB*Delivery note'],
];

const compact = (row) => Object.fromEntries(Object.entries(row).filter(([, value]) => value !== undefined && value !== null));
const active = (inactive) => ({ statecode: inactive ? 1 : 0, statuscode: inactive ? 2 : 1 });

const accountRows = (list) =>
  list.map((a) => compact({
    accountid: accountId(a.n),
    name: a.name,
    parentaccountid: a.parent && accountId(a.parent),
    primarycontactid: a.primary && contactId(a.primary),
    ...active(a.inactive),
  }));
const contactRows = (list) =>
  list.map((c) => {
    const email = c.email ?? `${c.first}.${c.last}@example.test`.toLowerCase();
    return compact({
      contactid: contactId(c.n),
      firstname: c.first,
      lastname: c.last,
      fullname: `${c.first} ${c.last}`,
      emailaddress1: email,
      parentcustomerid: c.account && { id: accountId(c.account), logicalName: 'account' },
      adx_identity_username: email,
      adx_identity_logonenabled: true,
      adx_identity_passwordhash: 'INVENTED-HASH-NEVER-RETURN',
      adx_identity_securitystamp: `invented-stamp-${c.n}`,
      ...active(c.inactive),
    });
  });
const caseRow = ([n, title, account, contact, priority, description]) => compact({
  smp_caseid: caseId(n),
  smp_title: title,
  smp_number: `C-${1000 + n}`,
  smp_description: description,
  smp_priority: choiceValue('smp_Case', 'smp_Priority', priority),
  smp_postcode: `90${100 + n}`,
  smp_internalnote: `INTERNAL ${n}`,
  smp_accountid: account && accountId(account),
  smp_contactid: contact && contactId(contact),
  ...active(false),
});

const mainRows = {
  ...staffTeamRows,
  account: accountRows(accounts),
  contact: contactRows(contacts),
  smp_case: cases.map(caseRow),
  smp_workorder: workOrders.map(([n, name, parent, account, assigned, status]) => compact({
    smp_workorderid: workOrderId(n),
    smp_name: name,
    smp_caseid: caseId(parent),
    smp_accountid: accountId(account),
    smp_assignedcontactid: assigned && contactId(assigned),
    smp_status: choiceValue('smp_WorkOrder', 'smp_Status', status),
    smp_scheduledon: '2027-02-01T09:00:00Z',
    ...active(false),
  })),
  smp_access: accessRows.map(([n, grantee, account, role, from, until, inactive]) => compact({
    smp_accessid: accessId(n),
    smp_name: `Access ${n}`,
    smp_granteecontactid: contactId(grantee),
    smp_scopeaccountid: accountId(account),
    smp_role: role && choiceValue('smp_Access', 'smp_Role', role),
    smp_validfrom: from,
    smp_validuntil: until,
    ...active(inactive),
  })),
  smp_import: [1, 2, 3].map((n) => ({
    smp_importid: importId(n), smp_name: `Row ${n}`, smp_externalid: `EXT-${n}`, smp_quantity: n, smp_amount: n * 1.5,
    ...active(false),
  })),
  smp_tag: ['Urgent', 'Warranty'].map((name, i) => ({ smp_tagid: tagId(i + 1), smp_name: name, ...active(false) })),
  smp_order: orders.map(([n, account, status, total]) => compact({
    smp_orderid: orderId(n),
    smp_number: `SO-${1000 + n}`,
    smp_status: choiceValue('smp_Order', 'smp_Status', status),
    smp_total: total,
    smp_shippedon: status === 'Open' ? null : '2026-11-02T08:00:00Z',
    smp_accountid: accountId(account),
    ...active(false),
  })),
  smp_comment: comments.map(([n, parent, contact, body]) => compact({
    smp_commentid: commentId(n),
    smp_name: `Comment ${n}`,
    smp_text: body,
    smp_caseid: caseId(parent),
    smp_contactid: contact && contactId(contact),
    ...active(false),
  })),
  smp_location: Array.from({ length: 12 }, (_, i) => compact({
    smp_locationid: locationId(i + 1),
    smp_name: `Level ${i + 1}`,
    smp_keeperid: i === 0 ? contactId(byKey('theo').n) : null,
    smp_parentid: i > 0 ? locationId(i) : null,
    ...active(false),
  })),
  smp_case_smp_tag: [{ smp_case_smp_tagid: guid('7a611000')(1), smp_caseid: caseId(1), smp_tagid: tagId(1) }],
  annotation: notes.map(([n, record, table, filename, body, subject, notetext]) => ({
    annotationid: noteId(n),
    subject,
    notetext,
    filename,
    mimetype: 'text/plain',
    isdocument: true,
    documentbody: Buffer.from(body).toString('base64'),
    filesize: body.length,
    objectid: { id: record, logicalName: table },
    objecttypecode: table,
  })),
};

// Rows of link tables, apart from the rows of ordinary tables.
const mainLinks = {
  smp_case_follower: [{ smp_case_followerid: guid('f0110000')(1), smp_caseid: caseId(2), contactid: contactId(byKey('iris').n) }],
  smp_account_case_shared: [{ smp_account_case_sharedid: guid('54a4ed00')(1), accountid: accountId(5), smp_caseid: caseId(9) }],
};

const secondRows = {
  account: accountRows(secondAccounts),
  contact: contactRows(secondContacts),
  smp_case: [
    caseRow([101, 'Printer jams at reception', 101, 101, 'Normal', 'The printer at the clinic reception desk jams every few pages.']),
    caseRow([102, 'Waiting room clock stopped', 101, 102, 'Low', 'The clock above the waiting room door has stopped.']),
    caseRow([103, 'Replacement badge', null, 1, 'Low', 'Please send a replacement for my damaged staff badge.']),
  ],
};

// ---------------------------------------------------------------- portals

// rights: R read, C create, W write, D delete, A append, T append to
// A parent gives its child rows its scope, its state and its web role, and Portaqor asks it for no Read. The parents here have R
// because the simulated portal may still ask for it.
// New permissions and roles go to the end of their list, because their position becomes their ID.
const permission = (name, table, scope, rights, roles, options = {}) => ({ name, table, scope, rights, roles, ...options });
const everyone = 'Authenticated Users';
const visitors = 'Anonymous Users';

const shared = [
  permission('Own contact', 'contact', 'Self', 'RWAT', [everyone]),
  permission('Own cases', 'smp_case', 'Contact', 'RCWAT', [everyone], { relationship: 'smp_contact_smp_case' }),
  permission('Notes on own cases', 'annotation', 'Parent', 'RCWDAT', [everyone],
    { parent: 'Own cases', relationship: 'smp_case_Annotations' }),
  permission('Tags', 'smp_tag', 'Global', 'RA', [everyone, visitors]),
];
const commentsOnOwnCases = permission('Comments on own cases', 'smp_comment', 'Parent', 'RCAT', [everyone],
  { parent: 'Own cases', relationship: 'smp_case_smp_comment' });

const customAccess = permission('Custom access', 'smp_case', 'Custom', 'R', ['Custom Reader'], { fetchXml:
  '<fetch><entity name="smp_case"><filter><condition attribute="smp_priority" operator="eq" value="192350002" /></filter></entity></fetch>' });

export const portals = {
  // Standard data model, standard authorization: every scope and the traps of permission parents.
  customers: {
    prefix: 'c1000000', name: 'Fernhollow Customers', dataModel: 'standard', authorization: 0,
    roles: ['Case Manager', 'Case Reader', 'Case Auditor', 'Coordinator', 'Auditor', { name: 'Legacy Reader', inactive: true },
      'Order Desk', 'Order Approver', 'Follower', 'Notice Publisher'],
    permissions: [
      ...shared,
      permission('Account cases read', 'smp_case', 'Account', 'R', ['Case Reader', 'Case Manager'],
        { relationship: 'smp_account_smp_case' }),
      permission('Account cases manage', 'smp_case', 'Account', 'CWDAT', ['Case Manager'],
        { relationship: 'smp_account_smp_case' }),
      // Three levels: account I am primary contact of -> its cases -> their work orders.
      permission('Primary accounts', 'account', 'Contact', 'RAT', ['Case Manager'], { relationship: 'account_primary_contact' }),
      permission('Cases of primary accounts', 'smp_case', 'Parent', 'RWT', ['Case Manager'],
        { parent: 'Primary accounts', relationship: 'smp_account_smp_case' }),
      permission('Work orders of those cases', 'smp_workorder', 'Parent', 'RCWD', ['Case Manager'],
        { parent: 'Cases of primary accounts', relationship: 'smp_case_smp_workorder' }),
      permission('Child accounts', 'account', 'Account', 'R', ['Case Manager'], { relationship: 'account_parent_account' }),
      // Traps. None of these may grant anything in Portaqor.
      permission('Inactive parent', 'account', 'Global', 'R', ['Auditor'], { inactive: true }),
      permission('Child of an inactive parent', 'smp_case', 'Parent', 'R', ['Auditor'],
        { parent: 'Inactive parent', relationship: 'smp_account_smp_case' }),
      permission('All accounts for auditors', 'account', 'Global', 'A', ['Auditor']),
      permission('Child without relationship', 'smp_case', 'Parent', 'R', ['Auditor'], { parent: 'All accounts for auditors' }),
      permission('Child with its own role', 'smp_workorder', 'Parent', 'R', ['Case Auditor'],
        { parent: 'Cases of primary accounts', relationship: 'smp_case_smp_workorder' }),
      permission('Imports for a retired role', 'smp_import', 'Global', 'R', ['Legacy Reader']),
      permission('Inactive import permission', 'smp_import', 'Global', 'R', [everyone], { inactive: true }),
      permission('All work orders', 'smp_workorder', 'Global', 'R', ['Coordinator']),
      commentsOnOwnCases,
      permission('Comments on account cases', 'smp_comment', 'Parent', 'RCAT', ['Case Manager'],
        { parent: 'Account cases read', relationship: 'smp_case_smp_comment' }),
      permission('Orders of my account', 'smp_order', 'Account', 'RCWAT', ['Order Desk'], { relationship: 'smp_account_smp_order' }),
      permission('Orders to approve', 'smp_order', 'Account', 'R', ['Order Approver'], { relationship: 'smp_account_smp_order' }),
      permission('Followed cases', 'smp_case', 'Contact', 'R', ['Follower'], { relationship: 'smp_case_follower' }),
      permission('Cases shared with my account', 'smp_case', 'Account', 'R', ['Follower'], { relationship: 'smp_account_case_shared' }),
    ],
  },
  // Enhanced data model, standard authorization. "Coordinator" exists here too and means something else.
  partners: {
    prefix: 'c2000000', name: 'Fernhollow Partners', dataModel: 'enhanced', authorization: 0,
    // A site with a policy of its own names the backend in it. The other sites have the policy of new sites.
    contentPolicy: (backend) => `script-src 'self' 'nonce'; style-src 'self'; connect-src 'self' ${backend}; object-src 'none'; frame-ancestors 'self'`,
    roles: ['Coordinator', 'Field Partner', 'Partner Desk', { name: 'Retired Partner', inactive: true }, 'Site Keeper', 'Custom Reader'],
    permissions: [
      ...shared,
      permission('Cases of my account', 'smp_case', 'Account', 'R', ['Coordinator'], { relationship: 'smp_account_smp_case' }),
      // Some real rows lack a right instead of saying false.
      permission('Assigned work orders', 'smp_workorder', 'Contact', 'RWT', ['Field Partner'],
        { relationship: 'smp_contact_smp_workorder', omit: ['create', 'delete', 'append'] }),
      permission('Everything for retired partners', 'smp_case', 'Global', 'RCWD', ['Retired Partner']),
      commentsOnOwnCases,
      // A trap that exists on real sites: Contact access on Contact without a relationship. It must not allow deleting.
      permission('Contact without relationship', 'contact', 'Contact', 'RD', ['Partner Desk']),
      // A trap: Power Pages supports this scope only together with enhanced authorization.
      customAccess,
      // Eleven levels, as deep as the deepest chain seen on a real site.
      ...Array.from({ length: 11 }, (_, i) => (i === 0
        ? permission('Locations level 1', 'smp_location', 'Contact', 'R', ['Site Keeper'], { relationship: 'smp_contact_smp_location' })
        : permission(`Locations level ${i + 1}`, 'smp_location', 'Parent', 'R', ['Site Keeper'],
          { parent: `Locations level ${i}`, relationship: 'smp_location_parent' }))),
    ],
  },
  // Enhanced data model and enhanced authorization: each contact has a mapped user that holds the security roles of its web roles.
  suppliers: {
    prefix: 'c3000000', name: 'Fernhollow Suppliers', dataModel: 'enhanced', authorization: 3,
    roles: ['Supplier Editor', 'Supplier Viewer', 'Custom Reader'],
    permissions: [
      permission('Own contact', 'contact', 'Self', 'RWAT', [everyone]),
      // Append To is for a link that the application asks about: it reads the filters of both append rights on both rows.
      permission('Tags', 'smp_tag', 'Global', 'RAT', [everyone]),
      permission('Edit own cases', 'smp_case', 'Contact', 'RCWDAT', ['Supplier Editor'], { relationship: 'smp_contact_smp_case' }),
      permission('Read account cases', 'smp_case', 'Account', 'R', ['Supplier Viewer'], { relationship: 'smp_account_smp_case' }),
      // Append To is for the new note itself, which is a child of its case.
      permission('Notes on edited cases', 'annotation', 'Parent', 'RCWDAT', ['Supplier Editor'],
        { parent: 'Edit own cases', relationship: 'smp_case_Annotations' }),
      permission('Comments on edited cases', 'smp_comment', 'Parent', 'RCAT', ['Supplier Editor'],
        { parent: 'Edit own cases', relationship: 'smp_case_smp_comment' }),
      permission('Orders of my account', 'smp_order', 'Account', 'RCWAT', ['Supplier Editor'], { relationship: 'smp_account_smp_order' }),
      customAccess,
    ],
  },
  field: {
    prefix: 'c4000000', name: 'Brackenfield Field', dataModel: 'standard', authorization: 0,
    // Two keys that the sample makes, so that a certificate can be replaced. Mirage makes one key for every other portal.
    ownKeys: true,
    roles: ['Case Reader'],
    permissions: [
      ...shared,
      permission('Account cases read', 'smp_case', 'Account', 'R', ['Case Reader'], { relationship: 'smp_account_smp_case' }),
      commentsOnOwnCases,
    ],
  },
};
for (const [key, portal] of Object.entries(portals)) {
  const id = guid(portal.prefix);
  portal.key = key;
  portal.id = id;
  portal.websiteId = id(1);
  portal.hostedId = id(7);
  portal.roles = [everyone, visitors, ...portal.roles].map((role, i) => ({
    ...(typeof role === 'string' ? { name: role } : role), id: id(0x100 + i),
  }));
  portal.permissions = portal.permissions.map((entry, i) => ({ ...entry, id: id(0x200 + i) }));
}

// "field" is alone in its organization, so it can have its own signing keys. They have the names of these certificates.
export const signingKeys = { a: 'A'.repeat(40), b: 'B'.repeat(40) };

// ---------------------------------------------------------------- webhooks

// What Dataverse tells the sample's caller "dataverse", at /v1/hooks/dataverse/<event>. Only the single messages are
// registered: a step for CreateMultiple or UpdateMultiple would deliver every bulk change a second time.
export const webhookKeyHeader = 'x-portaqor-key';
export const webhookKey = 'invented-webhook-key-for-tests-only';
export const webhookSteps = [
  { event: 'case-changed', table: 'smp_case', messages: ['Create', 'Update', 'Delete'] },
  { event: 'comment-changed', table: 'smp_comment', messages: ['Create', 'Update', 'Delete'] },
  { event: 'order-changed', table: 'smp_order', messages: ['Create', 'Update', 'Delete'] },
  // These two let the sample forget cached decisions at once.
  { event: 'access-changed', table: 'smp_access', messages: ['Create', 'Update', 'Delete'] },
  { event: 'roles-changed', messages: ['Associate', 'Disassociate'] },
];

// ---------------------------------------------------------------- the plug-in

// Modelled in plugins.mjs. It runs after an update of "smp_title" of a case, synchronously, as the caller.
export const plugin = {
  typeName: 'Sample.Plugins.CaseFollowUp',
  assemblyId: guid('91a60000')(1),
  typeId: guid('91a60000')(2),
  stepId: guid('91a60000')(3),
  comment: 'The title of this case changed.',
  description: 'Followed up after the new title:',
};

// ---------------------------------------------------------------- organizations

export const organizations = {
  main: {
    portals: ['customers', 'partners', 'suppliers'],
    tenantId: guid('7e0a0000')(1), organizationId: guid('04600000')(1), uniqueName: 'smpmain',
    people: contacts, rows: mainRows, links: mainLinks, identities, staff, adminApp,
  },
  second: {
    portals: ['field'],
    tenantId: guid('7e0a0000')(2), organizationId: guid('04600000')(2), uniqueName: 'smpsecond',
    people: secondContacts, rows: secondRows, links: {}, identities, staff: [], adminApp: null,
  },
};
