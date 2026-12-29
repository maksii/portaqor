import assert from 'node:assert/strict';
import { test } from 'node:test';
import { followNotifications } from '../../src/browser.ts';
import { createClient, type Client, type Job, type JobEnded, type JobState } from '../../src/index.ts';
import { ada, problem } from '../../testing/index.ts';
import { connect, fake, setup, until } from './page.ts';

setup();

// As the server writes it. Every name here is fictive.
interface Contract {
  operations: {
    'order.read': { input: { orderId: string }; result: { title: string } };
    'order.list': { input: { top?: number }; result: string[] };
    'order.print': { input: { orderId: string }; result: Blob };
    'order.note': { input: { orderId: string; text: string }; result: null };
  };
  jobs: {
    'order.export': {
      input: { orderId: string }; result: { rows: number }; progress: { step: string }; inputs: { approval: { approved: boolean } };
    };
    'order.clean': { input: {}; result: null; progress: unknown; inputs: {} };
  };
  scopes: 'order' | 'region';
  conversations: { order: { input: { text: string; pinned?: boolean }; data: { text: string; pinned: boolean } } };
  messages: { 'order.changed': { orderId: string }; 'order.moved': { region: number } };
  states: { editing: { name: string } };
}

/** What a host without anything registered gets. */
interface Empty { operations: {}; jobs: {}; scopes: never; messages: {}; states: {} }

type Same<A, B> = (<T>() => T extends A ? 1 : 2) extends (<T>() => T extends B ? 1 : 2) ? true : false;
const same = <A, B>(_: Same<A, B>) => undefined;

// The compiler is the test. Each line with an expected error fails `npm run check` when it is accepted.
export async function typed(client: Client<Contract>, empty: Client<Empty>, job: Job<{ rows: number }>) {
  const order = await client.run('order.read', { orderId: ada });
  same<typeof order, { title: string } | undefined>(true);
  await client.run('order.list');
  await client.run('order.list', { top: 5 }, { timeout: 10 });
  // @ts-expect-error A renamed property of the input.
  await client.run('order.read', { id: ada });
  // @ts-expect-error A property that the input does not have.
  await client.run('order.list', { first: 5 });
  // @ts-expect-error A required input.
  await client.run('order.read');
  // @ts-expect-error An operation that does not exist.
  await client.run('order.raed', { orderId: ada });
  // @ts-expect-error A property that the result does not have.
  order?.name;

  await client.queue('order.note', { orderId: ada, text: 'a' }, { expiresIn: 60 });
  // @ts-expect-error A renamed property of a queued input.
  await client.queue('order.note', { orderId: ada, note: 'a' });
  const file = await client.download('order.print', { orderId: ada });
  same<typeof file, File>(true);
  // @ts-expect-error The result is no file.
  await client.download('order.read', { orderId: ada });

  const started = await client.startJob('order.export', { orderId: ada }, { remember: 'export' });
  await client.startJob('order.clean');
  const end = await started.finished(state => state.data?.step.trim());
  same<typeof end.result, { rows: number } | undefined>(true);
  await started.sendInput('approval', { approved: true });
  // @ts-expect-error An input that the job does not wait for.
  await started.sendInput('approve', { approved: true });
  // @ts-expect-error A value of another type.
  await started.sendInput('approval', { approved: 'yes' });
  // @ts-expect-error A renamed property of the input of a job.
  await client.startJob('order.export', { id: ada });
  // @ts-expect-error A job type that does not exist.
  await client.startJob('order.exprot', { orderId: ada });
  same<Awaited<ReturnType<typeof started.state>>['result'], { rows: number } | undefined>(true);
  const resumed = await client.resumeJob<'order.export'>('export');
  same<typeof resumed, typeof started | undefined>(true);
  if (resumed) client.forgetJob('export', resumed);
  const opened = client.job<'order.export'>(ada);
  same<typeof opened, typeof started>(true);

  client.follow({ scopes: [{ name: 'order', key: ada }], notifications: ['order.changed', 'job.ended'], jobs: [started] }, {
    onChanged: ({ scope }) => same<typeof scope, 'order' | 'region'>(true),
    onState: ({ name }) => same<typeof name, 'editing'>(true),
    onMessage(message) {
      if (message.type === 'order.changed') message.data.orderId.trim();
      else if (message.type === 'job.ended') same<typeof message.data, JobEnded>(true);
      else same<typeof message.data, { region: number }>(true);
      // @ts-expect-error Which data it has is not known before the type is.
      message.data.orderId;
    },
  });
  await client.jobs({ type: 'order.export', record: { table: 'smp_order', id: ada }, unfinished: true });
  // @ts-expect-error A job type that does not exist.
  await client.jobs({ type: 'order.exprot' });
  client.follow({ scopes: [{ name: 'order', key: ada }] }, {
    onShownJobs({ scope, jobs }) {
      same<typeof scope, 'order' | 'region'>(true);
      same<(typeof jobs)[number]['type'], 'order.export' | 'order.clean'>(true);
    },
  }).setPresence({ part: 'address' });
  // @ts-expect-error A scope that does not exist.
  client.follow({ scopes: [{ name: 'oder', key: ada }] }, {});
  // @ts-expect-error A message type that does not exist.
  client.follow({ notifications: ['order.chnaged'] }, {});
  client.mount({ scopes: [{ name: 'region', key: '1' }] }, {
    read: signal => client.run('order.read', { orderId: ada }, { signal }),
    onData: value => value?.title.trim(),
    // @ts-expect-error A scope that does not exist.
    shouldRead: change => change.scope === 'oder',
  });
  const view = client.mount({ scopes: [{ name: 'order', key: ada }] }, {});
  const counts = view.unread(summary => summary.private[0]?.unread.toFixed());
  same<typeof counts.all, number>(true);
  // @ts-expect-error A summary needs a scope registered for conversations.
  client.mount({ scopes: [{ name: 'region', key: '1' }] }, {}).unread();
  // @ts-expect-error A summary belongs to one key.
  client.mount({ scopes: [{ name: 'order', key: 'a' }, { name: 'order', key: 'b' }] }, {}).unread();
  const chat = view.conversation('all', current => current.entries[0]?.data.text.trim(), { pollInterval: 30000 });
  // @ts-expect-error History is set by the host, never by the page.
  view.conversation('all', undefined, { history: 'retained' });
  await chat.send({ text: 'ready' });
  same<(typeof chat.entries)[number]['data'], { text: string; pinned: boolean }>(true);
  // @ts-expect-error A renamed conversation field.
  await view.conversation([ada]).send({ message: 'ready' });
  // @ts-expect-error An unregistered payload type.
  view.conversation<{ other: string }>('all');
  // @ts-expect-error A scope without conversations.
  client.mount({ scopes: [{ name: 'region', key: '1' }] }, {}).conversation('all');
  // @ts-expect-error A conversation needs exactly one scope.
  client.mount({ scopes: [{ name: 'order', key: 'a' }, { name: 'order', key: 'b' }] }, {}).conversation('all');
  followNotifications(client, { notifications: ['order.moved'] }, {
    describe: message => ({ title: message.type === 'order.moved' ? message.data.region.toFixed() : message.type }),
    fallback: () => undefined,
  });

  // @ts-expect-error A host without operations.
  await empty.run('order.read');
  // @ts-expect-error A host without scopes.
  empty.follow({ scopes: [{ name: 'order', key: ada }] }, {});
  empty.follow({ notifications: ['job.ended'] }, { onMessage: ({ data }) => data.jobId.trim() });

  // Nothing changes without a contract.
  const loose = createClient({ url: 'https://api.example.com', site: 'customers' });
  same<typeof loose, Client>(true);
  // Code that names the type through the function stays valid too.
  const kept: ReturnType<typeof createClient> = loose;
  const again: Client = kept;
  again.close();
  const unknown = await loose.run('anything', { any: 1 });
  same<typeof unknown, unknown>(true);
  const named = await loose.run<{ title: string }>('anything');
  same<typeof named, { title: string } | undefined>(true);
  const looseJob: Job<{ rows: number }> = await loose.startJob<{ rows: number }>('anything', { any: 1 }, { file: new Blob() });
  await looseJob.sendInput('anything', 1);
  const state: JobState<{ rows: number }> = await job.state();
  loose.job<{ rows: number }>(state.id);
  await loose.resumeJob<{ rows: number }>('anything');
  loose.follow({ scopes: [{ name: 'anything', key: '1' }], jobs: [job, started] }, { onMessage: ({ type }) => type.trim() });
}

test('a client with a contract is the same client, and refuses at run time what the server refuses', async () => {
  fake.operations['order.read'] = call => call.json.orderId ? { json: { title: 'A' } } : problem(400, 'invalid');
  const client = createClient<Contract>({ url: fake.apiUrl, site: 'customers', clientId: 'portaqor' });
  assert.equal((await client.run('order.read', { orderId: ada }))?.title, 'A');
  await assert.rejects(client.run('order.read', { orderId: '' }), { code: 'invalid' });
  assert.equal('contract' in client, false);
  client.close();
});

test('the message about the end of a job arrives with the names that the server writes', async () => {
  const messages: JobEnded[] = [];
  const client = connect() as unknown as Client<Contract>;
  const following = client.follow({ notifications: ['job.ended'] }, {
    onMessage: message => { if (message.type === 'job.ended') messages.push(message.data); },
  });
  const ended = {
    jobId: ada, type: 'order.export', state: 'failed', code: 'failed', reason: 'order_closed', record: { table: 'smp_order', id: ada },
  } as const;
  await until(() => fake.streams.length);
  fake.streams[0]!.send('message', { type: 'job.ended', data: ended });
  await until(() => messages.length);
  assert.deepEqual(messages, [ended]);
  following.close();
});
