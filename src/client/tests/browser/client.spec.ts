import type { Client, JobState } from '../../src/index.ts';
import { ada, bram, problem } from '../../testing/index.ts';
import { clientPage, expect, readLog, test, version } from './portal.ts';

declare const portaqor: Client;
declare const Portaqor: typeof import('../../src/index.ts');
declare const follow: (topics: object) => { close(): void };

const scope = { scopes: [{ name: 'case', key: ada }] };

test('the module runs under the default policy, asks for permission once and leaves no trace of the token', async ({ page, portal, browserName }) => {
  portal.fake.operations['case.update'] = call => ({ json: { title: call.json.title } });
  await portal.open(clientPage(`clientId: 'portaqor', information: { page: '/cases', city: 'Köln' }`));
  const hostile = '<img src=x onerror=alert(1)>';
  const run = (title: string) => page.evaluate(value => portaqor.run('case.update', { title: value }), title);
  expect(await run(hostile)).toEqual({ title: hostile });
  expect(await run('b')).toEqual({ title: 'b' });
  if (browserName === 'chromium') {
    expect(portal.fake.preflights).toBe(1);
  }
  const [call] = portal.fake.calls;
  expect(call?.headers['origin']).toBe(portal.fake.portalUrl);
  expect(call?.headers['cookie']).toBeUndefined();

  const token = call?.headers['authorization']?.replace('Bearer ', '') ?? '';
  expect(token.length).toBeGreaterThan(100);
  const stored = await page.evaluate(async () =>
    JSON.stringify([
      { ...localStorage }, { ...sessionStorage }, document.cookie, await indexedDB.databases(), await caches.keys(),
      history.state, history.length, location.href, document.documentElement.outerHTML, window.name,
    ]),
  );
  expect(stored).not.toContain(token);
  expect(await page.context().cookies()).toEqual([]);
  expect(portal.addresses.join()).not.toContain(token);
  expect(portal.addresses.filter(address => address.includes('?'))).toEqual([]);
  expect(portal.problems).toEqual([]);
});

test('the classic script sets one global', async ({ page, portal }) => {
  portal.fake.operations['x'] = () => ({ json: 1 });
  await portal.open(`<script src="/portaqor-client-${version}.classic.js"></script>
    <script>window.client = Portaqor.createClient({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });</script>`);
  expect(await page.evaluate(() => (window as unknown as { client: Client }).client.run('x'))).toBe(1);
  expect(await page.evaluate(() => Portaqor.version)).toBe(version);
  expect(portal.problems).toEqual([]);
});

test('a policy of the site with connect-src needs the address of Portaqor', async ({ page, portal }) => {
  portal.fake.operations['x'] = () => ({ json: 1 });
  const run = () => page.evaluate(() => portaqor.run('x').catch((error: { code: string }) => error.code));
  const policy = (connect: string) => `script-src 'self' 'nonce-abc'; connect-src ${connect}`;
  await portal.open(clientPage(), { policy: policy(`'self' ${portal.fake.apiUrl}`) });
  expect(await run()).toBe(1);
  expect(portal.problems).toEqual([]);
  await portal.open(clientPage(), { policy: policy(`'self'`) });
  expect(await run()).toBe('network');
  expect(portal.problems.length).toBeGreaterThan(0);
});

test('both answers of a portal without a signed-in user are recognized', async ({ page, portal }) => {
  const run = () => page.evaluate(() => portaqor.run('x').catch((error: { code: string }) => error.code));
  await portal.open(clientPage());
  portal.fake.user = null;
  expect(await run()).toBe('sign_in');
  portal.fake.pages['/SignIn'] = { headers: { 'Content-Type': 'text/html' }, text: '<h1>Sign in</h1>' };
  portal.fake.tokenAnswer = () => ({ status: 302, headers: { Location: '/SignIn' } });
  expect(await run()).toBe('sign_in');
  expect(portal.fake.visits).not.toContain('/SignIn');
  expect(portal.fake.calls).toEqual([]);
});

test('files travel in both directions and are saved, never shown', async ({ page, portal }) => {
  const { fake } = portal;
  fake.operations['case.files.upload'] = () => ({ json: { id: 'f1' } });
  fake.operations['case.files.download'] = () => ({
    headers: { 'Content-Type': 'text/html', 'Content-Disposition': `attachment; filename*=UTF-8''%C3%BCber%2F1.html` },
    text: '<script>document.title = "taken over"</script>',
  });
  await portal.open(clientPage());
  await page.evaluate(id => portaqor.run('case.files.upload', { id }, { file: new File(['x'.repeat(100_000)], 'big.txt') }), ada);
  expect(fake.calls[0]?.parts).toEqual(['input', 'file']);
  expect(fake.calls[0]?.json).toEqual({ id: ada });
  expect(fake.calls[0]?.body.match(/x{1000}/g)?.length).toBe(100);

  const saved = page.waitForEvent('download');
  await page.evaluate(async () => Portaqor.saveFile(await portaqor.download('case.files.download', {})));
  expect((await saved).suggestedFilename()).toBe('über_1.html');
  expect(await page.title()).toBe('Portal');
  expect(portal.problems).toEqual([]);
});

test('a large file tells how much has left, and the sign of an upload goes off after success, failure and abort', async ({ page, portal }) => {
  const { fake } = portal;
  fake.operations['upload'] = call => call.json.fail ? problem(413, 'too_large', {}, { 'Retry-After': '7' })
    : call.json.wait ? { hang: true } : call.json.empty ? { status: 204 } : { json: { parts: call.parts, size: call.body.length } };
  await portal.open(clientPage());
  const size = 24 * 1024 * 1024;
  fake.uploadDelay = 2;
  const results = await page.evaluate(async size => {
    const file = new File(['x'.repeat(size)], 'big.txt');
    const upload = async (input: object, signal?: AbortSignal) => {
      const values: number[] = [];
      let total = 0;
      const call = portaqor.run<{ size: number; parts: string[] }>('upload', input, {
        file, signal, onUploadProgress: (sent, all) => { values.push(sent); total = all; },
      });
      const during = portaqor.uploading;
      const outcome = await call.then(value => value, error => ({ code: error.code, name: error.name, retryAfter: error.retryAfter }));
      return { values, total, during, after: portaqor.uploading, outcome };
    };
    const controller = new AbortController();
    const done = await upload({});
    const empty = await upload({ empty: true });
    const failed = await upload({ fail: true });
    const waiting = upload({ wait: true }, controller.signal);
    setTimeout(() => controller.abort(), 1000);
    return { done, empty, failed, aborted: await waiting };
  }, size);
  const { done, empty, failed, aborted } = results;
  for (const { during, after } of [done, empty, failed, aborted]) expect([during, after]).toEqual([true, false]);
  expect(done.total).toBe(size);
  expect(new Set(done.values).size).toBeGreaterThan(3);
  expect(done.values).toEqual([...done.values].sort((a, b) => a - b));
  expect(done.values.at(-1)).toBe(size);
  expect(done.outcome).toMatchObject({ parts: ['input', 'file'] });
  expect((done.outcome as { size: number }).size).toBeGreaterThan(size);
  expect(empty.outcome).toBeUndefined();
  expect(failed.outcome).toMatchObject({ code: 'too_large', retryAfter: 7 });
  expect(aborted.outcome).toMatchObject({ name: 'AbortError' });
  // Like every other call it carries the token and no cookie.
  const [call] = fake.callsTo('operations/upload');
  expect(call?.headers['authorization']).toMatch(/^Bearer /);
  expect(call?.headers['cookie']).toBeUndefined();
  expect(portal.problems).toEqual([]);
});

test('a stream delivers at once and continues after every kind of end', async ({ page, portal }) => {
  const { fake } = portal;
  await portal.open(clientPage());
  // Fix only the retry delays. The portal still receives fresh nonces and state.
  await page.evaluate(() => {
    const random = crypto.getRandomValues.bind(crypto);
    crypto.getRandomValues = words => {
      if (!(words instanceof Uint32Array)) return random(words);
      words.fill(50);
      return words;
    };
  });
  await page.evaluate(topics => void follow(topics), scope);
  await expect.poll(() => readLog(page)).toEqual(['live', 'ready']);
  let count = 0;
  for (const end of ['time', 'closed', 'dropped']) {
    const stream = fake.lastStream;
    stream.send('changed', { scope: 'case', key: ada }, `p${++count}`);
    await expect.poll(async () => (await readLog(page)).filter(line => line.startsWith('changed')).length, { timeout: 2000 }).toBe(count);
    if (end === 'dropped') {
      stream.drop();
    } else {
      stream.end(end === 'time' ? 'time' : undefined);
    }
    await expect.poll(() => fake.streams.length, { timeout: 12_000 }).toBe(count + 1);
    expect(fake.lastStream.call.json.after).toBe(`p${count}`);
  }
  expect((await readLog(page)).filter(line => line === 'ready')).toHaveLength(1);
  expect(portal.problems).toEqual([]);
});

test('closing a subscription closes the connection', async ({ page, portal }) => {
  await portal.open(clientPage());
  await page.evaluate(topics => void Object.assign(window, { subscription: follow(topics) }), scope);
  await expect.poll(() => readLog(page)).toContain('ready');
  await page.evaluate(() => (window as unknown as { subscription: { close(): void } }).subscription.close());
  await expect.poll(() => portal.fake.lastStream.closed).toBe(true);
});

test('a frozen server is noticed after 40 seconds', async ({ page, portal }) => {
  await page.clock.install();
  await portal.open(clientPage());
  await page.evaluate(topics => void follow(topics), scope);
  await expect.poll(() => readLog(page)).toContain('ready');
  await page.clock.fastForward(30_000);
  await page.waitForTimeout(300);
  expect(portal.fake.lastStream.closed).toBe(false);
  await page.clock.fastForward(11_000);
  await expect.poll(() => portal.fake.streams[0]?.closed).toBe(true);
  await page.clock.fastForward(5_000);
  await expect.poll(() => portal.fake.streams.length).toBe(2);
});

test('a proxy that holds the stream back: the page asks every 5 seconds', async ({ page, portal }) => {
  const { fake } = portal;
  fake.onStream = () => {};
  fake.onPoll = call => ({
    json: {
      events: call.json.after === null ? [] : [{ id: '3', event: 'changed', data: { scope: 'case', key: ada } }],
      position: '3', reset: null, refused: [],
    },
  });
  await portal.open(clientPage());
  const started = Date.now();
  await page.evaluate(topics => void follow(topics), scope);
  await expect.poll(() => readLog(page), { timeout: 8_000 }).toEqual(['polling', 'ready']);
  expect(Date.now() - started).toBeGreaterThan(4_500);
  await expect.poll(() => readLog(page), { timeout: 8_000 }).toContain(`changed ${ada}`);
  expect(fake.streams).toHaveLength(1);
});

test('a hidden tab closes its stream after 30 seconds and continues when it is shown', async ({ page, portal }) => {
  // A browser without a window never hides a tab by itself, so the page is told that it did.
  const show = (state: string) =>
    page.evaluate(value => {
      Object.defineProperty(document, 'visibilityState', { value, configurable: true });
      document.dispatchEvent(new Event('visibilitychange'));
    }, state);
  await page.clock.install();
  await portal.open(clientPage());
  await page.evaluate(topics => void follow(topics), scope);
  await expect.poll(() => readLog(page)).toContain('ready');
  await show('hidden');
  await page.clock.fastForward(29_000);
  expect(portal.fake.lastStream.closed).toBe(false);
  await page.clock.fastForward(2_000);
  await expect.poll(() => portal.fake.lastStream.closed).toBe(true);
  await show('visible');
  await expect.poll(() => portal.fake.streams.length).toBe(2);
  expect(portal.fake.lastStream.call.json.after).toBe('1');
  await expect.poll(() => readLog(page)).toEqual(['live', 'ready', 'paused', 'live', 'reset']);
  expect(portal.fake.tokenRequests).toHaveLength(2);
});

test('a hidden tab that others count on keeps its stream', async ({ page, portal }) => {
  portal.fake.onStream = stream => stream.send('ready', { refused: [], present: true }, '1');
  await page.clock.install();
  await portal.open(clientPage());
  await page.evaluate(topics => void follow(topics), scope);
  await expect.poll(() => readLog(page)).toContain('ready');
  await page.evaluate(() => {
    Object.defineProperty(document, 'visibilityState', { value: 'hidden', configurable: true });
    document.dispatchEvent(new Event('visibilitychange'));
  });
  await page.clock.fastForward(35_000);
  portal.fake.lastStream.send('changed', { scope: 'case', key: ada }, '2');
  await expect.poll(() => readLog(page)).toContain(`changed ${ada}`);
  expect(portal.fake.lastStream.closed).toBe(false);
  expect(await readLog(page)).not.toContain('paused');
});

test('typing only in a frame of the same site keeps the page active, and a frame of another site changes nothing', async ({ page, portal }) => {
  const { fake } = portal;
  fake.pages['/dialog'] = { headers: { 'Content-Type': 'text/html' }, text: '<!doctype html><input autofocus>' };
  fake.operations['x'] = () => ({ json: 1 });
  await page.clock.install();
  await portal.open(`<iframe name="other" src="data:text/html,<input>"></iframe>${clientPage()}`);
  await page.evaluate(topics => void follow(topics), scope);
  await expect.poll(() => readLog(page)).toContain('ready');
  // Dialogs open later than the client, and they navigate.
  await page.evaluate(() => {
    const frame = document.createElement('iframe');
    frame.name = 'dialog';
    frame.src = '/dialog';
    document.querySelector('main')!.append(frame);
  });
  const field = page.frameLocator('iframe[name=dialog]').locator('input');
  await field.focus();
  for (let i = 0; i < 3; i++) {
    await page.clock.fastForward(20 * 60_000);
    await field.press('a');
  }
  // A connection that goes on at its position tells the page nothing, so the server counts. An idle page opens no other one.
  const connections = fake.callsTo('events').length;
  fake.lastStream.end('time');
  await expect.poll(async () => {
    await page.clock.runFor(1_000);
    return fake.callsTo('events').length;
  }).toBeGreaterThan(connections);
  expect(await page.evaluate(() => portaqor.run('x'))).toBe(1);
  expect(await readLog(page)).not.toContain('idle');

  // This page cannot see input in a frame of another site, so it still becomes idle, and nothing throws.
  await page.frameLocator('iframe[name=other]').locator('input').focus();
  await page.clock.fastForward(20 * 60_000);
  await page.keyboard.press('b');
  await page.clock.fastForward(15 * 60_000);
  fake.lastStream.end('time');
  await expect.poll(async () => {
    await page.clock.runFor(1_000);
    return readLog(page);
  }).toContain('idle');
  expect(portal.problems).toEqual([]);
});

test('nobody at the page for 30 minutes: no more tokens until there is input', async ({ page, portal }) => {
  await page.clock.install();
  await portal.open(clientPage());
  await page.evaluate(topics => void follow(topics), scope);
  await expect.poll(() => readLog(page)).toContain('ready');
  await page.clock.fastForward(31 * 60_000);
  portal.fake.lastStream.end('time');
  await expect.poll(async () => {
    await page.clock.runFor(1_000);
    return readLog(page);
  }).toContain('idle');
  const requests = portal.fake.tokenRequests.length;
  await page.clock.fastForward(5 * 60_000);
  await page.waitForTimeout(300);
  expect(portal.fake.tokenRequests).toHaveLength(requests);
  await page.keyboard.press('Shift');
  await expect.poll(async () => (await readLog(page)).slice(-3)).toEqual(['active', 'live', 'reset']);
  expect(portal.fake.tokenRequests).toHaveLength(requests + 1);
});

test('a second tab with another user stops the first one', async ({ page, portal, context }) => {
  const { fake } = portal;
  fake.operations['x'] = () => ({ json: 1 });
  await portal.open(clientPage());
  await page.evaluate(topics => void follow(topics), scope);
  await expect.poll(() => readLog(page)).toContain('ready');
  const first = fake.lastStream;

  const second = await context.newPage();
  await portal.open(clientPage(), { page: second });
  await second.evaluate(topics => void follow(topics), scope);
  await expect.poll(() => readLog(second)).toContain('ready');
  expect(fake.streams).toHaveLength(2);
  expect(await readLog(page)).toEqual(['live', 'ready']);

  fake.user = bram;
  await portal.open(clientPage(), { page: second });
  await second.evaluate(() => portaqor.run('x'));
  await expect.poll(() => readLog(page)).toEqual(['live', 'ready', 'paused', 'end other_user', 'otheruser']);
  await expect.poll(() => first.closed).toBe(true);
  expect(await page.evaluate(() => portaqor.run('x').catch((error: { code: string }) => error.code))).toBe('other_user');
});

test('tokens of one second never lead to a refused call', async ({ page, portal }) => {
  portal.fake.lifetime = 1;
  portal.fake.operations['x'] = () => ({ json: 1 });
  await portal.open(clientPage());
  await page.evaluate(async () => {
    for (let end = Date.now() + 5_000; Date.now() < end; await new Promise(done => setTimeout(done, 50))) {
      await portaqor.run('x');
    }
  });
  expect(portal.fake.refusedTokens).toBe(0);
  expect(portal.fake.tokenRequests.length).toBeGreaterThan(5);
});

test('errors arrive with their details across origins', async ({ page, portal }) => {
  portal.fake.operations['x'] = () => problem(429, 'limited', {}, { 'Retry-After': '9' });
  await portal.open(clientPage());
  const error = await page.evaluate(() =>
    portaqor.run('x').catch((e: InstanceType<typeof Portaqor.PortaqorError>) => ({ ...e, is: e instanceof Portaqor.PortaqorError })),
  );
  expect(error).toMatchObject({ is: true, code: 'limited', status: 429, retryAfter: 9, reference: '7KQ2-M4XD' });
});

test('a visitor follows a job with its key', async ({ page, portal }) => {
  const { fake } = portal;
  await portal.open(clientPage(''));
  const finished = page.evaluate(async () => {
    const job = await portaqor.startJob('case.report', {});
    return { key: job.key, end: await job.finished() };
  });
  await expect.poll(() => fake.streams.length).toBe(1);
  const [id] = [...fake.jobs.keys()] as [string];
  fake.jobs.set(id, { id, type: 'case.report', state: 'succeeded', version: 2, result: { pages: 3 } });
  fake.lastStream.send('job', { id, state: 'succeeded', version: 2 }, '2');
  const { key, end } = (await finished) as { key: string; end: JobState };
  expect(end.result).toEqual({ pages: 3 });
  expect(fake.lastStream.call.headers['portaqor-job-key']).toBe(key);
  expect(fake.tokenRequests).toEqual([]);
});

test('input without a key press in a nested dialog also counts as activity', async ({ page, portal }) => {
  const { fake } = portal;
  fake.pages['/dialog'] = { headers: { 'Content-Type': 'text/html' }, text: '<!doctype html><iframe src="/editor"></iframe>' };
  fake.pages['/editor'] = { headers: { 'Content-Type': 'text/html' }, text: '<!doctype html><input>' };
  fake.operations['read'] = () => ({ json: true });
  await page.clock.install();
  await portal.open(`<iframe src="/dialog"></iframe>${clientPage()}`);
  const field = page.frameLocator('iframe').frameLocator('iframe').locator('input');
  await field.focus();
  await page.clock.fastForward(20 * 60_000);
  // Dictation and some on-screen keyboards send only an input event.
  await field.dispatchEvent('input', { bubbles: true });
  await page.clock.fastForward(15 * 60_000);
  expect(await page.evaluate(() => portaqor.run('read'))).toBe(true);
  expect(portal.problems).toEqual([]);
});

test('a page may ignore same-origin frame input and set its own idle threshold', async ({ page, portal }) => {
  portal.fake.pages['/editor'] = { headers: { 'Content-Type': 'text/html' }, text: '<!doctype html><input>' };
  portal.fake.operations['read'] = () => ({ json: true });
  await page.clock.install();
  await portal.open(`<iframe src="/editor"></iframe>${clientPage("clientId: 'portaqor', frameInput: false, idleAfter: 6")}`);
  const field = page.frameLocator('iframe').locator('input');
  await field.focus();
  await page.clock.fastForward(4_000);
  await field.dispatchEvent('input', { bubbles: true });
  await page.clock.fastForward(4_000);
  expect(await page.evaluate(() => portaqor.run('read').catch(error => error.code))).toBe('idle');
  await page.locator('main').dispatchEvent('input', { bubbles: true });
  expect(await page.evaluate(() => portaqor.run('read'))).toBe(true);
  expect(portal.problems).toEqual([]);
});

test('a hung operation warns after five seconds and ends after one minute without resending', async ({ page, portal }) => {
  portal.fake.operations['order.hang'] = () => ({ hang: true });
  await page.clock.install();
  await portal.open(clientPage(''));
  await page.evaluate(() => {
    const { log } = window as unknown as { log: string[] };
    void portaqor.run('order.hang', {}, { onSlow: () => log.push('slow') })
      .catch(error => log.push(error.code));
  });
  await expect.poll(() => portal.fake.calls.length).toBe(1);
  await page.clock.fastForward(5_000);
  expect(await readLog(page)).toEqual(['slow']);
  await page.clock.fastForward(55_000);
  await expect.poll(() => readLog(page)).toEqual(['slow', 'network']);
  expect(portal.fake.calls).toHaveLength(1);
  expect(portal.problems).toEqual([]);
});
