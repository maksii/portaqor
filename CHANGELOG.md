# Change log

## [1.1.2]

[Pull request and check status](https://github.com/maksii/portaqor/pull/6) · [Live measurements](docs/performance.md#short-checks-for-112)

### New

- [Use SignalR for live updates](docs/guides/signalr.md) with a self-hosted hub or Azure SignalR Service.
  Each browser client can opt in. Existing pages keep HTTP streaming and automatic polling fallback.
- [Manage conversations from the server](docs/guides/presence.md). A host can check who may reopen a room,
  observe departures, resolve authors and end conversations from a webhook. Choose a minimum number of
  viewers and whether to show message times. One unread summary covers the room and its private groups.
- [Control job locks](docs/guides/jobs.md) through cleanup and while waiting for user input.
  `StartOnceAsync` now counts its confirmation period from the first check after an uncertain start.
- [Update browser settings](docs/guides/upgrade.md#page-behaviour-changes) for hidden tabs, draft writes,
  discarded results, polling intervals and call deadlines. The smaller `portaqor/core` client handles
  operations, files, jobs, presence and live events without mounted views or persistent storage.

- [Choose privacy, retention and delivery settings](docs/guides/personal-data.md#choose-policies-for-your-application)
  per feature. Two rooms can use the same scope and give new participants different access to earlier messages.
  Set server limits on record checks, state and presence. Choose browser storage, tab behavior and live transport separately.

- [Limit response retention](docs/guides/personal-data.md#results-of-operations) separately from duplicate protection.
  Set limits for the whole host, shorten them per operation or file registration, and omit a single response from storage.
  Host and registration limits also apply to [optional audit notes](docs/guides/personal-data.md#audit-notes).

- [Test your application](docs/guides/testing.md) with the new package `Portaqor.Testing`. It runs your registrations in the real host
  against a fake Dataverse and portal, with a page client for operations, jobs and live updates, and with or without Docker.
- [Tell pages when somebody opens or leaves a form](docs/guides/presence.md#keep-the-count-current) with
  `TrackPresence(announceChanges: true)` and the client handler `onPresence`. Tabs, reconnects and planned stream ends stay silent.
- Register reads for people who may write with [`RequiresAlso`](docs/guides/permissions.md#read-only-for-people-who-may-write).
  It works on operations, jobs, files and live scopes and gives the handler no extra right.
- Keep results with personal data out of PostgreSQL with [`DiscardResult`](docs/guides/personal-data.md#results-of-operations)
  on an operation or on files, or `p.DiscardResults()` for the whole host. A repeated call then gets `already_done`.
- Remove what people entered and what a job answered soon after it ends with [`DiscardData`](docs/guides/personal-data.md#data-of-jobs).
  The job keeps its state, times and reference, and pages see `discarded`.
- Keep a draft or another value in the tab for the signed-in user with [`client.tabStore`](src/client/README.md#keep-a-draft).
  It survives a reload and is removed at sign-out or when another user signs in.
- Show an outage while a page waits for a job with `job.finished(onState, { onMode })`.
- Remove all entries of a shared state with `State.ClearAsync`, which sends one event.
- Report several refused fields at once with `PortaqorException.InvalidFields`, and read them in `Fields`. When a job refuses
  them, the page gets them as `fields` of the [job state](docs/contracts.md#job-states).
- Tell a page why something failed with `Reason` and `Details` of [`PortaqorException` and `PermanentJobException`](docs/contracts.md#input-and-result), so
  that it never has to read a text. Failed items can have a `Key`.
- Get the progress data of a running job with the live update, without another request. Data above 1 KB is left out
  and marked with [`dataOmitted`](docs/contracts.md#live-updates).
- Ask a service by POST in a read-only operation. Mark the path with [`p.Service("name").Asks("path")`](docs/contracts.md#questions-by-post).
- Send a GET that starts work in an old service only once. Name its path with `p.Service("name").Changes("path")` or mark
  the request with [`HasEffect()`](docs/contracts.md#changes-by-get).
- Run [one job at a time](docs/guides/jobs.md#run-one-job-at-a-time) for each record or other key with
  `.OneAtATime(input => input.OrderId)`, on all instances and for every way a job starts. A second start gets the running job when its
  caller may watch it, and `job.existing` tells the page.
- Let a job [go on without an answer](docs/contracts.md#waiting-for-input) with `TryWaitForAsync`, which returns null at the
  deadline, or continue later with `DelayAsync`. Neither holds a worker or repeats finished steps.
- Give a wait a [key](docs/contracts.md#waiting-for-input) when a job can skip an earlier one, so it never takes the old answer.
- Start work in a system without request keys at most once with [`StartOnceAsync`](docs/guides/jobs.md#work-with-systems-that-know-no-request-keys):
  after a lost answer or worker the job only looks for the work, and otherwise ends with `outcome_unknown`. `PollAsync` asks another system until it
  answers, with a deadline that a restart does not move and without holding a worker during long pauses.
- Clean up after a job however it ends, also after a lost worker, a cancellation or a missed deadline, with
  [`OnEnded`](docs/guides/jobs.md#clean-up-after-the-end). `NotifyStarter` tells the contact who started it, and `context.StopReason` tells a
  running handler whether the job goes on.
- [Release the file of a job](docs/contracts.md#release-the-file-of-a-job) with `ReleaseFileAsync` when the job has finished with it. The job
  can then wait longer than 24 hours, and later attempts run without the file.
- Say when a job should [run again](docs/contracts.md#how-an-attempt-ends) with `RetryAfter` of `PortaqorException`.
- Create a row [with an ID of your choice](docs/contracts.md#choose-the-id-of-a-new-row), such as
  `context.StepId("tracking-row")`, which is the same in every attempt of a job. A step that is interrupted after
  Dataverse stored the row returns its ID instead of creating a second row. A foreign row with that ID is a `conflict`.
  It works for one row and for many.
- Test access evaluators and row mappings [without a host](docs/contracts.md#test-an-evaluator).
  `AccessAnswer` shows its `Kind`, `RecordIds` and `Reason`, and `Row.Create` builds a row. Tests can also create
  a `PortalIdentity` and read the recipients of a `LiveAudience`.
- See the whole service on the [staff dashboard](docs/guides/operations.md#read-the-dashboard): contacts, streams and
  requests of all instances, the share of each, lost instances by name, the version of your application, and failing named services.
- Find work by site, record, time, staff member or delivery state, and leave out expected refusals. Pages say when a list is cut, show failed items of a job, and mark missed schedules and expired worker leases.
- Learn from the reference why a call was refused: the message of a refused field, the part of a combined rule that refused,
  and why an open page lost a live scope.
- [Export](docs/guides/operations.md#export-a-list) the filtered audit and problems as CSV or JSON.
- Read the staff lists from another support tool with [`DataAudience`](docs/contracts.md#staff-data). It is off by default.
- Release a held job, pause a webhook receiver, and end the sessions of a staff member. Give a
  [reason](docs/guides/operations.md#sessions-reasons-and-the-audit) for every change, or require one.
- Open a record in its application with [`RecordLinks`](docs/contracts.md#staff-page).
- See how many viewers and shared entries a live scope has, without their values.
- Cancel a job, pause a webhook receiver, or end a session or detailed logging [while Dataverse is down](docs/guides/operations.md#sessions-reasons-and-the-audit),
  with a role that was confirmed within the last hour. The audit says how old the role was.
- End staff sessions earlier after a time without an action with `Admin:IdleTimeout`.
- Let a container or proxy wait for [`/health/started`](docs/guides/operations.md#health). The image and the Compose setup now do, so an
  unreachable Dataverse no longer makes the container unhealthy.
- Keep `OneAtATime`, `TryWaitForAsync` and presence changes correct [during a rolling upgrade](docs/guides/upgrade.md#check-compatibility),
  while older hosts still store jobs and hold pages.
- Handle the refusal of an outside service with one call, [`answer.EnsureAccepted("Ship order")`](docs/contracts.md#refusals-of-a-service).
  A refusal ends a job at once, an outage lets it wait, and nothing of the answer or the address is stored.
- Choose the sign-in of a service [by setting](docs/contracts.md#services) with `ServiceSignIn.FromSettings()`, and give its limits in code
  with `ServiceLimits`. Settings still win.
- Check your own settings and dependencies at the start and in `check` with [`p.StartCheck<T>()`](docs/contracts.md#check-your-own-settings).
- See each outgoing call in the log with its service, method, status and time, without its address.
- Read when a job was started with `context.CreatedAt`, and opt into the [Azure credential adapter](docs/contracts.md#configuration)
  with `PortaqorAzureCredentials` to call `p.DataverseToken(pages, jobs)`.
- Decide what a page offers after a failed call with [`error.outcome` and `error.action`](src/client/README.md#errors). `not_done` is certain, also when
  the token could not be read, and a lost answer stays `unknown` when a repetition is refused.
- Wait for the ID of a job whose start got no answer with [`resumeJob(name, { wait: true, signal })`](src/client/README.md#resume-a-job), and list
  the remembered names with `rememberedJobs()`. An empty name no longer asks for a token.
- Choose which events make a mounted view read with [`shouldRead`](src/client/README.md#mount-a-page-or-component), also for shared state.
- Use the browser client [in Node 24](src/client/README.md#use-it-in-node) without stand-ins for a page.
- Refuse a file that is not the right one for an operation, a job or a files registration with [`ChecksFile<T>()`](docs/guides/files.md#check-uploads).
  The page gets 400 before a job exists, and other uploads are not affected.
- Keep a list with a limit in shared state with [`State.AppendAsync`](docs/guides/live-updates.md#show-the-last-changes), and change an entry
  from its current value with `State.UpdateAsync`. Neither loses a change when several instances write at once.
- Switch operations, jobs and files registrations off with the setting [`Disabled`](docs/guides/operations.md#switch-an-operation-or-job-off).
  They then answer like unknown names, and stored jobs wait until their type is on again.
- Find mistakes in the settings of a portal with [`check --public-url`](docs/guides/troubleshooting.md#check-the-settings-of-the-portal):
  an implicit grant that is off, a client ID that is not registered and a content security policy that blocks the service.
- Turn contact IDs into names with [`context.Contacts.DescribeAsync`](docs/contracts.md#names-of-contacts), for example for a list of viewers. Many
  contacts take one request, nothing is stored, and an erased contact is gone on each instance.
- Check a page against its host: the command [`contract --out contract.d.ts`](docs/contracts.md#types-for-typescript) writes the names and types of all
  registrations for TypeScript. In `Development` a call with an unknown name says so in place of looking like missing access.
- Take a job away from its worker in a test with [`LoseWorkerAsync` and `LoseWorkerAfter`](docs/guides/testing.md#lose-a-worker) of the test
  host. Another instance, from `StartAnotherAsync`, goes on at once. The page client also sends and gets files.
- [Unit-test a handler](docs/guides/testing.md#unit-test-a-handler) in memory with `EngineDouble`, which follows the rules of the engine for steps,
  waits, shared state, live messages, jobs, locks, the cancel point and lost workers.
- Start your application, a temporary PostgreSQL and the settings for a simulated portal with
  [`dotnet portaqor dev`](docs/guides/paqvilo.md#start-everything-with-one-command) from the new package `Portaqor.Tool`. Everything ends together.
- Allow only rows in a certain state with [`Rule.Where("statuscode = 1")`](docs/contracts.md#conditions-on-rows), without another request, and
  ask the same about a row that the input names with `Rule.WhereRow`.
- Ask whether a contact [may create a row](docs/contracts.md#ask-whether-a-row-may-be-created) in another table with `Rule.MayCreate`, or with
  `question.MayCreateAsync` in a custom rule. The answer equals a real create in both permission models.
- Keep different jobs and operations from working on the same record at the same time with
  [`Exclusive("order", input => input.OrderId)`](docs/contracts.md#work-that-must-not-overlap). A second one is refused as `busy` or waits its turn.
- Say in a job that it is [too late to cancel](docs/contracts.md#when-it-is-too-late-to-cancel) with `DisallowCancelAsync`, and show the button only when
  `state.can.cancel` is true for the user.
- Require something only when a job starts with [`AllowStart`](docs/guides/jobs.md#a-job-that-closes-its-record), so that a job can close its own record.
- Let a mounted view [read again after a failure](src/client/README.md#mount-a-page-or-component) with `retryRead`, and limit how often it reads with
  `minInterval`. The last change always leads to a read.
- Send only the newest value of a draft with [`view.latest`](src/client/README.md#mount-a-page-or-component), one call at a time.
- Show [how much of a file has left](src/client/README.md#show-the-progress-of-an-upload) with `onUploadProgress`, and warn before a page is left while
  `client.uploading` is true.
- Keep a write that must not be lost when the user opens another page with [`client.queue`](src/client/README.md#queue-a-write). The next page of the same
  user sends it again with the same key until it expires, so the work is done once.
- Let TypeScript check the names, inputs, results and messages of a page with
  [`createClient<Contract>()`](src/client/README.md#check-names-and-data-with-typescript). The data of the message `job.ended` has the type `JobEnded`.
- Test a page without a host, a database or a container: [`portaqor/testing`](src/client/README.md#test-a-page) is the fake portal and Portaqor of the
  client's own tests, for Node and for the routes of a browser test.
- Upload the browser client to a portal unchanged: the package has [files without a source map reference](src/client/README.md#add-it-to-a-portal) in
  `dist/web`, with their hashes, and `npx portaqor-web-file` writes one with its record into the source of a site.
- Show who has a form open, since when and [what they do there](docs/guides/presence.md#show-who-does-what). Declare it with `Details<T>()` on a scope with
  presence, set it in the page with `view.setPresence(value)`, and read it with `ViewersAsync<T>`. It ends with the page and needs no timer.
  `LeaveAfter` sets how long a contact counts after the last page was closed.
- Show everybody who has a record open that [a job runs for it](docs/guides/jobs.md#show-a-running-job-to-others), whoever started it. Name the scope and who
  may see it with `ShownOn("order", rule)`, and handle `onShownJobs` in the page. Start, percentage and end arrive by themselves, without input or result.
- Find the own job of a record again with `client.jobs({ type, record, unfinished })`. The state of a job names its `record`.
- Share [positive record checks](docs/guides/permissions.md#how-long-permissions-last) across read-only calls.
  Use `SharesRecordCheck()` for operations that require write permission but only change local state.
  The handler cannot write to Dataverse through Portaqor.
- Set [how often a scope is checked](docs/guides/live-updates.md#choose-how-often-to-check-a-scope) with
  `MaxDecisionAge` and `RecheckEvery`. Open streams reuse contact, role and site facts for up to 30 seconds
  by default. Choose a longer or shorter limit with `Live:MaxDecisionAge`. The shortest applicable limit wins.
- Limit [shared state](docs/guides/live-updates.md#share-a-value-with-selected-viewers) to an audience, tie it to presence,
  keep its values out of the write-ahead log or keep it entirely on the server.
- Give [several message names](docs/guides/live-updates.md#send-and-withdraw-a-named-message) the same content type.
  Send by name, set a shorter lifetime with `KeptFor` and remove a stored message with `WithdrawAsync`.
- [Talk on a record](docs/guides/presence.md#talk-on-a-record) with all viewers or just the ones you choose.
  Messages and read marks disappear when the conversation ends.
- Run a [cleanup task](docs/contracts.md#clean-up-application-data) on one instance at a time with `p.Retention`.

### Fixed

- A [request key](docs/contracts.md#repeated-requests) now protects the input and file digests stored with it.
  Previously, identical short inputs left the same digest under different keys.
- Single-row Dataverse writes with a [chosen ID](docs/contracts.md#choose-the-id-of-a-new-row) go directly to the entity set, with no multipart batch.

- A custom rule that runs out of time no longer counts as a refusal. The page gets 503 instead of 403, an open scope waits
  for the next check, and a job attempt is repeated.
- A [bot check](docs/contracts.md#public-operations) that gets no answer from its provider no longer counts as failed. The visitor gets 503 `unavailable`
  instead of 403, without `Retry-After`, because the code can be used up. Nobody passes without an answer.
- [Child table permissions](docs/guides/permissions.md#web-roles-on-child-permissions) now inherit web roles from the
  root by default. A contact with a matching root role could previously be refused when a child listed fewer roles.
  `check` and staff notices flag differing role lists.
- A `PermissionModel` that does not match the portal is now also a warning of [`check`](docs/contracts.md#commands-and-health). Before,
  only the log and the staff page named it.
- Reading, following, cancelling and answering a job respect its `MaxDecisionAge`. Before, only the running job did, so a removed
  role could count for up to a minute more.
- A staff member whose role was removed can no longer change anything. Before, that took up to five minutes.
- While the service is paused, staff actions say that the queued job is held.
- Staff sign-in works while startup checks are still reading permissions. Sign-ins and refusals are in the audit.
- The staff page and its exports mask passwords in URLs, replaces characters that change the direction of text, no longer names environments before
  sign-in, and tells the two hours apart when clocks go back.
- An audit entry says when notes were [cut or left out](docs/contracts.md#context). Before, more than 20 notes were dropped in silence.
- The audit no longer shows **Succeeded** for a job that has only started.
- A write to a service without a body, such as a POST or DELETE, is no longer sent again by .NET when the service closes a
  reused connection without an answer. It now always has `Content-Length: 0`.
- Rows that an elastic table kept from a bulk message that it refused now count as created. Before, `CreateManyAsync`
  reported them as failed.
- `FetchQuery.Parse` accepts [`intersect` and `visible`](docs/contracts.md#lists) on a `link-entity`, as Dataverse tools write it for a
  many-to-many relationship.
- Startup checks no longer ask Dataverse about every table that has a table permission. A host that only reads
  asks for the tables that lead to its own. Other hosts load the remaining tables in batches. Several sites of an
  environment are checked at the same time.
- A page that opens in a background tab no longer requests a token or live updates until somebody looks at it.
- The browser client reports an outage once with `onMode('connecting', error)`, also when the first
  connection fails or a component starts during the outage. Before, a page could wait in silence. After an outage
  in which requests hung, it returns from polling to a live stream.
- `/health/dependencies` names the environments whose startup checks are open and answers 503 when they stay open for 90 seconds.
  Each repeated round that does not finish is logged.
- `/health/ready` stays at 503 while no Dataverse environment is checked. Before, a host with a single unreachable environment
  became ready after 90 seconds although it could not serve a call.
- A tab in the background still counts in [presence](docs/guides/presence.md#keep-the-count-current). Before, it was gone after 30 seconds
  although its form was open.
- Logs and the staff page show which fields a call refused and why, with `[entered value]` in place of what somebody typed.
- The package descriptions on NuGet.org no longer start with HTML.
- The personal data guide now says that Portaqor stores the results of operations that write, for 24 hours by default,
  and that erasing a contact does not remove a name from the results of other people. `check` lists these operations.
- Typing only in a [frame of the same origin](docs/guides/browser-integration.md#dialogs-in-frames), such as a dialog, counts as input. Before, the page became idle
  after 30 minutes and its live updates and calls stopped.

### Before you upgrade

- [Review child permissions](docs/guides/upgrade.md#review-child-permissions) before rolling out 1.1.2.
  Set `RequireChildPermissionRoles` to `true` on sites that must keep the extra role checks of 1.1.1.
- Run `upgrade` before you replace the hosts. It applies [migrations 0013 through 0065](docs/guides/upgrade.md#check-compatibility).
  Older hosts of 1.1 keep working with them.
- Review which operations and jobs hold personal data or data that depends on roles, and add `DiscardResult` or `DiscardData` to them.
  `check` lists those that keep it.
- If you copied the health check of the container image, let it ask `/health/started` instead of `/health/ready`.

## [1.1.1]

- Install [Portaqor](https://www.nuget.org/packages/Portaqor) and the optional
  [Portaqor.Admin](https://www.nuget.org/packages/Portaqor.Admin) from NuGet.org.
  Both packages link to their setup guides. Keep them on the same version.
- Run `npm install portaqor@1.1.1` for the [browser client](https://www.npmjs.com/package/portaqor).
  Import the core from `portaqor` and notification helpers from `portaqor/browser`.
- The simulator now selects the current client in a reused Compose volume for both the original
  scoped package and the public npm package. GitHub archive filenames keep the `portaqor-client-` prefix.

No database migration is needed from 1.1.0. From 1.0.0, follow the [upgrade steps](docs/guides/upgrade.md).

## [1.1.0]

### Upgrading from 1.0.0

Back up the database and [apply migrations 0004 through 0012](docs/guides/upgrade.md) before replacing
hosts. [Drain version 1 webhook jobs](docs/guides/upgrade.md#incoming-events) with the original workers.
If the sample host receives Power Automate notes, [prepare the comment key](deploy/power-automate/README.md#the-sample-comment-key)
before starting a new worker. Keep the 1.0 client until all API hosts run 1.1. Use the updated contact
export and erasure tools after enabling audience targeting, presence or notifications, including during rollback.

### Changes

- Receive typed events from a trusted Dataverse plug-in with `DataversePlugin<TEvent>`. Portaqor checks
  the organization and detects repeated request IDs per initiating user. Your job authorizes the work for that user.
- [Request an order review from Power Apps](docs/guides/power-platform.md) using JavaScript in a model-driven app
  or Power Fx in a canvas app. The sample plug-in calls Portaqor with a managed identity or API key.
- Notify the Order Desk from [Power Pages Server Logic](samples/power-platform/server-logic/README.md).
  The site checks the contact’s access to the order and Portaqor runs the job as a registered system caller.
- Verify portal identity in your own routes and use portal permission checks in custom rules.
- Receive unbound Dataverse custom API calls, set scheduling deadlines and let staff retry or resubmit jobs.
- See traffic, errors, connections and job queues on the [staff dashboard](docs/guides/operations.md#read-the-dashboard).
- Choose [jsDelivr or self-hosting](docs/guides/browser-integration.md#cdn-or-self-hosting) for both browser formats.
  Add [native notifications](src/client/README.md#browser-notifications), click handling and app badges with an optional helper.
- Choose `LiveDelivery.OneActiveTab` per message or broadcast for signed-in delivery across browsers.
  The default remains `AllTabs`. Upgrade every host, privacy
  tool and participating client before enabling the new mode. Review [delivery and retries](docs/guides/live-updates.md).
- Combine independent actions, presence, comments and alerts on a [case board](docs/guides/browser-integration.md#combine-independent-features-on-one-page).
  Recover the ID of an accepted named job after a reload interrupts its start response.
- Target a [live message](docs/guides/live-updates.md) to contacts, web roles or both, optionally on a specific
  form. Count distinct viewers and find active forms across servers with [opt-in presence](docs/guides/presence.md).
  File operations can announce changes on their record scope.
- Mount a [Power Pages form or typed component](docs/guides/browser-integration.md) with subscription cleanup,
  refresh on reconnect and duplicate handling. Signed-in jobs can resume from a caller-supplied store.
- Map authenticated [incoming events](docs/guides/integrations.md) to jobs and restrict jobs to named callers.
  Queued work keeps its original site limits. Review job, caller and schedule registrations before upgrading.
- Access checks refuse ambiguous web roles and prevent evaluators from writing or requesting application
  tokens. See [permissions](docs/guides/permissions.md) for audited writes after approval.
- Test rolling upgrades and rollback against the published 1.0.0 host and client in CI.
  The service accepts the current 1.1 and previous 1.0 client lines.
- Existing jobs now require a matching target table when they resume. Staff sessions stay within their tenant
  and respect sign-out during role checks. Live streams recheck access before delivering delayed messages.
- Dataverse batches respect the longest retry delay and repeat only the requests that need another attempt.
  Typed reads infer columns from the result type, including aliased fields.
- The browser client shares job reads across components, preserves request keys across retries and
  refreshes after sleep or page restoration. Isolate apps with `sessionScope`. Loading the classic script
  again preserves the original binding. Overlapping streams recheck their own access deadlines.
- Install the same version of `Portaqor` and `Portaqor.Admin` together. Review the
  [compatibility checks](docs/guides/upgrade.md#check-compatibility) for portal origins, event IDs and custom sign-in handlers.

## [1.1.0-rc.2]

This release candidate adds new APIs and two database migrations. Test the upgrade and rollback with a copy of your data first.

- Verify portal identity in your own routes. Custom rules can use the result of a portal permission, role or access path check.
- Send a message to the current contact, to others on the same page or to all connected pages of a site.
- Follow messages without subscribing to a row or job. The sample portal and staff console now work on smaller screens and with a keyboard.
- Receive unbound Dataverse Custom API calls through webhooks with typed inputs.
- Incoming jobs keep the event kind checked at receipt. [Drain version 1 webhook jobs](docs/guides/upgrade.md#incoming-events)
  with the original workers before replacing them.
- In the sample, send `@version` from `case.read` as `version` when calling `case.tag` or `case.delete`.
  You can also create a case for an account, change just the description and remove a tag.
- Search and page through the accounts you can read when creating a case or importing orders.
- Read the due time and skipped runs in a scheduled job, and set how late it may be queued.
- Find a job and its audit by ID. Staff can inspect running jobs and retry failed ones.
- Retrying the last scheduled job invalidates an earlier **Run now** confirmation, even after the retry finishes.
- Workers now check cancellations received while claiming a job before starting its handler.
- Opt in with `Resubmittable()` to let staff start a fresh job from a completed or failed contact job without a file.
  The new job can repeat earlier changes.
- Recheck access before a resubmitted job starts. Reject conflicting record IDs on table-specific Dataverse webhooks.
- [Run the contributor checks on macOS](eng/README.md#macos). Docker Compose now pulls the
  [Paqvilo simulator](docs/guides/paqvilo.md#get-it) by digest. The standalone CLI uses the project's npm lockfile.

If the sample host already receives Power Automate notes, [prepare the comment key](deploy/power-automate/README.md#the-sample-comment-key)
in Dataverse before starting any new worker.

[Upgrade the database](docs/guides/upgrade.md) before replacing the instances. Migration 0004 indexes job history.
Migration 0005 links each new submission to its source. Enable resubmission and the new notifications after all
instances have been replaced. Install the 1.1 browser client after updating the hosts. The service still
accepts 1.0 clients during the rollout.

## [1.0.0]

The first release.

- Verified portal identity, with pinned public keys per site.
- Permissions for every operation: web roles and table permissions of standard and enhanced sites, access paths, your own rules and limited
  public operations.
- Filtered Dataverse access with paging, bulk writes and throttling.
- Jobs with steps, input, schedules and fair shares, stored in PostgreSQL.
- Live updates to open pages.
- Files as Dataverse notes, and temporary files for jobs.
- Incoming calls, Dataverse webhooks, change tracking, outgoing calls and signed webhooks.
- A staff page, audit, logs, metrics, traces, and export and erasure of a contact's data.
- The browser client `@portaqor/client`.
- A sample backend, container image, Compose and Azure deployments, a Dataverse solution and [guides](docs/guides/README.md).
