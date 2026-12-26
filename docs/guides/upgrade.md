# Upgrade

Install a later version without downtime, with two or more instances. Read the [change log](../../CHANGELOG.md) first.

1. Get the new packages as in [installation](installation.md#6-your-host), build your host and test it.
   Keep the old packages and page files for rollback. Download each release into an empty folder before
   verifying it. To build from source, use the tag of the release you want. To test an unreleased change,
   replace the tag in the checkout command with the commit that contains it. The 1.0.0 release predates
   migrations 0004 and 0005, job resubmission and site notices.

   Run these commands in the folder that contains `portaqor` and `ServiceDesk`.

   ```bash
   git -C portaqor fetch --tags &&
   git -C portaqor checkout v1.1.0-rc.2 &&       # the release that you upgrade to
   version=1.1.0-rc.2-dev.g$(git -C portaqor rev-parse --short HEAD) &&
   dotnet pack portaqor/src/Portaqor/Portaqor.csproj -c Release -o release -p:Version=$version &&
   dotnet pack portaqor/src/Portaqor.Admin/Portaqor.Admin.csproj -c Release -o release -p:Version=$version &&
   (cd portaqor/src/client && npm ci && npm run build) &&
   (cd ServiceDesk &&
     dotnet add package Portaqor --version $version --no-restore &&
     dotnet add package Portaqor.Admin --version $version --no-restore &&
     dotnet restore)
   ```

   If the sample host already has `Portaqor:Callers:flow` configured, pause the flow and let the old workers
   finish queued notes. Check interrupted deliveries against existing comments before replaying them. Older
   workers saved comments without a key. [Add the comment key](../../deploy/power-automate/README.md#the-sample-comment-key)
   in Dataverse and wait until it is **Active** before starting any new worker. The worker checks the key when
   it saves a note. A `202` response only confirms that Portaqor stored the event.

2. Note the time for point-in-time recovery, or [make a dump](backup-and-restore.md#back-up).
3. Upgrade the database with the new version and the role that owns the schema. The old version keeps serving.

   ```bash
   <new host> upgrade --service-role portaqor_service
   ```

4. Replace the instances one after another. Send traffic to a new one only when its `/health/ready` answers 200.
   Route staff traffic to updated hosts before using [job and schedule controls](operations.md#intervene-in-a-job).
   Refresh open staff pages. Older hosts can retry a scheduled job while another run is active.
5. Once all instances have been replaced, resume the sample flow if you paused it. Staff can now
   [resubmit jobs](jobs.md#retry-or-submit-again).
6. If the browser client changed, upload the new file under a new URL, then change the pages. A source
   build puts the script in `portaqor/src/client/dist`. Include the commit in the URL if the version number
   has stayed the same. Keep the old URL working while cached pages can still request it.

New workers resume version 1 [catch-up jobs](integrations.md#catch-up) from their saved steps. New catch-ups
use version 2 with separate checkpoints for full and incremental reads. When your own job's input changes,
raise its [version](../contracts.md#versions-of-a-job). `check` warns about renamed settings.
On Azure, follow [the Azure steps](../../deploy/azure/README.md#deploy).

Before enabling handlers that call `SendToOthersAsync`, `SendToSelfAsync` or `BroadcastAsync`, upgrade every API
instance and register the same [message types](../contracts.md#live-updates) on each. Older instances skip these
events. All three arrive through the existing `onMessage` callback. Update the browser client before using
`follow({ messages: true }, …)` or passing `onMessage` to `job.finished`.

Update any callers of the sample `case.tag` and `case.delete` operations to send the
[version they read](../contracts.md#editing-and-deleting-a-case). Avoid these calls while mixing old and new
hosts. Only the new handlers enforce the version check.

## Going back

Pause new senders and restore the previous pages and client first. Before stopping the new workers, run
`<new host> work list` to find unfinished jobs. Let them finish, including the incoming event and any job it
started. For example, check both `hook:reviews:order.review` and `order.review`. A worker that does not
recognize a type or version leaves it queued. Before returning to 1.0.0, let version 2 catch-up jobs
(`catchup:<name>`) finish or they will wait for a worker that supports version 2.

Pause the sample flow again and drain `hook:flow:case.note`. Reconcile interrupted steps with the comments
in Dataverse before retrying. The old worker creates a comment without checking the new key, so replaying a
saved note can duplicate it.

Keep migrations 0004 and 0005 in place when rolling back to 1.0.0. Older staff pages hide replacement links.
Check for replacements and active runs before allowing staff to retry jobs.

Replace the instances one at a time. If the service says that it is too old for the database,
[restore](backup-and-restore.md#restore) the database from before the upgrade. Work done since then is lost.
