// A proxy between the page and the backend that holds responses back, as some company networks have them: it compresses the
// stream, and the compression keeps the bytes until it has enough of them.
import { caseId } from '../../samples/environment/mirage/model.mjs';
import { rows, unique, update } from './data.mjs';
import { calls, compose, expect, test } from './pw.mjs';

const CONFIGURATION = '/etc/nginx/conf.d/default.conf';

test('when a proxy holds the stream back, the page asks instead and still follows', async ({ open }) => {
  test.setTimeout(180_000);
  const exec = (command) => compose('exec', '-T', 'proxy', 'sh', '-c', command);
  exec(`cp ${CONFIGURATION} /tmp/streaming.conf`);
  // Also when the backend asks the proxy to pass its answer on at once.
  exec(`sed -i 's#proxy_http_version 1.1;#proxy_http_version 1.1; proxy_buffering on; proxy_ignore_headers X-Accel-Buffering; `
    + `gzip on; gzip_types text/event-stream; gzip_proxied any; gzip_min_length 0;#' ${CONFIGURATION} && nginx -s reload`);
  const id = caseId(7);
  const [{ smp_title: before }] = await rows(`smp_cases?$select=smp_title&$filter=smp_caseid eq ${id}`);
  try {
    const page = await open('ada');
    const asked = calls(page);
    const row = page.locator('#cases tr').filter({ hasText: 'C-1007' });
    await expect(row).toBeVisible();
    // The stream shows nothing for five seconds, and the client turns to asking every five seconds.
    await expect.poll(() => asked.filter((call) => call.url.endsWith('/v1/customers/events') && call.headers.accept === 'application/json; presence=1').length,
      { timeout: 60_000 }).toBeGreaterThanOrEqual(2);
    const title = `Heard by asking ${unique()}`;
    const changed = Date.now();
    await update(`smp_cases(${id})`, { smp_title: title });
    await expect(row).toContainText(title, { timeout: 30_000 });
    expect(Date.now() - changed, 'a change arrives with the next question').toBeLessThan(10_000);
  } finally {
    await update(`smp_cases(${id})`, { smp_title: before });
    exec(`cp /tmp/streaming.conf ${CONFIGURATION} && nginx -s reload`);
  }
});
