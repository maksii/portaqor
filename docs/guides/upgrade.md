# Upgrade

With at least two instances, you can keep serving requests during a rolling upgrade. Read the
[change log](../../CHANGELOG.md) and [rollback steps](#going-back) before you start. Check [compatibility](#check-compatibility) before deploying new handlers or pages.

## Review child permissions

**Upgrading from 1.1.1 to 1.1.2 can give more contacts access to child rows.** By default,
[`Rule.Baseline()` inherits web roles](permissions.md#web-roles-on-child-permissions) from the root of each
permission chain. An older export may list fewer roles on a child than on the root.

1. Before routing requests to the new version, run `<new host> check` and review warnings about
   child roles for each site. A warning alone leaves the exit code at zero.
2. If you rely on the extra restrictions or need time to review them, set
   `Portaqor:Sites:{name}:RequireChildPermissionRoles` to `true` on every new instance before rollout.
   With the single-site form use `Portaqor:Site:RequireChildPermissionRoles`. This keeps the earlier
   behavior during a rolling upgrade. Use the same setting on API hosts and workers.
3. In a test environment, try an allowed row with a contact whose role appears only on the root.
   Confirm that a contact with only a child role is denied and that an inactive parent breaks the chain.
   Test both reads and writes where applicable. When you want inheritance, remove the setting or set it
   to `false` on all instances once the rollout is complete.

Keep this setting out of the configuration of older instances. **Before rolling back**, remove the key
even if its value is `false`. Version 1.1.1 rejects unknown settings and always applies its stricter checks.

## Upgrade in stages

1. Get the new packages as in [installation](installation.md#6-your-host), build your host and test it.
   Keep the old packages and page files for rollback. Download each release into an empty folder before
   verifying it. To build from source, use the upgrade guide from the tag of the release you want.
   To test an unreleased change, replace the tag in the checkout command with the commit that contains it.
   The 1.0.0 release predates migrations 0004 through 0065, job resubmission, site notices, form presence
   and notifications for one active tab.

   If you use the staff page, update `Portaqor` and `Portaqor.Admin` together to the same exact version.
   The staff page uses internal APIs that can change between releases. The published 1.0.0 and 1.1.0-rc.2
   packages allow a newer core, so check both versions even if NuGet restores successfully. If you use only the core package,
   omit the commands for `Portaqor.Admin`. Choose one of the following blocks and run it from the
   parent folder of `ServiceDesk`. Each sets both versions before restoring dependencies.

   For **NuGet.org**, follow [the registry instructions](installation.md#install-from-nugetorg-and-npm)
   to set `version` and get the matching browser client. If you previously mapped Portaqor to a local
   feed in `nuget.config`, update that mapping to use NuGet.org before restoring.
   For a bundled app, run `npm install "portaqor@$version"` in the app directory.

   For a **downloaded release**, copy the verified `.nupkg` files to the `release` folder named in
   `nuget.config`. Keep `version` set to the downloaded version.

   Run the following commands for either option.

   ```bash
   (cd ServiceDesk &&
     dotnet add package Portaqor --version $version --no-restore &&
     dotnet add package Portaqor.Admin --version $version --no-restore &&
     dotnet restore &&
     dotnet build -c Release --no-restore)
   ```

   For a **source build**, run these commands in the folder that contains `portaqor` and `ServiceDesk`.
   Source builds also work through symbolic links. If the host reports missing
   `Portaqor.Storage.Migrations.*.sql` resources, replace the incomplete package or rebuild it
   from the release tag. The upgrade stops before opening the database in this case.

   ```bash
   cd -P . &&
   git -C portaqor fetch --tags &&
   git -C portaqor checkout v1.1.2 &&       # the release that you upgrade to
   version=1.1.2-dev.g$(git -C portaqor rev-parse --short HEAD) &&
   dotnet pack portaqor/src/Portaqor/Portaqor.csproj -c Release -o release -p:Version=$version &&
   dotnet pack portaqor/src/Portaqor.Admin/Portaqor.Admin.csproj -c Release -o release -p:Version=$version &&
   (cd portaqor/src/client && npm ci && npm run build) &&
   (cd ServiceDesk &&
     dotnet add package Portaqor --version $version --no-restore &&
     dotnet add package Portaqor.Admin --version $version --no-restore &&
     dotnet restore &&
     dotnet build -c Release --no-restore)
   ```

   If the sample host already has `Portaqor:Callers:flow` configured, pause the flow and let the old workers
   finish queued notes. Check interrupted deliveries against existing comments before replaying them. Older
   workers saved comments without a key. [Add the comment key](../../deploy/power-automate/README.md#the-sample-comment-key)
   in Dataverse and wait until it is **Active** before starting any new worker. The worker checks the key when
   it saves a note. A `202` response only confirms that Portaqor stored the event.

   If you receive [incoming events](#incoming-events), check for version 1 jobs and plan how to drain them.

2. Record the current time and time zone for point-in-time recovery, or [make a dump](backup-and-restore.md#back-up).
   Keep the backup until you have verified the upgrade.
3. Upgrade the database with the new version and the role that owns the schema. The old version keeps serving.

   ```bash
   <new host> upgrade --service-role portaqor_service
   ```

4. Run `<new host> check`, then replace one instance at a time. Send traffic to a new one only when
   `/health/ready` returns 200. Verify a signed-in operation and check Overview for warnings. Confirm
   that workers recognize the queued job types and versions. Readiness alone cannot tell you whether
   every Dataverse environment is available, so check that `/health/dependencies` returns 200 as well.

   Route staff traffic to updated hosts before using [job and schedule controls](operations.md#intervene-in-a-job).
   Refresh open staff pages before resuming webhook deliveries. The new page sends the environment
   shown at confirmation so a moved site cannot resume a receiver in another environment.
   Older hosts can retry a scheduled job while another run is active.
5. Once all instances have been replaced, resume the sample flow if you paused it. Staff can now
   [resubmit jobs](jobs.md#retry-or-submit-again).
6. If the browser client changed, upload the new file under a new URL, then change the pages. A source
   build puts the script in `portaqor/src/client/dist`. Include the commit in the URL if the version number
   has stayed the same. Keep the old URL working while cached pages can still request it.

## Check compatibility

Review these changes before [upgrading to 1.1.0](../../CHANGELOG.md). When building a different commit,
use the browser filename from that checkout's `src/client/dist`.

- Migration 0006 adds a transient table for [form presence](presence.md). Migration 0007 builds its expiry
  index concurrently. Run the upgrade before starting these hosts.
  Enable presence, targeted messages and new incoming job mappings only after
  all instances have been replaced. Older hosts cannot report their viewers or deliver the new audiences.
  Update the browser script before using the [form integration](browser-integration.md).
- Migration 0008 adds `notification` and `notification_receipt`. Migrations 0009, 0010 and 0011 build
  indexes concurrently for expiry, finding matching notifications and finding a contact's receipts.
  Migration 0012 adds a concurrent index for messages addressed to one contact and shared audiences.
  Run the schema upgrade even when you keep the default `LiveDelivery.AllTabs`.
- Migration 0013 adds columns for the staff page, and 0014 through 0022 build indexes concurrently for its filters. All
  of them suit older hosts, so you can still roll back to 1.1. The indexes need disk space and time in proportion to the
  tables `job`, `audit_entry`, `request_problem` and `webhook_delivery`.
- Migrations 0023 through 0025 are for [`OneAtATime`](../contracts.md#one-job-at-a-time) and
  [`TryWaitForAsync`](../contracts.md#waiting-for-input), and 0028 through 0030 keep both correct while older hosts of 1.1 still run.
  A job that an older host stores waits up to 30 seconds, until an updated worker has checked its key. An older host leaves
  a wait that goes on without an answer to the updated ones. Before a rollback, let the jobs that wait in this way finish,
  because no older host continues them.
- Migration 0031 builds an index concurrently for [`DiscardData`](personal-data.md#data-of-jobs).
- Migrations 0032 and 0033 are for [`OnEnded`](jobs.md#clean-up-after-the-end). As soon as one updated host runs, it also covers jobs that an older
  host ends.
- Migrations 0034 and 0035 are for [`Exclusive`](../contracts.md#work-that-must-not-overlap). A job that an older host stores waits up to 30
  seconds, until an updated worker has taken its lock. Older hosts neither take nor respect the lock for operations, so
  replace them all before you rely on it there.
- Migration 0036 is for [`DisallowCancelAsync`](../contracts.md#when-it-is-too-late-to-cancel). Older hosts cannot cancel such a job either.
- A scope with [`announceChanges`](presence.md#keep-the-count-current) works during the rollout as well: updated hosts tell their pages who
  comes and goes on the older ones. A page that is still connected to an older host hears it after it has moved.
- Migration 0037 adds the arrival to the presence table and a transient table for its [details](presence.md#show-who-does-what), and 0038 builds an index concurrently.
  Older hosts do not take details, so a page that is connected to one shows none until it has moved, and `Since` can begin again with that move.
- Migrations 0039 and 0040 are for [`ShownOn`](jobs.md#show-a-running-job-to-others): two columns and a trigger on the job table, and an index that is built concurrently.
  The end and progress of a shown job arrive also when an older host runs it. A job that an older host stores is not shown, and a page that is connected
  to an older host sees no such jobs until it has moved. Use the filters of `client.jobs` after all hosts are replaced, because older ones refuse them.
- Migrations 0041 and 0042 add a concurrent index for shared state, viewer references, [audience restrictions](live-updates.md#share-a-value-with-selected-viewers)
  and an unlogged table. Enable these features after upgrading every instance. Older hosts cannot read addressed entries
  or deliver their hints. They can still reject a write that reuses the same entry name. Before rollback, clear affected
  entries or let them expire. Use a fresh registration name when changing durability to avoid reusing earlier values.
- Migration 0043 adds message IDs, senders and expiry times to events and notifications. Migrations 0046 through 0049
  build their indexes concurrently. Enable [withdrawal and shorter lifetimes](live-updates.md#send-and-withdraw-a-named-message)
  only after replacing all readers. Older hosts ignore the extra columns and may still deliver expired or queued messages.
- Migration 0044 adds two unlogged tables for [conversations](presence.md#talk-on-a-record) and their send receipts.
  Upgrade all hosts before enabling conversations. A database crash or failover ends them.
  Migration 0050 adds a revision that changes whenever the content changes. A client with the current revision
  can skip downloading the same history again. Older clients still receive all entries visible to that viewer.
  Use the same [history and invitation rules](presence.md#choose-who-sees-earlier-messages) on every host.
  End active rooms or wait for expiry before changing how joins are recorded. An old instance can still
  open a separate room with its previous rules.
- Migration 0045 records when each [application cleanup task](../contracts.md#clean-up-application-data) finished.
  All instances running the same task must use the same name.
- Migrations 0051 through 0053 build indexes concurrently for presence checks and staff searches by operation and event reference.
- Migrations 0054 and 0055 add an optional expiration time and a partial index for stored responses. Upgrade all readers
  before using [short response lifetimes](personal-data.md#results-of-operations). Older versions ignore the deadline.
  Before rollback, let affected responses expire and verify the sweep has cleared them.
- Migration 0056 indexes invitations. Migration 0058 stores each message separately with a server timestamp
  and adds the participant minimum. Migration 0059 adds temporary records for optional server callbacks,
  author lookup and reopen decisions. Migrations 0060 through 0065 build their indexes concurrently.
  Upgrade all readers and writers before turning these on. End rooms before rolling back. The default
  history now starts at the viewer’s join. Choose `ConversationHistory.Retained` per room to share earlier messages.
- Migration 0057 records which job endings have cleanup work. Upgrade every worker before using
  [exclusive cleanup](jobs.md) or releasing a key for a selected input wait. A worker that advertises
  end work without listing outcomes can keep a lock through notification delivery during rollout.
- Migrations 0026 and 0027 add the table `created_row` with an index. It holds the
  [IDs that jobs chose for new rows](../contracts.md#choose-the-id-of-a-new-row). Older hosts do not use it.
- If you copied the health check of the [container image](../../deploy/README.md), let it ask `/health/started`. With `/health/ready` the
  container is unhealthy for as long as Dataverse does not answer.
- Updated API hosts recognize both old and new [request keys](../contracts.md#repeated-requests).
  They can replay work started before the upgrade. Route retries of new writes to updated hosts
  until their keys expire. Hosts before 1.1.2 cannot verify a new keyed digest and return
  `key_reused` without executing the write. Keep the original key on every retry.
- Audit entries for the start of a job that older hosts wrote still read **Succeeded**. New ones read **Start accepted**.
- Keep existing registrations on `AllTabs` during rollout. Upgrade API hosts, workers and staff tools,
  then deploy a client that supports [`OneActiveTab`](live-updates.md#notify-one-active-tab). Register
  a separate message type if older pages must keep receiving ordinary messages. Older clients cannot
  claim notifications and older hosts have no `/notifications` endpoint. Keep each new registration
  and its payload compatible until pending notifications expire, normally after 24 hours.
- Upgrade all API hosts before relying on [recovery of a pending job start](../contracts.md#recover-a-job-start)
  after a reload. Only the new hosts support the `/job-starts/{type}` lookup. A saved job ID still
  uses the ordinary job endpoint.
- Load the classic client once per page. If you use [browser notifications](../../src/client/README.md#browser-notifications),
  load the optional helper once from the same revision. Existing `Portaqor` and `PortaqorBrowser`
  globals take precedence. Use module imports when another script owns a name. Default portal clients can receive sign-in hints from
  older tabs. New clients send hints only to their own [session group](../../src/client/README.md#tabs-browsers-and-long-absences).
  Reload old tabs to use the new behavior. Changing `sessionScope` or switching between portal and host
  tokens starts separate named job storage.
- After using audience targeting, presence or notifications, run contact export and erasure with the upgraded tools,
  even during a rollback. Older tools can include other recipients in an export or miss records during
  erasure. See [personal data](personal-data.md).
- Check each site's `Origin` against the browser's origin, including any nondefault port. Remove paths and
  trailing slashes. Match OAuth `Audience` exactly, including any trailing slash used by the issuer.
  Match caller client IDs exactly. For staff sign-in, include `openid` in the scopes, use a nonempty
  tenant GUID when specifying a tenant and remove embedded credentials from the telemetry URL.
- Check for duplicate web role names, including differences in case or surrounding whitespace.
  Ambiguous names cannot grant access or match an audience. Keep custom evaluators free of writes and
  application token requests. Perform [application writes](permissions.md#write-a-row-the-contact-cannot-access-in-power-pages)
  only in the approved handler.
- Review [access paths](../contracts.md#access-paths) that allow an empty value. Use readable columns
  without column security for `is null` conditions, including optional grant expiry dates.
- Use a separate, non-secret [event ID](../contracts.md#incoming-calls). If you registered a credential
  header as `EventIdHeader`, change the sender and registration together and rotate the credential.
  Check existing job and event records under your data retention policy.
- Check [custom service sign-in handlers](../contracts.md#services) for method changes or a different
  idempotency key, destination path or non-repeatable body on a retry. If you rely on automatic retries
  for writes, send a single nonblank `Idempotency-Key` without commas.
- Give a job a new name if its target changes tables or it stops checking a row. Keep the old registration
  until the original jobs finish. Workers and pages reject a stored job whose target no longer matches.
  Keep caller, schedule and job site lists unchanged until older workers are retired. Drain pending work
  before broadening a registration. Older work has no snapshot of the original sites, and older workers
  ignore snapshots on new jobs. Use a new job name or version if both policies must run at once.
  Drain contact jobs before adding or removing `Public`. Older contact jobs do not record which
  policy was in force. New workers reject attempts to change the recorded policy on queued work.
  For scheduled record jobs, provide a record ID selector and a rule that allows schedules.

New workers resume version 1 [catch-up jobs](integrations.md#catch-up) from their saved steps. New catch-ups
use version 2 with separate saved steps for full and incremental reads. When your own job's input changes,
raise its [version](../contracts.md#versions-of-a-job). `check` warns about renamed settings.
On Azure, follow [the Azure steps](../../deploy/azure/README.md#deploy).

Before enabling handlers that call `SendToOthersAsync`, `SendToSelfAsync` or `BroadcastAsync`, upgrade every API
instance and register the same [message types](../contracts.md#live-updates) on each. Older instances skip these
events. All three arrive through the existing `onMessage` callback. Update the browser client before using
`follow({ messages: true }, …)` or passing `onMessage` to `job.finished`.

Update any callers of the sample `case.tag` and `case.delete` operations to send the
[version they read](../contracts.md#editing-and-deleting-a-case). Avoid these calls while mixing old and new
hosts. Only the new handlers enforce the version check.

Keep sending `{}` to the sample `account.list` operation while mixing hosts. Version 1.0.0 returns only
the first 100 accounts and rejects the `search` and `page` fields. Enable [account search and paging](../contracts.md#editing-and-deleting-a-case)
in the case and order forms after updating every host.

### Page behaviour changes

- **SignalR.** Existing pages keep streaming over HTTP. To opt in, enable the [SignalR endpoint](signalr.md)
  on every API instance and allow WebSocket upgrades at the proxy before changing the browser client.
  To roll back, restore the default client transport before removing the hub.
- **Hidden tabs.** Since 1.1.2 a hidden tab keeps following scopes that count it as present by
  default. Allow for those connections and viewer counts. Set `keepPresenceWhenHidden: false`
  to pause them after `hiddenAfter` seconds (30 by default), as in 1.1.1. With the new client,
  `hiddenAfter: 0` pauses immediately unless you explicitly keep counted visits with
  `keepPresenceWhenHidden: true`. Browser suspension can still interrupt a visit.
- **Discarded results.** When a job uses `DiscardData` or the host calls `DiscardResults()`, check
  `JobState.discarded` before using `state.result`. If `state.discarded === true`, the result
  is absent even on success. Read the updated record through an authorized operation.
- **Before leaving a form.** For synchronous `tabStore.update` or `client.queue` writes in
  `submit` or `pagehide`, let the client confirm the signed-in user first. For example, await
  `draft.get()` on the page’s tab store during setup. Otherwise `update` returns `false` and
  `queue` may still be waiting when the browser leaves. See
  [saving before navigation](browser-integration.md#save-before-navigation).
- **Refresh intervals.** Use seconds for the numeric and callback forms of `minInterval` and for
  `pollInterval` on clients, conversations and unread summaries. For example, use `0.4` for a 400 ms
  view refresh limit and `5` for five seconds between polls. Convert callbacks and conversation
  intervals that returned milliseconds in development builds.
- **Call timing.** `timeout` now limits the whole call in seconds, including retries. Set
  `attemptTimeout` in seconds to limit each attempt separately. To show a waiting message,
  supply `onSlow` and optionally set `slowAfter` (5 seconds by default).
- **Tab privacy.** Rename `shareUserId` to `tabSyncUserId` (default `true`). Saved job names now stay hidden
  until sign-in by default. Remove `hideJobNamesUntilSignIn`. Set `revealJobNamesBeforeSignIn: true`
  only if the page should expose those names earlier.

### Incoming events

New [incoming event](../contracts.md#incoming-calls) jobs record the kind of registration in the job
version. Versions 2 through 5 identify ordinary events, Dataverse row events, single-table events and
unbound actions respectively for `Handle`. Versions 6 through 9 identify the same four kinds for `Starts`
and record the destination job. A [Dataverse plug-in](power-platform.md) uses version 10 for `Handle` and
11 for `Starts`. A worker denies a job if the kind, table, action or stored destination
has changed. Use a new event name for a different registration and keep the old one until its jobs finish.

Before converting an event from `Handle` to `Starts`, drain the original queue, including failed jobs
you intend to retry. In the sample this includes `hook:plugin:order.review` and `hook:reviews:order.review`.
Start the new senders only after updating the receivers and workers.

**Before replacing workers**, run `<old host> work list`. To see the versions and include failed jobs
you may need to retry, run this read-only query in the Portaqor database.

```sql
SELECT environment, site, job_type, job_version, state, released, count(*) AS jobs
FROM portaqor.job
WHERE starts_with(job_type, 'hook:') AND (finished_at IS NULL OR state = 'failed')
GROUP BY environment, site, job_type, job_version, state, released
ORDER BY environment, site, job_type, job_version, state, released;
```

Version 1 did not record the kind. Pause affected senders or route their traffic exclusively to upgraded
receivers with unchanged registrations. Keep an original worker running until the query shows no unfinished
version 1 jobs for those registrations. While paused, only [released groups](backup-and-restore.md#after-a-restore) can run.
Review failures and external effects before retrying. Check again before stopping the last original worker.

- A new worker leaves version 1 jobs for Dataverse registrations queued. If they are still waiting, bring
  back a worker with the original code and registrations to finish them.
- An unchanged ordinary registration can still run version 1 jobs. An ID beginning with three GUIDs
  separated and followed by `|` could also belong to a Dataverse webhook. The job fails without running
  the handler. Verify which registration received it, stop the other workers for that queue and use
  [Retry failed job](operations.md#intervene-in-a-job) with the original worker. If you cannot verify the
  registration, leave the job stopped. Repeating the HTTP delivery with the same ID returns the original
  reference while the event key is retained.

## Going back

Pause new senders and restore the previous pages and client first. Before stopping the new workers, run
`<new host> work list` to find unfinished jobs. Before resuming older workers, let them finish, including the incoming event and any job it
started. For example, check both `hook:reviews:order.review` and `order.review`. A worker that does not
recognize a type or version leaves it queued. Before returning to 1.0.0, let version 2 catch-up jobs
(`catchup:<name>`) finish or they will wait for a worker that supports version 2.

Stop sending incoming events to the new receivers. If they accepted no new events, you can return to the
original registrations immediately. Otherwise use the [query above](#incoming-events) and keep a new worker
until versions 6 through 11 finish. For the plug-in sample, disable the steps and drain both
`hook:workforce:order.review` and `workforce.review`. Before returning to 1.0.0, drain versions 2 through 5 as well.
Older workers leave unsupported versions queued even if released while paused.
If you have already rolled back, restore a matching new worker to drain them. Keep the stored versions intact.

Pause the sample flow again and drain `hook:flow:case.note`. Reconcile interrupted steps with the comments
in Dataverse before retrying. The 1.0.0 worker creates a comment without checking the new key, so replaying a
saved note can duplicate it.

Disable the new notification senders. If pending notifications still matter, keep their registrations,
upgraded hosts and clients available through the retention window. Rolling back sooner can leave
unclaimed notifications unavailable until you upgrade again. Restore the old page scripts before
rolling back the hosts. Keep migrations 0004 through 0065 in place if applied. Older staff pages hide replacement links.
Check for replacements and active runs before allowing staff to retry jobs.

Replace the instances one at a time. If the service says that it is too old for the database,
[restore](backup-and-restore.md#restore) the database from before the upgrade. Work done since then is lost.
