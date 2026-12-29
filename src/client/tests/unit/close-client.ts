// Run in a child process so an open timer or stream keeps the test from completing.
import { createClient } from '../../src/index.ts';

const client = createClient({
  url: process.env['FAKE_API']!,
  site: 'customers',
  clientId: 'portaqor',
  tokenProvider: () => Promise.resolve(process.env['FAKE_TOKEN']!),
});
console.log(await client.run('x'));
client.close();
