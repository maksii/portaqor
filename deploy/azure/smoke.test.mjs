// node --test deploy/azure/smoke.test.mjs. Run the entire smoke script without a tenant or a four-minute wait.
import assert from 'node:assert/strict';
import test from 'node:test';

for (const state of ['succeeded', 'running', 'queued', 'failed']) {
  test(`job state at stream opening is ${state}`, async (t) => {
    const { argv, exitCode, env } = process;
    t.after(() => { process.argv = argv; process.exitCode = exitCode; process.env = env; });
    process.env = { ...env, PORTAQOR_TOKEN: '' };
    const origin = 'https://portal.example';
    process.argv = ['node', 'smoke.mjs', 'url=https://host.example', `origin=${origin}`, 'site=portal', 'case-number=1', 'postcode=12345'];
    const id = '00000000-0000-4000-8000-000000000001';
    let jobKey, now = 0, reads = 0;
    t.mock.method(Date, 'now', () => now);
    t.mock.method(console, 'log', () => {});
    t.mock.method(globalThis, 'fetch', async ({ protocol, pathname }, { method, headers, body }) => {
      if (protocol === 'http:') return new Response(null, { status: 301 });
      if (pathname.startsWith('/health/')) return new Response('ok');
      if (pathname.startsWith('/admin')) return Response.redirect('https://login.microsoftonline.com/');
      if (method === 'OPTIONS') return new Response(null, { status: 204, headers: { 'Access-Control-Allow-Origin': origin } });
      if (pathname.endsWith('/case.list')) return new Response(null, { status: headers.Origin === origin ? 401 : 403 });
      if (pathname.endsWith('/case.status')) return new Response(null, { status: JSON.parse(body).postcode === '12345' ? 200 : 403 });
      if (pathname.endsWith('/case.report')) {
        jobKey = headers['Idempotency-Key'];
        assert.ok(jobKey);
        return Response.json({ id }, { status: 202 });
      }
      if (pathname.endsWith('/events')) {
        assert.equal(headers['Portaqor-Job-Key'], jobKey);
        assert.deepEqual(JSON.parse(body).jobs, [id]);
        async function* events() {
          yield 'event: rea';
          yield 'dy\ndata: {"refused":[]}\n\n';
          if (state === 'running') yield `event: job\ndata: {"id":"${id}","state":"succeeded","version":2}\n\n`;
          if (state === 'queued') yield 'event: reset\ndata: {"reason":"position"}\n\n';
          if (state === 'failed') yield `event: job\ndata: {"id":"${id}","state":"succeeded","version":0}\n\n`;
          yield ': alive\n\n'.repeat(13);
          now = 200_000;
          yield 'event: end\ndata: {"reason":"time"}\n\n';
        }
        return new Response(events());
      }
      if (pathname === `/v1/portal/jobs/${id}`) {
        assert.equal(method, 'GET');
        assert.equal(headers['Portaqor-Job-Key'], jobKey);
        assert.equal(now, 0);
        reads++;
        return Response.json({ id, state: reads === 1 ? state : 'succeeded', version: reads });
      }
      if (pathname.endsWith('/case-changed')) return new Response(null, { status: 401 });
      assert.fail(`unexpected request ${pathname}`);
    });
    await import(`./smoke.mjs?${state}`);
    assert.equal(process.exitCode, state === 'failed' ? 1 : 0);
    assert.equal(reads, state === 'queued' ? 2 : 1);
  });
}
