// Parts of the running system are stopped and started again while pages are open. The pages that are open must go on.
import { caseId } from '../../samples/environment/mirage/model.mjs';
import { rows, unique, update } from './data.mjs';
import { choose, composeLater, composeProxy, expect, orderNumberFile, startImport, test } from './pw.mjs';

/** 200 when PostgreSQL and Dataverse answer the instance that is asked, 503 when one of them does not. */
const dependencies = () => fetch(`${composeProxy()}/health/dependencies`, { redirect: 'error' }).then((response) => response.status, () => 0);

/** Both instances answer, one after the other as the proxy takes turns. */
async function healthy() {
  let good = 0;
  await expect.poll(async () => (good = (await dependencies()) === 200 ? good + 1 : 0), { timeout: 120_000, intervals: [500] }).toBeGreaterThanOrEqual(4);
}

/**
 * Compose starts what is stopped and waits for every health check. It keeps the containers that run: before Compose 5.3 a second
 * "up" makes new ones of all that share the network of another container, and the browsers of the test are among them.
 */
const up = async () => composeLater('up', '-d', '--wait', '--no-build', '--no-recreate');

/** A change that staff make in Dataverse reaches the open list of cases: webhook, job and live update. */
async function reaches(cases) {
  const id = caseId(7);
  const [{ smp_title: before }] = await rows(`smp_cases?$select=smp_title&$filter=smp_caseid eq ${id}`);
  const title = `Changed ${unique()}`;
  try {
    await update(`smp_cases(${id})`, { smp_title: title });
    await expect(cases.locator('#cases tr').filter({ hasText: 'C-1007' })).toContainText(title, { timeout: 60_000 });
  } finally {
    await update(`smp_cases(${id})`, { smp_title: before });
  }
}

/** An import that waits for a second person, and that person on a page of their own. */
async function waitingImport(ada, bram) {
  const entry = await startImport(ada, 'orders.csv', orderNumberFile().buffer);
  await expect(entry.locator('.state')).toHaveText('Waiting for approval', { timeout: 60_000 });
  const job = await entry.getAttribute('data-job');
  await bram.goto(new URL(`/orders?job=${job}`, bram.url()).href);
  return [entry, bram.locator(`#jobs li[data-job="${job}"]`)];
}

/** The second person approves, and both open pages see it finished without a reload. */
async function approve([own, asked]) {
  await asked.getByRole('button', { name: 'Approve' }).click({ timeout: 60_000 });
  for (const entry of [own, asked]) await expect(entry.locator('.state')).toHaveText('Finished', { timeout: 90_000 });
}

test('pages that are open go on after PostgreSQL, each instance and the portals were stopped and started again', async ({ open }) => {
  test.setTimeout(900_000);
  const ada = await open('ada', '/orders');
  // A second tab of the same visitor, who is signed in already.
  const cases = await open(null, '/cases', { context: ada.context() });
  const bram = await open('bram', '/orders');
  await reaches(cases);
  const before = await waitingImport(ada, bram);

  // PostgreSQL away: the service says so. It comes back, and the import that waited goes on.
  await composeLater('stop', 'postgres');
  await expect.poll(dependencies, { timeout: 60_000 }).toBe(503);
  await composeLater('start', 'postgres');
  await healthy();
  await approve(before);
  await reaches(cases);

  // Each instance dies once, so the one that held the streams of these pages does.
  for (const host of ['host-a', 'host-b']) {
    await composeLater('kill', host);
    await reaches(cases);
    await approve(await waitingImport(ada, bram));
    await composeLater('start', host);
    await up();
    await healthy();
  }

  // The portals and Dataverse start again with nobody signed in. Compose starts the hosts again, which drop their
  // Dataverse tokens of the old start, and registers the webhooks again. After a sign-in everything works.
  await composeLater('restart', 'mirage');
  await up();
  await healthy();
  for (const [page, person] of [[ada, 'ada'], [bram, 'bram']]) {
    await page.reload();
    await page.getByRole('link', { name: 'Sign in' }).click();
    await choose(page, person);
    await page.waitForURL((url) => url.pathname.replace(/\/$/, '') === '/orders');
  }
  await cases.reload();
  await reaches(cases);
  await approve(await waitingImport(ada, bram));
});
