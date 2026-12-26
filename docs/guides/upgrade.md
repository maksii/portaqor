# Upgrade

Install a later version without downtime, with two or more instances. Read the [change log](../../CHANGELOG.md) first.

1. Get the new packages as in [installation](installation.md#6-your-host), build your host and test it. From source:

   ```bash
   git -C portaqor fetch --tags &&
   git -C portaqor checkout v1.0.0 &&       # the release that you upgrade to
   version=1.0.0-dev.g$(git -C portaqor rev-parse --short HEAD) &&
   dotnet pack portaqor/src/Portaqor/Portaqor.csproj -c Release -o release -p:Version=$version &&
   dotnet pack portaqor/src/Portaqor.Admin/Portaqor.Admin.csproj -c Release -o release -p:Version=$version &&
   (cd ServiceDesk && dotnet add package Portaqor --version $version && dotnet add package Portaqor.Admin --version $version)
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
6. If the browser client changed, upload the new file, change the pages, then remove the old file.

Stored jobs still run. When a job's input changes, raise its [version](../contracts.md#versions-of-a-job). `check` warns
about renamed settings. On Azure, follow [the Azure steps](../../deploy/azure/README.md#deploy).

Before enabling handlers that call `SendToOthersAsync`, `SendToSelfAsync` or `BroadcastAsync`, upgrade every API
instance and register the same [message types](../contracts.md#live-updates) on each. Older instances skip these
events. All three arrive through the existing `onMessage` callback. Update the browser client before using
`follow({ messages: true }, …)` or passing `onMessage` to `job.finished`.

## Going back

Keep migrations 0004 and 0005 in place when rolling back to 1.0.0. Older staff pages hide replacement links.
Check for replacements and active runs before allowing staff to retry jobs.

Deploy the previous version the same way. If you uploaded a newer browser client, put the old file back first. If the
service says that it is too old for the database, [restore](backup-and-restore.md#restore) the database from before the
upgrade. Work done since then is lost.
