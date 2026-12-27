// Turns model.mjs into what a Power Pages team keeps in source control: portal exports and an unpacked Solution.
// JSON is valid YAML, so the .yml files are written as JSON.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {
  contactColumns, manyToMany, organizations, portalColumns, portals, securityRoleId, securityRoles, standardRelationships, tables,
} from './model.mjs';

const write = (file, text) => {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, text);
};
const xml = (value) => String(value).replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c]);
const SCOPES = { Global: 756150000, Contact: 756150001, Account: 756150002, Parent: 756150003, Self: 756150004, Custom: 756150005 };
const RIGHTS = { R: 'read', C: 'create', W: 'write', D: 'delete', A: 'append', T: 'appendto' };

// On a portal with enhanced authorization Power Pages generates a security role for each web role and writes its ID into the web role. The simulator
// derives that ID as a name-based UUID (RFC 4122, version 5) below the organization, so the export names it here.
function nameBasedId(namespace, name) {
  const hash = crypto.createHash('sha1').update(Buffer.from(namespace.replaceAll('-', ''), 'hex')).update(name).digest();
  hash[6] = (hash[6] & 0x0f) | 0x50;
  hash[8] = (hash[8] & 0x3f) | 0x80;
  return hash.toString('hex', 0, 16).replace(/(.{8})(.{4})(.{4})(.{4})(.{12})/, '$1-$2-$3-$4-$5');
}

// ---------------------------------------------------------------- Solution

const label = (tag, text) => `<${tag}s><${tag} description="${xml(text)}" languagecode="1033" /></${tag}s>`;
const flags = (create, update) =>
  `<ValidForReadApi>1</ValidForReadApi><ValidForCreateApi>${create}</ValidForCreateApi><ValidForUpdateApi>${update}</ValidForUpdateApi>`;

function attribute(name, column) {
  const logical = name.toLowerCase();
  const parts = [`<Type>${column.type}</Type><Name>${logical}</Name><LogicalName>${logical}</LogicalName>`];
  parts.push(`<RequiredLevel>${column.required ?? 'none'}</RequiredLevel>`);
  if (column.primaryName) parts.push('<DisplayMask>PrimaryName|ValidForAdvancedFind|ValidForForm|ValidForGrid</DisplayMask>');
  parts.push(flags(column.create ?? 1, column.update ?? 1));
  if (column.length) parts.push(`<MaxLength>${column.length}</MaxLength>`);
  if (column.type === 'decimal') parts.push('<Accuracy>2</Accuracy><MinValue>-100000000</MinValue><MaxValue>100000000</MaxValue>');
  if (column.type === 'datetime') parts.push('<Format>datetime</Format><Behavior>1</Behavior>');
  if (column.type === 'picklist') {
    const values = column.values ?? Object.fromEntries(column.options.map((option, i) => [192350000 + i, option]));
    parts.push(`<optionset Name="${logical}"><OptionSetType>picklist</OptionSetType><IsGlobal>0</IsGlobal><options>${Object.entries(values)
      .map(([value, option]) => `<option value="${value}">${label('label', option)}</option>`).join('')}</options></optionset>`);
  }
  if (column.type === 'state')
    parts.push(`<optionset Name="${logical}"><OptionSetType>state</OptionSetType><states><state value="0" defaultstatus="1" invariantname="Active">${label('label', 'Active')}</state><state value="1" defaultstatus="2" invariantname="Inactive">${label('label', 'Inactive')}</state></states></optionset>`);
  if (column.type === 'status')
    parts.push(`<optionset Name="${logical}"><OptionSetType>status</OptionSetType><statuses><status value="1" state="0">${label('label', 'Active')}</status><status value="2" state="1">${label('label', 'Inactive')}</status></statuses></optionset>`);
  parts.push(label('displayname', name.replace(/^[a-z]+_/, '')));
  return `<attribute PhysicalName="${name}">${parts.join('')}</attribute>`;
}

const system = (owned) => ({
  CreatedBy: { type: 'lookup', create: 0, update: 0 },
  CreatedOn: { type: 'datetime', create: 0, update: 0 },
  CreatedOnBehalfBy: { type: 'lookup', create: 0, update: 0 },
  ModifiedBy: { type: 'lookup', create: 0, update: 0 },
  ModifiedOn: { type: 'datetime', create: 0, update: 0 },
  ModifiedOnBehalfBy: { type: 'lookup', create: 0, update: 0 },
  OverriddenCreatedOn: { type: 'datetime', update: 0 },
  ...(owned
    ? { OwnerId: { type: 'owner' }, OwningBusinessUnit: { type: 'lookup', create: 0, update: 0 },
        OwningTeam: { type: 'lookup', create: 0, update: 0 }, OwningUser: { type: 'lookup', create: 0, update: 0 } }
    : { OrganizationId: { type: 'lookup', create: 0, update: 0 } }),
  StateCode: { type: 'state' },
  StatusCode: { type: 'status' },
  VersionNumber: { type: 'bigint', create: 0, update: 0 },
});

function entity(name, table) {
  const logical = name.toLowerCase();
  const columns = {
    [`${name}Id`]: { type: 'primarykey', required: 'systemrequired', update: 0 },
    [table.name]: { type: 'nvarchar', length: 200, primaryName: true, required: 'required' },
    ...table.columns,
    ...system(!table.organizationOwned),
  };
  const keys = Object.entries(table.keys ?? {}).map(([key, names]) =>
    `<EntityKey><Name>${key}</Name><LogicalName>${key.toLowerCase()}</LogicalName><EntityKeyAttributes>${names
      .map((column) => `<AttributeName>${column}</AttributeName>`).join('')}</EntityKeyAttributes></EntityKey>`);
  return `<?xml version="1.0" encoding="utf-8"?>
<Entity><Name LocalizedName="${xml(table.label)}" OriginalName="${xml(table.label)}">${name}</Name><EntityInfo><entity Name="${name}">
${label('LocalizedName', table.label)}
<attributes>
${Object.entries(columns).map(([column, facts]) => attribute(column, facts)).join('\n')}
</attributes>
<EntitySetName>${table.set}</EntitySetName>
<OwnershipTypeMask>${table.organizationOwned ? 'OrgOwned' : 'UserOwned'}</OwnershipTypeMask>
<HasRelatedNotes>${table.notes ? 'True' : 'False'}</HasRelatedNotes>
<ChangeTrackingEnabled>${table.changeTracking ? 1 : 0}</ChangeTrackingEnabled>
<PrimaryIdAttribute>${logical}id</PrimaryIdAttribute>
<PrimaryNameAttribute>${table.name.toLowerCase()}</PrimaryNameAttribute>
${keys.length ? `<EntityKeys>${keys.join('')}</EntityKeys>` : ''}
</entity></EntityInfo></Entity>
`;
}

const oneToMany = ({ name, from, column, target, navigation = column, cascadeDelete, hierarchical }) =>
  `<EntityRelationship Name="${name}"><EntityRelationshipType>OneToMany</EntityRelationshipType><IsCustomizable>1</IsCustomizable><IsHierarchical>${hierarchical ? 1 : 0}</IsHierarchical>
<ReferencingEntityName>${from}</ReferencingEntityName><ReferencedEntityName>${target}</ReferencedEntityName>
<CascadeAssign>NoCascade</CascadeAssign><CascadeDelete>${cascadeDelete ? 'Cascade' : 'RemoveLink'}</CascadeDelete>
<CascadeReparent>NoCascade</CascadeReparent><CascadeShare>NoCascade</CascadeShare><CascadeUnshare>NoCascade</CascadeUnshare>
<ReferencingAttributeName>${column}</ReferencingAttributeName>
<EntityRelationshipRoles><EntityRelationshipRole><NavigationPropertyName>${navigation}</NavigationPropertyName><RelationshipRoleType>1</RelationshipRoleType></EntityRelationshipRole><EntityRelationshipRole><NavigationPropertyName>${name}</NavigationPropertyName><RelationshipRoleType>0</RelationshipRoleType></EntityRelationshipRole></EntityRelationshipRoles></EntityRelationship>`;

export function writeSolution(root) {
  write(path.join(root, 'Other/Solution.xml'), `<?xml version="1.0" encoding="utf-8"?>
<ImportExportXml><SolutionManifest><UniqueName>PortaqorSample</UniqueName>${label('LocalizedName', 'Portaqor sample')}<Version>1.0.0.0</Version><Managed>0</Managed>
<Publisher><UniqueName>portaqorsample</UniqueName><CustomizationPrefix>smp</CustomizationPrefix><CustomizationOptionValuePrefix>19235</CustomizationOptionValuePrefix></Publisher></SolutionManifest></ImportExportXml>
`);
  const relationships = standardRelationships.map(oneToMany);
  for (const [name, table] of Object.entries(tables)) {
    write(path.join(root, `Entities/${name}/Entity.xml`), entity(name, table));
    for (const [column, facts] of Object.entries(table.columns))
      if (facts.type === 'lookup') relationships.push(oneToMany({ ...facts, name: facts.relationship, from: name, column }));
    if (table.notes)
      relationships.push(oneToMany({
        name: table.notes, from: 'Annotation', column: 'ObjectId', target: name,
        navigation: `objectid_${name.toLowerCase()}`, cascadeDelete: true,
      }));
  }
  for (const { name, first, second } of manyToMany)
    relationships.push(`<EntityRelationship Name="${name}"><EntityRelationshipType>ManyToMany</EntityRelationshipType><IsCustomizable>1</IsCustomizable>
<FirstEntityName>${first}</FirstEntityName><SecondEntityName>${second}</SecondEntityName><IntersectEntityName>${name}</IntersectEntityName>
<Entity1IntersectAttribute>${first}id</Entity1IntersectAttribute><Entity2IntersectAttribute>${second}id</Entity2IntersectAttribute></EntityRelationship>`);
  write(path.join(root, 'Entities/Contact/Entity.xml'), `<?xml version="1.0" encoding="utf-8"?>
<Entity><Name LocalizedName="Contact" OriginalName="Contact">Contact</Name><EntityInfo><entity Name="Contact"><attributes>
${Object.entries(contactColumns).map(([column, facts]) => attribute(column, facts)).join('\n')}
</attributes></entity></EntityInfo></Entity>
`);
  write(path.join(root, 'Other/Customizations.xml'), `<?xml version="1.0" encoding="utf-8"?>
<ImportExportXml><Entities /><EntityRelationships>
${relationships.join('\n')}
</EntityRelationships></ImportExportXml>
`);
  for (const [name, privileges] of Object.entries(securityRoles))
    write(path.join(root, `Roles/${name}.xml`), `<?xml version="1.0" encoding="utf-8"?>
<Role id="{${securityRoleId(name)}}" name="${xml(name)}"><RolePrivileges>
${privileges.map((privilege) => `<RolePrivilege name="${privilege}" level="Global" />`).join('\n')}
</RolePrivileges></Role>
`);
}

// ---------------------------------------------------------------- portals

const source = (name) => fs.readFileSync(new URL(`../pages/${name}`, import.meta.url), 'utf8');

// Home and Workspace are the smallest page that can call a backend by itself. The others use Portaqor's browser client.
const samples = { templates: [
  { name: 'Sample page', file: 'page.html' },
  { name: 'Sample header', file: 'header.html' },
  { name: 'Sample cases', file: 'cases.html' },
  { name: 'Sample orders', file: 'orders.html' },
  { name: 'Sample status', file: 'status.html' },
  { name: 'Sample case notes', file: 'case-notes.html' },
], pages: [
  { name: 'Home', url: '/', template: 'Sample page' },
  { name: 'Workspace', url: 'workspace', template: 'Sample page' },
  { name: 'Cases', url: 'cases', template: 'Sample cases' },
  { name: 'Orders', url: 'orders', template: 'Sample orders' },
  { name: 'Status', url: 'status', template: 'Sample status' },
  { name: 'Case notes', url: 'case-notes', template: 'Sample case notes' },
] };
const webFiles = ['sample.css', 'sample.js', 'sample-cases.js', 'sample-orders.js', 'sample-status.js'];
/** The address of the browser client on every portal. */
export const CLIENT = 'portaqor-client.js';

/** Use the package's core module even when a reused Compose volume holds several versions. */
export function readClient(client) {
  const stat = (name) => fs.statSync(name, { throwIfNoEntry: false });
  if (stat(client)?.isFile()) return fs.readFileSync(client, 'utf8');
  const manifest = path.join(client, 'package.json');
  const pkg = stat(manifest)?.isFile() && JSON.parse(fs.readFileSync(manifest, 'utf8'));
  if (pkg?.name === 'portaqor' || pkg?.name === '@portaqor/client') {
    const entry = pkg.exports?.['.']?.default;
    if (!/^\.\/dist\/portaqor-client-\d[\w.-]*\.js$/.test(entry)) throw new Error(`Invalid browser client entry in ${manifest}.`);
    const file = path.join(client, entry);
    if (stat(file)?.isFile()) return fs.readFileSync(file, 'utf8');
  } else {
    // A folder of extracted release files can have no package.json.
    const modules = [client, path.join(client, 'dist')].filter(folder => stat(folder)?.isDirectory())
      .flatMap(folder => fs.readdirSync(folder)
        .filter(name => /^portaqor-client-\d.*\.js$/.test(name) && !/\.(classic|browser)\.js$/.test(name))
        .map(name => path.join(folder, name)));
    if (modules.length > 1) throw new Error(`Several browser clients in ${client}. Select a file with --client or SAMPLE_CLIENT.`);
    if (modules.length === 1) return fs.readFileSync(modules[0], 'utf8');
  }
  console.warn(`There is no built browser client in ${client}. The pages Cases, Orders and Status will not work.`);
  return null;
}

/** The records of one portal with unprefixed keys: { kind, id, name, inactive?, content }. `client` is the client's text. */
function siteRecords(portal, settings = {}, client = null, own = null) {
  const { id } = portal;
  // A page of the developer, at /my-page. It comes last, so that no other record changes its id.
  const templates = own ? [...samples.templates, { name: 'Your page', source: own }] : samples.templates;
  const pages = own ? [...samples.pages, { name: 'Your page', url: 'my-page', template: 'Your page' }] : samples.pages;
  const records = [{ kind: 'publishingstate', id: id(3), name: 'Published', content: { isdefault: true, isvisible: true, displayorder: 1 } }];
  for (const [i, { name, file, source: text }] of templates.entries()) {
    records.push({ kind: 'webtemplate', id: id(0x300 + i), name, content: { source: text ?? source(file) } });
    if (pages.some((page) => page.template === name))
      records.push({ kind: 'pagetemplate', id: id(0x310 + i), name, content: { type: 756150001, isdefault: i === 0,
        usewebsiteheaderandfooter: false, entityname: 'adx_webpage', webtemplateid: id(0x300 + i) } });
  }
  const home = id(0x320);
  for (const [i, { name, url, template }] of pages.entries()) {
    const root = id(0x320 + 2 * i);
    const content = { title: name, partialurl: url, publishingstateid: id(3), hiddenfromsitemap: false,
      pagetemplateid: id(0x310 + templates.findIndex((entry) => entry.name === template)), ...(i > 0 ? { parentpageid: home } : {}) };
    records.push({ kind: 'webpage', id: root, name, content: { ...content, isroot: true } });
    records.push({ kind: 'webpage', id: id(0x321 + 2 * i), name, language: true, content: { ...content, isroot: false, rootwebpageid: root } });
  }
  const files = webFiles.map((name) => [name, source(name), name.endsWith('.css') ? 'text/css' : 'text/javascript']);
  if (client) files.push([CLIENT, client, 'text/javascript']);
  files.push(['mark.svg', source('mark.svg'), 'image/svg+xml']);
  for (const [i, [name, text, mimetype]] of files.entries())
    records.push({ kind: 'webfile', id: id(0x330 + i), name, text, mimetype,
      content: { partialurl: name, parentpageid: home, publishingstateid: id(3), hiddenfromsitemap: true } });
  const enabled = [...new Set(portal.permissions.map((entry) => entry.table))];
  Object.entries({
    'Authentication/Registration/LocalLoginEnabled': 'True',
    'Connector/ImplicitGrantFlowEnabled': 'True',
    'ImplicitGrantFlow/RegisteredClientId': 'portaqor',
    ...Object.fromEntries(enabled.flatMap((table) => [[`Webapi/${table}/enabled`, 'true'], [`Webapi/${table}/fields`, portalColumns(table).join(',')]])),
    ...settings,
  }).forEach(([name, value], i) => records.push({ kind: 'sitesetting', id: id(0x20 + i), name, content: { value, source: 0 } }));
  for (const role of portal.roles)
    records.push({ kind: 'webrole', id: role.id, name: role.name, inactive: role.inactive,
      content: { authenticatedusersrole: role.name === 'Authenticated Users', anonymoususersrole: role.name === 'Anonymous Users',
        ...(portal.authorization === 3
          ? { securityrole: nameBasedId(organizations.main.organizationId, `portal-web-role:${portal.websiteId}:${role.id}`.toLowerCase()) }
          : {}) } });
  for (const entry of portal.permissions) {
    const rights = Object.fromEntries(Object.entries(RIGHTS).filter(([, right]) => !entry.omit?.includes(right))
      .map(([letter, right]) => [right, entry.rights.includes(letter)]));
    const link = entry.relationship && { [`${entry.scope.toLowerCase()}relationship`]: entry.relationship };
    const parent = entry.parent && { parententitypermission: portal.permissions.find((other) => other.name === entry.parent).id };
    records.push({ kind: 'tablepermission', id: entry.id, name: entry.name, inactive: entry.inactive,
      content: { ...rights, entitylogicalname: entry.table, entityname: entry.name, scope: SCOPES[entry.scope],
        adx_entitypermission_webrole: entry.roles.map((name) => portal.roles.find((role) => role.name === name).id), ...link, ...parent,
        ...(entry.fetchXml ? { permissionfetchxml: entry.fetchXml } : {}) } });
  }
  return records;
}

const FILES = {
  publishingstate: ['publishingstate.yml', 'adx_publishingstateid', 'adx_name'],
  sitesetting: ['sitesetting.yml', 'adx_sitesettingid', 'adx_name'],
  webrole: ['webrole.yml', 'adx_webroleid', 'adx_name'],
};
const prefixed = (content) =>
  Object.fromEntries(Object.entries(content).map(([key, value]) => [key.startsWith('adx_') ? key : `adx_${key}`, value]));
const lifecycle = (record) => (record.inactive ? { statecode: 1, statuscode: 2 } : { statecode: 0, statuscode: 1 });

function writeStandardPortal(root, portal, records) {
  const { id } = portal;
  const yml = (file, value) => write(path.join(root, file), `${JSON.stringify(value, null, 2)}\n`);
  yml('website.yml', { adx_websiteid: portal.websiteId, adx_name: portal.name, adx_defaultlanguage: id(2), adx_website_language: 1033 });
  yml('websitelanguage.yml', [{ adx_websitelanguageid: id(2), adx_portallanguageid: id(2), adx_name: 'English',
    adx_languagecode: 'en-US', adx_lcid: 1033, adx_publishingstate: id(3) }]);
  for (const [kind, [file, idColumn, nameColumn]] of Object.entries(FILES))
    yml(file, records.filter((record) => record.kind === kind).map((record) => ({
      [idColumn]: record.id, [nameColumn]: record.name, ...prefixed(record.content), ...lifecycle(record) })));
  for (const record of records) {
    const slug = record.name.replaceAll(' ', '-');
    if (record.kind === 'tablepermission')
      yml(`table-permissions/${slug}.tablepermission.yml`, { adx_entitypermissionid: record.id, ...prefixed(record.content), ...lifecycle(record) });
    if (record.kind === 'pagetemplate')
      yml(`page-templates/${slug}.pagetemplate.yml`, { adx_pagetemplateid: record.id, adx_name: record.name, ...prefixed(record.content) });
    if (record.kind === 'webtemplate') {
      yml(`web-templates/${slug}/${slug}.webtemplate.yml`, { adx_webtemplateid: record.id, adx_name: record.name });
      write(path.join(root, `web-templates/${slug}/${slug}.webtemplate.source.html`), record.content.source);
    }
    if (record.kind === 'webfile') {
      yml(`web-files/${record.name}.webfile.yml`, { adx_webfileid: record.id, adx_name: record.name, ...prefixed(record.content),
        filename: record.name, mimetype: record.mimetype });
      write(path.join(root, `web-files/${record.name}`), record.text);
    }
    if (record.kind === 'webpage')
      yml(`web-pages/${slug}/${record.language ? `content-pages/${slug}.en-US.webpage.yml` : `${slug}.webpage.yml`}`, {
        adx_webpageid: record.id, adx_name: record.name, ...prefixed(record.content),
        ...(record.language ? { adx_webpagelanguageid: id(2) } : {}) });
  }
}

const TYPES = { publishingstate: 1, webpage: 2, webfile: 3, pagetemplate: 6, webtemplate: 8, sitesetting: 9, webrole: 11, tablepermission: 18 };

/**
 * How the enhanced data model stores a site component: the fields as JSON in one content column. Real sites hold this
 * text with and without spaces, so half of the rows have them: a search in the text must not work here either.
 */
const componentRow = (record) => ({
  powerpagecomponentid: record.id, name: record.name, powerpagecomponenttype: TYPES[record.kind],
  content: JSON.stringify(record.content, null, Number.parseInt(record.id.slice(-1), 16) % 2 ? 2 : 0), ...lifecycle(record),
});
const siteContent = (portal) => JSON.stringify({ defaultlanguage: portal.id(2), website_language: 1033 });
const languageContent = (portal) => JSON.stringify({ publishingstate: portal.id(3), systemlanguage: 1033 });

function writeEnhancedPortal(root, portal, records) {
  const { id } = portal;
  const site = `<powerpagesiteid><powerpagesiteid>${portal.websiteId}</powerpagesiteid></powerpagesiteid>`;
  write(path.join(root, 'Assets/powerpagesites.xml'), `<powerpagesites><powerpagesite powerpagesiteid="${portal.websiteId}">
<content>${siteContent(portal)}</content><datamodelversion>2.0</datamodelversion>
<enhancedauthorization>${portal.authorization}</enhancedauthorization><name>${portal.name}</name><statecode>0</statecode><statuscode>1</statuscode>
</powerpagesite></powerpagesites>
`);
  write(path.join(root, 'Assets/powerpagesitelanguages.xml'), `<powerpagesitelanguages><powerpagesitelanguage powerpagesitelanguageid="${id(2)}">
<content>${languageContent(portal)}</content><displayname>English</displayname><languagecode>en-US</languagecode>
<lcid>1033</lcid><name>English</name>${site}<statecode>0</statecode><statuscode>1</statuscode></powerpagesitelanguage></powerpagesitelanguages>
`);
  for (const record of records) {
    const row = componentRow(record);
    write(path.join(root, `powerpagecomponents/${record.id}/powerpagecomponent.xml`), `<powerpagecomponent powerpagecomponentid="${record.id}">
<content>${xml(row.content)}</content><name>${xml(row.name)}</name><powerpagecomponenttype>${row.powerpagecomponenttype}</powerpagecomponenttype>${site}
${record.language ? `<powerpagesitelanguageid><powerpagesitelanguageid>${id(2)}</powerpagesitelanguageid></powerpagesitelanguageid>` : ''}
${record.text ? `<filecontent mimetype="${record.mimetype}">${record.name}</filecontent>` : ''}
<statecode>${row.statecode}</statecode><statuscode>${row.statuscode}</statuscode></powerpagecomponent>
`);
    if (record.text) write(path.join(root, `powerpagecomponents/${record.id}/filecontent/${record.name}`), record.text);
  }
}

/** One table permission as its Dataverse row, with changed rights: what a test sends to change or restore it. */
export function permissionRow(portal, name, changes) {
  const { id, content, ...record } = siteRecords(portal).find((entry) => entry.kind === 'tablepermission' && entry.name === name);
  const { adx_entitypermission_webrole: roles, ...fields } = { ...content, ...changes };
  if (portal.dataModel === 'enhanced')
    return { set: 'powerpagecomponents', id, row: { content: JSON.stringify({ ...fields, adx_entitypermission_webrole: roles }) } };
  const rights = Object.fromEntries(Object.values(RIGHTS).map((right) => [`adx_${right}`, fields[right]]));
  return { set: 'adx_entitypermissions', id, row: { ...rights, adx_scope: fields.scope, ...lifecycle(record) } };
}

export function writePortal(root, key, settings, client, page) {
  const portal = portals[key];
  const write = portal.dataModel === 'enhanced' ? writeEnhancedPortal : writeStandardPortal;
  write(root, portal, siteRecords(portal, settings, client, page));
}

/** The rows of one organization that are not in a portal export. Mirage fills the tables of a site from the export itself. */
export function websiteRows(keys) {
  const rows = { powerpagesusermapping: [], adx_entitypermission_webrole: [] };
  for (const portal of keys.map((key) => portals[key])) {
    if (portal.dataModel === 'standard') {
      for (const { id, content } of siteRecords(portal).filter((record) => record.kind === 'tablepermission'))
        for (const role of content.adx_entitypermission_webrole)
          rows.adx_entitypermission_webrole.push({
            adx_entitypermission_webroleid: `${id.slice(0, 24)}${id.slice(-6)}${role.slice(-6)}`, adx_entitypermissionid: id, adx_webroleid: role });
      continue;
    }
    // An active row without a contact and a user, as seen on a real site without enhanced authorization. It maps nobody.
    if (portal.authorization === 0)
      rows.powerpagesusermapping.push({ powerpagesusermappingid: portal.id(6), siteid: portal.websiteId, statecode: 0, statuscode: 1 });
  }
  return rows;
}
