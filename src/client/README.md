# @portaqor/client

The script that a Power Pages page uses to run operations, follow jobs, send and receive files and get live updates. One
file of about 9 KB (gzip) without dependencies, for browsers of the last two years. It gets and renews the portal token,
keeps it in memory, and repeats a call only when that is safe.

## Add it to a portal

1. Use the module in `package/dist/` from the [release archive](https://github.com/maksii/portaqor/releases).
   Use its actual filename in the examples below. For this checkout, `npm ci && npm run build` produces
   `dist/portaqor-client-1.1.0-rc.2.dev.js`.
2. Add it to the site as a [web file](https://learn.microsoft.com/en-us/power-pages/configure/web-files). Dataverse blocks
   `.js` attachments by default:
   [allow them](https://learn.microsoft.com/en-us/power-pages/configure/create-code-sites#allow-javascript-file-uploads)
   for the upload.
3. List the portal's address in `Origin` of this site in Portaqor's configuration, with the client ID that the page uses.
4. If the site's content security policy has a `connect-src`, add Portaqor's address:
   `connect-src 'self' https://api.example.com;`

| File | Use |
| --- | --- |
| `portaqor-client-1.1.0-rc.2.dev.js` | ES module: `import { createClient } from '/portaqor-client-1.1.0-rc.2.dev.js'` |
| `portaqor-client-1.1.0-rc.2.dev.classic.js` | Classic script: `<script src="...">`, then `Portaqor.createClient(...)` |
| `types/` | TypeScript declarations |

When upgrading from 1.0.0, keep the 1.0 client until all API instances run 1.1. Portaqor 1.1 accepts both 1.0 and
1.1 clients. Upload the new script under a new URL and keep the old URL available while cached pages still use it.
Use client 1.1 for message-only subscriptions and the `onMessage` option of `job.finished`.

## Call an operation

In the examples, replace the address, the site and the operation names with yours.

```html
<form id="case-form">
  <label>Title <input name="title" required></label>
  <button>Save</button>
  <p id="message" role="status"></p>
</form>
<script type="module">
  import { createClient } from '/portaqor-client-1.1.0-rc.2.dev.js';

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
      message.textContent = ['outcome_unknown', 'network', 'in_progress', 'unavailable'].includes(error.code)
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
| `information` | [Declared fields](../../docs/contracts.md#context) sent with every call, as text values. At most 2 KB, not trusted by the server |

| Method | Result |
| --- | --- |
| `run(name, input, { file, key, signal, timeout })` | Result of the operation |
| `download(name, input, { signal, timeout })` | A `File` for `saveFile(file)` |
| `startJob(type, input, { file, key, signal, timeout })` | A [`Job`](#jobs) |
| `job(id, key)` | A job that was started before. Sends nothing |
| `jobs()` | The user's unfinished jobs and those of the last 24 hours |
| `follow(topics, handlers)` | [Live updates](#live-updates) |
| `close()` | Ends everything, for pages that replace their content without a reload |

- After a lost connection, a 503 with a waiting time or a request that still runs, the client sends the call again with the
  same idempotency key.
- Equal calls at the same time do the work once. The same holds for an equal call within 10 minutes after `network`,
  `unavailable`, `limited`, `in_progress` or an abort. After an answer an equal call runs again, so block the button while
  a call runs.
- `run` returns `undefined` when the work is done but its result is not kept. Read the record again.
- Aborting `signal` rejects the call with the signal's reason. The server may still finish the work. The default
  `timeout` is 60 seconds for calls without an upload. Uploads have no timeout by default.
- For a retry delay over 30 seconds, the call rejects and `error.retryAfter` gives the delay in seconds.
  Live subscriptions and automatic job reads wait for the full delay.
- To continue the same work after a reload, pass `key: newKey()` and keep it.

## Jobs

The job continues on the server when the page closes.

```html
<label>Rows to import (CSV) <input type="file" id="rows" accept=".csv"></label>
<button id="import">Import</button>
<button id="stop" hidden>Stop the import</button>
<progress id="bar" max="100" value="0" aria-label="Progress of the import"></progress>
<p id="step" role="status"></p>
<script type="module">
  import { createClient } from '/portaqor-client-1.1.0-rc.2.dev.js';

  const portaqor = createClient({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });
  const [rows, start, stop, bar, step] = ['rows', 'import', 'stop', 'bar', 'step'].map(id => document.getElementById(id));
  let job;

  start.addEventListener('click', async () => {
    const [file] = rows.files;
    if (!file || start.ariaDisabled === 'true') return;
    start.ariaDisabled = 'true';
    try {
      job = await portaqor.startJob('case.import', {}, { file });
      stop.hidden = false;
      const end = await job.finished(state => {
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
  stop.addEventListener('click', () => job.cancel());
</script>
```

| Member | Meaning |
| --- | --- |
| `id`, `key` | The key exists only for a visitor's job |
| `state()` | Current [state](../../docs/contracts.md#job-states), progress, data and result |
| `finished(onState, { signal, onMessage })` | Follows the job and returns its final state, also when it failed. Optional `onMessage` receives messages on that stream |
| `sendInput(name, value)` | Answers a job in state `waiting`; `state.waitingFor` names the input |
| `cancel()` | Asks the job to stop |

To show a running job after a reload, find it with `portaqor.jobs()` and open it with `portaqor.job(id)`.

Visitors who are not signed in use public operations and jobs: leave out `clientId`. A visitor's job has a `key` that
opens only this job. To follow it after a reload, keep `job.id` and `job.key`, for example in `sessionStorage`, and call
`portaqor.job(id, key)`. Do not put the key into an address.

## Live updates

```html
<h2 id="title"></h2>
<p id="mode" role="status"></p>
<script type="module">
  import { createClient } from '/portaqor-client-1.1.0-rc.2.dev.js';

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

`follow` takes up to 50 jobs and scopes per page and returns a subscription with `close()`.
A signed-in page with no jobs or scopes can use `portaqor.follow({ messages: true }, { onMessage })` for contact
messages and public notices. With `messages: true` the subscription continues even if all requested topics are refused.
Each subscription receives site broadcasts, including a visitor following a job with its key. Handle each notice
in one place on the page. On reconnect a notice can arrive again.

| Handler | Called when |
| --- | --- |
| `onReady()` | Every later change will arrive. Read the current state now |
| `onReset()` | Changes may have been missed. Read again |
| `onChanged({ scope, key })` | The record has changed. Read it |
| `onState({ name, scope, key })` | Shared state has changed, for example who is typing. Read it |
| `onMessage({ type, scope, key, data })` | The server has sent a message. Contact messages and site broadcasts omit `scope` and `key` |
| `onJob(state)` | At the start and after every change of a job |
| `onMode(mode)` | `live`, `polling` (every 5 seconds), `connecting` or `paused` |
| `onRefused(topics)` | Not allowed, or it does not exist. The other topics continue |
| `onEnd(error)` | Following has ended for good |

A page shares one connection. A hidden tab closes it after 30 seconds and catches up when shown. Beyond 10 streams for one
user, a tab polls. Use HTTP/2 in production: over HTTP/1.1 a few open tabs block all further calls. A visitor follows one
job with its key and nothing else.

## Files of a record

A file operation tells no page about its change. After the upload this page calls `case.announce-files`, an operation of
your backend that [tells the others](../../docs/guides/files.md#tell-other-pages).

```html
<label>File to add <input type="file" id="file"></label>
<button id="upload">Upload</button>
<ul id="files"></ul>
<p id="list-error" aria-live="polite"></p>
<p id="message" role="status"></p>
<script type="module">
  import { createClient, saveFile } from '/portaqor-client-1.1.0-rc.2.dev.js';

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
      // The upload is done, also when the others do not hear of it or the list cannot be read now.
      await portaqor.run('case.announce-files', { recordId }).catch(() => {});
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

Downloads arrive as `application/octet-stream`. Do not show a file's content in the page or a frame, or it runs with the rights of
your portal.

## Errors

Calls reject with a `PortaqorError` unless you abort them with your own signal. Decide by `code`, and show texts
with `textContent`.

```html
<button id="close-case">Close the case</button>
<p id="message" role="status"></p>
<script type="module">
  import { createClient } from '/portaqor-client-1.1.0-rc.2.dev.js';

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
| `retryAfter` | Seconds to wait, if the server gave a time |

| Code of the client | Meaning |
| --- | --- |
| `network` | Portaqor or the portal could not be reached. The work may be done or not |
| `configuration` | The portal gives no token. The message has Microsoft's error ID, the reference its correlation ID |
| `other_user` | Somebody else has signed in. Reload the page |
| `idle` | No input for 30 minutes, so no new token is requested. Any input ends this |
| `closed` | `close()` was called |
| `already_done` | From `download` and `startJob`: an earlier attempt did the work, but its result is not kept |

## Sign-out

```html
<button id="show">Show my cases</button>
<p id="message" role="status"></p>
<script type="module">
  import { createClient } from '/portaqor-client-1.1.0-rc.2.dev.js';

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
| `signedout` | Ended all calls and subscriptions. The next call asks the portal again |
| `otheruser` | The same, and it refuses every further call |
| `idle`, `active` | Paused and continued live updates. A followed job that runs counts as input |

A script injected into your page can get a token from the portal itself. Keep the content security policy of the site and
never write data into the page as HTML.

## Develop

```bash
npm ci
npm run build           # type check, both files, declarations, size limit of 15 KB (gzip)
npm test                # Node, with a small fake server
npm run test:browser    # Chromium, Firefox and WebKit in Docker, runs the examples of this file
npm run pack:check      # content of the package, and use from TypeScript
```

`test:browser` and `pack:check` need a build first. The client is under the MIT licence.
