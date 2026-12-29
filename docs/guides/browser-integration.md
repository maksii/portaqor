# Connect a form to live updates

Use the [plain Power Pages form](../../samples/browser/case-form.html) or the
[typed component adapter](../../samples/browser/case-editor.ts) to edit a case, see how many people have
it open and receive an edit notice. Both use the same [sample operations](../../samples/Sample.Host/Cases/CaseModule.cs).
The client handles portal tokens, retries, subscriptions and reconnects. Your page decides when to open
the editor, what to render and what happens to an unsaved draft.

## Get the matching client

Use Portaqor 1.1.0 or later for `client.mount` and the matching sample host. For a bundled app,
install [portaqor from npm](https://www.npmjs.com/package/portaqor). Run `npm install portaqor`
for the latest release or `npm install portaqor@1.1.2` for this guide. The entry points come
from one package. If you already have the [backend](installation.md#6-your-host), skip the local build.

To test a local build, build the client and host from the same checkout. Run these commands
in Bash from the repository root.

```bash
repo="$(pwd -P)"
cd "$repo/src/client" &&
npm ci &&
npm run build &&
archive=$(npm pack --silent) &&
package="$PWD/$archive"
```

Keep this terminal open for the package installation below. You can [run the sample](try.md) to use the
host and a simulated portal. For a real portal, set up [sign-in and API access](installation.md) and
register your own operations and access rules. The sample expects the service desk's tables.

By default, signed-in pages request their token at
[`/_services/auth/token`](https://learn.microsoft.com/power-pages/security/oauth-implicit-grant-flow#token-endpoint-details)
on their own Power Pages origin. Importing the module in an app on another host does not give it a Power Pages session.

## CDN or self-hosting

Choose one client and one format from the [CDN files](../../cdn/README.md) at the **same revision**.

| Page | Full client | Core client | Optional [browser notifications](../../src/client/README.md#browser-notifications) |
| --- | --- | --- | --- |
| Classic scripts | `client.classic.js` exposes `Portaqor` | `core.classic.js` exposes `PortaqorCore` | `browser.classic.js` exposes `PortaqorBrowser` |
| Native modules | Import from `client.js` | Import from `core.js` | Import from `browser.js` |
| Typed app with a bundler | Import from `portaqor` | Import from `portaqor/core` | Import from `portaqor/browser` |

The [core client](../../src/client/README.md#choose-a-client) keeps operations, files, jobs, ordinary
messages and presence with `follow` within 15 KiB after gzip. The form examples below use the full client
for `mount`. Choose it also for conversations, active-tab notification claims and tab storage or recovery.

**Self-hosting.** Copy the selected files to your own origin. The npm package has the same six files with versioned names and their hashes in `dist/web`. Give each revision a new directory or
file name so cached pages keep working during upgrades. The client makes no requests to a CDN.
For an offline deployment, host all the page scripts locally.

**jsDelivr.** Check out the public Portaqor commit matching the server. Run this from the repository root.

```bash
node src/client/scripts/cdn.mjs --html
```

The command reads the committed files and prints [jsDelivr URLs](https://github.com/jsdelivr/jsdelivr#usage)
pinned to that full commit ID. It needs no package install. An unpublished local commit has no public URL.
Use a reviewed release commit for production. Development snapshots can be tested before a release.

For classic scripts, copy the tags you need before your page script, keeping `defer` on all of them.
Keep the generated [integrity and cross-origin attributes](https://developer.mozilla.org/en-US/docs/Web/Security/Defenses/Subresource_Integrity).
For modules, use the same absolute URLs in your imports as in the optional preload hints. When the page
requires integrity checks on every script, prefer the classic tags or bundle the verified package locally.
Allow the chosen script source in the page's content security policy. The API still needs its own
`connect-src` entry. Choose self-hosting when the page cannot reach external scripts.

The [hashes](../../cdn/integrity.json) belong to the CDN files and to the same files in `dist/web` of the package. The files in `dist` itself end
with a source map comment and have other hashes. Keep the scripts, URLs and hashes together when changing versions. No npm registry
publication is required for these URLs.

## Plain Power Pages

1. Upload `portaqor-client-<version>.classic.js` from `src/client/dist` and [case-form.js](../../samples/browser/case-form.js)
   as [web files](installation.md#10-the-client-and-a-page-on-the-portal). Use versioned URLs for deployment.
2. Copy [case-form.html](../../samples/browser/case-form.html) into a page outside any other form. Replace the
   two script paths with your web file URLs, keeping the classic script first. Set `data-api` to your configured
   backend. Set `data-case-id` to the HTML-escaped GUID of the record being edited. Configure the site and
   client ID in `case-form.js`.
3. Sign in and open **Edit case**. After a temporary read failure, **Retry** keeps the draft.
   **Reload** discards your draft and reads the current values.
   **Save** submits the version you started editing. If another contact edited the case, copy your draft
   before reloading. Closing the editor ends its subscriptions and clears the fields.

The form uses one client for its page. Each time it opens, it mounts a view and registers its event
handlers with `view.signal`. Closing the view also removes those handlers, so reopening the form
doesn't add another submit handler.

Use hyphenated case GUIDs without braces. The form, typed editor and board convert them to lowercase
for record subscriptions. Custom scope keys remain case-sensitive.

## Typed JavaScript apps

For a [Power Pages single-page application](https://learn.microsoft.com/power-pages/configure/create-code-sites)
or another framework on the portal, install the package from npm in your app. To test the local build,
replace `npm install portaqor@1.1.2` with `npm install "$package"`. To use the typed adapter, set
`repo` to your Portaqor checkout and copy the example into your app's existing `src` directory.

```bash
cd /path/to/your-app &&
npm install portaqor@1.1.2 &&
cp "$repo/samples/browser/case-editor.ts" src/
```

To let the type check find a renamed property or a wrong name, [give the client the types of your
host](../../src/client/README.md#check-names-and-data-with-typescript).

Create one client in the app. Each component owns its view. The following example uses your rendering
functions to display a snapshot, report an edit and clear the component after a failure.

```ts
import { createClient } from 'portaqor';
import { mountCase } from './case-editor.js';

const client = createClient({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });

function openCase(caseId: string) {
  const view = mountCase(client, caseId, {
    render: snapshot => showCase(snapshot),
    paused: () => hideCaseUntilRefreshed(),
    edited: count => showNotice(`Case edited with ${count} viewing.`),
    refreshFailed: () => showNotice('Refresh failed. Keep your draft and retry.'),
    unavailable: () => clearCase(),
  });
  return view;
}
```

- Mount when the component opens. Save the original snapshot's `version` with the draft. A later
  `render` can update the viewer count without replacing a draft or its version.
- On `paused`, hide the editor and disable submission. Keep the draft in component memory until
  `render` receives an authorized snapshot. On `unavailable`, discard private state.
- On a temporary failure, keep the draft. Call `view.refresh()` from your retry button.
- On submit, await `view.save({ title, description }, originalVersion)`. Disable editing until it settles.
  Concurrent saves share the first promise. On `conflict`, let the person review the new data.
  If a save is interrupted, check the case before submitting it again. The server may have completed it.
- On unmount or a change of case, call `view.close()` and discard the old state. Check
  `view.signal.aborted` before updating a component after an await. Close the shared client only when
  tearing down the app. [Clear private data on sign-out](../../src/client/README.md#sign-out).

### Check a page against its host

Let the host write the names and types of its registrations, and keep the file in the source of the page:

```bash
<your host> contract --out src/contract.d.ts
```

```ts
import { createClient } from 'portaqor';
import type { Contract } from './contract';

const client = createClient<Contract>({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });
```

A renamed property or a wrong name then [fails the type check](../../src/client/README.md#check-names-and-data-with-typescript) of the
page. In a build, run the command again and compare the file, for example with `git diff --exit-code src/contract.d.ts`. The [reference](../contracts.md#types-for-typescript) says what is in it.

A build can generate the file without connection strings, keys or external service URLs. Include any settings that choose
which modules the application registers and which registrations it disables. Add `--site customers` to limit the file to one site.

Use `keyof Contract['states']` when you need the possible names in `onState`. The client receives no stored value.
If an older page uses `Contract['states']['editing']` as a value type, give the page the type of the operation result
it actually receives, or explicitly publish the type with `StateOptions.ExportValueType`.

While you develop, start the host with `ASPNETCORE_ENVIRONMENT=Development`. An unknown name then gets an answer that says so. In every other
environment it looks like missing access, so nobody can find out which names exist.

### Power Apps code apps

A [Power Apps code app](https://learn.microsoft.com/power-apps/developer/code-apps/overview) can use the
same typed adapter. Signed-in operations require a trusted host integration that can supply a Power Pages
ID token for the current contact. An Entra token for the app alone won't authenticate a portal contact.
Configure the app's origin on the server and keep the Power Pages issuer and audience checks in place.

If your host already provides that integration, pass its function as `tokenProvider` when you create the
client. The function receives `clientId`, `signal` and `forceRefresh`. Honor cancellation and request
a fresh token when asked. Return `null` for a signed-out user and throw for a temporary failure.
Keep tokens out of URLs and storage. An app without a portal identity can call only the operations
your server exposes to visitors.

```ts
import { createClient, type TokenRequest } from 'portaqor';

export function connectApp(tokenForPortal: (request: TokenRequest) => Promise<string | null>) {
  return createClient({
    url: 'https://api.example.com', site: 'customers', clientId: 'portaqor',
    tokenProvider: tokenForPortal,
  });
}
```

Pass this client to `mountCase` as above. When your host reports sign-out, call `client.endSession()`
and clear the UI. Create a new client after the next sign-in.

## Combine independent features on one page

The [sample board](../../samples/browser/case-board.js) combines a case, a viewer count, a comment
thread, an external price request, background checks and two notification policies. It uses the
same client for foreground operations, running jobs and streaming updates. The loading indicator
and action buttons belong to the component. Each action has its own `view.once` name.

- **Classic Power Pages.** Copy [case-board.html](../../samples/browser/case-board.html) and its script.
  Point the two script URLs at the matching classic bundle and board web file. Set the API, site,
  portal client ID and HTML-escaped case and order GUIDs.
- **Typed app.** Copy [case-board-app.ts](../../samples/browser/case-board-app.ts) and `case-board.js`
  together. Import `mountBoard` in the browser. Pass an existing client created with
  `jobStorage: () => sessionStorage`. Call the returned function on unmount.

```ts
const unmount = mountBoard(hostElement, client, { caseId, orderId });
```

For [browser alerts](../../src/client/README.md#browser-notifications) on review requests, a classic page
can load `portaqor-client-<version>.browser.classic.js` before `case-board.js` and add the
`data-browser-alerts` attribute to `<portaqor-case-board>`. In a typed app, pass the optional module.

```ts
import * as alerts from 'portaqor/browser';
const unmount = mountBoard(hostElement, client, { caseId, orderId }, alerts);
```

The board offers an **Enable browser alerts** button when permission can be requested. It shows
the alert on the page when native display is unavailable. Use the tab's own notification settings
to change a previous decision.

Open the same records in two authorized sessions for one contact. Post a comment and check both
boards. As a Notice Publisher, use **Request review** and check the focused board for the alert.
Switch focus and repeat. Start **Run checks**, then reload. The board looks up the named job and
follows its progress. A committed start can be recovered even when the reload interrupted the
answer. If the lookup races the commit, the board keeps the button disabled and retries the lookup
with a delay. The browser never resubmits the start on reload. See
[job recovery](../../src/client/README.md#resume-a-job) and
[delivery guarantees](../../src/client/README.md#choose-which-tab-handles-a-notification).

## Save before navigation

Configure a `clientId` and tab storage, for example `jobStorage: () => sessionStorage`. The
[write queue](../../src/client/README.md#queue-a-write) uses that storage unless you set
`queueStorage` separately. During setup, create a draft with `const draft = client.tabStore('draft')`
and `await draft.get()` before enabling submit. This lets the client confirm the signed-in
user and prepare storage while the page is still open. A completed signed-in call also prepares
configured storage.

Before confirmation, `draft.update(...)` returns `false` and `client.queue(...)` waits for
sign-in and storage setup. A synchronous `submit` or `pagehide` handler can lose that write
if the browser leaves first. Check the return value of `update`. For a required queued write,
prevent submission and `await client.queue(...)` before navigating, even if another write is
still being saved. Handle storage failures on the page. A resolved promise means the tab
has saved the write. Use `onQueueResult` for the server’s answer.

## Dialogs in frames

Dialogs of Power Pages are often frames. Input in a frame of the same origin counts as input of the page, also when the frame opens or
navigates later, so typing in a long form keeps the calls and live updates of the page working. The client cannot see input in a frame of another
origin. Use `frameInput: false` to count only activity in the main window and `idleAfter` to set the idle
period in seconds. By default, after 30 minutes without recognized input, the page gets [`idle`](../../src/client/README.md#sign-out) and continues with the next input.

## Choose privacy and delivery settings

For example, a shared workstation can keep job handles in memory, disable queued writes, and leave counted
scopes as soon as the user switches tabs. Pass these options to `createClient`.

```js
const options = {
  tabSyncUserId: false,
  queueStorage: false,
  hiddenAfter: 0,
  presenceDetails: false,
  idleAfter: 300,
  jobKeepsActive: false,
};
```

Other tabs receive an anonymous hint and verify their own sessions. A counted scope still records the visit
while open. To keep other views' presence details, move `presenceDetails: false` to the sensitive view's topics.
Pass `restore: false` in that view's mount options to close it even in the browser's back-forward cache, and clear
sensitive content on abort. See the [client options](../../src/client/README.md#call-an-operation) and
[live transport settings](../../src/client/README.md#live-updates).

For [SignalR](signalr.md), use the adapter from `portaqor/browser` with Microsoft's JavaScript client.
The normal HTTP stream and polling modes work without that dependency.

## Multiple tabs and devices

Use one client per app in each tab. Use distinct `sessionScope` names when independent apps on one
origin share a portal client ID and API. For example, use `sessionScope: 'case-editor'` on every
page of the editor. Each browser validates its own session. A change of account can reach another
browser later than another tab. See [tabs, browsers and long absences](../../src/client/README.md#tabs-browsers-and-long-absences).

## How to verify it

To test your page without a host, use [`portaqor/testing`](../../src/client/README.md#test-a-page). The rest of this section checks the sample with a host.

Open the same case as two authorized contacts. Each editor follows `case` for changes and `case-form`
for [form presence](presence.md). Reload after both are connected. The count is a snapshot of distinct
contacts. Two components for one contact still count as one. A list following only `case` doesn't count.

Save a new title. The other editor receives a `case.edited` notice and reads the updated row under its
own permissions. Both samples use the message's `eventId` to suppress replays within the view.
Two edits with identical viewer counts have different IDs. Close the second form and reload the first
after the presence count updates. The count should fall to one.

Open the same form in another browser as the first contact. The count should still be one.
Leave one tab hidden for a minute, save in the other, then return. Check the refreshed version
and keep any unsaved draft separate. Repeat after signing out in the same browser and verify that
the editor clears its private state.

The [browser tests](../../tests/browser/consumers.spec.mjs) exercise both formats from the same
installed package. To restore a running job after a page reload, see
[resume a job](../../src/client/README.md#resume-a-job). Job storage is opt-in. The client keeps
portal tokens in memory.
