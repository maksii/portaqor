import { readFile } from 'node:fs/promises';
import { ada } from '../../testing/index.ts';
import { expect, test, version, type Portal } from './portal.ts';

const sdk = await readFile(new URL('../../node_modules/@microsoft/signalr/dist/browser/signalr.min.js', import.meta.url), 'utf8');

async function start(portal: Portal, visitor: boolean) {
  portal.fake.pages['/signalr.js'] = { headers: { 'Content-Type': 'text/javascript' }, text: sdk };
  if (visitor) portal.fake.jobs.set(ada, { id: ada, state: 'queued', version: 1 });
  const scripts = visitor ? '' : `
    <script src="/portaqor-client-${version}.browser.classic.js"></script>
    <script src="/portaqor-client-${version}.core.classic.js"></script>`;
  const imports = visitor ? `
    import { createClient } from '/portaqor-client-${version}.js';
    import { signalR as adapter } from '/portaqor-client-${version}.browser.js';`
    : 'const { createClient } = PortaqorCore, adapter = PortaqorBrowser.signalR;';
  await portal.open(`
    <script src="/signalr.js"></script>
    ${scripts}
    <script type="module">
      ${imports}
      const app = createClient({
        url: 'https://api.example.com', site: 'customers', ${visitor ? '' : "clientId: 'portaqor',"}
        liveTransport: adapter(signalR),
      });
      app.follow(${visitor ? `{ jobs: [app.job('${ada}', 'a'.repeat(43))] }` : '{ messages: true }'}, {
        onMessage(message) { document.title = message.data.text; app.close(); },
        onEnd(error) { if (error.code !== 'closed') document.title = error.code; },
      });
    </script>`);
}

// Exercise the actual Microsoft browser SDK against a small SignalR JSON peer.
function reply(body: string, visitor: boolean): string {
  const frames = [];
  for (const line of body.split('\x1e').filter(Boolean)) {
    const frame = JSON.parse(line);
    if (frame.protocol === 'json') frames.push({});
    if (frame.type !== 4) continue;
    expect(frame.target).toBe('Follow');
    const [input] = frame.arguments;
    expect(input.site).toBe('customers');
    expect(input.client).toBe(version);
    if (visitor) {
      expect(input.authorization).toBeNull();
      expect(input.jobKey).toBe('a'.repeat(43));
    } else {
      expect(input.authorization?.startsWith('Bearer ')).toBe(true);
      expect(input.jobKey).toBeNull();
    }
    expect(JSON.parse(input.body)).toEqual({ jobs: visitor ? [ada] : [], scopes: [], after: null });
    const data = 'event: ready\ndata: {"refused":[]}\n\nevent: message\ndata: {"type":"hello","data":{"text":"Delivered ✨"}}\n\n';
    frames.push({ type: 2, invocationId: frame.invocationId, item: { status: 200, data } });
  }
  return frames.map(frame => JSON.stringify(frame) + '\x1e').join('');
}

for (const visitor of [true, false]) {
  const kind = visitor ? 'visitor job on the full module' : 'contact on the classic core client';
  test('the browser SDK connects directly and sends credentials only in Follow for a ' + kind, async ({ portal, page }) => {
    const addresses: string[] = [];
    await page.routeWebSocket('**/v1/signalr*', socket => {
      addresses.push(socket.url());
      socket.onMessage(body => {
        const answer = reply(String(body), visitor);
        if (answer) socket.send(answer);
      });
    });
    await start(portal, visitor);
    await expect(page).toHaveTitle('Delivered ✨');
    expect(addresses).toEqual([portal.fake.apiUrl.replace(/^http/, 'ws') + '/v1/signalr']);
    expect(portal.addresses.some(url => /signalr\/negotiate|\/events/.test(url))).toBe(false);
    expect(portal.fake.tokenRequests).toHaveLength(visitor ? 0 : 1);
    expect(portal.problems).toEqual([]);
  });
}
