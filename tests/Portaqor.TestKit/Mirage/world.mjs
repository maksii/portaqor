// Prints the sample's invented world as JSON, so that a test can load the same tables and rows into FakeDataverse.
// Usage: node world.mjs <path of samples/environment/mirage/model.mjs>
import { pathToFileURL } from 'node:url';

const { manyToMany, organizations, portals, securityRoles, tables } = await import(pathToFileURL(process.argv[2]).href);
console.log(JSON.stringify({ tables, manyToMany, organizations, portals, securityRoles }));
