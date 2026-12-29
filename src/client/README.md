# portaqor

Use the [Portaqor browser client](https://www.npmjs.com/package/portaqor) on Microsoft Power Pages
to call backend operations, follow jobs, transfer files and receive live updates. The client keeps the
portal token in memory and renews it when needed. Neither client has runtime dependencies.

The .NET host uses [Portaqor](https://www.nuget.org/packages/Portaqor) and optionally
[Portaqor.Admin](https://www.nuget.org/packages/Portaqor.Admin). See the [setup guide](../../docs/guides/installation.md#6-your-host).

## Add it to a portal

For a bundled app, run `npm install portaqor` and import `createClient` from `portaqor`.
For a smaller page, [choose the core client](#choose-a-client) and import from `portaqor/core`.
Load `portaqor/browser` for its notification helpers or the optional [SignalR transport](#signalr).
For a plain page, choose [self-hosted files or jsDelivr](../../docs/guides/browser-integration.md#cdn-or-self-hosting).
The following steps use self-hosted files.

1. Use the module in `package/dist/web/` from the [release archive](https://github.com/maksii/portaqor/releases).
   Use its actual filename in the examples below. For this checkout, `npm ci && npm run build` produces
   `dist/web/portaqor-client-1.1.2.js`. Upload it unchanged.
2. Add it to the site as a [web file](https://learn.microsoft.com/en-us/power-pages/configure/web-files). Dataverse blocks
   `.js` attachments by default:
   [allow them](https://learn.microsoft.com/en-us/power-pages/configure/create-code-sites#allow-javascript-file-uploads)
   for the upload.
3. List the portal's address in `Origin` of this site in Portaqor's configuration, with the client ID that the page uses.
4. If the site's content security policy has a `connect-src`, add Portaqor's address:
   `connect-src 'self' https://api.example.com;`

| File | Use |
| --- | --- |
| `portaqor-client-1.1.2.js` | ES module: `import { createClient } from '/portaqor-client-1.1.2.js'` |
| `portaqor-client-1.1.2.classic.js` | Classic script: `<script src="...">`, then `Portaqor.createClient(...)` |
| `portaqor-client-1.1.2.core.js` | Core module with `createClient` |
| `portaqor-client-1.1.2.core.classic.js` | Core classic script with `PortaqorCore.createClient` |
| `portaqor-client-1.1.2.browser.js` | Optional module for [browser notifications](#browser-notifications) and [SignalR](#signalr) |
| `portaqor-client-1.1.2.browser.classic.js` | Optional classic script with the same functions on `PortaqorBrowser` |
| `web/` | The six scripts above for a portal, without the reference to a source map, and `integrity.json` with their hashes |
| `types/` | TypeScript declarations |
| `testing/` | [A fake Portaqor](#test-a-page) for the tests of your page, in Node only |

The files of `web/` have the same bytes and hashes as the [CDN files](../../cdn/README.md) of this version. The files beside `web/` are for a bundler or a
server that also has the `.map` files.

### Choose a client

Load one client per page. Both support portal sign-in, operations, files, jobs, presence, ordinary messages
and live subscriptions with `follow`. Both check the same account and use the same transport and retry rules.

- **Core** has a 15 KiB gzip limit for each format. It suits pages that keep their own view lifecycle and job
  handles. Call `subscription.close()` on teardown. The core never reads or replays queued writes or saved jobs.
- **Full** is the default `portaqor` import and `Portaqor` classic script. Use it for `mount`, conversations,
  `OneActiveTab` notifications, named job recovery, tab storage or queued writes. Use the same full client for
  browser notification subscriptions. Features in these examples that rely on `mount` need the full client.

```ts
import { createClient } from 'portaqor/core';

const client = createClient({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });
const subscription = client.follow({ messages: true }, { onMessage: message => console.log(message.type) });
```

The two imports have distinct types. Using a full-client option such as `remember` for job recovery on the
core client fails before the request. To add such features, change the import and use the full client throughout
the page. Existing full-client imports and web file names stay the same.

### Keep the web file in source control

If you download the site with [`pac pages download`](https://learn.microsoft.com/power-platform/alm/power-pages/source-control-developer-tools), the
package writes the file and its record into that folder:

```bash
npm install --save-dev portaqor
npx portaqor-web-file --site ./site client.classic browser.classic
```

- Without names it writes `client`, the module. The others are `client.classic`, `core`, `core.classic`, `browser` and `browser.classic`.
- The new `web-files/<file>.webfile.yml` has the same fields, parent page and publishing state as a web file that the site has already:
  `bootstrap.min.css` or `theme.css`, or the one that you name with `--like`.
- A second run writes only the script and leaves its record as it is. Review the change, commit it and upload the site with `pac pages upload`.

Load the classic script once. It leaves an existing `Portaqor` binding alone, including one created by
another version or a named page element. If that name is taken, use the module and import
`createClient` under a local alias. Importing it starts no requests or page listeners. Create the client
in the browser when the app starts, outside the component render loop.

When upgrading from 1.0.0, keep the 1.0 client until all API instances run 1.1. Portaqor 1.1 accepts both 1.0 and
1.1 clients. Upload the new script under a new URL and keep the old URL available while cached pages still use it.
Use [client 1.1.0 or later](../../docs/guides/browser-integration.md#get-the-matching-client) for message-only
subscriptions, the `onMessage` option of `job.finished`, `mount`, named job recovery and `tokenProvider`.

## Sign in from a host app

By default a signed-in client requests a token from the local
[Power Pages endpoint](https://learn.microsoft.com/power-pages/security/oauth-implicit-grant-flow#token-endpoint-details).
This also works for a single-page app served by that portal. A separate host, including a
[Power Apps code app](https://learn.microsoft.com/power-apps/developer/code-apps/overview), needs its own
trusted integration to supply a Power Pages ID token for the current contact. An Entra sign-in alone
cannot identify a portal contact. Configure the app's origin as the site's `Origin` in Portaqor.

```ts
import { createClient, type TokenRequest } from 'portaqor';

// Your host implements this function and owns the sign-in flow.
declare function getPortalToken(request: TokenRequest): Promise<string | null>;

const client = createClient({
  url: 'https://api.example.com', site: 'customers', clientId: 'portaqor',
  tokenProvider: getPortalToken,
});
```

The provider receives `{ clientId, signal, forceRefresh }`. Honor cancellation and bypass any host cache
when `forceRefresh` is true. Return the raw token for this audience with `sub` and a future `exp`.
Return `null` on sign-out. Throw on a temporary failure. The client shares requests, renews before expiry,
retries a rejected token once and detects a different subject. The server verifies the token and checks permissions.
Keep tokens out of storage, logs and URLs.

When the host signs out, call `client.endSession()` to cancel outstanding work and forget remembered jobs.
It emits `signedout` and permanently closes the client. Create a new client after sign-in.

## Mount a page or component

Create one client per site in the page. The [plain JavaScript form](../../samples/browser/case-form.js) uses
`Portaqor.createClient` from the classic script. A [typed component](../../samples/browser/case-editor.ts) imports the same API from
`portaqor`. Both versions manage token renewal, retries and a shared connection without a framework.
Pass the original row's `@version` to `save` with the edited title and description. Keep that version
with the draft even when a live update brings in a newer row.

```js
const client = Portaqor.createClient({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });
const view = client.mount({ scopes: [{ name: 'case', key: caseId }, { name: 'case-form', key: caseId }] }, {
  read: signal => client.run('case.read', { id: caseId }, { signal }),
  onData: row => render(row),
  onError: error => clearForm(error),
  messageKey: message => message.data?.eventId,
  onMessage: message => showNotice(message),
});

function save({ title, description }, version) {
  return view.once('save', async signal => {
    await client.run('case.form.save', { caseId, title, description, version }, { signal });
    view.refresh();
  });
}
```

- `read` runs when the subscription is ready, when a scope changes and after a reset. Changes during a read
  trigger a single follow-up read. During sustained changes, `onData` receives successive snapshots in order.
  Pass the supplied signal to your calls. A pause cancels this read while keeping the view and pending
  actions alive. The app decides how to handle unsaved edits.
- By default a mounted view reads after `changed`, `state` and `presence`. Filter these events with `shouldRead(change, event)`.
  For example, `(_, event) => event === 'presence'` keeps a list of viewers current. A `state` change also has a `name`.
  To skip the event of the page's own call, return `false` only while that call runs, and call `view.refresh()` after it.
- `retryRead: true` reads again after `network`, `unavailable` and `limited`, with growing delays and never before `retryAfter`, so the view
  recovers without a new event. `onError` gets each failure. A refusal such as `denied` is not repeated.
- `minInterval: 3` leaves at least 3 seconds between the starts of two reads. Events meanwhile share one read at the end, so the view always
  shows the last state. For a varying interval, a callback receives the number of matching events since the previous read
  (zero on the first read) and returns **seconds**, just like the constant. For example, `minInterval: n => n > 10 ? 3 : 0.5` slows down
  during bursts. A reconnect keeps the delay, including any `Retry-After`. An explicit `view.refresh()` does not wait.
- The server authorizes each scope. Following a dedicated form scope with `TrackPresence()` records a visit
  automatically. List subscriptions should use a separate scope. No browser heartbeat or sign-out request is needed.
- `view.setPresence(value)` tells the others in the view's scopes [what the user does](../../docs/guides/presence.md#show-who-does-what), such as
  `{ part: 'address' }`. Call it when the value changes, not on a timer. It is kept while the page is open and sent again after a reconnect.
  `null` takes it back. Only scopes that the server registers with `Details` take it. A subscription of `client.follow` has it as well.
- `view.once(name, work)` shares one promise until it settles. Use a distinct name per action and result type.
  Keep the action's side effects inside `work` and handle its rejection in the caller.
- `view.latest(name, value, work)` is for a draft that saves itself, or for "is typing". It runs one call at a time and then one with the
  newest value. Values in between are left out, and their callers get the result of the call that replaced them:

  ```js
  input.addEventListener('input', () => {
    view.latest('draft', input.value, (text, signal) => client.run('case.draft', { caseId, text }, { signal })).catch(showError);
  });
  ```
- For notices alone, use `client.mount({ messages: true }, { onMessage })`. Supply `messageKey` when events have
  stable unique IDs. A view remembers its last 256 distinct keys across reconnects. Choose another positive
  integer with `messageKeyLimit`. Return `undefined` from `messageKey` to deliver every occurrence.
  Two messages can legitimately have the same text.
- For a [focused-tab notification](#choose-which-tab-handles-a-notification), supply `notifications` and
  an `onMessage` handler. A leased message has its own `deliveryId` and bypasses `messageKey`.
- All [subscription handlers](#live-updates) are available. Any refused topic ends the entire mounted view.
  Clear private data on refusal or loss of the session. `onError` handles read errors and serves as a fallback
  for `onRefused` and `onEnd`.
- Call `view.close()` on dialog close or component teardown, or pass a parent `signal` in the options.
  This releases the scope when its last subscriber leaves and aborts `view.signal`. Pass that signal to
  other calls or DOM listeners tied to the view. Closing the page also closes its views. A page kept in
  the browser's back-forward cache pauses them until the user returns. For sensitive views, pass
  `restore: false` in the second argument of `mount` to close them even in that cache. Clear sensitive
  content when the signal aborts and create a fresh view on return.
  When the whole app unmounts, call `client.close()`.

## Call an operation

Use your API address, site and registered operations. This form takes the case GUID from the
`id` query parameter and assumes your `case.update` accepts just `caseId` and `title`.
The [sample host](../../samples/Sample.Host/Cases/CaseModule.cs) also requires `description`
and `version`. For that host, use the [editor above](#mount-a-page-or-component) or send
`{ caseId, title, description, version }` to `case.update`.

```html
<form id="case-form">
  <label>Title <input name="title" required></label>
  <button>Save</button>
  <p id="message" role="status"></p>
</form>
<script type="module">
  import { createClient } from '/portaqor-client-1.1.2.js';

  const portaqor = createClient({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });
  const form = document.getElementById('case-form');
  const button = form.querySelector('button');
  const message = document.getElementById('message');
  const caseId = new URLSearchParams(location.search).get('id');

  form.addEventListener('submit', async event => {
    event.preventDefault();
    // A second click after the answer would save again. Not `disabled`, which drops the keyboard focus.
    if (button.ariaDisabled === 'true') return;
    button.ariaDisabled = 'true';
    try {
      await portaqor.run('case.update', { caseId, title: form.elements.title.value });
      message.textContent = 'Saved.';
    } catch (error) {
      message.textContent = error.outcome === 'unknown'
        ? 'Save unconfirmed. Check the case before trying again.'
        : `Not saved (${error.code}).`;
    } finally {
      button.ariaDisabled = null;
    }
  });
</script>
```

| Setting of `createClient` | Meaning |
| --- | --- |
| `url` | Portaqor's address |
| `site` | Name of the portal in Portaqor's configuration |
| `clientId` | Client ID of the portal, in the same letter case as in the configuration. Leave it out for visitors |
| `tokenProvider` | Optional [host function](#sign-in-from-a-host-app) that supplies a Power Pages token. Requires `clientId` |
| `sessionScope` | Optional stable, nonempty name for [separate apps on one origin](#tabs-browsers-and-long-absences). Use a public name such as `case-editor` |
| `jobStorage`, `onStorageError` | Optional tab storage for [named jobs](#resume-a-job), [drafts](#keep-a-draft) and [queued writes](#queue-a-write), and a callback if saving a job fails |
| `queueStorage` | Storage for [queued writes](#queue-a-write). Inherits `jobStorage` unless you supply another accessor or `false` |
| `revealJobNamesBeforeSignIn` | `true` reveals [job slot names](#resume-a-job) before sign-in. Defaults to `false` |
| `tabSyncUserId` | `false` sends anonymous [session checks](#tabs-browsers-and-long-absences) to other tabs |
| `timeout`, `attemptTimeout`, `slowAfter`, `onSlow` | Default deadlines and slow-response warning for calls. Each call may override them |
| `retry` | `false` disables automatic retries of calls after a transient failure or an in-progress reply |
| `frameInput`, `idleAfter`, `jobKeepsActive` | [Which activity keeps the page active](#tabs-browsers-and-long-absences) |
| `hiddenAfter`, `keepPresenceWhenHidden` | [When to pause live updates](#tabs-browsers-and-long-absences) |
| `liveTransport`, `pollInterval`, `hiddenPollInterval` | [Streams, polling and renewal of presence](#live-updates), [SignalR](#signalr) |
| `presenceDetails` | `false` suppresses outbound [presence details](#live-updates) |
| `onQueueResult` | Optional function that hears how each [queued write](#queue-a-write) ended |
| `information` | [Declared fields](../../docs/contracts.md#context) sent with every call, as text values. At most 2 KB, not trusted by the server |

| Method | Result |
| --- | --- |
| `run(name, input, { file, key, signal, timeout, retry, onUploadProgress })` | Result of the operation |
| `download(name, input, { signal, timeout, retry })` | A `File` for `saveFile(file)` |
| `startJob(type, input, { file, key, signal, timeout, retry, onUploadProgress, remember })` | A [`Job`](#jobs) |
| `queue(name, input, { expiresIn })` | [A write that outlives the page](#queue-a-write) |
| `uploading` | True while a call [sends a file](#show-the-progress-of-an-upload) or waits for its answer |
| `job(id, key)` | A job that was started before. Sends nothing |
| `resumeJob(name, { wait, signal, onPending })`, `forgetJob(name, job)` | [Recover a named job](#resume-a-job) or forget its handle |
| `rememberedJobs()` | Names of the jobs that this tab remembers. Sends nothing |
| `jobs({ type, record, unfinished })` | The user's unfinished jobs and those of the last 24 hours. Each filter is optional. `record` is `{ table, id }` |
| `tabStore(name, storage?)` | [A value kept in this tab](#keep-a-draft) for the signed-in user |
| `mount(topics, options)` | A [view](#mount-a-page-or-component) with automatic reads and teardown |
| `follow(topics, handlers)` | [Live updates](#live-updates) |
| `close()` | Ends everything, for pages that replace their content without a reload |
| `endSession()` | Ends this client's session and removes saved jobs when the host signs out |

- By default a lost connection, a 503 with a waiting time or a request still in progress triggers a retry
  with the same idempotency key. Set `retry: false` on the client or on an individual call to handle that
  failure yourself. A call can override the client with `retry: true`. The client still replaces a refused
  token once. Queued writes, live reconnection, `retryRead` and `resumeJob(name, { wait: true })` have their own
  retry rules. Before repeating an uncertain write, check the current state and reuse the original key.
- Equal calls at the same time do the work once. The same holds for an equal call within 10 minutes after `network`,
  `unavailable`, `limited`, `in_progress` or an abort. After an answer an equal call runs again, so block the button while
  a call runs.
- `run` returns `undefined` when the work is done but its result is not kept. Read the record again.
- Aborting `signal` rejects the call with the signal's reason. The server may still finish the work. A `timeout` covers the
  whole call in seconds, including sign-in, retries, waiting between attempts and file transfers. Its default
  is 60 seconds. By default uploads have no deadline and downloads can finish once headers arrive.
  Set an explicit `timeout` for a deadline on those transfers too. A timeout rejects with `network`.
- Set `attemptTimeout` to retry a stalled attempt within the same total deadline. It includes the response
  body. Leave it out to let each attempt use the remaining time. `retry: false` prevents automatic retries.
- Pass `onSlow` to show a warning once while the call is still pending. It fires after `slowAfter` seconds
  (default 5), including any retry delays. It sends nothing. Use `onSlow: false` to skip a client-wide
  warning for one call. All three durations accept 0.001 to 2,147,483 seconds.

  ```js
  await client.run('order.save', order, {
    timeout: 15, attemptTimeout: 6, slowAfter: 3,
    onSlow: () => { status.textContent = 'Still saving…'; },
  });
  ```

- For a retry delay over 30 seconds or longer than the remaining deadline, the call rejects and `error.retryAfter` gives the delay in seconds.
  Live subscriptions and automatic job reads wait for the full delay.
- To continue the same work after a reload, pass `key: newKey()` and keep it.

## Check names and data with TypeScript

Give `createClient` the types of your host. A renamed property, a wrong name or a missing input then fails the type check of the page, before anybody opens it.

The host writes the types itself:

```bash
<your host> contract --out src/contract.d.ts
```

Then `import type { Contract } from './contract'` takes the place of the interface below. Run the command again after a change of the host, or let the build
[compare the file](../../docs/guides/browser-integration.md#check-a-page-against-its-host). The reference says
[what the types mean](../../docs/contracts.md#types-for-typescript). You can also write them by hand:

```ts
import { createClient } from 'portaqor';

interface Contract {
  operations: {
    'order.read': { input: { orderId: string }; result: { title: string } };
    'order.print': { input: { orderId: string }; result: Blob };
  };
  jobs: {
    'order.export': {
      input: { orderId: string };
      result: { rows: number };
      progress: { step: string };
      inputs: { approval: { approved: boolean } };
    };
  };
  scopes: 'order' | 'region';
  conversations: { order: { input: { text: string; pinned?: boolean }; data: { text: string; pinned: boolean } } };
  messages: { 'order.changed': { orderId: string } };
  states: { editing: never };
}

const client = createClient<Contract>({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });

const order = await client.run('order.read', { orderId });   // { title: string } | undefined
const job = await client.startJob('order.export', { orderId }, { remember: 'export' });
await job.sendInput('approval', { approved: true });
const same = await client.resumeJob<'order.export'>('export');
```

- `onState` checks the name against `keyof Contract['states']`. The host emits `never` by default because changes carry no stored value.
- `run`, `queue`, `download`, `startJob`, `sendInput`, `follow` and `mount` check their names and data. `download` accepts only operations whose result is
  a `Blob`.
- For [conversations](../../docs/guides/presence.md#talk-on-a-record), mount a single named scope.
  In this example `client.mount({ scopes: [{ name: 'order', key: orderId }] }, {}).conversation('all')` accepts
  `send({ text: 'Ready' })`. Every received entry includes `data.pinned`. The `region` scope has no conversation.
  The host decides whether newcomers see earlier entries. Use `await chat.join()` to join before the first send.
  `view.conversation('all', show, { pollInterval: 15 })` reads every 15 seconds while active. Set the interval
  to 0 for manual `chat.read()` calls. Keep one [summary](../../docs/guides/presence.md#check-unread-counts-on-one-record)
  with `view.unread(showCounts, { pollInterval: 5 })` for the whole record, including collapsed panels.
  Its separate request allowance covers the common room's `all` count and each `private` group's `viewers`
  and `unread`. It never joins a conversation or marks a message read.
- A saved job or an ID says nothing about its type, so name it: `resumeJob<'order.export'>(name)` and `job<'order.export'>(id)`.
- In `onMessage`, compare `message.type` first. TypeScript then knows `message.data`.
  [`NotifyStarter`](../../docs/guides/jobs.md#clean-up-after-the-end) uses `job.ended` by default, with data of
  type `JobEnded`. A host can choose a different direct message name in its contract, select which outcomes
  trigger a notice and omit `record`, `code` or `reason` independently. Omitted values arrive as `null`.
- A section that you leave out stays unchecked. Without a contract every name is accepted, and `run<Result>(name, input)` still gives the result a type.
- The types are gone after the build. The server checks every input again.
- A function that takes such a client declares it as `Client<Contract>`.

## Jobs

The job continues on the server when the page closes. This example assumes your backend lets
pages start a `case.import` job that takes a CSV file and an empty input object.

```html
<label>Rows to import (CSV) <input type="file" id="rows" accept=".csv"></label>
<button id="import">Import</button>
<button id="stop" hidden>Stop the import</button>
<progress id="bar" max="100" value="0" aria-label="Progress of the import"></progress>
<p id="step" role="status"></p>
<script type="module">
  import { createClient } from '/portaqor-client-1.1.2.js';

  const portaqor = createClient({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });
  const [rows, start, stop, bar, step] = ['rows', 'import', 'stop', 'bar', 'step'].map(id => document.getElementById(id));
  let job;

  start.addEventListener('click', async () => {
    const [file] = rows.files;
    if (!file || start.ariaDisabled === 'true') return;
    start.ariaDisabled = 'true';
    try {
      job = await portaqor.startJob('case.import', {}, { file });
      const end = await job.finished(state => {
        stop.hidden = state.can?.cancel !== true;
        // Always textContent: the text comes from data.
        step.textContent = state.step ?? 'Waiting…';
        if (state.percent !== undefined) bar.value = state.percent;
      });
      step.textContent = `Import: ${end.state}`;
    } catch (error) {
      step.textContent = `The import could not be started or followed (${error.code}).`;
    } finally {
      stop.hidden = true;
      start.ariaDisabled = null;
    }
  });
  stop.addEventListener('click', async () => {
    const current = job;
    stop.hidden = true;
    try {
      await current.cancel();
    } catch (error) {
      if (current === job && start.ariaDisabled === 'true') {
        step.textContent = error.reason === 'too_late' ? 'The import must finish.' : 'Could not stop the import.';
      }
    }
  });
</script>
```

The [sample host](../../samples/Sample.Host/Orders/OrderModule.cs) imports orders. To check a CSV
without creating orders, sign in with the **Order Desk** role, choose an account where you can
create orders and use its GUID for `accountId`. The [Orders page](../../samples/environment/pages/sample-orders.js)
shows account selection and approval. Use rows such as `A100;12.50` and replace the `startJob`
line above with this call.

```js
job = await portaqor.startJob('orders.import', { accountId, dryRun: true }, { file });
```

| Member | Meaning |
| --- | --- |
| `id`, `key` | The key exists only for a visitor's job |
| `existing` | True when `startJob` started nothing, because [this job was running already](../../docs/contracts.md#one-job-at-a-time) |
| `state()` | Current [state](../../docs/contracts.md#job-states), progress, data and result, or `discarded` when the backend no longer keeps them |
| `finished(onState, { signal, onMessage, onMode })` | Follows the job and returns its final state, also when it failed. Optional `onMessage` receives messages on that stream, and `onMode` tells about [outages](#live-updates) |
| `sendInput(name, value)` | Answers a job in state `waiting`; `state.waitingFor` names the input |
| `cancel()` | Asks the job to stop. Show the button while `state.can?.cancel` is true. A `conflict` with the reason `too_late` means that the job goes on |

`state.data` holds the last progress data of the job, also in `onState` and `onJob`. By default a live update
carries up to 1 KB of it. The host can lower this limit to zero with `LiveProgressData`.
If there is more, `state.dataOmitted` is `true`: call `job.state()` when the page needs the data.

To show a running job after a reload, find it with `portaqor.jobs({ type: 'case.import', unfinished: true })` and open it with `portaqor.job(id)`.

## Resume a job

Only jobs started with `remember` get a named slot. Slots stay in memory unless you opt into tab storage.
For a visitor omit `clientId`. A visitor's key grants access to the job. Keep it out of addresses and logs.
Only opt in on pages where you trust every script with that key.
The [sample report](../../samples/Sample.Host/Cases/PublicStatusModule.cs) takes
`{ caseNumber, postcode, captcha }` as the input to `requestReport`.

```js
const client = createClient({
  url: 'https://api.example.com', site: 'customers',
  jobStorage: () => sessionStorage,
  onStorageError: () => explain('Keep this tab open. Recovery after a reload is unavailable.'),
});
let busy = true;
await checkReport(); // Also call this from a “Check again” button.

async function checkReport() {
  busy = true;
  let pending = false;
  const previous = await client.resumeJob('report', () => { pending = true; });
  if (previous) await showReport(previous);
  else if (pending) explain('Still waiting for the report. Check again before starting another.');
  busy = pending;
}

async function requestReport(input) {
  if (busy) return;
  busy = true;
  const job = await client.startJob('case.report', input, { remember: 'report' });
  await showReport(job);
  busy = false;
}

async function showReport(job) {
  const end = await job.finished(showProgress);
  client.forgetJob('report', job);
  render(end);
}
```

Each slot belongs to one API address, site, portal client, token source (portal or provider) and `sessionScope`.
Signed-in recovery checks the portal user. Once confirmed, a slot stores the job ID and its owner.
A visitor's handle includes the job key. Tokens, files, inputs and results stay out of storage.
A lost answer to a named start can be looked up on the same page. With tab storage enabled, the client also
saves the job type and request key before sending.
If the page reloads before the answer arrives, `resumeJob` can recover the ID without repeating the
start or uploading the file again. The server checks current access.

Both an empty slot and a start that has yet to commit return `undefined`. The optional `onPending`
callback runs once, only if the slot still has an unresolved start. By default an empty slot sends no request, even for a token.
Keep the start button disabled while a start is unresolved, and let the client ask again until it is confirmed:

```js
const job = await client.resumeJob('report', { wait: true, signal: view.signal, onPending: showWaiting });
```

The client waits 1 second at first and up to 30 seconds later, and longer when the server says so. It also goes on after a lost
connection. The promise resolves with the job, or with `undefined` when the slot is empty or is forgotten meanwhile. It rejects with the
signal's reason, at the end of the session and on a refusal. The [case board](../../samples/browser/case-board.js) asks again by itself
instead. Lookup is possible while the server retains the request key, by default one day, so give the wait an end of your own, such
as `AbortSignal.timeout(600_000)`. To abandon recovery, call `forgetJob(name)`. This leaves any work on the server running.

`client.rememberedJobs()` returns the names of the slots and sends nothing. Use it to decide whether to show a place for progress.
By default, a client with a `clientId` returns an empty list until it has confirmed the user. An explicit
`resumeJob(name)` confirms the user first, even for an empty slot. With `revealJobNamesBeforeSignIn: true`,
the names before sign-in can be those of an earlier user of the tab.
The setting affects enumeration, keeps the ownership check mandatory and leaves the stored data readable
by other scripts in the same origin. Omit `jobStorage` to keep job handles only in memory.

On detected sign-out or a different user, the client clears the saved jobs for that session. Closing the client
leaves the tab copy for reload. If storage is blocked, the current client continues in memory. Passing the handle
to `forgetJob` protects a newer job in the same slot. Forgetting a handle leaves the job running.
Reuse slot names. A slow earlier start cannot replace a newer start in the same document and store.
The client drops an unreadable slot on a definitive access refusal. A job can wait for input for days,
so elapsed time alone does not remove its handle.

## Queue a write

A browser cancels a running call when the user opens another page. `queue` keeps the write in the tab until it has an answer. If this page
does not get one, the next page of the same user in this tab sends it again with the same key, so the work is done once.

```js
const client = createClient({
  url: 'https://api.example.com', site: 'customers', clientId: 'portaqor',
  jobStorage: () => sessionStorage,
  onQueueResult(write, error) {
    if (error) explain(`${write.name} was not done (${error.code}).`);
  },
});

await client.queue('order.note', { orderId, text }, { expiresIn: 600 });
location.href = '/orders';
```

- The promise resolves when the write is kept, which is before it is done. After the first call of a page the client knows the user, and then `queue` keeps
  the write at once, even without `await`. Before that it has to ask the portal first, so wait for the promise before you leave.
- Every page that delivers writes needs the same effective queue storage, `clientId` and `sessionScope`.
  By default the queue uses `jobStorage`. Set `queueStorage: () => sessionStorage` on its own to keep
  job handles in memory, or supply separate accessors for jobs and writes. With `queueStorage: false`
  a page neither accepts queued writes nor replays earlier ones. This leaves saved writes for another
  enabled page. Sign-out still clears stores registered with this client for the current user.
- Writes go out in order, one at a time. After `network`, `unavailable`, `limited` and `in_progress` the write stays and is repeated, with
  growing delays, until `expiresIn` seconds have passed (600 by default, at most one day). A server delay applies across reloads.
  An expired write is never sent again, even if a token renewal or retry was already underway. Set the expiry no longer than the
  server keeps request keys, one day by default.
- Any other error, such as `denied` or `invalid`, drops the write. `onQueueResult` gets it with the error, and `error.outcome` tells whether an
  earlier attempt may have done the work. Damaged entries without their original key are discarded to prevent duplicate work.
- The storage holds the name, the input and a random key, but no token. Another user's client removes the writes unread, and a sign-out removes them too.
  Do not queue input that must not stay in the tab.
- Use `run` when the user has to correct a refused input on this page. For a lasting task start a [job](#jobs).

## Keep a draft

`tabStore` keeps a value in the tab, so an unsaved form survives a reload. Only the user who stored it gets it back.

```js
const draft = client.tabStore('comment-' + caseId, () => sessionStorage);

const saved = await draft.get();
if (saved) input.value = saved.text;
input.addEventListener('change', () => draft.set({ text: input.value, version }));

async function save() {
  await client.run('case.comment', { caseId, text: input.value });
  await draft.remove();
}
```

- `get()` returns a copy or `undefined`, `set(value)` takes anything JSON can hold, and `remove()` deletes the value.
- Leave the second argument out if the client has `jobStorage`.
- At sign-out, and when the client meets a different user, all values are removed. The storage holds a hash in place of the user's ID
  and no token. The values themselves are readable for every script on the page, so keep secrets out.
- `update(value => next)` changes the value at once, without a promise, for example in `pagehide`. Return `undefined` to remove it. It does nothing and
  returns `false` until another method has confirmed the session.
- Each other method first confirms the session. It rejects with `sign_in` when nobody is signed in and with `unavailable` when the
  browser blocks the storage or it is full.

## Live updates

This example assumes your `case.read` takes `{ caseId }` and returns `{ title }`.
For the [sample host](../../samples/Sample.Host/Cases/CaseModule.cs), use
`await portaqor.run('case.read', { id: caseId })` and display `found.smp_title`.

```html
<h2 id="title"></h2>
<p id="mode" role="status"></p>
<script type="module">
  import { createClient } from '/portaqor-client-1.1.2.js';

  const portaqor = createClient({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });
  const caseId = new URLSearchParams(location.search).get('id');
  let reads = 0;
  const title = document.getElementById('title');
  const status = document.getElementById('mode');
  let mode;

  function unavailable() {
    ++reads;
    title.textContent = '';
    status.textContent = 'Case unavailable. Reload the page to try again.';
  }

  async function read() {
    const mine = ++reads;
    try {
      const found = await portaqor.run('case.read', { caseId });
      // A newer read may have answered or the subscription may have ended.
      if (mine !== reads) return;
      title.textContent = found.title;
      status.textContent = mode;
    } catch {
      if (mine === reads) unavailable();
    }
  }

  portaqor.follow({ scopes: [{ name: 'case', key: caseId }] }, {
    onReady: read,
    onChanged: read,
    onReset: read,
    onMode(next) {
      mode = next;
      status.textContent = next;
    },
    onRefused: unavailable,
    onEnd: unavailable,
  });
</script>
```

By default `liveTransport: 'auto'` opens a stream and falls back to polling when a proxy buffers it or
the server limits streams. Use `'poll'` to start with polls and stay there, or `'stream'` to keep trying
streams without a polling fallback. Stream-only pages may remain disconnected behind a buffering proxy.
These choices apply to all views on the client. A server-directed delay still applies.

`pollInterval` sets the seconds between foreground polls (3 to 10, default 5). `hiddenPollInterval` sets
the seconds between background polls (from `pollInterval` to 60, default 30). For a short lease the client
aims to renew within 15 seconds. Choose intervals below the [host's presence lifetimes](../../docs/guides/presence.md),
allowing for network delay and browser timer throttling. These intervals affect the live connection alone.

Set `presenceDetails: false` on the client to ignore all calls to `setPresence`, or in the topics of a
single `mount` or `follow` to suppress details from just that component. A client-wide restriction wins.
Other components can still send their own details when permitted. Membership in a counted scope and
incoming presence events are independent of these details. Choose a scope without presence to avoid a visit.

`follow` takes up to 50 jobs and scopes per page and returns a subscription with `close()` and `setPresence(value)`.
A signed-in page with no jobs or scopes can use `portaqor.follow({ messages: true }, { onMessage })` for contact
messages and public notices. With `messages: true` the subscription continues even if all requested topics are refused.
By default, each subscription receives ordinary site broadcasts, including a visitor following a job
with its key. The host can restrict a broadcast to signed-in contacts or require named recipients for a
message type. A [notification list](#choose-which-tab-handles-a-notification) filters messages by type.
Handle each notice in one place on the page. On reconnect a notice can arrive again. A host that
chooses `WithoutReplay()` for an ordinary message delivers it only on an open stream. Polling clients
miss those messages, including during automatic fallback.

| Handler | Called when |
| --- | --- |
| `onReady()` | Every later change will arrive. Read the current state now |
| `onReset()` | Changes may have been missed. Read again |
| `onChanged({ scope, key })` | The record has changed. Read it |
| `onState({ name, scope, key })` | Shared state has changed, for example who is typing. Read it |
| `onPresence({ scope, key })` | A contact came, left or [does something else](../../docs/guides/presence.md#show-who-does-what), in a scope that [announces this](../../docs/guides/presence.md#keep-the-count-current). Read who is there |
| `onShownJobs({ scope, key, jobs })` | Jobs that the server [shows on the record](../../docs/guides/jobs.md#show-a-running-job-to-others) have started, gone on or ended, whoever started them. Replace the previous list with `jobs`, an array of `{ id, type, state, percent, startedBy }`. The host can omit `startedBy` and choose how many of the newest unfinished jobs appear per type and scope key in a snapshot (1 to 50, default 50). Streams continue to report later changes. Also called after the start if there are any |
| `onMessage({ type, scope, key, data })` | The server has sent a message. Contact messages and site broadcasts omit `scope` and `key` |
| `onJob(state)` | At the start and after every change of a job |
| `onMode(mode, error)` | `live`, `polling` (every 5 seconds by default), `connecting` or `paused`. `connecting` means that updates are interrupted, and comes once per outage with its `error`, also if the first connection fails. When updates work again, `live` or `polling` follows |
| `onRefused(topics)` | Not allowed, or it does not exist. The other topics continue |
| `onEnd(error)` | Following has ended for good |

### SignalR

For a self-hosted SignalR hub, register `builder.Services.AddPortaqorSignalR()` on the host before
`builder.Build()`. Keep `app.MapPortaqor()`. Allow WebSocket upgrades to `/v1/signalr` on the proxy
and the API's `wss://` origin in the portal's `connect-src` policy. Existing clients continue to use
the ordinary stream and polling.

On pages that choose SignalR, install `@microsoft/signalr` alongside `portaqor`. The adapter works
with both the full client and the core client.

```ts
import * as hub from '@microsoft/signalr';
import { createClient } from 'portaqor';
import { signalR } from 'portaqor/browser';

const client = createClient({
  url: 'https://api.example.com', site: 'customers', clientId: 'portaqor',
  liveTransport: signalR(hub),
});
```

For classic scripts load Microsoft's browser SDK and the Portaqor browser helper, then set
`liveTransport: PortaqorBrowser.signalR(signalR)`.

A host using the Azure SignalR relay takes the same client options. The page connects to the
Portaqor host, which manages its connection to Azure. See the [SignalR setup guide](../../docs/guides/signalr.md).

Only pass trusted code to `liveTransport`. The adapter receives the portal token or visitor job key
and sends it in the hub's `Follow` invocation. Portaqor still checks every subscription and resumes
from the last delivered position on reconnect. The mode is `live` on either SignalR connection.
The client retries the selected transport without falling back to Portaqor polls. Operations and
direct reads still use HTTP.

## Choose which tab handles a notification

The server chooses the policy for each [registered message type](../../docs/guides/live-updates.md).
The default `AllTabs` sends ordinary live updates to every matching tab. Use `OneActiveTab` for
reminders and alerts that should reach one focused page per signed-in contact and site.
Both classic and module clients can mix policies on one connection.

```js
const reminders = client.follow({ notifications: ['inbox.reminder'] }, {
  async onMessage(message) {
    await showReminder(message.data, message.deliveryId);
  },
});
const discussion = client.mount({
  scopes: [{ name: 'case', key: caseId }],
  notifications: ['comment'],
}, {
  read: signal => client.run('case.comments', { caseId }, { signal }),
  onData: renderComments,
  onMessage: () => discussion.refresh(),
});
```

Use the registered names in your app. A nonempty `notifications` list also filters ordinary messages
for this view. A scoped notification needs a matching entry in `scopes`. Close each subscription
when its component leaves the page. A different component can keep following its own jobs and scopes.

The server grants one attempt at a time across browsers. A focused, visible page checks on connection,
on a wake-up hint, on return and periodically. Tabs without notification subscriptions make no inbox
requests. Return a promise from `onMessage` when work is asynchronous. All matching handlers in the
chosen client must succeed before it confirms delivery. A rejected promise, lost connection or closed
page can cause a retry. The lease lasts 30 seconds and is renewed while a visible, focused tab handles it.
The server retains notifications for 24 hours by default, including while every tab is offline.

Use the stable `deliveryId` for an idempotent UI update, such as replacing a banner, or to identify
an effect in your application. If a browser stops after performing an action but before confirmation,
another tab can receive the same ID. Each separate server send creates a new delivery.
See the [case board](../../docs/guides/browser-integration.md#combine-independent-features-on-one-page)
for a working example.

## Browser notifications

Use the optional browser helper from 1.1.0 or later on an HTTPS page with an existing signed-in client.
The core works on its own. Loading either
format of the helper leaves permission, service workers and app badges alone.

On a classic page load the [two classic scripts](../../docs/guides/browser-integration.md#cdn-or-self-hosting)
and use `const alerts = PortaqorBrowser;`. For a typed app use this import.

```ts
import * as alerts from 'portaqor/browser';
```

In either format, supply an Enable button and a status element. Here `client` is the same instance
as the rest of the page, and `caseId` is the current record. The sample host registers `board.review`
for one active tab on the `case-form` scope. Use a single binding for each alert surface.

```html
<button id="enable-alerts" type="button" hidden>Enable browser alerts</button>
<p id="alert-status" role="status"></p>
<h2 id="review" tabindex="-1">Case review</h2>
```

```js
const enable = document.getElementById('enable-alerts');
const status = document.getElementById('alert-status');
const reviews = alerts.followNotifications(client, {
  scopes: [{ name: 'case-form', key: caseId }],
  notifications: ['board.review'],
}, {
  describe: () => ({ title: 'Review requested', body: 'Open the case board for details.' }),
  fallback: (_message, notice) => { status.textContent = notice.title; },
  onClick: () => document.getElementById('review').focus(),
});
enable.hidden = alerts.browserCapabilities().notifications !== 'default';
enable.addEventListener('click', async () => {
  const result = await alerts.requestNotificationPermission();
  if (reviews.signal.aborted) return;
  enable.hidden = result !== 'default';
  status.textContent = result === 'granted' ? 'Browser alerts enabled.' : 'Alerts stay on this page.';
}, { signal: reviews.signal });
```

Call `reviews.close()` on unmount or pass a parent `signal`. The client shares the existing stream,
uses the registered delivery policy and stops presenting messages when the session ends.
Keep names, IDs and confidential text off lock screens. Use an opaque `messageKey` for replayable
ordinary events. A one-active-tab message already has a `deliveryId`.

- **Permission.** Call [requestNotificationPermission](https://developer.mozilla.org/en-US/docs/Web/API/Notifications_API/Using_the_Notifications_API)
  directly from a user gesture. The helper checks the current permission on delivery. Unsupported,
  dismissed or denied requests leave the in-page fallback available. A `native` function can check
  your app's preference before using the OS.
- **Display.** The helper looks for an active service worker, then tries a window notification.
  Supply `fallback` for browsers or devices that cannot display one. Return a promise from asynchronous
  presentation code so a leased notification waits for success. An acknowledgement records presentation
  by the client, not a read receipt from the person.
- **Worker clicks.** If the application owns a service worker, import `installNotificationClicks` from
  `portaqor/browser` in the worker bundle and call it once. In a classic worker, load a self-hosted
  copy of `browser.classic.js` with `importScripts` and call `PortaqorBrowser.installNotificationClicks()`.
  The worker routes clicks to the originating open page using an opaque ID. It never opens a URL.
  The helper registers no worker and uses no push subscription. When all pages are closed, pending
  `OneActiveTab` messages wait on the server until an eligible page returns or retention expires.
- **Badges.** Pass `badge: true` to one owner of the app badge. The helper requests a dot on supporting
  platforms. Clicking the notification, calling `reviews.close()` or awaiting `reviews.clearBadge()`
  clears it. Dismissing an OS notification can leave the badge in place. Badge availability and presentation
  depend on the [browser and OS](https://developer.mozilla.org/en-US/docs/Web/API/Badging_API).
- **Other capabilities.** Supply `present(message, notice, signal)` to use another supported browser
  API or host bridge. Return `true` after handling a notification or `false` to try the standard display
  path. A rejected promise reports a failed delivery. APIs that require a gesture still need a user action.

## Tabs, browsers and long absences

Share one client across the views of a signed-in app. It uses one live connection and combines concurrent
snapshot reads of the same followed job. Each component still owns its own `mount` read and callbacks.
Keep the combined subscription within 50 distinct jobs and scopes. Close a view when it leaves the page
and close the shared client when the app ends. A visitor follows one job per connection with its own key.
Pass job handles from the same client that follows them.

- **Several tabs or devices.** Each runs independently and can show the same all-tab notice. Matching several
  roles or a contact and a role produces one event per stream. Use a stable event ID as `messageKey`
  to suppress replays within a view. For the same write across tabs or devices, pass the same explicit
  idempotency key for that action. Automatic call sharing is local to the client. Named jobs in
  `sessionStorage` survive a reload in that tab. Avoid putting visitor keys into shared storage.
- **Account changes.** Where available, `BroadcastChannel` carries a user ID or sign-out hint between
  tabs on the same origin. Set `tabSyncUserId: false` in every participating tab to send only an anonymous
  check request. Each newly signed-in tab can then trigger an extra token request in its siblings.
  Each tab still checks its own session. The client groups hints like named job slots.
  Give two independent apps with the same settings different `sessionScope` values. Keep the same name
  in every tab of one app. A scope separates coordination, without granting access. Other browsers,
  profiles and devices renew independently and can learn of sign-out at different times.
- **Opened in the background.** A page that starts hidden requests no token and no updates until the user first looks at it.
- **Returning after sleep.** By default a hidden tab pauses live updates after 30 seconds unless it follows
  a scope with [presence](../../docs/guides/presence.md). Choose the delay in seconds with `hiddenAfter`.
  Zero pauses immediately, including counted scopes. Set `keepPresenceWhenHidden: true` to retain
  those visits even at zero, or `false` to pause them after a positive delay.
  This can end a visit and its temporary data. A page freeze or
  `pagehide` pauses every tab immediately. On return from suspension the client checks the session and
  refreshes even with a valid event cursor. A mounted view cancels its old read and requests a fresh
  snapshot. Raw subscribers should read again on `onReset`. After a long gap, use that snapshot to
  rebuild the screen. Some notices may already have expired.
- **Drafts and saves.** Hide sensitive content on `paused` until a fresh authorized read succeeds.
  Keep an unsaved draft and its original version separate from the new snapshot. Clear them on
  [sign-out or account change](#sign-out), or let [`tabStore`](#keep-a-draft) do both. A pause leaves a pending `view.once` action in place.
  Automatic retries stop after ten minutes, sooner for work still in progress. After an uncertain
  result check the current record before submitting again.

Use HTTP/2 in production. Several streams over HTTP/1.1 can block other calls. By default an instance
accepts ten streams per contact. Additional tabs can fall back to polling. After 30 minutes without
input, token renewal pauses until activity resumes. Set `idleAfter` in seconds to choose another period
(minimum 0.001). Both `idleAfter` and `hiddenAfter` accept up to 2,147,483 seconds. An active followed job
counts as activity unless `jobKeepsActive: false`. Use `frameInput: false` to ignore same-origin frame
input. The client cannot see input in frames on another origin. An idle client may still hold a valid
token. The host enforces expiration and access checks.

## Files of a record

With [`AnnounceChanges("case")`](../../docs/guides/files.md#tell-other-pages) on the file registration, the backend
tells pages following the case when its files change. Each page reads the list with its own permissions.

```html
<label>File to add <input type="file" id="file"></label>
<button id="upload">Upload</button>
<ul id="files"></ul>
<p id="list-error" aria-live="polite"></p>
<p id="message" role="status"></p>
<script type="module">
  import { createClient, saveFile } from '/portaqor-client-1.1.2.js';

  const portaqor = createClient({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });
  const recordId = new URLSearchParams(location.search).get('id');
  const upload = document.getElementById('upload');
  const message = document.getElementById('message');
  const files = document.getElementById('files');
  const listError = document.getElementById('list-error');

  let reads = 0;

  function unavailable() {
    ++reads;
    files.replaceChildren();
    listError.textContent = 'File list unavailable.';
  }

  async function read() {
    const mine = ++reads;
    const result = await portaqor.run('case.files.list', { recordId }).catch(() => undefined);
    // A newer read may have answered already.
    if (mine !== reads) return;
    if (!result) return unavailable();
    listError.textContent = '';
    files.replaceChildren(...result.items.map(file => {
      const button = document.createElement('button');
      button.textContent = file.name;
      button.addEventListener('click', async () => {
        try {
          saveFile(await portaqor.download('case.files.download', { recordId, fileId: file.id }));
        } catch (error) {
          message.textContent = `Download failed (${error.code}).`;
        }
      });
      const item = document.createElement('li');
      item.append(button);
      return item;
    }));
  }

  upload.addEventListener('click', async () => {
    const [file] = document.getElementById('file').files;
    if (!file || upload.ariaDisabled === 'true') return;
    upload.ariaDisabled = 'true';
    try {
      await portaqor.run('case.files.upload', { recordId }, { file });
      message.textContent = 'Uploaded.';
      // Refresh this page even if the live connection is down.
      await read();
    } catch (error) {
      message.textContent = error.code === 'too_large' ? 'The file is too large.' : `Not uploaded (${error.code}).`;
    } finally {
      upload.ariaDisabled = null;
    }
  });

  // Reads at the start, after every announced change and after a gap.
  portaqor.follow({ scopes: [{ name: 'case', key: recordId }] }, {
    onReady: read, onChanged: read, onReset: read, onRefused: unavailable, onEnd: unavailable,
  });
</script>
```

### Show the progress of an upload

```js
const progress = document.querySelector('progress');
await client.run('case.files.upload', { caseId }, {
  file,
  onUploadProgress(sent, total) {
    progress.max = total;
    progress.value = sent;
  },
});
```

The values count the bytes of the file that have left the browser. The server still has to check and store them after the last one. A lost connection
sends the file again, so the values start again. In Node, and on a page with the same origin as Portaqor, only the end is told.

`client.uploading` is true from the start of a call with a file until it has succeeded, failed or been aborted. Use it to warn before the page is left:

```js
addEventListener('beforeunload', event => {
  if (client.uploading) event.preventDefault();
});
```

Downloads arrive as `application/octet-stream`. Do not show a file's content in the page or a frame, or it runs with the rights of
your portal.

## Errors

Calls reject with a `PortaqorError` unless you abort them with your own signal. Decide by `code`, `outcome` and `action`, and show
texts with `textContent`. Replace `case.close` and its input below with a write operation registered by your app.

```html
<button id="close-case">Close the case</button>
<p id="message" role="status"></p>
<script type="module">
  import { createClient } from '/portaqor-client-1.1.2.js';

  const portaqor = createClient({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });
  const caseId = new URLSearchParams(location.search).get('id');
  const message = document.getElementById('message');

  function explain(error) {
    switch (error.code) {
      case 'invalid': return Object.values(error.fields).flat().join(' ') || 'Please check your input.';
      case 'conflict': return 'Somebody else has changed this case. Reload the page.';
      case 'outcome_unknown': return 'It is not certain that this was done. Reload the page and check.';
      case 'limited': return `Try again in ${error.retryAfter ?? 60} seconds.`;
      default: return `This did not work. Reference: ${error.reference ?? 'none'}`;
    }
  }

  document.getElementById('close-case').addEventListener('click', async () => {
    try {
      await portaqor.run('case.close', { caseId });
      message.textContent = 'Closed.';
    } catch (error) {
      message.textContent = explain(error);
    }
  });
</script>
```

| Member | Content |
| --- | --- |
| `code` | An [error code of the server](../../docs/contracts.md#errors), or one below |
| `status` | HTTP status, or 0 without an answer |
| `reference` | Staff find the request with it |
| `fields` | For `invalid`: messages for each input field |
| `reason`, `details` | What your handler [named](../../docs/contracts.md#input-and-result), such as `lines_closed` and its lines. Decide by them, never by `message` |
| `retryAfter` | Seconds to wait, if the server gave a time |
| `outcome` | `not_done`: certainly nothing was done. `unknown`: the work may be done, for example because an answer was lost |
| `action` | What the page can offer: `retry`, `sign_in`, `reload`, `fix_input` or `none` |

- `outcome` belongs to the call, not only to the code. A token that could not be read gives `network` with `not_done`, because nothing was
  sent. When an answer was lost and the repetition is refused, `denied` has `unknown`. This also applies when you
  supply a key and repeat the call on the same client within 10 minutes. Reads always have `not_done`.
- `retry` means the same call with the same input. That is safe also when the outcome is unknown, because the client keeps the key
  of the call for 10 minutes. With other input it is a new call.
- `reload` means that the page should read the current state before it offers anything else.
- A code that this version does not know has `unknown` and `none`, so a newer server cannot make a page repeat work.

| Code of the client | Meaning |
| --- | --- |
| `network` | Portaqor or the portal could not be reached. The work may be done or not |
| `configuration` | The portal gives no token. The message has Microsoft's error ID, the reference its correlation ID |
| `other_user` | Somebody else has signed in. Reload the page |
| `idle` | No input for the configured idle period (30 minutes by default), so no new token is requested. Input ends this, including input in same-origin frames unless `frameInput: false`. Input in a frame of another origin is not visible to the page |
| `closed` | `close()` was called |
| `expired` | A [queued write](#queue-a-write) could not be delivered in time |
| `already_done` | From `download` and `startJob`: an earlier attempt did the work, but its result is not kept |

## Sign-out

```html
<button id="show">Show my cases</button>
<p id="message" role="status"></p>
<script type="module">
  import { createClient } from '/portaqor-client-1.1.2.js';

  const portaqor = createClient({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });
  const message = document.getElementById('message');

  portaqor.addEventListener('signedout', () => {
    const link = document.createElement('a');
    link.href = '/SignIn?returnUrl=' + encodeURIComponent(location.pathname);
    link.textContent = 'Sign in';
    message.replaceChildren(link);
  });
  portaqor.addEventListener('otheruser', () => location.reload());

  document.getElementById('show').addEventListener('click', async () => {
    try {
      const { items } = await portaqor.run('case.list', {});
      message.textContent = `${items.length} cases`;
    } catch (error) {
      if (error.code !== 'sign_in') message.textContent = `This did not work (${error.code}).`;
    }
  });
</script>
```

| Event | What the client has done |
| --- | --- |
| `signedout` | Ended all calls and subscriptions. The next call checks sign-in again unless the host called `endSession()`, which closes the client |
| `otheruser` | The same, and it refuses every further call |
| `idle`, `active` | Paused and continued live updates. A followed job that runs counts as input |

A script injected into your page can get a token from the portal itself. Keep the content security policy of the site and
never write data into the page as HTML.

## Use it in Node

Node 24 or later runs `run`, `startJob`, `job.finished` and `follow` without stand-ins for a browser, for example in a test or a worker of your
app. Supply a [`tokenProvider`](#sign-in-from-a-host-app) or call as a visitor without `clientId`. Without a page nobody is away: the client is
never hidden or idle and does not talk to other tabs. `saveFile` and the [browser notifications](#browser-notifications) need a page.
Call `client.close()` at the end, so that the program can stop.

## Test a page

`portaqor/testing` is a fake portal and a fake Portaqor for the tests of your page. The client's own tests run against it, so it changes together with the
protocol. It needs Node 24 or later and no container.

```ts
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createClient } from 'portaqor';
import { fakePortaqor, once, problem } from 'portaqor/testing';

test('an order can be exported', async () => {
  const fake = await fakePortaqor();
  try {
    fake.operations['order.read'] = call => call.json.orderId ? { json: { title: 'Chairs' } } : problem(400, 'invalid');
    fake.operations['order.note'] = once(() => ({ json: null }));   // a repeated key gets the first answer
    const client = createClient({ url: fake.apiUrl, site: 'customers', clientId: 'portaqor', tokenProvider: fake.tokenProvider });

    const job = await client.startJob('order.export', { orderId: '1' });
    fake.updateJob(job.id, { state: 'succeeded', result: { rows: 3 } });
    assert.deepEqual((await job.finished()).result, { rows: 3 });
    client.close();
  } finally {
    await fake.stop();
  }
});
```

In a browser test, for example with Playwright, the page keeps its real addresses:

```ts
await page.route(url => url.hostname === 'api.example.com' || url.pathname === '/_services/auth/token', fake.route);
await page.goto('https://portal.example.com/orders');
fake.publish('changed', { scope: 'order', key: orderId });
```

| Member | Use |
| --- | --- |
| `operations[name]` | Answers an operation with `{ json }`, `{ bytes, headers }` for a file, `problem(status, code)`, `{ drop: true }` or `{ hang: true }`. Any other operation is `denied` |
| `updateJob(id, change)`, `jobs` | Move a job on and tell the pages |
| `showJobs(scope, key, jobs)` | Set the list that `onShownJobs` gets |
| `publish(event, data)` | `changed`, `state`, `presence` or `message`, to the pages that follow it |
| `calls`, `callsTo(path)` | What the page has sent, such as `callsTo('operations/order.read')` |
| `user`, `expireTokens()` | The signed-in contact, `null` for nobody, and a token that has ended |
| `mayFollow(topic)`, `onStart`, `onAction`, `onPoll` | Refuse a topic, or answer the start, the cancellation and the input of a job or a question for events yourself |

- The fake remembers job starts by site, contact, type and key. A repeat gets the same ID. The default job starter and
  `once` reject changed JSON or file bytes under the same key. `onLookup` can simulate a delayed confirmation.
  `jobs()` lists the contact’s own starts at this site, newest first. Jobs inserted into `fake.jobs` by hand have no owner and are visible to all.
  `fake.updateJob(id, { can: { cancel: false } })` closes cancellation. Further cancellation requests get `conflict` with reason `too_late`
  while the job runs, unless you supply `onAction`.
- A caught request cannot stream. The page gets `onReady` at once and then asks every 5 seconds by default, so allow for that in the test. A page that uses
  `fake.apiUrl` as its address gets the live stream.
- The fake checks neither access nor input, and a `message` reaches every tab. Test the rules of your host with the .NET package
  [`Portaqor.Testing`](../Portaqor.Testing/README.md).
- It listens only on this computer. Do not put it, or its tokens, before real users.

## Develop

```bash
npm ci
npm run build           # Type check and build both formats. After gzip, fail above 15 KiB for core, report above 22 KiB for full and 3 KiB for helpers.
npm test                # Node, against the fake of testing/index.ts
npm run test:browser    # Chromium, Firefox and WebKit in Docker, runs the examples of this file
npm run pack:check      # content of the package, and use from TypeScript
node scripts/measure-live.mjs  # in-memory live updates
```

The live benchmark replays UTF-8 chunks through the client in Node. It measures the median of five runs after a warm-up,
including dispatch to the views. Compare runs with the same Node version and similar machine load. Network time and
browser rendering are outside this measurement.

`test:browser` and `pack:check` need a build first. The client is under the MIT licence.
